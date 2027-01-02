using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Identification;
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
public sealed class StorageSwitchTests(ITestOutputHelper output) : MountFixture(output)
{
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
        else await UntilAsync(async () => (await FindBeingRenamedAsync()).IsSupersetOf([At("按年份整理"), At("某部作品")]));
        Attach();
        await UntilAsync(() => Task.FromResult(IsRecovering), seconds: 60);
        _storage.Recover();
        await UntilAsync(() => QueuedNames().Contains(others[0]));
        await UntilAsync(() => !IsRecovering);
        Assert.Empty(await FindBeingRenamedAsync());
        await Task.Delay(Settled);
        Assert.Equal([.. others, "某部作品"], QueuedNames().Order(StringComparer.Ordinal));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// exFAT 上，监视的文件夹移走之后又在原处新建一个，编号正好一样。旧的监听还挂在移走的那一个上，它里面改了名，通知说的是原来的位置，不能改到新文件夹里同名的头上。
    /// 看出来之后重新监听，补扫新文件夹里的，之后放进来的照样收。里面整理用的架子早就在那里，和原来那个文件夹里有什么没有关系，不能当成刚放进来的。移走的那一个不能一直开着，不然删不掉。
    /// </summary>
    /// <param name="isSimulated">照 exFAT 的样子编号。不然用磁盘自己的，storage-check 会在 FAT32 和 exFAT 上也跑一遍。</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FolderReplacedByOneWithTheSameNumber_IgnoresNoticesFromTheOldOne(bool isSimulated)
    {
        if (isSimulated) _storage.ReusedRoot = Folder;
        await ImportAsync(Write(At("歌.mp3"), "登记过的"), "作品");
        await StageAsync(Write(At("另一首.mp3"), "也登记过"), "候选");
        await FavoriteAllAsync();
        var (before, old) = (await ReadSourcesAsync(2), Folder + "-移到旁边放着的原来那一个文件夹"); // 名字长得多，占的目录项就多，要挪地方，原来的编号才空得出来
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        await Task.Delay(4000); // 改名之前早就在那里了
        var (held, number) = (_storage.Held, WatchRoot.Read(Folder)!.Value.Key);
        MoveFolder(Folder, old);
        var watching = WatchedAgainAsync();
        Directory.CreateDirectory(Folder);
        for (var i = 1; i <= 4; i++) Directory.CreateDirectory(At($"空着的架子 {i}")); // 从里面有什么也看得出是另一个文件夹
        Write(At("按年份整理", "2024", "某张专辑", "01.mp3"), "架子上的");
        Write(At("改过名.mp3"), "新文件夹里的，不是那一首");
        Write(At("也改过名.mp3"), "也不是");
        output.WriteLine($"监视的文件夹：{number} -> {WatchRoot.Read(Folder)!.Value.Key}");
        MoveFolder(Path.Combine(old, "歌.mp3"), Path.Combine(old, "改过名.mp3"));
        MoveFolder(Path.Combine(old, "另一首.mp3"), Path.Combine(old, "也改过名.mp3"));
        await watching;
        Assert.True(held?.IsReleased ?? !isSimulated);
        await UntilAsync(() => Queued().SequenceEqual(["也改过名.mp3", "改过名.mp3"]));
        Assert.Equal(before, await ReadSourcesAsync(2));
        Write(At("后来放的.mp3"), "新放进来的");
        await UntilAsync(() => Queued().Contains("后来放的.mp3"));
        await Task.Delay(Settled);
        Assert.Equal(["也改过名.mp3", "后来放的.mp3", "改过名.mp3"], Queued());
        Assert.Equal(before, await ReadSourcesAsync(2));
        held = _storage.Held;
        Assert.False(held?.IsReleased ?? isSimulated);
        await Monitor.StopAsync(Folder);
        Assert.True(held?.IsReleased ?? true);

        string[] Queued() => [.. QueuedNames().Order(StringComparer.Ordinal)];
    }

    /// <summary>编号会给别的文件夹用的，接连换了两次，第三个的标识和第一个也一样。里面什么都对不上，不是第一个又回来了：早就在里面的架子不能当成刚放进来的，第一个里的作品也不在这里。</summary>
    [Fact]
    public async Task FolderReplacedTwice_IsNotTakenForTheFirstOne()
    {
        _storage.ReusedRoot = Folder;
        await ImportAsync(Write(At("歌.mp3"), "登记过的"), "作品");
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        await ReplaceAsync(() => Write(At("第二个里的.mp3"), "不是登记过的那一首"));
        await UntilAsync(() => QueuedNames().Contains("第二个里的.mp3"));
        await ReplaceAsync(() => Write(At("按年份整理", "2024", "某张专辑", "01.mp3"), "架子上的"));
        Write(At("第三个里的.mp3"), "后来放进来的");
        await UntilAsync(() => QueuedNames().Contains("第三个里的.mp3"));
        await Task.Delay(Settled);
        Assert.DoesNotContain("按年份整理", QueuedNames());
        Assert.Equal(["歌.mp3 = 作品"], await RowsAsync());
        await Monitor.StopAsync(Folder);

        async Task ReplaceAsync(Action fill)
        {
            MoveFolder(Folder, Folder + $"-{Guid.NewGuid():N}");
            var watching = WatchedAgainAsync();
            fill();
            await watching;
        }
    }

