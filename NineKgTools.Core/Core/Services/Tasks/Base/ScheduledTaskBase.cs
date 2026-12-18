using NineKgTools.Core.Models.Tasks;
using NineKgTools.Core.Services.Tasks.Interfaces;

namespace NineKgTools.Core.Services.Tasks.Base;

public abstract class ScheduledTaskBase : IExecutableTask
{
    public string TaskId { get; } = Guid.NewGuid().ToString();
    public abstract string TaskName { get; }
    public abstract TaskType TaskType { get; }
    public virtual string? Description => null;
    public TaskPriority Priority => TaskPriority.Normal;
    public string? ParentTaskId { get; set; }
    public Dictionary<string, object>? Parameters { get; set; }

    public virtual bool ValidateParameters() => true;

    protected abstract Task<TaskResult> RunAsync(CancellationToken cancellationToken);

    public async Task<TaskResult> ExecuteAsync(IProgressReporter progressReporter, CancellationToken cancellationToken = default)
    {
        // 报告任务开始
        await progressReporter.StartAsync($"开始执行: {TaskName}");

        try
        {
            // 调用子类实现
            var result = await RunAsync(cancellationToken);

            // 报告任务完成
            if (result.Success)
            {
                await progressReporter.CompleteAsync(result.Message ?? "任务完成", result.ProcessedItems, result.FailedItems);
            }
            else
            {
                await progressReporter.FailAsync(result.Message ?? "任务失败");
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            await progressReporter.FailAsync("任务被取消");
            throw;
        }
        catch (Exception ex)
        {
            await progressReporter.FailAsync($"任务执行异常: {ex.Message}", ex);
            throw;
        }
    }
}
