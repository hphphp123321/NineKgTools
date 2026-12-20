using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Hangfire;
using Hangfire.Server;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.Hosting;
using NineKgTools.Core.Models.Tasks;
using NineKgTools.Core.Models.Tasks.Diagnostics;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Progress;
using NineKgTools.Core.Services.Tasks.Interfaces;
using NineKgTools.Core.Services.Tasks.ScheduledTasks;
using Serilog;

namespace NineKgTools.Core.Services.Tasks;

/// <summary>
/// 统一的任务服务 - 整合 Hangfire 和 ITask 接口
/// </summary>
public class UnifiedTaskService : IDisposable
{
    private readonly IBackgroundJobClient _backgroundJobClient;
    private readonly IRecurringJobManager _recurringJobManager;
    private readonly TaskProgressService _progressService;
    private readonly TaskMetadataStore _metadataStore;
    private readonly ScheduledTaskCatalog _scheduledTasks;
    private readonly IServiceScopeFactory _scopes;
    private readonly Config _config;

    // 任务执行历史
    private readonly ConcurrentDictionary<string, TaskExecutionInfo> _executionHistory;
    private readonly ConcurrentDictionary<string, ScheduledTaskConfig> _scheduledTaskConfigs;
    private readonly object _statsLock = new();

    // 已登记到 Hangfire 的定时任务（键为任务名称），用来在配置变化时找出需要更新和取消的项。
    private readonly Dictionary<string, (string Type, string Cron, string Queue)> _registeredSchedules = new(StringComparer.Ordinal);
    // 被调度器拒绝的写法。配置没改之前不必在每次保存时重试并再报一遍错。
    private readonly Dictionary<string, (string Type, string Cron, string Queue)> _rejectedSchedules = new(StringComparer.Ordinal);
    private readonly object _scheduleLock = new();
    private readonly ConfigStore? _store;

    private readonly SemaphoreSlim _identificationSlots;
    private readonly MonitorService _monitors;
    private readonly TimeProvider _clock;

    public UnifiedTaskService(
        IBackgroundJobClient backgroundJobClient,
        IRecurringJobManager recurringJobManager,
        TaskProgressService progressService,
        TaskMetadataStore metadataStore,
        ScheduledTaskCatalog scheduledTasks,
        IServiceScopeFactory scopes,
        Config config,
        MonitorService monitors,
        TimeProvider? clock = null,
        ConfigStore? store = null)
    {
        _backgroundJobClient = backgroundJobClient;
        _recurringJobManager = recurringJobManager;
        _progressService = progressService;
        _metadataStore = metadataStore;
        _scheduledTasks = scheduledTasks;
        _scopes = scopes;
        _config = config;
        _monitors = monitors;
        _clock = clock ?? TimeProvider.System;
        _identificationSlots = new SemaphoreSlim(TaskWorkers.IdentificationLimit(config.Tasks));
        _executionHistory = new ConcurrentDictionary<string, TaskExecutionInfo>();
        _scheduledTaskConfigs = new ConcurrentDictionary<string, ScheduledTaskConfig>(StringComparer.OrdinalIgnoreCase);

        // 启动时登记一次，之后每次保存配置都重新套用，改动不需要重启。
        ApplyScheduledTaskConfigs();
        _store = store;
        if (_store != null) _store.Saved += ApplyScheduledTaskConfigs;
    }
    
    #region 任务提交与执行

    public Task<string> SubmitTaskAsync(IExecutableTask task) => SubmitAsync(task);

    public Task<string> SubmitParentTaskAsync(IParentTask parentTask, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return SubmitAsync(parentTask);
    }

    private async Task<string> SubmitAsync(ITask task)
    {
        if (!task.ValidateParameters()) throw new ArgumentException($"任务参数验证失败: {task.TaskName}");
        var run = Register(task);
        try
        {
            return Enqueue(run);
        }
        catch (Exception ex)
        {
            await FinishAsync(run, Failure(task, ex));
            throw;
        }
    }

    private TaskRun Register(ITask task, TaskRun? parent = null, bool immediate = false)
    {
        var run = _metadataStore.Register(task, parent, immediate);
        _progressService.CreateAttemptReporter(task);
        if (parent == null)
        {
            // 作业异常丢失时也能释放活动记录，保留原来的 24 小时上限。
            run.Deadline = _clock.CreateTimer(state => _ = ExpireAsync(run), null,
                TimeSpan.FromHours(24), Timeout.InfiniteTimeSpan);
        }
        return run;
    }

    private string Enqueue(TaskRun run)
    {
        var queue = GetQueueName(run.Task);
        var id = run.Task.TaskId;
        return _metadataStore.Queue(run, () => run.Task is IParentTask
            ? EnqueueParentTaskByQueue(queue, id)
            : _backgroundJobClient.Enqueue(BuildTaskExpression(queue, id)));
    }