    /// <summary>里面有变化没有通知，正要重新监听的那一下，文件夹又移走了，原处新建了一个，编号也一样。这不是一直看着的那一个，早就在里面的架子不能当成刚放进来的。</summary>
    /// <param name="when">before 是监听之前，while 是监听到一半，这一次没有监听成。gone 也是监听到一半，先是什么都没有，过一会儿才新建。</param>
    [Theory]
    [InlineData("before")]
    [InlineData("while")]
    [InlineData("gone")]
    public async Task FolderReplacedRightBeforeItIsWatchedAgain_IsNotTakenForTheSameOne(string when)
    {
        (_storage.ReusedRoot, _storage.IsSilent) = (Folder, true);
        Write(At("歌.mp3"), "早就在那里的");
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        var (isMoved, held) = (0, _storage.Held!);
        if (when == "before") _storage.Failing = path => path == Folder ? Replace() : null;
        else _storage.Subscribing = () => { Thread.Sleep(300); Replace(); }; // 断开的时候还会看一眼，等它看过了再移走
        Write(At("没有通知的.mp3"), "别的电脑放进来的");
        if (when == "gone")
        {
            await UntilAsync(() => held.IsReleased);
            Fill();
        }
        await UntilAsync(() => QueuedNames().Contains("新文件夹里的.mp3"));
        await Task.Delay(Settled);
        Assert.DoesNotContain("按年份整理", QueuedNames());
        await Monitor.StopAsync(Folder);

        Exception? Replace()
        {
            if (!IsRecovering || Interlocked.Exchange(ref isMoved, 1) == 1) return null;
            MoveFolder(Folder, Detached);
            if (when != "gone") Fill();
            return null;
        }

        void Fill()
        {
            Write(At("按年份整理", "2024", "某张专辑", "01.mp3"), "架子上的");
            Write(At("新文件夹里的.mp3"), "不是原来那一首");
        }
    }

    /// <summary>
    /// 监视的文件夹不小心改了名、扔进了回收站，过一会儿又放了回来，还是原来那一个。刚放进来、还在等着写完的两碟专辑照样识别，不能当成早就在那里的架子。
    /// </summary>
    /// <param name="isReusable">编号会给别的文件夹用的，标识一样也说明不了，要连里面有什么一起看。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FolderMovedAwayAndBack_IsStillTheSameOne(bool isReusable)
    {
        if (isReusable) _storage.ReusedRoot = Folder;
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        Write(At("两碟专辑", "Disc 1", "01.mp3"), "第一碟");
        Write(At("两碟专辑", "Disc 2", "01.mp3"), "第二碟");
        await Task.Delay(300); // 收到了通知，正在等它写完
        MoveFolder(Folder, Detached);
        await UntilAsync(() => IsRecovering);
        MoveFolder(Detached, Folder);
        await UntilAsync(() => QueuedNames().Contains("两碟专辑"));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>刚开始监听，登记过的来源还没有对完（作品多的时候要好几分钟），文件夹就删掉了。系统的监听自己马上就停了，这里也不能等对完了才关，不然名字一直腾不出来。</summary>
    [Fact]
    public async Task FolderDeletedWhileTheRecordsAreAligned_IsReleasedAtOnce()
    {
        (_storage.ReusedRoot, _storage.IsSilent) = (Folder, true);
        await ImportAsync(Write(At("歌.mp3"), "登记过的"), "作品");
        var pause = _storage.PauseAt(At("歌.mp3"));
        var starting = Monitor.StartAsync(Folder, "watch", new IdentificationOptions());
        await pause.Reached;
        Assert.False(_storage.Held!.IsReleased);
        DeleteFolder(Folder);
        _storage.Silent!.Fail();
        await UntilAsync(() => Task.FromResult(_storage.Held.IsReleased), seconds: 3);
        pause.Continue();
        await starting;
        await Monitor.StopAsync(Folder);
    }

    /// <summary>打开了监视的文件夹，却没有监听成：还没有订阅它就没有了，或者它还在，可是读不了。打开的那一个不能就这样留着。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FolderThatCannotBeWatched_IsNotHeldOpen(bool isGone)
    {
        _storage.ReusedRoot = Folder;
        var first = default(HungStorage.HeldRoot);
        if (isGone) _storage.Subscribing = Fail;
        else _storage.AlterEntries = (_, entries) => { Fail(); return entries; };
        void Fail()
        {
            if (first != null) return;
            first = _storage.Held;
            if (!isGone) throw new IOException("磁盘读取错误");
            Directory.Delete(Folder);
        }
        await Monitor.StartAsync(Folder, "watch", new IdentificationOptions());
        Assert.True(first!.IsReleased);
        Directory.CreateDirectory(Folder);
        await UntilAsync(() => !IsRecovering);
        Assert.NotSame(first, _storage.Held);
        await Monitor.StopAsync(Folder);
        Assert.True(_storage.Held!.IsReleased);
    }

    /// <summary>监视的文件夹移走、删掉了，那里什么都没有。不能一直开着它，不然删掉了的腾不出名字来，移动硬盘也弹不出去。又放了回来的接着监视。</summary>
    /// <param name="isInterrupted">监听先断开，看的时候它还在，正要重新监听的时候才移走。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FolderThatIsGone_IsNotHeldOpen(bool isInterrupted)
    {
        (_storage.ReusedRoot, _storage.IsSilent) = (Folder, isInterrupted);
        Write(At("歌.mp3"), "早就在那里的");
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        var held = _storage.Held!;
        Assert.False(held.IsReleased);
        if (isInterrupted)
        {
            _storage.Silent!.Fail();
            await Task.Delay(300);
            Assert.False(held.IsReleased);
        }
        MoveFolder(Folder, Detached);
        await UntilAsync(() => held.IsReleased);
        Assert.False(Directory.Exists(Folder));
        MoveFolder(Detached, Folder);
        await UntilAsync(() => !IsRecovering);
        Assert.False(_storage.Held!.IsReleased);
        await Monitor.StopAsync(Folder);
    }

    /// <summary>正在建立监听，存储还没有答复，用户就停止了监视。之后才打开的没有人要了，马上关掉。</summary>
    [Fact]
    public async Task FolderStoppedWhileSubscribing_IsNotHeldOpen()
    {
        (_storage.ReusedRoot, _storage.IsSilent) = (Folder, true);
        var (reached, hold) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new ManualResetEventSlim());
        _storage.AlterEntries = (_, entries) =>
        {
            reached.TrySetResult();
            hold.Wait(TimeSpan.FromSeconds(30));
            return entries;
        };
        var starting = Monitor.StartAsync(Folder, "watch", new IdentificationOptions());
        await reached.Task;
        await Monitor.StopAsync(Folder);
        await starting;
        Assert.False(_storage.Held!.IsReleased);
        hold.Set();
        await UntilAsync(() => _storage.Held.IsReleased);
    }

