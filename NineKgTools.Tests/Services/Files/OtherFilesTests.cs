using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Files;

namespace NineKgTools.Tests.Services.Files;

/// <summary>同一种格式里最长的十首之外的，用户核对过的也要一个都没有变，见 <see cref="OtherFiles"/>。</summary>
public sealed class OtherFilesTests
{
    private const string Folder = "linux:10:1:60000001:0", Shelf = "linux:10:2:60000002:0";
    private static readonly DateTime Time = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

    private static MainFile Song(int i, string? identity = null) => new($"{i:00}.mp3", new FileStamp(200 - i, Time.AddMilliseconds(i)), identity ?? $"linux:10:{100 + i:x}:6000000{i:x}:0");

    private static OtherFiles Of(params MainFile[] files) => OtherFiles.Of(files)!;

    /// <summary>一张专辑，照大小挑出最长的十首，剩下的另放。</summary>
    private static SourceContent Album(IEnumerable<MainFile> songs)
    {
        var all = songs.OrderByDescending(song => song.Stamp.Size).ThenBy(song => song.Path, StringComparer.Ordinal).ToArray();
        return new(2000, new Dictionary<TopCategory, int> { [TopCategory.Audio] = all.Length }) { Chosen = TopCategory.Audio, MainFiles = all[..10], Rest = all[10..], Home = Shelf };
    }

    /// <summary>十三首里最短的三首，大小、时间和标识要是同一个文件的才算没有变。</summary>
    /// <param name="what">
    /// renumbered 是网络盘重新挂载之后编号都变了，创建时间没有变。played 是 Samba 上播放过一首，创建时间变了。both 是两样都变了的一首。unread 是现在有一首读不到标识，unknown 是那时就有一首读不到，
    /// unknown, replaced 是那时有一首读不到、之后另一首又换掉了。traded 是两首在原处改写过，长短对调了，swapped 是只有名字对调了。
    /// tied 是第十首和第十一首一样大，改了名之后挑进最长的十首里的换成了另一首。
    /// </param>
    /// <param name="isFirm">标识自己不会变的磁盘，不一样的就是另一个。</param>
    [Theory]
    [InlineData("", true, true)]
    [InlineData("renamed", true, true)]
    [InlineData("rewritten", true, false)]
    [InlineData("rewritten", false, false)]
    [InlineData("one more", false, false)]
    [InlineData("one less", false, false)]
    [InlineData("renumbered", true, false)]
    [InlineData("renumbered", false, true)]
    [InlineData("played", true, false)]
    [InlineData("played", false, true)]
    [InlineData("both", true, false)]
    [InlineData("both", false, false)]
    [InlineData("unread", true, false)]
    [InlineData("unread", false, false)]
    [InlineData("unknown", true, true)]
    [InlineData("unknown", false, true)]
    [InlineData("unknown, replaced", true, false)]
    [InlineData("unknown, replaced", false, false)]
    [InlineData("traded", true, false)]
    [InlineData("traded", false, false)]
    [InlineData("swapped", true, true)]
    [InlineData("swapped", false, true)]
    [InlineData("tied", true, true)]
    [InlineData("tied", false, true)]
    [InlineData("tied, replaced", true, false)]
    public void SongsBeyondTheLongest_AreComparedOneByOne(string what, bool isFirm, bool expected)
    {
        var songs = Enumerable.Range(1, 13).Select(i => Song(i)).ToArray();
        if (what.StartsWith("tied")) songs[10] = songs[10] with { Stamp = songs[9].Stamp };
        var (then, now) = (songs.ToArray(), songs.ToArray());
        const string another = "linux:10:77:70000009:0";
        switch (what)
        {
            case "renamed": now[11] = now[11] with { Path = "改过名.mp3" }; break;
            case "rewritten": now[11] = now[11] with { Stamp = new(50, Time) }; break;
            case "one more": now = [.. now, Song(14)]; break;
            case "one less": now = now[..12]; break;
            case "renumbered": now = [.. now.Select((song, i) => song with { Identity = $"linux:10:{500 + i:x}:6000000{i + 1:x}:0" })]; break;
            case "played": now[11] = now[11] with { Identity = $"linux:10:{112:x}:70000009:0" }; break;
            case "both": now[11] = now[11] with { Identity = another }; break;
            case "unread": now[11] = now[11] with { Identity = null }; break;
            case "unknown": then[12] = then[12] with { Identity = null }; break;
            case "unknown, replaced": (then[12], now[11]) = (then[12] with { Identity = null }, now[11] with { Identity = another }); break;
            case "traded": (now[11], now[12]) = (now[11] with { Stamp = now[12].Stamp }, now[12] with { Stamp = now[11].Stamp }); break;
            case "swapped": (now[11], now[12]) = (now[11] with { Path = now[12].Path }, now[12] with { Path = now[11].Path }); break;
            case "tied": now[9] = now[9] with { Path = "Z.mp3" }; break;
            case "tied, replaced": (now[9], now[10]) = (now[9] with { Path = "Z.mp3" }, now[10] with { Identity = another }); break;
        }
        Assert.Equal(expected, SeenFile.HasSameFiles(SeenFile.Describe(Folder, Album(then)), Album(now), isFirm ? Folder : null));
    }