    public async Task<TaskResult> ExecuteTaskImmediatelyAsync(IExecutableTask task, CancellationToken cancellationToken = default)
    {
        if (task is IParentTask)
            throw new ArgumentException("批次请使用 SubmitParentTaskAsync", nameof(task));
        if (!task.ValidateParameters())
            return TaskResult.CreateFailure(task.TaskId, task.TaskName, "任务参数验证失败", taskType: task.TaskType);

        var run = Register(task, immediate: true);
        return await ExecuteAttemptAsync(run, cancellationToken, allowRetry: false);
    }

    [Queue("default"), AutomaticRetry(Attempts = 0)]
    public async Task ExecuteTaskAsync(string taskId, PerformContext? context)
    {
        var run = _metadataStore.Start(taskId, context?.BackgroundJob.Id, parent: false);
        if (run == null) return; // 已取消、重复消费或上一轮的投递
        await ExecuteAttemptAsync(run, context?.CancellationToken.ShutdownToken ?? default, allowRetry: true);
    }

    private async Task<TaskResult> ExecuteAttemptAsync(TaskRun run, CancellationToken shutdown, bool allowRetry)
    {
        var task = (IExecutableTask)run.Task;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(shutdown, run.Stop.Token,
            run.Parent?.Stop.Token ?? default);
        var token = linked.Token;
        var limited = task.TaskType == TaskType.SingleSourceIdentification;
        TaskResult result;
        try
        {
            if (limited) await _identificationSlots.WaitAsync(token);
            try
            {
                token.ThrowIfCancellationRequested();
                var reporter = _progressService.CreateAttemptReporter(task);
                await _progressService.UpdateProgressAsync(task.TaskId, p =>
                {
                    p.Status = TaskExecutionStatus.Running;
                    p.CurrentMessage = run.RetryCount == 0 ? "开始执行" : $"正在第 {run.RetryCount} 次重试";
                });
                result = await task.ExecuteAsync(reporter, token);
            }
            finally
            {
                if (limited) _identificationSlots.Release();
            }
        }
        catch (Exception ex)
        {
            result = Failure(task, ex);
        }

        // 写入已提交后才收到取消信号，仍应计为成功。
        if (!result.Success)
        {
            if (token.IsCancellationRequested)
                MarkCancelled(result);

            var max = Math.Max(0, _config.Tasks?.RetryCount ?? 3);
            if (allowRetry && !result.Cancelled && result.Retryable && run.RetryCount < max &&
                result.Exception is not (MediaConflictException or ArgumentException))
            {
                try
                {
                    await ScheduleRetryAsync(run, result, max);
                    return result;
                }
                catch (OperationCanceledException) when (run.IsStopping)
                {
                    MarkCancelled(result);
                }
                catch (Exception ex)
                {
                    result.ErrorMessage = $"重试派发失败: {ex.Message}";
                    result.Exception = ex;
                }
            }
        }
        await FinishAsync(run, result);
        return result;
    }

    private async Task ScheduleRetryAsync(TaskRun run, TaskResult result, int max)
    {
        var task = run.Task;
        var attempt = run.RetryCount + 1;
        var delay = TimeSpan.FromSeconds(5 * Math.Pow(2, run.RetryCount));
        await _progressService.UpdateProgressAsync(task.TaskId, p =>
        {
            p.Status = TaskExecutionStatus.Retrying;
            p.CurrentRetry = attempt;
            p.MaxRetries = max;
            p.CurrentMessage = $"等待第 {attempt}/{max} 次重试，{result.ErrorMessage ?? result.Message}";
            p.AddLogEntry(new TaskLogEntry { Message = p.CurrentMessage, Level = TaskLogLevel.Warning });
        });
        var expression = BuildTaskExpression(GetQueueName(task), task.TaskId);
        _metadataStore.Queue(run, () => _backgroundJobClient.Schedule(expression, delay), retry: true);
    }

    private static TaskResult Failure(ITask task, Exception ex) =>
        TaskResult.CreateFailure(task.TaskId, task.TaskName, ex.Message, ex, failedCount: 1, taskType: task.TaskType);

    private static void MarkCancelled(TaskResult result)
    {
        result.Cancelled = true;
        result.Exception = null;
        result.FailedItems = 0;
        result.CancelledItems = 1;
        result.ErrorMessage = null;
        result.Message = "任务已取消";
    }

    private async Task FinishAsync(TaskRun run, TaskResult result)
    {
        if (!run.TryFinish()) return;
        await PublishAsync(run, result);
    }

