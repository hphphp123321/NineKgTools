using NineKgTools.Core.Models.Tasks;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Tasks.Base;
using NineKgTools.Core.Services.Vectors;
using Serilog;

namespace NineKgTools.Core.Services.Tasks.ScheduledTasks;

[ScheduledTask("MediaVectorSync", "媒体向量同步", TaskType.MediaVectorSync)]
public class MediaVectorSyncTask(MediaVectorIndex index, Config config) : ScheduledTaskBase
{
    public override TaskType TaskType => TaskType.MediaVectorSync;
    public override string TaskName => "媒体向量数据库同步任务";
    public override string TaskDescription => "按媒体编号检查并修复缺失、失效或过期的媒体向量";

    public override async Task<TaskResult> ExecuteAsync(Dictionary<string, object>? parameters = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!index.Enabled)
            return TaskResult.CreateSuccess(TaskId, TaskName, "向量存储未启用，跳过媒体同步任务");
        if (!ValidateParameters(parameters))
            return TaskResult.CreateFailure(TaskId, TaskName, "媒体向量同步参数无效。");

        var batchSize = parameters?.TryGetValue("batch_size", out var size) == true
            ? Convert.ToInt32(size) : Math.Clamp(config.Ai.Vector.Db.BatchSize, 1, 1000);
        var force = bool.TryParse(parameters?.GetValueOrDefault("force_update")?.ToString(), out var flag) && flag;
        var type = parameters?.GetValueOrDefault("media_type")?.ToString();
        int added = 0, updated = 0, current = 0, changed = 0, failed = 0;
        try
        {
            // 按最后读取的主键推进。每一批仅读取生成向量所需的关系，不加载封面和图库。
            int after = 0;
            while (true)
            {
                var batch = await index.ReadBatchAsync(after, batchSize, cancellationToken);
                if (batch.Count == 0) break;
                foreach (var media in batch)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (type != null && !type.Equals("All", StringComparison.OrdinalIgnoreCase) &&
                        !type.Equals(MediaVectorIndex.GetMediaType(media), StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        switch (await index.SyncAsync(media, force, cancellationToken))
                        {
                            case MediaSyncResult.Added: added++; break;
                            case MediaSyncResult.Updated: updated++; break;
                            case MediaSyncResult.Current: current++; continue;
                            case MediaSyncResult.Changed: changed++; continue;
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
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            Log.Error(ex, "读取媒体向量同步批次失败");
            return TaskResult.CreateFailure(TaskId, TaskName, "读取媒体向量同步批次失败。", ex, failed + 1);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var message = $"媒体向量同步完成，新增 {added}，更新 {updated}，已是最新 {current}，期间变更 {changed}，失败 {failed}";
        var result = failed == 0
            ? TaskResult.CreateSuccess(TaskId, TaskName, message)
            : TaskResult.CreateFailure(TaskId, TaskName, message, failedCount: failed);
        result.Message = message;
        result.ProcessedItems = added + updated;
        return result;
    }

    public override bool ValidateParameters(Dictionary<string, object>? parameters)
    {
        if (parameters == null || !parameters.Any())
        {
            return true;
        }

        // 验证批处理大小 - 使用 try-catch 而非严格类型检查
        if (parameters.TryGetValue("batch_size", out var batchSize))
        {
            try
            {
                var size = Convert.ToInt32(batchSize);
                if (size < 1 || size > 1000)
                    return false;
            }
            catch
            {
                return false;
            }
        }

        // 验证布尔参数 - 支持 bool 或可解析为 bool 的字符串
        if (parameters.TryGetValue("force_update", out var forceUpdate))
        {
            if (forceUpdate is not bool && !bool.TryParse(forceUpdate?.ToString(), out _))
                return false;
        }

        if (parameters.TryGetValue("cleanup_orphans", out var cleanup))
        {
            if (cleanup is not bool && !bool.TryParse(cleanup?.ToString(), out _))
                return false;
        }

        // 验证媒体类型过滤
        if (parameters.TryGetValue("media_type", out var mediaType))
        {
            var typeStr = mediaType?.ToString();
            if (string.IsNullOrEmpty(typeStr))
                return false;

            var validTypes = new[] { "Audio", "Video", "Game", "Picture", "Text", "All" };
            if (!validTypes.Contains(typeStr, StringComparer.OrdinalIgnoreCase))
                return false;
        }

        return true;
    }
}
