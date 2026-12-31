using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using NineKgTools.Core.Models.Media.Source;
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
    internal sealed record Dismissal(string Path, SourceService.SeenSource Source, long Moment, long LookedAt)
    {
        /// <summary>只丢弃了候选，来源留在待识别列表里。</summary>
        public bool IsDiscard => Source is { HasPending: true, IsImported: false };

        /// <summary>登记它之前看到的是什么。不知道时为空，见 <see cref="FindSight"/>。</summary>
        public Sight? Sight { get; init; }
    }

    /// <summary>在这个时刻之后，用户在这个位置上移除过来源、移除过作品，或者丢弃过候选。只看写法一样的，别的写法见 <see cref="SourceService.IsDismissedSinceAsync"/>。</summary>
    internal bool IsDismissedSince(string path, long moment) => FindDismissed(path)?.Moment > moment;

    /// <summary>在这个时刻之后，用户移除、丢弃过这一条，不管那时它叫什么。</summary>
    internal bool IsDismissed(int sourceId, long moment) => _dismissals.Values.Any(others => others.Any(removed => removed.Source.Id == sourceId && removed.Moment > moment));

    /// <summary>在这个时刻之后移除过的里面，只有大小写和它不一样的。可能是同一个位置，也可能是旁边的另一个。</summary>
    internal IEnumerable<Dismissal> FindOtherDismissals(string path, long moment)
    {
        var key = Normalize(path);
        return _dismissals.GetValueOrDefault(key, []).Where(removed => removed.Moment > moment && removed.Path != key);
    }

    /// <summary>
    /// 在这个时刻之后这里又移除过。那之前移除的已经到磁盘上看过是不是同一个位置，这一次是占着库的时候看的，不能再去看磁盘，所以只有大小写不一样的看标识，说不清的也算。
    /// </summary>
    /// <param name="identity">现在在这里的是哪一个。</param>
    internal bool IsDismissedAgain(string path, long moment, string? identity) => Normalize(path) is var key && _dismissals.GetValueOrDefault(key, [])
        .Any(removed => removed.Moment > moment && (removed.Path == key || !FileIdentity.IsSurelyAnother(SeenFile.ReadIdentity(removed.Source.FileKey), identity)));

    /// <summary>
    /// 请求识别之后，用户移除、丢弃过它，那时它叫别的名字，照现在的名字找不到：这次识别用过的名字上的，还有认得出就是它的，识别的时候可能改过几次名。
    /// 用过的名字上后来又放进来过另一个的，说的不是它。请求之前就登记在别处的也不算：那里早就没有它了，用户清理的是一条旧的，或者是从另一个位置看到的同一个文件。
    /// </summary>
    /// <param name="own">刚写进去的是哪一条，它自己的不算。</param>
    /// <param name="isGone">见 <see cref="Sight.IsSameAs"/>。</param>
    /// <returns>最后的那一次，没有时为空。</returns>
    internal Dismissal? FindDismissedElsewhere(Sight sight, int own = 0, bool isGone = false)
    {
        var (since, now) = (sight.Trail.Since, Normalize(sight.Place));
        return sight.Trail.Places.SkipLast(1).Select(FindDismissed).OfType<Dismissal>().Where(removed => removed.Source.FileKey is not { } seen || SeenFile.IsLike(seen, sight.FileKey))
            .Concat(_dismissals.Values.SelectMany(others => others).Where(removed => removed.Path != now && removed.Sight is { } its && its.Moment > since && its.IsSameAs(sight, isGone)))
            .Where(removed => removed.Moment > since && removed.Source.Id != own).MaxBy(removed => removed.Moment);
    }

    private readonly ConcurrentDictionary<int, Saved> _saved = new();

    /// <param name="Key">是哪个文件，见 <see cref="FileIdentity.GetKey"/>。</param>
    /// <param name="Size">里面最大的那个文件有多大。</param>
    private sealed record Saved(long Moment, string? Key, string? Folder, long? Size)
    {
        public Sight? Sight { get; init; }
    }

    /// <summary>刚刚登记的，或者有了候选、入了库的一条来源。在提交之前调用，这样看得到那一条的，也看得到这里记着的。只在内存里，这次运行之前就有的不知道。</summary>
    /// <param name="sight">登记之前看到的是什么。没有再去看过的（用户改了库里的候选）照上一次的。</param>
    internal void RecordSaved(MediaSource source, Sight? sight) => _saved[source.Id] =
        Describe(Tick(), source.FullPath, SeenFile.ReadIdentity(source.FileKey), source.FileKey) with { Sight = sight?.Trim() ?? FindSight(source.Id) };

    /// <summary>这一条现在记着的，之后候选又照原样放回去的时候再照它记下。</summary>
    /// <returns>给的是放回去之后的编号。</returns>
    internal Action<int> KeepSaved(int sourceId) => _saved.GetValueOrDefault(sourceId) is { } saved ? id => _saved[id] = saved : ForgetSaved;

    /// <summary>刚刚登记的又放了回去，和这次运行之前就有的一样。</summary>
    internal void ForgetSaved(int sourceId) => _saved.TryRemove(sourceId, out _);

    /// <summary>登记这一条之前看到的是什么。不知道时为空。</summary>
    internal Sight? FindSight(int sourceId) => _saved.GetValueOrDefault(sourceId)?.Sight;

    private static Saved Describe(long moment, string path, string? identity, string? seen) => new(moment, FileIdentity.GetKey(identity), Path.GetDirectoryName(path), SeenFile.ReadLargest(seen)?.File.Stamp?.Size);

    /// <summary>在这个时刻之后写进库里的，见 <see cref="RecordSaved"/>。</summary>
    internal bool IsSavedSince(int sourceId, long moment) => _saved.TryGetValue(sourceId, out var saved) && saved.Moment > moment;

    /// <summary>同上，可能和 <paramref name="path"/> 是同一个文件的，都要再逐个核对。标识能证明的按标识找，在哪个文件夹里都算。证明不了的找同一个文件夹里一样大的。</summary>
    /// <param name="identity">它现在的标识。</param>
    /// <param name="seen">它的内容，见 <see cref="MediaSource.FileKey"/>。</param>
    internal IEnumerable<int> FindSavedSince(long moment, string path, string? identity, string? seen)
    {
        var (it, isProof) = (Describe(moment, path, identity, seen), FileIdentity.IsProof(identity));
        return _saved.Where(saved => saved.Value is var other && other.Moment > moment && (isProof ? other.Key == it.Key : other.Size == it.Size && string.Equals(other.Folder, it.Folder, StringComparison.OrdinalIgnoreCase))).Select(saved => saved.Key);
    }

    private readonly ConcurrentDictionary<string, (long Moment, string? Refused, string? Found)[]> _replaced = new(PathComparer);

    /// <summary>
    /// 看出这个位置上换过，没有入库，或者没有识别。候选上也记着，这里另外记一份，只在内存里：还没有登记过的只打开在几个窗口里，没有候选可以记。
    /// 几个窗口里说的可能不是同一份，先后看出来的都记着。看出来的时候先记一笔，看清楚现在是什么了再换成新的。
    /// </summary>
    /// <param name="refused">说的是哪个文件。</param>
    /// <param name="found">那时在这里的是什么，没有看清的为空。</param>
    /// <param name="moment">什么时候看出来的。</param>
    internal void RecordReplaced(MediaSource refused, string? found, long moment)
    {
        var it = (Moment: moment, Refused: SeenFile.Trust(refused.FileKey), found);
        _replaced.AddOrUpdate(Normalize(refused.FullPath), _ => [it], (_, others) => [.. others.Where(one => one.Refused != it.Refused), it]);
    }

    /// <summary>
    /// 这一份是在看出换过之前就看好的，那时在这里的又不是它，也要整个都一样才算，见 <see cref="SeenFile.Distrust"/>：窗口可能早就打开了，任务可能早就读好了文件。之后才去看的说的是那时的样子，不受影响。
    /// </summary>
    /// <param name="moment">什么时候看的，见 <see cref="FindMoment"/>。</param>
    internal string? KeepDoubt(string path, string? seen, long moment)
    {
        var (here, identity) = (Normalize(path), SeenFile.ReadIdentity(seen));
        return _replaced.Any(place => place.Value.Any(one => one.Moment > moment && IsHere(place.Key, one.Refused) && SeenFile.IsAlsoReplaced(seen, one.Refused, one.Found))) ? SeenFile.Distrust(seen) : seen;

        // 标识证明得了说的是同一个的，那时叫别的名字也算
        bool IsHere(string there, string? refused) => PathComparer.Equals(there, here) || FileIdentity.IsSurelySame(identity, SeenFile.ReadIdentity(refused));
    }

    /// <summary>正在入库的，最后一次核对之后别的窗口里才看出这里换过，同上。核对的时候还不知道，没有整个都比。</summary>
    /// <returns>要整个都和它一样才算。没有新看出来的、本来就是整个都比的为空。</returns>
    internal string? FindDoubt(string path, string? seen, FilesService.Look? look) =>
        look != null && !SeenFile.HasToBeWhole(seen) && KeepDoubt(path, seen, look.Moment) is var doubted && SeenFile.HasToBeWhole(doubted) ? doubted : null;

    /// <summary>同上，已经写进库里、正要核对还是不是它的。标识证明不了的只能照当时的名字找，所以改名、跟到新的名字上之前先看。</summary>
    internal SavedSource KeepDoubt(SavedSource own, string path) => FindDoubt(path, own.Seen, own.Replaced) is { } doubted ? own with { Replaced = own.Replaced! with { Whole = doubted } } : own;

    /// <summary>这一份是什么时候看的。从候选打开的不知道，照它登记的时候算。没有记过是哪些文件的，入库的时候照现在有的比，就是现在。</summary>
    internal long FindMoment(MediaSource source) => source.FileKey == null ? Tick() : source.Sight?.Moment ?? _saved.GetValueOrDefault(source.Id)?.Moment ?? 0;

    private readonly ConcurrentDictionary<int, (PendingRevision Pending, Worth Worth)> _identified = new();

    /// <summary>识别出来的候选，用户还没有动过。只在内存里，程序重新启动之后都当作用户填过的。</summary>
    /// <param name="isAutomatic">后台自己识别的，不是用户点的。</param>
    internal void RecordIdentified(PendingRevision pending, bool isAutomatic) => _identified[pending.Id] = (pending, isAutomatic ? Worth.Automatic : Worth.Requested);

    /// <summary>一个候选有多要紧。识别出来之后用户又改过、改选过的，版本就不一样了，和他自己填的一样。</summary>
    internal Worth WorthOf(PendingRevision? pending) => pending == null ? Worth.Blank : _identified.TryGetValue(pending.Id, out var identified) && identified.Pending == pending ? identified.Worth : Worth.Since;

    /// <summary>后台识别的候选，用户还没有动过。他自己点的识别可以换掉它。</summary>
    internal bool IsAutomatic(PendingRevision? pending) => WorthOf(pending) == Worth.Automatic;

    /// <summary>记下一个时刻，之前的都比它早，之后的都比它晚。</summary>
    internal long Tick() => Interlocked.Increment(ref _moment);

    /// <summary>为了识别、添加去看过这个位置，登记下来的是那时看到的。</summary>
    /// <param name="moment">去看之前的 <see cref="Tick"/>。</param>
    internal void RecordLook(string path, long moment) => _looks[Normalize(path)] = moment;

    /// <summary>在这个时刻之后去看过，见 <see cref="RecordLook"/>。</summary>
    internal bool IsLookedAtSince(string path, long moment) => _looks.GetValueOrDefault(Normalize(path)) > moment;

    /// <summary>用户点了识别，在后台看那时那里是什么，同时最多看两个：一次点了很多个的，不能把慢的存储占满。</summary>
    internal SemaphoreSlim Looking { get; } = new(2);

    private readonly ConcurrentDictionary<string, long> _requests = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>用户点了识别、打开了手动添加，见 <see cref="IsRequestedBeside"/>。</summary>
    internal void RecordRequest(string path) => _requests[Path.GetDirectoryName(Normalize(path)) ?? ""] = Environment.TickCount64;

    /// <summary>
    /// 用户刚刚识别过同一个文件夹里的。这时后台识别的也取内容的样本：存储不提供标识的时候，他的那一个改了名，别的放到了它的位置上，要靠样本才分得清，两首歌可能碰巧一样长。
    /// 平时不取，扫描一遍有几千部，见 <see cref="ContentPrint.ReadBrief"/>。
    /// </summary>
    internal bool IsRequestedBeside(string path) => _requests.TryGetValue(Path.GetDirectoryName(Normalize(path)) ?? "", out var at) && Environment.TickCount64 - at < 10 * 60 * 1000;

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
        var removed = new Dismissal(key, source, Tick(), _looks.GetValueOrDefault(key)) { Sight = FindSight(source.Id) };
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
