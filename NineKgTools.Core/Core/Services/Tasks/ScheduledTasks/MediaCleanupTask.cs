using NineKgTools.Core.Models.Tasks;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Tasks.Base;
using Serilog;

namespace NineKgTools.Core.Services.Tasks.ScheduledTasks;

/// <summary>
/// 沿用已有的定时任务键。文件系统探测只能给出候选，移除媒体必须由用户确认。
/// </summary>
[ScheduledTask("MediaCleanup", "媒体清理", TaskType.MediaCleanup)]
public class MediaCleanupTask(MediaService mediaService, Config config) : ScheduledTaskBase
{
    public override TaskType TaskType => TaskType.MediaCleanup;
    public override string TaskName => "媒体清理任务";
    public override string TaskDescription => "检查疑似缺失、孤立和重复的媒体，保留库记录";

    public override async Task<TaskResult> ExecuteAsync(Dictionary<string, object>? parameters = null,
        CancellationToken cancellationToken = default)
    {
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
                var root = roots.FirstOrDefault(r => IsInside(r.Path, path));
                if (!root.Available)
                {
                    skipped++;
                    continue;
                }

                if (File.Exists(path) || Directory.Exists(path)) continue;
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

    private static bool IsInside(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
               !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal);
    }

    private static bool CanInspect(string root)
    {
        try
        {
            // NAS 断开时挂载点本身可能仍存在，但呈现为空目录。
            if (Directory.EnumerateFileSystemEntries(root).Any()) return true;
            Log.Warning("监控目录为空，跳过缺失检查");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning("监控目录不可访问，跳过缺失检查 ({Reason})", ex.GetType().Name);
        }
        return false;
    }

    public override bool ValidateParameters(Dictionary<string, object>? parameters) => true;
}
