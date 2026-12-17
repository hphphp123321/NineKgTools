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
            new IdentificationOptions { AutoAddToDatabase = autoAdd, Strategy = strategy }, maxDepth: 0,
            startMonitoringAfterCompletion: false);

    [Theory]
    [InlineData(true, IdentificationStrategy.Auto)]
    [InlineData(false, IdentificationStrategy.Auto)]
    [InlineData(true, IdentificationStrategy.ForceRefresh)]
    public async Task Rescan_KeepsPendingSnapshotUntilExplicitConfirmation(bool autoAdd, IdentificationStrategy strategy)
    {
        var album = Audio("pending.mp3", "Reviewed title");
        await Root.GetRequiredService<ScopedOperation<FilesService>>()
            .RunAsync(s => s.SaveIdentifiedButPendingAsync(album));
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
    public async Task WatcherAndFolderScan_OverlappingLookup_UseOneResult(bool autoAdd)
    {
        Root.GetRequiredService<Config>().Tasks.RetryCount = 0;
        var lookup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Website.RespondAsync = async (source, token) =>
        {
            lookup.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(45), token);
            return new AudioMedia { Title = "Single lookup", Source = source, Category = StaticCategories.OtherAudio };
        };
        using var general = Server("default");
        using var workers = Server("identification", 2);
        Assert.True(Monitor.StartMonitoring(Folder, "watch", new IdentificationOptions { AutoAddToDatabase = autoAdd }));
        try
        {
            Source("overlap.mp3");
            var scan = Scan(autoAdd);
            await Tasks.SubmitParentTaskAsync(scan);
            await lookup.Task.WaitAsync(TimeSpan.FromSeconds(30));
            // 让真实创建事件通过稳定性轮询，在站点仍未返回时送入同一队列。
            await UntilAsync(() => Monitor.GetMonitoringStats(Folder)?.ProcessedCount == 1);
            await UntilAsync(() => Progress.GetAllProgress().Count(p =>
                p.TaskType == TaskType.SingleSourceIdentification && p.Status == TaskExecutionStatus.Running) == 2);
            release.TrySetResult();
            await UntilAsync(() => Tasks.GetExecutionHistory().Count() == 3);
            Assert.Equal(1, Website.Calls);
            Assert.All(Tasks.GetExecutionHistory(), row => Assert.True(row.Success));
            Assert.Equal(1, await Database.RunAsync(db => db.MediaSources.CountAsync()));
            Assert.Equal(autoAdd ? 1 : 0, await Database.RunAsync(db => db.Medias.CountAsync()));
            Assert.Equal(autoAdd ? 0 : 1, await Database.RunAsync(db => db.PendingIdentifications.CountAsync()));
        }
        finally
        {
            release.TrySetResult();
            await Monitor.StopMonitoring(Folder);
        }
    }

    [Fact]
    public async Task StoppingDuringReconciliation_DrainsOldCallbacksAndAllowsRestartUntilShutdown()
    {
        Source("restart.mp3");
        var alias = Folder + Path.DirectorySeparatorChar;
        Assert.True(Monitor.StartMonitoring(alias, "old", null));
        Assert.False(Monitor.StartMonitoring(Folder, "duplicate", null));
        await Monitor.ReconcileAsync(Folder);
        Assert.True(await Monitor.StopMonitoring(Folder).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Empty(Metadata.GetActiveTaskIds());
        Assert.Equal(TaskExecutionStatus.Succeeded, Progress.GetProgress("old")!.Status);

        Assert.True(Monitor.StartMonitoring(Folder, "new", null));
        await Monitor.ReconcileAsync(alias);
        await UntilAsync(() => Monitor.GetMonitoringStats(alias)?.ProcessedCount == 1);
        Assert.Single(Metadata.GetActiveTaskIds());
        Assert.Equal(TaskExecutionStatus.Succeeded, Progress.GetProgress("old")!.Status);

        Source("late.mp3");
        await Monitor.ReconcileAsync(alias);
        await Monitor.DisposeAsync();
        Assert.Empty(Monitor.GetMonitoringFolders());
        Assert.False(Monitor.StartMonitoring(Folder, "after shutdown", null));
        Assert.Single(Metadata.GetActiveTaskIds());
    }

    [Fact]
    public async Task CancelledWaiter_DoesNotReleaseAnotherScansLookup()
    {
        Source("cancel.mp3");
        var lookup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Website.RespondAsync = async (source, token) =>
        {
            lookup.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
            return new AudioMedia { Title = "Original", Source = source, Category = StaticCategories.OtherAudio };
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