    private async Task PublishAsync(TaskRun run, TaskResult result)
    {
        var task = run.Task;
        result.TaskId = task.TaskId;
        result.TaskName = task.TaskName;
        result.TaskType = task.TaskType;
        result.StartTime = run.Started;
        result.EndTime = DateTime.UtcNow;
        try
        {
            await _progressService.FinishAsync(result);
            UpdateExecutionHistory(task.TaskId, result);
        }
        finally
        {
            _metadataStore.Remove(run);
            if (run.Parent != null) await RecordBatchAsync(run.Parent, result);
        }
    }

    #endregion

    #region 批次派发与汇总

    [Queue("default"), AutomaticRetry(Attempts = 0), JobDisplayName("父任务: {0}")]
    public async Task ExecuteParentTaskAsync(string parentTaskId, PerformContext? context)
    {
        var run = _metadataStore.Start(parentTaskId, context?.BackgroundJob.Id, parent: true);
        if (run == null) return;
        var parent = (IParentTask)run.Task;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(run.Stop.Token,
            context?.CancellationToken.ShutdownToken ?? default);
        var token = linked.Token;
        try
        {
            var reporter = _progressService.CreateAttemptReporter(parent);
            await reporter.StartAsync("正在创建子任务");
            token.ThrowIfCancellationRequested();
            var children = await parent.CreateChildTasksAsync(token);
            if (children.Any(c => c is IParentTask || c.TaskId == parentTaskId) ||
                children.Select(c => c.TaskId).Distinct().Count() != children.Count)
                throw new InvalidOperationException("批次中含有嵌套批次或重复的任务 ID");

            run.Batch = new BatchState(children.Select(c => c.TaskId));
            await _progressService.UpdateProgressAsync(parentTaskId, p =>
            {
                p.TotalItems = children.Count;
                p.CurrentMessage = $"正在派发 {children.Count} 个子任务";
            });

            foreach (var child in children)
            {
                child.ParentTaskId = parentTaskId;
                TaskRun? childRun = null;
                try
                {
                    childRun = Register(child, run);
                    token.ThrowIfCancellationRequested();
                    if (!child.ValidateParameters()) throw new ArgumentException("子任务参数验证失败");
                    Enqueue(childRun);
                }
                catch (Exception ex)
                {
                    var result = Failure(child, ex);
                    if (token.IsCancellationRequested || childRun?.IsStopping == true) MarkCancelled(result);
                    if (childRun == null) await RecordBatchAsync(run, result);
                    else await FinishAsync(childRun, result);
                }
            }
            // 只关闭派发阶段。尚未完成的子任务会在各自的最终尝试后通知批次。
            lock (run) run.Dispatched = true;
            await RecordBatchAsync(run, null);
        }
        catch (Exception ex)
        {
            var failure = Failure(parent, ex);
            if (token.IsCancellationRequested) MarkCancelled(failure);
            await FinishAsync(run, failure);
        }
    }

    private async Task RecordBatchAsync(TaskRun run, TaskResult? result)
    {
        var parent = (IParentTask)run.Task;
        var batch = run.Batch!;
        var results = batch.Record(result);

        if (results == null)
        {
            await _progressService.UpdateProgressAsync(parent.TaskId, p =>
            {
                p.ProcessedItems = batch.Successes;
                p.FailedItems = batch.Failures;
                p.CancelledItems = batch.Cancelled;
                p.ProgressPercentage = 100d * batch.Finished / Math.Max(1, p.TotalItems);
                p.CurrentMessage = $"已结束 {batch.Finished}/{p.TotalItems} 个子任务";
            });
            return;
        }

        if (!run.TryFinish()) return;
        var cancelled = run.IsStopping || batch.Cancelled > 0;
        var summary = new TaskResult
        {
            Success = batch.Failures == 0 && !cancelled,
            Cancelled = batch.Failures == 0 && cancelled,
            ProcessedItems = batch.Successes,
            FailedItems = batch.Failures,
            CancelledItems = batch.Cancelled,
            Message = $"批次结束，成功 {batch.Successes}，失败 {batch.Failures}，取消 {batch.Cancelled}"
        };
        if (batch.Failures > 0) summary.ErrorMessage = summary.Message;
        try
        {
            if (!run.IsStopping) await parent.OnAllChildTasksCompletedAsync(results);
        }
        catch (Exception ex)
        {
            summary.Success = summary.Cancelled = false;
            summary.ErrorMessage = $"批次汇总失败: {ex.Message}。{summary.Message}";
            summary.Exception = ex;
        }
        await PublishAsync(run, summary);
    }

    #endregion

    #region 定时任务管理

