using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace NineKgTools.Desktop.Services;

/// <summary>
/// 单实例锁，以及后来的进程该往哪条 IPC 通道转发命令：
/// - Windows → 命名互斥量，范围是当前用户的登录会话，不区分数据目录
/// - macOS / Linux → 锁住数据目录本身，范围是这个目录，不区分会话，也不管经哪条路径打开
///
/// 锁和通道名必须取自同一个对象。两者的范围对不上时，后来的进程会找不到已有实例，
/// 或者把命令交给另一个媒体库。
/// 两种锁都由系统在进程结束时释放，崩溃或被强制结束后不需要清理。
/// </summary>
internal sealed class SingleInstance : IDisposable
{
    private readonly Mutex? _mutex;
    private readonly SafeFileHandle? _directory;

    private SingleInstance(string channel, Mutex? mutex = null, SafeFileHandle? directory = null)
    {
        Channel = channel;
        _mutex = mutex;
        _directory = directory;
    }

    /// <summary>本进程就是唯一的实例。为 false 时已有实例在运行，只能把命令转发给它。</summary>
    public bool IsOwner => _mutex is not null || _directory is not null;

    /// <summary>唯一的实例监听的 IPC 通道名。</summary>
    public string Channel { get; }

    /// <summary>
    /// 尝试成为 <paramref name="dataDir"/> 的唯一实例，目录不存在时会创建。
    /// 无法确认独占时抛出异常，这时不能当成已有实例，也不能继续启动。
    /// </summary>
    public static SingleInstance Open(string dataDir)
    {
        var user = Environment.UserName;
        if (OperatingSystem.IsWindows())
        {
            // 两个名称都不能变，否则升级时新旧版本互相找不到。
            var channel = $"NineKgTools.Desktop.IPC.{user}";
            var mutex = new Mutex(initiallyOwned: true, $@"Local\NineKgTools.Desktop.{user}", out var isNewInstance);
            if (isNewInstance) return new SingleInstance(channel, mutex);
            mutex.Dispose();
            return new SingleInstance(channel);
        }

        // 不用命名互斥量：Local\ 只在同一个会话（getsid）内可见，Global\ 存放在主目录下，随 HOME 变化。
        // 不用锁文件：文件可以有硬链接，用硬链接做的副本会和原来的媒体库共用一把锁。目录没有这个问题。
        // 不用 FileShare.None：它打不开目录，还会忽略占用以外的加锁错误。
        Directory.CreateDirectory(dataDir);
        var directory = new SafeFileHandle(Retry(() => OpenDirectory(dataDir)), ownsHandle: true);
        // 编号从已经打开的目录读取，和用哪条路径打开无关。读不到就不启动，不能猜一个通道名。
        if (!directory.IsInvalid && Stat(directory, out var stat) == 0)
        {
            var channel = ChannelFor(user, stat.Device, stat.Inode);
            if (Retry(() => FLock(directory, LockExclusive | LockNonBlocking)) == 0)
                return new SingleInstance(channel, directory: directory);
            if (Marshal.GetLastPInvokeError() == LockHeld)
            {
                directory.Dispose();
                return new SingleInstance(channel);
            }
        }
        var reason = Marshal.GetLastPInvokeErrorMessage();
        directory.Dispose();
        throw new IOException($"无法锁定数据目录 {dataDir}（{reason}），不能确认没有其他进程正在使用这个媒体库，" +
                              "因此没有启动。请检查目录权限，或把数据目录放到本地磁盘。");
    }

    /// <summary>互斥量只能由取得它的线程释放，所以要在 Main 所在的线程调用。</summary>
    public void Dispose()
    {
        _directory?.Dispose();
        _mutex?.ReleaseMutex();
        _mutex?.Dispose();
    }

    // 套接字路径在 macOS 上最多 103 字节，所以取固定 20 个 ASCII 字节的摘要。
    // 带上用户名，免得先后使用同一个目录的两个用户争用同一个套接字文件。
    internal static string ChannelFor(string user, ulong device, ulong inode)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes($"{user}\0{device:x}:{inode:x}"));
        return "nkg-" + Convert.ToHexString(digest.AsSpan(0, 8));
    }

    // 以下常量在 Linux 和 macOS 上相同，标明的除外。
    private const int LockExclusive = 2, LockNonBlocking = 4, Interrupted = 4;
    private static readonly int LockHeld = OperatingSystem.IsMacOS() ? 35 : 11; // EAGAIN
    private static readonly int CloseOnExec = OperatingSystem.IsMacOS() ? 0x1000000 : 0x80000; // O_CLOEXEC

    // 只读打开。子进程不继承，否则它们会一直占着锁。
    private static int OpenDirectory(string path) => Open(path, CloseOnExec);

    private static int Stat(SafeFileHandle directory, out FileStat stat)
    {
        var x64 = RuntimeInformation.ProcessArchitecture == Architecture.X64;
        if (OperatingSystem.IsMacOS())
        {
            var result = x64 ? FStatIntel(directory, out stat) : FStatArm(directory, out stat);
            stat.Device = (uint)stat.Device; // macOS 的设备号只有 32 位，后面紧跟着权限和链接数。
            return result;
        }
        // glibc 2.33 以前没有导出 fstat，直接发系统调用，各版本都能用。
        return (int)Syscall(x64 ? 5 : 80, directory, out stat);
    }

    // 系统调用可能被运行时自己的信号打断。
    private static int Retry(Func<int> call)
    {
        int result;
        do result = call();
        while (result < 0 && Marshal.GetLastPInvokeError() == Interrupted);
        return result;
    }

    // struct stat 的开头。Linux 和 macOS、x64 和 arm64 的 inode 都在这个位置。
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct FileStat
    {
        [FieldOffset(0)] public ulong Device;
        [FieldOffset(8)] public ulong Inode;
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int FLock(SafeFileHandle directory, int operation);

    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static extern nint Syscall(nint number, SafeFileHandle directory, out FileStat stat);

    // macOS x64 和 arm64 的导出符号不同。
    [DllImport("libc", EntryPoint = "fstat$INODE64", SetLastError = true)]
    private static extern int FStatIntel(SafeFileHandle directory, out FileStat stat);

    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static extern int FStatArm(SafeFileHandle directory, out FileStat stat);
}
