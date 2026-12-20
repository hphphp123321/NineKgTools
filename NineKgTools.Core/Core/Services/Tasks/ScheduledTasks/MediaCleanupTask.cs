using NineKgTools.Core.Models.Tasks;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Tasks.Base;
using Serilog;

namespace NineKgTools.Core.Services.Tasks.ScheduledTasks;

/// <summary>
/// 沿用已有的定时任务键。文件系统探测只能给出候选，移除媒体必须由用户确认。
/// </summary>
public class MediaCleanupTask(MediaService mediaService, Config config) : ScheduledTaskBase
{
    public override TaskType TaskType => TaskType.MediaCleanup;
    public override string TaskName => "媒体清理任务";
    public override string Description => "检查疑似缺失、孤立和重复的媒体，保留库记录";

    protected override async Task<TaskResult> RunAsync(CancellationToken cancellationToken)
    {
        var parameters = Parameters;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var media = await mediaService.GetAllMedia();
            var roots = config.Source.WatchFolders.Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(Path.GetFullPath)
                .OrderByDescending(p => p.Length)
                .Select(path => (Path: path, Available: CanInspect(path)))
                .ToArray();
            var missing = 0;
            var skipped = 0;
            var orphaned = 0;
            var duplicates = 0;
            var checkDuplicates = parameters?.GetValueOrDefault("clean_duplicates") is true;
            var seen = new HashSet<(string, DateTime?)>();

            foreach (var item in media)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (checkDuplicates && !seen.Add((item.Title, item.ReleaseDate?.Date)))
                    duplicates++;

                if (string.IsNullOrWhiteSpace(item.Source?.FullPath))
                {
                    orphaned++;
                    continue;
                }

                var path = item.Source.FullPath;
                var root = roots.FirstOrDefault(r => SourcePresence.IsInside(r.Path, path));
                if (!root.Available)
                {
                    skipped++;
                    continue;
                }

                // 路径本身读不到（没有权限、I/O 出错），或它所在的那一级目录不可用
                //（监控目录里单独挂载的存储离线后是空目录或失效的链接）时无法判断，和监控目录不可用一样跳过。
                var state = SourcePresence.Probe(path);
                if (state == PathState.Present) continue;
                if (state == PathState.Unknown || !SourcePresence.CanInspectParent(path))
                {
                    skipped++;
                    continue;
                }
                missing++;
                Log.Warning("媒体源疑似缺失，保留库记录，媒体 ID {MediaId}", item.Id);
            }

            var message = $"检查 {media.Count} 条媒体，疑似缺失 {missing}，跳过 {skipped}，孤立 {orphaned}，重复 {duplicates}，删除 0";
            Log.Information("{Summary}", message);
            return TaskResult.CreateSuccess(TaskId, TaskName, message, media.Count);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Error(ex, "媒体检查任务执行失败");
            return TaskResult.CreateFailure(TaskId, TaskName, $"媒体检查失败: {ex.Message}", ex);
        }
    }

    private static bool CanInspect(string root)
    {
        if (SourcePresence.CanInspect(root, out var reason)) return true;
        Log.Warning("监控目录为空或不可访问，跳过缺失检查 ({Reason})", reason);
        return false;
    }
}
