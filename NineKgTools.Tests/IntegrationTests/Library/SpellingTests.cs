using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Source;
using NineKgTools.Core.Services.Tasks;
using NineKgTools.Core.Services.Tasks.IdentificationTasks;
using Xunit.Abstractions;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>
/// 只有大小写不一样的两种写法，是不是同一个位置，要到磁盘上看：Windows 和 macOS 默认不区分，Linux 区分，Windows 上还能单独给一个文件夹启用区分。
/// 同一个的用登记过的写法，不是同一个的各有各的记录，现在看不出来的说明原因，不能当作新的登记。
/// </summary>
public sealed partial class SpellingTests(ITestOutputHelper output) : RenameFixture(patience: 2, settle: 0.4, check: 1, output)
{
    private WatchFolderService WatchFolders => Root.GetRequiredService<WatchFolderService>();
    private Config Settings => Root.GetRequiredService<Config>();

    /// <summary>这个文件夹的另一种写法。</summary>
    private static string Flip(string folder) => Path.Combine(Path.GetDirectoryName(folder)!, SourcePresence.FlipCase(Path.GetFileName(folder)));

    private string ConfigPath => Root.GetRequiredService<ConfigStore>().ConfigPath;

    /// <summary>列表要写进配置文件。</summary>
    private void ClearWatchFolders()
    {
        Settings.Source.WatchFolders = [];
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
    }

    /// <summary>程序启动，等启动时的扫描和识别做完。</summary>
    private async Task StartUpAndScanAsync()
    {
        await StartUpAsync();
        await ExecuteScansAsync();
    }

    /// <summary>执行启动时提交的扫描，再执行识别。</summary>
    private async Task ExecuteScansAsync()
    {
        var tasks = Root.GetRequiredService<TaskMetadataStore>();
        foreach (var scan in tasks.GetActiveTaskIds().Where(id => tasks.Find(id)!.Task is BatchSourceIdentificationTask).ToArray()) await Root.GetRequiredService<UnifiedTaskService>().ExecuteParentTaskAsync(scan, null);
        await ExecuteQueuedAsync();
    }

    /// <summary>
    /// 原来的专辑拿走了，又放进来一张只有大小写不一样的，里面有同名的一首。用户按现在的写法预览、添加、识别它，或者扫描这一张：看得出是另一首的，不能因为放着它的文件夹登记过另一种写法，又找回原来的那一条。
    /// 原来的那一张接回来之后，编号、收藏、入口和候选都没有变。
    /// </summary>
    /// <param name="how">怎样用到它。another 是添加里面没有登记过的另一首，album 是添加整张专辑，watch 是把这一张加入监视。</param>
    /// <param name="isStaged">原来的单曲还在等着确认。</param>
    /// <param name="hasAlbum">原来的专辑自己也登记过。</param>
    /// <param name="identity">见 <see cref="RenameFixture.Mount"/>。old record 是单曲在升级之前就登记了，没有记过是哪个文件，后来的又正好一样大，要看放着它的专辑。</param>
    [Theory]
    [InlineData("manual")]
    [InlineData("manual", true)]
    [InlineData("manual", false, false)]
    [InlineData("manual", true, false)]
    [InlineData("manual", false, true, "none")]
    [InlineData("manual", true, false, "none")]
    [InlineData("manual", false, true, "reused place")]
    [InlineData("manual", false, true, "old record")]
    [InlineData("queue")]
    [InlineData("queue", true, false)]
    [InlineData("scan")]
    [InlineData("scan", true)]
    [InlineData("scan", false, false)]
    [InlineData("scan", false, true, "none")]
    [InlineData("scan", false, true, "old record")]
    [InlineData("another")]
    [InlineData("another", true, false)]
    [InlineData("album")]
    [InlineData("album", true, false)]
    [InlineData("watch")]
    [InlineData("watch", true, false)]
    [InlineData("watch", false, true, "none")]
    [InlineData("watch", false, true, "old record")]
    public async Task SongInAnotherAlbumWithTheCaseChanged_IsRegisteredOnItsOwn(string how, bool isStaged = false, bool hasAlbum = true, string identity = "")
    {
        ClearWatchFolders();
        var isOld = identity == "old record";
        if (!isOld) Mount(identity);
        Write(At("Some album", "01.mp3"), "专辑里的");
        if (!Path.Exists(At("SOME ALBUM"))) return; // 区分大小写的，本来就是两个名字
        if (hasAlbum) await ImportAsync(At("Some album"), "专辑");
        if (isStaged) await StageAsync(At("Some album", "01.mp3"), "单曲");
        else await ImportAsync(At("Some album", "01.mp3"), "单曲");
        await FavoriteAllAsync();
        if (isOld) await ForgetRecordAsync(2);
        if (isOld && !FileIdentity.IsProof(FileIdentity.Read(At("Some album")))) return; // 专辑自己也认不出来的，只能看大小
        var before = await ReadSourcesAsync(hasAlbum ? 2 : 1);
        var rows = await RowsAsync();
        MoveFolder(At("Some album"), Folder + "-拿走的");
        Write(At("SOME ALBUM", "01.mp3"), isOld ? "别张上的" : "另一张专辑里的，完全不一样，也长得多");
        var name = how == "another" ? Path.GetFileName(Write(At("SOME ALBUM", "02.mp3"), "没有登记过的一首")) : "01.mp3";
        var (path, isAdded) = (how == "album" ? At("SOME ALBUM") : At("SOME ALBUM", name), how is "manual" or "another" or "album");
        if (isAdded)
        {
            await Use<FilesService>().RunAsync(async s =>
            {
                Assert.Null((await s.IdentifyForPreviewAsync(path, new IdentificationOptions())).Media);
                Assert.Null((await s.BeginManualAddAsync(path)).ExistingMediaId);
                return true;
            });
            await StageAsync(path, "新的");
        }
        else if (how == "queue")
        {
            await Use<FilesService>().RunAsync(s => s.IdentifySingleMedia(path));
            await ExecuteQueuedAsync();
        }
        else if (how == "watch")
        {
            Assert.Equal(At("SOME ALBUM"), await WatchFolders.AddAsync(At("SOME ALBUM")));
            await StartUpAndScanAsync();
            await WatchFolders.RemoveAsync(At("SOME ALBUM"));
        }
        else await ScanAllAsync(At("SOME ALBUM"));
        Assert.Equal(before, await ReadSourcesAsync(before.Length));
        Assert.Equal(rows.Append($"{(how == "album" ? "SOME ALBUM" : $"SOME ALBUM/{name}")} = {(isAdded ? "新的" : "")}").Order(), await RowsAsync());

        MoveFolder(At("SOME ALBUM"), Folder + "-后来的");
        MoveFolder(Folder + "-拿走的", At("Some album"));
        await Monitor.AlignAsync(Folder, again: true, default);
        Assert.Equal(before, await ReadSourcesAsync(before.Length));
    }

