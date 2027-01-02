using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NineKgTools.Core.Models.Tasks;
using NineKgTools.Core.Models.Tasks.Diagnostics;
using NineKgTools.Core.Services.Tasks;
using NineKgTools.Core.Services.Tasks.Interfaces;
using Serilog;

namespace NineKgTools.Core.Services.Progress;

/// <param name="Works">正在识别和排队的作品数。</param>
/// <param name="Scanning">还有文件夹没扫描完。</param>
/// <param name="Finished">读取时累计结束的任务数，见 <see cref="TaskProgressService.FinishedCount"/>。</param>
public readonly record struct IdentificationActivity(int Works, bool Scanning, long Finished)
{
    public bool IsIdle => Works == 0 && !Scanning;

    public string Describe() =>
        (Works > 0 ? $"正在识别，还有 {Works} 个作品。" : "正在扫描文件夹。") + "需要你处理的会自动出现在这里。";
}

/// <summary>
/// 任务进度服务 - 管理所有任务的进度报告
/// </summary>
public class TaskProgressService
{
    private readonly ConcurrentDictionary<string, TaskProgress> _taskProgressMap;
    private readonly ConcurrentDictionary<string, List<ITaskProgressObserver>> _observersMap;
    private readonly object _lockObject = new();
    private readonly object _trimLock = new();

    /// <summary>
    /// 已结束的任务最多保留的组数，一个根任务连同它的子任务算一组。
    /// Web 端没有手动清理入口，长期运行时不能让进度记录无限增长。
    /// </summary>
    internal const int MaxFinishedGroups = 200;

    public TaskProgressService()
    {
        _taskProgressMap = new ConcurrentDictionary<string, TaskProgress>();
        _observersMap = new ConcurrentDictionary<string, List<ITaskProgressObserver>>();
    }
    
    /// <summary>
    /// 创建任务进度报告器
    /// </summary>
    /// <param name="taskId">任务ID</param>
    /// <param name="taskName">任务名称</param>
    /// <param name="parentTaskId">父任务ID（可选）</param>
    public IProgressReporter CreateProgressReporter(string taskId, string taskName, string? parentTaskId = null, TaskType? taskType = null)
        => CreateReporter(taskId, taskName, parentTaskId, taskType, false);

    // 单次尝试只能报告过程。最终状态由执行器在保存完成且决定不再重试后发布。
    internal IProgressReporter CreateAttemptReporter(ITask task) =>
        CreateReporter(task.TaskId, task.TaskName, task.ParentTaskId, task.TaskType, true);

    private IProgressReporter CreateReporter(string taskId, string taskName, string? parentTaskId,
        TaskType? taskType, bool attempt)
    {
        _taskProgressMap.GetOrAdd(taskId, _ => new TaskProgress
        {
            TaskId = taskId, TaskName = taskName, TaskType = taskType,
            Status = TaskExecutionStatus.Pending, StartTime = DateTime.UtcNow, ParentTaskId = parentTaskId
        });
        return new TaskProgressReporter(taskId, taskName, this, attempt);
    }

    private long _finished;

    /// <summary>累计结束的任务数。列表页据此判断加载之后有没有新的结果，两次查看之间就结束的任务也不会漏掉。</summary>
    public long FinishedCount => Interlocked.Read(ref _finished);

    /// <summary>识别任务的进行情况，供待处理页说明还有多少没识别完。</summary>
    public IdentificationActivity GetIdentificationActivity()
    {
        var finished = FinishedCount;
        var active = GetAllActiveProgress().ToArray();
        return new IdentificationActivity(active.Count(t => t.TaskType == TaskType.SingleSourceIdentification),
            active.Any(t => t.TaskType == TaskType.BatchSourceIdentification), finished);
    }

