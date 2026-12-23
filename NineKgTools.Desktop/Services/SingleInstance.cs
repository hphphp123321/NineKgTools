using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace NineKgTools.Desktop.Services;

/// <summary>
/// 单实例锁。持有期间，后来的进程拿不到锁，只能把命令转发过来然后退出：
/// - Windows → 命名互斥量，范围是当前用户的登录会话，不区分数据目录
/// - macOS / Linux → 独占锁住数据目录里的锁文件，范围是这个目录，不区分会话
///
/// 两种锁都由系统在进程结束时释放，崩溃或被强制结束后不需要清理。
/// <see cref="IpcService.PipeName"/> 的范围要和这里保持一致，否则命令会送错实例。
/// </summary>
internal sealed class SingleInstance : IDisposable
{
    // 退出时保留这个文件。删掉再重建的话，两个进程可能各自锁住一个同名文件。
    internal const string LockFileName = ".instance.lock";

    // EAGAIN，锁被别的进程占用。
    private static readonly int Held = OperatingSystem.IsMacOS() ? 35 : 11;

    private readonly Mutex? _mutex;
    private readonly SafeFileHandle? _file;

    private SingleInstance(Mutex mutex) => _mutex = mutex;

    private SingleInstance(SafeFileHandle file) => _file = file;

    internal static string LockFile(string dataDir) => Path.Combine(dataDir, LockFileName);

    /// <summary>
    /// 已有实例时返回 null。目录不可写、文件系统不支持文件锁等无法确认独占的情况会抛出异常，
    /// 这时不能当成已有实例，也不能继续启动。
    /// </summary>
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
        var path = LockFile(dataDir);
        SafeFileHandle file;
        try
        {
            file = File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex) when (ex.HResult == Held)
        {
            return null;
        }

        // 打开成功不代表锁住了：.NET 会忽略占用以外的加锁错误，DOTNET_SYSTEM_IO_DISABLEFILELOCKING
        // 还会让它完全不加锁。所以再直接问一次系统，已经锁住时重复加锁没有影响。
        var error = Lock(file);
        if (error == 0) return new SingleInstance(file);
        file.Dispose();
        if (error == Held) return null;
        throw new IOException($"无法锁定 {path}（{Marshal.GetPInvokeErrorMessage(error)}）。" +
                              "数据目录所在的文件系统可能不支持文件锁，无法确认没有其他进程正在使用这个媒体库，" +
                              "因此没有启动。请把数据目录放到本地磁盘。");
    }

    /// <summary>互斥量只能由取得它的线程释放，所以要在 Main 所在的线程调用。</summary>
    public void Dispose()
    {
        _file?.Dispose();
        _mutex?.ReleaseMutex();
        _mutex?.Dispose();
    }

    // 返回 errno，0 表示已经锁住。
    private static int Lock(SafeFileHandle file)
    {
        const int exclusive = 2, nonBlocking = 4, interrupted = 4; // LOCK_EX、LOCK_NB、EINTR，Linux 和 macOS 相同
        int error;
        do error = FLock(file, exclusive | nonBlocking) == 0 ? 0 : Marshal.GetLastPInvokeError();
        while (error == interrupted);
        return error;
    }

    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int FLock(SafeFileHandle file, int operation);
}
