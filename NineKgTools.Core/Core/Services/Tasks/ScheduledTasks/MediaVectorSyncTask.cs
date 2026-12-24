using NineKgTools.Core.Models.Tasks;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Tasks.Base;
using NineKgTools.Core.Services.Vectors;
using Serilog;

namespace NineKgTools.Core.Services.Tasks.ScheduledTasks;

public sealed class MediaVectorSyncTask(MediaVectorIndex index, Config config) : ScheduledTaskBase
{
    public override TaskType TaskType => TaskType.MediaVectorSync;
    public override string TaskName => "媒体向量数据库同步任务";
    public override string Description => "同步媒体向量，可选清理已失去归属的向量";

    protected override async Task<TaskResult> RunAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!index.Enabled)
            return TaskResult.CreateSuccess(TaskId, TaskName, "向量存储未启用，跳过媒体同步任务");
        if (!index.Available)
            return TaskResult.CreateFailure(TaskId, TaskName, "向量库不可用，媒体没有同步。原因见日志。");
        if (Options is not { } options)
            return TaskResult.CreateFailure(TaskId, TaskName, "媒体向量同步参数无效。清理孤立向量须使用全量同步。");
        var (batchSize, force, cleanup, type) = options;
        int added = 0, updated = 0, current = 0, changed = 0, failed = 0, removed = 0;
        try
        {
            await index.OpenAsync(cancellationToken);
            // 按最后读取的主键推进。每一批仅读取生成向量所需的关系，不加载封面和图库。
            int after = 0;
            while (true)
            {
                var batch = await index.ReadBatchAsync(after, batchSize, cancellationToken);
                if (batch.Count == 0) break;
                foreach (var media in batch)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (type != null && !type.Equals(MediaVectorIndex.GetMediaType(media), StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        switch (await index.SyncAsync(media, force, cancellationToken))
                        {
                            case VectorSyncResult.Added: added++; break;
                            case VectorSyncResult.Updated: updated++; break;
                            case VectorSyncResult.Current: current++; continue;
                            case VectorSyncResult.Changed: changed++; continue;
                        }
                        if ((added + updated) % 10 == 0) await Task.Delay(100, cancellationToken);
                    }
                    catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                    {
                        Log.Warning(ex, "媒体 {MediaId} 向量同步失败", media.Id);
                        failed++;
                    }
                }
                after = batch[^1].Id;
                if (batch.Count < batchSize) break;
            }
            if (cleanup && failed == 0 && changed == 0)
                removed = await index.CleanAsync(batchSize, cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            Log.Error(ex, "媒体向量同步或清理失败");
            return TaskResult.CreateFailure(TaskId, TaskName, "媒体向量同步或清理失败。", ex, failed + 1);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var message = $"媒体向量同步完成，新增 {added}，更新 {updated}，已是最新 {current}，期间变更 {changed}，失败 {failed}";
        if (cleanup) message += failed == 0 && changed == 0 ? $"，清理 {removed}" : "，跳过清理";
        var result = failed == 0
            ? TaskResult.CreateSuccess(TaskId, TaskName, message)
            : TaskResult.CreateFailure(TaskId, TaskName, message, failedCount: failed);
        result.Message = message;
        result.ProcessedItems = added + updated + removed;
        return result;
    }

    private VectorSyncOptions? Options => VectorSyncOptions.Parse(Parameters, config.Ai.Vector.Db.BatchSize, media: true);
    public override bool ValidateParameters() => Options != null;
}
