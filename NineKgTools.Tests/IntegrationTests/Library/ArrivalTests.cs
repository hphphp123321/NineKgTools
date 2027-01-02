using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Source;
using NineKgTools.Core.Services.Tasks;
using NineKgTools.Core.Services.Tasks.IdentificationTasks;
using Xunit.Abstractions;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>放进监视文件夹的，写完之后都要识别，不管写了多久、等的时候发生了什么。早就在那里的架子不算。</summary>
public sealed class ArrivalTests(ITestOutputHelper output) : RenameFixture(patience: IsMac ? 5 : 1, settle: 0.4, check: 1, output)
{
    private async Task StartAsync()
    {
        Write(At("说明.txt"), "x");
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
    }

    /// <summary>存储停顿了一下，监视重新开始，里面的都还在。</summary>
    private async Task PauseAsync(Action? meanwhile = null)
    {
        _storage.Hang(Folder);
        await UntilAsync(() => Monitor.GetStatus(Folder)!.IsRecovering);
        meanwhile?.Invoke();
        _storage.Recover();
        await UntilAsync(() => !Monitor.GetStatus(Folder)!.IsRecovering);
    }

    private Task<MediaSource> RegisterAsync(string path) => Use<SourceService>().RunAsync(s => s.AddMediaSourceAsync(new MediaSource(path)));

    private async Task AssertQueuedAsync(params string[] names)
    {
        await UntilAsync(() => names.All(QueuedNames().Contains));
        await Task.Delay(Settled);
        Assert.Equal(names.Order(), QueuedNames().Where(name => name != "说明.txt")); // 早就在那里的，补扫时也会收
        await Monitor.StopAsync(Folder);
    }

    /// <summary>等着写完、正要收下、还没有提交的时候，存储断了一下又好了，没有谁会再通知。不管断在哪一步，都要识别，也只识别一次。</summary>
    [Fact]
    public async Task ErrorAtAnyStep_IsLookedAtAgain()
    {
        await StartAsync();
        var names = Enumerable.Range(1, 24).Select(step => $"{step}.mp3").ToArray(); // 几号就在第几次看它的时候断
        var looked = new ConcurrentDictionary<string, int>();
        _storage.Failing = path => Array.IndexOf(names, Path.GetFileName(path)) is >= 0 and var i && looked.AddOrUpdate(path, 1, (_, times) => times + 1) == i + 1 ? new IOException("网络断了一下") : null;
        foreach (var name in names) Write(At(name), "内容 " + name);
        await AssertQueuedAsync(names);
    }

    /// <summary>用户移除过的，又拿另一个盖住了它，是新放进来的，要识别。macOS 上分不清是不是又通知了一遍，等下次扫描。</summary>
    [Fact]
    public async Task FilePutOverOneThatWasRemoved_IsIdentified()
    {
        if (IsMac) return;
        var source = await RegisterAsync(Write(At("作品.mp3"), "旧的"));
        await StartAsync();
        await Use<SourceService>().RunAsync(s => s.RemoveUnidentifiedAsync(source.Id));
        File.Move(Write(Folder + "-外面的.mp3", "新的一版"), At("作品.mp3"), overwrite: true);
        await AssertQueuedAsync("作品.mp3");
    }

    /// <summary>没匹配上的来源改成了好认的名字，还没有来得及按新名字识别，监视就重新开始了。补扫只看登记过没有，不能指望它。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnmatchedSourceThatIsRenamed_IsIdentifiedByItsNewName(bool hasPause)
    {
        await RegisterAsync(Write(At("看不懂的名字.mp3"), "内容"));
        await StartAsync();
        File.Move(At("看不懂的名字.mp3"), At("作品的名字.mp3"));
        await UntilRowsAsync("作品的名字.mp3 = ");
        if (hasPause) await PauseAsync();
        await AssertQueuedAsync("作品的名字.mp3");
    }

    /// <summary>
    /// 刚收下、没匹配上的来源改了名，正好在扫描，先列出了新的名字。记录要先跟过来，不能把新的名字当成另一个去识别。跟过来之后，照样按新的名字再识别一次。
    /// </summary>
    /// <param name="isNoticed">扫描列出来的时候，改名的通知已经到了，记录还没有跟过来。通知来得慢的系统上可能还没有到。</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnmatchedSourceRenamedWhileTheFolderIsScanned_IsIdentifiedByItsNewName(bool isNoticed)
    {
        if (IsMac) return; // 改名的通知可能只有一半，扣不住，也等不到
        var (path, to) = (At("看不懂的名字.mp3"), At("作品的名字.mp3"));
        _storage.HasLooseNotices = !isNoticed;
        await StartAsync();
        Write(path, "内容");
        await UntilAsync(() => QueuedNames().Contains("看不懂的名字.mp3"));
        await ExecuteQueuedAsync();
        await UntilRowsAsync("看不懂的名字.mp3 = ");
        var discovery = Root.GetRequiredService<SourceDiscovery>();
        Task CheckScannedAsync() => Monitor.CheckScannedAsync(Folder, Monitor.FindWatched(Folder), [to], [], discovery.Now, default);
        if (isNoticed)
        {
            var go = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var holding = discovery.RunAsync(to, () => go.Task, default); // 新的名字上正忙着，记录要等一会儿才能跟过来
            MoveFolder(path, to);
            await UntilAsync(async () => (await FindBeingRenamedAsync()).Contains(to));
            await CheckScannedAsync();
            await Task.Delay(Settled * 1.5);
            Assert.DoesNotContain("作品的名字.mp3", QueuedNames());
            go.SetResult(true);
            await holding;
        }
        else
        {
            _storage.Watcher!.Hold();
            MoveFolder(path, to);
            await CheckScannedAsync();
            _storage.Watcher.Continue();
        }
        await UntilRowsAsync("作品的名字.mp3 = ");
        await AssertQueuedAsync("作品的名字.mp3");
    }

