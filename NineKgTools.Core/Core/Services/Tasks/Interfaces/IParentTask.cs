using NineKgTools.Core.Models.Tasks;

namespace NineKgTools.Core.Services.Tasks.Interfaces;

/// <summary>批次负责生成子任务和处理最终结果。调度器负责派发、计数和取消。</summary>
public interface IParentTask : ITask
{
    Task<List<IExecutableTask>> CreateChildTasksAsync(CancellationToken cancellationToken = default);
    Task OnAllChildTasksCompletedAsync(List<TaskResult> childResults);
}
