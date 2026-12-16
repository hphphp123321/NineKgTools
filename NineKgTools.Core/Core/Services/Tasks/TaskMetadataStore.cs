using System.Collections.Concurrent;
using NineKgTools.Core.Services.Tasks.Interfaces;

namespace NineKgTools.Core.Services.Tasks;

/// <summary>
/// 每次业务提交只保留一个活动实例。任务完成后移除，不受搜索缓存清理和展示历史容量影响。
/// </summary>
public sealed class TaskMetadataStore : IDisposable
{
    private readonly ConcurrentDictionary<string, TaskRun> _tasks = new();
    private readonly ConcurrentDictionary<string, string> _jobs = new();

    internal TaskRun Register(ITask task, TaskRun? parent, bool immediate)
    {
        var run = new TaskRun(task, parent) { Running = immediate };
        if (!_tasks.TryAdd(task.TaskId, run))
        {
            run.Dispose();
            throw new InvalidOperationException($"任务已提交: {task.TaskId}");
        }
        return run;
    }

    internal TaskRun? Find(string id) => _tasks.GetValueOrDefault(id);

    // 入队和登记映射期间，消费线程不能抢先开始，也不能被上一次调度的清理逻辑移除。
    internal string Queue(TaskRun run, Func<string> submit, bool retry = false)
    {
        lock (run)
        {
            if (run.Finished || run.IsStopping) throw new OperationCanceledException();
            var jobId = submit() ?? throw new InvalidOperationException("任务未成功入队");
            if (run.JobId != null) _jobs.TryRemove(run.JobId, out _);
            run.JobId = jobId;
            _jobs[jobId] = run.Task.TaskId;
            if (retry) run.RetryCount++;
            run.Running = false;
            return jobId;
        }
    }

    internal TaskRun? Start(string id, string? jobId, bool parent)
    {
        var run = Find(id);
        if (run == null || (run.Task is IParentTask) != parent) return null;
        lock (run)
        {
            if (run.Running || run.Finished || run.Stop.IsCancellationRequested ||
                (jobId != null && jobId != run.JobId)) return null;
            run.Running = true;
            return run;
        }
    }

    internal void Remove(TaskRun run)
    {
        lock (run)
        {
            if (!_tasks.TryRemove(new KeyValuePair<string, TaskRun>(run.Task.TaskId, run))) return;
            if (run.JobId != null) _jobs.TryRemove(run.JobId, out _);
            run.Dispose();
        }
    }

    // 提交后即使任务先完成并移除了记录，等待方也能立即返回。
    public Task WaitForCompletionAsync(string taskId, TimeSpan timeout) =>
        Find(taskId)?.Completion.Task.WaitAsync(timeout) ?? Task.CompletedTask;

    public Task<ITask?> GetTaskAsync(string taskId) => Task.FromResult(Find(taskId)?.Task);
    public bool TaskExists(string taskId) => _tasks.ContainsKey(taskId);
    public string[] GetActiveTaskIds() => _tasks.Keys.ToArray();
    public string? GetTaskIdByJobId(string jobId) => _jobs.GetValueOrDefault(jobId);
    public string? GetJobIdByTaskId(string taskId) => Find(taskId)?.JobId;
    public int GetRetryCount(string taskId) => Find(taskId)?.RetryCount ?? 0;

    public void Dispose()
    {
        foreach (var run in _tasks.Values) Remove(run);
    }
}

/// <summary>锁只保护提交、领取、取消和终结的状态切换，不跨越识别或回调。</summary>
internal sealed class TaskRun(ITask task, TaskRun? parent) : IDisposable
{
    public ITask Task { get; } = task;
    public TaskRun? Parent { get; } = parent;
    public DateTime Started { get; } = DateTime.UtcNow;
    public CancellationTokenSource Stop { get; } = new();
    public bool IsStopping => Stop.IsCancellationRequested || Parent?.Stop.IsCancellationRequested == true;
    public string? JobId { get; set; }
    public int RetryCount { get; set; }
    public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool Running { get; set; }
    public bool Dispatched { get; set; }
    public bool Finished { get; private set; }
    public BatchState? Batch { get; set; }
    public ITimer? Deadline { get; set; }

    public bool TryFinish()
    {
        lock (this)
        {
            if (Finished) return false;
            Finished = true;
            return true;
        }
    }

    public void Dispose()
    {
        Deadline?.Dispose();
        Stop.Dispose();
        Completion.TrySetResult();
    }
}
