using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Tasks;
using NineKgTools.Core.Services.Progress;
using NineKgTools.Core.Services.Source;
using Serilog;

namespace NineKgTools.Core.Services.Files;

/// <summary>
/// 文件夹监控服务 - 专门管理所有文件夹监控任务
/// </summary>
public class MonitorService : IDisposable, IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, MonitorTaskContext> _activeMonitors;
    private readonly TaskProgressService _progressService;
    private readonly IServiceScopeFactory _serviceScopeFactory;
    private readonly object _lifecycle = new();
    private bool _shutdown;

    public MonitorService(TaskProgressService progressService, IServiceScopeFactory serviceScopeFactory)
    {
        _progressService = progressService;
        _serviceScopeFactory = serviceScopeFactory;
        _activeMonitors = new ConcurrentDictionary<string, MonitorTaskContext>(SourceDiscovery.PathComparer);

        Log.Information("MonitorService 已初始化");
    }

    /// <summary>
    /// 启动文件夹监控
    /// </summary>
    /// <param name="folderPath">文件夹路径</param>
    /// <param name="taskId">任务ID</param>
    /// <param name="options">识别选项</param>
    /// <returns>是否成功启动</returns>
    public bool StartMonitoring(string folderPath, string taskId, IdentificationOptions? options)
    {
        try
        {
            // 标准化路径
            folderPath = SourceDiscovery.Normalize(folderPath);

            // 检查文件夹是否存在
            if (!Directory.Exists(folderPath))
            {
                Log.Warning("文件夹不存在: {FolderPath}", folderPath);
                return false;
            }

            // 创建监控上下文
            var context = new MonitorTaskContext
            {
                FolderPath = folderPath,
                TaskId = taskId,
                Options = options,
                StartTime = DateTime.UtcNow
            };

            // 创建FolderMonitor实例
            var monitor = new FolderMonitor(
                (sender, args) => _ = context.TrackAsync(() => OnFileCreatedAsync(args.FullPath, context)),
                (sender, args) => _ = context.TrackAsync(() => OnFileDeletedAsync(args.FullPath, context)),
                (sender, args) =>
                {
                    Log.Warning(args.GetException(), "文件监控异常，重新核对目录");
                    _ = QueueReconciliationAsync(context);
                }
            );

            context.Monitor = monitor;

            // 注册和应用停机共用一个入口，避免补扫任务在停机后重新启动监控。
            lock (_lifecycle)
            {
                if (_shutdown || _activeMonitors.ContainsKey(folderPath))
                {
                    context.Cts.Dispose();
                    return false;
                }
                try
                {
                    monitor.MonitorFolder(folderPath);
                    _activeMonitors[folderPath] = context;
                }
                catch
                {
                    context.Cts.Dispose();
                    throw;
                }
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

    /// <summary>
    /// 停止文件夹监控
    /// </summary>
    /// <param name="folderPath">文件夹路径</param>
    /// <returns>是否成功停止</returns>
    public async Task<bool> StopMonitoring(string folderPath)
    {
        try
        {
            // 标准化路径
            folderPath = SourceDiscovery.Normalize(folderPath);

            if (!_activeMonitors.TryGetValue(folderPath, out var context))
            {
                Log.Warning("文件夹不在监控中: {FolderPath}", folderPath);
                return false;
            }

            await StopContextAsync(context).ConfigureAwait(false);

            // 回调结束后再发布最终计数
            var reporter = _progressService.CreateProgressReporter(context.TaskId, context.TaskId, taskType: TaskType.FolderMonitor);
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

    /// <summary>
    /// 检查文件夹是否在监控中
    /// </summary>
    /// <param name="folderPath">文件夹路径</param>
    /// <returns>是否在监控中</returns>
    public bool IsMonitoring(string folderPath)
    {
        folderPath = SourceDiscovery.Normalize(folderPath);
        return _activeMonitors.ContainsKey(folderPath);
    }

    /// <summary>
    /// 获取所有监控中的文件夹列表
    /// </summary>
    /// <returns>文件夹路径列表</returns>
    public IEnumerable<string> GetMonitoringFolders()
    {
        return _activeMonitors.Keys.ToList();
    }

    /// <summary>
    /// 获取指定路径的监控统计信息
    /// </summary>
    /// <param name="folderPath">文件夹路径</param>
    /// <returns>监控统计信息，如果未找到则返回null</returns>
    public MonitoringStats? GetMonitoringStats(string folderPath)
    {
        folderPath = SourceDiscovery.Normalize(folderPath);
        if (_activeMonitors.TryGetValue(folderPath, out var context))
        {
            return new MonitoringStats
            {
                ProcessedCount = context.ProcessedCount,
                FailedCount = context.FailedCount,
                LastActivityTime = context.LastActivityTime,
                StartTime = context.StartTime
            };
        }
        return null;
    }

    /// <summary>
    /// 获取所有监控任务的详细信息
    /// </summary>
    /// <returns>所有监控任务信息列表</returns>
    public IEnumerable<MonitoringTaskInfo> GetAllMonitoringTasks()
    {
        return _activeMonitors.Values.Select(ctx => new MonitoringTaskInfo
        {
            FolderPath = ctx.FolderPath,
            TaskId = ctx.TaskId,
            StartTime = ctx.StartTime,
            ProcessedCount = ctx.ProcessedCount,
            FailedCount = ctx.FailedCount
        }).ToList();
    }

    /// <summary>
    /// 停止所有监控
    /// </summary>
    public void StopAllMonitoring() => StopAllAsync(shutdown: false).GetAwaiter().GetResult();

    public void Dispose() => StopAllAsync(shutdown: true).GetAwaiter().GetResult();

    public ValueTask DisposeAsync() => new(StopAllAsync(shutdown: true));

    private Task StopAllAsync(bool shutdown)
    {
        MonitorTaskContext[] contexts;
        lock (_lifecycle)
        {
            _shutdown |= shutdown;
            contexts = _activeMonitors.Values.ToArray();
        }
        return Task.WhenAll(contexts.Select(StopContextAsync));
    }

    private async Task StopContextAsync(MonitorTaskContext context)
    {
        try
        {
            await context.StopAsync().ConfigureAwait(false);
        }
        finally
        {
            _activeMonitors.TryRemove(new KeyValuePair<string, MonitorTaskContext>(context.FolderPath, context));
        }
    }

    /// <summary>
    /// 文件创建事件处理
    /// </summary>
    private async Task OnFileCreatedAsync(string filePath, MonitorTaskContext context)
    {
        try
        {
            Log.Debug("检测到新文件/文件夹: {FilePath}，等待写入完成...", filePath);

            // 等待文件/文件夹完全写入
            var isStable = await context.StabilityChecker.WaitForStabilityAsync(filePath, context.Cts.Token);
            if (!isStable)
            {
                Log.Debug("文件/文件夹未能稳定或重复事件，跳过: {FilePath}", filePath);
                return;
            }

            Log.Debug("文件/文件夹已稳定: {FilePath}", filePath);

            using var scope = _serviceScopeFactory.CreateScope();
            var filesService = scope.ServiceProvider.GetRequiredService<FilesService>();

            // 验证文件是否有效
            if (!filesService.IsValidMediaSource(filePath))
            {
                Log.Debug("文件不符合媒体源要求，跳过: {FilePath}", filePath);
                return;
            }

            Log.Information("文件夹监控检测到新媒体源: {FilePath}", filePath);

            // 提交识别任务
            context.Cts.Token.ThrowIfCancellationRequested();
            var taskId = await filesService.IdentifyDiscoveredAsync(filePath, context.Options);

            // 更新统计（线程安全）
            Interlocked.Increment(ref context._processedCount);
            context.LastActivityTime = DateTime.UtcNow;

            // 更新任务进度
            var reporter = _progressService.CreateProgressReporter(context.TaskId, context.TaskId, taskType: TaskType.FolderMonitor);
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
            Interlocked.Increment(ref context._failedCount);
            Log.Error(ex, "处理新文件时发生错误: {FilePath}", filePath);

            // 更新失败计数
            var reporter = _progressService.CreateProgressReporter(context.TaskId, context.TaskId, taskType: TaskType.FolderMonitor);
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
            ? QueueReconciliationAsync(context)
            : Task.CompletedTask;

    // 目录枚举可能阻塞文件系统通知线程，补扫只在后台执行。
    private Task QueueReconciliationAsync(MonitorTaskContext context) =>
        context.TrackAsync(() => Task.Run(() => ReconcileCoreAsync(context), context.Cts.Token));

    private async Task ReconcileCoreAsync(MonitorTaskContext context)
    {
        try
        {
            using var scope = _serviceScopeFactory.CreateScope();
            var sources = scope.ServiceProvider.GetRequiredService<SourceService>();
            foreach (var paths in Directory.EnumerateFileSystemEntries(context.FolderPath).Chunk(256))
            {
                context.Cts.Token.ThrowIfCancellationRequested();
                var existing = await sources.GetIdsForPathsAsync(paths, context.Cts.Token);
                foreach (var path in paths)
                    if (!existing.ContainsKey(path)) _ = context.TrackAsync(() => OnFileCreatedAsync(path, context));
            }
        }
        catch (OperationCanceledException) when (context.Cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Log.Warning(ex, "监控目录补扫失败，保留现有记录");
        }
    }

    private async Task OnFileDeletedAsync(string filePath, MonitorTaskContext context)
    {
        try
        {
            // 原子替换、重命名和挂载点断开都可能先触发 Deleted。
            await Task.Delay(300, context.Cts.Token);
            if (File.Exists(filePath) || Directory.Exists(filePath)) return;

            context.LastActivityTime = DateTime.UtcNow;
            var reporter = _progressService.CreateProgressReporter(context.TaskId, context.TaskId,
                taskType: TaskType.FolderMonitor);
            await reporter.WarningAsync("媒体源暂不可用，已保留库记录", currentItem: filePath);
        }
        catch (OperationCanceledException) when (context.Cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Log.Error(ex, "记录媒体源缺失事件失败");
        }
    }
}

/// <summary>
/// 监控任务上下文
/// </summary>
internal class MonitorTaskContext
{
    /// <summary>
    /// 文件夹路径
    /// </summary>
    public required string FolderPath { get; set; }

    /// <summary>
    /// 任务ID
    /// </summary>
    public required string TaskId { get; set; }

    /// <summary>
    /// 识别选项
    /// </summary>
    public IdentificationOptions? Options { get; set; }

    /// <summary>
    /// FolderMonitor实例
    /// </summary>
    public FolderMonitor? Monitor { get; set; }

    /// <summary>
    /// 监控开始时间
    /// </summary>
    public DateTime StartTime { get; set; }

    /// <summary>
    /// 用于取消进行中的稳定性检测
    /// </summary>
    public CancellationTokenSource Cts { get; } = new();
    public FileStabilityChecker StabilityChecker { get; } = new();

    private readonly object _gate = new();
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _callbacks;
    private Task? _stop;

    // 同一监控周期内登记事件和补扫。即使停止后立刻重开，旧回调也不会进入新周期。
    public async Task TrackAsync(Func<Task> callback)
    {
        lock (_gate)
        {
            if (_stop != null) return;
            _callbacks++;
        }

        try { await callback().ConfigureAwait(false); }
        catch (OperationCanceledException) when (Cts.IsCancellationRequested) { }
        catch (Exception ex) { Log.Error(ex, "监控回调失败: {FolderPath}", FolderPath); }
        finally
        {
            lock (_gate)
            {
                if (--_callbacks == 0 && _stop != null) _drained.TrySetResult();
            }
        }
    }

    public Task StopAsync()
    {
        lock (_gate)
        {
            if (_stop != null) return _stop;
            if (_callbacks == 0) _drained.TrySetResult();
            return _stop = Task.Run(StopCoreAsync);
        }
    }

    private async Task StopCoreAsync()
    {
        try
        {
            Cts.Cancel();
            Monitor?.StopMonitorFolder(FolderPath);
        }
        finally
        {
            await _drained.Task.ConfigureAwait(false);
            Cts.Dispose();
        }
    }

    // 线程安全的计数字段
    internal int _processedCount;
    internal int _failedCount;

    /// <summary>
    /// 已处理文件数量
    /// </summary>
    public int ProcessedCount => _processedCount;

    /// <summary>
    /// 失败文件数量
    /// </summary>
    public int FailedCount => _failedCount;

    /// <summary>
    /// 最后活动时间
    /// </summary>
    public DateTime? LastActivityTime { get; set; }
}
