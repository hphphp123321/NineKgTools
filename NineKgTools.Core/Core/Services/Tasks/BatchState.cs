using NineKgTools.Core.Models.Tasks;

namespace NineKgTools.Core.Services.Tasks;

/// <summary>
/// 所有 ID 在首次派发前登记。最后一个子任务可能先于派发返回，两者中后到的一方负责汇总。
/// </summary>
internal sealed class BatchState(IEnumerable<string> ids)
{
    private readonly HashSet<string> _remaining = new(ids);
    private readonly List<TaskResult> _results = [];
    private bool _dispatched;
    private bool _completed;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public int Successes { get; private set; }
    public int Failures { get; private set; }
    public int Cancelled { get; private set; }
    public int Finished => Successes + Failures + Cancelled;

    // 串行调用同一批次的回调，避免并发修改批次内的文件列表。
    public async Task<List<TaskResult>?> RecordAsync(TaskResult? child, Func<TaskResult, Task> onChild)
    {
        await _gate.WaitAsync();
        try
        {
            if (_completed) return null;
            if (child == null)
            {
                _dispatched = true;
            }
            else
            {
                if (!_remaining.Remove(child.TaskId)) return null;
                _results.Add(child);
                if (child.Success) Successes++;
                else if (child.Cancelled) Cancelled++;
                else Failures++;
                await onChild(child);
            }

            if (!_dispatched || _remaining.Count != 0) return null;
            _completed = true;
            return _results;
        }
        finally
        {
            _gate.Release();
        }
    }
}