    internal Task FinishAsync(TaskResult result) => UpdateProgressAsync(result.TaskId, p =>
    {
        Interlocked.Increment(ref _finished);
        p.Status = result.Status;
        p.CurrentMessage = result.ErrorMessage ?? result.Message;
        p.ErrorMessage = result.ErrorMessage;
        p.ProcessedItems = result.ProcessedItems;
        p.FailedItems = result.FailedItems;
        p.CancelledItems = result.CancelledItems;
        p.EndTime = result.EndTime;
        p.EstimatedTimeRemaining = TimeSpan.Zero;
        p.ProgressPercentage = 100;
        p.AddLogEntry(new TaskLogEntry
        {
            Message = p.CurrentMessage ?? result.Status.ToString(),
            Level = result.Success ? TaskLogLevel.Success : result.Cancelled ? TaskLogLevel.Warning : TaskLogLevel.Error,
            Progress = 100
        });
    });

    /// <summary>
    /// 订阅任务进度
    /// </summary>
    public void Subscribe(string taskId, ITaskProgressObserver observer)
    {
        lock (_lockObject)
        {
            if (!_observersMap.ContainsKey(taskId))
            {
                _observersMap[taskId] = new List<ITaskProgressObserver>();
            }
            
            if (!_observersMap[taskId].Contains(observer))
            {
                _observersMap[taskId].Add(observer);
                Log.Debug("观察者已订阅任务进度: TaskId={TaskId}, Observer={ObserverName}", 
                    taskId, observer.Name);
            }
        }
    }
    
    /// <summary>
    /// 取消订阅任务进度
    /// </summary>
    public void Unsubscribe(string taskId, ITaskProgressObserver observer)
    {
        lock (_lockObject)
        {
            if (_observersMap.TryGetValue(taskId, out var observers))
            {
                observers.Remove(observer);
                Log.Debug("观察者已取消订阅: TaskId={TaskId}, Observer={ObserverName}", 
                    taskId, observer.Name);
                
                if (observers.Count == 0)
                {
                    _observersMap.TryRemove(taskId, out _);
                }
            }
        }
    }
    
    /// <summary>
    /// 获取任务进度
    /// </summary>
    public TaskProgress? GetProgress(string taskId)
    {
        return _taskProgressMap.TryGetValue(taskId, out var progress) ? progress : null;
    }

    /// <summary>
    /// 挂载识别诊断信息到指定任务的 TaskProgress，让运行中查询任务详情时也能拿到同一引用。
    /// 传入同一个 <see cref="IdentificationDiagnostics"/> 对象即可，因为诊断过程中都在原地修改。
    /// </summary>
    public void AttachDiagnostics(string taskId, IdentificationDiagnostics diagnostics)
    {
        if (_taskProgressMap.TryGetValue(taskId, out var progress))
        {
            progress.IdentificationDiagnostics = diagnostics;
        }
    }
    
    /// <summary>
    /// 获取所有活动任务的进度
    /// </summary>
    public IEnumerable<TaskProgress> GetAllActiveProgress()
    {
        return _taskProgressMap.Values
            .Where(p => p.IsActive)
            .OrderBy(p => p.StartTime)
            .ToList();
    }
    
    /// <summary>
    /// 获取所有任务进度（包括已完成的）
    /// </summary>
    public IEnumerable<TaskProgress> GetAllProgress()
    {
        return _taskProgressMap.Values.OrderBy(p => p.StartTime).ToList();
    }
    
    /// <summary>
    /// 更新任务进度
    /// </summary>
    internal async Task UpdateProgressAsync(string taskId, Action<TaskProgress> updateAction)
    {
        if (_taskProgressMap.TryGetValue(taskId, out var progress))
        {
            bool finishedGroup;
            lock (progress)
            {
                // 监控启动后会继续报告文件事件，普通任务的终态则不可逆。
                if (progress.EndTime.HasValue && progress.TaskType != TaskType.FolderMonitor) return;
                updateAction(progress);
                progress.LastUpdateTime = DateTime.UtcNow;
                finishedGroup = progress.EndTime.HasValue && progress.TaskType != TaskType.FolderMonitor &&
                                string.IsNullOrEmpty(progress.ParentTaskId);
            }
            await NotifyObserversAsync(taskId, progress);
            if (finishedGroup) TrimFinished();
        }
    }

