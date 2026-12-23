using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using NineKgTools.Core.Hosting;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Tasks.Base;
using NineKgTools.Core.Services.Tasks.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.Models.Tasks;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Progress;
using NineKgTools.Core.Services.Tasks;
using NineKgTools.Core.Services.Tasks.IdentificationTasks;

namespace NineKgTools.Tests.IntegrationTests.Library;

public partial class BatchSchedulingTests : LibraryFixture
{
    private UnifiedTaskService Tasks => Root.GetRequiredService<UnifiedTaskService>();
    private TaskProgressService Progress => Root.GetRequiredService<TaskProgressService>();
    private TaskMetadataStore Metadata => Root.GetRequiredService<TaskMetadataStore>();
    private BatchSourceIdentificationTask Batch(bool monitor = false) =>
        new(Root.GetRequiredService<IServiceScopeFactory>(), Folder, maxDepth: 0,
            startMonitoringAfterCompletion: monitor);

    private sealed class Activator(IServiceProvider provider) : JobActivator
    {
        public override JobActivatorScope BeginScope(JobActivatorContext context) => new Scope(provider);
        private sealed class Scope(IServiceProvider provider) : JobActivatorScope
        {
            public override object Resolve(Type type) => provider.GetRequiredService(type);
        }
    }

    private BackgroundJobServer Server(string queue, int workers = 1)
    {
        var options = new BackgroundJobServerOptions
        {
            Activator = new Activator(Root),
            SchedulePollingInterval = TimeSpan.FromMilliseconds(100),
            ShutdownTimeout = TimeSpan.FromSeconds(3)
        };
        var host = $"test-{Guid.NewGuid():N}";
        if (queue == "identification")
            TaskWorkers.ConfigureIdentification(options, host, new TaskConfig { MaxConcurrentIdentificationTasks = workers });
        else
        {
            TaskWorkers.ConfigureGeneral(options, host);
            options.WorkerCount = workers;
        }
        return new BackgroundJobServer(options, Storage);
    }

    private class Work(Func<CancellationToken, Task>? body = null) : ScheduledTaskBase
    {
        public override TaskType TaskType => TaskType.SingleSourceIdentification;
        public override string TaskName => "Test item";
        protected override async Task<TaskResult> RunAsync(CancellationToken cancellationToken)
        {
            if (body != null) await body(cancellationToken);
            return TaskResult.CreateSuccess(TaskId, TaskName, processedItems: 1);
        }
    }

    private sealed class Group(params IExecutableTask[] children) : Work, IParentTask
    {
        public override TaskType TaskType => TaskType.BatchSourceIdentification;
        public int Finalizations { get; private set; }
        public List<TaskResult> Results { get; private set; } = [];
        public Task<List<IExecutableTask>> CreateChildTasksAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(children.ToList());

        public Task OnAllChildTasksCompletedAsync(List<TaskResult> results)
        {
            Finalizations++;
            Results = results;
            return Task.CompletedTask;
        }
    }

