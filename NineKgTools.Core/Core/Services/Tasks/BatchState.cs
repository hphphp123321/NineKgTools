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
    private readonly Lock _gate = new();

    public int Successes { get; private set; }
    public int Failures { get; private set; }
    public int Cancelled { get; private set; }
    public int Finished => Successes + Failures + Cancelled;

    public List<TaskResult>? Record(TaskResult? child)
    {
        lock (_gate)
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
            }

            if (!_dispatched || _remaining.Count != 0) return null;
            _completed = true;
            return _results;
        }
    }
}
