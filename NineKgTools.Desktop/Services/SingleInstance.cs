using Microsoft.Win32.SafeHandles;

namespace NineKgTools.Desktop.Services;

/// <summary>
/// 单实例锁。持有期间，后来的进程拿不到锁，只能把命令转发过来然后退出：
/// - Windows → 命名互斥量，范围是当前用户的登录会话，不区分数据目录
/// - macOS / Linux → 独占打开数据目录里的锁文件，范围是这个目录，不区分会话
///
/// 两种锁都由系统在进程结束时释放，崩溃或被强制结束后不需要清理。
/// <see cref="IpcService.PipeName"/> 的范围要和这里保持一致，否则命令会送错实例。
/// </summary>
internal sealed class SingleInstance : IDisposable
{
    // 退出时保留这个文件。删掉再重建的话，两个进程可能各自锁住一个同名文件。
    internal const string LockFileName = ".instance.lock";

    private readonly Mutex? _mutex;
    private readonly SafeFileHandle? _file;

    private SingleInstance(Mutex mutex)
    {
        _mutex = mutex;
        IsEnforced = true;
    }

    private SingleInstance(SafeFileHandle file, bool isEnforced)
    {
        _file = file;
        IsEnforced = isEnforced;
    }

    /// <summary>锁是否真的能挡住别的进程。数据目录所在的文件系统不支持文件锁时为 false。</summary>
    public bool IsEnforced { get; }

    /// <summary>已有实例时返回 null。目录不可写等其他错误照常抛出，不能误当成已有实例。</summary>
    public static SingleInstance? TryAcquire(string dataDir)
    {
        if (OperatingSystem.IsWindows())
        {
            var mutex = new Mutex(initiallyOwned: true, $@"Local\NineKgTools.Desktop.{Environment.UserName}",
                out var isNewInstance);
            if (isNewInstance) return new SingleInstance(mutex);
            mutex.Dispose();
            return null;
        }

        // 这里不用命名互斥量：Local\ 只在同一个会话（getsid）内可见，Global\ 存放在主目录下，随 HOME 变化。
        // FileShare.None 对应 flock，跨会话有效，也不会被子进程继承。
        Directory.CreateDirectory(dataDir);
        var path = Path.Combine(dataDir, LockFileName);
        try
        {
            var file = OpenExclusive(path);
            return new SingleInstance(file, IsLocked(path));
        }
        catch (IOException ex) when (IsHeld(ex))
        {
            return null;
        }
    }

    /// <summary>互斥量只能由取得它的线程释放，所以要在 Main 所在的线程调用。</summary>
    public void Dispose()
    {
        _file?.Dispose();
        _mutex?.ReleaseMutex();
        _mutex?.Dispose();
    }

    private static SafeFileHandle OpenExclusive(string path) =>
        File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    // .NET 只在锁被占用时报错。文件系统不支持 flock 时它照常打开文件，要再开一次才知道锁有没有生效。
    private static bool IsLocked(string path)
    {
        try
        {
            using var second = OpenExclusive(path);
            return false;
        }
        catch (IOException ex) when (IsHeld(ex))
        {
            return true;
        }
    }

    // EAGAIN，Linux 上是 11，macOS 上是 35。
    private static bool IsHeld(IOException ex) => ex.HResult == (OperatingSystem.IsMacOS() ? 35 : 11);
}