    /// <summary>
    /// 执行定时任务（通过任务键名）
    /// </summary>
    public async Task ExecuteScheduledTaskAsync(string taskKey, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_scheduledTasks.Find(taskKey) is not { } definition)
            throw new InvalidOperationException($"定时任务未注册: {taskKey}");

        await using var scope = _scopes.CreateAsyncScope();
        var task = definition.Create(scope.ServiceProvider);
        if (_scheduledTaskConfigs.TryGetValue(taskKey, out var config) && config.Parameters != null)
            task.Parameters = new(config.Parameters);

        await ExecuteTaskImmediatelyAsync(task, cancellationToken);
    }

    /// <summary>
    /// 在后台依次执行若干定时任务并立即返回，界面不必等它们跑完。
    /// 单个任务失败不影响后面的任务，进度和结果照常出现在任务列表与执行历史里。
    /// </summary>
    /// <returns>全部任务结束时完成的 Task，调用方通常不需要等待。</returns>
    public Task RunScheduledTasksInBackground(params string[] taskKeys)
    {
        foreach (var key in taskKeys)
            if (_scheduledTasks.Find(key) == null)
                throw new InvalidOperationException($"定时任务未注册: {key}");

        return Task.Run(async () =>
        {
            foreach (var key in taskKeys)
            {
                try
                {
                    await ExecuteScheduledTaskAsync(key, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "后台执行定时任务失败: {TaskKey}", key);
                }
            }
        });
    }

    #endregion
    
    #region 任务监控与统计
    
    /// <summary>
    /// 获取运行中的任务
    /// </summary>
    public IEnumerable<RunningTaskInfo> GetRunningTasks()
    {
        var runningTasks = new List<RunningTaskInfo>();
        
        // 从进度服务获取所有进行中的任务
        var allProgress = _progressService.GetAllProgress();
        
        foreach (var progress in allProgress.Where(p => p.IsActive))
        {
            runningTasks.Add(new RunningTaskInfo
            {
                TaskId = progress.TaskId,
                TaskName = progress.TaskName,
                Progress = progress.ProgressPercentage,
                Message = progress.CurrentMessage,
                StartTime = progress.StartTime ?? DateTime.UtcNow
            });
        }
        
        return runningTasks;
    }
    
    /// <summary>
    /// 获取任务队列状态
    /// </summary>
    public Dictionary<string, QueueStatus> GetQueueStatus()
    {
        // 当前进程内受管作业的快照。重试等待计入待处理，已派发的批次不占用线程。
        var queues = Enum.GetValues<TaskPriority>().Select(GetQueueName)
            .Append(TaskWorkers.IdentificationQueue).ToDictionary(q => q, q => new QueueStatus { QueueName = q });
        foreach (var id in _metadataStore.GetActiveTaskIds())
        {
            var run = _metadataStore.Find(id);
            if (run == null) continue;
            lock (run)
            {
                if (run.Finished || run.Dispatched || run.JobId == null) continue;
                var queue = queues[GetQueueName(run.Task)];
                if (run.Running) queue.ProcessingCount++;
                else queue.PendingCount++;
            }
        }
        return queues;
    }

    /// <summary>
    /// 获取执行历史
    /// </summary>
    public IEnumerable<TaskExecutionInfo> GetExecutionHistory()
    {
        return _executionHistory.Values.OrderByDescending(h => h.StartTime);
    }
    
    /// <summary>
    /// 获取任务统计信息
    /// </summary>
    public TaskStatistics GetStatistics()
    {
        lock (_statsLock)
        {
            var history = _executionHistory.Values.ToList();
            
            return new TaskStatistics
            {
                TotalExecuted = history.Count,
                SuccessCount = history.Count(h => h.Success),
                FailedCount = history.Count(h => h.Status == TaskExecutionStatus.Failed),
                CancelledCount = history.Count(h => h.Status == TaskExecutionStatus.Cancelled),
                AverageExecutionTime = history.Any() 
                    ? TimeSpan.FromSeconds(history.Average(h => h.Duration.TotalSeconds))
                    : TimeSpan.Zero,
                LastExecutionTime = history.OrderByDescending(h => h.StartTime).FirstOrDefault()?.StartTime
            };
        }
    }
    
    #endregion
    
    
    #region 辅助方法
    
    /// <summary>
    /// 按当前配置重新登记定时任务：启用且 Cron 被调度器接受的新增或更新调度，被禁用、被删除或表达式无效的取消调度，
    /// 手动执行时使用的参数也一并换成最新的。启动时和每次保存配置后调用，没有变化的任务不会被重新登记。
    /// </summary>
    public void ApplyScheduledTaskConfigs()
    {
        lock (_scheduleLock)
        {
            var wanted = new Dictionary<string, (string Type, string Cron, string Queue)>(StringComparer.Ordinal);
            _scheduledTaskConfigs.Clear();
            foreach (var task in _config.Tasks?.ScheduledTasks ?? [])
            {
                // 验证任务类型是否存在
                if (task?.Type == null || _scheduledTasks.Find(task.Type) == null)
                {
                    Log.Warning("配置中的任务类型未注册: {Type}，跳过注册", task?.Type);
                    continue;
                }

                _scheduledTaskConfigs[task.Type] = task;
                if (!task.Enabled || string.IsNullOrWhiteSpace(task.Name) || string.IsNullOrWhiteSpace(task.CronExpression))
                    continue;

                var priority = Enum.TryParse<TaskPriority>(task.Priority, out var p) ? p : TaskPriority.Normal;
                wanted[task.Name] = (task.Type, task.CronExpression.Trim(), GetQueueName(priority));
            }

            foreach (var name in _registeredSchedules.Keys.Except(wanted.Keys).ToList())
            {
                try
                {
                    _recurringJobManager.RemoveIfExists(name);
                    _registeredSchedules.Remove(name);
                    Log.Information("已取消定时任务的调度: {TaskName}", name);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "取消定时任务调度失败: {TaskName}", name);
                }
            }

            foreach (var name in _rejectedSchedules.Keys.Except(wanted.Keys).ToList()) _rejectedSchedules.Remove(name);

            foreach (var (name, plan) in wanted)
            {
                if (_registeredSchedules.TryGetValue(name, out var current) && current == plan) continue;
                if (_rejectedSchedules.TryGetValue(name, out var rejected) && rejected == plan) continue;
                try
                {
                    // 使用任务类型作为 key（与工厂的 key 一致）。
                    // 队列通过"调用哪个带 [Queue] 特性的包装方法"来确定，而非 AddOrUpdate 的 queue 参数
                    // （MemoryStorage 不支持动态 queue）。
                    _recurringJobManager.AddOrUpdate<UnifiedTaskService>(
                        name,
                        BuildScheduledExpression(plan.Queue, plan.Type),
                        plan.Cron,
                        new RecurringJobOptions
                        {
                            TimeZone = TimeZoneInfo.Local
                        });
                    _registeredSchedules[name] = plan;
                    _rejectedSchedules.Remove(name);
                    Log.Information("注册定时任务: {TaskName} (Type: {TaskType}, Cron: {CronExpression})",
                        name, plan.Type, plan.Cron);
                }
                catch (Exception ex)
                {
                    // 表达式是否有效由调度器自己判断（它接受 MON、JAN 这类名称和带秒的六段写法）。
                    // 登记失败时连同之前的调度一起取消，不能让任务继续按改动前的时间执行。
                    Log.Error(ex, "注册定时任务失败，已取消它的调度: {TaskName} ({CronExpression})", name, plan.Cron);
                    try { _recurringJobManager.RemoveIfExists(name); }
                    catch (Exception removal) { Log.Error(removal, "取消定时任务调度失败: {TaskName}", name); }
                    _registeredSchedules.Remove(name);
                    _rejectedSchedules[name] = plan;
                }
            }

            Log.Debug("当前有 {Count} 个定时任务配置，其中 {Scheduled} 个已登记调度",
                _scheduledTaskConfigs.Count, _registeredSchedules.Count);
        }
    }
    
    /// <summary>
    /// 根据任务类型和优先级获取队列名称
    /// </summary>
    private string GetQueueName(ITask task)
    {
        // 识别任务使用专用队列
        if (task.TaskType == TaskType.SingleSourceIdentification && task is not IParentTask)
        {
            return TaskWorkers.IdentificationQueue;
        }

        // 其他任务根据优先级分配队列
        return GetQueueName(task.Priority);
    }

    /// <summary>
    /// 根据优先级获取队列名称
    /// </summary>
    private string GetQueueName(TaskPriority priority)
    {
        return priority switch
        {
            TaskPriority.Critical => "critical",
            TaskPriority.High => "high",
            TaskPriority.Normal => "default",
            TaskPriority.Low => "low",
            TaskPriority.Background => "background",
            _ => "default"
        };
    }
    
    /// <summary>
    /// 更新执行历史
    /// </summary>
    private void UpdateExecutionHistory(string taskId, TaskResult result)
    {
        // 从ResultData中提取源路径
        string? sourcePath = null;
        if (result.ResultData?.TryGetValue("filePath", out var filePathObj) == true)
        {
            sourcePath = filePathObj?.ToString();
        }

        // 从进度服务中获取日志
        string? logEntriesJson = null;
        var progress = _progressService.GetProgress(taskId);
        if (progress?.LogEntries.Any() == true)
        {
            try
            {
                logEntriesJson = JsonSerializer.Serialize(progress.LogEntries);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "序列化任务日志失败: {TaskId}", taskId);
            }
        }

        // 从 ResultData 提取识别诊断信息（仅识别任务有）
        string? diagnosticsJson = null;
        if (result.ResultData?.TryGetValue("identificationDiagnostics", out var diagObj) == true
            && diagObj is IdentificationDiagnostics diag)
        {
            try
            {
                diagnosticsJson = JsonSerializer.Serialize(diag);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "序列化识别诊断信息失败: {TaskId}", taskId);
            }
        }

        var info = new TaskExecutionInfo
        {
            TaskId = taskId,
            TaskName = result.TaskName,
            TaskType = result.TaskType,
            StartTime = result.StartTime,
            EndTime = result.EndTime,
            Duration = result.Duration,
            Success = result.Success,
            Status = result.Status,
            CancelledItems = result.CancelledItems,
            Message = result.ErrorMessage ?? result.Message,
            ProcessedItems = result.ProcessedItems,
            FailedItems = result.FailedItems,
            SourcePath = sourcePath,
            LogEntriesJson = logEntriesJson,
            IdentificationDiagnosticsJson = diagnosticsJson,
        };

        lock (_statsLock)
        {
            _executionHistory[taskId] = info;
            // 按完成时间淘汰，长时间运行的父任务刚汇总时仍能留在历史中。
            if (_executionHistory.Count > 1000)
            {
                var oldestKey = _executionHistory.MinBy(kvp => kvp.Value.EndTime).Key;
                _executionHistory.TryRemove(oldestKey, out _);
            }
        }
    }

    /// <summary>按当前 Hangfire 作业 ID 取消。旧的重试映射已经失效。</summary>
    public Task<bool> CancelTaskAsync(string jobId) =>
        _metadataStore.GetTaskIdByJobId(jobId) is { } id ? CancelByIdAsync(id) : Task.FromResult(false);

    public async Task<bool> CancelByIdAsync(string taskId)
    {
        // 监控注册完成后调度作业已结束，实际监控由 MonitorService 持有。
        if (await _monitors.StopByTaskIdAsync(taskId)) return true;
        return _metadataStore.Find(taskId) is { } run && await StopAsync(run, expired: false) > 0;
    }

    public bool CancelTask(string taskId) => CancelByIdAsync(taskId).GetAwaiter().GetResult();

    public int CancelTaskTree(string parentTaskId) =>
        _metadataStore.Find(parentTaskId) is { } run ? StopAsync(run, expired: false).GetAwaiter().GetResult() : 0;

    private async Task<int> StopAsync(TaskRun run, bool expired)
    {
        bool running;
        string? jobId;
        Task callbacks;
        lock (run)
        {
            if (run.Finished || (!expired && run.Stop.IsCancellationRequested)) return 0;
            callbacks = run.Stop.CancelAsync();
            running = run.Running;
            jobId = run.JobId;
        }
        var count = 1;
        if (run.Task is IParentTask)
        {
            // 先禁止新增派发和重试，再逐项取消。运行中的子任务自行返回，保留已提交的结果。
            foreach (var id in _metadataStore.GetActiveTaskIds())
                if (_metadataStore.Find(id) is { } child && child.Parent == run)
                    count += await StopAsync(child, expired);
        }

        if (!running && jobId != null)
        {
            try { _backgroundJobClient.Delete(jobId); }
            catch (Exception ex) { Log.Warning(ex, "无法撤回排队作业 {JobId}", jobId); }
        }
        if (!running || expired)
        {
            var result = Failure(run.Task, new TimeoutException("任务超过 24 小时未完成"));
            if (!expired) MarkCancelled(result);
            await FinishAsync(run, result);
        }
        try { await callbacks; }
        catch (Exception ex) { Log.Warning(ex, "取消回调失败: {TaskId}", run.Task.TaskId); }
        return count;
    }

    private async Task ExpireAsync(TaskRun run)
    {
        try { await StopAsync(run, expired: true); }
        catch (Exception ex) { Log.Error(ex, "处理任务超时失败: {TaskId}", run.Task.TaskId); }
    }

    #endregion

    #region 按队列分发的 Hangfire 包装方法

    // Hangfire.MemoryStorage 不支持 Enqueue<T>(queue, expr) 动态指定队列，
    // 只能通过方法上的 [Queue(...)] 特性指定。这里为 6 个优先级队列各准备一个包装方法，
    // 按 queueName 分发到对应方法让 Hangfire 读到正确的 [Queue] 特性。
    //
    // Dashboard 的 Queue 列因此会正确显示 critical/high/identification/default/low/background，
    // 而不再全部落到 default。

    // ---- ExecuteTaskAsync 的 5 个非 default 队列包装（default 用原方法 ExecuteTaskAsync）----

    [Queue("critical"), AutomaticRetry(Attempts = 0)]
    public Task ExecuteTaskAsyncCritical(string taskId, PerformContext? context) => ExecuteTaskAsync(taskId, context);

    [Queue("high"), AutomaticRetry(Attempts = 0)]
    public Task ExecuteTaskAsyncHigh(string taskId, PerformContext? context) => ExecuteTaskAsync(taskId, context);

    [Queue(TaskWorkers.IdentificationQueue), AutomaticRetry(Attempts = 0)]
    public Task ExecuteTaskAsyncIdentification(string taskId, PerformContext? context) => ExecuteTaskAsync(taskId, context);

    [Queue("low"), AutomaticRetry(Attempts = 0)]
    public Task ExecuteTaskAsyncLow(string taskId, PerformContext? context) => ExecuteTaskAsync(taskId, context);

    [Queue("background"), AutomaticRetry(Attempts = 0)]
    public Task ExecuteTaskAsyncBackground(string taskId, PerformContext? context) => ExecuteTaskAsync(taskId, context);

    /// <summary>
    /// 按队列名分发 ExecuteTaskAsync 的 Hangfire 入队（SubmitTaskAsync 与父任务创建子任务都走这里）。
    /// </summary>
    private static System.Linq.Expressions.Expression<Func<UnifiedTaskService, Task>> BuildTaskExpression(string queueName, string taskId) => queueName switch
    {
        "critical" => s => s.ExecuteTaskAsyncCritical(taskId, null),
        "high" => s => s.ExecuteTaskAsyncHigh(taskId, null),
        TaskWorkers.IdentificationQueue => s => s.ExecuteTaskAsyncIdentification(taskId, null),
        "low" => s => s.ExecuteTaskAsyncLow(taskId, null),
        "background" => s => s.ExecuteTaskAsyncBackground(taskId, null),
        _ => s => s.ExecuteTaskAsync(taskId, null)
    };

    // ---- ExecuteParentTaskAsync 的 4 个非 default 队列包装 ----

    [Queue("critical"), AutomaticRetry(Attempts = 0), JobDisplayName("父任务: {0}")]
    public Task ExecuteParentTaskAsyncCritical(string parentTaskId, PerformContext? context) => ExecuteParentTaskAsync(parentTaskId, context);

    [Queue("high"), AutomaticRetry(Attempts = 0), JobDisplayName("父任务: {0}")]
    public Task ExecuteParentTaskAsyncHigh(string parentTaskId, PerformContext? context) => ExecuteParentTaskAsync(parentTaskId, context);

    [Queue("low"), AutomaticRetry(Attempts = 0), JobDisplayName("父任务: {0}")]
    public Task ExecuteParentTaskAsyncLow(string parentTaskId, PerformContext? context) => ExecuteParentTaskAsync(parentTaskId, context);

    [Queue("background"), AutomaticRetry(Attempts = 0), JobDisplayName("父任务: {0}")]
    public Task ExecuteParentTaskAsyncBackground(string parentTaskId, PerformContext? context) => ExecuteParentTaskAsync(parentTaskId, context);

    private string EnqueueParentTaskByQueue(string queueName, string parentTaskId) => queueName switch
    {
        "critical" => _backgroundJobClient.Enqueue<UnifiedTaskService>(s => s.ExecuteParentTaskAsyncCritical(parentTaskId, null)),
        "high" => _backgroundJobClient.Enqueue<UnifiedTaskService>(s => s.ExecuteParentTaskAsyncHigh(parentTaskId, null)),
        "low" => _backgroundJobClient.Enqueue<UnifiedTaskService>(s => s.ExecuteParentTaskAsyncLow(parentTaskId, null)),
        "background" => _backgroundJobClient.Enqueue<UnifiedTaskService>(s => s.ExecuteParentTaskAsyncBackground(parentTaskId, null)),
        _ => _backgroundJobClient.Enqueue<UnifiedTaskService>(s => s.ExecuteParentTaskAsync(parentTaskId, null))
    };

    // ---- ExecuteScheduledTaskAsync 的 5 个队列包装（含 default）----

    [Queue("critical")]
    public Task ExecuteScheduledTaskAsyncCritical(string taskKey, CancellationToken ct) => ExecuteScheduledTaskAsync(taskKey, ct);

    [Queue("high")]
    public Task ExecuteScheduledTaskAsyncHigh(string taskKey, CancellationToken ct) => ExecuteScheduledTaskAsync(taskKey, ct);

    [Queue("default")]
    public Task ExecuteScheduledTaskAsyncDefault(string taskKey, CancellationToken ct) => ExecuteScheduledTaskAsync(taskKey, ct);

    [Queue("low")]
    public Task ExecuteScheduledTaskAsyncLow(string taskKey, CancellationToken ct) => ExecuteScheduledTaskAsync(taskKey, ct);

    [Queue("background")]
    public Task ExecuteScheduledTaskAsyncBackground(string taskKey, CancellationToken ct) => ExecuteScheduledTaskAsync(taskKey, ct);

    /// <summary>
    /// 为定时任务按队列名构造对应的包装方法表达式（用于 RecurringJobManager.AddOrUpdate）。
    /// </summary>
    private static System.Linq.Expressions.Expression<Func<UnifiedTaskService, Task>> BuildScheduledExpression(string queueName, string taskKey) => queueName switch
    {
        "critical" => s => s.ExecuteScheduledTaskAsyncCritical(taskKey, CancellationToken.None),
        "high" => s => s.ExecuteScheduledTaskAsyncHigh(taskKey, CancellationToken.None),
        "low" => s => s.ExecuteScheduledTaskAsyncLow(taskKey, CancellationToken.None),
        "background" => s => s.ExecuteScheduledTaskAsyncBackground(taskKey, CancellationToken.None),
        _ => s => s.ExecuteScheduledTaskAsyncDefault(taskKey, CancellationToken.None)
    };

    #endregion

    public void Dispose()
    {
        if (_store != null) _store.Saved -= ApplyScheduledTaskConfigs;
        _identificationSlots.Dispose();
    }
}

