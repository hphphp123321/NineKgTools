using System.Diagnostics;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Files;

namespace NineKgTools.Tests.Services.Files;

/// <summary>来源上记着的是哪个文件。它保存在库里，改了名、换了硬盘之后还要拿来比，见 <see cref="SeenFile"/>。</summary>
public sealed class SeenFileTests
{
    private const string Folder = "linux:10:1:60000001:0", Shelf = "linux:10:2:60000002:0", OtherDisk = "linux:20:1:60000009:0", OtherShelf = "linux:20:2:60000008:0";
    private static readonly DateTime Time = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

    private static string Song(int i) => $"linux:10:{100 + i:x}:6000000{i}:0";

    /// <param name="print">内容的样本，没有取的为空。</param>
    /// <param name="identities">里面三首的标识。</param>
    private static string Album(string? print = null, string identity = Folder, string prefix = "", params string?[] identities) => SeenFile.Describe(identity, new SourceContent(600, new Dictionary<TopCategory, int> { [TopCategory.Audio] = 3 })
    {
        MainFiles = [.. Enumerable.Range(1, 3).Select(i => new MainFile($"{prefix}0{i}, 歌|曲.mp3", new FileStamp(210 - i, Time), identities.Length > 0 ? identities[i - 1] : Song(i)))],
        Home = Shelf,
        Alike = 1,
        Print = print
    })!;

    /// <summary>取过样本的连同样本一起保存，读出来的和没有取过的一样。没有挪过的原样写回去。</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("A1-B2--D4")]
    public void Record_IsReadBackAsItWasWritten(string? print)
    {
        var (seen, plain) = (Album(print), Album());
        Assert.Equal(print, SeenFile.ReadSample(seen));
        if (print != null) Assert.Equal(print, SeenFile.ReadSample(seen.Replace("~1|", "~1~0A1B2C3D|"))); // 以前写下的后面还接着名字
        Assert.Equal((Folder, TopCategory.Audio, 600L), (SeenFile.ReadIdentity(seen), SeenFile.ReadCategory(seen), SeenFile.ReadSize(seen)));
        Assert.Equal(SeenFile.ReadLargest(plain), SeenFile.ReadLargest(seen));
        Assert.Equal(("01, 歌|曲.mp3", new FileMark(Song(1), new FileStamp(209, Time))), SeenFile.ReadLargest(seen));
        Assert.True(SeenFile.HasSameFiles(seen, plain));
        Assert.Equal(seen, SeenFile.Follow(seen, default));
        Assert.Equal(seen, SeenFile.Follow(seen, new(Folder, Shelf, Song(1))));
    }

    /// <summary>
    /// 里面有的文件夹在另一块存储上，记着它们的位置，名字里什么字符都可能有；一个个链接过来的也记着。那时就断开着的链接、没有权限列出来的文件夹，以后还是那样的认得出来，链接改了名字也是，别的是新的。
    /// 用户核对过、看出换过、跟到了别处、入了库的也都留着，别的照样读得出来。
    /// </summary>
    [Fact]
    public void FilesOnAnotherStorage_AreReadBackAsTheyWereWritten()
    {
        ApartFolder[] apart = [new("", "linux:2b", default, "0A1B2C3D", Root: null), new(Path.Combine("正文 #1+2|a,b@c>d%&", "第1话~"), "linux:2a", new(15006, 12, uint.MaxValue), Target: null, "linux:2a:2:60000001:0", Twins: "0A1B2C3D.89ABCDEF"), new("CD2", "win:fc27c867", default)];
        HiddenPart[] hidden = [new("07.mp3", new LinkTarget("/别处/07.mp3", "../别处/07.mp3")), new("没有权限", Target: null, IsDenied: true)];
        MainFile[] books = [.. Enumerable.Range(1, 3).Select(i => new MainFile($"{i}.epub", new FileStamp(5000 + i, Time), Song(i)))];
        string See(ApartFolder[] others, HiddenPart[] unread) => SeenFile.Describe(Folder, new(600, new Dictionary<TopCategory, int> { [TopCategory.Audio] = 1 }) { Chosen = TopCategory.Audio, MainFiles = [new("主题曲.mp3", new FileStamp(900, Time), Song(4))], Rest = [.. books, new("封面.jpg", new FileStamp(700, Time), Song(5))], Home = Shelf, Alike = 1, Print = "A1", Apart = others, Hidden = unread })!;
        var (seen, plain) = (See(apart, hidden), See([], []));
        Assert.Equal((false, false, true, true, false), (SeenFile.HasApart(plain), SeenFile.HasApart(null), SeenFile.HasApart(seen), SeenFile.HasApart(See(apart[..1], [])), SeenFile.HasApart(See([], hidden))));
        var now = new SourceContent(0, new Dictionary<TopCategory, int>()) { MainFiles = [.. books.Take(2)], Hidden = [new("第 7 首.mp3", new LinkTarget("../别处/07.mp3", "/别处/07.mp3")), new("08.mp3", new LinkTarget("/别处/08.mp3", "../别处/08.mp3")), .. hidden, new(Path.Combine("CD1", "没有权限"), Target: null, IsDenied: true)] };
        foreach (var later in new[] { seen, SeenFile.Accept(seen), SeenFile.Distrust(seen), SeenFile.Trust(SeenFile.Accept(seen)), SeenFile.Follow(seen, new(Folder, OtherShelf)) })
        {
            Assert.Equal(apart, SeenFile.ReadApart(later));
            Assert.Equal(["08.mp3", Path.Combine("CD1", "没有权限")], SeenFile.ListHidden(later, now).Select(part => part.Path));
        }
        Assert.Equal((seen, true, true), (SeenFile.Trust(SeenFile.Accept(seen)), SeenFile.WasAccepted(SeenFile.Accept(seen)), SeenFile.HasBodyBeside(seen)));
        Assert.Equal(("A1", TopCategory.Audio, 600L, ("主题曲.mp3", new FileMark(Song(4), new FileStamp(900, Time)))), (SeenFile.ReadSample(seen), SeenFile.ReadCategory(seen), SeenFile.ReadSize(seen), SeenFile.ReadLargest(seen)!.Value));
        Assert.Equal(SeenFile.ReadStamps(plain), SeenFile.ReadStamps(seen));
        Assert.Equal(now.Hidden, SeenFile.ListHidden(plain, now));
        Assert.Throws<IOException>(() => SeenFile.ListHidden(seen, now with { IsPartial = true })); // 列到一半出错，不知道还有没有
        Assert.True(SeenFile.IsSame(seen, plain));
    }