    /// <summary>同上，登记过很多首，后来的那一张里同名的只有最后登记的那一首。已经不在了的说明不了什么，要看现在还在的。</summary>
    [Fact]
    public async Task AlbumWithOnlyTheLastNameInCommon_IsRegisteredOnItsOwn()
    {
        ClearWatchFolders();
        for (var i = 1; i <= 23; i++) await ImportAsync(Write(At("Some album", $"{i:00}.mp3"), $"第 {i} 首" + new string('x', i)), $"第 {i} 首");
        if (!Path.Exists(At("SOME ALBUM"))) return;
        var before = await RowsAsync();
        MoveFolder(At("Some album"), Folder + "-拿走的");
        Write(At("SOME ALBUM", "23.mp3"), "另一张专辑里的，完全不一样，也长得多");
        await ScanAllAsync(At("SOME ALBUM"));
        Assert.Equal(before.Append("SOME ALBUM/23.mp3 = ").Order(), await RowsAsync());
    }

    /// <summary>
    /// 架子只是改了写法，里面有一首换成了另一首，存储又不提供标识，只能看内容。还认得出来的那一首跟着改写法，换掉的那一首不能因为架子是同一个，就换成登记过的那一条。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SongReplacedInARespelledShelf_IsRegisteredOnItsOwn(bool isStaged)
    {
        ClearWatchFolders();
        Mount("none");
        foreach (var name in new[] { "01", "02" })
        {
            var song = Write(At("Some shelf", name + ".mp3"), "原来的 " + name);
            if (isStaged) await StageAsync(song, name);
            else await ImportAsync(song, name);
        }
        if (!Path.Exists(At("SOME SHELF"))) return;
        await FavoriteAllAsync();
        var before = await ReadSourcesAsync(1);
        Move((At("Some shelf"), At("临时")), (At("临时"), At("SOME SHELF")));
        var path = At("SOME SHELF", "01.mp3");
        File.Delete(path);
        await StageAsync(Write(path, "换成了另一首，完全不一样，也长得多"), "新的");
        Assert.Equal(before, await ReadSourcesAsync(1));
        Assert.Equal(new[] { "SOME SHELF/01.mp3 = 新的", "SOME SHELF/02.mp3 = 02", "Some shelf/01.mp3 = 01" }.Order(), await RowsAsync());
    }

    /// <summary>反过来，还是原来的那个架子，只是改了写法，里面的歌又改过标签。用户按现在的写法点里面的，说的就是登记过的那一条，没有登记过的也和它放在一起，之后扫描不会多出来。</summary>
    [Theory]
    [InlineData("manual")]
    [InlineData("queue")]
    [InlineData("scan")]
    [InlineData("another")]
    public async Task SongInARespelledShelf_IsStillTheSame(string how)
    {
        ClearWatchFolders();
        Write(At("Some shelf", "Song.mp3"), "一首歌");
        if (!Path.Exists(At("SOME SHELF"))) return;
        await ImportAsync(At("Some shelf", "Song.mp3"), "单曲");
        await FavoriteAllAsync();
        Retag(At("Some shelf", "Song.mp3"));
        Move((At("Some shelf"), At("临时")), (At("临时"), At("SOME SHELF")));
        if (how == "manual") Assert.Equal(1, (await Use<FilesService>().RunAsync(s => s.BeginManualAddAsync(At("SOME SHELF", "Song.mp3")))).ExistingMediaId);
        else if (how == "another") await StageAsync(Write(At("SOME SHELF", "New.mp3"), "新放进来的"), "新的");
        else if (how == "queue")
        {
            await Use<FilesService>().RunAsync(s => s.IdentifySingleMedia(At("SOME SHELF", "Song.mp3")));
            await ExecuteQueuedAsync();
        }
        await ScanAllAsync(At("SOME SHELF"));
        Assert.Single((await RowsAsync()).Select(row => row.Split('/')[0]).Distinct()); // 架子的写法都一样，不会分成两半
        var rows = (await RowsAsync()).Select(row => row.Replace("SOME SHELF", "Some shelf")); // 只扫描这个架子的不改架子自己的写法，从外面核对时才改
        Assert.Equal(how == "another" ? ["Some shelf/New.mp3 = 新的", "Some shelf/Song.mp3 = 单曲"] : ["Some shelf/Song.mp3 = 单曲"], rows);
        Assert.Contains("收藏 单曲", Assert.Single(await ReadSourcesAsync(1)).Rest);
    }

    /// <summary>给一个空的文件夹启用区分大小写。Linux 上本来就区分，Windows 上可以单独设置，macOS 上不行。</summary>
    /// <returns>现在区分大小写。</returns>
    private async Task<bool> DistinguishCaseAsync(string folder)
    {
        Directory.CreateDirectory(folder);
        if (OperatingSystem.IsWindows())
        {
            using var tool = Process.Start(new ProcessStartInfo("fsutil", ["file", "setCaseSensitiveInfo", folder, "enable"]) { RedirectStandardOutput = true })!;
            output.WriteLine($"启用区分大小写：{(await tool.StandardOutput.ReadToEndAsync()).Trim()}");
            await tool.WaitForExitAsync();
        }
        var file = Write(Path.Combine(folder, "a"), "");
        var isDistinguished = !File.Exists(Path.Combine(folder, "A"));
        File.Delete(file);
        output.WriteLine(isDistinguished ? "区分大小写" : "不区分大小写，没有测");
        Assert.True(isDistinguished || Environment.GetEnvironmentVariable("NINEKG_NEEDS_CASE_SENSITIVE_FOLDERS") == null, "这里一定要测到，见 scripts/verify/volume.ps1");
        return isDistinguished;
    }

