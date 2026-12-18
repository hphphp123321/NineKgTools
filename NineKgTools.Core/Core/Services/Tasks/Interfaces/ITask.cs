using NineKgTools.Core.Models.Tasks;

namespace NineKgTools.Core.Services.Tasks.Interfaces;

/// <summary>派发和进度记录共享的任务信息。</summary>
public interface ITask
{
    string TaskId { get; }
    string TaskName { get; }
    TaskType TaskType { get; }
    string? Description { get; }
    TaskPriority Priority { get; }
    string? ParentTaskId { get; set; }
    bool ValidateParameters();
}

/// <summary>可交由工作线程执行或立即执行的单项任务。</summary>
public interface IExecutableTask : ITask
{
    Task<TaskResult> ExecuteAsync(IProgressReporter progressReporter, CancellationToken cancellationToken = default);
}
