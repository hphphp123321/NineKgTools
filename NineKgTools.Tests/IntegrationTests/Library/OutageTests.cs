using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Models.Tasks;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Progress;
using NineKgTools.Core.Services.Source;
using NineKgTools.Core.Services.Tasks;
using NineKgTools.Core.Services.Tasks.IdentificationTasks;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>存储断开一阵再恢复：漏掉的都要补上，不能认错，存储没有问题时也不能说成断开。</summary>
public sealed class OutageTests : LibraryFixture, IDisposable
{
    private readonly HungStorage _storage = new() { Limit = TimeSpan.FromSeconds(1), PatientLimit = TimeSpan.FromSeconds(1), CheckInterval = TimeSpan.FromSeconds(1), SettleInterval = TimeSpan.FromSeconds(0.5) };
    private static readonly TimeSpan Settled = TimeSpan.FromSeconds(OperatingSystem.IsMacOS() ? 6 : 4); // 收到通知、等到写完、提交识别，一共要多久
    private string Nas => Folder + "-nas";
    private Config Config => Root.GetRequiredService<Config>();
    private UnifiedTaskService Tasks => Root.GetRequiredService<UnifiedTaskService>();
    private MonitorService Monitor => Root.GetRequiredService<MonitorService>();
    private TaskMetadataStore Metadata => Root.GetRequiredService<TaskMetadataStore>();
    private ScopedOperation<T> Use<T>() where T : notnull => Root.GetRequiredService<ScopedOperation<T>>();
    private Task StartUpAsync() => Use<FilesService>().RunAsync(s => s.StartProcessConfiguredFolders());

    /// <summary>启动，执行启动时的扫描。</summary>
    private async Task ScanAtStartUpAsync()
    {
        await StartUpAsync();
        await ScanAsync();
    }

    /// <summary>执行排着队的那一次扫描。机器很忙时存储一秒之内可能没有答复，启动时的扫描等它答复了才会补上。</summary>
    private async Task ScanAsync()
    {
        await UntilAsync(() => Queued<BatchSourceIdentificationTask>().Length > 0);
        await Tasks.ExecuteParentTaskAsync(Assert.Single(Queued<BatchSourceIdentificationTask>()).TaskId, null);
    }

    private T[] Queued<T>() where T : class => Metadata.GetActiveTaskIds().Select(id => Metadata.Find(id)!.Task).OfType<T>().ToArray();
    private string[] QueuedNames() => Queued<SingleSourceIdentificationTask>().Select(t => t.TaskName).Order().ToArray();
    private Task<List<MediaSource>> SourcesAsync() => Use<MediaDbContext>().RunAsync(db => db.MediaSources.AsNoTracking().ToListAsync());

    protected override void ConfigureServices(IServiceCollection services, Config config)
    {
        services.RemoveAll<StorageProbe>();
        services.AddSingleton<StorageProbe>(_storage);
        config.Source.WatchFolders = [Directory.CreateDirectory(Nas).FullName];
        config.Tasks.RetryCount = 1;
        File.WriteAllText(Path.Combine(Nas, "别的作品.mp3"), "test");
    }

    public void Dispose() => _storage.Recover();

