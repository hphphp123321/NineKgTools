using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using NineKgTools.Core.Services.Source;

namespace NineKgTools.Core.Services.Files;

/// <summary>扫描和监控共用同一路径的识别窗口。后到的任务在前一次写入结束后重读库中状态。</summary>
public sealed class SourceDiscovery
{
    /// <summary>
    /// 路径逐字比较，和库里一样。只有大小写不一样的是不是同一个位置，光看路径说不准：Windows 和 macOS 默认不区分，可是 Windows 上能单独给一个文件夹启用区分，移动硬盘和网络盘也各不相同。
    /// 所以都到磁盘上看，见 <see cref="SourceService.UseKnownSpellingAsync"/> 和 <see cref="SourceService.FindSamePlaceAsync(string, CancellationToken)"/>。
    /// </summary>
    internal static StringComparer PathComparer => StringComparer.Ordinal;

    internal static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private readonly ConcurrentDictionary<string, TaskCompletionSource> _active = new(PathComparer);

    private readonly ConcurrentDictionary<string, long> _looks = new(PathComparer);
    private readonly ConcurrentDictionary<string, Dismissal[]> _dismissals = new(StringComparer.OrdinalIgnoreCase); // 只有大小写不一样的放在一起，各是各的
    private readonly ConcurrentDictionary<string, (long Moment, string Query)> _asked = new(PathComparer);
    private long _moment;

    /// <summary>正在监视的文件夹里还没有处理完的改名，由 <see cref="MonitorService"/> 提供。登记新的来源之前要核对，见 <see cref="SourceService.FindBeingRenamedAsync(IEnumerable{string}, CancellationToken)"/>。</summary>
    internal Func<IEnumerable<Renaming>> FindRenamings { get; set; } = () => [];

    /// <summary>现在的时刻，接受请求时记下来，之后用 <see cref="IsDismissedSince"/> 比较。只在内存里，排队的任务也只在内存里。</summary>
    internal long Now => Interlocked.Read(ref _moment);

    /// <summary>用户移除、丢弃过的一个位置。</summary>
    /// <param name="Source">移除的那一条，那时登记的是哪个文件。</param>
    /// <param name="Moment">什么时候，见 <see cref="Tick"/>。</param>
    /// <param name="LookedAt">登记它的时候什么时候去看的，这次运行之前就登记了的为 0。</param>
    internal sealed record Dismissal(string Path, SourceService.SeenSource Source, long Moment, long LookedAt);

    /// <summary>在这个时刻之后，用户在这个位置上移除过来源、移除过作品，或者丢弃过候选。只看写法一样的，别的写法见 <see cref="SourceService.IsDismissedSinceAsync"/>。</summary>
    internal bool IsDismissedSince(string path, long moment) => FindDismissed(path)?.Moment > moment;

    /// <summary>在这个时刻之后移除过的里面，只有大小写和它不一样的。可能是同一个位置，也可能是旁边的另一个。</summary>
    internal IEnumerable<Dismissal> FindOtherDismissals(string path, long moment)
    {
        var key = Normalize(path);
        return _dismissals.GetValueOrDefault(key, []).Where(removed => removed.Moment > moment && removed.Path != key);
    }

    /// <summary>记下一个时刻，之前的都比它早，之后的都比它晚。</summary>
    internal long Tick() => Interlocked.Increment(ref _moment);

    /// <summary>为了识别、添加去看过这个位置，登记下来的是那时看到的。</summary>
    /// <param name="moment">去看之前的 <see cref="Tick"/>。</param>
    internal void RecordLook(string path, long moment) => _looks[Normalize(path)] = moment;

    /// <summary>在这个时刻之后去看过，见 <see cref="RecordLook"/>。</summary>
    internal bool IsLookedAtSince(string path, long moment) => _looks.GetValueOrDefault(Normalize(path)) > moment;

    /// <summary>用户移除、丢弃的那一个，没有移除过的为空。</summary>
    internal Dismissal? FindDismissed(string path)
    {
        var key = Normalize(path);
        return _dismissals.GetValueOrDefault(key, []).FirstOrDefault(removed => removed.Path == key);
    }

    /// <param name="source">移除的那一条。</param>
    internal void RecordDismissal(SourceService.SeenSource source)
    {
        var key = Normalize(source.FullPath);
        var removed = new Dismissal(key, source, Tick(), _looks.GetValueOrDefault(key));
        _dismissals.AddOrUpdate(key, [removed], (_, others) => [.. others.Where(other => other.Path != key), removed]);
    }

    /// <summary>这个时刻之后，已经为这个来源问过站点，确实没有匹配。扫描和监控可能同时发现同一个，后轮到的不用再问一遍。</summary>
    /// <param name="query">是哪一类、里面有什么、怎么问的。变过的要重新问。</param>
    internal bool IsAskedSince(string path, string query, long moment) => _asked.TryGetValue(Normalize(path), out var asked) && asked.Moment > moment && asked.Query == Digest(query);

    internal void RecordAsked(string path, string query) => _asked[Normalize(path)] = (Tick(), Digest(query));

    // 作品可能有几千部，全都记下来很长
    private static string Digest(string query) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(query)));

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