    /// <summary>NTFS 上编号就说得清是哪一个。换上来的会沿用原来那个名字的创建时间，只有创建时间一样的不算没有变。FAT 上改过名的编号会变，创建时间一样就算。</summary>
    [Theory]
    [InlineData("500020000", "600020000", false)]
    [InlineData("40", "60", true)]
    public void SongThatInheritedTheCreationTime_IsAnotherOnlyWhereNumbersAreReliable(string before, string after, bool expected)
    {
        var songs = Enumerable.Range(1, 11).Select(i => Song(i, $"win:1:{(before.Length > 5 ? "50002000" : "8")}{i:x}:1dc0a7b20000000")).ToArray();
        var (then, now) = (songs.ToArray(), songs.ToArray());
        (then[10], now[10]) = (Song(11, $"win:1:{before}:1dc0a7b20000000"), Song(11, $"win:1:{after}:1dc0a7b20000000"));
        Assert.Equal(expected, SeenFile.HasSameFiles(SeenFile.Describe("win:1:700020000:1", Album(then)), Album(now)));
        Assert.True(SeenFile.HasSameFiles(SeenFile.Describe("win:1:700020000:1", Album(then)), Album(then)));
    }

    /// <summary>没有读过标识的合起来记着，也要一个不多一个不少。第十首和第十一首一样大，改了名之后换了一首也认得出来。</summary>
    [Theory]
    [InlineData("", true)]
    [InlineData("tied", true)]
    [InlineData("rewritten", false)]
    [InlineData("one more", false)]
    [InlineData("one less", false)]
    public void SongsWithoutIdentities_AreComparedTogether(string what, bool expected)
    {
        var songs = Enumerable.Range(1, 13).Select(i => Song(i) with { Identity = i > 10 ? null : Song(i).Identity }).ToArray();
        if (what == "tied") songs[10] = songs[10] with { Stamp = songs[9].Stamp };
        var now = songs.Select((song, i) => Song(i + 1) with { Stamp = song.Stamp }).ToArray(); // 用户核对的时候都读
        if (what == "tied") now[9] = now[9] with { Path = "Z.mp3" };
        if (what == "rewritten") now[11] = now[11] with { Stamp = new(50, Time) };
        if (what == "one more") now = [.. now, Song(14)];
        if (what == "one less") now = now[..12];
        Assert.Equal(expected, SeenFile.HasSameFiles(SeenFile.Describe(Folder, Album(songs)), Album(now), Folder));
    }

    /// <summary>
    /// 同一个位置上看出换过一首短的，别的窗口里打开着的也算换过，哪怕那边看的时候还没有封面、大小合计不一样。说的就是那时在这里的那一份的不算。
    /// </summary>
    [Fact]
    public void ShortSongSeenToBeReplaced_IsAlsoReplacedForTheOtherWindows()
    {
        var songs = Enumerable.Range(1, 12).Select(i => Song(i)).ToArray();
        string See(IEnumerable<MainFile> these, long size = 2000) => SeenFile.Describe(Folder, Album(these) with { Size = size })!;
        var (then, withCover) = (See(songs), See(songs, 2500));
        MainFile[] now = [.. songs[..10], songs[10] with { Identity = "linux:10:ff:6fffffff:0" }, songs[11]];
        Assert.True(SeenFile.IsAlsoReplaced(withCover, then, See(now)));
        Assert.True(SeenFile.IsAlsoReplaced(withCover, then, See(now[..11])));
        Assert.False(SeenFile.IsAlsoReplaced(See(now, 2500), then, See(now)));
        // 有一边没有读标识的只看大小和时间
        MainFile[] Unread(MainFile[] these) => [.. these[..10], .. these[10..].Select(song => song with { Identity = null })];
        Assert.False(SeenFile.IsAlsoReplaced(See(Unread(now), 2500), then, See(now)));
        Assert.True(SeenFile.IsAlsoReplaced(See(Unread(songs[..11]), 2500), then, See(now)));
    }

    /// <summary>
    /// 大小一样、时间差不到两秒也对得上的（FAT 只记到两秒），要一对一对得都有着落：游戏里不用比的数据文件不能占了一首歌的位置，不然那一首就成了多出来的。没有标识、合起来记的，也要先对上时间一点不差的。
    /// </summary>
    /// <param name="count">各有几个。多的合起来记。</param>
    /// <param name="step">不同的几种差多大。为 0 时大小也一样。</param>
    [Theory]
    [InlineData(20, 0)]
    [InlineData(70, 1)]
    public void FilesOfAboutTheSameTime_AreEachMatchedOnce(int count, int step)
    {
        MainFile File(string name, int seconds, long size = 500) => new(name, new FileStamp(size, new DateTime(2026, 1, 2, 3, 4, seconds, DateTimeKind.Utc)));
        SourceContent Game(IEnumerable<MainFile> files) => ReadGame([.. files, new("main.pak", new FileStamp(80000, Time))]);
        MainFile[] files = [File("e01.ogg", 1, size: 400), .. Enumerable.Range(1, count).SelectMany(i => new[] { File($"a{i:00}.dat", i % 2), File($"b{i:00}.ogg", i % 2, 500 + step), File($"c{i:00}.png", i % 3, 500 - step) })];
        var seen = SeenFile.Describe("", Game(files));
        Assert.True(SeenFile.HasSameFiles(seen, Game(files)));
        Assert.True(SeenFile.HasSameFiles(seen, Game([.. files[..^1], files[^1] with { Path = "0 改了名.png" }])));
        Assert.True(SeenFile.HasSameFiles(seen, Game([.. files, File("存档.sav", 1)])));
        Assert.False(SeenFile.HasSameFiles(seen, Game([.. files, File("d01.ogg", 1, size: 510)])));
        Assert.False(SeenFile.HasSameFiles(seen, Game(files[1..])));
        MainFile[] alike = [.. files.Select(file => file with { Stamp = new(500, Time) })]; // 解压出来的，几种都一样大、时间也一样
        Assert.True(SeenFile.HasSameFiles(SeenFile.Describe("", Game(alike)), Game(alike)));
    }