/// <summary>
/// 任务执行信息
/// </summary>
public class TaskExecutionInfo
{
    public string TaskId { get; set; } = null!;
    public string TaskName { get; set; } = null!;
    public TaskType TaskType { get; set; }
    public DateTime StartTime { get; set; }
    public DateTime EndTime { get; set; }
    public TimeSpan Duration { get; set; }
    public bool Success { get; set; }
    public TaskExecutionStatus Status { get; set; }
    public int CancelledItems { get; set; }
    public string? Message { get; set; }
    public int ProcessedItems { get; set; }
    public int FailedItems { get; set; }

    /// <summary>
    /// 源路径（用于识别任务，支持重新识别）
    /// </summary>
    public string? SourcePath { get; set; }

    /// <summary>
    /// 日志条目JSON（序列化的日志列表）
    /// </summary>
    public string? LogEntriesJson { get; set; }

    /// <summary>
    /// 识别诊断信息 JSON（仅识别类任务有），由 <see cref="IdentificationDiagnosticsContext"/> 收集，
    /// 经 ResultData["identificationDiagnostics"] 中转后序列化进来。
    /// </summary>
    public string? IdentificationDiagnosticsJson { get; set; }

    /// <summary>
    /// 获取日志条目列表
    /// </summary>
    public List<TaskLogEntry> GetLogEntries()
    {
        if (string.IsNullOrEmpty(LogEntriesJson))
            return new List<TaskLogEntry>();

        try
        {
            return JsonSerializer.Deserialize<List<TaskLogEntry>>(LogEntriesJson) ?? new List<TaskLogEntry>();
        }
        catch
        {
            return new List<TaskLogEntry>();
        }
    }