    /// <summary>
    /// 一组任务结束后，丢弃超出上限的最旧记录。仍在运行或还有子任务在运行的组不动，
    /// 文件夹监控在启动后还会持续报告事件，也不参与淘汰。
    /// </summary>
    private void TrimFinished()
    {
        if (_taskProgressMap.Count <= MaxFinishedGroups) return;
        lock (_trimLock)
        {
            var byParent = BuildChildLookup();
            // 父任务记录已经不在的子任务按独立的一组处理，否则它们永远不会被回收。
            var expired = _taskProgressMap.Values
                .Where(p => (string.IsNullOrEmpty(p.ParentTaskId) || !_taskProgressMap.ContainsKey(p.ParentTaskId)) &&
                            p.TaskType != TaskType.FolderMonitor && IsFinished(p, byParent))
                .OrderByDescending(p => p.EndTime)
                .Skip(MaxFinishedGroups)
                .ToList();
            foreach (var root in expired) Remove(root, byParent);
            if (expired.Count > 0) Log.Debug("淘汰了 {Count} 组较早结束的任务进度", expired.Count);
        }
    }

    private static bool IsFinished(TaskProgress task, ILookup<string, TaskProgress> byParent) =>
        task.EndTime.HasValue && byParent[task.TaskId].All(child => IsFinished(child, byParent));

    private void Remove(TaskProgress task, ILookup<string, TaskProgress> byParent)
    {
        foreach (var child in byParent[task.TaskId]) Remove(child, byParent);
        _taskProgressMap.TryRemove(task.TaskId, out _);
        _observersMap.TryRemove(task.TaskId, out _);
    }
    