    /// <summary>正在问站点的时候改了名，新的名字也来排队了。这时不能再按原来的名字登记：同一个文件有两条记录的话，之后程序没有运行时再改名，就分不清该跟哪一条。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WorkRenamedWhileTheSiteIsAsked_IsRegisteredOnce(bool isMatched)
    {
        await StartAsync();
        var site = HoldSite(_ => isMatched ? AudioWork("作品", "1") : null);
        async Task<string> UntilQueuedAsync(string name)
        {
            var tasks = Root.GetRequiredService<TaskMetadataStore>();
            string[] Find() => tasks.GetActiveTaskIds().Where(id => tasks.Find(id)?.Task is SingleSourceIdentificationTask task && task.SourcePath == At(name)).ToArray();
            await UntilAsync(() => Find().Length > 0);
            return Find().Single();
        }
        var identifier = Root.GetRequiredService<UnifiedTaskService>();
        Write(At("A.mp3"), "作品");
        var identifying = identifier.ExecuteTaskAsync(await UntilQueuedAsync("A.mp3"), null);
        await site.UntilAskedAsync();
        File.Move(At("A.mp3"), At("B.mp3"));
        var second = await UntilQueuedAsync("B.mp3");
        site.Answer();
        await identifying;
        Assert.Empty(await WorksAsync());
        await identifier.ExecuteTaskAsync(second, null);
        var title = isMatched ? "作品" : "";
        Assert.Equal([$"B.mp3 = {title}"], await WorksAsync());
        await Monitor.StopAsync(Folder);
        File.Move(At("B.mp3"), At("C.mp3"));
        await StartAsync();
        await UntilRowsAsync($"C.mp3 = {title}");
        await Monitor.StopAsync(Folder);
    }

