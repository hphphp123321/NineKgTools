using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Files;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>两个路径是什么关系。写法逐字比较，只有大小写不一样的到磁盘上看。</summary>
public sealed class SourcePresenceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ninekg-test-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string At(params string[] parts) => Path.Combine([_root, .. parts]);

    /// <param name="isInside">逐字比较在不在里面。</param>
    /// <param name="mayBeInside">只有大小写不一样的也算。</param>
    [Theory]
    [InlineData("Shelf", "Shelf", true, true)]
    [InlineData("Shelf", "Shelf/01.mp3", true, true)]
    [InlineData("Shelf/", "Shelf/01.mp3", true, true)]
    [InlineData("Shelf/", "Shelf", true, true)]
    [InlineData("Shelf", "SHELF", false, true)]
    [InlineData("Shelf", "SHELF/01.mp3", false, true)]
    [InlineData("Écho", "écho/01.mp3", false, true)]
    [InlineData("Shelf", "Shelf2/01.mp3", false, false)]
    [InlineData("Shelf/01", "Shelf", false, false)]
    [InlineData("Shelf", "别的/Shelf/01.mp3", false, false)]
    public void Path_IsInsideOnlyWhenSpelledTheSame(string folder, string path, bool isInside, bool mayBeInside)
    {
        folder = _root + Path.DirectorySeparatorChar + folder.Replace('/', Path.DirectorySeparatorChar);
        path = At(path.Split('/'));
        Assert.Equal((isInside, mayBeInside), (SourcePresence.IsInside(folder, path), SourcePresence.MayBeInside(folder, path)));
        Assert.Equal(isInside && path.Length > folder.TrimEnd(Path.DirectorySeparatorChar).Length, SourcePresence.IsNested(folder, path));
        var rest = isInside ? path[folder.TrimEnd(Path.DirectorySeparatorChar).Length..] : null;
        Assert.Equal(rest == null ? path : At("X") + rest, SourcePresence.Rebase(path, folder, At("X")));
        Assert.True(SourcePresence.IsInside(Path.GetPathRoot(path)!, path));
    }

    /// <summary>盘符和网络共享的名字从来不分大小写。别的系统没有。</summary>
    [Theory]
    [InlineData(@"D:\Media", @"d:\Media\01.mp3", @"D:\X\01.mp3")]
    [InlineData(@"D:\Media", @"d:\media\01.mp3", null)]
    [InlineData(@"D:\", @"d:\Media\01.mp3", @"D:\X\Media\01.mp3")]
    [InlineData(@"\\NAS\Share\Media", @"\\nas\SHARE\Media\01.mp3", @"D:\X\01.mp3")]
    [InlineData(@"\\NAS\Share\Media", @"\\nas\SHARE\media\01.mp3", null)]
    public void Path_InTheSameDrive_IsInsideWhateverTheDriveIsSpelled(string folder, string path, string? expected)
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.Equal(expected != null, SourcePresence.IsInside(folder, path));
        Assert.True(SourcePresence.MayBeInside(folder, path));
        Assert.Equal(expected ?? path, SourcePresence.Rebase(path, folder, @"D:\X"));
    }

    /// <summary>
    /// 断开了的链接列得出来，指着的还是断开之前算出来的那一处，中间经过另一个链接、放着目标的文件夹也没有了的都一样。指向文件夹的也是：Windows 上它自己也算文件夹，不在列出来的文件里。
    /// 指着作品自己里面的不算，那是里面的没有了。
    /// </summary>
    [Fact]
    public void BrokenLinks_AreListedByWhereTheyLead()
    {
        var work = At("作品");
        foreach (var file in new[] { At("作品", "01.mp3"), At("作品", "CD1", "01.mp3"), At("NAS", "CD2", "01.mp3"), At("NAS", "CD3", "01.mp3"), At("NAS", "歌", "02.mp3") })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "歌");
        }
        try
        {
            Directory.CreateSymbolicLink(At("作品", "第二碟"), At("NAS", "CD2"));
            Directory.CreateSymbolicLink(At("经过这里"), At("NAS", "CD3"));
            Directory.CreateSymbolicLink(At("作品", "第三碟"), At("经过这里"));
            Directory.CreateSymbolicLink(At("作品", "又是第一碟"), At("作品", "CD1"));
            File.CreateSymbolicLink(At("作品", "02.mp3"), At("NAS", "歌", "02.mp3"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; } // Windows 上没有开发者模式的不能建链接
        string Find(string name) => LinkTarget.Of(work, new FileInfo(At("作品", name)), new FileInfo(At("作品", name)).LinkTarget!).In(work);
        var names = new[] { "02.mp3", "第三碟", "第二碟" };
        var before = names.Select(Find).ToArray();
        Assert.Equal([At("NAS", "歌", "02.mp3"), At("NAS", "CD3"), At("NAS", "CD2")], before);
        Assert.Empty(SourceContent.Read(work, isFolder: true).Hidden);
        Directory.Delete(At("NAS"), recursive: true);
        Directory.Delete(At("作品", "CD1"), recursive: true);
        var hidden = SourceContent.Read(work, isFolder: true).Hidden;
        Assert.Equal(names.Zip(before), hidden.Select(part => (part.Path, part.Target!.Value.In(work))));
        Assert.DoesNotContain(hidden, part => part.IsDenied);
    }

    /// <summary>
    /// 只有大小写不一样的两种写法是不是同一个位置，看它自己：换一种写法还找不找得到。改了名、移走了的看不出来，旁边别的名字、上一级都说明不了它：
    /// 存储断开时露出来的挂载点，分不分大小写可能和原来的不一样，NTFS 上每个文件夹也都可以不一样。
    /// </summary>
    /// <param name="left">里面现在有什么。</param>
    [Theory]
    [InlineData(true, "Album/第一碟/01.mp3")]
    [InlineData(false, "改了名/第一碟/01.mp3", "Other.mp3")]
    [InlineData(false)]
    public void Spellings_AreToldApartOnlyWhileTheFolderIsThere(bool isThere, params string[] left)
    {
        Directory.CreateDirectory(At("架子"));
        foreach (var name in left)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(At("架子", name))!);
            File.WriteAllText(At("架子", name), "");
        }
        File.WriteAllText(At("a"), "");
        bool? expected = isThere ? File.Exists(At("A")) : null;
        Assert.Equal(expected, SourcePresence.AreSamePlace(At("架子", "Album"), At("架子", "ALBUM")));
        Assert.Equal(expected, SourcePresence.AreSamePlace(At("架子", "ALBUM", "第一碟", "01.mp3"), At("架子", "Album", "第一碟", "01.mp3")));
        Assert.True(SourcePresence.AreSamePlace(At("架子", "Album"), At("架子", "Album")));
    }

    /// <summary>两个都在的，不管是在哪一级不一样，都是两个。</summary>
    [Fact]
    public void Spellings_ThatAreBothListed_AreTwoPlaces()
    {
        foreach (var name in new[] { "Shelf", "SHELF" }) Directory.CreateDirectory(At(name, "Album"));
        if (Directory.GetDirectories(_root).Length == 1) return;
        Assert.False(SourcePresence.AreSamePlace(At("Shelf"), At("SHELF")));
        Assert.False(SourcePresence.AreSamePlace(At("Shelf", "Album", "01.mp3"), At("SHELF", "Album", "01.mp3")));
        Assert.False(SourcePresence.AreSamePlace(At("Shelf", "Album"), At("Shelf", "ALBUM"))); // 外面是同一个，里面的不在
    }

    /// <summary>
    /// 选在外面的播放器和作品放到了同一个文件夹里。标识证明不了的（FAT32、exFAT），内容一样，原来放着它的文件夹又还在那个卷上，才是它搬了进来。
    /// 那里换成了别的卷的，是存储断开之后露出来的挂载点，列得出别的东西也说明不了它没有了。
    /// </summary>
    /// <param name="chosen">选的时候记下的标识。</param>
    /// <param name="home">原来放着它的文件夹现在的标识。</param>
    [Theory]
    [InlineData("win:1:2:3", "win:1:9:9", true)]
    [InlineData("win:1:2:3", "win:2:9:9", false)]
    [InlineData("win:1:2:3", null, false)]
    [InlineData(null, "win:1:9:9", false)]
    [InlineData(null, null, false)]
    public void EntryFoundInTheAlbum_IsTheChosenOneOnlyWhileItsVolumeIsThere(string? chosen, string? home, bool isMoved)
    {
        var (album, player) = (Directory.CreateDirectory(Path.Combine(_root, "X")).FullName, Directory.CreateDirectory(Path.Combine(_root, "播放器")).FullName);
        var (entry, together) = (Path.Combine(player, "run.exe"), Path.Combine(album, "run.exe"));
        File.WriteAllText(Path.Combine(player, "说明.txt"), "这里还有别的");
        File.WriteAllText(together, "播放器");
        var old = new MediaSource { FullPath = Path.Combine(_root, "专辑"), IsFolder = true, EntryFilePath = entry, EntryFileKey = new FileMark(chosen, FileStamp.Read(together)).TakePrint(together).ToString() };
        var target = new MediaSource { FullPath = album, IsFolder = true };
        // 搬过来的在 FAT 上换了编号，拷过来的也是
        FoundFile Inspect(string path) => new(path == entry ? PathState.Missing : PathState.Present, IsFolder: path == player || path == album, Identity: path == player ? home : path == together && chosen != null ? "win:1:7:7" : null);
        Assert.Equal(isMoved ? together : entry, SourcePresence.ResolveEntry(old, entry, target, Inspect));
        File.WriteAllText(entry, "播放器"); // 原来的还在，那一份是拷过去的
        Assert.Equal(entry, SourcePresence.ResolveEntry(old, entry, target, Inspect));
    }

    /// <summary>同上，播放器直接放在盘的根目录里。Windows 上 FAT 和 exFAT 的根目录没有标识，专辑就在它里面、也在原来那个卷上的，那里接着的还是那一个。</summary>
    /// <param name="now">专辑里的那一份现在的标识。</param>
    [Theory]
    [InlineData("win:1:7:7", true)]
    [InlineData("win:2:7:7", false)] // 换上了另一个盘，用的是同一个盘符
    [InlineData(null, false)]
    public void EntryInTheRootOfADrive_FollowsIntoTheAlbumOnTheSameVolume(string? now, bool isMoved)
    {
        var (album, entry) = (Directory.CreateDirectory(Path.Combine(_root, "X")).FullName, Path.Combine(_root, "run.exe"));
        var together = Path.Combine(album, "run.exe");
        File.WriteAllText(together, "播放器");
        var old = new MediaSource { FullPath = Path.Combine(_root, "专辑"), IsFolder = true, EntryFilePath = entry, EntryFileKey = new FileMark("win:1:2:3", FileStamp.Read(together)).TakePrint(together).ToString() };
        FoundFile Inspect(string path) => new(path == entry ? PathState.Missing : PathState.Present, IsFolder: path == _root || path == album, Identity: path == together ? now : null);
        Assert.Equal(isMoved ? together : entry, SourcePresence.ResolveEntry(old, entry, new MediaSource { FullPath = album, IsFolder = true }, Inspect));
    }
}