    /// <summary>
    /// 通知观察者
    /// </summary>
    private async Task NotifyObserversAsync(string taskId, TaskProgress progress)
    {
        if (_observersMap.TryGetValue(taskId, out var observers))
        {
            ITaskProgressObserver[] snapshot;
            lock (_lockObject) snapshot = observers.ToArray();
            var tasks = snapshot.Select(observer => Task.Run(async () =>
            {
                try
                {
                    await observer.OnProgressUpdateAsync(progress);
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "通知观察者时发生错误: {ObserverName}", observer.Name);
                }
            }));
            
            await Task.WhenAll(tasks);
        }
    }
    
    /// <summary>
    /// 清理已完成的任务进度
    /// </summary>
    public void CleanupCompletedTasks(TimeSpan olderThan)
    {
        var cutoff = DateTime.UtcNow - olderThan;
        var toRemove = _taskProgressMap
            .Where(kvp => kvp.Value.EndTime.HasValue && kvp.Value.EndTime < cutoff)
            .Select(kvp => kvp.Key)
            .ToList();
        
        foreach (var taskId in toRemove)
        {
            _taskProgressMap.TryRemove(taskId, out _);
            _observersMap.TryRemove(taskId, out _);
        }
        
        Log.Debug("清理了 {Count} 个已完成的任务进度", toRemove.Count);
    }

    #region 树形进度查询和聚合

    /// <summary>
    /// 获取任务树（包括所有子任务）
    /// </summary>
    /// <param name="taskId">任务ID</param>
    /// <returns>任务进度树，如果任务不存在则返回 null</returns>
    public TaskProgress? GetTaskTree(string taskId)
    {
        var rootTask = GetProgress(taskId);
        if (rootTask == null) return null;

        // 递归加载所有子任务
        LoadChildTasks(rootTask);
        return rootTask;
    }

    /// <summary>
    /// 递归加载所有子任务
    /// </summary>
    private void LoadChildTasks(TaskProgress task)
    {
        // 单棵树加载：一次性建 ParentTaskId 分组表，再 O(子树) 挂载
        // （避免原来每个节点都全量扫描 _taskProgressMap 的 O(N²)）
        var byParent = BuildChildLookup();
        AssignChildren(task, byParent);
    }

    /// <summary>
    /// 按 ParentTaskId 把全部任务分组一次（O(N)），供建树时 O(1) 取某节点的直接子任务。
    /// </summary>
    private ILookup<string, TaskProgress> BuildChildLookup()
    {
        return _taskProgressMap.Values
            .Where(p => !string.IsNullOrEmpty(p.ParentTaskId))
            .ToLookup(p => p.ParentTaskId!);
    }

    /// <summary>
    /// 用分组表递归挂载子任务。每个节点只访问一次——整棵树 O(N)。
    /// </summary>
    private static void AssignChildren(TaskProgress task, ILookup<string, TaskProgress> byParent)
    {
        var children = byParent[task.TaskId].OrderBy(p => p.StartTime).ToList();

        task.ChildTasks = children;

        foreach (var child in children)
        {
            AssignChildren(child, byParent);
        }
    }

    /// <summary>
    /// 获取所有根任务（没有父任务的任务）
    /// </summary>
    /// <returns>根任务列表</returns>
    public IEnumerable<TaskProgress> GetAllRootTasks()
    {
        // 分组表只建一次，所有根任务共用——整体 O(N)（原实现是每个根任务全量扫描的 O(N²)，
        // 批量识别带数百子任务时每 500ms 轮询会炸）
        var byParent = BuildChildLookup();

        var roots = _taskProgressMap.Values
            .Where(p => string.IsNullOrEmpty(p.ParentTaskId))
            .OrderBy(p => p.StartTime)
            .ToList();

        foreach (var root in roots)
        {
            AssignChildren(root, byParent);
        }

        return roots;
    }

    #endregion

    /// <summary>
    /// 内部进度报告器实现
    /// </summary>
    private class TaskProgressReporter : IProgressReporter
    {
        private readonly string _taskId;
        private readonly string _taskName;
        private readonly TaskProgressService _service;

        private readonly bool _attempt;
        public TaskProgressReporter(string taskId, string taskName, TaskProgressService service, bool attempt)
        {
            _taskId = taskId;
            _taskName = taskName;
            _service = service;
            _attempt = attempt;
        }

        #region 核心统一方法实现

        public async Task ReportAsync(
            string message,
            double? progress = null,
            TaskLogLevel level = TaskLogLevel.Info,
            string? currentItem = null,
            string? phase = null,
            object? extraData = null)
        {
            await _service.UpdateProgressAsync(_taskId, p =>
            {
                // 更新进度（如果提供）
                if (progress.HasValue)
                {
                    p.ProgressPercentage = progress.Value;
                    p.Status = TaskExecutionStatus.Running;

                    // 估算剩余时间
                    if (p.StartTime != null && progress.Value > 0 && progress.Value < 100)
                    {
                        var elapsed = DateTime.UtcNow - p.StartTime.Value;
                        var estimatedTotal = elapsed.TotalSeconds / (progress.Value / 100);
                        p.EstimatedTimeRemaining = TimeSpan.FromSeconds(estimatedTotal - elapsed.TotalSeconds);
                    }
                }

                // 更新阶段（如果提供）
                if (phase != null)
                {
                    p.CurrentPhase = phase;
                }

                // 更新消息和当前项
                p.CurrentMessage = message;
                if (currentItem != null)
                {
                    p.CurrentItem = currentItem;
                }

                // 创建日志条目
                var entry = new TaskLogEntry
                {
                    Message = message,
                    Level = level,
                    CurrentItem = currentItem,
                    Progress = progress ?? p.ProgressPercentage
                };

                // 添加到日志缓冲区
                p.AddLogEntry(entry);
            });
        }

        #endregion

        #region 便捷方法实现

        public Task InfoAsync(string message, double progress, string? currentItem = null)
            => ReportAsync(message, progress, TaskLogLevel.Info, currentItem);

        public Task WarningAsync(string message, double? progress = null, string? currentItem = null)
            => ReportAsync(message, progress, TaskLogLevel.Warning, currentItem);

        public Task ErrorAsync(string message, double? progress = null, string? currentItem = null)
            => ReportAsync(message, progress, TaskLogLevel.Error, currentItem);

        public Task SuccessAsync(string message, double? progress = null, string? currentItem = null)
            => ReportAsync(message, progress, TaskLogLevel.Success, currentItem);

        public Task DebugAsync(string message, string? currentItem = null)
            => ReportAsync(message, null, TaskLogLevel.Debug, currentItem);

        #endregion

        #region 生命周期方法实现

        public async Task StartAsync(string message, int? totalItems = null)
        {
            await _service.UpdateProgressAsync(_taskId, p =>
            {
                p.Status = TaskExecutionStatus.Running;
                p.StartTime ??= DateTime.UtcNow;
                if (totalItems.HasValue)
                {
                    p.TotalItems = totalItems.Value;
                }
                p.CurrentMessage = message;
                p.ProgressPercentage = 0;

                // 添加日志条目
                p.AddLogEntry(new TaskLogEntry
                {
                    Message = message,
                    Level = TaskLogLevel.Info,
                    Progress = 0
                });
            });

            Log.Information("任务已开始: {TaskName} ({TaskId})", _taskName, _taskId);
        }

        public async Task PhaseAsync(string phase, double progress, string? message = null)
        {
            await _service.UpdateProgressAsync(_taskId, p =>
            {
                p.CurrentPhase = phase;
                p.ProgressPercentage = progress;
                p.CurrentMessage = message ?? phase;

                // 添加日志条目
                p.AddLogEntry(new TaskLogEntry
                {
                    Message = message ?? phase,
                    Level = TaskLogLevel.Info,
                    Progress = progress
                });
            });
        }

        public async Task CompleteAsync(string message, int? processedItems = null, int? failedItems = null)
        {
            if (_attempt) return;
            await _service.UpdateProgressAsync(_taskId, p =>
            {
                p.Status = TaskExecutionStatus.Succeeded;
                p.EndTime = DateTime.UtcNow;
                p.CurrentMessage = message;
                if (processedItems.HasValue)
                {
                    p.ProcessedItems = processedItems.Value;
                }
                if (failedItems.HasValue)
                {
                    p.FailedItems = failedItems.Value;
                }
                p.ProgressPercentage = 100;
                p.EstimatedTimeRemaining = TimeSpan.Zero;

                // 添加日志条目
                p.AddLogEntry(new TaskLogEntry
                {
                    Message = message,
                    Level = TaskLogLevel.Success,
                    Progress = 100
                });
            });

            var duration = _service.GetProgress(_taskId)?.Duration;
            Log.Information("任务已完成: {TaskName} ({TaskId}), 耗时: {Duration:F2}s",
                _taskName, _taskId, duration?.TotalSeconds ?? 0);
        }

        public async Task FailAsync(string error, Exception? exception = null)
        {
            if (_attempt) return;
            await _service.UpdateProgressAsync(_taskId, p =>
            {
                p.Status = TaskExecutionStatus.Failed;
                p.EndTime = DateTime.UtcNow;
                p.CurrentMessage = error;
                p.ErrorMessage = error;

                // 添加日志条目
                p.AddLogEntry(new TaskLogEntry
                {
                    Message = error,
                    Level = TaskLogLevel.Error
                });
            });

            if (exception != null)
            {
                Log.Error(exception, "任务执行失败: {TaskName} ({TaskId})", _taskName, _taskId);
            }
            else
            {
                Log.Warning("任务执行失败: {TaskName} ({TaskId}): {Error}", _taskName, _taskId, error);
            }
        }

        #endregion
    }
}

/// <summary>
/// 任务进度观察者接口
/// </summary>
public interface ITaskProgressObserver
{
    string Name { get; }
    Task OnProgressUpdateAsync(TaskProgress progress);
}