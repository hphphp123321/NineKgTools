using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Source;

namespace NineKgTools.Tests.IntegrationTests.Library;

// 用户给的位置换成已经在用的写法。在监视着的里面的照监视的写法，没有监视的照里面登记过的，旁边监视着的不能改掉它。
public sealed partial class SpellingTests
{
    /// <summary>监视的写法改过，换掉的那一首还留在以前的写法上。用户又照以前的写法添加这个架子，说的就是已经监视着的，不能监视两遍。扫描的时候也一样，不能照以前的写法登记。</summary>
    /// <param name="isNested">留下来的在架子里面的一个文件夹里，扫描的是那个文件夹。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShelfGivenInItsOldSpelling_IsTheOneThatIsWatched(bool isNested)
    {
        ClearWatchFolders();
        Mount("none");
        string In(string shelf, params string[] names) => At([shelf, .. isNested ? ["分类"] : Array.Empty<string>(), .. names]);
        foreach (var name in new[] { "01", "02" }) await ImportAsync(Write(In("Some shelf", name + ".mp3"), "原来的 " + name), name);
        if (!Path.Exists(At("SOME SHELF"))) return;
        Move((At("Some shelf"), At("临时")), (At("临时"), At("SOME SHELF")));
        File.Delete(In("SOME SHELF", "01.mp3"));
        Write(In("SOME SHELF", "01.mp3"), "换成了另一首，完全不一样，也长得多");
        Settings.Source.WatchFolders = [At("SOME SHELF")];
        await StartUpAsync();
        await Monitor.AlignAsync(At("SOME SHELF"), again: false, default);
        string Row(string shelf, string name) => $"{shelf}/{(isNested ? "分类/" : "")}{name}";
        Assert.Equal(new[] { Row("SOME SHELF", "02.mp3 = 02"), Row("Some shelf", "01.mp3 = 01") }.Order(), await RowsAsync());
        Assert.Equal(At("SOME SHELF"), await WatchFolders.AddAsync(At("Some shelf")));
        Assert.Equal([At("SOME SHELF")], Settings.Source.WatchFolders);
        await ScanAllAsync(In("Some shelf"));
        await Monitor.StopAsync(At("SOME SHELF"));
        var rows = await RowsAsync();
        Assert.Contains(Row("SOME SHELF", "01.mp3 = "), rows);
        Assert.Contains(Row("SOME SHELF", "02.mp3 = 02"), rows);
        Assert.Equal([Row("Some shelf", "01.mp3 = 01")], rows.Where(row => row.StartsWith("Some shelf/")));
    }

    /// <summary>架子里面的一层只登记过一首，核对的时候一直读不到，还留在以前的写法上。照监视的写法扫描、识别这一层，不能因为它又换回去。照以前的写法再添加架子的，说的还是监视着的那一个。</summary>
    [Fact]
    public async Task FolderOfTheSongLeftBehind_KeepsTheWatchedSpelling()
    {
        ClearWatchFolders();
        await ImportAsync(Write(At("Some shelf", "分类", "01.mp3"), "一首歌"), "01");
        await ImportAsync(Write(At("Some shelf", "02.mp3"), "另一首歌"), "02");
        if (!Path.Exists(At("SOME SHELF"))) return;
        Move((At("Some shelf"), At("临时")), (At("临时"), At("SOME SHELF")));
        Settings.Source.WatchFolders = [At("SOME SHELF")];
        _storage.Failing = path => path == At("SOME SHELF", "分类", "01.mp3") ? new IOException("网络断了一下") : null;
        await StartUpAsync();
        await Monitor.AlignAsync(At("SOME SHELF"), again: false, default);
        await Monitor.StopAsync(At("SOME SHELF"));
        Assert.Equal(["SOME SHELF/02.mp3 = 02", "Some shelf/分类/01.mp3 = 01"], await RowsAsync());
        _storage.Failing = null;
        Assert.Equal(At("SOME SHELF", "分类"), await Use<SourceService>().RunAsync(s => s.UseKnownSpellingAsync(At("SOME SHELF", "分类"), isFolder: true, default)));
        Assert.Equal(At("SOME SHELF", "分类", "03.mp3"), await Use<SourceService>().RunAsync(s => s.UseKnownSpellingAsync(At("SOME SHELF", "分类", "03.mp3"), isFolder: false, default)));
        Assert.Equal(At("SOME SHELF"), await WatchFolders.AddAsync(At("Some shelf")));
        Assert.Equal([At("SOME SHELF")], Settings.Source.WatchFolders);
    }

