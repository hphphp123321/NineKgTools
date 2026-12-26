using Serilog;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>
/// 在别的系统上照 macOS 的样子通知。那里的标记按文件累计，几条合在一起说，.NET 再按现在有没有这个文件去猜：
/// 从外面移进来盖住同名的，说成自己改成了自己；在里面改名盖住的，除了改名还会再说一次新增；接着写、改了属性的，也再说一次新增；只改了大小写的，说成两个新增。
/// 移进来的一直带着改过名的标记，之后接着写时，说法可能和盖住同名的一样。
/// </summary>
internal sealed class LooseWatcher : FileSystemWatcher
{
    private readonly FileSystemWatcher _system;
    private readonly Dictionary<string, bool> _names; // 第一层现在有的，是不是移进来的
    private readonly Lock _gate = new();
    private readonly ManualResetEventSlim _go = new(true);
    private FileSystemEventArgs? _gone; // 说是没有了，按这个名字却还找得到。后面一定还有一条，等它来了再说

    public LooseWatcher(string folder) : base(folder, "没有叫这个名字的") // 自己不听，只转告
    {
        _system = new(folder) { NotifyFilter = NotifyFilters.DirectoryName | NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.Attributes };
        _names = Directory.EnumerateFileSystemEntries(folder).ToDictionary(entry => System.IO.Path.GetFileName(entry), _ => false);
        _system.Created += (_, e) =>
        {
            TellGone();
            if (Add(e.Name!, isMoved: false)) OnCreated(e);
            else RenameToItself(e.Name!);
        };
        _system.Changed += (_, e) =>
        {
            TellGone();
            if (!File.Exists(e.FullPath)) return;
            bool isMoved;
            lock (_gate) isMoved = _names.GetValueOrDefault(e.Name!);
            if (isMoved) RenameToItself(e.Name!);
            else Create(e.Name!);
        };
        _system.Deleted += (_, e) => Lose(e);
        _system.Renamed += (_, e) =>
        {
            // NTFS 上只改大小写、盖住同名的，都先说那个名字没有了，再说改了名。那里不会说没有了
            if (_gone?.Name is { } gone && (gone == e.OldName || gone == e.Name)) _gone = null;
            TellGone();
            _go.Wait();
            lock (_gate) _names.Remove(e.OldName!);
            // 只改了大小写时，那里两种写法都找得到，不在同一批里的就说成两个新增
            if (string.Equals(e.OldName, e.Name, StringComparison.OrdinalIgnoreCase))
            {
                Add(e.Name!, isMoved: true);
                Create(e.OldName!);
                Create(e.Name!);
                return;
            }
            OnRenamed(e);
            if (!Add(e.Name!, isMoved: true)) Create(e.Name!);
        };
        _system.Error += (_, e) => OnError(e);
        _system.EnableRaisingEvents = true;
    }

    /// <summary>改名的通知先扣着，来得慢的时候就是这样。</summary>
    public void Hold() => _go.Reset();
    public void Continue() => _go.Set();

    /// <summary>说一个文件自己改成了自己。</summary>
    public void RenameToItself(string name)
    {
        Log.Debug("测试：说它自己改成了自己 {Path}", System.IO.Path.Combine(Path, name));
        OnRenamed(new(WatcherChangeTypes.Renamed, Path, name, name));
    }

    private void Lose(FileSystemEventArgs e)
    {
        TellGone();
        _gone = e;
        if (!System.IO.Path.Exists(e.FullPath)) TellGone();
    }

    private void TellGone()
    {
        if (_gone is not { } gone) return;
        _gone = null;
        lock (_gate) _names.Remove(gone.Name!);
        OnDeleted(gone);
    }

    private void Create(string name) => OnCreated(new(WatcherChangeTypes.Created, Path, name));

    /// <returns>没有盖住别的。</returns>
    private bool Add(string name, bool isMoved)
    {
        lock (_gate)
        {
            if (_names.TryAdd(name, isMoved)) return true;
            _names[name] = true;
            return false;
        }
    }

    protected override void Dispose(bool disposing)
    {
        _go.Set();
        if (disposing) _system.Dispose();
        base.Dispose(disposing);
    }
}
