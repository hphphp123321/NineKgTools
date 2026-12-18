using NineKgTools.Core.Models.Tasks;
using NineKgTools.Core.Services.Images;
using NineKgTools.Core.Services.Tasks.Base;
using Serilog;

namespace NineKgTools.Core.Services.Tasks.ScheduledTasks;

public sealed class CacheCleanupTask(ImageService images) : ScheduledTaskBase
{
    public override TaskType TaskType => TaskType.CacheCleanup;
    public override string TaskName => "缓存清理任务";
    public override string Description => "清理孤立图片、补齐本地图片信息，回收可恢复的过期缓存和临时文件";

    protected override async Task<TaskResult> RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            var result = await images.CleanAsync(cancellationToken);
            var message = $"已清理 {result.Records} 条孤立图片记录、{result.Files} 个缓存文件，共释放 {result.Bytes:N0} 字节";
            Log.Information("{Message}", message);
            return TaskResult.CreateSuccess(TaskId, TaskName, message, result.Files);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            Log.Error(ex, "缓存清理任务执行失败");
            return TaskResult.CreateFailure(TaskId, TaskName, $"任务执行失败: {ex.Message}", ex);
        }
    }
}