    /// <summary>
    /// 看那时在另一块存储上的还在不在。名字一样、大小差得不多的算，可能改过标签；差得多的不算。外面已经有了的那一个不能再抵一次。
    /// 漫画有几千话，每一话的第一页都叫一样的名字，又都重新压缩过的，不能每一页都和所有的比一遍。
    /// </summary>
    [Fact]
    public void FilesThatWereThere_AreFoundByTheirNameAndSize()
    {
        static MainFile Page(int i, int size) => new(Path.Combine($"第{i}话", "01.jpg"), new FileStamp(size, Time));
        static SeenFile.Recorded See(MainFile[] pages, params MainFile[] beside) => SeenFile.ReadRecorded(SeenFile.Describe(Folder, new(0, new Dictionary<TopCategory, int> { [TopCategory.Picture] = pages.Length })
        {
            Chosen = TopCategory.Picture,
            MainFiles = pages[..Math.Min(10, pages.Length)],
            Rest = pages[Math.Min(10, pages.Length)..],
            Apart = [new("", "linux:2b", default, "0A1B2C3D")]
        }), beside.Select(file => (file, false)))!;
        static bool? WasThere(SeenFile.Recorded recorded, int size) => recorded.WasThere(Page(0, size), StampMatch.HashName("01.jpg"));

        var (all, left) = (See([Page(1, 1000), Page(2, 2000), Page(3, 2000)]), See([Page(1, 1000), Page(2, 2000), Page(3, 2000)], Page(1, 1010), Page(2, 2000)));
        Assert.Equal([true, true, true, false, true, false], new[] { 1000, 960, 1050, 1100, 2090, 2200 }.Select(size => WasThere(all, size)));
        Assert.Equal([false, true, true, false], new[] { 1000, 2000, 1910, 2200 }.Select(size => WasThere(left, size)));

        const int count = 5000;
        var (many, since) = (See([.. Enumerable.Range(0, count).Select(i => Page(i, 100000 + i))]), Stopwatch.GetTimestamp());
        Assert.Equal([count, 0, 0], new[] { 102000, 200000, 300000 }.Select(size => Enumerable.Range(size, count).Count(now => WasThere(many, now) == true)));
        Assert.True(Stopwatch.GetElapsedTime(since) < TimeSpan.FromSeconds(1), $"用了 {Stopwatch.GetElapsedTime(since).TotalSeconds:0.0} 秒");
    }

