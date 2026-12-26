using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Favorites;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Source;
using NineKgTools.Core.Services.Tasks;
using NineKgTools.Core.Services.Tasks.IdentificationTasks;
using Xunit.Abstractions;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>等文件写完的时候、扫描到一半的时候，监视着的恰好换成了另一个文件夹：存储刚刚接上，或者断开之后又接上。整理用的文件夹早就在那里，不能当成刚放进来的作品。</summary>
public sealed class StorageSwitchTests(ITestOutputHelper output) : RenameFixture(patience: 30, settle: 0.4, check: 1, output)
{
    private string Detached => Folder + "-detached";
    private bool IsRecovering => Monitor.GetStatus(Folder)!.IsRecovering;

    /// <summary>存储接上了。挂载点里原来放着的被盖在下面，不会收到删除的通知。</summary>
    private void Attach()
    {
        if (Directory.Exists(Folder)) MoveFolder(Folder, $"{Folder}-leftovers{++_times}");
        MoveFolder(Detached, Folder);
    }

    private int _times;

    private async Task WatchedAgainAsync()
    {
        await UntilAsync(() => IsRecovering);
        await UntilAsync(() => !IsRecovering);
    }

    /// <summary>扫描到一半存储断开，监视已经改为看着露出来的挂载点，扫描才结束。它看到的是存储上的，不能记到挂载点上，不然接回来之后架子都成了刚放进来的。</summary>
    [Theory]
    [InlineData(true)] // 挂载点里还有别的东西
    [InlineData(false)]
    public async Task ScanThatEndsAfterTheStorageIsGone_DoesNotMakeTheShelvesLookNew(bool hasLeftovers)
    {
        Write(At("按年份整理", "2024", "某张专辑", "01.mp3"), "架子上的");
        foreach (var name in new[] { "专辑 1", "专辑 2", "专辑 3", "最后一张" }) Write(At(name, "01.mp3"), name);
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        var listing = _storage.PauseAt(At("最后一张"));
        var scan = await Use<FilesService>().RunAsync(s => s.IdentifyBatchMedia(Folder, new IdentificationOptions(), startMonitoring: false));
        var scanning = Root.GetRequiredService<UnifiedTaskService>().ExecuteParentTaskAsync(scan, null);
        await listing.Reached;
        await Task.Delay(1000); // 其余的都看完
        MoveFolder(Folder, Detached);
        if (hasLeftovers) Write(At("残留的单曲.mp3"), "残留的");
        else Directory.CreateDirectory(Folder);
        await WatchedAgainAsync();
        listing.Continue();
        await scanning;
        Assert.DoesNotContain(At("专辑 1"), Monitor.FindWatched(Folder)!.Seen);
        Attach();
        await WatchedAgainAsync();
        await Task.Delay(Settled); // 等文件写完
        Assert.DoesNotContain("按年份整理", QueuedNames());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>在挂载点里改的名，去核对时没有答复，接着存储接上了，里面有同名的架子和作品。通知说的不是它们：架子不是新放进来的，作品也不用等那次改名。</summary>
    [Fact]
    public async Task FolderRenamedInTheMountPoint_IsNotTakenForTheOneOnTheStorage()
    {
        Write(At("按年份整理", "2024", "某张专辑", "01.mp3"), "架子上的");
        Write(At("某部作品", "01.mp3"), "作品");
        string[] others = ["作品 1.mp3", "作品 2.mp3", "作品 3.mp3"]; // 只有两个同名的，看得出不是同一个文件夹
        foreach (var name in others) Write(At(name), "别的");
        MoveFolder(Folder, Detached);
        Write(At("残留的单曲.mp3"), "残留的");
        foreach (var name in new[] { "新建文件夹", "新建文件夹 (2)" }) Directory.CreateDirectory(At(name));
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        _storage.Hang(Folder);
        MoveFolder(At("新建文件夹"), At("按年份整理"));
        MoveFolder(At("新建文件夹 (2)"), At("某部作品"));
        // 通知不太准的系统上，要看一眼磁盘才知道说的是什么，没有答复时都还排着，见 LooseNoticeTests.FolderReplacedWhileANoticeWaits_DoesNotChangeTheRecords
        if (_storage.HasLooseNotices) await Task.Delay(1500);
        else await UntilAsync(() => Monitor.FindBeingRenamed().IsSupersetOf([At("按年份整理"), At("某部作品")]));
        Attach();
        await UntilAsync(() => Task.FromResult(IsRecovering), seconds: 60);
        _storage.Recover();
        await UntilAsync(() => QueuedNames().Contains(others[0]));
        await UntilAsync(() => !IsRecovering);
        Assert.Empty(Monitor.FindBeingRenamed());
        await Task.Delay(Settled);
        Assert.Equal([.. others, "某部作品"], QueuedNames().Order(StringComparer.Ordinal));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 露出来的挂载点里有和存储上的作品同名的，内容是别的。给它们改名，通知是真的，说的却不是记录里的那些，存储上的作品的收藏、入口和候选都不能跟着走。
    /// 接回来之后还在原处，在存储上真的改名时照样跟过去。
    /// </summary>
    [Theory]
    [InlineData("", false)]
    [InlineData("", true)] // 存储还没有接上时启动
    [InlineData("none", false)]
    [InlineData("none", true)]
    [InlineData("old record", true)] // 升级之前入库的，没有记过是哪个文件
    public async Task FolderRenamedInTheMountPoint_DoesNotTakeTheRecordsOfTheStorage(string kind, bool isStartedLater)
    {
        if (kind == "none") Mount("none");
        void Put(string name, string content) => File.SetLastWriteTimeUtc(Write(At(name.Split('/')), content), DateTime.UtcNow.AddDays(-content.Length));
        Put("A/01.mp3", "存储上的专辑里最大的一首");
        Put("A/02.mp3", "存储上单独登记的");
        Put("歌.mp3", "存储上等着确认的一首歌");
        Put("D/01.mp3", "存储上等着确认的一张专辑");
        Put("G/01.mp3", "存储上没有整张登记的专辑里的一首");
        await ImportAsync(At("A"), "专辑");
        await ImportAsync(At("A", "02.mp3"), "单曲");
        await StageAsync(At("歌.mp3"), "候选");
        await StageAsync(At("D"), "专辑的候选");
        await ImportAsync(At("G", "01.mp3"), "只登记了这一首");
        await ChooseAsync(1, At("A", "01.mp3"));
        await FavoriteAllAsync();
        for (var id = 1; kind == "old record" && id <= 5; id++) await ForgetRecordAsync(id);
        var (before, rows) = (await ReadSourcesAsync(5), await RowsAsync());

        async Task StartAsync()
        {
            Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
            await Monitor.AlignAsync(Folder, again: false, default);
        }
        if (!isStartedLater) await StartAsync();
        MoveFolder(Folder, Detached);
        var watching = isStartedLater ? Task.CompletedTask : WatchedAgainAsync(); // macOS 上马上就发现换了文件夹，晚一点才等就错过了
        Put("A/01.mp3", "挂载点里的");
        Put("A/02.mp3", "也是挂载点里的");
        Put("歌.mp3", "另一首");
        Put("D/01.mp3", "另一张");
        Put("G/01.mp3", "另一首歌");
        await Task.Delay(4000); // 改名之前早就在那里了
        await watching;
        if (isStartedLater) await StartAsync();
        MoveFolder(At("A"), At("B"));
        MoveFolder(At("D"), At("E"));
        MoveFolder(At("G"), At("H"));
        File.Move(At("歌.mp3"), At("另一首歌.mp3"));
        await UntilAsync(() => new[] { "B", "E", "H", "另一首歌.mp3" }.All(QueuedNames().Contains)); // 当作新放进来的
        Assert.Equal(before, await ReadSourcesAsync(5));

        Attach();
        await WatchedAgainAsync();
        await Task.Delay(1000);
        Assert.Equal(before, await ReadSourcesAsync(5));
        Assert.Equal(rows, await RowsAsync());
        Assert.Equal((At("A", "01.mp3"), null), await CheckEntryAsync(1));
        MoveFolder(At("A"), At("C"));
        MoveFolder(At("D"), At("F"));
        MoveFolder(At("G"), At("I"));
        File.Move(At("歌.mp3"), At("新歌.mp3"));
        await UntilRowsAsync("C = 专辑", "C/02.mp3 = 单曲", "F = 专辑的候选", "I/01.mp3 = 只登记了这一首", "新歌.mp3 = 候选");
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 挂载点里留着存储上大部分作品的拷贝，大小和时间都一样，只有一部同名的内容是别的。启动时存储还没有接上，也没有标识可以比较。
    /// 别的都对得上，不管有多少部，都说明不了这一部：给它改名，存储上那一部的收藏、入口和候选都不能跟着走。接回来之后真的改名时照样跟过去。
    /// </summary>
    /// <param name="others">留着拷贝的有几部。</param>
    [Theory]
    [InlineData("imported")]
    [InlineData("pending")]
    [InlineData("old record")] // 升级之前入库的，只知道入库时有多大
    [InlineData("old record", 8)]
    [InlineData("old record", 9)]
    [InlineData("old record", 10)]
    public async Task FolderRenamedInAMountPointWithCopiesOfTheRest_DoesNotTakeTheRecord(string state, int others = 2)
    {
        Mount("none");
        var time = DateTime.UtcNow.AddDays(-3);
        void Put(string path, string content) => File.SetLastWriteTimeUtc(Write(path, content), time);
        var copied = Enumerable.Range(1, others).Select(i => (Name: $"X{i:00}", Content: "两边一模一样的 " + new string('一', i))).ToArray();
        Put(At("A", "01.mp3"), "存储上的那一部，比别的都长一些，挂载点里的那一首短一些");
        if (state == "pending") await StageAsync(At("A"), "候选");
        else await ImportAsync(At("A"), "作品 A");
        if (state != "pending") await ChooseAsync(1, At("A", "01.mp3"));
        foreach (var (name, content) in copied)
        {
            Put(At(name, "01.mp3"), content);
            await ImportAsync(At(name), "作品 " + name);
        }
        await FavoriteAllAsync();
        for (var id = 1; state == "old record" && id <= others + 1; id++) await ForgetRecordAsync(id);
        var (before, rows) = (await ReadSourcesAsync(others + 1), await RowsAsync());

        MoveFolder(Folder, Detached);
        foreach (var (name, content) in copied) Put(At(name, "01.mp3"), content);
        Write(At("A", "01.mp3"), "挂载点里的");
        await Task.Delay(IsMac ? 4000 : 1000); // 改名之前早就在那里了
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        MoveFolder(At("A"), At("B"));
        await UntilAsync(() => QueuedNames().Contains("B")); // 当作新放进来的
        Assert.Equal(before, await ReadSourcesAsync(others + 1));

        Attach();
        await WatchedAgainAsync();
        await Task.Delay(1000);
        Assert.Equal(before, await ReadSourcesAsync(others + 1));
        Assert.Equal(rows, await RowsAsync());
        MoveFolder(At("A"), At("C"));
        await UntilRowsAsync([state == "pending" ? "C = 候选" : "C = 作品 A", .. copied.Select(copy => $"{copy.Name} = 作品 {copy.Name}")]);
        if (state != "pending") Assert.Equal((At("C", "01.mp3"), null), await CheckEntryAsync(1));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>改成升级之前入库的，没有记过是哪些文件。都收藏了。</summary>
    /// <param name="hasSize">知道入库时有多大。0.3.0 之前从 DLsite 入库的不知道，记的是作品页上写的容量。</param>
    private Task MakeOldRecordsAsync(Func<MediaBase, bool> hasSize) => Use<MediaDbContext>().RunAsync(async db =>
    {
        await db.MediaSources.ForEachAsync(source => source.FileKey = source.EntryFileKey = null);
        foreach (var media in await db.Medias.ToListAsync())
        {
            media.Favorites = [new Favorite { Name = "收藏 " + media.Title }];
            if (!hasSize(media)) MakeUnknown(media);
        }
        foreach (var pending in await db.PendingIdentifications.ToListAsync())
        {
            var media = MediaBaseJsonSerializer.Deserialize(pending.MediaBaseJson)!;
            if (hasSize(media)) continue;
            MakeUnknown(media);
            pending.MediaBaseJson = MediaBaseJsonSerializer.Serialize(media);
        }
        return await db.SaveChangesAsync();

        static void MakeUnknown(MediaBase media) => (media.Size, media.Links) = (300_000_000, [new Uri("https://www.dlsite.com/maniax/work/=/product_id/RJ000000.html")]);
    });

    /// <summary>
    /// 0.3.0 之前从 DLsite 入库的，没有记过是哪些文件，大小也是作品页上写的容量，没有凭据可以比。存储断开时，挂载点里同名的还有几个、别的作品是不是一模一样，都说明不了它。
    /// 给它改名，记录、入口和收藏都不能跟着走，新的名字当作新放进来的。接回来之后也还在原来的位置上。
    /// </summary>
    /// <param name="others">挂载点里还有哪几部同名的。</param>
    /// <param name="isOnlyOne">别的作品知道入库时有多大，挂载点里的是它们的拷贝。</param>
    /// <param name="isPending">还没有入库，等着用户确认。</param>
    [Theory]
    [InlineData("")]
    [InlineData("X")]
    [InlineData("XY")]
    [InlineData("XY", true)]
    [InlineData("XY", true, true)]
    public async Task OldRecordWithoutASize_DoesNotFollowInAMountPoint(string others, bool isOnlyOne = false, bool isPending = false)
    {
        foreach (var name in new[] { "A", "X", "Y" })
        {
            Write(At(name, "01.mp3"), "存储上的 " + name);
            await (isPending && name == "A" ? StageAsync(At(name), "作品 A") : ImportAsync(At(name), "作品 " + name));
        }
        if (!isPending) await ChooseAsync(1, At("A", "01.mp3"));
        await MakeOldRecordsAsync(media => isOnlyOne && media.Title != "作品 A");
        var before = await ReadSourcesAsync(3);
        MoveFolder(Folder, Detached);
        foreach (var name in "A" + others) Write(At(name.ToString(), "01.mp3"), (isOnlyOne && name != 'A' ? "存储上的 " : "挂载点里的，不是同一部 ") + name);
        await Task.Delay(IsMac ? 4000 : 1000); // 改名之前早就在那里了
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        MoveFolder(At("A"), At("B"));
        await UntilAsync(() => QueuedNames().Contains("B"));
        Assert.Equal(before, await ReadSourcesAsync(3));
        Attach();
        await WatchedAgainAsync();
        await Task.Delay(1000);
        Assert.Equal(before, await ReadSourcesAsync(3));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 不知道大小的，要有它自己的凭据才跟着改名：升级之后在原来的存储上重新选过入口，入口还是那一个。之后又登记过几部，只能说明那几部自己在这里，说明不了它：
    /// 存储断开的时候登记的，就在露出来的挂载点里，那里同名的是另一部。
    /// </summary>
    /// <param name="isChosen">升级之后重新选过入口。</param>
    /// <param name="isAway">存储断开着，新的登记在挂载点里，改名的也是那里同名的。</param>
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task OldRecordWithoutASize_IsNotProvenByWorksAddedLater(bool isChosen, bool isAway, bool isPending = false)
    {
        Write(At("A", "01.mp3"), "存储上的 A");
        await (isPending ? StageAsync(At("A"), "作品 A") : ImportAsync(At("A"), "作品 A"));
        if (!isPending) await ChooseAsync(1, At("A", "01.mp3"));
        await MakeOldRecordsAsync(_ => false);
        if (isChosen) await ChooseAsync(1, At("A", "01.mp3"));
        var before = await ReadSourcesAsync(1);
        if (isAway)
        {
            MoveFolder(Folder, Detached);
            Write(At("A", "01.mp3"), "挂载点里的，不是同一部");
        }
        for (var i = 1; i <= 3; i++) await ImportAsync(Write(At($"新的 {i}.mp3"), "新的"), $"新的 {i}");
        await Task.Delay(IsMac ? 4000 : 1000); // 改名之前早就在那里了
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        MoveFolder(At("A"), At("B"));
        if (isChosen && !isAway)
        {
            await UntilAsync(async () => (await RowsAsync()).Contains("B = 作品 A"));
            var after = Assert.Single(await ReadSourcesAsync(1));
            Assert.Equal((1, "B", "B/01.mp3"), (after.Id, after.Path, after.Entry));
            Assert.Contains("作品 A 收藏 作品 A", after.Rest);
        }
        else
        {
            await UntilAsync(() => QueuedNames().Contains("B")); // 当作新放进来的
            Assert.Equal(before, await ReadSourcesAsync(1));
        }
        if (isAway)
        {
            Attach();
            await WatchedAgainAsync();
            await Task.Delay(1000);
            Assert.Equal(before, await ReadSourcesAsync(1));
        }
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 知道入库时有多大，升级之后又重新选过入口。挂载点里同名的那一部一样大、差不多大，入口却是另一个文件，就不是它：给它改名，原来的记录、入口、收藏，和里面等着确认的候选都不能跟着走，新的名字当作新放进来的。
    /// 接回来之后在原来的存储上真的改名，照样都跟过去。
    /// </summary>
    /// <param name="size">挂载点里的那一首有多大，存储上的是 1000。</param>
    /// <param name="to">改成什么名字。只改大小写的那几条，改的时候没有在监视，重新开始时才核对：不区分大小写的系统上，按原来的写法也找得到。</param>
    [Theory]
    [InlineData(1000, "B")]
    [InlineData(1040, "B")]
    [InlineData(1000, "ALBUM")]
    [InlineData(1040, "ALBUM")]
    public async Task OldRecordWithAnotherEntryOfAboutTheSameSize_DoesNotFollow(int size, string to)
    {
        var isWatched = to == "B";
        Write(At("Album", "01.mp3"), new string('a', 1000));
        Write(At("Album", "02.mp3"), "单独登记的一首，等着确认");
        await ImportAsync(At("Album"), "作品 A");
        await StageAsync(At("Album", "02.mp3"), "候选");
        await MakeOldRecordsAsync(_ => true);
        await ChooseAsync(1, At("Album", "01.mp3"));
        var before = await ReadSourcesAsync(2);
        Assert.Contains("作品 A 收藏 作品 A", before[0].Rest);
        MoveFolder(Folder, Detached);
        Write(At("Album", "01.mp3"), new string('b', size));
        Write(At("Album", "02.mp3"), "挂载点里的");
        if (!isWatched) MoveFolder(At("Album"), At(to));
        await Task.Delay(IsMac ? 4000 : 1000); // 改名之前早就在那里了
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        if (isWatched)
        {
            MoveFolder(At("Album"), At(to));
            await UntilAsync(() => QueuedNames().Contains(to)); // 当作新放进来的
        }
        Assert.Equal(before, await ReadSourcesAsync(2));
        await ScanOnceAsync();
        Assert.Equal(before, await ReadSourcesAsync(2));

        Attach();
        await WatchedAgainAsync();
        await Task.Delay(1000);
        Assert.Equal(before, await ReadSourcesAsync(2));
        Assert.Equal((At("Album", "01.mp3"), null), await CheckEntryAsync(1));
        MoveFolder(At("Album"), At("C"));
        await UntilRowsAsync("C = 作品 A", "C/02.mp3 = 候选");
        var after = await ReadSourcesAsync(1);
        Assert.Equal((1, "C", "C/01.mp3"), (after[0].Id, after[0].Path, after[0].Entry));
        Assert.Contains("作品 A 收藏 作品 A", after[0].Rest);
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 没有记过是哪些文件的旧记录，选过入口的只看入口还是不是那一个。标识证明不了的，大小、时间和内容都没有变才算，整个库搬到新硬盘上就是这样。入口说不清的时候，一共有多大也不能替它作证。
    /// </summary>
    /// <param name="now">那个位置上的入口现在怎样。</param>
    /// <param name="chosen">选的是哪一个，没有选过的为空。</param>
    [Theory]
    [InlineData("the same", true)]
    [InlineData("the same, rewritten", true)]
    [InlineData("a copy on a new disk", true)]
    [InlineData("another one of the same size", false)]
    [InlineData("another one of the same size and time", false)]
    [InlineData("another one, 4% larger", false)]
    [InlineData("missing", false)]
    [InlineData("the same, without identities", true)]
    [InlineData("the same, rewritten, without identities", false)]
    [InlineData("unreadable", null)]
    [InlineData("another one, 4% larger", true, "outside")] // 放在外面的说明不了这里，和没有选过一样，只看一共有多大
    [InlineData("another one, 4% larger", true, "none")]
    [InlineData("another one, twice as large", false, "none")]
    public void OldRecord_IsProvenByTheEntryIfThereIsOne(string now, bool? expected, string chosen = "inside")
    {
        var (place, song) = (At("作品"), At("作品", "01.mp3"));
        var time = DateTime.UtcNow.AddDays(-3);
        File.SetLastWriteTimeUtc(Write(song, new string('a', 1000)), time);
        var entry = chosen == "outside" ? Write(At("启动.exe"), "放在外面的") : song;
        var (hasIdentity, isUnreadable) = (!now.Contains("without identities"), false);
        FoundFile Inspect(string path) => isUnreadable ? new(PathState.Unknown, false, null)
            : _storage.Inspect(path) is var found && hasIdentity ? found : found with { Identity = null };
        var mark = FileMark.Read(entry, Inspect)!.TakePrint(entry).ToString();
        var source = new SourceService.SeenSource(1, place, chosen == "none" ? null : entry, chosen == "none" ? null : mark, IsFolder: true, FileKey: null, IsImported: true, Size: 1000, Links: null, Draft: null);
        if (now.StartsWith("the same, rewritten")) File.AppendAllText(song, "新的标签");
        else if (now == "missing") File.Move(song, At("作品", "改了名的.mp3"));
        else if (now.StartsWith("a"))
        {
            File.Move(song, At("原来的.mp3")); // 留着，新的用不上它的编号
            Write(song, new string(now.StartsWith("a copy") ? 'a' : 'b', now.EndsWith("4% larger") ? 1040 : now.EndsWith("twice as large") ? 2000 : 1000));
            if (now.StartsWith("a copy") || now.EndsWith("time")) File.SetLastWriteTimeUtc(song, time);
        }
        isUnreadable = now == "unreadable";
        if (expected == null) Assert.Throws<IOException>(() => source.IsAt(place, Inspect));
        else Assert.Equal(expected, source.IsAt(place, Inspect));
    }

    /// <summary>
    /// 只扫描一次，没有在监视。正在问站点的时候存储断开了，露出来的挂载点里放着一个说明文件，看上去像是只少了正在识别的那一个。不会有谁再来识别它，结果不能丢掉、还说成功了：
    /// 匹配上的等用户确认，站点没有答复的留在待识别。接回来之后再扫描一遍，还是只有这一条，也还认得出是原来的文件。
    /// </summary>
    /// <param name="isAttachedLate">去看它的那一刻，存储才刚刚接上，那之前露出来的也是这个挂载点。</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(true, true)]
    public async Task StorageDetachedWhileTheSiteIsAsked_DoesNotLoseTheResult(bool isMatched, bool isAttachedLate = false)
    {
        var mountPoint = Folder + "-mount";
        Write(Path.Combine(mountPoint, "说明.txt"), "这里应该挂载着存储");
        Write(At("A.mp3"), "作品");
        var answers = 0;
        var site = HoldSite(_ => isMatched || answers++ > 0 ? AudioWork("作品", "1") : throw new TimeoutException());
        Root.GetRequiredService<Config>().Tasks.RetryCount = 0;
        var runner = Root.GetRequiredService<UnifiedTaskService>();
        var task = await ScanOnceAsync();
        void Switch(string from, string to)
        {
            MoveFolder(Folder, to);
            MoveFolder(from, Folder);
        }
        if (isAttachedLate)
        {
            Switch(mountPoint, Detached);
            var isAttached = false;
            _storage.Alter = (path, found) =>
            {
                if (isAttached || path != At("A.mp3") || !Environment.StackTrace.Contains("LookAsync")) return found;
                isAttached = true;
                Switch(Detached, mountPoint);
                return new StorageProbe().Inspect(path);
            };
        }
        var identifying = runner.ExecuteTaskAsync(task, null);
        await site.UntilAskedAsync();
        Switch(mountPoint, Detached);
        site.Answer();
        await identifying;
        Assert.Equal([isMatched ? "A.mp3 = 作品" : "A.mp3 = "], await RowsAsync());
        Assert.Equal(isMatched, runner.GetExecutionHistory().Single(item => item.TaskId == task).Success);
        var source = await Use<MediaDbContext>().RunAsync(db => db.MediaSources.AsNoTracking().SingleAsync());
        Assert.Equal(isMatched ? null : SiteProblem.Timeout, source.SiteFailures?.Single().Problem);

        Attach();
        Assert.True(SeenFile.HasSameContent(source.FileKey, At("A.mp3")));
        await runner.ExecuteTaskAsync(await ScanOnceAsync(), null);
        Assert.Equal(["A.mp3 = 作品"], await RowsAsync());
        await Use<FilesService>().RunAsync(async s => await s.CommitAsync((await Use<PendingIdentificationService>().RunAsync(p => p.LoadDraftAsync(source.Id)))!));
        Assert.Equal(["A.mp3 = 作品"], await RowsAsync());
    }

    /// <summary>
    /// 入口放在作品外面的：别处的启动器，视频旁边的字幕。它不跟着作品走，还在原处只能说明它自己，不能证明挂载点里同名的就是原来的作品。
    /// </summary>
    [Theory]
    [InlineData("A", "B")]
    [InlineData("A.mp3", "B.mp3")]
    public async Task OldRecordWithAnEntryElsewhere_IsNotProvenByIt(string from, string to)
    {
        string Main(string name) => name.EndsWith(".mp3") ? At(name) : At(name, "01.mp3");
        Write(Main(from), "存储上的 A");
        await ImportAsync(At(from), "作品 A");
        await MakeOldRecordsAsync(_ => false);
        await ChooseAsync(1, Write(Path.Combine(Folder + "-tools", "启动.exe"), "放在别处的启动器"));
        var before = await ReadSourcesAsync(1);
        MoveFolder(Folder, Detached);
        Write(Main(from), "挂载点里的，不是同一部");
        Write(At("别的.txt"), "x");
        await Task.Delay(IsMac ? 4000 : 1000); // 改名之前早就在那里了
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        MoveFolder(At(from), At(to));
        await UntilAsync(() => QueuedNames().Contains(to)); // 当作新放进来的
        Assert.Equal(before, await ReadSourcesAsync(1));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 升级之前入库的番剧，没有记过是哪些文件，之后又放进去过几集，大小也对不上了。最早的那几集加起来还是入库时那么大的，改名要跟过去。
    /// 以前的那几集也换过的，别的还在的再多、升级之后又加过几部，都说明不了它，挂载点里可能也是那样：记录留在原处，新的名字当作新放进来的。
    /// </summary>
    /// <param name="newer">以前的那几集换没换过，升级之后又加了几部，现在怎么样了。</param>
    [Theory]
    [InlineData(12, "")]
    [InlineData(12, "replaced")]
    [InlineData(12, "replaced, others added")]
    [InlineData(12, "many deleted")]
    [InlineData(2, "")]
    [InlineData(1, "")]
    [InlineData(1, "replaced, others added")]
    public async Task OldSeriesWithMoreEpisodesSince_AreFollowedWhenTheyAreRenamed(int count, string newer)
    {
        PretendTheyAreOld();
        for (var i = 1; count == 1 && i <= 5; i++) // 以前的只剩一部，别的都看完就删了
        {
            await ImportAsync(Write(At($"看完删掉的 {i}.mp3"), "看完"), $"看完删掉的 {i}");
            await ForgetRecordAsync(i);
            File.Delete(At($"看完删掉的 {i}.mp3"));
        }
        var deleted = (await RowsAsync()).Length;
        for (var i = 1; i <= count; i++)
        {
            Write(At($"番剧 {i:00}", "01.mp3"), new string('一', 100 + i));
            await ImportAsync(At($"番剧 {i:00}"), $"番剧 {i:00}");
        }
        for (var i = 1; i <= count; i++) await ForgetRecordAsync(deleted + i);
        for (var i = 1; i <= count; i++)
        {
            if (newer.StartsWith("replaced")) Write(At($"番剧 {i:00}", "01.mp3"), new string('改', 50)); // 第一集还换过
            for (var n = 2; n <= 4; n++) Write(At($"番剧 {i:00}", $"0{n}.mp3"), new string('二', 100 + n));
        }
        for (var i = 1; i <= (newer == "many deleted" ? 15 : newer.EndsWith("others added") ? 3 : 0); i++)
        {
            await ImportAsync(Write(At($"新番 {i}.mp3"), "新番"), $"新番 {i}");
            if (newer != "many deleted") continue;
            await ForgetRecordAsync(count + i);
            File.Delete(At($"新番 {i}.mp3"));
        }
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        var looked = new ConcurrentBag<string>();
        _storage.Failing = path =>
        {
            if (path.StartsWith(At("番剧"))) looked.Add(path);
            return null;
        };
        await Monitor.AlignAsync(Folder, again: true, default);
        var isFollowed = !newer.StartsWith("replaced");
        Assert.Empty(looked); // 改名的时候才看，不用每次核对都看一遍
        MoveFolder(At("番剧 01"), At("番剧 01 改名"));
        if (!isFollowed) await UntilAsync(() => QueuedNames().Contains("番剧 01 改名"));
        await UntilAsync(async () => (await RowsAsync()).Contains((isFollowed ? "番剧 01 改名" : "番剧 01") + " = 番剧 01"));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 监视期间换成了更好的版本、改过标签，标识和内容都认不出来了。之后监听重新开始过，看着的还是那块存储，再改名时照样要跟过去，专辑里单独登记的歌也一起跟。
    /// </summary>
    /// <param name="how">
    /// 监听为什么重新开始。存储停顿了几秒，或者网络盘上有说不清的变化，看着的一直是同一个文件夹。存储断开过，或者重新启动了程序，要看放着它们的还是不是登记时的那个文件夹。
    /// </param>
    [Theory]
    [InlineData("none", "hiccup")]
    [InlineData("none", "network")]
    [InlineData("", "reattached")]
    [InlineData("", "restarted")]
    [InlineData("renumbered folders", "restarted")] // Windows 上的 exFAT 和 Samba，标识证明不了什么，但是看得出还是那个卷
    public async Task WorkReplacedWhileWatching_IsFollowedEvenAfterTheWatchStartsAgain(string kind, string how)
    {
        if (kind == "") PretendTheyAreOld();
        else Mount(kind);
        Write(At("专辑", "01.mp3"), "专辑里最大的一首");
        await ImportAsync(Write(At("作品.mp3"), "作品"), "作品");
        await ImportAsync(Write(At("专辑", "02.mp3"), "单曲"), "单曲");
        await ImportAsync(At("专辑"), "专辑");
        foreach (var name in new[] { "别的 1", "别的 2" }) await ImportAsync(Write(At(name + ".mp3"), name), name);
        var (mounted, subscribed) = (_storage.Alter!, 0);
        _storage.Alter = (path, found) =>
        {
            if (path == Folder) Interlocked.Increment(ref subscribed);
            return mounted(path, found);
        };
        _storage.IsOnNetwork = how == "network";
        async Task StartAsync()
        {
            Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
            await Monitor.AlignAsync(Folder, again: false, default);
        }
        await StartAsync();
        await Task.Delay(IsMac ? 4000 : 2500); // 等它核对过两遍，知道里面有什么
        var before = Volatile.Read(ref subscribed);
        Retag(At("作品.mp3"));
        File.Move(At("专辑", "02.mp3"), At("专辑", "02.mp3.bak")); // 原来的留作备份，还在专辑里
        Write(At("专辑", "02.mp3"), "单曲，改过标签");
        Directory.SetLastWriteTimeUtc(At("专辑"), DateTime.UtcNow.AddHours(-1));
        if (how == "hiccup")
        {
            _storage.Failing = path => path == Folder ? new IOException("网络断了一下") : null;
            await UntilAsync(() => IsRecovering);
            _storage.Failing = null;
        }
        else if (how == "reattached")
        {
            MoveFolder(Folder, Detached);
            Write(At("残留的.txt"), "残留的");
            await WatchedAgainAsync();
            Attach();
            await WatchedAgainAsync();
        }
        else if (how == "restarted")
        {
            await Monitor.StopAsync(Folder);
            await StartAsync();
        }
        await UntilAsync(() => Volatile.Read(ref subscribed) > before && !IsRecovering && Monitor.FindWatched(Folder) != null);
        await Monitor.AlignAsync(Folder, again: true, default);
        await RenameAsync(("作品.mp3", "改过的名字.mp3"), ("专辑", "专辑 改名"));
        await UntilRowsAsync("别的 1.mp3 = 别的 1", "别的 2.mp3 = 别的 2", "专辑 改名 = 专辑", "专辑 改名/02.mp3 = 单曲", "改过的名字.mp3 = 作品");
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 存储停顿的那几秒里，或者程序没有运行的时候，登记过的改了名，另一部用了它的名字。原来的那一个还在，看得出现在叫这个名字的不是它，给它改名时记录不能跟着走。
    /// </summary>
    [Theory]
    [InlineData("hiccup")]
    [InlineData("restarted")]
    public async Task NameGivenToAnotherWorkWithoutANotice_DoesNotTakeTheRecord(string how)
    {
        if (IsMac && how == "hiccup") return; // 这里是本机改的，重新监听之后 macOS 会补发通知。别的电脑改的不会
        PretendTheyAreOld();
        foreach (var name in new[] { "作品", "别的 1", "别的 2", "别的 3" }) await ImportAsync(Write(At(name + ".mp3"), name), name);
        async Task StartAsync()
        {
            Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
            await Monitor.AlignAsync(Folder, again: false, default);
        }
        await StartAsync();
        if (how == "restarted") await Monitor.StopAsync(Folder);
        else
        {
            _storage.Failing = path => path == Folder ? new IOException("网络断了一下") : null;
            await UntilAsync(() => IsRecovering);
        }
        File.Move(At("作品.mp3"), At("原来的.mp3"));
        Write(At("作品.mp3"), "完全不同的另一部");
        _storage.Failing = null;
        if (how == "restarted") await StartAsync();
        await UntilAsync(() => !IsRecovering && Monitor.FindWatched(Folder) != null);
        await Monitor.AlignAsync(Folder, again: false, default);
        Assert.False(Monitor.FindWatched(Folder)!.Recognises(At("作品.mp3")));
        File.Move(At("作品.mp3"), At("另一部.mp3"));
        await UntilAsync(() => QueuedNames().Contains("另一部.mp3")); // 当作新放进来的
        Assert.DoesNotContain("另一部.mp3 = 作品", await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>两块移动硬盘轮流接在同一个位置上，系统给的设备号也一样，都登记过。第二块上有一个和第一块上同名的，给它改名，第一块上那一部的记录不能跟着走。</summary>
    [Fact]
    public async Task DisksUsedInTurn_DoNotTakeEachOthersRecords()
    {
        PretendTheyAreOld();
        async Task PutAsync(string name)
        {
            Write(At(name, "01.mp3"), "专辑 " + name);
            await ImportAsync(At(name), name);
        }
        foreach (var name in new[] { "A", "X" }) await PutAsync(name);
        MoveFolder(Folder, Detached);
        foreach (var name in new[] { "P", "Q", "R" }) await PutAsync(name);
        Write(At("A", "01.mp3"), "第二块上另一张也叫 A 的专辑");
        var rows = await RowsAsync();
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        MoveFolder(At("A"), At("B"));
        await UntilAsync(() => QueuedNames().Contains("B")); // 当作新放进来的
        Assert.Equal(rows, await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 标识只证明得了它自己所在的那块存储。存储断开的时候，挂载点里残留的几首也登记过，它们当然对得上；作品在另一块单独挂载的存储上、那一块断开了，外面这块的也都对得上。
    /// 这时有一个同名的，给它改名，记录都不能跟着走。
    /// </summary>
    [Theory]
    [InlineData("leftover")]
    [InlineData("leftover, old records")]
    [InlineData("three leftovers, old records")] // 升级之后存储上也加过一部，看得出登记时不是同一个文件夹
    [InlineData("another storage")]
    public async Task IdentitiesOfOtherWorks_OnlySpeakForTheirOwnStorage(string kind)
    {
        var isAnother = kind == "another storage";
        var isAttached = true;
        _storage.Alter = (path, found) => found.Identity is { } identity && isAnother && isAttached && SourcePresence.IsInside(At("A"), path)
            ? found with { Identity = string.Join(':', identity.Split(':').Select((part, i) => i == 1 ? "99" : part)) } : found; // 在另一个设备上
        foreach (var name in new[] { "A", "X", "Y" })
        {
            Write(At(name, "01.mp3"), "存储上的 " + name);
            await ImportAsync(At(name), "作品 " + name);
        }
        if (kind.EndsWith("old records")) for (var i = 1; i <= 3; i++) await ForgetRecordAsync(i);
        if (kind.StartsWith("three")) await ImportAsync(Write(At("升级之后加的.mp3"), "新的"), "升级之后加的");
        isAttached = false;
        if (isAnother) DeleteFolder(At("A"));
        else
        {
            MoveFolder(Folder, Detached);
            foreach (var name in new[] { "X", "Y" }) Write(At(name, "01.mp3"), "挂载点里的，长得多的另一部 " + name);
            for (var i = 1; i <= (kind.StartsWith("three") ? 3 : 1); i++) await ImportAsync(Write(At($"残留的 {i}.mp3"), "残留的"), $"残留的 {i}");
        }
        Write(At("A", "01.mp3"), "挂载点里的，长得多的另一部 A");
        var rows = await RowsAsync();
        await Task.Delay(4000); // 改名之前早就在那里了
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        MoveFolder(At("A"), At("B"));
        await UntilAsync(() => QueuedNames().Contains("B")); // 当作新放进来的
        Assert.Equal(rows, await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 刚改了名，正要去核对时存储断开了，看到的是露出来的挂载点。那里没有新的名字，不能当成改了名的已经不在了。
    /// 那里也有一个叫新名字的，不能当成换成了别的。接回来之后专辑和里面单独登记的歌都要跟过去。
    /// </summary>
    [Theory]
    [InlineData("none", false)]
    [InlineData("none", true)]
    [InlineData("number", false)] // 重新挂载之后标识变了一半，内容没有变
    [InlineData("number", true)]
    [InlineData("creation time", false)]
    [InlineData("creation time", true)]
    public async Task FolderRenamedRightBeforeTheStorageIsLost_KeepsItsRecords(string changed, bool isNameInTheMountPoint)
    {
        if (IsMac && changed == "number") return; // 编号变了的当作拷出来的另一份
        Mount(changed);
        Write(At("旧名字", "01.mp3"), "专辑里最大的一首");
        Write(At("旧名字", "02.mp3"), "单独登记的");
        Write(At("说明.txt"), "x");
        await ImportAsync(At("旧名字"), "专辑");
        await ImportAsync(At("旧名字", "02.mp3"), "单曲");
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default); // 开始时的核对也会去看新名字，要等到的是收到通知之后的那一次
        var looking = _storage.PauseAt(At("新名字"));
        MoveFolder(At("旧名字"), At("新名字"));
        await looking.Reached;
        MoveFolder(Folder, Detached);
        Write(At("残留的单曲.mp3"), "残留的");
        if (isNameInTheMountPoint) foreach (var name in new[] { "01.mp3", "02.mp3" }) Write(At("新名字", name), "挂载点里的 " + name);
        looking.Continue();
        await WatchedAgainAsync();
        await Task.Delay(1000);
        Mount(changed, again: true);
        Attach();
        await WatchedAgainAsync();
        await UntilRowsAsync("新名字 = 专辑", "新名字/02.mp3 = 单曲");

        // 又断开、恢复了一次，标识再变一次，也不会跑到别处
        MoveFolder(Folder, Detached);
        Write(At("新名字", "02.mp3"), "挂载点里同名的");
        await WatchedAgainAsync();
        Mount(changed);
        Attach();
        await WatchedAgainAsync();
        await Task.Delay(1000);
        Assert.Equal(["新名字 = 专辑", "新名字/02.mp3 = 单曲"], await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 作品改了名，它原来的名字又给了架子，后一次要等前一次先有结论，这时存储断开了。断开期间作品又改了一次名，标识认得出来。
    /// 两次改名都看完了才能核对记录，不然会跳过它们的名字，记录就一直指着架子。
    /// </summary>
    [Fact]
    public async Task WorkRenamedAgainWhileTheStorageIsAway_IsFollowedEvenIfItsNameWasReused()
    {
        Write(At("按年份整理", "2024", "某张专辑", "01.mp3"), "架子上的");
        Write(At("说明.txt"), "x");
        await ImportAsync(Path.GetDirectoryName(Write(At("作品", "01.mp3"), "作品"))!, "作品");
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        var looking = _storage.PauseAt(At("作品 改名"));
        await RenameAsync(("作品", "作品 改名"), ("按年份整理", "作品"));
        await looking.Reached;
        MoveFolder(Folder, Detached);
        Write(At("残留的单曲.mp3"), "残留的");
        looking.Continue();
        await WatchedAgainAsync();
        MoveFolder(Path.Combine(Detached, "作品 改名"), Path.Combine(Detached, "作品 又改名"));
        Attach();
        await WatchedAgainAsync();
        await UntilRowsAsync("作品 又改名 = 作品");
        await Task.Delay(Settled);
        Assert.DoesNotContain("作品", QueuedNames()); // 现在叫这个名字的是架子
        await Monitor.StopAsync(Folder);
    }

    /// <summary>没匹配上的来源改成了好认的名字，还没有来得及按新名字识别，存储就断开了。补扫只看登记过没有，不能指望它，接回来之后要接着等。</summary>
    [Fact]
    public async Task SourceRenamedRightBeforeTheStorageIsLost_IsIdentifiedOnceItIsBack()
    {
        await Use<SourceService>().RunAsync(s => s.AddMediaSourceAsync(new MediaSource(Write(At("看不懂的名字.mp3"), "内容"))));
        Write(At("说明.txt"), "x");
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        File.Move(At("看不懂的名字.mp3"), At("作品的名字.mp3"));
        await UntilRowsAsync("作品的名字.mp3 = ");
        MoveFolder(Folder, Detached);
        Write(At("残留的单曲.mp3"), "残留的");
        await WatchedAgainAsync();
        await Task.Delay(Settled);
        Assert.DoesNotContain("作品的名字.mp3", QueuedNames());
        Attach();
        await UntilAsync(() => QueuedNames().Contains("作品的名字.mp3"));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 开始监听的那一下，挂载点里刚好放进来一个和架子同名的、又有一个改成了作品的名字，存储接着就接上了。这一次没有监听成，
    /// 收到的通知说的是挂载点里的，不能算到存储上：架子不是刚放进来的，作品的记录也没有变。
    /// </summary>
    [Fact]
    public async Task NoticesFromAWatchThatNeverBegan_AreNotTakenForTheStorage()
    {
        Write(At("按年份整理", "2024", "某张专辑", "01.mp3"), "架子上的");
        await ImportAsync(Path.GetDirectoryName(Write(At("某部作品", "01.mp3"), "作品"))!, "作品");
        Write(At("别的作品.mp3"), "别的");
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        MoveFolder(Folder, Detached);
        Directory.CreateDirectory(At("新建文件夹"));
        var isAttached = false;
        _storage.Alter = (path, found) =>
        {
            if (path != Folder || isAttached) return found;
            isAttached = true;
            Write(At("按年份整理", "01.mp3"), "挂载点里同名的");
            MoveFolder(At("新建文件夹"), At("某部作品"));
            Thread.Sleep(IsMac ? 2500 : 500); // 等系统的通知
            Attach();
            return found;
        };
        await UntilAsync(() => isAttached);
        await UntilAsync(() => QueuedNames().Contains("别的作品.mp3"));
        await UntilAsync(() => !IsRecovering);
        // 之后放进来的分成两碟，里面没有直接放着歌，看上去和架子一样。它是新的，要识别，而且只识别一次
        Write(At("两碟专辑", "Disc 1", "01.mp3"), "第一碟");
        Write(At("两碟专辑", "Disc 2", "01.mp3"), "第二碟");
        await UntilAsync(() => QueuedNames().Contains("两碟专辑"));
        await Task.Delay(Settled);
        Assert.Equal(new[] { "两碟专辑", "别的作品.mp3" }.Order(), QueuedNames().Order());
        Assert.Equal(["某部作品 = 作品"], await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 存储上刚改了名，还没有核对完就断开了，要等它回来。正在开始监听露出来的挂载点时，那里同名的又改了一次名，存储接着就接上了，这一次没有监听成。
    /// 它收到的通知说的是挂载点里的，不能改写存储上正在等的那一次。不然恢复之后去找的是存储上没有的名字，收藏就一直留在原处。
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("none")]
    public async Task NoticesFromAWatchThatNeverBegan_DoNotChangeTheRenamesThatAreWaiting(string kind)
    {
        Mount(kind);
        foreach (var name in new[] { "01.mp3", "02.mp3", "03.mp3" }) Write(At("A", name), "存储上的 " + name);
        foreach (var name in new[] { "别的 1.mp3", "别的 2.mp3", "别的 3.mp3" }) Write(At(name), name); // 靠它们认得出接回来的是原来的存储
        await ImportAsync(At("A"), "专辑");
        await ImportAsync(At("A", "02.mp3"), "单曲");
        await StageAsync(At("A", "03.mp3"), "候选");
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        var looking = _storage.PauseAt(At("B"));
        MoveFolder(At("A"), At("B"));
        await looking.Reached;
        MoveFolder(Folder, Detached);
        foreach (var name in new[] { "01.mp3", "02.mp3", "03.mp3" }) Write(At("B", name), "挂载点里的 " + name);
        var (mounted, waiting) = (_storage.Alter!, default(string[]));
        _storage.Alter = (path, found) =>
        {
            if (path != Folder || waiting != null) return mounted(path, found);
            waiting = [];
            MoveFolder(At("B"), At("C"));
            Thread.Sleep(IsMac ? 2500 : 500); // 等系统的通知
            Attach();
            waiting = [.. Monitor.FindBeingRenamed()];
            return mounted(path, found);
        };
        looking.Continue();
        await UntilAsync(() => waiting is { Length: > 0 });
        Assert.Equal([At("B")], waiting!);
        await UntilRowsAsync("B = 专辑", "B/02.mp3 = 单曲", "B/03.mp3 = 候选");
        await Task.Delay(Settled);
        Assert.Equal(new[] { "B = 专辑", "B/02.mp3 = 单曲", "B/03.mp3 = 候选" }.Order(), await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>开始监听的那一下，刚列完里面有什么，作品就改了名，又放进来了新的。存储好好的，这次监听成了，这时收到的通知都要处理，记录跟过去，新的也识别。</summary>
    [Fact]
    public async Task ChangesWhileSubscribing_AreHandledOnceTheWatchHasBegun()
    {
        Mount("none"); // 没有标识，补扫时认不出改了名的，只能靠通知
        await ImportAsync(Path.GetDirectoryName(Write(At("A", "01.mp3"), "专辑"))!, "专辑");
        Write(At("别的.mp3"), "别的");
        var (mounted, isChanged) = (_storage.Alter!, false);
        _storage.Alter = (path, found) =>
        {
            if (path != Folder || isChanged) return mounted(path, found);
            isChanged = true;
            MoveFolder(At("A"), At("B"));
            Write(At("新来的.mp3"), "新的");
            Thread.Sleep(IsMac ? 2500 : 500); // 等系统的通知
            return mounted(path, found);
        };
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        Assert.True(isChanged);
        await UntilRowsAsync("B = 专辑");
        await UntilAsync(() => QueuedNames().Contains("新来的.mp3"));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>开始监听的那一下，刚列完挂载点里面的，存储就接上了。列出来的和标识不是同一个文件夹的，要重新来过。</summary>
    [Fact]
    public async Task StorageAttachedWhileSubscribing_DoesNotMakeTheShelvesLookNew()
    {
        Write(At("按年份整理", "2024", "某张专辑", "01.mp3"), "架子上的");
        Write(At("别的作品.mp3"), "别的");
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        MoveFolder(Folder, Detached);
        Write(At("残留的单曲.mp3"), "残留的");
        var isAttached = false;
        _storage.Alter = (path, found) =>
        {
            if (path != Folder || isAttached) return found;
            isAttached = true;
            Attach();
            return found with { Identity = FileIdentity.Read(Folder) };
        };
        await UntilAsync(() => isAttached);
        await UntilAsync(() => QueuedNames().Contains("别的作品.mp3"));
        await UntilAsync(() => !IsRecovering);
        await Task.Delay(Settled);
        Assert.Equal(["别的作品.mp3"], QueuedNames());
        await Monitor.StopAsync(Folder);
    }

    [Fact]
    public async Task FolderCreatedInTheMountPoint_IsNotTakenForTheShelfOnTheStorage()
    {
        // 存储还没有接上，别的程序往挂载点里建了一个文件夹。等它写完的时候存储接上了，里面有一个同名的架子
        var shelf = At("按年份整理");
        Write(At("按年份整理", "2024", "某张专辑", "01.mp3"), "架子上的");
        Write(At("别的作品.mp3"), "别的");
        MoveFolder(Folder, Detached);
        Write(At("残留的单曲.mp3"), "残留的");
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        var checking = _storage.PauseAt(shelf);
        Directory.CreateDirectory(shelf);
        await checking.Reached;
        Attach();
        checking.Continue();
        await UntilAsync(() => QueuedNames().Contains("别的作品.mp3"));
        await Task.Delay(Settled);
        Assert.Equal(["别的作品.mp3"], QueuedNames());
    }

    /// <summary>启动时存储还没有接上，露着空的挂载点，文件系统又不提供标识。接上之后里面原来有什么没有看过，分不出来，架子都算早就在那里。</summary>
    [Fact]
    public async Task StorageAttachedAfterStartup_IsNotFullOfNewWorks()
    {
        Mount("none");
        Write(At("按年份整理", "2024", "某张专辑", "01.mp3"), "架子上的");
        Write(At("别的作品.mp3"), "别的");
        MoveFolder(Folder, Detached);
        Directory.CreateDirectory(Folder);
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        Attach();
        await UntilAsync(() => QueuedNames().Contains("别的作品.mp3"));
        await Task.Delay(Settled);
        Assert.Equal(["别的作品.mp3"], QueuedNames());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>断开之后露出来的是挂载点，监视改为看着它。接回来之后要和原来那块盘上的比，不能和挂载点的比：早就在那里的整理用的文件夹会全成了刚放进来的。</summary>
    [Theory]
    [InlineData("none", "empty")] // 文件系统不提供标识
    [InlineData("none", "mostly gone")] // 断开期间大部分都拿走了，和原来的对不太上
    [InlineData("none", "leftovers")] // 挂载点里也有一个同名的，看上去也像是那块盘
    [InlineData("number", "empty")] // 重新挂载之后编号会变
    [InlineData("", "empty")]
    public async Task MountPoint_DoesNotReplaceWhatWasSeenOnTheStorage(string changed, string what)
    {
        Write(At("按年份整理", "2024", "某张专辑", "01.mp3"), "架子上的");
        Write(At("别的作品.mp3"), "别的");
        string[] gone = what == "mostly gone" ? ["一", "二", "三", "四"] : [];
        foreach (var name in gone) Write(At(name, "01.mp3"), name);
        Mount(changed);
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);

        MoveFolder(Folder, Detached);
        Directory.CreateDirectory(Folder);
        if (what == "leftovers") Write(At("别的作品.mp3"), "残留的");
        await WatchedAgainAsync(); // 看着挂载点
        Write(Path.Combine(Detached, "两碟专辑", "Disc 1", "01.mp3"), "第一碟");
        Write(Path.Combine(Detached, "两碟专辑", "Disc 2", "01.mp3"), "第二碟");
        foreach (var name in gone) DeleteFolder(Path.Combine(Detached, name));
        Attach();
        if (changed == "number") Mount(changed, again: true);
        await UntilAsync(() => QueuedNames().Contains("两碟专辑"));
        await UntilAsync(() => !IsRecovering);
        await Task.Delay(Settled); // 等文件写完
        Assert.Equal(["两碟专辑"], QueuedNames().Where(name => name != "别的作品.mp3"));
    }

    [Theory]
    [InlineData("before", true)] // 存储接上了，监视还没有发现
    [InlineData("during", true)] // 正在重新监听
    [InlineData("after", true)] // 刚刚重新监听
    [InlineData("after", false)] // 断开的时候文件夹不见了，不是露出了挂载点
    public async Task ScanWhileTheStorageIsReattached_TakesOnlyWhatWasPutInMeanwhile(string moment, bool hasMountPoint)
    {
        var shelf = At("按年份整理");
        Write(At("按年份整理", "2024", "某张专辑", "01.mp3"), "架子上的");
        Write(At("别的作品.mp3"), "别的");
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));

        // 断开期间放进来一张分成两碟的专辑
        MoveFolder(Folder, Detached);
        if (hasMountPoint) Write(At("残留的单曲.mp3"), "残留的");
        await UntilAsync(() => IsRecovering);
        if (hasMountPoint) await UntilAsync(() => !IsRecovering);
        Write(Path.Combine(Detached, "两碟专辑", "Disc 1", "01.mp3"), "第一碟");
        Attach();

        // 扫描列到架子时停下，到了那个时候再继续
        var listing = _storage.PauseAt(shelf);
        var scan = await Use<FilesService>().RunAsync(s => s.IdentifyBatchMedia(Folder, new IdentificationOptions(), startMonitoring: false));
        var scanning = Root.GetRequiredService<UnifiedTaskService>().ExecuteParentTaskAsync(scan, null);
        await listing.Reached;
        var (switching, proceed) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new ManualResetEventSlim(moment != "during"));
        if (moment == "during")
        {
            _storage.Alter = (path, found) =>
            {
                if (path == Folder && switching.TrySetResult()) proceed.Wait();
                return found;
            };
            await switching.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        if (moment == "after")
        {
            await UntilAsync(() => IsRecovering);
            await UntilAsync(() => !IsRecovering);
        }
        listing.Continue();
        await scanning;
        proceed.Set();

        await UntilAsync(() => QueuedNames().Contains("两碟专辑"));
        await UntilAsync(() => !IsRecovering);
        await Task.Delay(Settled); // 重新监听之后还要等文件写完
        Assert.Equal(["两碟专辑"], QueuedNames().Where(name => name != "别的作品.mp3"));
    }
}