    /// <summary>
    /// 区分大小写的文件夹里有两个只有大小写不一样的架子，登记过其中一个里面的。扫描、监视的是用户选的那一个，不能换成登记过的。
    /// </summary>
    /// <param name="how">scan 是只扫描一次，不改监视列表。watch 是加入监视，both 是两个都监视。</param>
    [Theory]
    [InlineData("scan")]
    [InlineData("watch")]
    [InlineData("both")]
    public async Task ShelfNextToOneWithTheCaseChanged_IsTheOneThatWasPicked(string how)
    {
        ClearWatchFolders();
        var (one, other) = (At("区分", "Shelf"), At("区分", "shelf"));
        if (!await DistinguishCaseAsync(At("区分"))) return;
        await ImportAsync(Write(Path.Combine(one, "A.mp3"), "一"), "一");
        Write(Path.Combine(other, "B.mp3"), "二");
        Assert.Equal(2, Directory.GetDirectories(At("区分")).Length);
        if (how == "scan")
        {
            await ScanAllAsync(other);
            Assert.Empty(Settings.Source.WatchFolders);
        }
        else
        {
            foreach (var folder in how == "both" ? new[] { one, other } : [other])
            {
                Assert.False(WatchFolders.Contains(folder));
                Assert.Equal(folder, await WatchFolders.AddAsync(folder));
                await Root.GetRequiredService<UnifiedTaskService>().ExecuteParentTaskAsync(await Use<FilesService>().RunAsync(s => s.IdentifyBatchMedia(folder)), null);
            }
            Assert.Equal(how == "both" ? [one, other] : [other], Settings.Source.WatchFolders);
            Assert.Equal((how == "both", true), (Monitor.GetStatus(one) != null, Monitor.GetStatus(other) != null));
            await ExecuteQueuedAsync();
            Write(Path.Combine(other, "C.mp3"), "后来放进来的");
            await UntilAsync(() => QueuedNames().Contains("C.mp3"));
            await ExecuteQueuedAsync();
        }
        Assert.Equal(new[] { "区分/Shelf/A.mp3 = 一", "区分/shelf/B.mp3 = " }.Concat(how == "scan" ? [] : ["区分/shelf/C.mp3 = "]).Order(), await RowsAsync());
        if (how != "both") return;
        await WatchFolders.RemoveAsync(one); // 移除的也只是那一个
        Assert.Equal([other], Settings.Source.WatchFolders);
        Assert.Equal((false, true), (Monitor.GetStatus(one) != null, Monitor.GetStatus(other) != null));
        await WatchFolders.RemoveAsync(other);
    }