    /// <summary>链接指着哪里，和它自己放在哪里、叫什么名字没有关系：同样的写法放在两个文件夹里指着的不是一处。整个作品改了名、挪到了别处，里面写相对路径的还是那一处，写完整路径的也是。换了一种写法重新建过的，两种都对得上。</summary>
    [Fact]
    public void LinkTargets_AreToldApartByWhereTheyLead()
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "库"));
        var (work, moved, share) = (Path.Combine(root, "架子", "专辑"), Path.Combine(root, "别处", "又一层", "改了名字"), Path.Combine(root, "NAS", "track.mp3"));
        LinkTarget At(string source, string link, string text) => LinkTarget.Of(source, new FileInfo(Path.Combine(source, link)), text);
        var up = Path.Combine("..", "..", "NAS", "track.mp3");
        Assert.NotEqual(At(work, "09.mp3", up).Key, At(work, Path.Combine("CD", "08.mp3"), up).Key);
        Assert.Equal(At(work, "09.mp3", up).Key, At(work, "第 9 首.mp3", up).Key);
        Assert.Equal(At(work, "09.mp3", up).Key, At(work, Path.Combine("CD", "09.mp3"), Path.Combine("..", up)).Key);
        foreach (var text in new[] { up, share })
        {
            Assert.Equal(At(work, "09.mp3", text).Key, At(moved, "09.mp3", text).Key);
            Assert.Equal(At(work, "09.mp3", text).FolderKey, At(work, "08.mp3", Path.Combine(Path.GetDirectoryName(text)!, "别的.mp3")).FolderKey);
        }
        foreach (var (then, now) in new[] { (up, share), (share, up) })
        {
            Assert.NotEqual(At(work, "09.mp3", then).Key, At(work, "09.mp3", now).Key);
            Assert.Contains(At(work, "09.mp3", then).Key, At(work, "09.mp3", now).Keys);
            Assert.Contains(At(work, "09.mp3", then).FolderKey, At(work, "09.mp3", now).FolderKeys);
        }
        Assert.Equal(share, At(work, "09.mp3", share).In(moved));
        Assert.Equal(Path.GetFullPath(Path.Combine(moved, up)), At(work, "09.mp3", up).In(moved));
    }

    /// <summary>改了名、挪了位置的，记下现在的标识和放着它的文件夹。整个库拷到了新硬盘上的，里面的标识也都换了，以前记的不能留着，不然会当成里面都换过了。FAT 上只是文件夹自己的编号变了，里面的没有变。</summary>
    [Fact]
    public void FollowedRecord_OnlyKeepsIdentitiesThatStillHold()
    {
        var seen = Album("A1");
        Assert.Equal(seen.Replace(Shelf, OtherShelf), SeenFile.Follow(seen, new(Folder, OtherShelf)));
        Assert.Equal(seen.Replace(Shelf, OtherShelf), SeenFile.Follow(seen, new(Own: null, OtherShelf))); // 看不出还是不是它，只换放着它的文件夹
        Assert.Equal(seen.Replace(Folder, OtherDisk), SeenFile.Follow(seen, new(OtherDisk, Main: Song(1)))); // 文件夹重新建过，里面的还是那些

        var copied = SeenFile.Follow(seen, new(OtherDisk, OtherShelf, "linux:20:5:60000005:0"))!;
        Assert.Equal("linux:20:5:60000005:0", SeenFile.ReadLargest(copied)!.Value.File.Identity);
        Assert.DoesNotContain("linux:10", copied);
        Assert.Equal("A1", SeenFile.ReadSample(copied));
        Assert.True(SeenFile.HasSameFiles(seen, copied));

        const string before = "win:1:20:1dc0a7b20000000", now = "win:1:40:1dc0a7b20000000";
        Assert.Equal(Album(identity: now), SeenFile.Follow(Album(identity: before), new(now)));
        Assert.Equal(Folder, SeenFile.Follow(null, new(Folder, Shelf))); // 没有记过里面有什么的，只记下它自己
        Assert.Null(SeenFile.Follow(null, default));
    }

    /// <summary>有十几首的专辑，十首以外的合起来记。改了名、挪了位置的照旧，整个拷到了新硬盘上的，它们的标识也都换了，以前记的不能留着，不然会当成换过。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShortSongsOfAFollowedAlbum_KeepTheirIdentitiesOnlyWhereTheyStillHold(bool isCopied)
    {
        var seen = SeenFile.Distrust(SeenFile.Describe(Folder, Content("linux:10")))!;
        var place = isCopied ? new PlaceKeys(OtherDisk, OtherShelf, Content("linux:20").MainFiles[0].Identity) : new PlaceKeys(Folder, OtherShelf, Content("linux:10").MainFiles[0].Identity);
        Assert.True(SeenFile.HasSameFiles(SeenFile.Follow(seen, place), Content(isCopied ? "linux:20" : "linux:10")));
        if (!isCopied) Assert.False(SeenFile.HasSameFiles(SeenFile.Follow(seen, place), Content("linux:20"))); // 没有拷过的，标识不一样就是另外几首

        static SourceContent Content(string disk)
        {
            var (songs, copy) = (new List<MainFile>(), disk == "linux:20" ? 100 : 0);
            for (var i = 1; i <= 12; i++) songs.Add(new($"{i:00}.mp3", new FileStamp(200 - i, Time), $"{disk}:{copy + i:x}:6000{copy + i:x4}:0"));
            return new(2000, new Dictionary<TopCategory, int> { [TopCategory.Audio] = 12 }) { Chosen = TopCategory.Audio, MainFiles = songs[..10], Rest = songs[10..], Home = Shelf };
        }
    }

    /// <summary>已经看出换过一次的记下来，以后要整个都和那时一样才算放了回来。没有取到样本的，也不能只凭大小和时间一样就当作它回来了。核对清楚之后去掉。</summary>
    [Fact]
    public void RecordThatWasReplacedOnce_IsMarkedUntilItIsImported()
    {
        var (seen, unread, sampled) = (Album(), Album(""), Album("A1"));
        foreach (var one in new[] { seen, unread, sampled })
        {
            var doubted = SeenFile.Distrust(one)!;
            Assert.Equal((false, true, false), (SeenFile.HasToBeWhole(one), SeenFile.HasToBeWhole(doubted), SeenFile.WasAccepted(doubted)));
            Assert.Equal(doubted, SeenFile.Distrust(doubted));
            Assert.True(SeenFile.HasToBeWhole(SeenFile.Follow(doubted, new(OtherDisk, OtherShelf)))); // 改了名的跟过去还带着
            Assert.Equal(SeenFile.Accept(one) is var accepted && one == sampled ? accepted : SeenFile.Accept(doubted), SeenFile.Accept(doubted));
        }
        Assert.Equal("A1", SeenFile.ReadSample(SeenFile.Distrust(sampled)));
        Assert.Equal(SeenFile.Distrust(seen), SeenFile.Distrust(unread));
        Assert.Equal("", SeenFile.ReadSample(SeenFile.Distrust(seen))); // 对别的来说，和没能取到样本的一样
        Assert.True(SeenFile.IsLike(SeenFile.Distrust(seen), Album("A1", identity: "linux:10:9:60000001:0")));
        Assert.Equal((seen, unread, sampled), (SeenFile.Trust(SeenFile.Distrust(seen)), SeenFile.Trust(unread), SeenFile.Trust(SeenFile.Distrust(sampled))));
        Assert.Null(SeenFile.Distrust(null));
    }

    /// <summary>来源上已经记着换过一次、要整个都一样的，之前打开的窗口里那一份说的多半是同一部，也照着算，中间给一首改过标签的也是。说的是别的的不算，来源上没有记着的不动。</summary>
    [Fact]
    public void DoubtThatIsAlreadyRecorded_AlsoCountsForAnEarlierLook()
    {
        var (seen, tagged, other) = (Album("A1"), Album("A1"), Album("A1"));
        foreach (var size in new[] { 207, 208, 209 })
        {
            var (before, after) = (new FileStamp(size, Time).ToString(), new FileStamp(size + 100, Time).ToString());
            if (size == 207) tagged = tagged.Replace(before, after);
            other = other.Replace(before, after);
        }
        Assert.Equal(SeenFile.Distrust(seen), SeenFile.KeepDoubt(seen, SeenFile.Distrust(seen)));
        Assert.Equal(SeenFile.Distrust(seen), SeenFile.KeepDoubt(seen, SeenFile.Accept(seen)));
        Assert.Equal(SeenFile.Distrust(seen), SeenFile.KeepDoubt(seen, SeenFile.Distrust(Album()))); // 那一边没有取过样本
        Assert.Equal(SeenFile.Distrust(tagged), SeenFile.KeepDoubt(tagged, SeenFile.Distrust(seen)));
        Assert.Equal(seen, SeenFile.KeepDoubt(seen, SeenFile.Distrust(other)));
        Assert.Equal(SeenFile.Accept(Album()), SeenFile.KeepDoubt(SeenFile.Accept(Album()), SeenFile.Accept(Album()))); // 本来就要整个都一样的不动
        Assert.Equal(seen, SeenFile.KeepDoubt(seen, seen));
        Assert.Equal(seen, SeenFile.KeepDoubt(seen, null));
        Assert.Null(SeenFile.KeepDoubt(null, SeenFile.Distrust(seen)));
    }

    /// <summary>
    /// 看出换过的时候别处还记着另一份：就是那一份的、说的多半是同一部的、那时在这里的明显不是它的，都算换过。说的就是那时在这里的那一个的不算。刚看出来就放了回来的，那一份照样算。
    /// </summary>
    [Fact]
    public void RecordOfTheSamePlace_IsAlsoReplacedUnlessItIsWhatWasFound()
    {
        var (one, another, third) = (Album(), Album().Replace("60000001", "70000001"), Album());
        foreach (var size in new[] { 207, 208, 209 }) (another, third) = (another.Replace(new FileStamp(size, Time).ToString(), new FileStamp(size - 100, Time).ToString()), third.Replace(new FileStamp(size, Time).ToString(), new FileStamp(size - 150, Time).ToString()));
        Assert.NotEqual(one, another);
        Assert.True(SeenFile.IsAlsoReplaced(one, one, one));
        Assert.True(SeenFile.IsAlsoReplaced(SeenFile.Distrust(one), one, one));
        Assert.True(SeenFile.IsAlsoReplaced(one, one, null));
        Assert.False(SeenFile.IsAlsoReplaced(another, one, another));
        Assert.False(SeenFile.IsAlsoReplaced(another, one, null));
        Assert.True(SeenFile.IsAlsoReplaced(another, one, third));
    }

    /// <summary>用户核对过的逐个比，几首的大小和时间都一样时靠标识分清。一个只能抵一个，没有变过的不管先对哪一个都要对得上。</summary>
    /// <param name="what">
    /// linked 是 02 和 03 是同一个文件的两个名字（硬链接）。renumbered 是网络盘重新挂载之后编号都变了，创建时间没有变。unknown 是那时有一首没有读到标识，lost 是那时有、现在读不到了，确认不了。
    /// unclear 是 Samba 上播放过，创建时间变了，01 和 02 现在的都对得上，02 却只和 02 现在的对得上，先对 01 时不能把它占了。rounded 是在 FAT 上，编号证明不了什么，拷过去之后时间只剩两秒一格。
    /// </param>
    [Theory]
    [InlineData("", true)]
    [InlineData("renamed", true)]
    [InlineData("replaced", false)]
    [InlineData("linked", true)]
    [InlineData("linked, renamed", true)]
    [InlineData("linked, replaced", false)]
    [InlineData("renumbered", true)]
    [InlineData("unknown", true)]
    [InlineData("unknown, renumbered", true)]
    [InlineData("unknown, replaced", false)]
    [InlineData("unclear", true)]
    [InlineData("rounded", true)]
    [InlineData("lost", false)]
    [InlineData("one more", false)]
    [InlineData("one less", false)]
    public void SongsOfTheSameSizeAndTime_AreMatchedOneByOne(string what, bool expected)
    {
        var stamp = new FileStamp(200, Time.AddMilliseconds(300));
        MainFile[] then = [new("01.mp3", stamp, what.StartsWith("unknown") ? null : Song(1)), new("02.mp3", stamp, Song(2)), new("03.mp3", stamp, what.StartsWith("linked") ? Song(2) : Song(3))];
        var now = new List<MainFile> { then[1], then[2], then[0] with { Identity = Song(1) } };
        if (what.EndsWith("renamed")) now[1] = now[1] with { Path = "改过名.mp3" };
        if (what.EndsWith("replaced")) now[1] = now[1] with { Identity = Song(4) };
        if (what.EndsWith("renumbered")) now = [.. now.Select(file => file with { Identity = file.Identity!.Replace("linux:10:", "linux:10:f") })];
        if (what == "lost") now[1] = now[1] with { Identity = null };
        if (what == "unclear") now = [then[1] with { Identity = Song(2)[..^10] + "60000001:0" }, then[0] with { Identity = Song(1)[..^10] + "60000009:0" }, then[2]];
        if (what == "rounded") (then, now) = ([.. then.Select((file, i) => file with { Identity = $"win:1:{i + 1:x}:1dc0a7b20000000" })], [.. now.Select(file => file with { Stamp = new(200, Time.AddSeconds(1)), Identity = null })]);
        if (what == "one more") now.Add(new("04.mp3", stamp, Song(4)));
        if (what == "one less") now.RemoveAt(1);
        Assert.Equal(expected, SeenFile.HasSameFiles(SeenFile.Describe(Folder, Content(then)), Content(now)));

        static SourceContent Content(IReadOnlyList<MainFile> files) => new(files.Count * 200, new Dictionary<TopCategory, int> { [TopCategory.Audio] = files.Count }) { Chosen = TopCategory.Audio, MainFiles = files, Home = Shelf };
    }

    /// <summary>大小、时间和标识要一次读到。先看了大小和时间，看标识之前在原处改写成了另一首的，标识还是那一个，也不能算没有变。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FileRewrittenRightBeforeItsIdentityIsRead_IsNotStillTheSame(bool isFolder)
    {
        var folder = Directory.CreateTempSubdirectory("ninekg-test-").FullName;
        try
        {
            var song = Path.Combine(folder, "01.mp3");
            File.WriteAllText(song, "核对过的一首");
            var (path, storage) = (isFolder ? folder : song, new StorageProbe());
            var seen = SeenFile.Describe(FileIdentity.Read(path), storage.DescribeWithIdentity(path).Content);
            Assert.True(SeenFile.IsStill(seen, FileIdentity.Read(path), path, storage.Inspect));
            Assert.False(SeenFile.IsStill(seen, FileIdentity.Read(path), path, at =>
            {
                File.WriteAllText(song, "在原处改写成了另一首，长一些");
                return storage.Inspect(at);
            }));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    /// <summary>用户核对过的记下来，入了库之后去掉，别的都不动，换过的事也还记着。他看着的只是那时的样子，之后写完了的也不能替他换成现在的。</summary>
    [Fact]
    public void RecordThatTheUserAccepted_IsMarkedUntilItIsImported()
    {
        foreach (var seen in new[] { Album(), Album("A1"), Album(""), SeenFile.Distrust(Album())! })
        {
            var accepted = SeenFile.Accept(seen)!;
            Assert.Equal((false, true), (SeenFile.WasAccepted(seen), SeenFile.WasAccepted(accepted)));
            Assert.Equal((accepted, SeenFile.Trust(seen)), (SeenFile.Accept(accepted), SeenFile.Trust(accepted)));
            Assert.Equal((SeenFile.ReadIdentity(seen), SeenFile.ReadSample(seen), SeenFile.ReadCategory(seen)), (SeenFile.ReadIdentity(accepted), SeenFile.ReadSample(accepted), SeenFile.ReadCategory(accepted)));
            Assert.True(SeenFile.HasSameFiles(seen, accepted));
            Assert.True(SeenFile.WasAccepted(SeenFile.Follow(accepted, new(OtherDisk, OtherShelf)))); // 改了名的跟过去还带着
        }
        Assert.Null(SeenFile.Accept(null));

        var folder = Directory.CreateTempSubdirectory("ninekg-test-").FullName;
        try
        {
            var path = Path.Combine(folder, "A.mp3");
            File.WriteAllText(path, "还没有拷完");
            const string identity = "linux:10:5:60000005:0";
            var seen = SeenFile.Describe(identity, SourceContent.Read(path, isFolder: false));
            File.AppendAllText(path, "，写完了");
            Assert.True(SeenFile.HasOnlyGrown(seen, identity, path, _ => new(PathState.Present, IsFolder: false, identity)));
            Assert.False(SeenFile.HasOnlyGrown(SeenFile.Accept(seen), identity, path, _ => new(PathState.Present, IsFolder: false, identity)));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    /// <summary>大小和时间一点没有变，内容和取过的样本不一样的，不是登记的那一个。没有取过样本的照旧只看大小和时间。取过的、现在读不到内容的说不清，既不能说是它，也不能说换过了。</summary>
    [Theory]
    [InlineData("same", true)]
    [InlineData("other", false)]
    [InlineData("empty", false)]
    [InlineData("other, no sample", true)]
    [InlineData("other, no sample, in use", true)]
    [InlineData("other, in use", null)]
    [InlineData("same, in use", null)]
    public void FileOfTheSameSizeAndTime_IsComparedWithTheSample(string what, bool? expected)
    {
        var folder = Directory.CreateTempSubdirectory("ninekg-test-").FullName;
        try
        {
            var (path, content) = (Path.Combine(folder, "01.mp3"), "原来的一首"u8.ToArray());
            Write(content);
            const string identity = "win:1:20:1dc0a7b20000000"; // exFAT 上空出来的编号会给别的文件用
            var read = SourceContent.Read(folder, isFolder: true);
            var seen = SeenFile.Describe("win:1:40:1dc0a7b20000000", read with { MainFiles = [read.MainFiles[0] with { Identity = identity }], Print = what.Contains("no sample") ? null : ContentPrint.ReadBrief(path, content.Length) })!;
            if (what.StartsWith("other")) Write("换上的一首"u8.ToArray());
            if (what == "empty") Write(new byte[content.Length]);
            using (what.EndsWith("in use") ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None) : null)
            {
                Assert.True(SeenFile.HasSameStamp(seen, folder));
                Check(() => SeenFile.HasSameContent(seen, folder));
                Check(() => SeenFile.HasWholeContent(seen, folder, isFolder: true));
                Check(() => SeenFile.IsMovedTo(seen, folder, _ => new(PathState.Present, IsFolder: false, identity)));
                Check(() => SeenFile.IsOnlyFile(seen, identity, path));
                Check(() => SeenFile.IsStill(seen, "win:1:40:1dc0a7b20000000", folder, _ => new(PathState.Present, IsFolder: false, identity)));
            }

            void Check(Func<bool> compare)
            {
                if (expected == null) Assert.Throws<UnreadableContentException>(() => compare());
                else Assert.Equal(expected, compare());
            }

            void Write(byte[] bytes)
            {
                File.WriteAllBytes(path, bytes);
                File.SetLastWriteTimeUtc(path, Time);
            }
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    /// <summary>几段视频都一样大，旁边放着一张封面，识别之后只给视频改了名：封面本来就不记，不能当作是多出来的。</summary>
    [Fact]
    public void EpisodesOfTheSameSizeBesideACover_AreStillThereOnceRenamed()
    {
        var folder = Directory.CreateTempSubdirectory("ninekg-test-").FullName;
        try
        {
            foreach (var name in Enumerable.Range(1, 6).Select(i => $"第{i}段.mp4").Append("封面.jpg"))
            {
                File.WriteAllBytes(Path.Combine(folder, name), new byte[name == "封面.jpg" ? 1500 : 9000]);
                File.SetLastWriteTimeUtc(Path.Combine(folder, name), Time);
            }
            var seen = SeenFile.Describe("", SourceContent.Read(folder, isFolder: true));
            foreach (var file in Directory.GetFiles(folder, "*.mp4")) File.Move(file, Path.Combine(folder, "新 " + Path.GetFileName(file)));
            Assert.Null(SeenFile.FindReplacement(seen, null, folder, path => new(File.Exists(path) ? PathState.Present : PathState.Missing, IsFolder: false, null), isFirm: false));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    /// <summary>NAS 的回收站就在专辑里面：原来的歌都删掉、换成了另一张，回收站里的名字、大小和时间都没有变，不能当作还在。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SongsMovedToTheRecycleBinInside_AreNotThereAnyMore(bool hasSample)
    {
        var folder = Directory.CreateTempSubdirectory("ninekg-test-").FullName;
        try
        {
            void Write(int size)
            {
                foreach (var i in Enumerable.Range(1, 5))
                {
                    File.WriteAllBytes(Path.Combine(folder, $"{i}.mp3"), [.. Enumerable.Range(0, size - i).Select(at => (byte)(at * (size + i) % 251))]);
                    File.SetLastWriteTimeUtc(Path.Combine(folder, $"{i}.mp3"), Time);
                }
            }
            Write(9000);
            var content = SourceContent.Read(folder, isFolder: true);
            var seen = SeenFile.Describe("", hasSample ? content with { Print = ContentPrint.ReadBrief(Path.Combine(folder, "1.mp3"), 8999) } : content);
            var bin = Directory.CreateDirectory(Path.Combine(folder, "#recycle")).FullName;
            foreach (var file in Directory.GetFiles(folder)) File.Move(file, Path.Combine(bin, Path.GetFileName(file)));
            Write(8000);
            Assert.NotNull(SeenFile.FindReplacement(seen, null, folder, path => new(File.Exists(path) ? PathState.Present : PathState.Missing, IsFolder: false, null), isFirm: false));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    /// <summary>
    /// 小说旁边放着封面，代表作品的就是封面，说明不了是哪一部。只看内容来认的，怎样比都要看旁边的书：封面一模一样，书换成了大小差不多的另一本，不是它；封面比书还大的也是，不能因为封面占了大半就当成还在。
    /// 上下两本删掉了一本的还是它，只是不再一点不差。
    /// </summary>
    [Theory]
    [InlineData(90)]
    [InlineData(9000)]
    public void NovelWithACover_IsToldByTheBooksBesideIt(int cover)
    {
        var root = Directory.CreateTempSubdirectory("ninekg-test-").FullName;
        try
        {
            var (folder, elsewhere) = (Directory.CreateDirectory(Path.Combine(root, "小说")).FullName, Directory.CreateDirectory(Path.Combine(root, "空的")).FullName);
            Write("封面.jpg", cover);
            Write("上.epub", 3000);
            Write("下.epub", 2000);
            var seen = SeenFile.Describe("", SourceContent.Read(folder, isFolder: true))!;
            Check(Match.Exact);
            File.Delete(Path.Combine(folder, "下.epub"));
            Check(Match.Mostly);
            Write("上.epub", 3010);
            Check(Match.None);

            void Check(Match expected)
            {
                var (here, isIt) = (new PresentFiles(folder, isFolder: true), expected != Match.None);
                Assert.Equal(expected, SeenFile.Compare(seen, here));
                Assert.Equal((isIt, isIt, isIt), (SeenFile.HasSameStamp(seen, folder), SeenFile.HasSameContent(seen, folder), SeenFile.HasAllAndBeside(seen, here)));
                Assert.Equal(isIt, SeenFile.IsMostlyIn(seen, here, than: new(elsewhere, isFolder: true)));
                Assert.Equal(isIt ? [expected == Match.Exact] : [], SeenFile.FindOwners(null, [seen], it => it, here).Select(owner => owner.IsWhole));
            }

            void Write(string name, int size)
            {
                File.WriteAllBytes(Path.Combine(folder, name), new byte[size]);
                File.SetLastWriteTimeUtc(Path.Combine(folder, name), Time);
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    /// <summary>游戏更新过一版，程序和音乐的大小都只差一点，还像是它。音乐换成了差不多大的视频的不像。</summary>
    [Theory]
    [InlineData(".ogg", Match.Like)]
    [InlineData(".mp4", Match.None)]
    public void GameUpdatedALittle_IsOnlyAlikeWhenItsFilesAreOfTheSameKinds(string extension, object expected)
    {
        var folder = Directory.CreateTempSubdirectory("ninekg-test-").FullName;
        try
        {
            Write("Game.exe", 9000);
            for (var i = 1; i <= 3; i++) Write($"{i}.ogg", 8000 + i);
            var seen = SeenFile.Describe("", SourceContent.Read(folder, isFolder: true));
            foreach (var file in Directory.GetFiles(folder)) File.Delete(file);
            Write("Game.exe", 9100);
            for (var i = 1; i <= 3; i++) Write($"{i}{extension}", 8050 + i);
            Assert.Equal(expected, SeenFile.Compare(seen, new PresentFiles(folder, isFolder: true)));
        }
        finally { Directory.Delete(folder, recursive: true); }

        void Write(string name, int size) => File.WriteAllBytes(Path.Combine(folder, name), new byte[size]);
    }

    /// <summary>
    /// 专辑里取过样本的那一首现在正被占着：标识证明就是它的还在，说得清是另一个的、变短了的是换过了，别的说不清。
    /// </summary>
    [Theory]
    [InlineData("same", 0, true)]
    [InlineData("unclear", 0, null)]
    [InlineData("unclear", 100, null)] // 还在接着写
    [InlineData("unclear", -100, false)]
    [InlineData("another", 0, false)]
    [InlineData("another", 100, false)]
    public void AlbumWhoseSampledSongIsInUse_IsJudgedByItsIdentityAndSize(string identity, int more, bool? expected)
    {
        var album = Directory.CreateTempSubdirectory("ninekg-test-").FullName;
        try
        {
            var song = Path.Combine(album, "01.mp3");
            File.WriteAllBytes(song, new byte[200 + more]);
            File.SetLastWriteTimeUtc(song, Time);
            var now = identity switch { "same" => Song(1), "unclear" => "linux:10:999:60000001:0", _ => "linux:10:999:60000099:0" };
            var seen = SeenFile.Describe("", new SourceContent(200, new Dictionary<TopCategory, int> { [TopCategory.Audio] = 1 }) { MainFiles = [new("01.mp3", new FileStamp(200, Time), Song(1))], Alike = 1, Print = "A1-B2-C3-D4" });
            using (new FileStream(song, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.Equal(expected, SeenFile.HasStayed(seen, null, album, _ => new FoundFile(PathState.Present, IsFolder: false, now), isFirm: false));
        }
        finally { Directory.Delete(album, recursive: true); }
    }

    /// <summary>两次记下的大小和时间一样、样本不一样，就是换过了。一样长的不止一个、又换了名字的，取的可能不是同一个的，说不清。有一次没有取到的也说不清。</summary>
    [Fact]
    public void SamplesTakenAtDifferentTimes_TellWhetherTheFileWasReplaced()
    {
        const string one = "A1-B2-C3-D4", other = "E5-F6-A7-B8", retagged = "E5-B2-C3-B8";
        Assert.True(SeenFile.IsReplacedBy(Album(one), Album(other)));
        Assert.True(SeenFile.IsReplacedBy(Album(one), Album(other, prefix: "第一张 ")));
        foreach (var it in new[] { Album(one), Album(retagged), Album(""), Album(), null }) Assert.False(SeenFile.IsReplacedBy(Album(one), it));
        Assert.True(SeenFile.IsReplacedBy(Twins(one, "a"), Twins(other, "a")));
        Assert.False(SeenFile.IsReplacedBy(Twins(one, "a"), Twins(other, "b")));
    }

    /// <summary>磁盘上现在读不了，只能看两次记下的。写长了的可能还没有拷完，标识说得清是另一个的、变短了的都是换过了。</summary>
    [Theory]
    [InlineData("grown", false)]
    [InlineData("grown, another number", true)]
    [InlineData("shorter", true)]
    [InlineData("shorter, same number", false)] // 裁掉了一段
    [InlineData("same, another number", true)]
    [InlineData("same sample, another number", false)] // 照原来的时间拷出来的一份，内容就是它
    [InlineData("a folder", true)]
    public void SongSeenTwice_TellsWhetherItWasReplaced(string what, bool expected)
    {
        string number = what.EndsWith("number") ? Song(1) : "", its = what.Contains("another") ? "linux:10:999:60000099:0" : number;
        const string sample = "A1-B2-C3-D4";
        var later = what == "a folder" ? Album() : Single(its, what.StartsWith("same sample") ? sample : "", what.StartsWith("grown") ? 300 : what.StartsWith("shorter") ? 100 : 200);
        Assert.Equal(expected, SeenFile.IsReplacedBy(Single(number, sample), later));
        if (what == "a folder") Assert.True(SeenFile.IsReplacedBy(later, Single(number, "")));
    }

    /// <summary>同上，说的是专辑。最大的那一首变了，别的大部分还在的不算。每一首的名字、大小和时间都碰巧一样的，标识说得清是另外几首的也是换过了。</summary>
    [Theory]
    [InlineData("the longest one retagged", false)]
    [InlineData("the longest one deleted", false)]
    [InlineData("the longest one deleted, renumbered", false)] // 也可能是换成了短一点、少一首的，说不清
    [InlineData("the longest one restored", false)] // 大小和时间一样，编号换了
    [InlineData("still being copied", false)]
    [InlineData("other songs", true)]
    [InlineData("other songs, same names", true)]
    [InlineData("other songs, all alike", true)]
    public void AlbumSeenTwice_TellsWhetherItWasReplaced(string what, bool expected)
    {
        (string, int, string?)[] songs = [("01.mp3", 100, Song(1)), ("02.mp3", 90, Song(2)), ("03.mp3", 80, Song(3))];
        (string, int, string?)[] later = what switch
        {
            "the longest one retagged" => [("02.mp3", 90, Song(2)), ("03.mp3", 80, Song(3)), ("01.mp3", 70, Song(7))],
            "the longest one deleted" => songs[1..],
            "the longest one deleted, renumbered" => [("01.mp3", 90, null), ("02.mp3", 80, null)],
            "the longest one restored" => [("01.mp3", 100, Song(7)), .. songs[1..]],
            "still being copied" => [("01.mp3", 300, null), ("02.mp3", 200, null)],
            "other songs" => [("序曲.mp3", 130, Song(7)), ("终曲.mp3", 120, Song(8))],
            "other songs, same names" => [("01.mp3", 95, Song(7)), ("02.mp3", 85, Song(8)), ("03.mp3", 75, Song(9))],
            _ => [("01.mp3", 100, Song(7)), ("02.mp3", 90, Song(8)), ("03.mp3", 80, Song(9))]
        };
        Assert.Equal(expected, SeenFile.IsReplacedBy(Songs(songs), Songs(later)));

        static string Songs((string Name, int Size, string? Identity)[] songs) => SeenFile.Describe(Folder, new SourceContent(songs.Sum(song => song.Size), new Dictionary<TopCategory, int> { [TopCategory.Audio] = songs.Length })
        {
            MainFiles = [.. songs.Select(song => new MainFile(song.Name, new FileStamp(song.Size, Time), song.Identity))]
        })!;
    }

    // 单独的一首
    private static string Single(string identity, string print, int size = 200) => SeenFile.Describe(identity, new SourceContent(size, new Dictionary<TopCategory, int>()) { MainFiles = [new("", new FileStamp(size, Time))], Home = Shelf, Alike = 1, Print = print })!;

    // 两首一样长
    private static string Twins(string print, string name, int size = 200) => SeenFile.Describe("", new SourceContent(400, new Dictionary<TopCategory, int> { [TopCategory.Audio] = 2 })
    {
        MainFiles = [new($"{name}1.mp3", new FileStamp(size, Time)), new($"{name}2.mp3", new FileStamp(200, Time))],
        Alike = 2,
        Print = print
    })!;

    /// <summary>
    /// 取不到样本的时候留着以前取的，最大的那个的标识也照以前的，别的照现在的。标识说得清是另一个的、最大的那个变过的不留。
    /// 换了名字的，一样长的只有它一个就还是它，不止一个的不知道是哪一个，里面还是那些的时候整个照以前的。用户点了之后又写长了的也整个照那时的，变短了的、后来放进来的另一首更长的不是。
    /// </summary>
    [Fact]
    public void SampleThatCannotBeTaken_IsKeptFromBefore()
    {
        const string sampled = "A1-B2-C3-D4", unclear = "linux:10:999:60000001:0", another = "linux:10:999:60000099:0";
        var before = Album(sampled);
        Assert.Equal(before, SeenFile.KeepSample(Album(""), before));
        Assert.Equal(before, SeenFile.KeepSample(Album("", identities: [unclear, Song(2), Song(3)]), before));
        foreach (var useless in new[] { null, "没有记过里面有什么", Album(), Album("") })
            Assert.Equal(Album(sampled, identity: OtherDisk, identities: [Song(1), unclear, null]), SeenFile.KeepSample(Album("", identity: OtherDisk, identities: [null, unclear, null]), useless, before));
        var renamed = SeenFile.KeepSample(Album("", prefix: "第一张 "), before);
        Assert.Equal(("第一张 01, 歌|曲.mp3", sampled), (SeenFile.ReadLargest(renamed)!.Value.Name, SeenFile.ReadSample(renamed)));

        var unread = Album("", identities: [another, Song(2), Song(3)]);
        Assert.Equal(unread, SeenFile.KeepSample(unread, before));
        Assert.Equal(Album("E5"), SeenFile.KeepSample(Album("E5"), before)); // 取到了
        Assert.Equal(Album(), SeenFile.KeepSample(Album(), before)); // 后台识别的，没有要取
        Assert.Null(SeenFile.KeepSample(null, before));

        Assert.Equal(Twins(sampled, "a"), SeenFile.KeepSample(Twins("", "a"), Twins(sampled, "a")));
        Assert.Equal(Twins(sampled, "a"), SeenFile.KeepSample(Twins("", "b"), Twins(sampled, "a")));
        foreach (var (name, size, isKept) in new[] { ("a", 300, true), ("b", 300, false), ("a", 100, false) }) Assert.Equal(isKept ? Twins(sampled, "a") : Twins("", name, size), SeenFile.KeepSample(Twins("", name, size), Twins(sampled, "a")));
        Assert.Equal(Twins("", "b", 300), SeenFile.KeepSample(Twins("", "b", 300), null, Twins(sampled, "a"))); // 以前登记的

        // 库里原来的那一部跟过来的，在这里没有取过的也留着。里面变过、没有取过的不知道一样长的有几个
        Assert.Equal(before, SeenFile.Inherit(Album(), before));
        Assert.Equal(before, SeenFile.Inherit(Album(""), before));
        Assert.Equal(Album("E5"), SeenFile.Inherit(Album("E5"), before));
        Assert.Equal(Album(prefix: "第一张 "), SeenFile.Inherit(Album(prefix: "第一张 "), before));
        Assert.Equal(Album(), SeenFile.Inherit(Album(), Album("")));
        Assert.Null(SeenFile.Inherit(null, before));

        Assert.Equal(Single(Song(1), sampled), SeenFile.KeepSample(Single(unclear, ""), Single(Song(1), sampled)));
        Assert.Equal(Single(another, ""), SeenFile.KeepSample(Single(another, ""), Single(Song(1), sampled)));
        // 又写长了的，标识能证明还是它的照现在的：不用请用户核对，直接入库，记着的大小要对
        Assert.Equal(Single(Song(1), "", 300), SeenFile.KeepSample(Single(Song(1), "", 300), Single(Song(1), sampled)));
        Assert.Equal(Single("", sampled), SeenFile.KeepSample(Single("", "", 300), Single("", sampled)));
        // 单独的一首放进了文件夹里，又搬了出来
        string Only(string identity, string print) => SeenFile.Describe(Folder, new SourceContent(200, new Dictionary<TopCategory, int> { [TopCategory.Audio] = 1 }) { MainFiles = [new("01.mp3", new FileStamp(200, Time), identity)], Home = Shelf, Alike = 1, Print = print })!;
        Assert.Equal((sampled, Song(1)), (SeenFile.ReadSample(SeenFile.Inherit(Only(Song(1), ""), Single(Song(1), sampled))), SeenFile.ReadLargest(SeenFile.Inherit(Only(Song(1), ""), Single(Song(1), sampled)))!.Value.File.Identity));
        Assert.Equal(Single(Song(1), sampled), SeenFile.Inherit(Single(Song(1), ""), Only(Song(1), sampled)));
    }

    /// <summary>大小和时间都没有变，只有开头、结尾的样本不一样的，是改过标签。中间的两段没有取到、自己就一模一样的说明不了什么。</summary>
    [Theory]
    [InlineData("A-B-C-D", "A-B-C-D", true)]
    [InlineData("A-B-C-D", "X-B-C-Y", true)]
    [InlineData("A-B-C-D", "A-X-C-D", false)]
    [InlineData("A-B-B-D", "X-B-B-D", false)]
    [InlineData("A--C-D", "X--C-D", false)]
    [InlineData("A-B", "X-B", false)]
    [InlineData("A-B-C-D", "A", false)]
    [InlineData("A-B-C-D", "", null)]
    [InlineData(null, "A-B-C-D", null)]
    public void TagsAtBothEnds_DoNotMakeItAnotherFile(string? then, string? now, bool? expected) => Assert.Equal(expected, ContentPrint.IsStill(then, now));

    /// <summary>两次在同一个文件夹里看到的，光看记下的能不能确认里面还是那些。</summary>
    [Theory]
    [InlineData("same", true)]
    [InlineData("other songs", false)] // 名字、大小和时间都一样，标识是另外几首
    [InlineData("one other song", false)]
    [InlineData("unknown songs", true)] // 那时没能读到标识，没有对不上的
    [InlineData("other sample", false)]
    [InlineData("same sample", true)]
    [InlineData("same sample, no identity", true)]
    [InlineData("no sample, no identity", false)]
    [InlineData("same sample, other songs", false)]
    public void AlbumSeenTwice_IsOnlyTheSameWhenNothingContradictsIt(string what, bool expected)
    {
        var (identity, one) = (what.Contains("no identity") ? "" : Folder, what.StartsWith("no") || !what.Contains("sample") ? null : "A1-B2");
        string?[] songs = what.Contains("no identity") ? [null, null, null] : [Song(1), Song(2), Song(3)];
        string?[] others = what.Contains("other songs") ? [Song(4), Song(5), Song(6)] : what == "one other song" ? [Song(1), Song(5), Song(3)] : what == "unknown songs" ? [null, null, null] : songs;
        Assert.Equal(expected, SeenFile.IsSame(Album(one, identity, "", songs), Album(what == "other sample" ? "A1-C3" : one, identity, "", others)));
    }
}
