using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media.Audio;
using NineKgTools.Core.Models.Tasks;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Tasks.IdentificationTasks;

namespace NineKgTools.Tests.IntegrationTests.Library;

public partial class BatchSchedulingTests
{
    private ScopedOperation<MediaDbContext> Database => Root.GetRequiredService<ScopedOperation<MediaDbContext>>();
    private MonitorService Monitor => Root.GetRequiredService<MonitorService>();

    private BatchSourceIdentificationTask Scan(bool autoAdd, IdentificationStrategy strategy = IdentificationStrategy.Auto) =>
        new(Root.GetRequiredService<IServiceScopeFactory>(), Folder,
            new IdentificationOptions { AutoAddToDatabase = autoAdd, Strategy = strategy }, maxDepth: 0);

    [Theory]
    [InlineData(true, IdentificationStrategy.Auto)]
    [InlineData(false, IdentificationStrategy.Auto)]
    [InlineData(true, IdentificationStrategy.ForceRefresh)]
    public async Task Rescan_KeepsPendingSnapshotUntilExplicitConfirmation(bool autoAdd, IdentificationStrategy strategy)
    {
        var album = Audio("pending.mp3", "Reviewed title");
        await Root.GetRequiredService<ScopedOperation<FilesService>>()
            .RunAsync(s => s.SavePendingAsync(new MediaDraft(album)));
        var before = await Database.RunAsync(db => db.PendingIdentifications.SingleAsync());
        var pending = await Root.GetRequiredService<ScopedOperation<PendingIdentificationService>>()
            .RunAsync(s => s.LoadDraftAsync(before.MediaSourceId));
        var child = Assert.Single(await Scan(autoAdd, strategy).CreateChildTasksAsync());
        var result = await Tasks.ExecuteTaskImmediatelyAsync(child);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal("Pending", result.ResultData!["outcome"]);
        Assert.Equal("Reviewed title", result.ResultData["title"]);
        Assert.Equal(0, Website.Calls);
        var after = await Database.RunAsync(db => db.PendingIdentifications.SingleAsync());
        Assert.Equal(before.Id, after.Id);
        Assert.Equal(before.IdentifiedAt, after.IdentifiedAt);
        Assert.Equal(before.MediaBaseJson, after.MediaBaseJson);
        Assert.False(await Database.RunAsync(db => db.Medias.AnyAsync()));
        var id = await Root.GetRequiredService<ScopedOperation<FilesService>>()
            .RunAsync(s => s.CommitAsync(pending!));
        Assert.Equal("Reviewed title", (await Root.GetRequiredService<ScopedOperation<MediaService>>()
            .LoadEditAsync(id))!.Draft.Title);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WatcherAndFolderScan_OverlappingLookup_UseOneResult(bool autoAdd) => await IdentifyFromBothSidesAsync(autoAdd);

    /// <summary>上面那一条里，识别没有请求站点就结束了的，马上说是怎么结束的：不会一直写下去、等下去，监视也停了。</summary>
    [Fact]
    public async Task OverlappingLookup_ThatNeverReachesTheSite_FailsAtOnceAndCleansUp()
    {
        await SaveAsync(Audio("overlap.mp3", "已经入库的，不用再问站点"));
        var error = await Assert.ThrowsAnyAsync<Xunit.Sdk.XunitException>(() => IdentifyFromBothSidesAsync(autoAdd: true)).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Contains("没有请求站点，识别就结束了", error.Message);
        Assert.Contains(nameof(TaskExecutionStatus.Succeeded), error.Message);
        Assert.Null(Monitor.GetStatus(Folder));
        Assert.Equal(0, Website.Calls);
        var written = Source("overlap.mp3").Content!.Size;
        await Task.Delay(500);
        Assert.Equal(written, Source("overlap.mp3").Content!.Size);
    }

    /// <summary>识别没有结束，也一直没有请求站点的，到了期限就不等了。</summary>
    [Fact]
    public async Task SiteThatIsNeverAsked_IsWaitedForUntilTheLimit()
    {
        var error = await Assert.ThrowsAnyAsync<Xunit.Sdk.XunitException>(() => new SlowSite(TimeSpan.FromSeconds(1), () => null).UntilAskedAsync()).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains("站点还没有收到请求", error.Message);
    }

    private async Task IdentifyFromBothSidesAsync(bool autoAdd)
    {
        using var log = new TestLog(Folder, output);
        Root.GetRequiredService<Config>().Tasks.RetryCount = 0;
        var site = HoldSite(query => AudioWork("Single lookup", query.ExternalId));
        using var general = Server("default");
        using var workers = Server("identification", 2);
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions { AutoAddToDatabase = autoAdd }));
        try
        {
            var path = Source("overlap.mp3").FullPath;
            var scan = Scan(autoAdd);
            await Tasks.SubmitParentTaskAsync(scan);
            // 扫描识别它的时候还没有写完
            await site.UntilAskedAsync(() => File.AppendAllText(path, "写"));
            File.AppendAllText(path, "，写完了");
            // 让真实创建事件通过稳定性轮询，在站点仍未返回时送入同一队列。
            await UntilAsync(() => Monitor.GetStatus(Folder)?.ProcessedCount == 1);
            await UntilAsync(() => Progress.GetAllProgress().Count(p =>
                p.TaskType == TaskType.SingleSourceIdentification && p.Status == TaskExecutionStatus.Running) == 2);
            site.Answer();
            await UntilAsync(() => Tasks.GetExecutionHistory().Count() == 3);
            Assert.Equal(1, Website.Calls);
            Assert.All(Tasks.GetExecutionHistory(), row => Assert.True(row.Success));
            Assert.Equal(1, await Database.RunAsync(db => db.MediaSources.CountAsync()));
            Assert.Equal(autoAdd ? 1 : 0, await Database.RunAsync(db => db.Medias.CountAsync()));
            Assert.Equal(autoAdd ? 0 : 1, await Database.RunAsync(db => db.PendingIdentifications.CountAsync()));
        }
        finally
        {
            site.Answer();
            await Monitor.StopAsync(Folder);
        }
    }

    [Fact]
    public async Task ReplacedWatchRoot_RecoversMissedFilesAndKeepsListening()
    {
        var existing = Audio("saved.mp3", "Saved", favorite: true);
        await SaveAsync(existing);
        var before = WatchRoot.Read(Folder);
        Assert.NotNull(before);
        Assert.True(await Monitor.StartAsync(Folder, "replace-root", null));
        Directory.Move(Folder, Folder + "-detached");
        Directory.CreateDirectory(Folder);
        Source("saved.mp3");
        Source("during.mp3");
        Assert.NotEqual(before, WatchRoot.Read(Folder));

        // 快速替换时，下一次检查路径已存在，原监听器可能仍然指向已移走的目录。
        try
        {
            await UntilAsync(() => Monitor.GetStatus(Folder)?.ProcessedCount >= 1, 22);
        }
        catch (OperationCanceledException)
        {
            Assert.Fail($"替换目录后未收到补扫任务。状态 {Monitor.GetStatus(Folder)}");
        }
        Assert.Equal(1, Monitor.GetStatus(Folder)!.ProcessedCount);
        Assert.False(Monitor.GetStatus(Folder)!.IsRecovering);
        Source("after.mp3");
        await UntilAsync(() => Monitor.GetStatus(Folder)?.ProcessedCount == 2, 16);
        Assert.True(await Monitor.StopAsync(Folder));
        Assert.Equal(2, Metadata.GetActiveTaskIds().Count());
        Assert.Equal(existing.Id, await Database.RunAsync(db => db.MediaFavorites.Select(f => f.MediaBaseId).SingleAsync()));
    }

    [Fact]
    public async Task MissingRoot_RetriesWithoutEventsAndStopCancelsRecovery()
    {
        Assert.True(await Monitor.StartAsync(Folder, "detach", null));
        Directory.Move(Folder, Folder + "-detached");
        await UntilAsync(() => Monitor.GetStatus(Folder)?.IsRecovering == true, 12);
        // 让首次重试在路径仍不可用时失败。多次补扫和重试共用一个监控周期。
        await Task.Delay(1500);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Monitor.ReconcileAsync(Folder)));
        Assert.True(Monitor.GetStatus(Folder)!.IsRecovering);
        Assert.True(await Monitor.StopAsync(Folder).WaitAsync(TimeSpan.FromSeconds(3)));
        Directory.CreateDirectory(Folder);
        Assert.True(await Monitor.StartAsync(Folder, "reconnected", null));
        Assert.Equal("reconnected", Assert.Single(Monitor.GetStatuses()).TaskId);
        Assert.False(Monitor.GetStatus(Folder)!.IsRecovering);
        Assert.Empty(Metadata.GetActiveTaskIds());
    }

    [Fact]
    public async Task StoppingDuringReconciliation_DrainsOldCallbacksAndAllowsRestartUntilShutdown()
    {
        Source("restart.mp3");
        var alias = Folder + Path.DirectorySeparatorChar;
        Assert.True(await Monitor.StartAsync(alias, "old", null));
        Assert.False(await Monitor.StartAsync(Folder, "duplicate", null));
        await Monitor.ReconcileAsync(Folder);
        Assert.True(await Monitor.StopAsync(Folder).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Empty(Metadata.GetActiveTaskIds());
        Assert.Equal(TaskExecutionStatus.Succeeded, Progress.GetProgress("old")!.Status);

        Assert.True(await Monitor.StartAsync(Folder, "new", null));
        Assert.False(await Tasks.CancelByIdAsync("old"));
        Assert.Equal("new", Monitor.GetStatus(Folder)!.TaskId);
        await Monitor.ReconcileAsync(alias);
        await UntilAsync(() => Monitor.GetStatus(alias)?.ProcessedCount == 1);
        Assert.Single(Metadata.GetActiveTaskIds());
        Assert.Equal(TaskExecutionStatus.Succeeded, Progress.GetProgress("old")!.Status);

        Source("late.mp3");
        await Monitor.ReconcileAsync(alias);
        await Monitor.DisposeAsync();
        Assert.Empty(Monitor.GetStatuses());
        Assert.False(await Monitor.StartAsync(Folder, "after shutdown", null));
        Assert.Single(Metadata.GetActiveTaskIds());
    }

    [Fact]
    public async Task CancelledWaiter_DoesNotReleaseAnotherScansLookup()
    {
        Source("cancel.mp3");
        var lookup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Website.RespondAsync = async (query, token) =>
        {
            lookup.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
            return AudioWork("Original", query.ExternalId);
        };

        async Task<TaskResult> RunScan(CancellationToken ct = default) =>
            await Tasks.ExecuteTaskImmediatelyAsync(Assert.Single(await Scan(false).CreateChildTasksAsync()), ct);
        var owner = RunScan();
        try
        {
            await lookup.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var stop = new CancellationTokenSource();
            var waiter = RunScan(stop.Token);
            await UntilAsync(() => Progress.GetAllProgress().Count(p => p.Status == TaskExecutionStatus.Running) == 2, 5);
            stop.Cancel();
            Assert.Equal(TaskExecutionStatus.Cancelled, (await waiter.WaitAsync(TimeSpan.FromSeconds(5))).Status);
            var third = RunScan();
            await UntilAsync(() => Progress.GetAllProgress().Count(p => p.Status == TaskExecutionStatus.Running) == 2, 5);
            Assert.Equal(1, Website.Calls);
            release.TrySetResult();
            Assert.True((await owner).Success);
            Assert.True((await third).Success);
            Assert.Equal(1, Website.Calls);
            Assert.Equal(1, await Database.RunAsync(db => db.PendingIdentifications.CountAsync()));
        }
        finally { release.TrySetResult(); }
    }
}
