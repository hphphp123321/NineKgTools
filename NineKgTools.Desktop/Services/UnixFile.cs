using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace NineKgTools.Desktop.Services;

/// <summary>
/// .NET 没有公开的几个文件操作，只在 macOS 和 Linux 上使用。
/// 失败的原因用 <see cref="Marshal.GetLastPInvokeErrorMessage"/> 读取。
/// </summary>
internal static class UnixFile
{
    /// <summary>设备号加 inode 能认出同一个文件或目录，和用哪条路径找到它无关。</summary>
    internal readonly record struct Status(ulong Device, ulong Inode, ulong Links);

    /// <summary>只读打开文件或目录，子进程不继承。打不开时返回的句柄无效。</summary>
    public static SafeFileHandle Open(string path) => new(Retry(() => Open(path, CloseOnExec)), ownsHandle: true);

    /// <summary>读不到时返回 null。</summary>
    public static Status? GetStatus(SafeFileHandle file)
    {
        NativeStat stat;
        var result = OperatingSystem.IsMacOS()
            ? X64 ? FStatIntel(file, out stat) : FStatArm(file, out stat)
            : Syscall(X64 ? 5 : 80, file, out stat); // SYS_fstat
        return result == 0 ? stat.ToStatus() : null;
    }

    /// <summary>
    /// 按路径读取，会跟随符号链接。读不到时抛出 <see cref="IOException"/>，说明系统给出的原因，
    /// 其中文件不存在时是 <see cref="FileNotFoundException"/>。
    /// 不能改成打开文件再读：关闭数据库文件的任意一个句柄，都会释放 SQLite 在本进程里对它持有的锁。
    /// </summary>
    public static Status ReadStatus(string path)
    {
        NativeStat stat;
        var result = OperatingSystem.IsMacOS()
            ? X64 ? StatIntel(path, out stat) : StatArm(path, out stat)
            : Syscall(X64 ? 262 : 79, CurrentDirectory, path, out stat, 0); // SYS_newfstatat
        if (result == 0) return stat.ToStatus();
        var error = Marshal.GetLastPInvokeError();
        var reason = Marshal.GetPInvokeErrorMessage(error);
        throw error == NotFound ? new FileNotFoundException(reason) : new IOException(reason);
    }

    /// <summary>独占锁住，不等待。所有指向它的句柄关闭后由系统释放。</summary>
    public static bool TryLock(SafeFileHandle file) => Retry(() => FLock(file, LockExclusive | LockNonBlocking)) == 0;

    /// <summary>刚才的 <see cref="TryLock"/> 失败，是因为别的进程占着锁，不是出错。</summary>
    public static bool IsLockedElsewhere => Marshal.GetLastPInvokeError() == (OperatingSystem.IsMacOS() ? 35 : 11); // EAGAIN

    // 以下常量在 Linux 和 macOS 上相同，标明的除外。
    private const int LockExclusive = 2, LockNonBlocking = 4, NotFound = 2, Interrupted = 4;
    private const int CurrentDirectory = -100; // AT_FDCWD，只用于 Linux
    private static readonly int CloseOnExec = OperatingSystem.IsMacOS() ? 0x1000000 : 0x80000; // O_CLOEXEC

    private static readonly bool X64 = RuntimeInformation.ProcessArchitecture == Architecture.X64;

    // 系统调用可能被运行时自己的信号打断。
    private static int Retry(Func<int> call)
    {
        int result;
        do result = call();
        while (result < 0 && Marshal.GetLastPInvokeError() == Interrupted);
        return result;
    }

    // struct stat 的开头。inode 的位置都相同，设备号和链接数的宽度、位置随平台变化。
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct NativeStat
    {
        [FieldOffset(0)] public ulong Device;
        [FieldOffset(0)] public uint MacDevice;
        [FieldOffset(6)] public ushort MacLinks;
        [FieldOffset(8)] public ulong Inode;
        [FieldOffset(16)] public ulong LinuxX64Links;
        [FieldOffset(20)] public uint LinuxArmLinks;

        public readonly Status ToStatus() => OperatingSystem.IsMacOS()
            ? new(MacDevice, Inode, MacLinks)
            : new(Device, Inode, X64 ? LinuxX64Links : LinuxArmLinks);
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int FLock(SafeFileHandle file, int operation);

    // glibc 2.33 以前没有导出 stat 和 fstat，直接发系统调用，各版本都能用。
    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static extern nint Syscall(nint number, SafeFileHandle file, out NativeStat stat);

    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static extern nint Syscall(nint number, nint directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        out NativeStat stat, nint flags);

    // macOS x64 和 arm64 的导出符号不同。
    [DllImport("libc", EntryPoint = "fstat$INODE64", SetLastError = true)]
    private static extern int FStatIntel(SafeFileHandle file, out NativeStat stat);

    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static extern int FStatArm(SafeFileHandle file, out NativeStat stat);

    [DllImport("libc", EntryPoint = "stat$INODE64", SetLastError = true)]
    private static extern int StatIntel([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out NativeStat stat);

    [DllImport("libc", EntryPoint = "stat", SetLastError = true)]
    private static extern int StatArm([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out NativeStat stat);
}
