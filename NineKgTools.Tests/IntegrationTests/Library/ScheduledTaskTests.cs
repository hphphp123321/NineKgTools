using Hangfire.Storage;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.Models.Tasks;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Tasks;
using NineKgTools.Core.Services.Tasks.Base;

namespace NineKgTools.Tests.IntegrationTests.Library;

public sealed class ScheduledTaskTests : LibraryFixture
{
    private readonly List<ProbeTask> _runs = [];

    private sealed class ProbeTask(List<ProbeTask> runs) : ScheduledTaskBase, IAsyncDisposable
    {
        public override string TaskName => "Test scheduled task";
        public override TaskType TaskType => TaskType.MediaCleanup;
        public bool Disposed { get; private set; }

        protected override Task<TaskResult> RunAsync(CancellationToken cancellationToken)
        {
            runs.Add(this);
            if (Parameters?.Remove("sample") != true) throw new InvalidOperationException("缺少运行参数");
            return Task.FromResult(TaskResult.CreateSuccess(TaskId, TaskName));
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    protected override void ConfigureServices(IServiceCollection services, Config config)
    {
        services.AddSingleton(_runs);
        services.AddScheduledTask<ProbeTask>("Probe", "Test");
        config.Tasks.ScheduledTasks.Add(new ScheduledTaskConfig
        {
            Name = "Probe", Type = "probe", Enabled = false, Parameters = new() { ["sample"] = 1 }
        });
    }

    [Fact]
    public async Task ManualRuns_UseFreshScopesAndIndependentParameters()
    {
        var catalog = Root.GetRequiredService<ScheduledTaskCatalog>();
        Assert.Equal("Test", catalog.Find("PROBE")?.DisplayName);
        Assert.Empty(_runs);
        var service = Root.GetRequiredService<UnifiedTaskService>();
        await service.ExecuteScheduledTaskAsync("Probe", CancellationToken.None);
        await service.ExecuteScheduledTaskAsync("probe", CancellationToken.None);
        Assert.Equal(2, _runs.Count);
        Assert.NotSame(_runs[0], _runs[1]);
        Assert.All(_runs, run => Assert.True(run.Disposed));
        Assert.Equal(2, service.GetExecutionHistory().Count(item => item.Success));
    }

    private Dictionary<string, string> RecurringJobs()
    {
        using var connection = Storage.GetConnection();
        return connection.GetRecurringJobs().ToDictionary(job => job.Id, job => job.Cron);
    }

    [Fact]
    public async Task SavingTheConfig_AppliesScheduleChangesWithoutARestart()
    {
        var service = Root.GetRequiredService<UnifiedTaskService>();
        var store = Root.GetRequiredService<ConfigStore>();
        Directory.CreateDirectory(Path.GetDirectoryName(store.ConfigPath)!);
        Assert.Empty(RecurringJobs());

        // 启用并填上 Cron，保存后立刻登记调度。
        var probe = store.Current.Tasks.ScheduledTasks.Single();
        probe.Enabled = true;
        probe.CronExpression = "0 3 * * *";
        await store.SaveAsync();
        Assert.Equal("0 3 * * *", RecurringJobs()["Probe"]);

        // 设置界面保存时会换成一批新的配置对象：调度时间和手动执行用的参数都要跟着换。
        var edited = probe.Copy();
        edited.CronExpression = "30 4 * * *";
        edited.Parameters = new() { ["sample"] = 2, ["extra"] = true };
        store.Current.Tasks.ScheduledTasks = [edited];
        await store.SaveAsync();
        Assert.Equal("30 4 * * *", RecurringJobs()["Probe"]);
        probe.Parameters!.Clear();
        await service.ExecuteScheduledTaskAsync("probe", CancellationToken.None);
        Assert.True(Assert.Single(_runs).Parameters!.ContainsKey("extra"));

        // 表达式写错或被停用时取消调度，而不是继续按旧时间执行。
        edited.CronExpression = "not a cron";
        await store.SaveAsync();
        Assert.Empty(RecurringJobs());
        edited.CronExpression = "0 3 * * *";
        await store.SaveAsync();
        Assert.Single(RecurringJobs());
        edited.Enabled = false;
        await store.SaveAsync();
        Assert.Empty(RecurringJobs());
    }

    [Fact]
    public async Task CronWrittenWithNames_IsLeftToTheSchedulerToJudge()
    {
        Root.GetRequiredService<UnifiedTaskService>();
        var store = Root.GetRequiredService<ConfigStore>();
        Directory.CreateDirectory(Path.GetDirectoryName(store.ConfigPath)!);
        var probe = store.Current.Tasks.ScheduledTasks.Single();
        probe.Enabled = true;

        // 调度器接受星期和月份的名称。界面上那个只认数字的校验不能挡住配置文件里的这种写法。
        probe.CronExpression = "0 3 * * MON";
        await store.SaveAsync();
        Assert.Equal("0 3 * * MON", RecurringJobs()["Probe"]);

        // 调度器自己也不接受的写法：取消原来的调度，而不是继续按改动前的时间执行。
        probe.CronExpression = "every monday";
        await store.SaveAsync();
        Assert.Empty(RecurringJobs());
        await store.SaveAsync();
        Assert.Empty(RecurringJobs());

        probe.CronExpression = "30 4 1 JAN *";
        await store.SaveAsync();
        Assert.Equal("30 4 1 JAN *", RecurringJobs()["Probe"]);
    }

    [Fact]
    public async Task BackgroundRun_ReturnsImmediatelyAndRunsTasksInOrder()
    {
        var service = Root.GetRequiredService<UnifiedTaskService>();
        Assert.Throws<InvalidOperationException>(() => { _ = service.RunScheduledTasksInBackground("probe", "missing"); });
        Assert.Empty(_runs);

        await service.RunScheduledTasksInBackground("probe", "Probe").WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(2, _runs.Count);
        Assert.Equal(2, service.GetExecutionHistory().Count(item => item.Success));
    }

    [Fact]
    public async Task UnknownKeyOrCancelledRun_DoesNotExecute()
    {
        var service = Root.GetRequiredService<UnifiedTaskService>();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ExecuteScheduledTaskAsync("missing", CancellationToken.None));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.ExecuteScheduledTaskAsync("probe", new CancellationToken(true)));
        Assert.Empty(_runs);
        Assert.Empty(service.GetExecutionHistory());
    }
}
