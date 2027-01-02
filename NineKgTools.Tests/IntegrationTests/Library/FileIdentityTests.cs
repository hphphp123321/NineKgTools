using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Source;
using Xunit.Abstractions;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>在真实的磁盘上改名、换名字，看标识说的对不对。临时文件夹在哪种文件系统上，测的就是哪一种，storage-check 会在 FAT32 和 exFAT 上也跑一遍。</summary>
public sealed class FileIdentityTests(ITestOutputHelper output) : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("ninekg-identity-");

    public void Dispose() => _folder.Delete(recursive: true);

    private string At(string name) => Path.Combine(_folder.FullName, name);

    private string? Create(string name, bool isFolder)
    {
        if (isFolder) Directory.CreateDirectory(At(name));
        else File.WriteAllText(At(name), name);
        return FileIdentity.Read(At(name));
    }

    private void Move(params (string From, string To)[] names)
    {
        foreach (var (from, to) in names) Directory.Move(At(from), At(to));
    }

    /// <summary>放着它的文件夹改了名，里面没有动过的那一首，上次变的时间还是以前。这之后从别处挪进来的，修改时间再早，上次变的时间也晚。FAT 和 exFAT 说不出来。</summary>
    [Fact]
    public void FileLeftAloneWhileItsFolderWasRenamed_CanBeTold()
    {
        if (!FileIdentity.IsProof(Create("专辑", isFolder: true))) return;
        var others = new[] { Path.Combine(At("专辑"), "01.mp3"), At("02.mp3") };
        foreach (var file in others)
        {
            File.WriteAllText(file, "歌");
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddHours(-1));
        }
        Thread.Sleep(100); // 系统记的时间可能晚几毫秒才走
        var moment = DateTime.UtcNow;
        Thread.Sleep(100);
        Move(("专辑", "改过的名字"));
        File.Move(others[1], Path.Combine(At("改过的名字"), "02.mp3"));
        var (kept, moved) = (FileIdentity.ReadChanged(Path.Combine(At("改过的名字"), "01.mp3")), FileIdentity.ReadChanged(Path.Combine(At("改过的名字"), "02.mp3")));
        output.WriteLine($"{kept:O} < {moment:O} < {moved:O}");
        Assert.True(kept < moment);
        Assert.True(moved > moment);
    }

    /// <summary>靠变更时间来看改名的先后的地方，改名、从别处挪进来真的会记在里面。FAT32、exFAT 上不会，网络盘说不准，那里不靠它。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RenamesAreRecordedInTheChangeTime_WhereItIsReliedOn(bool isFolder)
    {
        Create("原来的名字", isFolder);
        Directory.CreateDirectory(At("别处"));
        var isReliedOn = new StorageProbe().RecordsRenames(_folder.FullName);
        DateTime?[] times = [Read("原来的名字"), After("原来的名字", "改过的名字"), After("改过的名字", Path.Combine("别处", "改过的名字"))];
        output.WriteLine($"{(isReliedOn ? "靠它" : "不靠它")}: {string.Join("，", times.Select(time => $"{time:O}"))}");
        if (isReliedOn) Assert.True(times[0] < times[1] && times[1] < times[2]);

        DateTime? Read(string name) => FileIdentity.ReadChanged(At(name));
        DateTime? After(string from, string to)
        {
            Thread.Sleep(100); // 系统记的时间可能晚几毫秒才走
            Move((from, to));
            return Read(to);
        }
    }

    /// <summary>Linux 上直接问系统放在什么文件系统上。.NET 的 DriveInfo 认不出名字里有空格的挂载点，移动硬盘常常就是，会把 exFAT 说成外面那一块的 ext4，以为文件的编号不会变。</summary>
    [Fact]
    public void LinuxVolume_IsAskedFromTheSystem()
    {
        if (!OperatingSystem.IsLinux()) return;
        Assert.Equal(0x9fa0u, LinuxVolume.ReadType("/proc"));
        Assert.Null(LinuxVolume.ReadType("/没有 这个"));
        Assert.All(new uint[] { 0x4d44, 0x2011bab0 }, type => Assert.True(LinuxVolume.IsFat(type) && !LinuxVolume.IsNetwork(type))); // vfat、exfat
        Assert.All(new uint[] { 0x6969, 0xff534d42, 0xfe534d42, 0x01021997 }, type => Assert.True(LinuxVolume.IsNetwork(type) && !LinuxVolume.IsFat(type))); // nfs、cifs、smb2、9p
        Assert.All(new uint[] { 0xef53, 0x58465342, 0x9123683e, 0x01021994 }, type => Assert.False(LinuxVolume.IsNetwork(type) || LinuxVolume.IsFat(type))); // ext4、xfs、btrfs、tmpfs
    }

    private void Report(string what, string? before, string? now) => output.WriteLine($"{new DriveInfo(_folder.FullName).DriveFormat} {what}: {before} -> {now}");

    [Theory]
    [InlineData(false, "临时")]
    [InlineData(false, "一个长得多的临时名字")] // 目录项放不下时，FAT 上的编号会变
    [InlineData(true, "临时")]
    [InlineData(true, "一个长得多的临时名字")]
    public void SwappedNames_AreNeitherProvenUnchangedNorTakenForCopies(bool isFolder, string away)
    {
        var (mine, its) = (Create("甲", isFolder), Create("乙", isFolder));
        for (var i = 0; i < 2; i++) // 换过去，再换回来
        {
            Move(("甲", away), ("乙", "甲"), (away, "乙"));
            var (first, second) = (FileIdentity.Read(At("甲")), FileIdentity.Read(At("乙")));
            Report("甲", mine, first);
            Report("乙", its, second);
            var isBack = i == 1;
            Assert.Equal((isBack, isBack), (FileIdentity.IsSurelySame(mine, first) || isBack && !FileIdentity.IsProof(mine), FileIdentity.IsSurelySame(its, second) || isBack && !FileIdentity.IsProof(its)));
            Assert.Equal((false, false), isBack ? (FileIdentity.IsCopy(mine, first), FileIdentity.IsCopy(its, second)) : (FileIdentity.IsCopy(mine, second), FileIdentity.IsCopy(its, first)));
        }
    }

    /// <summary>两个文件夹里同名的互换。FAT 上腾出来的位置马上又给了换过来的那一个，标识可能一点没有变，这时不能当作证据。</summary>
    [Fact]
    public void FilesSwappedBetweenTwoFolders_AreNotProvenUnchanged()
    {
        foreach (var folder in new[] { "甲", "乙" }) Directory.CreateDirectory(At(folder));
        var (mine, its) = (Create(Path.Combine("甲", "a.txt"), false), Create(Path.Combine("乙", "a.txt"), false));
        Move((Path.Combine("甲", "a.txt"), "a.txt"), (Path.Combine("乙", "a.txt"), Path.Combine("甲", "a.txt")), ("a.txt", Path.Combine("乙", "a.txt")));
        var (first, second) = (FileIdentity.Read(At(Path.Combine("甲", "a.txt"))), FileIdentity.Read(At(Path.Combine("乙", "a.txt"))));
        Report("甲/a.txt", mine, first);
        Report("乙/a.txt", its, second);
        Assert.Equal((false, false), (FileIdentity.IsSurelySame(mine, first), FileIdentity.IsSurelySame(its, second)));
        Assert.Equal((false, false), (FileIdentity.IsCopy(mine, second), FileIdentity.IsCopy(its, first)));
    }

    /// <summary>和标识一次读到的大小、修改时间要和 .NET 给出的一样，不然同一个文件前后两次对不上。经过链接读到的是它指向的那一个。</summary>
    [Theory]
    [InlineData("new")]
    [InlineData("old")]
    [InlineData("future")]
    [InlineData("empty")]
    [InlineData("large")] // 超过 4 GB
    [InlineData("link")]
    public void Stamp_IsTheSameAsElsewhere(string kind)
    {
        var (path, target) = (At("甲"), At("乙"));
        if (kind == "large")
        {
            var drive = new DriveInfo(_folder.FullName);
            if (drive.DriveFormat.StartsWith("FAT") || OperatingSystem.IsWindows() && drive.AvailableFreeSpace < 6L << 30) return; // FAT32 上放不下，Windows 上要占那么多空间
            using var file = File.Create(path);
            file.SetLength((5L << 30) + 7);
        }
        else if (kind == "link")
        {
            if (OperatingSystem.IsWindows()) return; // 要有权限才能建
            File.WriteAllText(target, "指向的文件");
            File.SetLastWriteTimeUtc(target, new DateTime(2020, 1, 2, 3, 4, 6, DateTimeKind.Utc));
            File.CreateSymbolicLink(path, target);
        }
        else File.WriteAllText(path, kind == "empty" ? "" : "内容");
        if (kind is "old" or "future") File.SetLastWriteTimeUtc(path, new DateTime(kind == "old" ? 1985 : 2050, 1, 2, 3, 4, 6, DateTimeKind.Utc).AddTicks(1234567));
        var (identity, stamp) = FileIdentity.ReadWithStamp(path);
        output.WriteLine($"{new DriveInfo(_folder.FullName).DriveFormat} {kind}: {stamp}");
        Assert.NotNull(stamp);
        Assert.Equal((FileIdentity.Read(path), FileStamp.Read(path)), (identity, stamp));
    }

    /// <summary>刚刚还变过的，多半正在往里写。时间在将来的不算，时间坏了、.NET 表示不了的也不算，不能报错：因为一个文件，整个文件夹都扫描不了。</summary>
    [Fact]
    public void RecentlyWrittenOnes_AreRecognised()
    {
        var storage = new StorageProbe();
        Create("甲", isFolder: false);
        Create("专辑", isFolder: true);
        foreach (var name in new[] { "甲", "专辑" })
        {
            Assert.True(storage.IsRecent(At(name)));
            foreach (var minutes in new[] { -11, 11 })
            {
                Directory.SetLastWriteTimeUtc(At(name), DateTime.UtcNow.AddMinutes(minutes));
                Assert.False(storage.IsRecent(At(name)));
            }
        }
        Assert.False(storage.IsRecent(At("没有这个文件")));
        if (!Directory.Exists("/dev/shm")) return; // 别的文件系统上存不下这样的时间
        var broken = Path.Combine(Directory.CreateDirectory(Path.Combine("/dev/shm", Path.GetRandomFileName())).FullName, "01.mp3");
        try
        {
            File.WriteAllText(broken, "内容");
            using (var touch = System.Diagnostics.Process.Start("touch", ["-d", "@999999999999999", broken, Path.GetDirectoryName(broken)!])) touch.WaitForExit();
            Assert.Throws<ArgumentOutOfRangeException>(() => File.GetLastWriteTimeUtc(broken));
            Assert.False(storage.IsRecent(broken));
            Assert.Equal(DateTime.MinValue, FileStamp.ReadTime(new DirectoryInfo(Path.GetDirectoryName(broken)!)));
            var stamp = new FileStamp(6, DateTime.MinValue);
            Assert.Equal((stamp, stamp), (FileIdentity.ReadWithStamp(broken).Stamp, FileStamp.Read(broken)));
            Assert.Equal([new MainFile("01.mp3", stamp)], SourceContent.Read(Path.GetDirectoryName(broken)!, isFolder: true).MainFiles);
            Assert.True(UnnoticedRenames.HasSize(Path.GetDirectoryName(broken)!, isFolder: true, 6, storedAt: null, entry: null, _ => default!));
        }
        finally { Directory.Delete(Path.GetDirectoryName(broken)!, recursive: true); }
    }

    /// <summary>Samba 没有真正的创建时间，往里放一个文件它就变了，监视不能因此重新来过。macOS 上卷的编号会给别的卷用，每个卷的根目录又都是同一个编号，还是要看创建时间。</summary>
    [Fact]
    public void WatchedFolder_IsStillTheSameWhenItsCreationTimeChanges()
    {
        var before = WatchRoot.Read(_folder.FullName);
        Assert.NotNull(before);
        Directory.SetCreationTimeUtc(_folder.FullName, new DateTime(2020, 1, 2, 3, 4, 6, DateTimeKind.Utc));
        Assert.Equal(!OperatingSystem.IsMacOS(), before == WatchRoot.Read(_folder.FullName));
        var (path, moved) = (_folder.FullName, _folder.FullName + "-moved"); // 移走之后又建了一个同名的，就不是同一个
        Directory.Move(path, moved);
        Directory.CreateDirectory(path);
        // FAT 和 exFAT 的编号是目录项的位置，新建的可能正好用到刚空出来的那一个，创建时间也沿用刚空出来的名字的，分不出来
        if (FileIdentity.IsProof(FileIdentity.Read(path))) Assert.NotEqual(before, WatchRoot.Read(path));
        Directory.Delete(moved);
    }

    /// <summary>
    /// 移走、删掉之后又建了一个同名的，标识可能一点没有变，这时监听着的那一次也要看得出来：旧的通知说的不是现在这个文件夹，也听不到它里面的变化。只变了创建时间、里面放进来东西的，还是原来那一个，不能重新来过。
    /// </summary>
    [Theory]
    [InlineData("moved")]
    [InlineData("moved, watched")]
    [InlineData("moved elsewhere")]
    [InlineData("deleted")]
    public void WatchedFolder_ReplacedByAnother_IsNoticedByTheOldWatch(string how)
    {
        var (storage, path) = (new StorageProbe(), At("监视"));
        for (var i = 0; i < 5; i++) // 编号不是每次都会碰上
        {
            Directory.CreateDirectory(path);
            if (how == "deleted" && OperatingSystem.IsLinux() && LinuxStat.Read(path) is { HasBirthTime: false }) return; // 这种存储（FUSE）说不出创建时间，又用同一个 inode 的分不出来，要过一会儿从里面有什么上发现
            var (held, root) = (storage.Hold(path), storage.ReadRoot(path)!.Value);
            var watch = new Watch(path, root, new(), storage, held);
            using var watcher = how == "moved, watched" ? storage.Watch(path) : null;
            if (watcher != null) watcher.EnableRaisingEvents = true;
            File.WriteAllText(Path.Combine(path, "01.mp3"), "放进来的");
            if (!OperatingSystem.IsMacOS()) Directory.SetCreationTimeUtc(path, new DateTime(2020, 1, 2, 3, 4, 6, DateTimeKind.Utc));
            Assert.True(watch.Check());
            Assert.True(watch.IsAtPlace());
            if (how == "deleted")
            {
                File.Delete(Path.Combine(path, "01.mp3"));
                Directory.Delete(path);
                Assert.False(watch.IsAtPlace());
                watch.Release(); // 不关掉的话，名字腾不出来
                Thread.Sleep(20); // 6.13 之前的内核，时间几毫秒才变一次
            }
            else Directory.Move(path, At(how == "moved elsewhere" ? Path.Combine(Directory.CreateDirectory(At("别处")).Name, $"{i}") : $"移走的 {i}"));
            Directory.CreateDirectory(path);
            output.WriteLine($"{new DriveInfo(_folder.FullName).DriveFormat} {how}: {root.Key} -> {storage.ReadRoot(path)?.Key}，开着的 {held?.ReadKey()}");
            Assert.False(watch.Check());
            watch.Release();
            Directory.Delete(path);
        }
    }

    /// <summary>
    /// 不在磁盘上的（网络盘、FUSE、内存里的），创建时间、编号自己可能会变。监视的文件夹不拿创建时间来比，不然往里放一个文件就当作换过了；识别的时候另外取内容的样本。
    /// 看的是有没有磁盘设备，不是 .NET 说它是什么：挂载点的名字里有空格的，它说成是外面那一块上的。
    /// </summary>
    [Fact]
    public async Task StorageWithoutADisk_IsNotTrustedForItsIdentities()
    {
        const string memory = "/dev/shm";
        if (!OperatingSystem.IsLinux() || !Directory.Exists(memory)) return;
        var folder = Directory.CreateDirectory(Path.Combine(memory, $"ninekg-test-{Guid.NewGuid():N}")).FullName;
        try
        {
            output.WriteLine($"{LinuxStat.Read(folder)?.HasBirthTime}");
            Assert.Equal(0, WatchRoot.Read(folder)!.Value.Born);
            File.WriteAllText(Path.Combine(folder, "歌.mp3"), "作品");
            Assert.NotNull((await new StorageProbe().DescribeAsync(Path.Combine(folder, "歌.mp3"), default, takesPrint: true)).Value?.Content?.Print);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Theory]
    [InlineData("win:1:2:a", "win:1:2:b", true)]
    [InlineData("win:1:2:a", "win:1:3:a", false)]
    [InlineData("win:1:2:a", "win:9:2:a", false)] // 换了一块盘
    [InlineData("mac:1:2:a:b", "mac:1:2:c:d", true)]
    public void Object_IsTheVolumeAndTheNumber(string one, string other, bool isSame) =>
        Assert.Equal(isSame, FileIdentity.GetObject(one) == FileIdentity.GetObject(other));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnotherOneUnderAReusedName_IsNotProvenToBeTheSame(bool isFolder)
    {
        var before = Create("甲", isFolder);
        if (isFolder) Directory.Delete(At("甲"));
        else File.Delete(At("甲"));
        Thread.Sleep(50); // 创建时间没有那么细，再快的话两个分不开
        var now = Create("甲", isFolder);
        Report("删掉之后马上新建", before, now);
        Assert.False(FileIdentity.IsSurelySame(before, now));
        if (OperatingSystem.IsWindows() && FileIdentity.IsProof(now)) Assert.True(FileIdentity.IsSurelyAnother(before, now)); // 创建时间沿用了原来的，编号不会
    }

    /// <summary>放着来源的几级文件夹只看同一块存储上的。外面那一块还在，说明不了接在里面的那一块。</summary>
    [Theory]
    [InlineData("mac:1000004:10:5f000000:1", "mac:1000004:11:5f000001:1", true)]
    [InlineData("mac:1000004:10:5f000000:1", "mac:1000011:2:5f000000:1", false)] // /Volumes 和里面接着的盘
    [InlineData("win:1a:3c2a00020000", "win:1a:3c2b00050000", true)]
    [InlineData("win:1a:3c2a00020000", "win:1ab:3c2a00020000", false)]
    [InlineData("win:1a:3c2a00020000", null, false)]
    [InlineData(null, null, false)] // 系统说不出来
    public void Folder_TellsWhetherItIsOnTheSameStorage(string? one, string? other, bool isSame)
    {
        Assert.Equal(isSame, new WatchRoot(0, 0, 0, one).IsOnSameStorage(new(0, 0, 0, other)));
        Assert.Equal(isSame, new WatchRoot(0, 0, 0, other).IsOnSameStorage(new(0, 0, 0, one)));
    }

    /// <summary>说文件夹的修改时间靠得住的，往里放了东西就一定会变。Windows 上的 FAT32 和 exFAT 不会变，刚列过的里面有什么不能接着用。</summary>
    [Fact]
    public void FolderTime_IsOnlyTrustedWhereItChanges()
    {
        if (OperatingSystem.IsWindows()) Assert.Equal(new DriveInfo(Path.GetPathRoot(_folder.FullName)!).DriveFormat, FileIdentity.ReadFileSystem(_folder.FullName));
        var folder = Directory.CreateDirectory(At("文件夹")).FullName;
        Directory.SetLastWriteTimeUtc(folder, DateTime.UtcNow.AddDays(-1));
        var before = Directory.GetLastWriteTimeUtc(folder);
        File.WriteAllText(Path.Combine(folder, "新的.mp3"), "新的");
        Assert.True(Directory.GetLastWriteTimeUtc(folder) != before || !new StorageProbe().HasFolderTimes(folder));
    }

    [Theory]
    [InlineData(1, 5, true)]
    [InlineData(2, 5, false)]
    [InlineData(1, 6, false)] // 同一块盘又挂载在别处
    public void Folder_TellsWhetherItIsOnTheSameMount(ulong device, ulong mount, bool isSame) =>
        Assert.Equal(isSame, new WatchRoot(1, 10, 5).IsOnSameStorage(new(device, 11, mount)));

    /// <summary>不区分大小写的存储上只改了大小写，按哪一种写法去问，说的都是文件夹里列出来的那一种。FAT32 和 exFAT 上可能改了等于没有改。</summary>
    [Theory]
    [InlineData("Song.mp3", "SONG.mp3")]
    [InlineData("Some song.mp3", "SOME SONG.mp3")] // 短文件名放不下的
    public void RenamedInCaseOnly_IsFoundUnderTheListedName(string from, string to)
    {
        var before = Create(from, isFolder: false);
        if (!File.Exists(At(to))) return;
        Move((from, to));
        var listed = Path.GetFileName(Assert.Single(Directory.EnumerateFileSystemEntries(_folder.FullName)));
        Report($"{from} 改成 {to}，列出来的是 {listed}", before, FileIdentity.Read(At(to)));
        Assert.Equal((At(listed), At(listed)), (SourcePresence.FindSpelling(At(from)), SourcePresence.FindSpelling(At(to))));
    }

    /// <summary>两行的新名字要不一样：一行几毫秒就跑完，名字一样的话，FAT 会让它沿用上一行刚删掉的那一个的创建时间。</summary>
    [Theory]
    [InlineData(false, "一个长得多的新文件名")]
    [InlineData(true, "一个长得多的新文件夹名")]
    public void RenamedOne_IsStillRecognised(bool isFolder, string to)
    {
        var before = Create("甲", isFolder);
        Move(("甲", to));
        var now = FileIdentity.Read(At(to));
        Report("改了名", before, now);
        Assert.True(FileIdentity.IsSame(before, now) || FileIdentity.CanBeRenamed(before, now));
        Assert.False(FileIdentity.IsCopy(before, now));
    }
}
