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
