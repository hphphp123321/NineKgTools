namespace NineKgTools.Core.Services.Files;

/// <summary>
/// 一次监听，从开始到断开为止。监听的是哪个文件夹、第一层里看过哪些、正在等哪些写完，都是这一次的，重新监听时整个换掉。
/// 收到通知之后要等文件写完，扫描也要一会儿，存储可能恰好在这期间接上或者断开。这时那里已经是另一个文件夹，同名的不是通知说的那一个，
/// 所以用的时候要再看一眼还是不是这一次，不是的留给重新监听之后的补扫。
/// </summary>
/// <param name="fault">断开时有结果。</param>
internal sealed class Watch(string folderPath, WatchRoot root, TaskCompletionSource<Exception> fault, StorageProbe storage)
{
    private readonly Lock _gate = new();
    private HashSet<string>? _seen; // 还没有列出来时为空

    public WatchRoot Root => root;
    public TaskCompletionSource<Exception> Fault => fault;
    public bool IsOver => fault.Task.IsCompleted;

    /// <summary>是哪个文件夹，见 <see cref="FileIdentity"/>。</summary>
    public string? Identity { get; set; }

    public FileStabilityChecker StabilityChecker { get; } = new(storage);

    /// <summary>监听着的还是现在这个文件夹。换掉了的，这一次到此为止。要访问磁盘，通过 <see cref="StorageProbe"/> 调用。</summary>
    public bool Check()
    {
        try
        {
            if (WatchRoot.Read(folderPath) == root) return !IsOver;
            fault.TrySetResult(new IOException("监控目录不可用或已被替换"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            fault.TrySetResult(ex);
        }
        return false;
    }

    /// <summary>第一层里看过的。</summary>
    public IReadOnlyCollection<string> Seen { get { lock (_gate) return _seen?.ToArray() ?? []; } }

    public void Remember(HashSet<string> seen) { lock (_gate) _seen = seen; }

    /// <summary>
    /// 第一层里的这个文件夹早就看过，不是后来放进来的。分不清的也算看过。
    /// 早就在那里又不像作品的，多半是按年份、社团整理的架子。后来放进来的一般就是一部作品，媒体文件都在下一层的（分成几张碟、几季）也要收。
    /// </summary>
    public bool HasSeen(string path) { lock (_gate) return _seen?.Contains(path) != false; }

    /// <summary>看过了，收下了或者决定不收。只记第一层的。</summary>
    public void MarkSeen(string path)
    {
        if (!SourceDiscovery.PathComparer.Equals(Path.GetDirectoryName(path), folderPath)) return;
        lock (_gate) _seen?.Add(path);
    }

    /// <summary>已经不在了，再出现的是另一个。</summary>
    public void Forget(string path) { lock (_gate) _seen?.Remove(path); }
}
