using NineKgTools.Core.Models.Tasks;
using NineKgTools.Core.Services.Progress;

namespace NineKgTools.Tests.Core.Services.Progress;

public class TaskProgressServiceTests
{
    private static async Task FinishAsync(TaskProgressService service, string id, string? parent = null,
        TaskType type = TaskType.SingleSourceIdentification)
    {
        var reporter = service.CreateProgressReporter(id, id, parent, type);
        await reporter.StartAsync("start");
        await reporter.CompleteAsync("done", 1, 0);
    }

    [Fact]
    public async Task FinishedGroups_AreCappedWhileRunningTasksMonitorsAndRecentGroupsStay()
    {
        var service = new TaskProgressService();
        var cap = TaskProgressService.MaxFinishedGroups;

        // 长期运行的监控，以及一个还有子任务没跑完的批次，都排在最前面（最旧）。
        await FinishAsync(service, "monitor", type: TaskType.FolderMonitor);
        var batch = service.CreateProgressReporter("batch", "batch", taskType: TaskType.BatchSourceIdentification);
        await batch.StartAsync("start");
        await FinishAsync(service, "batch-done", parent: "batch");
        await service.CreateProgressReporter("batch-running", "child", "batch").StartAsync("start");
        var running = service.CreateProgressReporter("running", "running");
        await running.StartAsync("start");

        // 一个已经结束、带子任务的旧批次：超出上限后要连同子任务一起淘汰。
        await FinishAsync(service, "old-child", parent: "old");
        await FinishAsync(service, "old");
        for (var i = 0; i < cap + 20; i++) await FinishAsync(service, $"task-{i}");

        var remaining = service.GetAllProgress().Select(p => p.TaskId).ToHashSet();
        Assert.DoesNotContain("old", remaining);
        Assert.DoesNotContain("old-child", remaining);
        Assert.DoesNotContain("task-0", remaining);
        Assert.Contains($"task-{cap + 19}", remaining);
        Assert.Equal(cap, remaining.Count(id => id.StartsWith("task-")));
        Assert.Superset(new HashSet<string> { "monitor", "batch", "batch-done", "batch-running", "running" }, remaining);

        // 批次结束后才成为可淘汰的一组，此时它是最新的，继续保留。
        await service.CreateProgressReporter("batch-running", "child", "batch").CompleteAsync("done", 1, 0);
        await batch.CompleteAsync("done", 2, 0);
        Assert.NotNull(service.GetProgress("batch"));
        Assert.NotNull(service.GetProgress("batch-done"));
        Assert.Equal(cap, service.GetAllProgress().Count(p => p.EndTime.HasValue && p.TaskType != TaskType.FolderMonitor
            && string.IsNullOrEmpty(p.ParentTaskId)));
    }
}
