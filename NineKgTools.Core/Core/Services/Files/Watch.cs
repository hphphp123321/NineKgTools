namespace NineKgTools.Core.Services.Files;

/// <summary>
/// 一次监听，从开始到断开为止。断开之后那里可能已经是另一个文件夹，同名的不是通知说的那一个，
/// 所以用收到的通知之前，要再看一眼监听着的还是不是 <see cref="Place"/>。
/// </summary>
/// <param name="fault">断开时有结果。</param>
internal sealed class Watch(string folderPath, WatchRoot root, TaskCompletionSource<Exception> fault)
{
    private readonly TaskCompletionSource<WatchedFolder?> _begun = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DateTime _modified; // 上次看的时候，第一层最近一次变化的时间
    private int _notices, _counted; // 收到过几条通知，上次看的时候有几条
    private bool _isDoubtful; // 上次看的时候有变化，通知还没有到

    public WatchRoot Root => root;
    public TaskCompletionSource<Exception> Fault => fault;
    public bool IsOver => fault.Task.IsCompleted;

    /// <summary>监听着的是哪个文件夹。订阅之后就会收到通知，列完里面有什么才知道，在这之前为空。</summary>
    public WatchedFolder? Place => _begun.Task.IsCompleted ? _begun.Task.Result : null;

    /// <summary>知道是哪个文件夹之前，已经收到过的删除和改名。</summary>
    public List<(string Gone, string? Renamed)> Early { get; } = [];

    /// <summary>等到知道是哪个文件夹。没能开始的为空。</summary>
    public Task<WatchedFolder?> WhenBegun => _begun.Task;

    public void Begin(WatchedFolder place) => _begun.TrySetResult(place);

    /// <summary>没能开始，或者没有人要了。</summary>
    public void Abandon() => _begun.TrySetResult(null);

    /// <summary>已经订阅了，从现在起的变化都应该有通知。</summary>
    public void StartCounting() => _modified = Directory.GetLastWriteTimeUtc(folderPath);

    /// <summary>收到了一条通知。</summary>
    public void Count() => Interlocked.Increment(ref _notices);

    /// <summary>
    /// 第一层有过变化，系统却没有通知。一种是存储卸载之后马上又挂载上，看上去还是原来那个，监听其实已经失效了。
    /// 另一种是网络盘，在 Linux 和 macOS 上，系统只通知这台电脑自己做的改动。
    /// 每隔几秒看一次，连着两次都这样才算，通知可能正在路上。要访问磁盘，通过 <see cref="StorageProbe"/> 调用。
    /// </summary>
    public bool HasUnnoticedChange()
    {
        var (modified, notices) = (Directory.GetLastWriteTimeUtc(folderPath), Volatile.Read(ref _notices));
        var isUnnoticed = _isDoubtful && notices == _counted;
        (_isDoubtful, _modified, _counted) = (modified != _modified && notices == _counted, modified, notices);
        return isUnnoticed;
    }

    /// <summary>监听着的还是现在这个文件夹。换掉了的，这一次到此为止。要访问磁盘，通过 <see cref="StorageProbe"/> 调用。</summary>
    public bool Check() => IsStillThere() && !IsOver;

    /// <summary>那里还是这一次监听的那个文件夹。监听因为别的原因断了（存储停顿了几秒，系统的缓冲区满了）时也看得出来。</summary>
    public bool IsStillThere()
    {
        try
        {
            if (WatchRoot.Read(folderPath) is { } now && now == root) return now != default || !IsOver; // 系统说不出是哪一个的，断了之后就不知道了
            fault.TrySetResult(new IOException("监控目录不可用或已被替换"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            fault.TrySetResult(ex);
        }
        return false;
    }
}
