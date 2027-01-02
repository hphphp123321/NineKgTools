using System.Diagnostics;

namespace NineKgTools.Core.Services.Files;

/// <summary>
/// 一次监听，从开始到断开为止。断开之后那里可能已经是另一个文件夹，同名的不是通知说的那一个，
/// 所以用收到的通知之前，要再看一眼监听着的还是不是 <see cref="Place"/>。
/// </summary>
/// <param name="fault">断开时有结果。</param>
/// <param name="held">编号会给别的文件夹用时才有，见 <see cref="HeldFolder"/>。</param>
internal sealed class Watch(string folderPath, WatchRoot root, TaskCompletionSource<Exception> fault, StorageProbe storage, HeldFolder? held = null)
{
    private volatile WatchedFolder? _place;
    private readonly Lock _gate = new();
    private readonly List<(string? Gone, string? Arrived)> _early = []; // 列完第一层之前收到的通知
    private HashSet<string>? _known; // 第一层应该有哪些：开始监听时列出来的，再按收到的通知增减。还没有列完时为空
    private HashSet<string> _doubtful = []; // 上次核对时，实际的和 _known 对不上的
    private DateTime _settled, _modified; // 文件夹的修改时间：到这时为止的变化都清楚了，上次核对时看到的
    private bool _isSure; // 同一个时间核对过两遍
    private int _notices, _counted; // 收到过几条通知，变化都清楚了的那时有几条
    private (long At, TimeSpan Took) _listing; // 上次核对是什么时候，列了多久
    private long _quietAt; // 见 QuietAt

    public WatchRoot Root => root;
    public TaskCompletionSource<Exception> Fault => fault;

    /// <summary>见 <see cref="StorageProbe.IsShared"/>。</summary>
    public bool IsShared { get; init; }

    /// <summary>见 <see cref="StorageProbe.IsRemote"/>。</summary>
    public bool IsRemote { get; init; }
    public bool IsOver => fault.Task.IsCompleted;

    /// <summary>监听着的是哪个文件夹。订阅之后就会收到通知，列完里面有什么才知道，在这之前为空。</summary>
    public WatchedFolder? Place => _place;

    private readonly TaskCompletionSource _begun = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>已经知道是哪个文件夹，或者没有监听成。</summary>
    public Task Begun => Task.WhenAny(_begun.Task, fault.Task);

    /// <summary>
    /// 知道是哪个文件夹之前收到的通知，按先后攒着，知道了再处理。没有监听成的，不知道说的是哪个文件夹里的，不算数，监听成的那一次会补扫。
    /// </summary>
    public List<(string? Gone, string? Arrived)> Early { get; } = [];

    /// <summary>
    /// 从什么时候起一直看着这个文件夹。存储停顿几秒、里面有变化没有通知时会重新监听，看着的还是同一个，和前面的算一段。
    /// </summary>
    public object Span { get; private set; } = new();

    /// <summary>
    /// 到这一刻为止，第一层的变化都有通知，还没有通知的改名都在它之后。按本机的时钟，往前留了一秒：系统给文件记时间用的时钟十几毫秒才走一格，刚写好的可能记成那么久以前的。
    /// 里面有变化没有通知、重新监听的，接着上一次的算。网络盘的时间是另一台电脑的，没法比，为空。
    /// </summary>
    public DateTime? QuietAt => !IsRemote && Volatile.Read(ref _quietAt) is > TimeSpan.TicksPerSecond and var ticks ? new(ticks - TimeSpan.TicksPerSecond, DateTimeKind.Utc) : null;

    /// <param name="last">上一次监听，看着的也是这个文件夹，中间没有换过别的。不是这样时为空。</param>
    public void Begin(WatchedFolder place, Watch? last)
    {
        if (last != null) (Span, _quietAt) = (last.Span, Volatile.Read(ref last._quietAt));
        _place = place;
        _begun.TrySetResult();
    }

    /// <summary>已经订阅了，也列出了第一层有什么，从现在起的变化都应该有通知。</summary>
    /// <param name="modified">列之前看到的修改时间。这是第一遍，过一会儿再核对一遍才算数。</param>
    /// <param name="listedAt">是什么时候开始列的。</param>
    public void Expect(DateTime modified, IEnumerable<string> entries, DateTime listedAt)
    {
        Volatile.Write(ref _quietAt, listedAt.Ticks);
        lock (_gate)
        {
            (_settled, _modified, _known) = (modified, modified, entries.ToHashSet(SourceDiscovery.PathComparer));
            foreach (var (gone, arrived) in _early) Follow(gone, arrived);
            _early.Clear();
        }
    }

    /// <summary>收到了一条通知。</summary>
    public void Note(string? gone, string? arrived)
    {
        lock (_gate)
        {
            _notices++;
            if (_known == null) _early.Add((gone, arrived));
            else Follow(gone, arrived);
        }
    }

    private void Follow(string? gone, string? arrived)
    {
        if (gone != null) _known!.Remove(gone);
        if (arrived != null) _known!.Add(arrived);
    }

