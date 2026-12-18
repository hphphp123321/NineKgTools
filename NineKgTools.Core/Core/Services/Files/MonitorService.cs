using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Tasks;
using NineKgTools.Core.Services.Progress;
using NineKgTools.Core.Services.Source;
using Serilog;

namespace NineKgTools.Core.Services.Files;

/// <summary>按规范化路径注册监控，停止时等待该次注册的监听、补扫和文件回调全部结束。</summary>
public sealed class MonitorService(TaskProgressService progress, IServiceScopeFactory scopes) : IDisposable, IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, FolderMonitor> _activeMonitors = new(SourceDiscovery.PathComparer);
    private readonly object _lifecycle = new();
    private bool _shutdown;

    public bool TryStart(string folderPath, string taskId, IdentificationOptions? options)
    {
        try
        {
            folderPath = SourceDiscovery.Normalize(folderPath);

            // 注册和应用停机共用一个入口，避免补扫任务在停机后重新启动监控。
            lock (_lifecycle)
            {
                if (_shutdown || _activeMonitors.ContainsKey(folderPath)) return false;
                var context = new FolderMonitor(folderPath, taskId, options);
                context.Start(
                    path => OnFileCreatedAsync(path, context),
                    path => OnFileDeletedAsync(path, context),
                    () => ReconcileCoreAsync(context));
                _activeMonitors[folderPath] = context;
            }

            Log.Information("文件夹监控已启动: {FolderPath}, TaskId: {TaskId}", folderPath, taskId);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "启动文件夹监控失败: {FolderPath}", folderPath);
            return false;
        }
    }

    public Task<bool> StopAsync(string folderPath) =>
        StopAsync(_activeMonitors.GetValueOrDefault(SourceDiscovery.Normalize(folderPath)));

    // 按任务取消时直接停止命中的实例。禁止用旧任务查到的路径再次定位，防止误停同路径的新任务。
    internal Task<bool> StopByTaskIdAsync(string taskId) =>
        StopAsync(_activeMonitors.Values.FirstOrDefault(m => m.TaskId == taskId));

    private async Task<bool> StopAsync(FolderMonitor? context)
    {
        if (context == null) return false;
        var folderPath = context.FolderPath;
        try
        {
            await StopContextAsync(context).ConfigureAwait(false);

            // 回调结束后再发布最终计数
            var reporter = progress.CreateProgressReporter(context.TaskId, context.TaskId, taskType: TaskType.FolderMonitor);
            if (reporter != null)
            {
                await reporter.CompleteAsync($"监控已停止（已处理 {context.ProcessedCount} 个文件）",
                    context.ProcessedCount, context.FailedCount);
            }

            Log.Information("文件夹监控已停止: {FolderPath}, 处理: {Processed}, 失败: {Failed}",
                folderPath, context.ProcessedCount, context.FailedCount);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "停止文件夹监控失败: {FolderPath}", folderPath);
            return false;
        }
    }

    public FolderMonitorStatus? GetStatus(string folderPath) =>
        _activeMonitors.GetValueOrDefault(SourceDiscovery.Normalize(folderPath))?.Status;

    public IReadOnlyList<FolderMonitorStatus> GetStatuses() =>
        _activeMonitors.Values.Select(m => m.Status).ToArray();

    public void Dispose() => StopAllAsync().GetAwaiter().GetResult();

    public ValueTask DisposeAsync() => new(StopAllAsync());

    private Task StopAllAsync()
    {
        FolderMonitor[] contexts;
        lock (_lifecycle)
        {
            _shutdown = true;
            contexts = _activeMonitors.Values.ToArray();
        }
        return Task.WhenAll(contexts.Select(StopContextAsync));
    }

    private async Task StopContextAsync(FolderMonitor context)
    {
        try
        {
            await context.StopAsync().ConfigureAwait(false);
        }
        finally
        {
            _activeMonitors.TryRemove(new KeyValuePair<string, FolderMonitor>(context.FolderPath, context));
        }
    }

    /// <summary>
    /// 文件创建事件处理
    /// </summary>
    private async Task OnFileCreatedAsync(string filePath, FolderMonitor context)
    {
        try
        {
            Log.Debug("检测到新文件/文件夹: {FilePath}，等待写入完成...", filePath);

            // 等待文件/文件夹完全写入
            var isStable = await context.StabilityChecker.WaitForStabilityAsync(filePath, context.Token);
            if (!isStable)
            {
                Log.Debug("文件/文件夹未能稳定或重复事件，跳过: {FilePath}", filePath);
                return;
            }

            Log.Debug("文件/文件夹已稳定: {FilePath}", filePath);

            using var scope = scopes.CreateScope();
            var filesService = scope.ServiceProvider.GetRequiredService<FilesService>();

            // 验证文件是否有效
            if (!filesService.IsValidMediaSource(filePath))
            {
                Log.Debug("文件不符合媒体源要求，跳过: {FilePath}", filePath);
                return;
            }

            Log.Information("文件夹监控检测到新媒体源: {FilePath}", filePath);

            // 提交识别任务
            context.Token.ThrowIfCancellationRequested();
            var taskId = await filesService.IdentifyDiscoveredAsync(filePath, context.Options);

            // 更新统计（线程安全）
            context.RecordSubmission();

            // 更新任务进度
            var reporter = progress.CreateProgressReporter(context.TaskId, context.TaskId, taskType: TaskType.FolderMonitor);
            if (reporter != null)
            {
                await reporter.InfoAsync(
                    $"监控中 - 已处理 {context.ProcessedCount} 个文件",
                    0,
                    filePath
                );
            }

            Log.Debug("文件识别任务已提交: {FilePath}, TaskId: {TaskId}", filePath, taskId);
        }
        catch (OperationCanceledException)
        {
            Log.Debug("文件处理被取消: {FilePath}", filePath);
        }
        catch (Exception ex)
        {
            context.RecordFailure();
            Log.Error(ex, "处理新文件时发生错误: {FilePath}", filePath);

            // 更新失败计数
            var reporter = progress.CreateProgressReporter(context.TaskId, context.TaskId, taskType: TaskType.FolderMonitor);
            if (reporter != null)
            {
                await reporter.InfoAsync(
                    $"监控中 - 已处理 {context.ProcessedCount} 个文件（失败 {context.FailedCount}）",
                    0,
                    filePath
                );
            }
        }
    }

    // 仅补交没有来源记录的新文件。沿用创建事件的稳定性检测，避免和正常回调重复提交。
    public Task ReconcileAsync(string folderPath) =>
        _activeMonitors.TryGetValue(SourceDiscovery.Normalize(folderPath), out var context)
            ? context.TrackAsync(() => Task.Run(() => context.ScanAsync(() => ReconcileCoreAsync(context))))
            : Task.CompletedTask;

    private async Task ReconcileCoreAsync(FolderMonitor context)
    {
        var ct = context.Token;
        using var scope = scopes.CreateScope();
        var sources = scope.ServiceProvider.GetRequiredService<SourceService>();
        foreach (var paths in Directory.EnumerateFileSystemEntries(context.FolderPath).Chunk(256))
        {
            ct.ThrowIfCancellationRequested();
            var existing = await sources.GetIdsForPathsAsync(paths, ct);
            foreach (var path in paths)
                if (!existing.ContainsKey(path)) _ = context.TrackAsync(() => OnFileCreatedAsync(path, context));
        }
    }

    private async Task OnFileDeletedAsync(string filePath, FolderMonitor context)
    {
        try
        {
            // 原子替换、重命名和挂载点断开都可能先触发 Deleted。
            await Task.Delay(300, context.Token);
            if (File.Exists(filePath) || Directory.Exists(filePath)) return;

            context.RecordActivity();
            var reporter = progress.CreateProgressReporter(context.TaskId, context.TaskId,
                taskType: TaskType.FolderMonitor);
            await reporter.WarningAsync("媒体源暂不可用，已保留库记录", currentItem: filePath);
        }
        catch (OperationCanceledException) when (context.Token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Log.Error(ex, "记录媒体源缺失事件失败");
        }
    }
}
