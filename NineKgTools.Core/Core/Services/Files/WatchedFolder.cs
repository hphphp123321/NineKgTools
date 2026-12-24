namespace NineKgTools.Core.Services.Files;

/// <summary>放进来的一个文件或文件夹，等它写完之后识别。</summary>
/// <param name="Since">扫描和核对改名找到的，从开始看磁盘之前算起，见 <see cref="FilesService.IdentifyDiscoveredAsync"/>。刚放进来的为空。</param>
/// <param name="MayBeOld">可能早就在那里，见 <see cref="WatchedFolder.HasSeen"/>。</param>
internal sealed record Arrival(string Path, long? Since, bool MayBeOld);

/// <summary>
/// 监视的位置上实际的那一个文件夹。存储断开时露出来的挂载点是另一个，接回来的还是原来那一个，见 <see cref="FolderMonitor.IsSameFolder"/>。
/// 第一层里看过哪些、正在等哪些写完都归它，不跟着监听走：断开几秒又好了的接着等。
/// 换成了别的文件夹时，还没有结论的先记在这里，等它回来再看，那里同名的不是同一个。
/// </summary>
internal sealed class WatchedFolder(string path, StorageProbe storage)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Arrival> _left = new(SourceDiscovery.PathComparer);
    private HashSet<string>? _seen; // 还没有监听过时为空
    private readonly HashSet<string> _taken = new(SourceDiscovery.PathComparer); // 看过的里面当作作品收下了的

    public FileStabilityChecker StabilityChecker { get; } = new(storage);

    /// <summary>是哪个文件夹，见 <see cref="FileIdentity"/>。</summary>
    public string? Identity { get; private set; }

    /// <summary>监听过。一直没能监听的不知道里面有过什么。</summary>
    public bool IsKnown { get { lock (_gate) return _seen != null; } }

    /// <summary>第一层里看过的。</summary>
    public IReadOnlyCollection<string> Seen { get { lock (_gate) return _seen?.ToArray() ?? []; } }

    /// <summary>开始监听时里面有哪些是看过的。</summary>
    public void Remember(string? identity, HashSet<string> seen)
    {
        lock (_gate)
        {
            (Identity, _seen) = (identity, seen);
            _taken.IntersectWith(seen);
        }
    }

    /// <summary>
    /// 第一层里的这个文件夹早就看过，不是后来放进来的。分不清的也算看过。
    /// 早就在那里又不像作品的，多半是按年份、社团整理的架子。后来放进来的一般就是一部作品，媒体文件都在下一层的（分成几张碟、几季）也要收。
    /// </summary>
    public bool HasSeen(string entry) { lock (_gate) return _seen?.Contains(entry) != false; }

    /// <summary>看过了。只记第一层的。</summary>
    /// <param name="isTaken">当作作品收下了。</param>
    public void MarkSeen(string entry, bool isTaken)
    {
        if (!SourceDiscovery.PathComparer.Equals(Path.GetDirectoryName(entry), path)) return;
        lock (_gate)
        {
            if (_seen == null) return;
            _seen.Add(entry);
            if (isTaken) _taken.Add(entry);
        }
    }

    /// <summary>
    /// 不在了，再出现的是另一个。架子改了名还是那个架子。收下了的换了名字要再看一次：识别任务可能还在排队，没有登记过，记录跟不过去。
    /// </summary>
    public void Forget(string gone, string? renamed)
    {
        lock (_gate)
            if (_seen != null) Follow(_seen, gone, _taken.Remove(gone) ? null : renamed);
    }

    /// <summary>第一层的内容按收到的通知更新。</summary>
    public static void Follow(HashSet<string> entries, string gone, string? renamed)
    {
        if (entries.Remove(gone) && renamed != null) entries.Add(renamed);
    }

    /// <summary>还没有结论，等它回来再看。</summary>
    public void Leave(Arrival arrival) { lock (_gate) _left[arrival.Path] = arrival; }

    /// <summary>上次离开时还没有结论的。</summary>
    public Arrival[] TakeLeft()
    {
        lock (_gate)
        {
            var left = _left.Values.ToArray();
            _left.Clear();
            return left;
        }
    }
}