    /// <summary>
    /// 获取识别诊断信息（仅识别类任务返回非 null）。
    /// </summary>
    public Models.Tasks.Diagnostics.IdentificationDiagnostics? GetIdentificationDiagnostics()
    {
        if (string.IsNullOrEmpty(IdentificationDiagnosticsJson))
            return null;

        try
        {
            return JsonSerializer.Deserialize<Models.Tasks.Diagnostics.IdentificationDiagnostics>(IdentificationDiagnosticsJson);
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>
/// 任务统计信息
/// </summary>
public class TaskStatistics
{
    public int TotalExecuted { get; set; }
    public int SuccessCount { get; set; }
    public int CancelledCount { get; set; }
    public int FailedCount { get; set; }
    public TimeSpan AverageExecutionTime { get; set; }
    public DateTime? LastExecutionTime { get; set; }
}

/// <summary>
/// 运行中任务信息
/// </summary>
public class RunningTaskInfo
{
    public string TaskId { get; set; } = null!;
    public string TaskName { get; set; } = null!;
    public double Progress { get; set; }
    public string? Message { get; set; }
    public DateTime StartTime { get; set; }
}

/// <summary>
/// 队列状态
/// </summary>
public class QueueStatus
{
    public string QueueName { get; set; } = null!;
    public int PendingCount { get; set; }
    public int ProcessingCount { get; set; }
}


