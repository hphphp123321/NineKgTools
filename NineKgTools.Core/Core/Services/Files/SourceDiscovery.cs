using System.Collections.Concurrent;

namespace NineKgTools.Core.Services.Files;

/// <summary>扫描和监控共用同一路径的识别窗口。后到的任务在前一次写入结束后重读库中状态。</summary>
public sealed class SourceDiscovery
{
    internal static StringComparer PathComparer { get; } =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private readonly ConcurrentDictionary<string, TaskCompletionSource> _active = new(PathComparer);

    private readonly ConcurrentDictionary<string, int> _dismissals = new(PathComparer);

    /// <summary>用户在这个位置上移除来源、移除作品、丢弃候选，一共有过几次。只记在内存里，排队的任务也只在内存里。</summary>
    internal int CountDismissals(string path) => _dismissals.GetValueOrDefault(Normalize(path));

    internal void RecordDismissal(string path) => _dismissals.AddOrUpdate(Normalize(path), 1, (_, count) => count + 1);

    internal async Task<T> RunAsync<T>(string path, Func<Task<T>> identifyAndSave, CancellationToken ct)
    {
        var key = Normalize(path);
        var mine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var owner = _active.GetOrAdd(key, mine);
            if (owner == mine) break;
            await owner.Task.WaitAsync(ct).ConfigureAwait(false);
        }

        try
        {
            ct.ThrowIfCancellationRequested();
            return await identifyAndSave().ConfigureAwait(false);
        }
        finally
        {
            _active.TryRemove(key, out _);
            mine.SetResult();
        }
    }
}