    /// <summary>监视的文件夹刚刚移走，原处又新建了一个空的，编号正好一样，监视还没有看出来。里面空着说明不了原来那些都删掉了。</summary>
    [Fact]
    public async Task EmptyFolderWithTheSameNumber_SaysNothingAboutTheOldOne()
    {
        (_storage.ReusedRoot, _storage.IsSilent) = (Folder, true);
        Write(At("歌.mp3"), "早就在那里的");
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        Assert.True(Monitor.IsIntact(Folder));
        MoveFolder(Folder, Detached);
        Directory.CreateDirectory(Folder);
        Assert.False(Monitor.IsIntact(Folder));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>编号会给别的文件夹用的，监听断了又好了，或者有变化没有通知，那里还是原来的文件夹时照样接着看，不当成换过。</summary>
    [Fact]
    public async Task FolderWithAReusableNumber_IsStillTheSameAfterTheWatchIsRestarted()
    {
        (_storage.ReusedRoot, _storage.IsSilent) = (Folder, true);
        await ImportAsync(Write(At("歌.mp3"), "登记过的"), "作品");
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        var (place, held, watch) = (Monitor.FindWatched(Folder), _storage.Held!, _storage.Silent!);
        Write(At("没有通知的.mp3"), "别的电脑放进来的");
        await UntilAsync(() => QueuedNames().Contains("没有通知的.mp3"));
        Assert.NotSame(watch, _storage.Silent);
        Assert.True(held.IsReleased);
        Assert.False(_storage.Held!.IsReleased);
        Assert.Same(place, Monitor.FindWatched(Folder));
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
    [InlineData("reused number", false)] // exFAT 上移走之后又新建一个，文件夹的编号和创建时间都一样，里面的文件不一样
    public async Task FolderRenamedInTheMountPoint_DoesNotTakeTheRecordsOfTheStorage(string kind, bool isStartedLater)
    {
        if (kind == "none") Mount("none");
        if (kind == "reused number") Mount("renumbered folders");
        if (kind == "reused number") _storage.ReusedRoot = Folder;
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
        _storage.CheckInterval = TimeSpan.FromSeconds(10); // 测试里一秒看一次，机器忙的时候改名的通知晚到一两秒，就当成系统没有通知了
        // 第二次的通知可能来得晚，照例再核对的那一遍先看到，专辑和里面的一起跟过去，见 LooseNoticeTests。标识证明不了的存储上，那时只有专辑跟得过去，所以在 macOS 上先等前面的通知都过去，专辑最先改
        var names = new[] { ("作品.mp3", "改过的名字.mp3"), ("专辑", "专辑 改名") };
        var isUnsure = IsMac && kind == "renumbered folders";
        if (isUnsure) await Task.Delay(6000);
        await RenameAsync(isUnsure ? [.. names.Reverse()] : names);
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
            waiting = [.. FindBeingRenamedAsync().GetAwaiter().GetResult().Order()];
            return mounted(path, found);
        };
        looking.Continue();
        await UntilAsync(() => waiting is { Length: > 0 });
        Assert.Equal([At("B"), At("B", "02.mp3"), At("B", "03.mp3")], waiting!);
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