    private static async Task UntilAsync(Func<bool> condition, int seconds = 45)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        while (!condition()) await Task.Delay(25, timeout.Token);
    }

    [Fact]
    public async Task OneWorker_ParentReleasesWorkerBeforeChildStarts()
    {
        Source("one.mp3");
        Root.GetRequiredService<Config>().Tasks.RetryCount = 1;
        Website.Definition.SetEnabled(Root.GetRequiredService<Config>().Website, false);
        var batch = Batch();
        Assert.False(typeof(IExecutableTask).IsAssignableFrom(batch.GetType()));
        var job = await Tasks.SubmitParentTaskAsync(batch);
        var monitor = Storage.GetMonitoringApi();
        Assert.Contains(job, monitor.EnqueuedJobs("default", 0, 10).Select(j => j.Key));
        using var general = Server("default");
        using var connection = Storage.GetConnection();
        await UntilAsync(() => connection.GetJobData(job)?.State == "Succeeded");
        Assert.Equal(TaskExecutionStatus.Running, Progress.GetProgress(batch.TaskId)!.Status);
        Assert.True(Metadata.TaskExists(batch.TaskId));
        Assert.Equal(0, Tasks.GetQueueStatus()["default"].ProcessingCount);
        Assert.Equal(1, Tasks.GetQueueStatus()["identification"].PendingCount);
        var childId = Assert.Single(Metadata.GetActiveTaskIds(), id => id != batch.TaskId);
        Assert.Contains(Metadata.GetJobIdByTaskId(childId), monitor.EnqueuedJobs("identification", 0, 10).Select(j => j.Key));
        using var identification = Server("identification");
        await UntilAsync(() => !Metadata.TaskExists(batch.TaskId));
        Assert.Equal(TaskExecutionStatus.Failed, Progress.GetProgress(batch.TaskId)!.Status);
        Assert.Equal(1, Progress.GetProgress(batch.TaskId)!.FailedItems);
        Assert.Equal(0, Progress.GetProgress(childId)!.CurrentRetry);
        Assert.False(Tasks.GetExecutionHistory().Single(h => h.TaskId == batch.TaskId).Success);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Retry_StaysInIdentificationQueueAndPublishesOnlyFinalOutcome(bool recover)
    {
        Root.GetRequiredService<Config>().Tasks.RetryCount = 1;
        var attempts = 0;
        var child = new Work(_ =>
        {
            if (Interlocked.Increment(ref attempts) == 1 || !recover) throw new TimeoutException("temporary");
            return Task.CompletedTask;
        });
        var batch = new Group(child);
        using var general = Server("default");
        await Tasks.SubmitParentTaskAsync(batch);
        await UntilAsync(() => Metadata.GetJobIdByTaskId(child.TaskId) != null);
        var original = Metadata.GetJobIdByTaskId(child.TaskId)!;
        using var worker = Server("identification");
        await UntilAsync(() => Metadata.GetRetryCount(child.TaskId) == 1);
        var retry = Metadata.GetJobIdByTaskId(child.TaskId)!;
        Assert.NotEqual(original, retry);
        Assert.Null(Metadata.GetTaskIdByJobId(original));
        Assert.Equal(TaskExecutionStatus.Retrying, Progress.GetProgress(child.TaskId)!.Status);
        Assert.False(Metadata.WaitForCompletionAsync(batch.TaskId, TimeSpan.FromMinutes(1)).IsCompleted);
        Assert.Equal(TaskExecutionStatus.Running, Progress.GetProgress(batch.TaskId)!.Status);
        Assert.Empty(Tasks.GetExecutionHistory());
        Assert.Equal(0, batch.Finalizations);

        await UntilAsync(() => !Metadata.TaskExists(batch.TaskId));
        var history = Storage.GetMonitoringApi().JobDetails(retry).History;
        Assert.Contains(history, state => state.StateName == "Enqueued" && state.Data["Queue"] == "identification");
        Assert.Equal(2, attempts);
        Assert.Equal(1, batch.Finalizations);
        Assert.Equal(recover, Assert.Single(batch.Results).Success);
        var expected = recover ? TaskExecutionStatus.Succeeded : TaskExecutionStatus.Failed;
        Assert.Equal(expected, Progress.GetProgress(batch.TaskId)!.Status);
        Assert.Equal(2, Tasks.GetExecutionHistory().Count());
        Assert.All(Tasks.GetExecutionHistory(), h => Assert.Equal(expected, h.Status));
        Assert.Null(Metadata.GetTaskIdByJobId(retry));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ConcurrentBatchesAndImmediateWork_RespectSharedLimit(int limit)
    {
        Root.GetRequiredService<Config>().Tasks.MaxConcurrentIdentificationTasks = limit;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int active = 0, peak = 0, total = 0;
        async Task Body(CancellationToken token)
        {
            var now = Interlocked.Increment(ref active);
            Interlocked.Increment(ref total);
            lock (entered) peak = Math.Max(peak, now);
            if (now == limit) entered.TrySetResult();
            await release.Task.WaitAsync(token);
            Interlocked.Decrement(ref active);
        }
        var groups = Enumerable.Range(0, 3).Select(_ => new Group(new Work(Body), new Work(Body))).ToList();
        using var general = Server("default");
        using var worker = Server("identification", limit);
        foreach (var group in groups) await Tasks.SubmitTaskAsync(group);
        Task<TaskResult> immediate;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(45));
            immediate = Tasks.ExecuteTaskImmediatelyAsync(new Work(Body));
        }
        finally
        {
            release.TrySetResult();
        }
        Assert.True((await immediate).Success);
        await UntilAsync(() => groups.All(g => !Metadata.TaskExists(g.TaskId)));
        Assert.Equal(limit, peak);
        Assert.Equal(7, total);
        Assert.All(groups, group =>
        {
            Assert.Equal(1, group.Finalizations);
            Assert.Equal(2, group.Results.Count);
            Assert.Equal(TaskExecutionStatus.Succeeded, Progress.GetProgress(group.TaskId)!.Status);
        });
    }

    [Fact]
    public async Task CancelBatch_CancelsRunningAndQueuedChildren()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // MemoryStorage 不保证两个作业的领取次序，无论谁先启动都阻塞到取消。
        var calls = 0;
        async Task WaitForCancellation(CancellationToken token)
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        }
        var batch = new Group(new Work(WaitForCancellation), new Work(WaitForCancellation));
        using var general = Server("default");
        await Tasks.SubmitParentTaskAsync(batch);
        await UntilAsync(() => Metadata.GetActiveTaskIds().Length == 3);
        using var worker = Server("identification");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(45));
        Assert.True(await Tasks.CancelByIdAsync(batch.TaskId));
        await UntilAsync(() => !Metadata.TaskExists(batch.TaskId));
        var summary = Progress.GetProgress(batch.TaskId)!;
        Assert.Equal(TaskExecutionStatus.Cancelled, summary.Status);
        Assert.Equal(1, calls);
        Assert.Equal(2, summary.CancelledItems);
        var stats = Progress.GetTaskTree(batch.TaskId)!.ChildrenStats;
        Assert.Equal(2, stats.CompletedCount);
        Assert.Equal(2, stats.CancelledCount);
        Assert.False(stats.HasFailures);
        Assert.Equal(0, summary.FailedItems);
        Assert.Empty(Metadata.GetActiveTaskIds());
        Assert.All(Tasks.GetExecutionHistory(), h => Assert.Equal(TaskExecutionStatus.Cancelled, h.Status));
        Assert.False(await Tasks.CancelByIdAsync(batch.TaskId));
    }

    [Fact]
    public async Task CancelRealBatch_ExcludesCancelledFilesFromFailures()
    {
        Source("one.mp3");
        var batch = Batch(monitor: true);
        await Tasks.SubmitParentTaskAsync(batch);
        await Tasks.ExecuteParentTaskAsync(batch.TaskId, null);
        Assert.Single(Metadata.GetActiveTaskIds(), id => id != batch.TaskId);
        Assert.True(await Tasks.CancelByIdAsync(batch.TaskId));

        var result = Progress.GetProgress(batch.TaskId)!;
        Assert.Equal(TaskExecutionStatus.Cancelled, result.Status);
        Assert.Equal(1, result.CancelledItems);
        Assert.All(Tasks.GetExecutionHistory(), item => Assert.Equal(TaskExecutionStatus.Cancelled, item.Status));
        Assert.Equal(0, result.FailedItems);
        Assert.Empty(Metadata.GetActiveTaskIds());
    }

    [Fact]
    public async Task CancelBatch_PreservesAlreadyCommittedSuccess()
    {
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new Work(async _ =>
        {
            committed.SetResult();
            await release.Task; // 已提交，正在返回结果。
        });
        var batch = new Group(completed, new Work());
        await Tasks.SubmitParentTaskAsync(batch);
        await Tasks.ExecuteParentTaskAsync(batch.TaskId, null);
        var running = Tasks.ExecuteTaskAsync(completed.TaskId, null);
        await committed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(await Tasks.CancelByIdAsync(batch.TaskId));
        Assert.True(Metadata.TaskExists(batch.TaskId));
        release.SetResult();
        await running;
        var progress = Progress.GetProgress(batch.TaskId)!;
        Assert.Equal(TaskExecutionStatus.Cancelled, progress.Status);
        Assert.Equal(1, progress.ProcessedItems);
        Assert.Equal(1, progress.CancelledItems);
        Assert.Equal(TaskExecutionStatus.Succeeded, Progress.GetProgress(completed.TaskId)!.Status);
    }

    [Fact]
    public async Task EmptyFolder_RegistersMonitorOnce()
    {
        var monitor = Root.GetRequiredService<MonitorService>();
        var batch = Batch(monitor: true);
        using var general = Server("default");
        try
        {
            await Tasks.SubmitParentTaskAsync(batch);
            await UntilAsync(() => !Metadata.TaskExists(batch.TaskId) && monitor.GetStatus(Folder) is not null);
            await Tasks.ExecuteParentTaskAsync(batch.TaskId, null);
            var active = Assert.Single(monitor.GetStatuses());
            await Metadata.WaitForCompletionAsync(active.TaskId, TimeSpan.FromSeconds(45));
            Assert.True(await Tasks.CancelByIdAsync(active.TaskId));
            Assert.Null(monitor.GetStatus(Folder));
            Assert.Equal(TaskExecutionStatus.Succeeded, Progress.GetProgress(batch.TaskId)!.Status);
        }
        finally
        {
            if (monitor.GetStatus(Folder) is not null) await monitor.StopAsync(Folder);
        }
    }

    [Fact]
    public async Task MissingFolderAfterEnqueue_IsFailureNotEmptySuccess()
    {
        var batch = Batch();
        await Tasks.SubmitParentTaskAsync(batch);
        Directory.Move(Folder, Folder + "-offline");
        using var general = Server("default");
        await UntilAsync(() => !Metadata.TaskExists(batch.TaskId));
        Assert.Equal(TaskExecutionStatus.Failed, Progress.GetProgress(batch.TaskId)!.Status);
        Assert.False(Assert.Single(Tasks.GetExecutionHistory()).Success);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task LargeBatch_DoesNotDependOnBoundedHistory(int workers)
    {
        Root.GetRequiredService<Config>().Tasks.MaxConcurrentIdentificationTasks = workers;
        var items = Enumerable.Range(0, 1001).Select(_ => new Work()).ToArray();
        var batch = new Group(items);
        using var general = Server("default");
        using var worker = Server("identification", workers);
        await Tasks.SubmitParentTaskAsync(batch);
        await UntilAsync(() => !Metadata.TaskExists(batch.TaskId), seconds: 90);
        Assert.Equal(1, batch.Finalizations);
        Assert.Equal(1001, batch.Results.Select(r => r.TaskId).Distinct().Count());
        var progress = Progress.GetProgress(batch.TaskId)!;
        Assert.Equal(1001, progress.ProcessedItems);
        Assert.Equal(1001, progress.TotalItems);
        Assert.Equal(TaskExecutionStatus.Succeeded, progress.Status);
        var history = Tasks.GetExecutionHistory().ToList();
        Assert.Equal(1000, history.Count);
        Assert.Equal(1001, history.Single(h => h.TaskId == batch.TaskId).ProcessedItems);
        Assert.Empty(Metadata.GetActiveTaskIds());
    }

    [Fact]
    public async Task CancelDuringBackoff_DeletesTheRetryAndIgnoresLateDelivery()
    {
        var calls = 0;
        var item = new Work(_ =>
        {
            Interlocked.Increment(ref calls);
            throw new TimeoutException();
        });
        var batch = new Group(item);
        using var general = Server("default");
        using var worker = Server("identification");
        await Tasks.SubmitParentTaskAsync(batch);
        await UntilAsync(() => Metadata.GetRetryCount(item.TaskId) == 1);
        var retry = Metadata.GetJobIdByTaskId(item.TaskId)!;
        Assert.True(await Tasks.CancelTaskAsync(retry));
        await UntilAsync(() => !Metadata.TaskExists(batch.TaskId));
        using var connection = Storage.GetConnection();
        Assert.Equal("Deleted", connection.GetJobData(retry).State);
        await Tasks.ExecuteTaskAsync(item.TaskId, null);
        await Tasks.ExecuteParentTaskAsync(batch.TaskId, null);
        Assert.Equal(1, calls);
        Assert.Equal(1, batch.Finalizations);
        Assert.Equal(TaskExecutionStatus.Cancelled, Progress.GetProgress(batch.TaskId)!.Status);
        Assert.Single(batch.Results);
    }

    [Fact]
    public async Task DispatchFailure_AccountsForInvalidChildAndRunsOthers()
    {
        Source("other.mp3"); // 文件夹里还有别的内容，才看得出那个文件是真的不在了，不是存储断开
        var invalid = new SingleSourceIdentificationTask(Root.GetRequiredService<IServiceScopeFactory>(),
            Path.Combine(Folder, "gone.mp3"));
        var group = new Group(invalid, new Work());
        using var general = Server("default");
        using var worker = Server("identification");
        await Tasks.SubmitParentTaskAsync(group);
        await UntilAsync(() => !Metadata.TaskExists(group.TaskId));
        var progress = Progress.GetProgress(group.TaskId)!;
        Assert.Equal(TaskExecutionStatus.Failed, progress.Status);
        Assert.Equal(1, progress.ProcessedItems);
        Assert.Equal(1, progress.FailedItems);
        Assert.Equal(2, group.Results.Count);
        Assert.Equal(1, group.Finalizations);
    }

    private sealed class FailSecondSubmission(IBackgroundJobClient inner) : IBackgroundJobClient
    {
        private int _submissions;
        public string Create(Job job, IState state)
        {
            if (Interlocked.Increment(ref _submissions) == 2)
                throw new IOException("queue unavailable");
            return inner.Create(job, state);
        }
        public bool ChangeState(string jobId, IState state, string expectedState) =>
            inner.ChangeState(jobId, state, expectedState);
    }

    [Fact]
    public async Task QueueFailure_StillCompletesBatchAndIgnoresDuplicateDelivery()
    {
        var client = new FailSecondSubmission(Root.GetRequiredService<IBackgroundJobClient>());
        using var service = ActivatorUtilities.CreateInstance<UnifiedTaskService>(Root, client);
        var first = new Work();
        var second = new Work();
        var batch = new Group(first, second);
        await service.SubmitParentTaskAsync(batch);
        await service.ExecuteParentTaskAsync(batch.TaskId, null);
        await service.ExecuteParentTaskAsync(batch.TaskId, null);
        Assert.DoesNotContain(service.GetExecutionHistory(), h => h.TaskId == batch.TaskId);
        await Task.WhenAll(service.ExecuteTaskAsync(second.TaskId, null), service.ExecuteTaskAsync(second.TaskId, null));
        Assert.Equal(2, batch.Results.Count);
        Assert.Equal(1, batch.Finalizations);
        Assert.Single(batch.Results, r => r.Success);
        Assert.Single(batch.Results, r => r.ErrorMessage == "queue unavailable");
        Assert.Empty(Metadata.GetActiveTaskIds());
        Assert.Equal(TaskExecutionStatus.Failed, Progress.GetProgress(batch.TaskId)!.Status);
    }

    private sealed class DeadlineClock : TimeProvider
    {
        private Action? _fire;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(TimeSpan.FromHours(24), dueTime);
            _fire = () => callback(state);
            return base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
        public void Expire() => _fire!();
    }

    [Fact]
    public async Task LostChild_TimeoutReleasesMetadataAndLateJobCannotChangeOutcome()
    {
        var time = new DeadlineClock();
        using var service = ActivatorUtilities.CreateInstance<UnifiedTaskService>(Root, time);
        var child = new Work();
        var batch = new Group(child);
        await service.SubmitParentTaskAsync(batch);
        await service.ExecuteParentTaskAsync(batch.TaskId, null);
        var completion = Metadata.WaitForCompletionAsync(batch.TaskId, TimeSpan.FromSeconds(5));
        Assert.False(completion.IsCompleted);
        time.Expire();
        await completion;
        await service.ExecuteTaskAsync(child.TaskId, null);
        Assert.Empty(Metadata.GetActiveTaskIds());
        Assert.Equal(2, service.GetExecutionHistory().Count());
        Assert.All(service.GetExecutionHistory(), h => Assert.Equal(TaskExecutionStatus.Failed, h.Status));
        Assert.Equal(1, Progress.GetProgress(batch.TaskId)!.FailedItems);
    }

    [Fact]
    public async Task SaveFailure_NeverPublishesSuccessEvenAfterMatching()
    {
        Source("one.mp3");
        Root.GetRequiredService<Config>().Tasks.RetryCount = 0;
        var batch = Batch();
        using var scope = Root.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<NineKgTools.Core.DbContexts.MediaDbContext>();
        await db.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER reject BEFORE INSERT ON PendingIdentifications BEGIN SELECT RAISE(ABORT, 'test failure'); END");
        var observer = new Observer();
        Progress.Subscribe(batch.TaskId, observer);
        using var general = Server("default");
        await Tasks.SubmitParentTaskAsync(batch);
        await UntilAsync(() => Metadata.GetActiveTaskIds().Length == 2);
        var child = Assert.Single(Metadata.GetActiveTaskIds(), id => id != batch.TaskId);
        Progress.Subscribe(child, observer);
        using var worker = Server("identification");
        await Metadata.WaitForCompletionAsync(batch.TaskId, TimeSpan.FromSeconds(45));
        Assert.Equal(1, Website.Calls);
        Assert.Equal(TaskExecutionStatus.Failed, Progress.GetProgress(child)!.Status);
        Assert.Equal(TaskExecutionStatus.Failed, Progress.GetProgress(batch.TaskId)!.Status);
        Assert.DoesNotContain(TaskExecutionStatus.Succeeded, observer.States);
        Assert.Equal(2, observer.States.Count(s => s == TaskExecutionStatus.Failed));
        var late = Progress.CreateProgressReporter(child, "late", batch.TaskId);
        await late.CompleteAsync("late success");
        Assert.Equal(TaskExecutionStatus.Failed, Progress.GetProgress(child)!.Status);
    }

    private sealed class Observer : ITaskProgressObserver
    {
        public string Name => "test";
        public System.Collections.Concurrent.ConcurrentQueue<TaskExecutionStatus> States { get; } = new();
        public Task OnProgressUpdateAsync(TaskProgress progress)
        {
            States.Enqueue(progress.Status);
            return Task.CompletedTask;
        }
    }
}
