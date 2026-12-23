using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Tasks;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Tasks.Interfaces;
using Serilog;

namespace NineKgTools.Core.Services.Tasks.MonitorTasks;

/// <summary>
/// 文件夹监控任务 - 后台服务任务，持续监控文件夹变化
/// </summary>
public class FolderMonitorTask : IBackgroundTask
{
    private readonly IServiceScopeFactory _serviceScopeFactory;
    private readonly string _folderPath;
    private readonly IdentificationOptions? _options;

    public string TaskId { get; }
    public string TaskName { get; }
    public TaskType TaskType => TaskType.FolderMonitor;
    public string? Description => $"监控文件夹: {Path.GetFileName(_folderPath)}";
    public TaskPriority Priority { get; set; }
    public string? ParentTaskId { get; set; }

    /// <summary>还要不要监控。启动前要等存储答复，用户可能在这期间把它移出了监视列表。</summary>
    internal Func<bool>? IsWanted { get; init; }

    /// <summary>刚加进监视列表，不是启动时接着监视。</summary>
    internal bool IsNew { get; init; }

    // IBackgroundTask properties
    public bool IsRunning { get; private set; }
    public DateTime? StartedAt { get; private set; }

    public FolderMonitorTask(
        IServiceScopeFactory serviceScopeFactory,
        string folderPath,
        IdentificationOptions? options = null,
        TaskPriority priority = TaskPriority.Low)
    {
        _serviceScopeFactory = serviceScopeFactory;
        _folderPath = folderPath;
        _options = options;
        Priority = priority;
        TaskId = Guid.NewGuid().ToString();
        TaskName = $"监控文件夹: {Path.GetFileName(folderPath)}";
    }

    /// <summary>
    /// 执行监控任务（立即返回，非阻塞）
    /// </summary>
    public async Task<TaskResult> ExecuteAsync(IProgressReporter progressReporter, CancellationToken cancellationToken = default)
    {
        try
        {
            Log.Information("开始执行文件夹监控任务: {FolderPath} (TaskId: {TaskId})",
                _folderPath, TaskId);

            using var scope = _serviceScopeFactory.CreateScope();
            var monitorService = scope.ServiceProvider.GetRequiredService<MonitorService>();

            // 检查是否已在监控
            if (monitorService.GetStatus(_folderPath) is not null)
            {
                Log.Warning("文件夹已在监控中: {FolderPath}", _folderPath);
                await progressReporter.FailAsync("文件夹已在监控中");
                return TaskResult.CreateFailure(TaskId, TaskName, "文件夹已在监控中");
            }

            // 通知开始
            await progressReporter.StartAsync("正在启动文件夹监控");

            // 还没挂载好、正在休眠的网络盘先登记，恢复后自动开始。
            var obstacle = await scope.ServiceProvider.GetRequiredService<FilesService>().FindFolderObstacleAsync(_folderPath, cancellationToken);
            var success = await monitorService.StartAsync(_folderPath, TaskId, _options, isReady: obstacle == null, IsNew);

            if (success && IsWanted?.Invoke() == false)
            {
                // 移除的时候还没有登记，那边没有什么可停的
                await monitorService.StopAsync(_folderPath);
                await progressReporter.CompleteAsync("文件夹已经移出监视列表", 0, 0);
                return TaskResult.CreateSuccess(TaskId, TaskName, "文件夹已经移出监视列表");
            }

            if (success)
            {
                // 启动期间的扫描可能因为存储断开没能进行。还在等它恢复的，恢复之后自己会补
                var status = monitorService.GetStatus(_folderPath);
                var isWatching = status is { IsRecovering: false };
                if (isWatching) _ = monitorService.ScanMissedAsync(_folderPath); // 要先把登记过的来源核对一遍，启动不用等它

                // 标记任务为运行中
                IsRunning = true;
                StartedAt = DateTime.UtcNow;

                // 监控成功启动，任务立即完成返回
                // 监控在后台持续运行，通过MonitorService管理
                var message = isWatching ? "监控已启动，正在后台运行" : $"{obstacle ?? "现在还不能监听这个文件夹"}{(obstacle == null && status?.Problem is { } problem ? $"（{problem}）" : "")}。恢复后自动开始监控，并补上漏掉的内容";
                await progressReporter.CompleteAsync(message, 0, 0);

                Log.Information("文件夹监控任务已启动: {FolderPath} (TaskId: {TaskId})，{Message}",
                    _folderPath, TaskId, message);

                return TaskResult.CreateSuccess(TaskId, TaskName, message);
            }
            else
            {
                await progressReporter.FailAsync("启动文件夹监控失败");

                Log.Error("文件夹监控任务启动失败: {FolderPath} (TaskId: {TaskId})",
                    _folderPath, TaskId);

                return TaskResult.CreateFailure(TaskId, TaskName, "启动监控失败");
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "文件夹监控任务执行失败: {FolderPath} (TaskId: {TaskId})",
                _folderPath, TaskId);
            await progressReporter.FailAsync($"执行失败: {ex.Message}", ex);
            return TaskResult.CreateFailure(TaskId, TaskName, $"执行失败: {ex.Message}");
        }
    }

    // 只看参数，能不能读由执行时的限时检查负责。
    public bool ValidateParameters() => !string.IsNullOrEmpty(_folderPath);

    /// <summary>
    /// 获取后台任务的统计信息
    /// </summary>
    public BackgroundTaskStats GetStatistics()
    {
        try
        {
            using var scope = _serviceScopeFactory.CreateScope();
            var monitorService = scope.ServiceProvider.GetRequiredService<MonitorService>();
            var stats = monitorService.GetStatus(_folderPath);
            if (stats?.TaskId != TaskId) stats = null;

            return new BackgroundTaskStats
            {
                TotalProcessed = stats?.ProcessedCount ?? 0,
                TotalFailed = stats?.FailedCount ?? 0,
                LastActivityTime = stats?.LastActivityTime,
                StatusMessage = stats switch
                {
                    null => "监控已停止",
                    { IsRecovering: true } => "监控中断，正在重连并补扫",
                    _ => $"监控中 - 已处理 {stats.ProcessedCount} 个文件"
                }
            };
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "获取监控任务统计信息失败: {FolderPath}", _folderPath);
            return new BackgroundTaskStats
            {
                StatusMessage = "无法获取统计信息"
            };
        }
    }

    /// <summary>
    /// 停止后台任务
    /// </summary>
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var scope = _serviceScopeFactory.CreateScope();
            var monitorService = scope.ServiceProvider.GetRequiredService<MonitorService>();
            await monitorService.StopByTaskIdAsync(TaskId);

            IsRunning = false;
            Log.Information("文件夹监控已停止: {FolderPath} (TaskId: {TaskId})", _folderPath, TaskId);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "停止文件夹监控失败: {FolderPath}", _folderPath);
            throw;
        }
    }
}