    /// <summary>第一层里和它只有大小写不一样的另一个名字。没有时为空。</summary>
    public string? FindTwin(string entry)
    {
        lock (_gate) return _known?.FirstOrDefault(other => other != entry && string.Equals(other, entry, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>出现的这些里面，有没有和第一层已有的、或者互相之间只有大小写不一样的。</summary>
    public bool HasTwins(IEnumerable<string> arrived)
    {
        var names = arrived.Distinct(StringComparer.Ordinal).ToLookup(name => name, StringComparer.OrdinalIgnoreCase);
        lock (_gate) return _known != null && (names.Any(same => same.Count() > 1) || _known.Any(other => names[other].Any(name => name != other)));
    }

    /// <summary>第一层有过变化，还没有核对过。文件特别多的、很慢的，列一遍就歇得久一点。要访问磁盘，通过 <see cref="StorageProbe"/> 调用。</summary>
    public bool IsChanged()
    {
        var now = DateTime.UtcNow.Ticks;
        if (!_isSure || FileStamp.ReadTime(new DirectoryInfo(folderPath)) != _settled) return Stopwatch.GetElapsedTime(_listing.At) >= _listing.Took * 20;
        Volatile.Write(ref _quietAt, now);
        return false;
    }

    /// <summary>
    /// 第一层有什么变了，系统却没有通知。一种是存储卸载之后马上又挂载上，看上去还是原来那个，监听其实已经失效了。
    /// 另一种是网络盘，在 Linux 和 macOS 上，系统只通知这台电脑自己做的改动。两边可能同时在放，所以要一个个地比，不能因为收到了别的通知就算数。
    /// 每隔几秒看一次，连着两次都对不上的才算，通知可能正在路上。要访问磁盘，通过 <see cref="StorageProbe"/> 调用。
    /// </summary>
    public bool HasUnnoticedChange()
    {
        var (notices, now) = (Volatile.Read(ref _notices), DateTime.UtcNow.Ticks);
        var (modified, startedAt) = (FileStamp.ReadTime(new DirectoryInfo(folderPath)), Stopwatch.GetTimestamp());
        var differing = storage.List(folderPath).ToHashSet(SourceDiscovery.PathComparer);
        _listing = (Stopwatch.GetTimestamp(), Stopwatch.GetElapsedTime(startedAt));
        lock (_gate)
        {
            differing.SymmetricExceptWith(_known!);
            var isUnnoticed = differing.Overlaps(_doubtful);
            // 有的文件系统时间只精确到一两秒，刚看完又有变化，时间也还是一样，所以同一个时间要核对两遍
            if (differing.Count == 0 && modified == _modified)
            {
                IsVague = isUnnoticed = modified != _settled && (_notices == _counted || Place?.IsShared == true);
                (_settled, _isSure, _counted) = (modified, true, notices);
                if (!isUnnoticed) Volatile.Write(ref _quietAt, now);
            }
            (_doubtful, _modified) = (differing, modified);
            return isUnnoticed;
        }
    }

    /// <summary>
    /// 名字都对得上，只有时间变了，又一条通知都没有。可能是互换了名字、换上了同名的，也可能是时间自己会变，什么都没有发生。
    /// 别的电脑也会改的（<see cref="WatchedFolder.IsShared"/>），有通知也说明不了全部，同样算。
    /// </summary>
    public bool IsVague { get; private set; }

    /// <summary>监听着的还是现在这个文件夹。换掉了的，这一次到此为止。要访问磁盘，通过 <see cref="StorageProbe"/> 调用。</summary>
    public bool Check() => IsStillThere() && !IsOver;

    /// <summary>那里还是这一次监听的那个文件夹。监听因为别的原因断了（存储停顿了几秒，系统的缓冲区满了）时也看得出来。</summary>
    public bool IsStillThere()
    {
        try
        {
            if (IsAtPlace()) return root != default || !IsOver; // 系统说不出是哪一个的，断了之后就不知道了
            fault.TrySetResult(new IOException("监控目录不可用或已被替换"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            fault.TrySetResult(ex);
        }
        return false;
    }

    /// <summary>同上，只看，不影响这一次监听。编号会给别的文件夹用的，要能证明还是原来那一个。</summary>
    public bool IsAtPlace()
    {
        var now = storage.ReadRoot(folderPath);
        if (held == null) return now == root;
        if (held.ReadKey() is not { } key) return false; // 已经关掉了，存储断开了
        IsMoved = key != now?.Key;
        IsReplaced = IsMoved && now != null;
        return now == root && key == root.Key;
    }

    /// <summary>最后看到的时候，它不在那里了。之后那里再有的可能是另一个，标识一样也说明不了。</summary>
    public bool IsMoved { get; private set; }

    /// <summary>同上，那里现在的是另一个。</summary>
    public bool IsReplaced { get; private set; }

    /// <summary>不再开着它，之后就证明不了还是不是它了。重新监听的时候要和它比，比过了、那里已经没有了的就要关掉：一直开着的话，别人删掉它之后腾不出名字来，移动硬盘也弹不出去。</summary>
    public void Release() => held?.Dispose();

    /// <summary>断开的时候马上看一眼，已经不在那里了的不再开着它：重新监听之前要等登记过的来源对完，作品多的时候要好几分钟。要访问磁盘，通过 <see cref="StorageProbe"/> 调用。</summary>
    /// <returns>不在那里了，不再开着它。</returns>
    public bool ReleaseIfGone()
    {
        if (held == null || IsAtPlace()) return false;
        Release();
        return true;
    }
}