    /// <summary>
    /// 音乐照 MEDIA/音乐 登记过，没有监视。后来监视了旁边的游戏，配置文件里存的是磁盘上的写法 Media/游戏。
    /// 再扫描、再添加音乐，放进去新的一首，用的都还是登记过的写法。换成 Media/音乐 的话，里面的就分成了两种写法，没有识别成的不会再试，改过标签的又登记一遍。
    /// </summary>
    /// <param name="given">用户给的写法，选择框给出来的是磁盘上的那一种。</param>
    /// <param name="isInside">监视着的在音乐文件夹自己里面。</param>
    [Theory]
    [InlineData("MEDIA", false)]
    [InlineData("Media", false)]
    [InlineData("MEDIA", true)]
    [InlineData("Media", true)]
    public async Task FolderNextToTheWatchedOne_KeepsItsOwnSpelling(string given, bool isInside)
    {
        ClearWatchFolders();
        Mount("none");
        foreach (var name in new[] { "01", "02", "03" }) Write(At("Media", "音乐", name + ".mp3"), new string('一', 100) + name);
        if (!Path.Exists(At("MEDIA"))) return;
        await ImportAsync(At("MEDIA", "音乐", "01.mp3"), "01");
        await ImportAsync(At("MEDIA", "音乐", "02.mp3"), "02");
        Retag(At("Media", "音乐", "02.mp3"));
        Settings.Source.WatchFolders = [Directory.CreateDirectory(isInside ? At("Media", "音乐", "现场") : At("Media", "游戏")).FullName];
        await ScanAllAsync(At(given, "音乐"));
        string[] rows = ["MEDIA/音乐/01.mp3 = 01", "MEDIA/音乐/02.mp3 = 02", "MEDIA/音乐/03.mp3 = "];
        Assert.Equal(rows, await RowsAsync());
        var asked = ListenToSite();
        await ScanAllAsync(At(given, "音乐"));
        Assert.Equal(["03.mp3"], asked); // 没有识别成的再试一次
        Write(At("Media", "音乐", "04.mp3"), new string('一', 100) + "04");
        await StageAsync(At(given, "音乐", "04.mp3"), "04");
        Assert.Equal(rows.Append("MEDIA/音乐/04.mp3 = 04"), await RowsAsync());
        Assert.Equal(At("MEDIA", "音乐"), await WatchFolders.AddAsync(At(given, "音乐")));
        await Monitor.StopAsync(At("MEDIA", "音乐"));
    }

    /// <summary>监视着一个架子和它里面的一层，配置文件里那一层的上面写成了另一种写法。用户照那种写法添加架子，它已经监视着了，不能加第二遍。</summary>
    [Fact]
    public async Task ShelfGivenInTheSpellingOfItsLayer_IsTheOneThatIsWatched()
    {
        ClearWatchFolders();
        Directory.CreateDirectory(At("Some shelf", "一层"));
        if (!Path.Exists(At("SOME SHELF"))) return;
        string[] watched = [At("Some shelf"), At("SOME SHELF", "一层")];
        Settings.Source.WatchFolders = [.. watched];
        Assert.Equal(At("Some shelf"), await WatchFolders.AddAsync(At("SOME SHELF")));
        Assert.Equal(watched, Settings.Source.WatchFolders);
    }

    /// <summary>区分大小写的文件夹里，旁边那一个是没有接上的网络盘，列不出来，一看就没有答复，监视着它或者它里面的一个。登记过的这一个照常扫描。</summary>
    /// <param name="watched">监视着的。</param>
    /// <param name="scanned">扫描的，歌都在它里面。</param>
    [Theory]
    [InlineData("Media/游戏", "media/音乐")]
    [InlineData("Media", "media/音乐")]
    [InlineData("Media", "media")]
    public async Task RegisteredFolder_IsScannedWhileTheDriveNextToItHangs(string watched, string scanned)
    {
        ClearWatchFolders();
        var root = At("区分");
        if (!await DistinguishCaseAsync(root)) return;
        string In(string path) => Path.GetFullPath(Path.Combine(root, path));
        await ImportAsync(Write(In(scanned + "/01.mp3"), "一首歌"), "01");
        Write(In(scanned + "/02.mp3"), "另一首歌");
        Settings.Source.WatchFolders = [In(watched)];
        _storage.Hang(In("Media"));
        await ScanAllAsync(In(scanned));
        _storage.Recover();
        Assert.Equal([$"区分/{scanned}/01.mp3 = 01", $"区分/{scanned}/02.mp3 = "], await RowsAsync());
    }
}