    /// <summary>登记着的是原来叫这个名字的另一个，换上来的这一个正在问站点的时候改了名。结果是这一个的，不能记在原来的名字上，不然同一个文件就有两条。</summary>
    [Fact]
    public async Task ReplacementRenamedWhileTheSiteIsAsked_IsRegisteredOnce()
    {
        var path = Write(At("A.mp3"), "原来叫这个名字的");
        var seen = await _storage.SeeAsync(path, default);
        if (!FileIdentity.IsProof(SeenFile.ReadIdentity(seen))) return;
        await Use<SourceService>().RunAsync(s => s.AddMediaSourceAsync(new MediaSource(path) { FileKey = seen }));
        File.Move(path, Folder + "-拿走的.mp3");
        await StartAsync();
        var site = HoldSite(_ => AudioWork("作品", "1"));
        Write(path, "作品");
        var identifying = Root.GetRequiredService<UnifiedTaskService>().ExecuteTaskAsync((await Use<FilesService>().RunAsync(s => s.IdentifyDiscoveredAsync(path, new IdentificationOptions(), 0)))!, null);
        await site.UntilAskedAsync();
        MoveFolder(path, At("B.mp3"));
        await UntilAsync(() => QueuedNames().Contains("B.mp3"));
        site.Answer();
        await identifying;
        await ExecuteQueuedAsync();
        // 原来的那一条还没有匹配上。改名时这一个放进来还不到三秒的，它留在原处，久一点的跟着改名
        Assert.Equal(["B.mp3 = 作品"], (await WorksAsync()).Where(row => row != "A.mp3 = "));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>列里面有哪些文件的时候改了名，只列到一半。这不是存储读不到，不能按原来的名字登记成等着重试的，新的名字自己会来识别。</summary>
    [Fact]
    public async Task WorkRenamedWhileItsFilesAreListed_IsRegisteredOnce()
    {
        await StartAsync();
        Write(At("专辑", "01.mp3"), "第一首");
        await UntilAsync(() => QueuedNames().Contains("专辑"));
        var isRenamed = false;
        _storage.AlterListing = source =>
        {
            if (isRenamed || source.FullPath != At("专辑")) return source;
            isRenamed = true;
            MoveFolder(At("专辑"), At("改过的名字"));
            SpinWait.SpinUntil(() => QueuedNames().Contains("改过的名字"), TimeSpan.FromSeconds(30)); // 改名的通知先处理完，那时原来的名字还没有登记过
            source.Content = source.Content! with { IsPartial = true };
            return source;
        };
        await ExecuteQueuedAsync();
        Assert.True(isRenamed);
        Assert.Empty(await WorksAsync());
        await ExecuteQueuedAsync();
        Assert.Equal(["改过的名字 = "], await WorksAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>已经在排队了，监听断开的时候只改了大小写，没有通知。补扫按现在的写法再提交一次，原来的轮到时不登记。</summary>
    [Fact]
    public async Task QueuedArrivalRenamedInCaseOnlyWithoutANotice_IsRegisteredOnce()
    {
        await StartAsync();
        Write(At("Song.mp3"), "歌");
        await UntilAsync(() => QueuedNames().Contains("Song.mp3"));
        await PauseAsync(() => MoveFolder(At("Song.mp3"), At("SONG.mp3")));
        await UntilAsync(() => QueuedNames().Contains("SONG.mp3"));
        await ExecuteQueuedAsync();
        Assert.Equal(["SONG.mp3 = "], await WorksAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>系统的监听数量用完了，一直没能监听，扫描照常。扫描之前把记录对了过来，也要按新名字再识别一次。</summary>
    [Fact]
    public async Task UnmatchedSourceRenamedBeforeStartup_IsIdentifiedEvenIfTheFolderCannotBeWatched()
    {
        var identify = new SingleSourceIdentificationTask(Root.GetRequiredService<IServiceScopeFactory>(), Write(At("看不懂的名字.mp3"), "内容"), new IdentificationOptions()) { IsDiscovery = true };
        await Root.GetRequiredService<UnifiedTaskService>().ExecuteTaskImmediatelyAsync(identify); // 识别过，记下了是哪个文件
        File.Move(At("看不懂的名字.mp3"), At("作品的名字.mp3"));
        _storage.Alter = (path, found) => path == Folder && new StackTrace().ToString().Contains("Subscribe")
            ? throw new IOException("The configured user limit (128) on the number of inotify instances has been reached") : found;
        await StartUpAsync();
        Assert.Contains("inotify", Monitor.GetStatus(Folder)!.Problem);
        var tasks = Root.GetRequiredService<TaskMetadataStore>();
        var scan = tasks.GetActiveTaskIds().Single(id => tasks.Find(id)?.Task is BatchSourceIdentificationTask);
        await Root.GetRequiredService<UnifiedTaskService>().ExecuteParentTaskAsync(scan, null);
        await UntilRowsAsync("作品的名字.mp3 = ");
        await UntilAsync(() => QueuedNames().Contains("作品的名字.mp3"));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>删掉旧版，拷同名的新版。拷到一半存储停顿了一下，用户又把旧版的记录移除了，新的拷完了还是要识别。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FileThatIsStillBeingCopied_IsIdentifiedOnceItIsComplete(bool hasPause)
    {
        var old = await RegisterAsync(Write(At("作品.mp3"), "旧版"));
        await StartAsync();
        File.Delete(At("作品.mp3"));
        using var done = new CancellationTokenSource();
        var copying = Task.Run(async () => // 存储停顿的是监视这一边，拷的那一边一直在写
        {
            await using var file = new FileStream(At("作品.mp3"), FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite);
            while (!done.IsCancellationRequested)
            {
                await file.WriteAsync(new byte[1000]);
                await file.FlushAsync();
                await Task.Delay(100);
            }
        });
        try
        {
            await Task.Delay(1500);
            if (hasPause) await PauseAsync();
            await Task.Delay(1500);
            await Use<SourceService>().RunAsync(s => s.RemoveUnidentifiedAsync(old.Id));
            await Task.Delay(1500);
            Assert.DoesNotContain("作品.mp3", QueuedNames());
        }
        finally
        {
            await done.CancelAsync();
            await copying;
        }
        await AssertQueuedAsync("作品.mp3");
    }

    /// <summary>先建好文件夹、起好名字，过一会儿才把几张碟拖进去。</summary>
    [Fact]
    public async Task FolderFilledAWhileAfterItWasMade_IsIdentified()
    {
        await StartAsync();
        Directory.CreateDirectory(At("新建文件夹"));
        await Task.Delay(300);
        MoveFolder(At("新建文件夹"), At("两碟专辑"));
        await Task.Delay(Settled);
        Assert.DoesNotContain("两碟专辑", QueuedNames());
        Write(At("两碟专辑", "Disc 1", "01.mp3"), "第一碟");
        Write(At("两碟专辑", "Disc 2", "01.mp3"), "第二碟");
        await AssertQueuedAsync("两碟专辑");
    }

    /// <summary>两碟的专辑收下之后马上改了名，识别任务还在排队，没有登记过，记录跟不过去。新的名字要再识别一次，它不是改了名的架子。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AlbumRenamedBeforeItIsRegistered_IsIdentifiedByItsNewName(bool isPutInDuringAPause)
    {
        await StartAsync();
        if (isPutInDuringAPause) await PauseAsync(() => Write(At("两碟专辑", "Disc 1", "01.mp3"), "第一碟"));
        else Write(At("两碟专辑", "Disc 1", "01.mp3"), "第一碟");
        await UntilAsync(() => QueuedNames().Contains("两碟专辑"));
        await Task.Delay(300);
        MoveFolder(At("两碟专辑"), At("两碟专辑 限定版"));
        await AssertQueuedAsync("两碟专辑", "两碟专辑 限定版");
    }

    /// <summary>
    /// 两碟的专辑收下了，识别任务轮到时存储正好断开，露出来的挂载点里没有它，任务说找不到就结束了，没有登记成。接回来之后要再收一次，不能当成早就在那里的架子。
    /// </summary>
    [Fact]
    public async Task AlbumWhoseTaskRanWhileTheStorageWasAway_IsTakenAgain()
    {
        await StartAsync();
        Write(At("两碟专辑", "Disc 1", "01.mp3"), "第一碟");
        await UntilAsync(() => QueuedNames().Contains("两碟专辑"));
        await Task.Delay(300);
        MoveFolder(Folder, Folder + "-detached");
        Write(At("残留的单曲.mp3"), "残留的");
        await UntilAsync(() => Monitor.GetStatus(Folder)!.IsRecovering);
        await UntilAsync(() => !Monitor.GetStatus(Folder)!.IsRecovering);
        var tasks = Root.GetRequiredService<TaskMetadataStore>();
        var task = tasks.GetActiveTaskIds().Single(id => tasks.Find(id)?.Task is SingleSourceIdentificationTask { SourcePath: var path } && path == At("两碟专辑"));
        await Root.GetRequiredService<UnifiedTaskService>().ExecuteTaskAsync(task, null);
        Assert.DoesNotContain("两碟专辑", QueuedNames());
        MoveFolder(Folder, Folder + "-leftovers");
        MoveFolder(Folder + "-detached", Folder);
        await UntilAsync(() => QueuedNames().Contains("两碟专辑"));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>断开的时候把登记过的旧版改名留着，放进来分成两碟的新版，还是原来的名字。旧版的记录跟着改了名，新版不能因为名字看过就当成早就在那里的架子。</summary>
    [Fact]
    public async Task NewVersionUnderTheNameOfARenamedWork_IsIdentified()
    {
        await ImportAsync(Path.GetDirectoryName(Write(At("专辑", "01.mp3"), "旧版"))!, "专辑");
        await StartAsync();
        await PauseAsync(() =>
        {
            MoveFolder(At("专辑"), At("专辑 旧版"));
            Write(At("专辑", "Disc 1", "01.mp3"), "新版");
        });
        await UntilRowsAsync("专辑 旧版 = 专辑");
        await AssertQueuedAsync("专辑");
    }

    /// <summary>移除的时候界面上说的是“下次扫描会重新出现”。存储停顿了一下、别的电脑往网络盘里放了别的，都不是扫描，不能把它加回来。删掉之后又放进来同名的是新的。</summary>
    /// <param name="work">identified 是识别过、没有匹配上的。not recorded 是没有记过是哪个文件的。retagged 是入库之后改过标签的，记着的是改之前的那一个，移除的是改过的。</param>
    [Theory]
    [InlineData("identified")]
    [InlineData("not recorded")]
    [InlineData("retagged")]
    public async Task RemovedWork_IsNotBroughtBackByAPause(string work)
    {
        var path = Write(At("作品.mp3"), "内容");
        var source = work == "not recorded" ? await RegisterAsync(path) : null;
        if (work == "retagged")
        {
            await ImportAsync(path, "作品");
            Retag(path);
            if (IsMac) await Task.Delay(2000); // 刚改好的，开始监听之后会补发改名的通知，像是又放进来了一个，等它过去
        }
        await StartAsync();
        if (work == "identified")
        {
            await Use<FilesService>().RunAsync(s => s.IdentifySingleMedia(path, new IdentificationOptions()));
            await ExecuteQueuedAsync();
            source = await Use<MediaDbContext>().RunAsync(db => db.MediaSources.AsNoTracking().SingleAsync());
        }
        if (source != null) await Use<SourceService>().RunAsync(s => s.RemoveUnidentifiedAsync(source.Id));
        else await Use<MediaService>().RunAsync(async s =>
        {
            await s.RemoveMediaAsync((await s.GetMediaIdByFullPathAsync(path))!.Value);
            return true;
        });
        await PauseAsync();
        await Task.Delay(Settled);
        Assert.DoesNotContain("作品.mp3", QueuedNames());
        File.Delete(At("作品.mp3"));
        await Task.Delay(IsMac ? 1500 : 200);
        Write(At("作品.mp3"), "新版");
        await AssertQueuedAsync("作品.mp3");
    }

    /// <summary>早就在那里的是架子。换了名字还是它，名字被别的盖掉了、当作作品收下过的就不是。</summary>
    [Fact]
    public void OldEntries_AreFollowedByName()
    {
        var place = new WatchedFolder(Folder, _storage);
        Assert.True(place.IsOld(At("架子"))); // 还没有监听过，分不清
        place.Remember(null, new(SourceDiscovery.PathComparer) { At("架子"), At("空的"), At("专辑") }, [], []);
        place.Note(At("架子"), At("书架"));
        place.Note(At("临时"), At("空的")); // 改名盖掉了空文件夹，系统只通知改名
        var takes = place.Takes;
        place.MarkSeen(At("专辑"), isTaken: true);
        Assert.Equal((true, false), (place.IsTakenAfter(At("专辑"), takes), place.IsTakenAfter(At("专辑"), place.Takes))); // 补扫开始看之后才收下的，不用又提交一次
        Assert.Equal((false, true, false, false), (place.IsOld(At("架子")), place.IsOld(At("书架")), place.IsOld(At("空的")), place.IsOld(At("专辑"))));
    }

    /// <summary>补扫正在看一个架子，用户刚好给它改了名或者删掉了。没有了不等于可以识别，不能提交一个找不到的。每个架子在第几次去看之前不见了，各不一样。</summary>
    [Fact]
    public async Task ShelfThatDisappearsWhileItIsLookedAt_IsNotIdentified()
    {
        var shelves = Enumerable.Range(1, 6).ToDictionary(i => At($"架子 {i}"), i => i);
        foreach (var shelf in shelves.Keys) Write(Path.Combine(shelf, "2024", "某张专辑", "01.mp3"), "架子上的");
        await StartAsync();
        var looks = new ConcurrentDictionary<string, int>();
        await PauseAsync(() => _storage.Failing = path =>
        {
            if (shelves.TryGetValue(path, out var last) && looks.AddOrUpdate(path, 1, (_, count) => count + 1) == last) MoveFolder(path, $"{Folder}-拿走的 {last}");
            return null;
        });
        await Task.Delay(Settled);
        Assert.True(looks.Count == shelves.Count && looks[At("架子 1")] > 0);
        Assert.DoesNotContain(QueuedNames(), name => name.StartsWith("架子"));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>macOS 上文件夹的创建时间改了，会当作换成了另一个，重新监听。里面的都还在：记录不能丢，提交过的、早就在那里的架子也不能又提交一遍。</summary>
    [Fact]
    public async Task FolderWhoseCreationTimeIsChanged_LosesNothingAndQueuesNothingTwice()
    {
        await ImportAsync(Write(At("登记过的.mp3"), "登记过的"), "登记过的");
        Write(At("按年份整理", "2024", "某张专辑", "01.mp3"), "架子上的");
        await StartAsync();
        Write(At("新来的.mp3"), "内容");
        await UntilAsync(() => QueuedNames().Contains("新来的.mp3"));
        for (var times = 1; times <= 2; times++)
        {
            var by = TimeSpan.FromDays(-times);
            if (OperatingSystem.IsMacOS())
            {
                Directory.SetCreationTimeUtc(Folder, DateTime.UtcNow + by);
                await UntilAsync(() => Monitor.GetStatus(Folder)!.IsRecovering);
                await UntilAsync(() => !Monitor.GetStatus(Folder)!.IsRecovering);
            }
            else // 别的系统上不会因此重新监听，让存储停顿一下
                await PauseAsync(() => _storage.Alter = (path, found) => path == Folder && found.Identity is { } identity ? found with { Identity = Shift(identity, by) } : found);
            await Task.Delay(Settled);
        }
        Write(At("又来的.mp3"), "内容");
        await AssertQueuedAsync("新来的.mp3", "又来的.mp3");
        Assert.Equal(["登记过的.mp3 = 登记过的"], await WorksAsync());
    }

    /// <summary>里面有一个没有权限的子文件夹（群晖的 @eaDir、别的账号拷来的），识别时跳过它，等写完时也要跳过，不然永远等不到。</summary>
    [Fact]
    public async Task FolderWithAnUnreadableSubfolder_IsStillComplete()
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess) return; // 管理员什么都读得到
        var path = Path.GetDirectoryName(Write(At("专辑", "01.mp3"), "第一首"))!;
        var locked = Directory.CreateDirectory(At("专辑", "别人的")).FullName;
        File.SetUnixFileMode(locked, UnixFileMode.None);
        try { Assert.Equal(Stability.Ready, await WaitAsync(new FileStabilityChecker(new StorageProbe { SettleInterval = TimeSpan.FromMilliseconds(20) }), path).WaitAsync(TimeSpan.FromSeconds(10))); }
        finally { File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    }

    /// <summary>先建好文件夹，访达、资源管理器、群晖马上往里放了自己的文件，过一会儿才把几张碟拖进去。里面只有这些的，和空着的一样。</summary>
    [Theory]
    [InlineData(".DS_Store")]
    [InlineData("desktop.ini")]
    [InlineData("@eaDir/SYNO@.fileindexdb")]
    [InlineData("01.mp3.tmp")] // 正在下载
    public async Task FolderWithNothingButSystemFiles_IsStillWaitedFor(string file)
    {
        await StartAsync();
        Directory.CreateDirectory(At("两碟专辑"));
        Write(At("两碟专辑", file), "系统自己放的");
        await Task.Delay(Settled);
        Assert.DoesNotContain("两碟专辑", QueuedNames());
        Write(At("两碟专辑", "Disc 1", "01.mp3"), "第一碟");
        await AssertQueuedAsync("两碟专辑");
    }

    /// <summary>早就在那里的架子，监视重新开始时、用户给它改名时都还是架子。删掉之后放进来同名的专辑，就是新的。</summary>
    [Fact]
    public async Task ShelfThatIsRenamedOrReplaced_IsOnlyTakenWhenItIsAnother()
    {
        foreach (var shelf in new[] { "按年份整理", "合集" }) Write(At(shelf, "2024", "某张专辑", "01.mp3"), "架子上的");
        await StartAsync();
        await PauseAsync();
        MoveFolder(At("按年份整理"), At("按年份"));
        DeleteFolder(At("合集"));
        await Task.Delay(IsMac ? 1500 : 200);
        Write(At("合集", "Disc 1", "01.mp3"), "新专辑");
        await AssertQueuedAsync("合集");
    }

    /// <summary>
    /// 开始监听的那一下，刚列完里面有什么，或者正要列的时候，一个架子就改了名，另一个删掉了。收到通知时还不知道是哪个文件夹，知道之后要补上。列出来的已经是新名字的，也还是那个架子。
    /// </summary>
    /// <param name="isLoose">照 macOS 的样子通知，收到的平时要排着队看一眼磁盘再处理，这时不能排在后面：看得慢的话，轮到时已经开始监听了。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ShelfThatChangesWhileSubscribing_IsKeptTrackOf(bool isListedAfterwards, bool isLoose = false)
    {
        if (isLoose) _storage.HasLooseNotices = true;
        foreach (var shelf in new[] { "按年份整理", "合集" }) Write(At(shelf, "2024", "某张专辑", "01.mp3"), "架子上的");
        var (isChanged, looked) = (false, 0);
        void Wait(int times)
        {
            for (var i = 0; i < times; i++) // 边等边记进展，不算存储没有答复
            {
                Thread.Sleep(IsMac ? 500 : 100);
                StorageProbe.Report();
            }
        }
        void Change()
        {
            if (isChanged) return;
            isChanged = true;
            MoveFolder(At("按年份整理"), At("按年份"));
            DeleteFolder(At("合集"));
            Wait(5); // 等系统的通知
        }
        _storage.Failing = path =>
        {
            if (isLoose && isChanged && path == Folder && Interlocked.Exchange(ref looked, 1) == 0) Wait(8);
            return null;
        };
        _storage.AlterEntries = (folder, entries) =>
        {
            if (isListedAfterwards && folder == Folder) Change();
            return isListedAfterwards ? Directory.EnumerateFileSystemEntries(folder) : entries;
        };
        _storage.Alter = (path, found) =>
        {
            if (!isListedAfterwards && path == Folder) Change();
            return found;
        };
        await StartAsync();
        await PauseAsync(() => Write(At("合集", "Disc 1", "01.mp3"), "新专辑"));
        await AssertQueuedAsync("合集");
    }

    /// <summary>
    /// 写完了、收下了，还没有提交，存储就断开了，露出来的是挂载点。没有提交过的不能当作收下了，也不能当作早就在那里的，接回来之后从头再看。
    /// </summary>
    /// <param name="isNoticed">收到通知的，不然就是断开的时候放进来、恢复之后补扫找到的。</param>
    /// <param name="song">歌都在下一层的，早就在那里的话是整理用的架子，不收。</param>
    [Theory]
    [InlineData(true, "01.mp3")]
    [InlineData(true, "Disc 1/01.mp3")]
    [InlineData(false, "Disc 1/01.mp3")]
    public async Task StorageLostOnceAWorkIsTaken_IsLookedAtAgain(bool isNoticed, string song)
    {
        await StartAsync();
        var lost = 0;
        _storage.Alter = (path, found) =>
        {
            if (path == At("专辑") && Environment.StackTrace.Contains("SeeAsync") && Interlocked.Exchange(ref lost, 1) == 0)
            {
                MoveFolder(Folder, Folder + "-detached");
                Write(At("挂载点.txt"), "x");
            }
            return found;
        };
        void Put()
        {
            Write(Path.Combine([Folder + "-in", .. song.Split('/')]), "歌");
            MoveFolder(Folder + "-in", At("专辑"));
        }
        if (isNoticed) Put();
        else await PauseAsync(Put);
        bool IsRecovering() => Monitor.GetStatus(Folder)!.IsRecovering;
        await UntilAsync(() => Volatile.Read(ref lost) == 1 && IsRecovering());
        await UntilAsync(() => !IsRecovering());
        MoveFolder(Folder, Folder + "-mount");
        MoveFolder(Folder + "-detached", Folder);
        await UntilAsync(IsRecovering);
        await UntilAsync(() => !IsRecovering());
        await UntilAsync(() => QueuedNames().Contains("专辑"));
        await Task.Delay(Settled);
        Assert.Single(QueuedNames(), "专辑");
        await Monitor.StopAsync(Folder);
    }

    private static Task<Stability> WaitAsync(FileStabilityChecker checker, string path, bool isOld = false) => checker.WaitAsync(path, () => isOld, _ => false, default);

    /// <summary>大文件拷了很久。以前只看六十次，平时是两分钟，之后就没有人管了。每看一次之前都又写了一点：在另一边一直写的话，机器忙的时候停上一会儿，就真的像写完了。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ArrivalThatTakesLong_IsWaitedFor(bool isFolder)
    {
        var (storage, looks, enough) = (new HungStorage { SettleInterval = TimeSpan.FromMilliseconds(20) }, new ConcurrentQueue<string>(), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        var (checker, startedAt) = (new FileStabilityChecker(storage), Stopwatch.GetTimestamp());
        var path = At("放进来的");
        var file = isFolder ? Path.Combine(path, "Disc 1", "01.mp3") : path;
        if (isFolder) Directory.CreateDirectory(path);
        else Write(file, "开头");
        var waiting = WaitAsync(checker, path);
        Assert.Equal(Stability.AlreadyWaiting, await WaitAsync(checker, path));
        if (isFolder) await Task.Delay(500);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        storage.Failing = at =>
        {
            if (at != path) return null;
            File.AppendAllText(file, "内容");
            looks.Enqueue($"{Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds:F0} 毫秒 {new FileInfo(file).Length} 字节");
            if (looks.Count >= 2 * 70) enough.TrySetResult(); // 每次先问有没有答复，再看，一共七十次
            return null;
        };
        Assert.True(await Task.WhenAny(waiting, enough.Task).WaitAsync(TimeSpan.FromSeconds(60)) == enough.Task, $"还在写就不等了，每次看之前写到：{string.Join('，', looks)}");
        storage.Failing = null;
        Assert.Equal(Stability.Ready, await waiting.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(new FileInfo(file).Length, (await checker.SeeAsync(path, _ => false, default))!.Contents.Size);

        Assert.Equal(Stability.Ready, await WaitAsync(checker, Directory.CreateDirectory(At("空的")).FullName, isOld: true).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(Stability.Gone, await WaitAsync(checker, At("不在的")));
    }

    /// <summary>收下之后临时放进来一个文件又删掉了，和收下的时候一样，不用再识别。接着看，之后真的又写了照样看得出来，要记下来的那一刻读不到也还要再看。</summary>
    [Fact]
    public async Task FolderThatIsBackToWhatItWas_IsStillLookedAtLater()
    {
        var storage = new HungStorage { SettleInterval = TimeSpan.FromMilliseconds(40) };
        var checker = new FileStabilityChecker(storage);
        Write(At("专辑", "01.mp3"), "第一首");
        var taken = (await checker.SeeAsync(At("专辑"), _ => false, default))!;
        var waiting = checker.WaitForMoreAsync(At("专辑"), taken, 20, () => true, () => Task.FromResult(true), _ => false, default); // 过 200 毫秒看第一次，再安静 800 毫秒
        Write(At("专辑", "临时.tmp"), "x");
        await Task.Delay(500);
        File.Delete(At("专辑", "临时.tmp"));
        await Task.Delay(1500);
        Assert.False(waiting.IsCompleted);
        var tries = 0;
        storage.Alter = (_, found) => ++tries == 1 ? throw new IOException("网络断了一下") : found;
        Write(At("专辑", "02.mp3"), "第二首");
        Assert.Equal(2, (await waiting.WaitAsync(TimeSpan.FromSeconds(30)))?.Contents.Count);
        Assert.Equal(2, tries);
    }

    /// <summary>去看的那一刻存储正好断开，确认是哪个文件夹时又接上了，监视都没有发现。看到的“不在了”不算数。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StorageThatIsGoneForAnInstant_DoesNotMeanTheFileIsGone(bool isRenamed)
    {
        if (isRenamed) await ImportAsync(Write(At("旧名字.mp3"), "内容"), "作品");
        await StartAsync();
        var (path, gate, looks, isAway) = (At("新名字.mp3"), new Lock(), 0, false);
        _storage.Failing = at =>
        {
            lock (gate)
                if (isAway && at == Folder)
                {
                    MoveFolder(Folder + "-away", Folder);
                    isAway = false;
                }
                else if (at == path && ++looks == (isRenamed ? 1 : 2)) // 等写完时，先确认它有答复，再去看
                {
                    MoveFolder(Folder, Folder + "-away");
                    isAway = true;
                }
            return null;
        };
        if (isRenamed) File.Move(At("旧名字.mp3"), path);
        else Write(path, "内容");
        await UntilAsync(() => looks >= (isRenamed ? 1 : 2));
        if (isRenamed)
        {
            await Task.Delay(1000);
            await Monitor.ReconcileAsync(Folder); // 平时半分钟之后自己会再看
            await UntilRowsAsync("新名字.mp3 = 作品");
        }
        await AssertQueuedAsync(isRenamed ? [] : ["新名字.mp3"]);
    }

    /// <summary>文件夹里同时在写好几个（种子客户端直接下载到这里）。最近修改过的那个写完了，或者修改时间比现在还晚，都不说明别的也写完了。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FolderIsNotComplete_WhileAnyFileIsStillBeingWritten(bool isLocked)
    {
        var checker = new FileStabilityChecker(new StorageProbe { SettleInterval = TimeSpan.FromMilliseconds(100) });
        var path = At("放进来的");
        var file = Write(Path.Combine(path, "01.mkv"), new string('x', 1000));
        File.SetLastWriteTimeUtc(Write(Path.Combine(path, "02.srt"), "已经写完的"), DateTime.UtcNow.AddDays(1));
        var writing = isLocked ? new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.None) : null;
        var waiting = WaitAsync(checker, path);
        for (var i = 0; i < 100; i++)
        {
            if (!isLocked) File.SetLastWriteTimeUtc(file, new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(i * 4));
            await Task.Delay(10);
        }
        Assert.False(waiting.IsCompleted);
        writing?.Dispose();
        Assert.Equal(Stability.Ready, await waiting.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    /// <summary>空着等了很久，隔很长时间才看一次。这时又收到同名的通知，多半是删掉之后又放进来了，不能再等那么久。</summary>
    [Fact]
    public async Task LongWait_IsCutShortWhenTheFolderIsMentionedAgain()
    {
        // 刚刚看过，不叫醒的话下一次要隔 0.4 秒，无论如何也快不了。叫醒了却没有这么快，可能只是电脑正忙，再试
        for (var tries = 1; await TakeAsync() is var took && took > TimeSpan.FromMilliseconds(300); tries++)
            Assert.True(tries < 5, $"等了 {took}");

        async Task<TimeSpan> TakeAsync()
        {
            var storage = new HungStorage { SettleInterval = TimeSpan.FromMilliseconds(1) };
            var checker = new FileStabilityChecker(storage);
            var path = Directory.CreateDirectory(At("空的 " + Guid.NewGuid())).FullName;
            var waiting = WaitAsync(checker, path);
            await Task.Delay(8000);
            var looked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            storage.Failing = at =>
            {
                if (at == path) looked.TrySetResult();
                return null;
            };
            await looked.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Write(Path.Combine(path, "01.mp3"), "内容");
            var startedAt = Stopwatch.GetTimestamp();
            Assert.Equal(Stability.AlreadyWaiting, await WaitAsync(checker, path));
            Assert.Equal(Stability.Ready, await waiting.WaitAsync(TimeSpan.FromSeconds(10)));
            return Stopwatch.GetElapsedTime(startedAt);
        }
    }

    /// <summary>可能要等上几天，不能每两秒就把硬盘上的都列一遍。</summary>
    [Theory]
    [InlineData("file", 10, 0, 2)]
    [InlineData("file", 100, 0, 5)]
    [InlineData("file", 3600, 0, 10)]
    [InlineData("folder", 3600, 1, 30)]
    [InlineData("folder", 36000, 20, 200)] // 列一遍就要二十秒
    [InlineData("empty folder", 36000, 0, 1800)]
    [InlineData("unreadable", 36000, 15, 10)]
    public void LongWaits_AreLookedAtLessOften(string what, int waited, int took, int expected)
    {
        var contents = what == "unreadable" ? null : new FileStabilityChecker.Contents(what != "file", 0, 0, 0, IsEmpty: what == "empty folder");
        Assert.Equal(TimeSpan.FromSeconds(expected), new FileStabilityChecker(new StorageProbe()).GetDelay(contents, TimeSpan.FromSeconds(waited), TimeSpan.FromSeconds(took)));
    }

    /// <summary>先占好全部的位置再往里写，大小从头到尾都不变。往 Samba 上拷时修改时间一直在变，Windows 上写完之前别的程序不能打开。</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ArrivalWhoseSizeDoesNotChange_IsWaitedFor(bool isFolder, bool isLocked)
    {
        var checker = new FileStabilityChecker(new StorageProbe { SettleInterval = TimeSpan.FromMilliseconds(100) });
        var path = At("放进来的");
        if (isFolder) File.SetLastWriteTimeUtc(Write(Path.Combine(path, "已经拷完的.mp3"), "拷完的"), new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var file = Write(isFolder ? Path.Combine(path, "Disc 1", "01.mp3") : path, new string('x', 1000));
        var writing = isLocked ? new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.None) : null;
        var waiting = WaitAsync(checker, path);
        for (var i = 0; i < 100; i++)
        {
            if (!isLocked) File.SetLastWriteTimeUtc(file, new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(i * 4));
            await Task.Delay(10);
        }
        Assert.False(waiting.IsCompleted);
        writing?.Dispose();
        Assert.Equal(Stability.Ready, await waiting.WaitAsync(TimeSpan.FromSeconds(10)));
    }
}
