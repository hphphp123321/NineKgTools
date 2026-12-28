using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Source;
using NineKgTools.Core.Services.Tasks;
using NineKgTools.Core.Services.Tasks.IdentificationTasks;
using Xunit.Abstractions;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>刚放进来的，扫描不等写完就先收下了。监视还要等它写完，不能漏掉，也不能重复。</summary>
public sealed class ScannedArrivalTests(ITestOutputHelper output) : PausedWriterFixture(output)
{
    /// <summary>
    /// 刚开始往里拷，用户就让它扫描。扫描不等写完，识别的时候只有一半。监视等它写完之后还要再看一次，已入库的、等着确认的都换成写完之后的大小和内容。
    /// </summary>
    /// <param name="how">
    /// 监视是怎样知道的。noticed 是收到了通知。loose 也是，通知不太准的系统上，看过的又通知一遍时不会再识别，这一个只有扫描看过。
    /// outage 是存储断开的时候开始拷的，接上之后补扫找到了，正在等它写完。elsewhere 是别的电脑往网络盘里拷的，没有通知。
    /// not back 是存储已经接上了，监视还没有发现，扫描先收下了。registered before it is back 是那时扫描的任务也执行完了，已经登记。
    /// </param>
    [Theory]
    [InlineData(false, true, "loose")]
    [InlineData(false, false, "loose")]
    [InlineData(true, true, "loose")]
    [InlineData(true, false, "loose")]
    [InlineData(true, true, "noticed")]
    [InlineData(true, false, "outage")]
    [InlineData(false, true, "elsewhere")]
    [InlineData(true, true, "not back")]
    [InlineData(false, false, "registered before it is back")]
    public async Task WorkScannedWhileItIsBeingCopied_IsLookedAtAgainWhenItIsComplete(bool isAlbum, bool autoAdd, string how)
    {
        _storage.HasLooseNotices |= how == "loose";
        _storage.IsSilent = _storage.IsOnNetwork = how == "elsewhere";
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("作品", "1"));
        await StartAsync();
        if (how == "outage" || how.EndsWith("back")) await DisconnectAsync();
        var isBack = false;
        if (how.EndsWith("back"))
        {
            _storage.Failing = null;
            _storage.Alter = (place, found) => place == Folder && !isBack && Environment.StackTrace.Contains("Subscribe") ? throw new IOException("还没有发现存储接上了") : found;
        }
        var path = At(isAlbum ? "专辑" : "作品.mp3");
        var last = isAlbum ? At("专辑", "02.mp3") : path;
        if (isAlbum) Write(At("专辑", "01.mp3"), new string('一', 1000));
        Write(last, "写了一半");
        await WhileWritingAsync(last, async () =>
        {
            if (how == "outage") await ReconnectAsync();
            await ScanAsync(new() { AutoAddToDatabase = autoAdd });
            if (how.StartsWith("registered")) await ExecuteAsync(path);
            Assert.Equal(how.EndsWith("back"), Monitor.GetStatus(Folder)!.IsRecovering);
            isBack = true;
            await ReconnectAsync();
        });
        WriteMore(last, "，扫描之后又写了一些");
        if (!how.StartsWith("registered")) await IdentifyAsync(QueuedAt(path).First());
        Assert.Equal(!how.StartsWith("registered"), SeenFile.HasWholeContent((await FindAsync(path)).FileKey, path, isAlbum));
        WriteMore(last, "，写完了");
        await UntilWholeAsync(path);
        if (!autoAdd) Assert.Null(await CommitAsync(path));
        Assert.Equal(new MediaSource(path).Content!.Size, (await FindAsync(path)).MediaBase!.Size);
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 开始监视的时候就在那里，还在往里写。之后接着写没有通知，系统本来就只说名字的变化，macOS 多说的那一条也不保证有。扫描收下的只有一半，写完之后记下的大小和内容要换成全部的。
    /// 已入库和等着确认的不再识别。写的时候换成了另一个的，不动原来的记录。早就写好了的，不用再看一遍。
    /// </summary>
    /// <param name="state">开始监视之前登记成什么样，没有登记过的为空。</param>
    /// <param name="then">written on 是接着写完了，in an old folder 是接着往已有的文件里写，文件夹自己的修改时间还是一小时以前的。replaced 是换成了另一个，old 是一小时以前就写好了。</param>
    [Theory]
    [InlineData("imported", false, "written on")]
    [InlineData("imported", true, "written on")]
    [InlineData("pending", false, "written on")]
    [InlineData("pending", true, "written on")]
    [InlineData("", false, "written on")]
    [InlineData("", true, "written on")]
    [InlineData("imported", true, "written on in an old folder")]
    [InlineData("pending", true, "written on in an old folder")]
    [InlineData("", true, "written on in an old folder")]
    [InlineData("imported", false, "replaced")]
    [InlineData("pending", false, "replaced")]
    [InlineData("imported", false, "old")]
    [InlineData("imported", true, "old")]
    [InlineData("", true, "old")]
    public async Task WorkStillBeingWrittenWhenWatchingStarts_IsCompletedLater(string state, bool isAlbum, string then)
    {
        (_storage.IsSilent, _storage.WritingLimit) = (true, TimeSpan.FromMinutes(10));
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("作品", "1"));
        var path = At(isAlbum ? "专辑" : "作品.mp3");
        var last = isAlbum ? At("专辑", "02.mp3") : path;
        if (isAlbum) Write(At("专辑", "01.mp3"), new string('一', 1000));
        Write(last, "写了一半");
        void Age(string place) => Directory.SetLastWriteTimeUtc(place, DateTime.UtcNow.AddHours(-1));
        if (then == "old") foreach (var song in isAlbum ? Directory.GetFiles(path) : [path]) Age(song);
        if (isAlbum && then.Contains("old")) Age(path);
        if (state == "imported") await ImportAsync(path, "作品");
        else if (state == "pending") await StageAsync(path, "作品");
        await StartAsync();
        if (then == "old") await ScanAsync(new() { AutoAddToDatabase = true });
        else await ScanWhileWritingAsync(last, autoAdd: true);
        await IdentifyAsync(QueuedAt(path).Single());
        var before = await FindAsync(path);
        if (then.StartsWith("written on")) WriteMore(last, "，写完了");
        else if (then == "replaced") Cover(path, "换上来的另一个，比原来的长一些，不能当成是写完了");
        if (then == "old") await Task.Delay(Settled * 2);
        else await IdentifyAgainAsync(path, []);
        var after = await FindAsync(path);
        Assert.Equal((before.Id, then.StartsWith("written on")), (after.Id, before.FileKey != after.FileKey));
        Assert.Equal(then != "replaced", SeenFile.HasWholeContent(after.FileKey, path, isAlbum));
        if (state != "pending") Assert.Equal(then == "replaced" ? before.MediaBase!.Size : new MediaSource(path).Content!.Size, after.MediaBase!.Size);
        else if (then.StartsWith("written on")) Assert.Null(await CommitAsync(path));
        Assert.Empty(QueuedAt(path));
        Assert.Equal(state == "" ? 1 : 0, Website.Calls);
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 早就识别过、没有匹配上的专辑，每次启动都不用再问站点。里面有一个文件的时间在将来，或者只是系统刚刚改过自己放的文件，都不是正在往里写。
    /// 很久没有放进去过东西的不看里面，每次启动都把每一首看一遍的话，放在网络盘上时要等很久。
    /// </summary>
    [Theory]
    [InlineData("01.mp3", 60)]
    [InlineData(".DS_Store", -1)]
    [InlineData("01.mp3", -1, 60)]
    public async Task WorkThatOnlyLooksRecent_IsNotAskedAgainAtStartup(string name, int minutes, int days = 7)
    {
        var path = At("专辑");
        void Age(string place) => Directory.SetLastWriteTimeUtc(place, DateTime.UtcNow.AddDays(-days));
        foreach (var file in new[] { "01.mp3", ".DS_Store" }) Age(Write(At("专辑", file), "内容 " + file));
        Age(path);
        await ScanAsync();
        await ExecuteAsync(path);
        Assert.Equal(1, Website.Calls);
        Directory.SetLastWriteTimeUtc(At("专辑", name), DateTime.UtcNow.AddMinutes(minutes));
        Age(path);
        _storage.WritingLimit = TimeSpan.FromMinutes(10);
        await StartUpAsync();
        var tasks = Root.GetRequiredService<TaskMetadataStore>();
        await Root.GetRequiredService<UnifiedTaskService>().ExecuteParentTaskAsync(tasks.GetActiveTaskIds().Single(id => tasks.Find(id)?.Task is BatchSourceIdentificationTask), null);
        await ExecuteAsync(path);
        await Task.Delay(Settled * 2);
        Assert.Empty(QueuedAt(path));
        Assert.Equal(1, Website.Calls);
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 正在往里拷，扫描先收下、登记好了，用户在拷完之前把它移除了。监视等到写完的还是移除的那一个，不能又加回来。移除之后换成了另一个的，照样识别。
    /// </summary>
    /// <param name="how">loose 是通知不太准的系统。unclear 是标识说不清是不是同一个的存储，elsewhere 也是，而且是别的电脑拷的，没有通知。by hand 也是，不是扫描登记的，是用户自己添加的。</param>
    [Theory]
    [InlineData("")]
    [InlineData("loose")]
    [InlineData("unclear")]
    [InlineData("by hand")]
    [InlineData("elsewhere")]
    public async Task WorkRemovedWhileItIsBeingCopied_IsNotAddedBack(string how)
    {
        _storage.HasLooseNotices |= how == "loose";
        _storage.IsSilent = _storage.IsOnNetwork = how == "elsewhere";
        if (how is "unclear" or "by hand" or "elsewhere") Mount("reused place");
        await StartAsync();
        var path = Write(At("作品.mp3"), "写了一半");
        if (how != "elsewhere") await UntilAsync(() => Monitor.FindWatched(Folder)!.FindNotice(path) > 0); // 登记的时候通知已经到了，才知道说的就是这一个
        if (how == "by hand") await ImportAsync(path, "作品"); // 标识说不清的，正在变的时候添加不了
        await WhileWritingAsync(path, async () =>
        {
            if (how == "by hand")
            {
                await RemoveFromLibraryAsync(path);
                return;
            }
            await ScanAsync();
            await IdentifyAsync(QueuedAt(path).Single());
            await RemoveAsync(path);
        });
        WriteMore(path, "，写完了");
        await Task.Delay(Settled * 2);
        await ExecuteAsync(path);
        Assert.Empty(await WorksAsync());
        Cover(path, "换上来的另一个");
        await UntilAsync(async () =>
        {
            if (how == "elsewhere" || _storage.HasLooseNotices && how is "unclear" or "by hand") await ScanAsync(); // 没有通知，或者说不清是不是又说了一次，要等下次扫描
            await ExecuteAsync(path);
            return (await WorksAsync()).Length == 1;
        });
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 正在往里拷，扫描先收下、登记好了，用户把它移除，马上又换上了另一个。监视一直在等这个名字写完，等到的已经不是移除的那一个，要识别。
    /// </summary>
    /// <param name="kind">见 <see cref="RenameFixture.Mount"/>。reused place 的标识说不清是不是同一个，看期间有没有收到过通知。</param>
    /// <param name="isNoticed">换的时候有通知，断开的时候开始拷的那一个没有。别的电脑往网络盘里换的也没有，看得出不是同一个就行。</param>
    [Theory]
    [InlineData("reused place", true)]
    [InlineData("", false)]
    public async Task WorkReplacedWhileItIsStillWaitedFor_IsIdentified(string kind, bool isNoticed)
    {
        if (IsMac && isNoticed) return; // 标识都说得清，不用看通知。通知来得也慢，可能等到写完了还没有到
        Mount(kind);
        _storage.IsSilent = _storage.IsOnNetwork = !isNoticed;
        await StartAsync();
        if (isNoticed) await DisconnectAsync();
        var path = Write(At("作品.mp3"), "写了一半");
        await WhileWritingAsync(path, async () =>
        {
            if (isNoticed) await ReconnectAsync();
            await ScanAsync();
            await ExecuteAsync(path);
            await RemoveAsync(path);
        });
        Cover(path, "换上来的另一个，长一些");
        await UntilAsync(() => QueuedAt(path).Length > 0);
        await ExecuteAsync(path);
        Assert.True(SeenFile.HasSameContent((await FindAsync(path)).FileKey, path));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 删掉了旧版，正在往同一个名字里拷新版，用户这时把库里的旧版移除了。移除的不是正在拷的这一个，拷完了要识别。它们的标识可能一模一样，中间扫描过一遍的也看得出来：扫描没有动旧版的记录。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewVersionBeingCopiedWhenTheOldOneIsRemoved_IsIdentified(bool isScanned)
    {
        Mount("reused place");
        var path = Write(At("作品.mp3"), "旧版");
        await ImportAsync(path, "旧版");
        await StartAsync();
        File.Delete(path);
        await Task.Delay(IsMac ? 1500 : 300);
        Write(path, "新版写了一半");
        await WhileWritingAsync(path, async () =>
        {
            if (isScanned)
            {
                await ScanAsync();
                await ExecuteAsync(path);
            }
            await RemoveFromLibraryAsync(path);
        });
        WriteMore(path, "，写完了");
        await UntilAsync(() => QueuedAt(path).Length > 0);
        await ExecuteAsync(path);
        Assert.Equal(["作品.mp3 = "], await WorksAsync());
        Assert.True(SeenFile.HasSameContent((await FindAsync(path)).FileKey, path));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 还没有拷完，识别出来的候选认错了，用户丢弃了它。拷完之后它不能自己又回来，只把记下的换成写完之后的。
    /// </summary>
    /// <param name="isPaused">写的一边停了一会儿，监视当作写完、收下了。不然就是扫描收下的，监视还在等它写完。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CandidateDiscardedWhileTheWorkIsBeingCopied_DoesNotComeBack(bool isPaused)
    {
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("认错了的", "1"));
        await StartAsync(new() { AutoAddToDatabase = false });
        var path = Write(At("作品.mp3"), "写了一半");
        async Task DiscardItAsync()
        {
            await ExecuteAsync(path);
            Assert.Equal(["作品.mp3 = 认错了的"], await WorksAsync());
            await DiscardAsync(path);
        }
        if (isPaused)
        {
            await UntilTakenAsync(path);
            await DiscardItAsync();
        }
        else await WhileWritingAsync(path, async () =>
        {
            await ScanAsync(new() { AutoAddToDatabase = false });
            await DiscardItAsync();
        });
        WriteMore(path, "，写完了");
        await UntilWholeAsync(path);
        await Task.Delay(Settled);
        await ExecuteAsync(path);
        Assert.Equal(["作品.mp3 = "], await WorksAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 还没有拷完就登记了，用户移除之后又扫描了一遍，重新登记的还是只有一半。这一条是用户自己要的，写完之后照样要换成全部的，不能因为移除过就不管了。
    /// </summary>
    /// <param name="how">
    /// 扫描的时候监视在做什么。waiting 是还在等它写完。taken 是写的一边停了一会儿，当作写完、收下了，正在接着看。given up 是等到了，看到用户移除过，不管它了。
    /// slow site 是又扫描的那一次，站点到写完之后才答复，监视看的时候还没有登记。
    /// </param>
    [Theory]
    [InlineData("waiting")]
    [InlineData("taken")]
    [InlineData("given up")]
    [InlineData("slow site")]
    public async Task WorkRemovedAndScannedAgainBeforeItIsComplete_IsRememberedAsAWhole(string how)
    {
        await StartAsync();
        var path = Write(At("作品.mp3"), "写了一半");
        var (registering, site) = (Task.CompletedTask, (SlowSite?)null);
        async Task RemoveItAsync()
        {
            await ExecuteAsync(path);
            await RemoveAsync(path);
        }
        async Task RegisterAgainAsync()
        {
            await ScanAsync();
            if (how == "slow site") site = HoldSite(_ => null);
            registering = ExecuteAsync(path);
            await (site?.UntilAskedAsync() ?? registering);
        }
        if (how == "taken")
        {
            await UntilTakenAsync(path);
            await RemoveItAsync();
            await RegisterAgainAsync();
        }
        else await WhileWritingAsync(path, async () =>
        {
            await ScanAsync();
            await RemoveItAsync();
            if (how != "given up") await RegisterAgainAsync();
        });
        if (how == "given up")
        {
            await Task.Delay(Settled);
            Assert.Empty(await WorksAsync());
            await RegisterAgainAsync();
        }
        WriteMore(path, "，写完了");
        if (site != null)
        {
            await Task.Delay(Settled);
            site.Answer();
            await registering;
        }
        await UntilWholeAsync(path);
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 程序刚启动，例行扫描还没有轮到。以前没有匹配上的换成了另一个，还是那个名字。例行扫描看到的是以前就没有匹配上，不会去问；监视等它写完之后要识别。
    /// </summary>
    [Fact]
    public async Task UnmatchedWorkReplacedBeforeTheRoutineScan_IsIdentified()
    {
        var path = Write(At("作品.mp3"), "以前没有匹配上的");
        await Use<SourceService>().RunAsync(async s => await s.AddMediaSourceAsync(new MediaSource(path) { FileKey = await _storage.SeeAsync(path, default) }));
        await StartAsync();
        Cover(path, "换上来的另一个，长一些");
        var scan = new BatchSourceIdentificationTask(Root.GetRequiredService<IServiceScopeFactory>(), Folder, new IdentificationOptions(), maxDepth: 0) { SkipKnownUnmatched = true };
        await Root.GetRequiredService<UnifiedTaskService>().SubmitParentTaskAsync(scan);
        await Root.GetRequiredService<UnifiedTaskService>().ExecuteParentTaskAsync(scan.TaskId, null);
        await ExecuteAsync(path);
        await UntilWholeAsync(path);
        Assert.Equal(1, Website.Calls);
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 放进来就扫描，扫描和监视各给它排了一个识别任务。没有匹配上的，后轮到的不用再问一遍站点，不管先轮到哪一个。
    /// 之后又接着写了的、用户又让它扫描的，照样再问。扫描时另外指定了怎样问的，监视还要按自己的问一遍。有的没能读全、看不出变过没有的，也再问一遍。
    /// 设置了不用缓存的也只问一遍。Samba 上往文件夹里放了别的，它的标识就变了，里面的这一个没有变过，也不用再问。
    /// </summary>
    [Theory]
    [InlineData("scan first", 1)]
    [InlineData("monitor first", 1)]
    [InlineData("scan by another name", 2)]
    [InlineData("partly unreadable", 2)]
    [InlineData("without the cache", 1)]
    [InlineData("another put beside it", 1)]
    public async Task WorkFoundByTheScanAndTheMonitor_IsLookedUpOnce(string order, int expected)
    {
        var isCacheSkipped = order == "without the cache";
        await StartAsync(new() { SkipCache = isCacheSkipped });
        if (order == "partly unreadable") _storage.AlterListing = source =>
        {
            source.Content = source.Content! with { IsPartial = true };
            return source;
        };
        var looks = 0;
        if (order == "another put beside it") _storage.Alter = (place, found) => place == Folder && found.Identity is { } identity ? found with { Identity = Shift(identity, TimeSpan.FromSeconds(++looks)) } : found;
        var path = Write(At("作品.mp3"), "已经写完了");
        await ScanAsync(new() { AutoAddToDatabase = false, SkipCache = isCacheSkipped, CustomIdentificationName = order.EndsWith("name") ? "别的名字" : null });
        await UntilAsync(() => QueuedNames().Contains("作品.mp3"));
        async Task IdentifyBothAsync()
        {
            var tasks = QueuedAt(path).OrderBy(id => IsFromTheScan(id) == (order == "monitor first")).ToArray();
            Assert.Equal(2, tasks.Length);
            foreach (var task in tasks) await IdentifyAsync(task);
        }
        await IdentifyBothAsync();
        Assert.Equal(expected, Website.Calls);
        _storage.AlterListing = null;
        WriteMore(path, "，又接着写");
        await UntilQueuedAgainAsync(path, []);
        await ScanAsync(new() { SkipCache = isCacheSkipped });
        await IdentifyBothAsync();
        Assert.Equal(expected + 1, Website.Calls);
        Assert.True(SeenFile.HasSameContent((await FindAsync(path)).FileKey, path));
        await ScanAsync();
        await ExecuteAsync(path);
        Assert.Equal(expected + 2, Website.Calls);
        await Monitor.StopAsync(Folder);
    }

    /// <summary>扫描时按视频去找，没有匹配。监视的任务还在排队，用户把类别改成了音频，要按音频再找一遍。</summary>
    [Fact]
    public async Task WorkWhoseCategoryIsCorrected_IsLookedUpAgain()
    {
        await StartAsync();
        var path = Write(At("作品.mp4"), "其实是有声书");
        await ScanAsync();
        await UntilAsync(() => QueuedNames().Contains("作品.mp4"));
        foreach (var task in QueuedAt(path).Where(IsFromTheScan)) await IdentifyAsync(task);
        Assert.Equal(0, Website.Calls); // 测试用的站点只有音频
        var source = await FindAsync(path);
        await Use<SourceService>().RunAsync(async s =>
        {
            await s.SetCategoryAsync(source, TopCategory.Audio);
            return true;
        });
        await ExecuteAsync(path);
        Assert.Equal(1, Website.Calls);
        await Monitor.StopAsync(Folder);
    }

    /// <summary>问过站点了，没有匹配，还没有来得及登记就被取消了。后轮到的还要再问，不然就没有登记了。</summary>
    [Fact]
    public async Task WorkThatWasAskedForButNotRegistered_IsLookedUpAgain()
    {
        await StartAsync();
        var path = Write(At("作品.mp3"), "已经写完了");
        await UntilTakenAsync(path);
        await Use<FilesService>().RunAsync(s => s.IdentifyAsync(path, new IdentificationOptions()));
        Assert.Empty(await WorksAsync());
        await ExecuteAsync(path);
        Assert.Equal(["作品.mp3 = "], await WorksAsync());
        Assert.Equal(2, Website.Calls);
        await Monitor.StopAsync(Folder);
    }

    /// <summary>是扫描给它排的，不是监视。</summary>
    private bool IsFromTheScan(string task) => Root.GetRequiredService<TaskMetadataStore>().Find(task)?.Task?.ParentTaskId != null;

    /// <summary>存储很慢，刚放进来的要很久才看得完。扫描的任务马上就能排上，不用等监视一个个看过。</summary>
    [Fact]
    public async Task ScanOfNewArrivals_DoesNotWaitUntilTheyAreLookedAt()
    {
        await StartAsync();
        var path = Write(At("作品.mp3"), "刚放进来的");
        var look = _storage.PauseWhen("SeeAsync", path);
        await ScanAsync().WaitAsync(TimeSpan.FromSeconds(15));
        Assert.NotEmpty(QueuedAt(path));
        look.Continue();
        await Monitor.StopAsync(Folder);
    }

    /// <summary>扫描收下了，还没有轮到它，用户就取消了这次扫描。之后没有变过，也没有别的通知，要由监视自己来识别，不然就没有人管了。</summary>
    /// <param name="isNoticed">放进来的时候有通知。别的电脑往网络盘里放的没有。</param>
    /// <param name="isLate">取消之前，监视已经等到它写完、看过了。</param>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task WorkWhoseScanWasCancelled_IsStillIdentified(bool isNoticed, bool isLate)
    {
        _storage.IsSilent = _storage.IsOnNetwork = !isNoticed;
        await StartAsync();
        var path = Write(At("作品.mp3"), "已经写完了");
        await ScanAsync();
        if (isLate) await Task.Delay(Settled);
        foreach (var id in QueuedAt(path).Where(IsFromTheScan)) Assert.True(await Root.GetRequiredService<UnifiedTaskService>().CancelByIdAsync(id));
        await UntilAsync(() => QueuedNames().Contains("作品.mp3"));
        await Monitor.StopAsync(Folder);
    }
}
