using NineKgTools.Core.Models.Tasks;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Tasks.Base;
using NineKgTools.Core.Services.Vectors;
using Serilog;

namespace NineKgTools.Core.Services.Tasks.ScheduledTasks;

public sealed class TagVectorSyncTask(TagVectorIndex index, Config config) : ScheduledTaskBase
{
    public override TaskType TaskType => TaskType.TagVectorSync;
    public override string TaskName => "标签向量同步任务";
    public override string Description => "同步标签向量，可选清理已失去归属的向量";

    protected override async Task<TaskResult> RunAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!index.Enabled) return TaskResult.CreateSuccess(TaskId, TaskName, "向量存储未启用，跳过标签同步任务");
        if (!index.Available) return TaskResult.CreateFailure(TaskId, TaskName, "向量库不可用，标签没有同步。原因见日志。");
        if (Options is not { } options)
            return TaskResult.CreateFailure(TaskId, TaskName, "标签向量同步参数无效。");
        try
        {
            var (written, failed, changed) = await index.SyncAllAsync(options.BatchSize, options.Force, cancellationToken);
            var message = $"标签向量同步完成，写入 {written}，期间变更 {changed}，失败 {failed}";
            int removed = 0;
            if (options.Cleanup && failed == 0 && changed == 0)
            {
                removed = await index.CleanAsync(options.BatchSize, cancellationToken);
                message += $"，清理 {removed}";
            }
            else if (options.Cleanup) message += "，跳过清理";
            cancellationToken.ThrowIfCancellationRequested();
            var result = failed == 0
                ? TaskResult.CreateSuccess(TaskId, TaskName, message)
                : TaskResult.CreateFailure(TaskId, TaskName, message, failedCount: failed);
            result.Message = message;
            result.ProcessedItems = written + removed;
            return result;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            Log.Error(ex, "标签向量同步或清理失败");
            return TaskResult.CreateFailure(TaskId, TaskName, "标签向量同步或清理失败。", ex, failedCount: 1);
        }
    }

    private VectorSyncOptions? Options => VectorSyncOptions.Parse(Parameters, config.Ai.Vector.Db.BatchSize, media: false);
    public override bool ValidateParameters() => Options != null;
}
