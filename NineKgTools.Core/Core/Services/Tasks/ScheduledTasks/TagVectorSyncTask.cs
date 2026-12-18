using NineKgTools.Core.Models.Tasks;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Tasks.Base;
using NineKgTools.Core.Services.Vectors;

namespace NineKgTools.Core.Services.Tasks.ScheduledTasks;

public sealed class TagVectorSyncTask(TagVectorIndex index, Config config) : ScheduledTaskBase
{
    public override TaskType TaskType => TaskType.TagVectorSync;
    public override string TaskName => "标签向量同步任务";
    public override string Description => "检查并修复缺失、失效或过期的标签向量";

    protected override async Task<TaskResult> RunAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!index.Enabled) return TaskResult.CreateSuccess(TaskId, TaskName, "向量存储未启用，跳过标签同步任务");
        if (!ValidateParameters()) return TaskResult.CreateFailure(TaskId, TaskName, "标签向量同步参数无效。");

        var size = Parameters?.TryGetValue("batch_size", out var value) == true
            ? Convert.ToInt32(value) : Math.Clamp(config.Ai.Vector.Db.BatchSize, 1, 1000);
        var force = bool.TryParse(Parameters?.GetValueOrDefault("force_update")?.ToString(), out var flag) && flag;
        var (written, failed) = await index.SyncAllAsync(size, force, cancellationToken);
        var message = $"标签向量同步完成，写入 {written}，失败 {failed}";
        var result = failed == 0
            ? TaskResult.CreateSuccess(TaskId, TaskName, message)
            : TaskResult.CreateFailure(TaskId, TaskName, message, failedCount: failed);
        result.ProcessedItems = written;
        return result;
    }

    public override bool ValidateParameters()
    {
        if (Parameters == null) return true;
        if (Parameters.TryGetValue("batch_size", out var size) &&
            (!int.TryParse(size?.ToString(), out var batch) || batch is < 1 or > 1000)) return false;
        return !Parameters.TryGetValue("force_update", out var force) || bool.TryParse(force?.ToString(), out _);
    }
}