    /// <summary>照这些写一个文件夹再读，挑出来的和平时一样。里面都没有标识。</summary>
    private static SourceContent ReadGame(IEnumerable<MainFile> files)
    {
        var folder = Directory.CreateTempSubdirectory("ninekg-test-").FullName;
        try
        {
            foreach (var file in files.Append(new("Game.exe", new FileStamp(90000, Time))))
            {
                var path = Path.Combine(folder, file.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using (var stream = File.Create(path)) stream.SetLength(file.Stamp.Size);
                File.SetLastWriteTimeUtc(path, file.Stamp.Modified);
            }
            return SourceContent.Read(folder, isFolder: true);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    /// <summary>游戏玩过一次多出来一点不算变过，放进来补丁、换掉数据文件的算。存档、数据文件只记了最大的几个，没有记的本来就在，不能当成多出来的。</summary>
    /// <param name="what">
    /// caches 是第一次运行生成了几百个小文件。saves 是多了几个存档。renamed 是一样大的数据文件改了名，没有记的那一个挑到了前面，many kinds 是种类很多、每种都没有记全的。
    /// screenshot 是拷进来一张很久以前的大图，screenshots 是新截了几张小图，图多的合起来记着，renamed 也是一样大的改了名。patch 是放进来一个补丁，swapped 是换掉了一个没有记的数据文件，换上来的更大。movie、program 是放进来的不是玩出来的。
    /// </param>
    [Theory]
    [InlineData("caches", true)]
    [InlineData("saves", true)]
    [InlineData("renamed", true)]
    [InlineData("renamed, many kinds", true)]
    [InlineData("screenshot", true)]
    [InlineData("screenshots", true)]
    [InlineData("screenshots, renamed", true)]
    [InlineData("patch", false)]
    [InlineData("swapped", false)]
    [InlineData("movie", false)]
    [InlineData("program", false)]
    public void FilesAddedToAGame_AreAChangeUnlessTheyComeFromPlaying(string what, bool expected)
    {
        MainFile File(string name, long size, int days = 0) => new(name, new FileStamp(size, Time.AddDays(days)));
        MainFile[] data = [.. Enumerable.Range(1, 12).Select(i => File($"数据/{i:00}.pak", what == "renamed" ? 50000 : 60000 - i * 1000, -i))], pictures = [.. Enumerable.Range(1, 70).Select(i => File($"图/{i:00}.png", what.EndsWith("renamed") ? 900 : 900 + i, -i))];
        if (what.EndsWith("many kinds")) (data, pictures) = ([.. Enumerable.Range(1, 40).Select(i => File($"数据/{i:00}.{"abcd"[(i - 1) / 10]}", 50000, -i))], []);
        MainFile[] game = [.. data, .. pictures], now = what switch
        {
            "caches" => [.. game, .. Enumerable.Range(1, 300).Select(i => File($"cache/{i}.dat", 100, 1))],
            "saves" => [.. game, File("save/1.sav", 2000, 1), File("save/2.sav", 2000, 2), File("save/system.bin", 300, 2)],
            "renamed" => [data[0] with { Path = "数据/Z.pak" }, .. game[1..]],
            "renamed, many kinds" => [data[0] with { Path = "数据/Z.a" }, .. game[1..]],
            "screenshot" => [.. game, File("图/以前的.png", 4000, -400)],
            "screenshots" => [.. game, File("截图/1.png", 500, 1), File("截图/2.png", 500, 1)],
            "screenshots, renamed" => [.. data, pictures[0] with { Path = "图/Z.png" }, .. pictures[1..], File("截图/1.png", 500, 1)],
            "patch" => [.. game, File("补丁.pak", 55000, 1)],
            "swapped" => [.. game.Where(file => file.Path != "数据/12.pak"), File("补丁.pak", 55500, 1)],
            "movie" => [.. game, File("片头.mp4", 100, 1)],
            _ => [.. game, File("patch.exe", 100, 1)]
        };
        Assert.Equal(expected, SeenFile.HasSameFiles(SeenFile.Describe("", ReadGame(game)), ReadGame(now)));
    }

    /// <summary>
    /// 大小、时间碰巧都一样、又没有标识的：没有记下来的存档改名之后挑到了前面，不能占了启动程序的位置，不然启动程序就成了多出来的，拷过之后时间只剩两秒一格的也一样；一首歌删掉了，旁边不用比的数据文件不能抵它。
    /// </summary>
    [Fact]
    public void FilesThatDoNotCount_DoNotStandForThoseThatDo()
    {
        MainFile File(string name, long size = 500, int later = 0) => new(name, new FileStamp(size, Time.AddSeconds(later)));
        SourceContent Game(MainFile[] main, MainFile[] rest) => new(90000, new Dictionary<TopCategory, int> { [TopCategory.Game] = 1 }) { Chosen = TopCategory.Game, MainFiles = main, Rest = rest };
        Assert.True(SeenFile.HasSameFiles(SeenFile.Describe("", Game([File("a.exe")], [File("b.sav")])), Game([File("b.sav")], [File("改了名.exe")])));
        Assert.True(SeenFile.HasSameFiles(SeenFile.Describe("", Game([File("a.exe")], [File("b.sav")])), Game([File("b.sav", later: 1)], [File("改了名.exe", later: 1)])));
        Assert.False(SeenFile.HasSameFiles(SeenFile.Describe("", Game([File("a.exe", 600)], [File("b.ogg"), File("c.dat")])), Game([File("a.exe", 600)], [File("c.dat")])));
        // 新截的一张图碰巧和原来的一首歌一样大、时间也一样，多出来的是图，不是歌
        Assert.True(SeenFile.HasSameFiles(SeenFile.Describe("", Game([File("a.exe", 600)], [File("b.ogg")])), Game([File("a.exe", 600)], [File("a.png"), File("b.ogg")])));
    }

    /// <summary>少了一个，旁边碰巧大小、时间都一样的另一类不能顶替它，一个个记的和合起来记的都是。同一类的跨过第十个改了名的，还是它。</summary>
    [Theory]
    [InlineData(TopCategory.Audio, "02.mp3", "cover.jpg")]
    [InlineData(TopCategory.Audio, "特典.zip", "台本.pdf")]
    [InlineData(TopCategory.Unknown, "02.zip", "作品.nfo")]
    [InlineData(TopCategory.Game, "02.dll", "截图.png")]
    [InlineData(TopCategory.Game, "bgm.ogg", "片头.mp4")]
    public void FileOfAnotherKind_DoesNotStandForTheOneThatIsGone(TopCategory category, string lost, string alike)
    {
        MainFile File(string name, long size) => new(name, new FileStamp(size, Time));
        var extension = category switch { TopCategory.Audio => ".mp3", TopCategory.Game => ".exe", _ => ".zip" };
        var isMain = lost.StartsWith("02");
        SourceContent See(MainFile[] main, MainFile[] rest) => new(90000, new Dictionary<TopCategory, int> { [category] = 1 }) { Chosen = category, MainFiles = main, Rest = rest };
        foreach (var many in new[] { 0, OtherFiles.Few + 1 })
        {
            MainFile[] others = [.. Enumerable.Range(1, many).Select(i => File($"旁边/{i:00}.ogg", 100 + i))];
            var seen = SeenFile.Describe("", See([File("01" + extension, 900), .. isMain ? new[] { File(lost, 500) } : []], [.. isMain ? [] : new[] { File(lost, 500) }, File(alike, 500), .. others]));
            Assert.True(SeenFile.HasSameFiles(seen, See([File("01" + extension, 900), .. isMain ? new[] { File(lost, 500) } : []], [.. isMain ? [] : new[] { File(lost, 500) }, File(alike, 500), .. others])));
            Assert.False(SeenFile.HasSameFiles(seen, See([File("01" + extension, 900)], [File(alike, 500), .. others])));
            if (isMain) Assert.True(SeenFile.HasSameFiles(seen, See([File("01" + extension, 900)], [File("改了名" + Path.GetExtension(lost), 500), File(alike, 500), .. others])));
            // 换成了大小、时间都一样的另一类，合起来记着的也看得出来
            var with = SeenFile.Describe("", See([File("01" + extension, 900)], [File("附赠.mp4", 500), .. others]));
            Assert.True(SeenFile.HasSameFiles(with, See([File("01" + extension, 900)], [File("改了名.mp4", 500), .. others])));
            Assert.False(SeenFile.HasSameFiles(with, See([File("01" + extension, 900)], [File("附赠.wav", 500), .. others])));
        }
    }

    /// <summary>说的就是那时在这里的那一份的不算换过，列出来的先后不一样也还是那一份。</summary>
    [Fact]
    public void SameSongsListedInAnotherOrder_AreTheSame()
    {
        var songs = Enumerable.Range(1, 16).Select(i => Song(i)).ToArray();
        string See(IEnumerable<MainFile> rest) => SeenFile.Describe(Folder, Album(songs) with { Rest = [.. rest] })!;
        Assert.Equal(See(songs[10..]), See(songs[10..].Reverse()));
        Assert.True(OtherFiles.AreSame(OtherFiles.Of(songs[10..]), OtherFiles.Of(songs[10..].Reverse().Select(song => song with { Path = "改了名 " + song.Path })))); // 叫什么名字不管
        Assert.False(SeenFile.IsAlsoReplaced(See(songs[10..]), "win:1:1:1||Audio|1|1:1||另一张.mp3", See(songs[10..].Reverse())));
    }

    /// <summary>标识要一个个去读，多的时候慢：识别时五十首以内才读，用户核对的时候多一些也读，再多的只看大小和修改时间。入了库的不留着那么多。</summary>
    [Fact]
    public void IdentitiesOfManySongs_AreOnlyReadWhenTheUserChecksThem()
    {
        var folder = Directory.CreateTempSubdirectory("ninekg-test-").FullName;
        try
        {
            var storage = new StorageProbe();
            void Add(int from, int to) { for (var i = from; i <= to; i++) File.WriteAllText(Path.Combine(folder, $"{i}.mp3"), new string('。', i)); }
            string See(bool isWhole) => storage.DescribeWithIdentity(folder, isWhole).FileKey ?? SeenFile.Describe(FileIdentity.Read(folder), storage.DescribeWithIdentity(folder, isWhole).Content)!;
            bool HasIdentities(bool isWhole) => storage.DescribeWithIdentity(folder, isWhole).Content!.Rest.Any(file => file.Identity != null);
            if (FileIdentity.Read(folder) == null) return; // 不提供标识的存储

            Add(1, 10 + OtherFiles.Few);
            Assert.Equal((true, true), (HasIdentities(isWhole: false), HasIdentities(isWhole: true)));
            Add(11 + OtherFiles.Few, 11 + OtherFiles.Few);
            Assert.Equal((false, true), (HasIdentities(isWhole: false), HasIdentities(isWhole: true)));
            Assert.True(SeenFile.HasSameFiles(See(isWhole: false), storage.DescribeWithIdentity(folder, isWhole: true).Content!)); // 那时没有读过的只比大小和时间
            Assert.False(SeenFile.HasSameFiles(See(isWhole: true), storage.DescribeWithIdentity(folder).Content!)); // 核对的时候标识证明得了，现在读不到了的确认不了
            Assert.Equal(See(isWhole: false), SeenFile.Trust(SeenFile.Accept(See(isWhole: true))));
            Add(12 + OtherFiles.Few, 11 + OtherFiles.Many);
            Assert.Equal((false, false), (HasIdentities(isWhole: false), HasIdentities(isWhole: true)));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    /// <summary>同上，游戏里不用比的（存档、日志）再多也不影响要比的，它们自己的不用读。</summary>
    [Fact]
    public void ManySavesInAGame_DoNotKeepTheOthersFromBeingIdentified()
    {
        var folder = Directory.CreateTempSubdirectory("ninekg-test-").FullName;
        try
        {
            if (FileIdentity.Read(folder) == null) return; // 不提供标识的存储
            void Add(string extension, int count) { for (var i = 1; i <= count; i++) File.WriteAllText(Path.Combine(folder, $"{i}{extension}"), new string('。', i)); }
            Add(".exe", 1);
            Add(".png", 13);
            Add(".sav", 20 + OtherFiles.Few);
            var rest = new StorageProbe().DescribeWithIdentity(folder).Content!.Rest;
            Assert.Equal((3, true), (rest.Count(file => file.Path.EndsWith(".png")), rest.Count(file => file.Path.EndsWith(".sav")) > OtherFiles.Few - 1));
            Assert.All(rest, file => Assert.Equal(file.Path.EndsWith(".png"), file.Identity != null));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    /// <summary>
    /// 旁边放着一模一样的说明、广告的两部，光看两次记下的也分得清：不能把这一部的候选、移除过的事算到另一部上。压缩包写完了、又多了一卷的，大部分还在，可能是同一部。
    /// </summary>
    /// <param name="what">other 是另一部，shifted 是每一卷都换过了，正好和下一卷原来一样大，more 是多了一卷，cover 是只多了一张封面，notes 是说明多了三页，它们一模一样就够了，旁边的不用看。</param>
    [Theory]
    [InlineData("", 3, true, true)]
    [InlineData("other", 3, false, false)]
    [InlineData("shifted", 3, false, false)]
    [InlineData("shifted", 70, false, false)]
    [InlineData("more", 3, true, true)]
    [InlineData("cover", 3, true, true)]
    [InlineData("notes", 3, false, true)]
    [InlineData("", 70, true, true)]
    [InlineData("other", 70, false, false)]
    [InlineData("other", 1200, false, false)]
    [InlineData("", OtherFiles.Most + 1, true, true)] // 多得合起来记的
    [InlineData("other", OtherFiles.Most + 1, false, false)]
    [InlineData("shifted", OtherFiles.Most + 1, false, false)]
    [InlineData("more", OtherFiles.Most + 1, false, false)] // 合起来记的只看得出一点没有变
    public void TwoWorksWithTheSameNotes_AreToldApart(string what, int count, bool isLike, bool mayBeSame)
    {
        string See(bool isOther, string? folder = Folder) => SeenFile.Describe(folder, new(900000, new Dictionary<TopCategory, int> { [TopCategory.Text] = 1 })
        {
            Chosen = TopCategory.Text,
            MainFiles = [new("说明.txt", new FileStamp(what == "notes" ? 90000 : 900, Time), "linux:10:50:60000050:0"), .. what == "notes" && isOther ? Enumerable.Range(1, 3).Select(i => new MainFile($"说明 {i}.txt", new FileStamp(800, Time))) : []],
            Rest = [.. Enumerable.Range(1, what == "more" && isOther ? count + 1 : count).Select(i => new MainFile($"{i:00}.zip", new FileStamp(5000 + i + (!isOther ? 0 : what is "other" or "notes" ? 10000 : what == "shifted" ? 1 : 0), Time))),
                .. what == "cover" && isOther ? new[] { new MainFile("封面.jpg", new FileStamp(3000, Time)) } : []]
        })!;
        var (one, other) = (See(isOther: false), See(isOther: true));
        Assert.Equal(isLike, SeenFile.HasSameFiles(one, other));
        Assert.Equal(isLike, SeenFile.IsSame(one, other));
        Assert.Equal(isLike, SeenFile.IsLike(See(isOther: false, folder: null), See(isOther: true, folder: null))); // 在两个位置上看到的，文件夹自己的标识说明不了
        Assert.Equal(mayBeSame, SeenFile.MayBeSameWork(one, other, isFirm: false));
    }

    /// <summary>
    /// 一段广告旁边放着十二张图，后来再看，广告一模一样，图换成了另一部的：同一类的另一段视频、几首歌也是，比广告小一点的也是。图没有了、没有别的，旁边的压缩包解开成了一段视频，还可能是同一部。
    /// 广告旁边还有一段预告片的，预告片改过标签还是它，标识说得清是另一个的，名字一样也是另一部的。
    /// </summary>
    [Theory]
    [InlineData(".jpg", "正片.mp4", false)]
    [InlineData(".jpg", "短片.mp4", false, 30000)]
    [InlineData(".jpg", "主题曲.mp3", false)]
    [InlineData(".jpg", "", true)]
    [InlineData(".zip", "正片.mp4", true)]
    [InlineData(".jpg", "预告.mp4", true, 52000, "linux:10:50:60000050:0")]
    [InlineData(".jpg", "预告.mp4", true, 52000, null)]
    [InlineData(".jpg", "预告.mp4", false, 52000, "linux:10:51:60000051:0")]
    [InlineData(".jpg", "预告.mp4", false, 50000, "linux:10:51:60000051:0")]
    public void PicturesThatBecameAnotherKind_AreAnotherWork(string extension, string now, bool mayBeSame, int size = 50000, string? identity = "")
    {
        static string See(MainFile[] others) => SeenFile.Describe(Folder, new(900000, new Dictionary<TopCategory, int> { [TopCategory.Video] = 1 })
        {
            Chosen = TopCategory.Video,
            MainFiles = [.. others.Where(file => file.Path.EndsWith(".mp4")).Append(new("广告.mp4", new FileStamp(50000, Time.AddDays(1)))).OrderByDescending(file => file.Stamp.Size)],
            Rest = [.. others.Where(file => !file.Path.EndsWith(".mp4"))],
            CountsPictures = true
        })!;
        var trailer = new MainFile("预告.mp4", new FileStamp(50000, Time), "linux:10:50:60000050:0");
        var (one, other) = (See([.. Enumerable.Range(1, 12).Select(i => new MainFile($"{i:00}{extension}", new FileStamp(5000 + i, Time))), .. now == trailer.Path ? new[] { trailer } : []]),
            See(now == "" ? [] : [new(now, new FileStamp(size, Time), identity == "" ? null : identity)]));
        Assert.Equal((mayBeSame, mayBeSame), (SeenFile.MayBeSameWork(one, other, isFirm: false), SeenFile.MayBeSameWork(other, one, isFirm: false)));
    }

    /// <summary>第一集旁边放着设定集，后来又下载完了几集，第一集、设定集都没有动：还是同一部。设定集是几千张图、合起来记的也是。</summary>
    [Theory]
    [InlineData(3, 1)]
    [InlineData(10, 5001)]
    public void MoreEpisodesBesideTheSameBook_MayBeTheSameWork(int later, int pages)
    {
        string See(int count) => SeenFile.Describe(Folder, new(9000000, new Dictionary<TopCategory, int> { [TopCategory.Video] = count })
        {
            Chosen = TopCategory.Video,
            MainFiles = [.. Enumerable.Range(1, count).Select(i => new MainFile($"第 {i} 集.mp4", new FileStamp(900000 - i, Time.AddMinutes(i))))],
            Rest = pages == 1 ? [new("设定集.pdf", new FileStamp(100000, Time))] : [.. Enumerable.Range(1, pages).Select(i => new MainFile($"设定集/{i}.jpg", new FileStamp(1000, Time.AddMinutes(i))))],
            CountsPictures = true
        })!;
        Assert.True(SeenFile.MayBeSameWork(See(1), See(later), isFirm: false));
        Assert.True(SeenFile.MayBeSameWork(See(later), See(1), isFirm: false));
    }

    /// <summary>旁边的没有了多少、又有了多少，算不算换成了另一部。写的是几 KB：P 图片、T 文字、A 声音、V 视频、U 压缩包。</summary>
    /// <param name="kept">代表作品的同一类，还在的。</param>
    /// <param name="added">每一类又有了的。</param>
    /// <param name="more">代表作品的同一类又多出来的，还有图片和很短的文字。</param>
    [Theory]
    // 又有了同一类的
    [InlineData(10, "T600 U900", "U900 T600", "T500", 0, true)] // 删掉了压缩包，又把小说换成了另一部
    [InlineData(10, "T600 U900", "U900 T600", "T1", 0, true)] // 很短的另一部
    [InlineData(10, "T600 U700 A900", "U700 T600", "T1", 0, true)] // 歌没有动，没有了的是压缩包多
    [InlineData(900, "T100", "T100", "T90", 0, true)] // 几首歌旁边的台本换成了另一份
    [InlineData(90, "T20 U300", "U300", "U330", 0, true)] // 正文是压缩包，旁边的说明每一部都一样
    [InlineData(10, "U900", "U900", "U100", 0, true)]
    [InlineData(10, "U900", "U900", "U80", 0, false)] // 解开之后露出来的小压缩包
    [InlineData(10, "U900", "U400", "U400", 0, false)]
    [InlineData(10, "T60 A900", "T60", "T60", 0, false)] // 歌都还在，换掉的只占一点
    // 附赠的工具每一部都一样，不算还剩下
    [InlineData(10, "T600 U9000", "T600", "T500", 0, true)]
    [InlineData(10, "T600 U9000", "T600", "A500", 0, true)]
    [InlineData(10, "T600 U900", "T200", "T200", 0, false)]
    [InlineData(270, "T36 U180", "T36", "T33", 0, false)] // 三首歌、很大的特典都还在，台本换成了修正版
    // 换成了别的种类
    [InlineData(10, "P900", "P900", "A5000", 0, true)]
    [InlineData(10, "P900", "P900", "U5000", 0, true)]
    [InlineData(10, "P900", "P900", "", 5000, true)]
    [InlineData(10, "P900", "P900", "", 0, false)] // 都删掉了
    [InlineData(10, "P900", "P900", "A16", 0, false)] // 放进来一篇说明
    [InlineData(10, "P900", "P900", "A17", 0, true)]
    [InlineData(10, "P900", "P400", "A5000", 0, false)] // 大部分还在
    [InlineData(10, "P900", "P800", "A50", 0, false)] // 删掉了一些，又放进来一点别的
    [InlineData(10, "P900", "P800", "A60", 0, true)]
    [InlineData(10, "U900", "U900", "A5000", 0, false)] // 解开了
    [InlineData(10, "U900 T30", "U900 T30", "A5000", 0, false)] // 解开了，又删掉了一页说明
    [InlineData(10, "U900 T300", "U900 T300", "A5000", 0, true)]
    // 几首歌旁边的台本删掉了，歌还是大头
    [InlineData(900, "T100", "T100", "V450", 0, false)]
    [InlineData(900, "T100", "T100", "V460", 0, true)]
    [InlineData(900, "T100", "T100", "", 300, false)] // 补上了一首
    [InlineData(900, "T100", "T100", "V300", 160, true)]
    public void BodyBesideAnAd_IsReplacedOnceSomethingElseTookItsPlace(long kept, string body, string gone, string added, long more, bool isReplaced)
    {
        static Dictionary<TopCategory, long> Parse(string sizes) => sizes.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToDictionary(size => OtherFile.Kinds[size[0]], size => long.Parse(size[1..]) * 1024);
        Assert.Equal(isReplaced, new BodyChange(kept * 1024, Parse(body), Parse(gone), Parse(added), more * 1024).IsReplaced());
    }

    /// <summary>一张封面旁边放着几千篇小说，用户核对过现在这一份。小说合起来记，多了一篇、少了一篇、换了一篇都看得出来，多一页很短的说明不算。</summary>
    [Fact]
    public void NovelAddedToThousandsOfThem_IsAChange()
    {
        MainFile[] novels = [.. Enumerable.Range(1, OtherFiles.Most + 1).Select(i => new MainFile($"{i:0000}.txt", new FileStamp(20000 + i, Time)))];
        static SourceContent See(IEnumerable<MainFile> rest) => new(900000, new Dictionary<TopCategory, int> { [TopCategory.Picture] = 1 }) { Chosen = TopCategory.Picture, MainFiles = [new("封面.jpg", new FileStamp(900, Time))], Rest = [.. rest] };
        static MainFile Later(string name, long size) => new(name, new FileStamp(size, Time.AddDays(1)));
        var seen = SeenFile.Accept(SeenFile.Describe("", See(novels)));
        Assert.True(SeenFile.HasBodyBeside(seen));
        Assert.True(SeenFile.HasSameFiles(seen, See(novels.Reverse())));
        Assert.True(SeenFile.HasSameFiles(seen, See(novels.Append(Later("说明.txt", 900)))));
        Assert.False(SeenFile.HasSameFiles(seen, See(novels.Append(Later("又一篇.txt", 30000)))));
        Assert.False(SeenFile.HasSameFiles(seen, See(novels[1..])));
        Assert.False(SeenFile.HasSameFiles(seen, See(novels[1..].Append(Later("0001.txt", 30000)))));
        // 旁边没有别的，全是很短的文字，正文就是它们自己
        MainFile[] pages = [.. Enumerable.Range(1, 70).Select(i => new MainFile($"{i:00}.txt", new FileStamp(900 - i, Time)))];
        Assert.False(SeenFile.HasBodyBeside(SeenFile.Describe("", new(900000, new Dictionary<TopCategory, int> { [TopCategory.Text] = 70 }) { Chosen = TopCategory.Text, MainFiles = pages[..10], Rest = pages[10..] })));
    }

    /// <summary>代表作品的超过三个时，旁边的比同一类的加起来还大才要看，没有挑进最大的十个里的也算在同一类里。压缩包常常和解开的放在一起，不算，几段视频旁边的除外。</summary>
    /// <param name="size">旁边的那一个多大。同一类的三十个，每一个 100。</param>
    [Theory]
    [InlineData(TopCategory.Audio, "台本.epub", 1500, false)]
    [InlineData(TopCategory.Audio, "台本.epub", 3500, true)]
    [InlineData(TopCategory.Audio, "打包.zip", 3500, false)]
    [InlineData(TopCategory.Video, "打包.zip", 1500, false)]
    [InlineData(TopCategory.Video, "打包.zip", 3500, true)]
    public void WhatIsBesideManyFiles_CountsOnlyWhenItIsBigger(TopCategory category, string beside, long size, bool hasBody)
    {
        MainFile[] own = [.. Enumerable.Range(1, 30).Select(i => new MainFile($"{i:00}{(category == TopCategory.Audio ? ".mp3" : ".mp4")}", new FileStamp(100, Time.AddMinutes(i))))];
        Assert.Equal(hasBody, SeenFile.HasBodyBeside(SeenFile.Describe("", new(900000, new Dictionary<TopCategory, int> { [category] = 30 }) { Chosen = category, MainFiles = own[..10], Rest = [.. own[10..], new(beside, new FileStamp(size, Time))] })));
    }

    /// <summary>两次记下的，代表作品的里面有一个换成了大小和修改时间都一样的另一类，不是同一份。</summary>
    [Fact]
    public void MusicAndAVideoOfTheSameSize_AreNotTheSame()
    {
        static string See(string music) => SeenFile.Describe(Folder, new(9000, new Dictionary<TopCategory, int> { [TopCategory.Game] = 2 }) { Chosen = TopCategory.Game, MainFiles = [new("Game.exe", new FileStamp(8000, Time)), new(music, new FileStamp(1000, Time))] })!;
        Assert.Equal((true, true), (SeenFile.HasSameFiles(See("bgm.ogg"), See("改了名.ogg")), SeenFile.IsSame(See("bgm.ogg"), See("改了名.ogg"))));
        Assert.Equal((false, false), (SeenFile.HasSameFiles(See("bgm.ogg"), See("片头.mp4")), SeenFile.IsSame(See("bgm.ogg"), See("片头.mp4"))));
    }

    /// <summary>
    /// 两次记下的，修改时间全都是同一个。每一首都长了一点或者短了一点，正好和旁边那一首原来一样长的是另一张，不能把这一张的候选当成那一张的。一起改了名、最长的那一首改过标签、补上一首又重新编过号的，还可能是同一张。
    /// </summary>
    [Theory]
    [InlineData("", true)]
    [InlineData("longer", false)]
    [InlineData("shorter", false)]
    [InlineData("longer, renamed", false)]
    [InlineData("shorter, renamed", false)]
    [InlineData("shorter, joined", false)] // 后来又放进来一首
    [InlineData("renamed", true)]
    [InlineData("tagged, renamed", true)] // 改标签的软件留着原来的时间
    [InlineData("tagged later, renamed", true)]
    [InlineData("added", true)]
    public void TwoAlbumsOfTheSameTime_AreToldApart(string what, bool mayBeSame)
    {
        foreach (var count in new[] { 12, 70 }) // 七十首的，十首以外的合起来记
        {
            var songs = Enumerable.Range(1, count).Select(i => (Name: $"{i:00}.mp3", Size: 9000 - i * 10, Days: 0)).ToArray();
            var later = songs.Select((song, i) => (Name: (what.Contains("renamed") ? "第一部 - " : "") + song.Name, Size: song.Size + (what.StartsWith("longer") ? 10 : what.StartsWith("shorter") ? -10 : what.StartsWith("tagged") && i == 0 ? 55 : 0), Days: what == "tagged later, renamed" && i == 0 ? 1 : 0));
            if (what.EndsWith("joined")) later = later.Append((Name: "后来的.mp3", Size: 9500, Days: 1));
            if (what == "added") later = songs.Append((Name: "", Size: 8945, Days: 1)).OrderBy(song => song.Name).Select((song, i) => (Name: $"{i + 1:00}.mp3", song.Size, song.Days));
            var (one, other) = (See(songs), See(later));
            Assert.Equal((mayBeSame, mayBeSame), (SeenFile.MayBeSameWork(one, other, isFirm: false), SeenFile.MayBeSameWork(other, one, isFirm: false)));
            if (what == "renamed") Assert.True(SeenFile.MayBeSameWork(See(songs[..12]), other, isFirm: false)); // 先看到十二首，都拷完了又一起改了名
        }
        // 每一首都一样长、又一起改了名，还有一首改过的，标识能证明才算
        foreach (var isProven in new[] { true, false })
            Assert.Equal(isProven, SeenFile.MayBeSameWork(See(Twins(""), isProven), See(Twins("第一部 - "), isProven), isFirm: false));

        static IEnumerable<(string, int, int)> Twins(string prefix) => Enumerable.Range(1, 12).Select(i => ($"{prefix}{i:00}.mp3", i == 12 && prefix != "" ? 9500 : 9000, 0));

        static string See(IEnumerable<(string Name, int Size, int Days)> songs, bool isProven = false)
        {
            var files = songs.Select((song, i) => new MainFile(song.Name, new FileStamp(song.Size, Time.AddDays(song.Days)), isProven ? $"linux:10:{100 + i:x}:600000{i:00}:0" : null)).OrderByDescending(file => file.Stamp.Size).ToArray();
            return SeenFile.Describe("", new(900000, new Dictionary<TopCategory, int> { [TopCategory.Audio] = files.Length }) { Chosen = TopCategory.Audio, MainFiles = files[..10], Rest = files[10..] })!;
        }
    }

    /// <summary>保存在来源上，读出来的和写进去的一样。整个库拷到了新硬盘上的，标识也都换了，只留下大小和修改时间。</summary>
    [Fact]
    public void Record_IsReadBackAsItWasWritten()
    {
        foreach (var one in new[] { Of(Song(1), Song(2)), Of(Song(1) with { Identity = null }, Song(2)), Of(Song(1) with { Identity = null }), Of(Song(1), Song(2)).ForgetIdentities() })
            Assert.Equal((one.ToString(), one.Files.Count, one.Digest), (OtherFiles.Parse(one.ToString())!.ToString(), OtherFiles.Parse(one.ToString())!.Files.Count, OtherFiles.Parse(one.ToString())!.Digest));
        Assert.Null(OtherFiles.Of([]));
        foreach (var broken in new[] { null, "", "坏掉的", "2.", "2.坏", "2.A.B", "2.A.", "2.A.Zff", "2.A.A坏" }) Assert.Null(OtherFiles.Parse(broken));
        Assert.Equal(Of(Song(1) with { Identity = null }, Song(2) with { Identity = null }).ToString(), Of(Song(1), Song(2)).ForgetIdentities().ToString());
        var (all, summed) = (Of(Song(1), Song(2)), Of(Song(1), Song(2)).Shorten());
        Assert.Equal((0, 2, all.ForgetIdentities().Shorten().Digest), (summed.Files.Count, summed.Count, summed.Digest));
        Assert.Equal(summed.ToString(), OtherFiles.Parse(summed.ToString())!.Shorten().ToString());
        var mixed = Of(Song(1), Song(2), Song(3) with { Path = "封面.jpg" });
        Assert.Equal(new Dictionary<TopCategory, long> { [TopCategory.Audio] = 199 + 198, [TopCategory.Picture] = 197 }, mixed.Sizes);
        Assert.Equal(mixed.Sizes, OtherFiles.Parse(mixed.Shorten().ToString())!.Sizes);
        // 每一类一共多大没有变，大小也还是那几种，只是哪一个是哪一类变了，不是同样那些
        static string? Sum(params (string Name, long Size)[] files) => Of([.. files.Select(file => new MainFile(file.Name, new FileStamp(file.Size, Time)))]).Shorten().Digest;
        Assert.NotEqual(Sum(("0.mp3", 0), ("1.mp3", 100), ("2.mp3", 300), ("1.mp4", 200), ("2.mp4", 200)), Sum(("0.mp3", 0), ("1.mp3", 200), ("2.mp3", 200), ("1.mp4", 100), ("2.mp4", 300)));
    }
}