    /// <summary>同上，监视着外面那一层，其中一个架子改了名。旁边只有大小写不一样的那一个里面的不跟着走，是一模一样的一份、存储又不提供标识时也不会。</summary>
    /// <param name="isRegistered">改名的架子里的也登记过。</param>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task ShelfRenamedNextToOneWithTheCaseChanged_DoesNotTakeItsSongs(bool isCopy, bool isRegistered)
    {
        var root = At("区分");
        if (!await DistinguishCaseAsync(root)) return;
        if (isCopy) Mount("none");
        foreach (var (shelf, title) in new[] { ("shelf", "旁边的"), ("Shelf", "改名的") })
        {
            var song = Write(Path.Combine(root, shelf, "01.mp3"), isCopy ? "一样的" : title);
            if (isCopy) File.SetLastWriteTimeUtc(song, DateTime.UtcNow.Date.AddDays(-3));
            if (isRegistered || shelf == "shelf") await ImportAsync(song, title);
        }
        Assert.True(await Monitor.StartAsync(root, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(root, again: false, default);
        MoveFolder(Path.Combine(root, "Shelf"), Path.Combine(root, "X"));
        if (isRegistered) await UntilRowsAsync("区分/X/01.mp3 = 改名的", "区分/shelf/01.mp3 = 旁边的");
        else
        {
            await UntilAsync(() => QueuedNames().Contains("X")); // 架子自己当作新放进来的
            Assert.Equal(["区分/shelf/01.mp3 = 旁边的"], await RowsAsync());
        }
        await Monitor.StopAsync(root);
    }

    /// <summary>
    /// 监视着两个只有大小写不一样的架子，其中一个改了名，另一个这时已经不在原处、正好读不到，或者也接着改了名。各跟各的，查库时虽然一起取了出来，通知说的只是其中一个。
    /// </summary>
    /// <param name="how">both 是两个接着改名，away 是另一个先拿走了，unreadable 是看另一个的时候出错。</param>
    [Theory]
    [InlineData("both")]
    [InlineData("away")]
    [InlineData("unreadable")]
    public async Task ShelvesThatDifferOnlyInCase_KeepTheirOwnSongs(string how)
    {
        var root = At("区分");
        if (!await DistinguishCaseAsync(root)) return;
        string In(string name) => Path.Combine(root, name);
        foreach (var name in new[] { "Abba", "ABBA" }) await ImportAsync(Write(Path.Combine(In(name), "01.mp3"), $"{name} 的一首" + new string('x', name[1])), name);
        Assert.True(await Monitor.StartAsync(root, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(root, again: false, default);
        await Task.Delay(IsMac ? 6000 : 4000); // 改名之前早就在那里了
        if (how == "away") MoveFolder(In("Abba"), Folder + "-拿走的");
        if (how == "unreadable") _storage.Failing = path => path == In("Abba") ? new IOException("网络断了一下") : null;
        MoveFolder(In("ABBA"), In("甲"));
        if (how == "both") MoveFolder(In("Abba"), In("乙"));
        string[] expected = ["区分/甲/01.mp3 = ABBA", $"区分/{(how == "both" ? "乙" : "Abba")}/01.mp3 = Abba"];
        await UntilRowsAsync(expected);
        await Task.Delay(Settled);
        Assert.Equal(expected.Order(), await RowsAsync());
        await Monitor.StopAsync(root);
    }

    /// <summary>不区分大小写的也一样：原来的专辑拿走了，又放进来只有大小写不一样的另一张，它再改名的时候，跟着走的是它自己的歌，不是原来那一张的。</summary>
    [Fact]
    public async Task AlbumThatReplacedOneInAnotherSpelling_TakesItsOwnSongAlong()
    {
        await ImportAsync(Write(At("Some album", "01.mp3"), "旧的一首"), "旧单曲");
        if (!Path.Exists(At("SOME ALBUM"))) return;
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        MoveFolder(At("Some album"), Folder + "-拿走的");
        await Task.Delay(IsMac ? 4000 : 500);
        await StageAsync(Write(At("SOME ALBUM", "01.mp3"), "另一张专辑里的，完全不一样，也长得多"), "新单曲");
        await Task.Delay(IsMac ? 6000 : 4000); // 改名之前早就在那里了
        MoveFolder(At("SOME ALBUM"), At("X"));
        await UntilRowsAsync("Some album/01.mp3 = 旧单曲", "X/01.mp3 = 新单曲");
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 用同一个引擎的两部游戏，最大的那个文件一模一样。原来的拿走之后，又放进来只有大小写不一样的另一部，不能因为这个文件没有变就当成原来的那一部。
    /// 旁边架子上的也一样：架子改了名，只有大小写不一样的另一个架子上原来登记过的那一部，不能跟到这里来。
    /// </summary>
    [Theory]
    [InlineData("manual")]
    [InlineData("scan")]
    [InlineData("rename")]
    public async Task GameWithTheSameEngineInAnotherSpelling_IsAnotherGame(string how)
    {
        ClearWatchFolders();
        var time = DateTime.UtcNow.Date.AddDays(-30);
        string Put(string folder, string data)
        {
            foreach (var (name, content) in new[] { ("engine.dll", new string('e', 5000)), ("game.exe", data), ("data.bin", data + data) }) File.SetLastWriteTimeUtc(Write(Path.Combine(folder, name), content), time);
            return folder;
        }
        if (how == "rename")
        {
            if (!await DistinguishCaseAsync(At("区分"))) return;
            string In(string name) => At("区分", name, "Game");
            await ImportAsync(Put(In("Shelf"), "原来的那一部"), "原来的");
            Put(In("SHELF"), "另一部，不一样大");
            Assert.True(await Monitor.StartAsync(At("区分"), "watch", new IdentificationOptions()));
            await Monitor.AlignAsync(At("区分"), again: false, default);
            await Task.Delay(IsMac ? 6000 : 4000); // 改名之前早就在那里了
            MoveFolder(At("区分", "Shelf"), Folder + "-拿走的");
            await Task.Delay(1000);
            MoveFolder(At("区分", "SHELF"), At("区分", "X"));
            await Task.Delay(Settled);
            Assert.Equal(["区分/Shelf/Game = 原来的"], await RowsAsync());
            await Monitor.StopAsync(At("区分"));
            return;
        }
        await ImportAsync(Put(At("Some game"), "原来的那一部"), "原来的");
        if (!FileIdentity.IsProof(FileIdentity.Read(At("Some game")))) return; // 标识说明不了是另一个的（FAT、exFAT），存过档的也只有最大的文件没有变，分不清，当作还是它
        MoveFolder(At("Some game"), Folder + "-拿走的");
        Put(At("SOME GAME"), "另一部，不一样大");
        if (how == "manual") await StageAsync(At("SOME GAME"), "另一部");
        else await ScanAllAsync();
        Assert.Equal(new[] { "SOME GAME = " + (how == "manual" ? "另一部" : ""), "Some game = 原来的" }.Order(), await RowsAsync());
    }

    /// <summary>
    /// 还是那个架子，只是写法不一样，不能当成另一个：整个从备份里拷了回来，标识都变了，大小和时间没有变；最早登记的那些都删掉了，后来登记的还在。扫描不会多出来，加入监视用的还是登记的写法。
    /// </summary>
    [Theory]
    [InlineData("copied")]
    [InlineData("oldest gone")]
    [InlineData("all gone")]
    public async Task ShelfInAnotherSpelling_IsStillTheRegisteredOne(string how)
    {
        ClearWatchFolders();
        var (outside, songs) = (Folder + "-原来的", how == "copied" ? 3 : 23);
        for (var i = 1; i <= songs; i++) await ImportAsync(Write(At("Some shelf", $"{i:00}.mp3"), $"第 {i} 首" + new string('x', i)), $"第 {i} 首");
        if (!Path.Exists(At("SOME SHELF"))) return;
        MoveFolder(At("Some shelf"), outside);
        if (how == "copied")
            foreach (var file in Directory.GetFiles(outside)) File.SetLastWriteTimeUtc(Write(At("SOME SHELF", Path.GetFileName(file)), File.ReadAllText(file)), File.GetLastWriteTimeUtc(file));
        else
        {
            for (var i = 1; i <= (how == "all gone" ? songs : 22); i++) File.Delete(Path.Combine(outside, $"{i:00}.mp3"));
            Write(Path.Combine(outside, "说明.txt"), "x");
            MoveFolder(outside, At("SOME SHELF"));
        }
        await ScanAllAsync(At("SOME SHELF"));
        Assert.Equal(songs, (await RowsAsync()).Count(row => !row.Contains("说明")));
        Assert.Equal(At("Some shelf"), await WatchFolders.AddAsync(At("SOME SHELF")));
    }

    /// <summary>
    /// 反过来，磁盘上只有一个架子，以前用两种写法登记过里面的。架子改名之后两边的都跟过去，改标签的软件换过一份的也一样，放着它的还是登记时的那个文件夹。文件夹的标识证明不了的存储上，换过一份的留在原处。
    /// </summary>
    [Fact]
    public async Task ShelfRegisteredInTwoSpellings_IsFollowedAsOne()
    {
        await ImportAsync(Write(At("Some shelf", "01.mp3"), "一"), "一");
        await ImportAsync(Write(At("Some shelf", "02.mp3"), "二"), "二");
        await ImportAsync(Write(At("Some shelf", "03.mp3"), "三"), "三");
        if (!Path.Exists(At("SOME SHELF"))) return;
        var isProof = FileIdentity.IsProof(FileIdentity.Read(At("Some shelf")));
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        foreach (var (id, path) in new[] { (2, At("SOME SHELF", "02.mp3")), (3, At("SOME SHELF", "03.mp3")) })
            await Use<MediaDbContext>().RunAsync(db => db.MediaSources.Where(s => s.Id == id).ExecuteUpdateAsync(set => set.SetProperty(s => s.FullPath, path).SetProperty(s => s.EntryFilePath, path)));
        Retag(At("Some shelf", "03.mp3"));
        MoveFolder(At("Some shelf"), At("X"));
        await UntilRowsAsync("X/01.mp3 = 一", "X/02.mp3 = 二", isProof ? "X/03.mp3 = 三" : "SOME SHELF/03.mp3 = 三");
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 给的文件夹和登记过的只有大小写不一样，看它是不是同一个的时候出了错、没有答复。偶尔一次的再看一次就好了。一直看不出来的说明原因，不能照新的写法把里面的又全部登记一遍，监视列表也不变。
    /// </summary>
    /// <param name="problem">once 是只有第一次出错，broken 是一直出错，hung 是一直没有答复。</param>
    /// <param name="how">scan 是扫描，watch 是加入监视，song 是添加里面没有登记过的一首。</param>
    [Theory]
    [InlineData("once", "scan")]
    [InlineData("broken", "scan")]
    [InlineData("hung", "scan")]
    [InlineData("once", "watch")]
    [InlineData("broken", "watch")]
    [InlineData("hung", "watch")]
    [InlineData("once", "song")]
    [InlineData("broken", "song")]
    [InlineData("hung", "song")]
    public async Task FolderThatCannotBeCompared_IsNotUsedInTheOtherSpelling(string problem, string how)
    {
        ClearWatchFolders();
        await ImportAsync(Path.GetDirectoryName(Write(At("Show", "01.mp3"), "一"))!, "专辑");
        await ImportAsync(Write(At("Song.mp3"), "二"), "单曲");
        Write(At("New.mp3"), "没有登记过的");
        var other = Flip(Folder);
        if (!Directory.Exists(other)) return;
        var before = await ReadSourcesAsync(9);
        var failed = 0;
        if (problem == "hung") _storage.Hang(other);
        else _storage.Failing = path => path == other && (Interlocked.Increment(ref failed) == 1 || problem == "broken") ? new IOException("网络断了一下") : null;
        async Task<string?> TryAsync()
        {
            try
            {
                if (how == "scan") await ScanAllAsync(other);
                else if (how == "watch") Assert.Equal(Folder, await WatchFolders.AddAsync(other));
                else await StageAsync(Path.Combine(other, "New.mp3"), "新的");
                return null;
            }
            catch (MediaConflictException ex) { return ex.Message; }
        }
        if (problem != "once")
        {
            Assert.Contains("看不出是不是同一个", await TryAsync());
            Assert.Equal(before, await ReadSourcesAsync(9));
            Assert.Empty(Settings.Source.WatchFolders);
            _storage.Recover();
            _storage.Failing = null;
        }
        Assert.Null(await TryAsync());
        Assert.True(problem == "hung" || failed > 0);
        Assert.Equal(before, await ReadSourcesAsync(2));
        Assert.Equal(how == "watch" ? ["Show = 专辑", "Song.mp3 = 单曲"] : ["New.mp3 = " + (how == "song" ? "新的" : ""), "Show = 专辑", "Song.mp3 = 单曲"], await RowsAsync());
        Assert.Equal(how == "watch" ? [Folder] : [], Settings.Source.WatchFolders);
        Assert.Empty(Monitor.GetStatuses());
    }

    /// <summary>盘符从来不分大小写，只差它的就是同一个位置，不用看里面有没有换过内容。别的系统没有盘符。</summary>
    [Fact]
    public async Task FolderWithTheDriveLetterInTheOtherCase_IsTheSame()
    {
        if (!OperatingSystem.IsWindows()) return;
        ClearWatchFolders();
        await ImportAsync(Write(At("架子", "Song.mp3"), "一首歌"), "单曲");
        Write(At("架子", "Song.mp3"), "换成了另一首，完全不一样，也长得多");
        var before = await ReadSourcesAsync(9);
        string Other(string path) => SourcePresence.FlipCase(path[..1]) + path[1..];
        Assert.Equal(1, (await Use<FilesService>().RunAsync(s => s.BeginManualAddAsync(Other(At("架子", "Song.mp3"))))).ExistingMediaId);
        await Use<FilesService>().RunAsync(s => s.IdentifySingleMedia(Other(At("架子", "Song.mp3"))));
        await ExecuteQueuedAsync();
        await ScanAllAsync(Other(At("架子")));
        Assert.Equal(before, await ReadSourcesAsync(9));
        _storage.Failing = _ => new IOException("网络断了一下"); // 只差盘符的不用看磁盘
        Assert.Equal(At("架子"), await WatchFolders.AddAsync(Other(At("架子"))));
        Assert.Equal(At("架子"), await WatchFolders.AddAsync(Other(At("架子")))); // 已经在列表里了
        Assert.Equal([At("架子")], Settings.Source.WatchFolders);
    }

    /// <summary>监视着架子里面的一层，那里还没有登记过什么。再加入架子自己，给的是另一种写法：照监视着的写法，不然里面的两边各登记一遍。区分大小写的系统上那是旁边的另一个架子。</summary>
    [Fact]
    public async Task ShelfAroundAWatchedFolder_IsAddedInTheSameSpelling()
    {
        ClearWatchFolders();
        var (shelf, other) = (At("Some shelf"), At("SOME SHELF"));
        Settings.Source.WatchFolders = [Directory.CreateDirectory(Path.Combine(shelf, "第一层")).FullName];
        var isSame = Directory.Exists(other);
        Directory.CreateDirectory(other);
        Assert.Equal(isSame ? shelf : other, await WatchFolders.AddAsync(other));
    }

    /// <summary>
    /// 直接改过配置文件里的大小写，一层套一层的也一起改了。监视的写法以配置文件为准，里面登记过的跟着改，之后改名照样跟过去，不会又登记一遍。区分大小写的系统上那是另一个文件夹。
    /// </summary>
    /// <param name="isReadable">重新启动时读得到。那时正好看不出来的，这期间新放进来的已经按配置文件里的写法登记了，下次启动再把原来的改过来。</param>
    /// <param name="isInnerKept">只改了外面的，里面那一个还是原来的写法，登记在里面的也不改。</param>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task FolderRespelledInTheConfigFile_TakesItsSourcesAlong(bool isReadable, bool isInnerKept)
    {
        ClearWatchFolders();
        await ImportAsync(Path.GetDirectoryName(Write(At("Show", "01.mp3"), "一"))!, "专辑");
        await ImportAsync(Write(At("Song.mp3"), "二"), "单曲");
        await ImportAsync(Path.GetDirectoryName(Write(At("里层", "Album", "01.mp3"), "三"))!, "里面的");
        var (other, launcher) = (Flip(Folder), Write(Path.Combine(Folder + "2", "game.exe"), "放在外面的入口，文件夹的名字只是多了一个字"));
        await ChooseAsync(1, launcher);
        var isSame = Directory.Exists(other);
        Directory.CreateDirectory(other);
        List<string> watched = [other, Path.Combine(isInnerKept ? Folder : other, "里层")];
        Settings.Source.WatchFolders = watched;
        async Task CheckAsync(string folder, string inner, params string[] added) =>
            Assert.Equal(added.Concat([$"{Path.Combine(folder, "Show")} = 专辑", $"{Path.Combine(folder, "Song.mp3")} = 单曲", $"{Path.Combine(inner, "Album")} = 里面的"]).Order(),
                (await Use<MediaDbContext>().RunAsync(db => db.MediaSources.Include(s => s.MediaBase).ToListAsync())).Select(s => $"{s.FullPath} = {s.MediaBase?.Title}").Order());
        if (!isSame)
        {
            await StartUpAndScanAsync();
            await CheckAsync(Folder, At("里层"));
            foreach (var folder in watched) await Monitor.StopAsync(folder);
            return;
        }
        if (!isReadable)
        {
            _storage.Failing = path => path == Folder ? new IOException("网络断了一下") : null; // 比较的时候才会照登记的写法去看
            await StartUpAndScanAsync();
            Write(At("New.mp3"), "新放进来的");
            await UntilAsync(() => QueuedNames().Contains("New.mp3"));
            await ExecuteQueuedAsync();
            foreach (var folder in watched) await Monitor.StopAsync(folder);
            _storage.Failing = null;
        }
        await StartUpAndScanAsync();
        Assert.Equal(watched, Settings.Source.WatchFolders);
        await Monitor.AlignAsync(other, again: true, default);
        await CheckAsync(other, watched[1], isReadable ? [] : [$"{Path.Combine(other, "New.mp3")} = "]);
        Assert.All(await Use<MediaDbContext>().RunAsync(db => db.MediaSources.ToListAsync()), source => Assert.StartsWith(source.Id == 1 ? launcher : other, source.EntryFilePath ?? other));
        File.Move(Path.Combine(other, "Song.mp3"), Path.Combine(other, "改了名.mp3"));
        await UntilAsync(async () => await Use<MediaDbContext>().RunAsync(db => db.MediaSources.AnyAsync(s => s.Id == 2 && s.FullPath == Path.Combine(other, "改了名.mp3"))));
        foreach (var folder in watched) await WatchFolders.RemoveAsync(folder);
        Assert.Empty(Settings.Source.WatchFolders);
        Assert.Empty(Monitor.GetStatuses());
    }

    /// <summary>以前的版本可能把同一个文件夹照两种写法都加进了列表。登记的是哪一种就是哪一种，不会每次核对都来回换；新放进来的两边都收到通知，也只登记一条。</summary>
    [Fact]
    public async Task FolderListedInTwoSpellings_KeepsItsRecords()
    {
        ClearWatchFolders();
        await ImportAsync(Write(At("Song.mp3"), "一"), "单曲");
        var other = Flip(Folder);
        if (!Directory.Exists(other)) return;
        foreach (var listed in new List<string>[] { [Folder, other], [other, Folder] })
        {
            Settings.Source.WatchFolders = listed;
            await StartUpAndScanAsync();
            Assert.Equal(At("Song.mp3"), (await Use<MediaDbContext>().RunAsync(db => db.MediaSources.SingleAsync(s => s.Id == 1))).FullPath);
            var name = $"New {listed[0] == other}.mp3";
            Write(At(name), name);
            await UntilAsync(() => QueuedNames().Contains(name));
            await Task.Delay(Settled);
            await ExecuteQueuedAsync();
            Assert.Single(await Use<MediaDbContext>().RunAsync(db => db.MediaSources.Where(s => s.FullPath.EndsWith(name)).ToListAsync()));
            foreach (var folder in listed) await Monitor.StopAsync(folder);
        }
    }

    /// <summary>两个窗口同时把同一个文件夹加入监视，写法不一样，那时列表里都还没有它。只留一个。区分大小写的系统上是两个文件夹，都要。</summary>
    [Fact]
    public async Task FolderAddedTwiceAtOnceInTwoSpellings_IsWatchedOnce()
    {
        ClearWatchFolders();
        var other = Flip(Folder);
        var isSame = Directory.Exists(other);
        Directory.CreateDirectory(other);
        var added = await Task.WhenAll(Task.Run(() => WatchFolders.AddAsync(Folder)), Task.Run(() => WatchFolders.AddAsync(other)));
        Assert.Equal(isSame ? 1 : 2, Settings.Source.WatchFolders.Count);
        Assert.Equal(added.Distinct().Order(), Settings.Source.WatchFolders.Order());
    }

    /// <summary>
    /// 两个窗口都在第一次保存之前打开，用两种写法添加同一首没有登记过的歌。那时都没有可以比的记录，保存的时候要再看一次。先保存的留着，后保存的请用户刷新。区分大小写的系统上是两个文件，都登记。
    /// </summary>
    /// <param name="first">先保存的那一次：staged 是等着确认，imported 是直接入库，unmatched 是后台识别过、没有匹配上。</param>
    /// <param name="isImported">后保存的那一次直接入库。</param>
    /// <param name="identity">存储的标识，见 <see cref="RenameFixture.Mount"/>。</param>
    [Theory]
    [InlineData("staged", false)]
    [InlineData("staged", true)]
    [InlineData("imported", false)]
    [InlineData("imported", true)]
    [InlineData("unmatched", false)]
    [InlineData("staged", false, "none")]
    [InlineData("staged", false, "reused name")]
    public async Task SameSongAddedInTwoFormsInTwoSpellings_IsRegisteredOnce(string first, bool isImported, string identity = "")
    {
        ClearWatchFolders();
        Mount(identity);
        var (one, other) = (Write(At("Some song.mp3"), "一首歌"), At("SOME SONG.mp3"));
        var isSame = File.Exists(other);
        if (!isSame) Write(other, "另一首歌");
        var forms = await Use<FilesService>().RunAsync(async s => (Mine: await s.BeginManualAddAsync(one), Other: await s.BeginManualAddAsync(other)));
        await Use<FilesService>().RunAsync(async s =>
        {
            var draft = forms.Mine.CreateDraft("先保存的", TopCategory.Audio);
            if (first == "staged") await s.SavePendingAsync(draft);
            else if (first == "imported") await s.CommitAsync(draft);
            else await s.IdentifySingleMedia(one);
            return true;
        });
        await ExecuteQueuedAsync();
        var saving = Use<FilesService>().RunAsync(async s =>
        {
            var draft = forms.Other.CreateDraft("后保存的", TopCategory.Audio);
            return isImported ? await s.CommitAsync(draft) : await s.SavePendingAsync(draft);
        });
        var row = "Some song.mp3 = " + (first == "unmatched" ? "" : "先保存的");
        if (isSame)
        {
            Assert.Contains("只有大小写不一样", (await Assert.ThrowsAsync<MediaConflictException>(() => saving)).Message);
            Assert.Equal([row], await RowsAsync());
        }
        else
        {
            await saving;
            Assert.Equal(new[] { row, "SOME SONG.mp3 = 后保存的" }.Order(), await RowsAsync());
        }
    }

    /// <summary>选择框给出来的入口和来源只有大小写不一样。是同一个文件夹的照来源的写法存，来源改名之后入口也跟着；旁边另一个里面的就是那一个里的，不跟着。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EntryPickedInTheOtherSpelling_FollowsTheSource(bool isFolder)
    {
        string In(string name) => isFolder ? At(name, "a.exe") : At(name + ".exe");
        Write(In("Some game"), "启动程序");
        await ImportAsync(isFolder ? At("Some game") : In("Some game"), "游戏");
        var isSame = File.Exists(In("SOME GAME"));
        if (!isSame) Write(In("SOME GAME"), "旁边另一个的");
        await ChooseAsync(1, In("SOME GAME"));
        Assert.Equal(Path.GetRelativePath(Folder, In(isSame ? "Some game" : "SOME GAME")).Replace('\\', '/'), Assert.Single(await ReadSourcesAsync(1)).Entry);
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        if (isFolder) MoveFolder(At("Some game"), At("X"));
        else File.Move(In("Some game"), In("X"));
        await UntilRowsAsync(isFolder ? "X = 游戏" : "X.exe = 游戏");
        Assert.Equal(Path.GetRelativePath(Folder, In(isSame ? "X" : "SOME GAME")).Replace('\\', '/'), Assert.Single(await ReadSourcesAsync(1)).Entry);
        await Monitor.StopAsync(Folder);
    }

    /// <summary>登记过一首只有大小写不一样的，识别另一首的时候，正在问站点存储就断开了。开始时已经看过不是同一首，结果照样留下。</summary>
    [Theory]
    [InlineData("scan", true)]
    [InlineData("scan", false)]
    [InlineData("user", true)]
    [InlineData("preview", false)]
    [InlineData("form", true)]
    public async Task ResultFoundWhileTheStorageDropped_IsKept(string how, bool isMatched)
    {
        ClearWatchFolders();
        await ImportAsync(Write(At("Some song.mp3"), "一首歌"), "一首歌");
        var path = At("SOME SONG.mp3");
        if (File.Exists(path)) return; // 不区分大小写的，说的就是登记过的那一条
        Write(path, "另一首歌");
        if (how == "form")
        {
            var form = await Use<FilesService>().RunAsync(s => s.BeginManualAddAsync(path));
            _storage.Hang(Folder);
            await Use<FilesService>().RunAsync(s => s.SavePendingAsync(form.CreateDraft("作品", TopCategory.Audio)));
        }
        else
        {
            var site = HoldSite(_ => isMatched ? AudioWork("作品", "1") : null);
            var identifying = how == "preview" ? (Task)Use<FilesService>().RunAsync(s => s.IdentifyForPreviewAsync(path, new IdentificationOptions()))
                : Root.GetRequiredService<UnifiedTaskService>().ExecuteTaskAsync(how == "scan" ? await ScanOnceAsync(path) : await Use<FilesService>().RunAsync(s => s.IdentifySingleMedia(path)), null);
            await site.UntilAskedAsync();
            _storage.Hang(Folder);
            site.Answer();
            await identifying;
        }
        _storage.Recover();
        Assert.Equal(new[] { "SOME SONG.mp3 = " + (isMatched ? "作品" : ""), "Some song.mp3 = 一首歌" }.Order(), await RowsAsync());
    }

    /// <summary>登记过的那一首不在了，又放进来只有大小写不一样的一首。识别之前到磁盘上比较时正好出错，和存储没有答复一样自己再试一次，结果不会丢掉，也不会记到原来的那一首上。</summary>
    [Fact]
    public async Task SongThatCannotBeComparedAtFirst_IsTriedAgain()
    {
        ClearWatchFolders();
        await ImportAsync(Write(At("Some song.mp3"), "一首歌"), "一首歌");
        File.Move(At("Some song.mp3"), Folder + "-拿走的.mp3");
        var (path, failed) = (Write(At("SOME SONG.mp3"), "另一首歌，也长得多"), 0);
        var id = await ScanOnceAsync(path);
        HoldSite(_ => AudioWork("作品", "1")).Answer();
        _storage.Failing = at => at == At("Some song.mp3") && Interlocked.Increment(ref failed) == 1 ? new IOException("网络断了一下") : null;
        await Root.GetRequiredService<UnifiedTaskService>().ExecuteTaskAsync(id, null);
        Assert.InRange(failed, 1, int.MaxValue);
        await ExecuteQueuedAsync(); // 再试的那一次
        Assert.Equal(new[] { "SOME SONG.mp3 = 作品", "Some song.mp3 = 一首歌" }.Order(), await RowsAsync());
    }

    /// <summary>窗口打开之后才登记了一首只有大小写不一样的，保存时要到磁盘上看是不是同一首。存储很慢的时候不能占着库，别的照常保存。</summary>
    [Fact]
    public async Task LookingAtASlowStorage_DoesNotKeepTheDatabase()
    {
        ClearWatchFolders();
        var path = Write(At("SOME SONG.mp3"), "另一首歌");
        if (File.Exists(At("Some song.mp3"))) return;
        var form = await Use<FilesService>().RunAsync(s => s.BeginManualAddAsync(path));
        var other = await Use<FilesService>().RunAsync(s => s.BeginManualAddAsync(Write(At("别的.mp3"), "别的")));
        await ImportAsync(Write(At("Some song.mp3"), "一首歌"), "一首歌");
        _storage.Hang(Folder);
        var saving = Use<FilesService>().RunAsync(s => s.SavePendingAsync(form.CreateDraft("另一首歌", TopCategory.Audio)));
        await UntilAsync(() => _storage.Waiting > 0);
        await Use<FilesService>().RunAsync(s => s.SavePendingAsync(other.CreateDraft("别的", TopCategory.Audio)));
        Assert.False(saving.IsCompleted);
        Assert.Contains("看不出是不是同一个", (await Assert.ThrowsAsync<MediaConflictException>(() => saving)).Message);
        _storage.Recover();
        await Use<FilesService>().RunAsync(s => s.SavePendingAsync(form.CreateDraft("另一首歌", TopCategory.Audio)));
        Assert.Equal(new[] { "SOME SONG.mp3 = 另一首歌", "Some song.mp3 = 一首歌", "别的.mp3 = 别的" }.Order(), await RowsAsync());
    }

    /// <summary>旁边只有大小写不一样的那一个是断开了的网络盘，一看就没有答复。两个都列得出来，不用看里面就知道不是同一个，这一个照常扫描、添加。别处正在等那一个答复的时候也一样。</summary>
    [Fact]
    public async Task ShelfNextToAHungDrive_CanStillBeUsed()
    {
        ClearWatchFolders();
        if (!await DistinguishCaseAsync(At("区分"))) return;
        var (drive, shelf) = (At("区分", "NAS"), At("区分", "nas"));
        await ImportAsync(Write(Path.Combine(drive, "01.mp3"), "网络盘上的"), "网络盘上的");
        Write(Path.Combine(shelf, "01.mp3"), "本机的");
        Write(Path.Combine(shelf, "02.mp3"), "本机的第二首");
        _storage.Hang(drive);
        await StageAsync(Path.Combine(shelf, "01.mp3"), "本机的");
        await ScanAllAsync(shelf);
        Assert.Equal(new[] { "区分/NAS/01.mp3 = 网络盘上的", "区分/nas/01.mp3 = 本机的", "区分/nas/02.mp3 = " }.Order(), await RowsAsync());
        Assert.Equal(0, _storage.Waiting);
        Assert.False((await _storage.ReadAsync(drive, () => true)).Answered);
        Write(Path.Combine(shelf, "03.mp3"), "本机的第三首");
        await ScanAllAsync(shelf);
        Assert.Contains("区分/nas/03.mp3 = ", await RowsAsync());
    }

    /// <summary>同上，都是后台识别的：一个扫描照一种写法列出来，另一种写法的先登记好了。不算失败，也不会多出来一条。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SongIdentifiedInTwoSpellingsAtOnce_IsRegisteredOnce(bool isMatched)
    {
        ClearWatchFolders();
        Write(At("Some song.mp3"), "一首歌");
        var other = Flip(Folder);
        if (!Directory.Exists(other)) return;
        var runner = Root.GetRequiredService<UnifiedTaskService>();
        var site = HoldSite(_ => isMatched ? AudioWork("作品", "1") : null);
        var (mine, its) = (await ScanOnceAsync(), await ScanOnceAsync(Path.Combine(other, "Some song.mp3"), other)); // 都还没有登记
        var identifying = new[] { runner.ExecuteTaskAsync(mine, null), runner.ExecuteTaskAsync(its, null) };
        await site.UntilAskedAsync();
        site.Answer();
        await Task.WhenAll(identifying);
        Assert.Single(await RowsAsync());
        Assert.Single(runner.GetExecutionHistory().Where(ended => ended.TaskId == mine || ended.TaskId == its), ended => ended.Message?.Contains(FilesService.AlreadyKnown) == true);
    }
}