    private static async Task UntilAsync(Func<bool> condition)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!condition()) await Task.Delay(50, stop.Token);
    }

    private async Task WatchedAgainAsync()
    {
        await UntilAsync(() => Monitor.GetStatus(Nas)!.IsRecovering);
        await UntilAsync(() => !Monitor.GetStatus(Nas)!.IsRecovering);
    }

    private async Task<string> AddAsync(string name, string file)
    {
        var path = Path.Combine(Nas, name, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "test");
        return Path.Combine(Nas, name);
    }

    private SingleSourceIdentificationTask Identify(string path) =>
        new(Root.GetRequiredService<IServiceScopeFactory>(), path, new IdentificationOptions()) { IsDiscovery = true };

    [Fact]
    public async Task FolderRegisteredDuringTheOutage_IsIdentifiedAsWhatItIs()
    {
        // 读不到磁盘时分类只能记成未知。恢复后不更正的话，会到所有站点上去找，把专辑认成同名的动画。
        var album = await AddAsync("专辑", "01.mp3");
        var asked = new List<TopCategory>();
        Website.RespondAsync = (query, _) =>
        {
            asked.Add(query.Category);
            return Task.FromResult<WorkMetadata?>(null);
        };
        var task = Identify(album);
        await Tasks.SubmitTaskAsync(task);
        _storage.Hang(Nas);
        await Tasks.ExecuteTaskAsync(task.TaskId, null).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(TopCategory.Unknown, Assert.Single(await SourcesAsync()).PossibleTopCategory);
        _storage.Recover();
        await Tasks.ExecuteTaskAsync(task.TaskId, null);
        Assert.Equal([TopCategory.Audio], asked);
        var saved = Assert.Single(await SourcesAsync());
        Assert.Equal((TopCategory.Audio, true, null), (saved.PossibleTopCategory, saved.IsFolder, saved.SiteFailures)); // 列表里也跟着更正
    }

    [Theory]
    [InlineData(true)] // 列到一半断开，马上再看也读不到
    [InlineData(false)] // 存储没有问题，只是里面有个位置读不出来
    public async Task FolderThatCouldNotBeListedCompletely_IsNotTakenForAnEmptyOne(bool disconnected)
    {
        var album = await AddAsync("专辑", "01.mp3");
        var listings = 0;
        _storage.AlterListing = source =>
        {
            listings++;
            source.Content = new SourceContent(0, source.Content!.Files) { IsPartial = true };
            if (disconnected) _storage.Alter = (_, found) => found with { State = PathState.Unknown, Identity = null };
            return source;
        };
        Website.RespondAsync = (query, _) => Task.FromResult<WorkMetadata?>(query.Category == TopCategory.Audio ? AudioWork(query.Name) : null);
        var task = Identify(album);
        await Tasks.SubmitTaskAsync(task);
        await Tasks.ExecuteTaskAsync(task.TaskId, null);
        Assert.Equal((disconnected ? 1 : 0, disconnected ? 1 : 2), (Metadata.GetRetryCount(task.TaskId), listings));
        if (disconnected)
        {
            (_storage.Alter, _storage.AlterListing) = (null, null);
            await Tasks.ExecuteTaskAsync(task.TaskId, null);
        }
        Assert.Equal((1, disconnected ? 4 : 0), (Website.Calls, await Use<MediaDbContext>().RunAsync(db => db.Medias.Select(m => m.Size).SingleAsync())));
    }

    [Theory]
    [InlineData("ready")] // 对照：开机时已经接好
    [InlineData("missing")] // 开机时还没有接上，文件夹不存在
    [InlineData("empty")] // 开机时还没有接上，只有一个空的挂载点
    public async Task ScanAfterALateStart_IsTheSameAsTheOneAtStartup(string start)
    {
        // 上次站点连不上的要再试，群晖的缩略图文件夹和只装着子文件夹的不收
        var failed = new MediaSource(await AddAsync("上次连不上站点", "01.mp3")) { SiteFailures = [new SiteFailure("Test", SiteProblem.Unreachable)] };
        var nested = new MediaSource(await AddAsync("分成两碟", Path.Combine("Disc 1", "01.mp3"))) { SiteFailures = [new SiteFailure("Test", SiteProblem.Timeout)] };
        var unmatched = new MediaSource(await AddAsync("没有匹配", "01.mp3"));
        foreach (var source in new[] { failed, nested, unmatched }) await Use<SourceService>().RunAsync(s => s.AddMediaSourceAsync(source));
        // 已经有候选和已经入库的不用再查
        var (pending, saved) = (await AddAsync("待确认", "01.mp3"), await AddAsync("已入库", "01.mp3"));
        await Use<FilesService>().RunAsync(async s => await s.SavePendingAsync((await s.BeginManualAddAsync(pending)).CreateDraft("候选", TopCategory.Audio)));
        await Use<FilesService>().RunAsync(async s => await s.CommitAsync((await s.BeginManualAddAsync(saved)).CreateDraft("作品", TopCategory.Audio)));
        await AddAsync("按年份整理", Path.Combine("2024", "某张专辑", "01.mp3"));
        await AddAsync("@eaDir", Path.Combine("别的作品.mp3", "SYNOAUDIO_01APIC_03.jpg"));

        if (start != "ready") Directory.Move(Nas, Nas + "-detached");
        if (start == "empty") Directory.CreateDirectory(Nas);
        await StartUpAsync();
        Assert.Equal(start == "missing" ? 0 : 1, Queued<BatchSourceIdentificationTask>().Length);
        if (start == "empty")
        {
            await Tasks.ExecuteParentTaskAsync(Queued<BatchSourceIdentificationTask>()[0].TaskId, null);
            Assert.Empty(QueuedNames());
            Directory.Delete(Nas);
        }
        if (start != "ready") Directory.Move(Nas + "-detached", Nas);
        await UntilAsync(() => Queued<BatchSourceIdentificationTask>().Length == 1);
        await Tasks.ExecuteParentTaskAsync(Queued<BatchSourceIdentificationTask>()[0].TaskId, null);
        await UntilAsync(() => Monitor.GetStatus(Nas) is { IsRecovering: false } && Queued<SingleSourceIdentificationTask>().Length >= 6);
        await Task.Delay(1000);
        await Monitor.StopAsync(Nas);
        Assert.Equal(["识别: 上次连不上站点", "识别: 分成两碟", "识别: 别的作品.mp3", "识别: 已入库", "识别: 待确认", "识别: 没有匹配"], QueuedNames()); // 每个只有一次
        Assert.Single(Queued<BatchSourceIdentificationTask>()); // 只扫描了这一遍
        foreach (var task in Queued<SingleSourceIdentificationTask>()) await Tasks.ExecuteTaskAsync(task.TaskId, null);
        Assert.Equal(3, Website.Calls); // 例行扫描不再查已经知道没有匹配的
    }

    [Fact]
    public async Task LeftoversInTheMountPoint_DoNotHideWhatFailedLastTime()
    {
        // 开机时存储没有接上，挂载点里却放着别的文件，扫描正常结束，看不出漏掉了什么。接上之后，上次没识别成的要各再试一次
        async Task<MediaSource> FailedAsync(string name, string file, string? path = null) => await Use<SourceService>().RunAsync(async s =>
            await s.AddMediaSourceAsync(new MediaSource(path ?? await AddAsync(name, file)) { SiteFailures = [new SiteFailure("Test", SiteProblem.Timeout)] }));
        await FailedAsync("上次连不上站点", "01.mp3");
        await FailedAsync("分成两碟", Path.Combine("Disc 1", "01.mp3"));
        await AddAsync("按年份整理", Path.Combine("2024", "单独加的.mp3"));
        await FailedAsync("", "", Path.Combine(Nas, "按年份整理", "2024", "单独加的.mp3"));
        var removed = await FailedAsync("等的时候移除了", "01.mp3");
        var queued = await FailedAsync("已经在排队", "01.mp3");
        await Use<SourceService>().RunAsync(async s => await s.AddMediaSourceAsync(new MediaSource(await AddAsync("没有匹配", "01.mp3"))));
        var (pending, saved) = (await AddAsync("待确认", "01.mp3"), await AddAsync("已入库", "01.mp3"));
        await Use<FilesService>().RunAsync(async s => await s.SavePendingAsync((await s.BeginManualAddAsync(pending)).CreateDraft("候选", TopCategory.Audio)));
        await Use<FilesService>().RunAsync(async s => await s.CommitAsync((await s.BeginManualAddAsync(saved)).CreateDraft("作品", TopCategory.Audio)));
        await AddAsync("Thumbs", "01.jpg"); // 挂载点里也有一个同名的，不能因此当成同一个文件夹，把整理用的文件夹都当成新放进来的
        Website.RespondAsync = (query, _) => query.Name == "上次连不上站点" ? throw new HttpRequestException("offline") : Task.FromResult<WorkMetadata?>(AudioWork(query.Name));

        Directory.Move(Nas, Nas + "-detached");
        await AddAsync("", "残留的单曲.mp3");
        await AddAsync("Thumbs", "01.jpg");
        await ScanAtStartUpAsync();
        Assert.Equal(["识别: Thumbs", "识别: 残留的单曲.mp3"], QueuedNames());
        foreach (var task in Queued<SingleSourceIdentificationTask>()) await Tasks.ExecuteTaskAsync(task.TaskId, null);
        await Use<SourceService>().RunAsync(s => s.RemoveUnidentifiedAsync(removed.Id));
        await Tasks.SubmitTaskAsync(Identify(queued.FullPath));
        Directory.Move(Nas, Nas + "-leftovers"); // 接上存储之后，原来放着的被盖在下面，不会收到删除的通知
        Directory.Move(Nas + "-detached", Nas);
        await WatchedAgainAsync();
        await UntilAsync(() => QueuedNames().Contains("识别: 别的作品.mp3"));
        await Task.Delay(Settled); // 整理用的文件夹不收
        Assert.Equal(["识别: 上次连不上站点", "识别: 分成两碟", "识别: 别的作品.mp3", "识别: 单独加的.mp3", "识别: 已经在排队", "识别: 等的时候移除了"], QueuedNames());
        Assert.Empty(Queued<BatchSourceIdentificationTask>());
        while (Queued<SingleSourceIdentificationTask>() is [var next, ..]) await Tasks.ExecuteTaskAsync(next.TaskId, null);

        // 站点仍然连不上的，存储再断开、恢复时不用又试一遍
        Directory.Move(Nas, Nas + "-detached");
        await AddAsync("", "残留的单曲.mp3");
        await WatchedAgainAsync();
        Directory.Delete(Nas, true);
        Directory.Move(Nas + "-detached", Nas);
        await WatchedAgainAsync();
        await Task.Delay(1000);
        Assert.Empty(QueuedNames());
        await Monitor.StopAsync(Nas);
    }

    [Fact]
    public async Task ScanRightAfterTheStorageIsAttached_DoesNotTakeShelvesForNewWorks()
    {
        // 启动时监视的是挂载点里残留的东西，排队的扫描轮到时存储刚好接上，监视还没有发现。整理用的文件夹早就在那里，不是新放进来的
        await AddAsync("按年份整理", Path.Combine("2024", "某张专辑", "01.mp3"));
        Directory.Move(Nas, Nas + "-detached");
        await AddAsync("", "残留的单曲.mp3");
        await StartUpAsync();
        await UntilAsync(() => Queued<BatchSourceIdentificationTask>().Length > 0);
        Directory.Move(Nas, Nas + "-leftovers");
        Directory.Move(Nas + "-detached", Nas);
        var watching = WatchedAgainAsync();
        await ScanAsync();
        await watching;
        await Task.Delay(Settled); // 等写入完成
        Assert.Equal(["识别: 别的作品.mp3"], QueuedNames());
        await Monitor.StopAsync(Nas);
    }

    [Fact]
    public async Task RecoveredBeforeTheScanCouldRememberIt_IsRetriedAtOnce()
    {
        // 扫描看的时候还看不到，记下来之前刚好恢复，监视那边已经补扫过了。这时要马上再看一遍，不能等到下一次断开
        var album = await AddAsync("两碟专辑", Path.Combine("Disc 1", "01.mp3"));
        var failed = await Use<SourceService>().RunAsync(s => s.AddMediaSourceAsync(new MediaSource(album) { SiteFailures = [new SiteFailure("Test", SiteProblem.Timeout)] }));
        Assert.True(await Monitor.StartAsync(Nas, "watch", new IdentificationOptions()));
        Monitor.RetryWhenSeen(Nas, [failed.Id]);
        await UntilAsync(() => QueuedNames().SequenceEqual(["识别: 两碟专辑"]));
        await Monitor.StopAsync(Nas);
    }

    [Theory]
    [InlineData("removed")]
    [InlineData("removed and added back")] // 同一个位置又登记了一条，归登记它的操作处理
    [InlineData("imported")] // 用户自己手动加进库里了
    public async Task FailedSourceDealtWithWhileItIsLookedFor_IsNotIdentifiedAgain(string what)
    {
        // 恢复之后要把上次没识别成的再试一次。已经查出了是哪一条，正在看磁盘的时候，用户处理了它
        var album = await AddAsync("两碟专辑", Path.Combine("Disc 1", "01.mp3"));
        Task<MediaSource> AddFailedAsync() => Use<SourceService>().RunAsync(s => s.AddMediaSourceAsync(new MediaSource(album) { SiteFailures = [new SiteFailure("Test", SiteProblem.Timeout)] }));
        var failed = await AddFailedAsync();
        Assert.True(await Monitor.StartAsync(Nas, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Nas, again: false, default); // 开始监视时的核对已经做完
        if (OperatingSystem.IsMacOS()) await Task.Delay(2000); // 刚建好的，开始监听之后也会补发通知，等它过去，不然停下来的可能是它
        var pause = _storage.PauseAt(album);
        Monitor.RetryWhenSeen(Nas, [failed.Id]);
        await pause.Reached;
        if (what == "imported") await Use<FilesService>().RunAsync(async s => await s.CommitAsync((await s.BeginManualAddAsync(album)).CreateDraft("作品", TopCategory.Audio)));
        else await Use<SourceService>().RunAsync(s => s.RemoveUnidentifiedAsync(failed.Id));
        if (what == "removed and added back") await AddFailedAsync();
        var before = (await SourcesAsync()).Select(s => (s.Id, s.InDatabase, s.SiteFailures?.Count)).ToArray();
        pause.Continue();
        await Monitor.AlignAsync(Nas, again: false, default); // 排在它后面，等它做完
        Assert.Empty(QueuedNames());
        Assert.Equal(before, (await SourcesAsync()).Select(s => (s.Id, s.InDatabase, s.SiteFailures?.Count)));
        await Monitor.StopAsync(Nas);
    }

    [Fact]
    public async Task FailedSourceIdentifiedWhileItsRetryIsQueued_IsNotReportedAsAFailure()
    {
        var album = await AddAsync("两碟专辑", Path.Combine("Disc 1", "01.mp3"));
        var failed = await Use<SourceService>().RunAsync(s => s.AddMediaSourceAsync(new MediaSource(album) { SiteFailures = [new SiteFailure("Test", SiteProblem.Timeout)] }));
        Assert.True(await Monitor.StartAsync(Nas, "watch", new IdentificationOptions()));
        Monitor.RetryWhenSeen(Nas, [failed.Id]);
        await UntilAsync(() => QueuedNames().SequenceEqual(["识别: 两碟专辑"]));
        await Use<FilesService>().RunAsync(async s => await s.SavePendingAsync((await s.BeginManualAddAsync(album)).CreateDraft("自己填的", TopCategory.Audio)));
        var id = Assert.Single(Queued<SingleSourceIdentificationTask>()).TaskId;
        await Tasks.ExecuteTaskAsync(id, null);
        Assert.Equal((0, "已保留待确认结果: 自己填的"), (Website.Calls, Tasks.GetExecutionHistory().Single(h => h.TaskId == id).Message));
        await Monitor.StopAsync(Nas);
    }

    [Theory]
    [InlineData("reconcile")] // 存储恢复之后的补扫
    [InlineData("scan")] // 刚加进监视列表。里面只有子文件夹，扫描的规则不收，但是监视没有见过它，会当成新放进来的
    public async Task SourceRemovedDuringAScan_IsNotAddedBackByIt(string how)
    {
        // 扫描看磁盘的时候，用户移除了一条没有识别成的来源
        var album = await AddAsync("移除的专辑", how == "scan" ? Path.Combine("Disc 1", "01.mp3") : "01.mp3");
        var failed = await Use<SourceService>().RunAsync(s => s.AddMediaSourceAsync(new MediaSource(album)));
        Assert.True(await Monitor.StartAsync(Nas, "watch", new IdentificationOptions(), isNew: how == "scan"));
        await Monitor.AlignAsync(Nas, again: false, default); // 开始监视时的核对已经做完
        var (listing, go) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new ManualResetEventSlim());
        _storage.AlterEntries = (_, entries) =>
        {
            if (how == "reconcile" && Environment.StackTrace.Contains("ReconcileCoreAsync") && listing.TrySetResult()) go.Wait(TimeSpan.FromSeconds(30)); // 每隔几秒看一次的也会列
            return entries;
        };
        var pause = how == "scan" ? _storage.PauseAt(album) : null;
        var scan = how == "scan" ? Tasks.ExecuteParentTaskAsync(await Use<FilesService>().RunAsync(s => s.IdentifyBatchMedia(Nas, new IdentificationOptions(), startMonitoring: false)), null) : Monitor.ReconcileAsync(Nas);
        await (pause?.Reached ?? listing.Task.WaitAsync(TimeSpan.FromSeconds(30)));
        await Use<SourceService>().RunAsync(s => s.RemoveUnidentifiedAsync(failed.Id));
        pause?.Continue();
        go.Set();
        await scan;
        await UntilAsync(() => QueuedNames().Contains("识别: 别的作品.mp3"));
        await Task.Delay(Settled); // 等写入完成
        Assert.Equal(["识别: 别的作品.mp3"], QueuedNames());
        foreach (var task in Queued<SingleSourceIdentificationTask>().ToArray()) await Tasks.ExecuteTaskAsync(task.TaskId, null);
        Assert.Equal([Path.Combine(Nas, "别的作品.mp3")], await Use<MediaDbContext>().RunAsync(db => db.MediaSources.Select(s => s.FullPath).ToArrayAsync()));
        await Monitor.StopAsync(Nas);
    }

    [Fact]
    public async Task NewFileStillBeingCopiedWhenTheOldRecordIsRemoved_IsIdentifiedOnceItIsComplete()
    {
        // 大文件要拷好几分钟。旧版已经删掉，用户趁新版还在拷，把旧版的记录移除了。移除的是原来那个文件，新的拷完了还是要识别
        var path = Path.Combine(Nas, "作品.mp3");
        await File.WriteAllTextAsync(path, "旧版");
        var old = await Use<SourceService>().RunAsync(s => s.AddMediaSourceAsync(new MediaSource(path)));
        Assert.True(await Monitor.StartAsync(Nas, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Nas, again: false, default);
        File.Delete(path);
        await using (var copying = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite))
            for (var i = 0; i < 6; i++)
            {
                await copying.WriteAsync(new byte[1000]);
                await copying.FlushAsync();
                await Task.Delay(500);
                if (i == 3) await Use<SourceService>().RunAsync(s => s.RemoveUnidentifiedAsync(old.Id));
            }
        await UntilAsync(() => QueuedNames().SequenceEqual(["识别: 作品.mp3"]));
        await Monitor.StopAsync(Nas);
    }

    [Theory]
    [InlineData("silent", true)] // 一直没有答复
    [InlineData("error", true)] // 马上报错
    [InlineData("silent", false)] // 里面只有子文件夹，不是作品
    public async Task ScanWithASubfolderThatCannotBeRead_ContinuesWithTheRest(string kind, bool isWork)
    {
        // 监视文件夹里单独挂载着另一块存储，扫描时正好断开
        await AddAsync("专辑", "01.mp3");
        var mount = await AddAsync("另一块盘", isWork ? "01.mp3" : Path.Combine("某张专辑", "01.mp3"));
        Website.RespondAsync = (query, _) => Task.FromResult<WorkMetadata?>(AudioWork(query.Name));
        if (kind == "silent") _storage.Hang(mount);
        else _storage.Failing = path => SourcePresence.IsInside(mount, path) ? new IOException("Transport endpoint is not connected") : null;
        var scan = await Use<FilesService>().RunAsync(s => s.IdentifyBatchMedia(Nas, new IdentificationOptions { AutoAddToDatabase = true }, startMonitoring: false));
        await Tasks.ExecuteParentTaskAsync(scan, null).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(["识别: 专辑", "识别: 别的作品.mp3", "识别: 另一块盘"], QueuedNames());
        foreach (var task in Queued<SingleSourceIdentificationTask>()) await Tasks.ExecuteTaskAsync(task.TaskId, null).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(["专辑", "别的作品"], await Use<MediaDbContext>().RunAsync(db => db.Medias.Select(m => m.Title).OrderBy(t => t).ToArrayAsync()));
        var waiting = Assert.Single(Queued<SingleSourceIdentificationTask>()); // 读不到的等着再试，原因写在任务里
        var progress = Root.GetRequiredService<TaskProgressService>();
        Assert.Contains("存储", progress.GetProgress(waiting.TaskId)!.CurrentMessage);
        Assert.Equal(2, (await SourcesAsync()).Count); // 还不知道是不是作品，不登记

        // 恢复之后只识别一次，不是作品的不识别也不登记
        _storage.Failing = null;
        _storage.Recover();
        await Tasks.ExecuteTaskAsync(waiting.TaskId, null);
        Assert.Equal(isWork ? 3 : 2, (await SourcesAsync()).Count);
        Assert.Equal(isWork ? 3 : 2, Website.Calls);
        if (!isWork) Assert.Contains("里面没有直接放着媒体文件，没有识别", progress.GetProgress(waiting.TaskId)!.CurrentMessage);
        Assert.Equal("批次结束，成功 3，失败 0，取消 0", Tasks.GetExecutionHistory().Single(h => h.TaskId == scan).Message);
        Assert.Empty(Metadata.GetActiveTaskIds());
        Assert.Empty(Monitor.GetStatuses()); // 单次扫描不会顺便开始监视
    }

    [Fact]
    public async Task FoldersThatAreAlreadyRegistered_KeepTheirStateWhenTheyCannotBeRead()
    {
        // 已经入库的不用再看磁盘，也不能算成失败。上次没识别成的两碟专辑读得到之后接着再试，不管扫描的规则收不收
        var saved = await AddAsync("已入库", "01.mp3");
        await Use<FilesService>().RunAsync(async s => await s.CommitAsync((await s.BeginManualAddAsync(saved)).CreateDraft("作品", TopCategory.Audio)));
        var failed = new MediaSource(await AddAsync("分成两碟", Path.Combine("Disc 1", "01.mp3"))) { SiteFailures = [new SiteFailure("Test", SiteProblem.Timeout)] };
        await Use<SourceService>().RunAsync(s => s.AddMediaSourceAsync(failed));
        Website.RespondAsync = (query, _) => Task.FromResult<WorkMetadata?>(AudioWork(query.Name));
        _storage.Failing = path => new[] { saved, failed.FullPath }.Any(folder => SourcePresence.IsInside(folder, path)) ? new IOException("Input/output error") : null;
        await Tasks.ExecuteParentTaskAsync(await Use<FilesService>().RunAsync(s => s.IdentifyBatchMedia(Nas, startMonitoring: false)), null);
        Assert.Equal(["识别: 分成两碟", "识别: 别的作品.mp3", "识别: 已入库"], QueuedNames());
        foreach (var task in Queued<SingleSourceIdentificationTask>()) await Tasks.ExecuteTaskAsync(task.TaskId, null);
        Assert.Equal("识别: 分成两碟", Assert.Single(Queued<SingleSourceIdentificationTask>()).TaskName);
        _storage.Failing = null;
        await Tasks.ExecuteTaskAsync(Queued<SingleSourceIdentificationTask>()[0].TaskId, null);
        Assert.True((await SourcesAsync()).Single(s => s.FullPath == failed.FullPath).Identified);
        Assert.Empty(Metadata.GetActiveTaskIds());
    }

    [Fact]
    public async Task ScanOfAFolderThatStaysUnreadable_SaysSoAndSkipsWhatItMayNotRead()
    {
        // 重试用完了还是读不到的，算在失败里。系统自己用的文件夹没有权限，不用每次都报错
        var (mount, system) = (await AddAsync("另一块盘", "01.mp3"), await AddAsync("System Volume Information", "tracking.log"));
        _storage.Failing = path => SourcePresence.IsInside(mount, path) ? new IOException("Input/output error")
            : SourcePresence.IsInside(system, path) ? new UnauthorizedAccessException() : null;
        var scan = await Use<FilesService>().RunAsync(s => s.IdentifyBatchMedia(Nas, startMonitoring: false));
        await Tasks.ExecuteParentTaskAsync(scan, null);
        Assert.Equal(["识别: 别的作品.mp3", "识别: 另一块盘"], QueuedNames());
        while (Queued<SingleSourceIdentificationTask>() is [var next, ..]) await Tasks.ExecuteTaskAsync(next.TaskId, null);
        var history = Tasks.GetExecutionHistory();
        Assert.Contains("失败 1", history.Single(h => h.TaskId == scan).Message);
        Assert.Contains("存储", history.Single(h => h.TaskName == "识别: 另一块盘").Message);
        Assert.Equal(mount, history.Single(h => h.TaskName == "识别: 另一块盘").SourcePath); // 执行历史里可以重新识别
        Assert.DoesNotContain(await SourcesAsync(), s => s.FullPath == mount);
    }

    [Theory]
    [InlineData(true)] // 正在等它答复的那一个
    [InlineData(false)] // 排在后面的一个
    public async Task FolderRemovedWhileStartupIsWaiting_IsLeftAlone(bool silent)
    {
        var other = Directory.CreateDirectory(Path.Combine(Folder, "另一个监视文件夹")).FullName;
        await File.WriteAllTextAsync(Path.Combine(other, "作品.mp3"), "test");
        Config.Source.WatchFolders = [Nas, other];
        var removed = silent ? Nas : other;
        _storage.Hang(Nas);
        var starting = StartUpAsync();
        await UntilAsync(() => _storage.Waiting > 0);
        Config.Source.WatchFolders.Remove(removed); // 界面上的移除就是这两步
        await Monitor.StopAsync(removed);
        await starting.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal([silent ? other : Nas], Monitor.GetStatuses().Select(s => s.FolderPath));
        Assert.Equal(silent ? 1 : 0, Queued<BatchSourceIdentificationTask>().Length);
        foreach (var status in Monitor.GetStatuses()) await Monitor.StopAsync(status.FolderPath);
    }

    [Fact]
    public async Task EmptyWorkFolder_IsNotReportedAsAnOutage()
    {
        // 内容搬走了，或者下载工具刚建好。以前说成存储断开，留在待识别，每次启动再报一遍。
        var empty = Directory.CreateDirectory(Path.Combine(Nas, "RJ01234567 空的")).FullName;
        var id = await Use<FilesService>().RunAsync(s => s.IdentifyBatchMedia(Nas, startMonitoring: false));
        await Tasks.ExecuteParentTaskAsync(id, null);
        var task = Queued<SingleSourceIdentificationTask>().Single(t => t.TaskName.Contains("空的"));
        await Tasks.ExecuteTaskAsync(task.TaskId, null);
        Assert.Equal((0, "没有识别：文件夹里是空的。"), (Metadata.GetRetryCount(task.TaskId), Root.GetRequiredService<TaskProgressService>().GetProgress(task.TaskId)!.ErrorMessage));
        Assert.DoesNotContain(await SourcesAsync(), s => s.FullPath == empty);
    }

    [Theory]
    [InlineData(true)] // 用户把它移走了，收件文件夹平时就是空的
    [InlineData(false)] // 整个网络盘卸载了，挂载点是空的
    public async Task LastFileOfAWatchedFolder_IsOnlyGoneWhenTheFolderIsStillTheSame(bool moved)
    {
        var path = Path.Combine(Nas, "别的作品.mp3");
        Assert.True(await Monitor.StartAsync(Nas, "watch", null));
        await Use<FilesService>().RunAsync(s => s.IdentifyDiscoveredAsync(path, null, Root.GetRequiredService<SourceDiscovery>().Now));
        if (moved) File.Move(path, Path.Combine(Folder, "整理好的.mp3"));
        else
        {
            Directory.Move(Nas, Nas + "-detached");
            Directory.CreateDirectory(Nas);
        }
        var task = Assert.Single(Queued<SingleSourceIdentificationTask>());
        await Tasks.ExecuteTaskAsync(task.TaskId, null);
        Assert.Equal(moved ? 0 : 1, Metadata.GetRetryCount(task.TaskId));
        if (!moved) await Tasks.ExecuteTaskAsync(task.TaskId, null);
        Assert.Equal(moved ? 0 : 1, (await SourcesAsync()).Count);
        await Monitor.StopAsync(Nas);
    }

    [Theory]
    [InlineData("nothing")]
    [InlineData("silent")] // 添加时存储恰好没有答复
    [InlineData("one failed access")] // 第一次扫描偶然出错
    [InlineData("one work cancelled")]
    public async Task AddedWatchFolder_IsWatchedWhateverHappensToItsFirstScan(string what)
    {
        await AddAsync("专辑", "01.mp3");
        if (what != "silent") (_storage.Limit, _storage.PatientLimit) = (new StorageProbe().Limit, new StorageProbe().PatientLimit); // 和平时一样长：机器很忙时一秒之内可能没有答复，那不是存储断开了
        if (what == "silent")
        {
            _storage.Hang(Nas);
            var error = await Assert.ThrowsAsync<MediaConflictException>(() => Use<FilesService>().RunAsync(s => s.IdentifyBatchMedia(Nas)));
            Assert.Equal("现在读不到这个文件夹，恢复连接后会自动扫描并开始监视。", error.Message);
            _storage.Recover();
            await UntilAsync(() => Queued<BatchSourceIdentificationTask>().Length == 1);
        }
        else await Use<FilesService>().RunAsync(s => s.IdentifyBatchMedia(Nas));
        var isFailed = 0;
        if (what == "one failed access") _storage.AlterInfos = (folder, entries) => folder == Nas && Interlocked.Exchange(ref isFailed, 1) == 0 ? throw new IOException("Stale file handle") : entries;
        await Tasks.ExecuteParentTaskAsync(Assert.Single(Queued<BatchSourceIdentificationTask>()).TaskId, null);
        Assert.Equal(["识别: 专辑", "识别: 别的作品.mp3"], QueuedNames());
        if (what == "one work cancelled") Assert.True(await Tasks.CancelByIdAsync(Queued<SingleSourceIdentificationTask>()[0].TaskId));
        var left = QueuedNames();
        await UntilAsync(() => Monitor.GetStatus(Nas) is { IsRecovering: false });
        await File.WriteAllTextAsync(Path.Combine(Nas, "后来放进去的.mp3"), "test");
        await UntilAsync(() => QueuedNames().Contains("识别: 后来放进去的.mp3"));
        await Monitor.StopAsync(Nas); // 补上的扫描、正在进行的核对都做完
        Assert.Equal(left.Append("识别: 后来放进去的.mp3").Order(), QueuedNames()); // 每一项只提交过一次
        Assert.Single(Queued<BatchSourceIdentificationTask>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // 轮到扫描时存储没有答复
    public async Task WatchFolderRemovedDuringItsFirstScan_IsNotWatchedAgain(bool silent)
    {
        var scan = await Use<FilesService>().RunAsync(s => s.IdentifyBatchMedia(Nas));
        if (!silent) await Tasks.ExecuteParentTaskAsync(scan, null);
        Config.Source.WatchFolders = []; // 界面上的移除就是这两步
        await Monitor.StopAsync(Nas);
        if (silent)
        {
            _storage.Hang(Nas);
            await Tasks.ExecuteParentTaskAsync(scan, null).WaitAsync(TimeSpan.FromSeconds(30));
            _storage.Recover();
        }
        foreach (var task in Queued<SingleSourceIdentificationTask>()) await Tasks.ExecuteTaskAsync(task.TaskId, null);
        await Task.Delay(1500);
        Assert.Empty(Monitor.GetStatuses());
        Assert.Empty(Metadata.GetActiveTaskIds());

        Config.Source.WatchFolders = [Nas]; // 后来又加回来，只扫描一次
        await Use<FilesService>().RunAsync(s => s.IdentifyBatchMedia(Nas));
        await Task.Delay(500);
        Assert.Single(Queued<BatchSourceIdentificationTask>());
        await Monitor.StopAsync(Nas);
    }

    [Fact]
    public async Task WatchFolderAddedBackWhileItIsBeingStopped_IsWatchedAgain()
    {
        // 移除之后要等里面收到的改名处理完才停下来。用户这时又加了回来，加入的一方看到原来的还在，不会再开始一次
        Directory.CreateDirectory(Path.GetDirectoryName(Root.GetRequiredService<ConfigStore>().ConfigPath)!);
        var watch = Root.GetRequiredService<WatchFolderService>();
        async Task AddBackAsync()
        {
            await watch.AddAsync(Nas);
            await Use<FilesService>().RunAsync(s => s.IdentifyBatchMedia(Nas));
        }
        await AddBackAsync();
        var before = Monitor.GetStatus(Nas)!.TaskId;
        var renamed = Path.Combine(Nas, "改过名.mp3");
        _storage.Hang(renamed);
        File.Move(Path.Combine(Nas, "别的作品.mp3"), renamed);
        await UntilAsync(() => _storage.Waiting > 0);
        var removing = watch.RemoveAsync(Nas);
        await UntilAsync(() => !watch.Contains(Nas));
        await AddBackAsync();
        Assert.False(removing.IsCompleted);
        Assert.Equal(before, Monitor.GetStatus(Nas)!.TaskId);
        await removing.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.NotEqual(before, Monitor.GetStatus(Nas)?.TaskId ?? before);
        _storage.Recover();
        await Monitor.StopAsync(Nas);
    }

    [Fact]
    public async Task EmptyMountPointBeingWatched_StillCountsAsAnOutage()
    {
        // 网络盘卸载之后，监视的是空的挂载点。文件夹一直是同一个，但是里面从来没有过东西，不能说作品找不到了。
        var album = await AddAsync("专辑", "01.mp3");
        await Use<SourceService>().RunAsync(s => s.AddMediaSourceAsync(new MediaSource(album) { SiteFailures = [new SiteFailure("Test", SiteProblem.Timeout)] }));
        await ScanAtStartUpAsync();
        var tasks = Queued<SingleSourceIdentificationTask>();
        Assert.Equal(2, tasks.Length);
        Directory.Move(Nas, Nas + "-detached");
        Directory.CreateDirectory(Nas);
        await WatchedAgainAsync();

        foreach (var task in tasks) await Tasks.ExecuteTaskAsync(task.TaskId, null);
        Assert.All(tasks, task => Assert.Equal(1, Metadata.GetRetryCount(task.TaskId))); // 等恢复了再试
        var retry = await Root.GetRequiredService<PendingBatchService>().QueueAsync(await SourcesAsync());
        Assert.All(retry.Items, item => Assert.Equal("没有加入队列：这个位置暂时读不到。", item.Message));

        Directory.Delete(Nas);
        Directory.Move(Nas + "-detached", Nas);
        foreach (var task in tasks) await Tasks.ExecuteTaskAsync(task.TaskId, null);
        Assert.Empty(Metadata.GetActiveTaskIds().Intersect(tasks.Select(task => task.TaskId)));
        await Monitor.StopAsync(Nas);
    }

    [Fact]
    public async Task CatchingUpAfterAnOutage_TakesOnlyWorksThatAreNotQueuedYet()
    {
        await AddAsync("按年份整理", Path.Combine("2024", "某张专辑", "01.mp3"));
        await AddAsync("@eaDir", Path.Combine("别的作品.mp3", "SYNOAUDIO_01APIC_03.jpg"));
        await ScanAtStartUpAsync();
        for (var i = 1; i <= 2; i++) // 排队的还没有轮到，又断开了两次
        {
            Directory.Move(Nas, Nas + "-detached");
            await UntilAsync(() => Monitor.GetStatus(Nas)!.IsRecovering);
            await File.WriteAllTextAsync(Path.Combine(Nas + "-detached", $"断开期间放进去的 {i}.mp3"), "test");
            Directory.Move(Nas + "-detached", Nas);
            await UntilAsync(() => QueuedNames().Contains($"识别: 断开期间放进去的 {i}.mp3"));
        }
        await Task.Delay(1000);
        Assert.Equal(["识别: 别的作品.mp3", "识别: 断开期间放进去的 1.mp3", "识别: 断开期间放进去的 2.mp3"], QueuedNames());
        await Monitor.StopAsync(Nas);
    }

    [Theory]
    [InlineData("added")] // 用户刚加进监视列表
    [InlineData("startup")] // 启动时接着监视
    [InlineData("outage")] // 监视期间断开过，这些是断开的时候放进去的
    [InlineData("outage, empty before")] // 收件文件夹平时是空的
    [InlineData("late mount")] // 监视的一直是空的挂载点，后来才接上存储
    public async Task WorksWithMediaOnlyInSubfolders_AreTakenWhenTheyAreNew(string when)
    {
        // 分成几张碟、几季的作品，媒体文件都在下一层。早就在那里的，多半是按年份、社团整理的架子，扫描和补扫都不收
        async Task PutAsync(string folder)
        {
            foreach (var file in new[] { "专辑/01.mp3", "两碟专辑/Disc 1/01.mp3", "@eaDir/别的作品.mp3/SYNOAUDIO_01APIC_03.jpg", "#recycle/删掉的.mp3" })
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(folder, file))!);
                await File.WriteAllTextAsync(Path.Combine(folder, file), "test");
            }
        }
        var isOutage = when.StartsWith("outage");
        if (when is "outage, empty before" or "late mount") File.Delete(Path.Combine(Nas, "别的作品.mp3"));
        if (when == "outage") await AddAsync("按年份整理", Path.Combine("2024", "某张专辑", "01.mp3"));
        if (when is "added" or "startup") await PutAsync(Nas);
        if (when == "added")
        {
            Directory.CreateDirectory(Path.Combine(Nas, "正在拷的专辑")); // 文件夹已经建好，音轨还没有拷过来
            await Use<FilesService>().RunAsync(s => s.IdentifyBatchMedia(Nas));
        }
        else if (when == "startup") await StartUpAsync();
        else Assert.True(await Monitor.StartAsync(Nas, "watch", new IdentificationOptions()));
        foreach (var scan in Queued<BatchSourceIdentificationTask>()) await Tasks.ExecuteParentTaskAsync(scan.TaskId, null);
        if (when == "added") await AddAsync("正在拷的专辑", "01.mp3");
        if (isOutage || when == "late mount")
        {
            Directory.Move(Nas, Nas + "-detached");
            await UntilAsync(() => Monitor.GetStatus(Nas)!.IsRecovering);
            if (isOutage) Directory.Move(Nas + "-detached", Nas + "-tidied");
            await PutAsync(Nas + "-tidied");
            Directory.Move(Nas + "-tidied", Nas);
        }
        await UntilAsync(() => QueuedNames().Contains("识别: 专辑"));
        var isNew = isOutage || when == "added";
        if (isNew) await UntilAsync(() => QueuedNames().Contains("识别: 两碟专辑"));
        await Task.Delay(isNew ? TimeSpan.FromSeconds(1) : Settled); // 早就在那里的，也要等写入完成
        string[] expected = ["识别: 专辑", .. isNew ? ["识别: 两碟专辑"] : Array.Empty<string>(), .. when == "added" ? ["识别: 正在拷的专辑"] : Array.Empty<string>(),
            .. File.Exists(Path.Combine(Nas, "别的作品.mp3")) ? ["识别: 别的作品.mp3"] : Array.Empty<string>()];
        Assert.Equal(expected.Order(), QueuedNames());
        await Monitor.StopAsync(Nas);
    }

    [Theory]
    [InlineData("linux:1:2:a:b", "linux:9:2:a:b", "甲 乙", "丙", true)] // 标识一样，里面全换过也是它
    [InlineData(null, null, "甲", "甲 乙 丙", true)] // NFS 不提供标识，断开期间放进来的比原来的多
    [InlineData(null, null, "", "甲", true)] // 收件文件夹平时是空的
    [InlineData("linux:1:2:a:b", "linux:1:2:c:d", "甲 乙 丙", "甲 乙 丁 戊 己 庚", true)] // 往 Samba 的文件夹里放东西，创建时间会变
    [InlineData("linux:1:2:a:b", "linux:1:3:a:b", "甲", "甲 乙 丙", true)] // 网络盘没有固定的编号
    [InlineData(null, null, "甲 乙", "甲 丙 丁", false)]
    [InlineData("linux:1:2:a:b", "linux:3:4:c:d", "甲 乙 丙", "甲 乙 丙 丁", true)] // 整个库拷到了新硬盘上
    [InlineData("linux:1:2:a:b", "linux:3:4:c:d", "甲", "甲 乙 丙", false)] // 上次是没有接上存储的挂载点，里面有一个重名的
    [InlineData("linux:1:2:a:b", null, "甲", "甲 乙 丙", false)]
    [InlineData("linux:1:2:a:b", "linux:3:4:c:d", "", "甲", false)] // 挂载点是空的
    [InlineData("win:1:2:a", "win:1:2:a", "甲 乙 丙", "甲 乙 丁", true, false)] // exFAT 上移走过，标识一样也可能是新建的另一个，里面大部分还在才是它
    [InlineData("win:1:2:a", "win:1:2:a", "甲 乙 丙", "丁 戊", false, false)]
    [InlineData("win:1:2:a", "win:1:2:a", "", "甲", true, false)]
    public void ReattachedFolder_IsRecognizedByItsContents(string? before, string? now, string seen, string entries, bool same, bool isProof = true) =>
        Assert.Equal(same, FolderMonitor.IsSameFolder(before, seen.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(), now, entries.Split(' ').ToHashSet(), isProof));

    [Theory]
    [InlineData(true, false)] // 刚加进监视列表，还没有重新启动过。整个文件夹换到了新硬盘上
    [InlineData(false, false)] // 不提供标识的网络盘，断开期间放进来的比原来的多
    [InlineData(false, true)] // 启动时存储没有答复，恢复之后才扫描，只扫描一次
    public async Task AlbumsAddedWhileTheFolderWasAway_AreTakenWithoutTheSameIdentity(bool newDisk, bool isSilentAtFirst)
    {
        // 媒体文件都在下一层的专辑，认不出是新放进来的就不会识别，重新扫描、重新启动也补不回来
        if (newDisk)
        {
            for (var i = 1; i <= 3; i++) await AddAsync($"单碟 {i}", "01.mp3");
            await AddAsync("原来的两碟专辑", Path.Combine("Disc 1", "01.mp3"));
            await Use<FilesService>().RunAsync(s => s.IdentifyBatchMedia(Nas));
        }
        else
        {
            _storage.Alter = (_, found) => found with { Identity = null };
            if (isSilentAtFirst) _storage.Hang(Nas);
            await StartUpAsync();
            Assert.False(isSilentAtFirst && Queued<BatchSourceIdentificationTask>().Length > 0);
            _storage.Recover();
        }
        await ScanAsync();
        if (newDisk) await UntilAsync(() => QueuedNames().Contains("识别: 原来的两碟专辑"));
        while (Queued<SingleSourceIdentificationTask>() is [var next, ..]) await Tasks.ExecuteTaskAsync(next.TaskId, null);

        var (away, other) = (Nas + "-away", Directory.CreateDirectory(Nas + "-other").FullName); // 新建的文件夹，标识不同
        Directory.Move(Nas, away);
        await UntilAsync(() => Monitor.GetStatus(Nas)!.IsRecovering);
        foreach (var entry in Directory.GetFileSystemEntries(away)) Directory.Move(entry, Path.Combine(other, Path.GetFileName(entry)));
        string[] added = newDisk ? ["新的两碟专辑"] : ["新的两碟专辑", "又一张两碟专辑"];
        foreach (var name in added)
            await File.WriteAllTextAsync(Path.Combine(Directory.CreateDirectory(Path.Combine(other, name, "Disc 1")).FullName, "01.mp3"), "test");
        Directory.Move(other, Nas);
        await UntilAsync(() => QueuedNames().SequenceEqual(added.Select(name => $"识别: {name}").Order()));
        await Monitor.StopAsync(Nas);
    }

    [Fact]
    public async Task RegisteredWorkThatFailedDuringTheOutage_IsTriedAgainWhateverItLooksLike()
    {
        // 用户单独加进来的两碟专辑，识别时存储断开，说明里写着恢复之后自己再试。扫描的规则不收它，补扫时也不能漏掉
        var album = await AddAsync("两碟专辑", Path.Combine("Disc 1", "01.mp3"));
        Website.RespondAsync = (query, _) => Task.FromResult<WorkMetadata?>(AudioWork(query.Name));
        await ScanAtStartUpAsync();
        foreach (var other in Queued<SingleSourceIdentificationTask>()) await Tasks.ExecuteTaskAsync(other.TaskId, null);
        var task = await Use<FilesService>().RunAsync(s => s.IdentifySingleMedia(album, new IdentificationOptions()));
        _storage.Hang(Nas);
        for (var i = 0; i < 2; i++) await Tasks.ExecuteTaskAsync(task, null); // 重试也用完了
        Assert.Equal(SiteProblem.Storage, Assert.Single((await SourcesAsync()).Single(s => s.FullPath == album).SiteFailures!).Problem);
        await UntilAsync(() => Monitor.GetStatus(Nas)!.IsRecovering);
        _storage.Recover();
        await UntilAsync(() => QueuedNames().SequenceEqual(["识别: 两碟专辑"]));
        await Monitor.StopAsync(Nas);
    }

    [Fact]
    public async Task UnexpectedErrorWhileWatching_StartsOver()
    {
        Assert.True(await Monitor.StartAsync(Nas, "watch", null));
        var failed = 0;
        _storage.Failing = path => path == Nas && Interlocked.Exchange(ref failed, 1) == 0 ? new InvalidOperationException("没有想到的错误") : null;
        await WatchedAgainAsync();
        await File.WriteAllTextAsync(Path.Combine(Nas, "后来放进去的.mp3"), "test");
        await UntilAsync(() => QueuedNames().Contains("识别: 后来放进去的.mp3"));
        await Monitor.StopAsync(Nas);
    }

    [Theory]
    [InlineData(true)] // 文件特别多，或者网络盘很慢，但是一直在往下列
    [InlineData(false)]
    public async Task ListingThatTakesLong_IsOnlySilentWithoutProgress(bool progress)
    {
        var storage = new StorageProbe { ListLimit = TimeSpan.FromSeconds(2) };
        static IEnumerable<int> Slowly()
        {
            for (var i = 0; i < 12; i++)
            {
                Thread.Sleep(250);
                yield return i;
            }
        }
        Assert.Equal(progress, (await storage.ListAsync(Nas, () => (progress ? StorageProbe.Reporting(Slowly()) : Slowly()).Count())).Answered);
    }

    [Fact]
    public async Task ManyWorksBeingCopiedWhenTheStorageHangs_DoNotOccupyTheThreadPool()
    {
        for (var i = 0; i < 60; i++) await AddAsync($"作品{i:00}", "01.mp3");
        Assert.True(await Monitor.StartAsync(Nas, "watch", null));
        await Monitor.ReconcileAsync(Nas); // 每个都在等写入完成
        await Task.Delay(1000);
        _storage.Hang(Nas);
        await UntilAsync(() => _storage.Waiting > 0);
        await Task.Delay(1000);
        Assert.InRange(_storage.Waiting, 1, 20); // 等写完的和看像不像作品的，各最多同时看 8 个，另外还有监视自己的
        await Monitor.StopAsync(Nas).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task StuckCallsLeftByAForcedRemount_DoNotHideTheRecoveryForLong()
    {
        var storage = new HungStorage { Limit = TimeSpan.FromMilliseconds(50), RetryAfter = TimeSpan.FromMilliseconds(200), MaxRetryAfter = TimeSpan.FromMilliseconds(400) };
        storage.Hang(Nas);
        try
        {
            for (var i = 0; i < 80; i++) // 断开得足够久，一直加倍的话要等好几秒
            {
                Assert.False((await storage.ReadAsync(Nas, () => 1)).Answered);
                await Task.Delay(50);
            }
            storage.Remount();
            var since = Stopwatch.GetTimestamp();
            while (!(await storage.ReadAsync(Nas, () => 1)).Answered) // 机器忙的时候，正好轮到的那一次在 50 毫秒里可能答不上来，要等下一次
            {
                Assert.True(Stopwatch.GetElapsedTime(since) < TimeSpan.FromSeconds(2.5), "恢复了两秒多，还当作没有答复");
                await Task.Delay(50);
            }
        }
        finally { storage.Recover(); }
    }
}
