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
        var x64 = RuntimeInformation.ProcessArchitecture == Architecture.X64;
        if (OperatingSystem.IsMacOS())
        {
            var result = x64 ? FStatIntel(file, out var mac) : FStatArm(file, out mac);
            return result == 0 ? new Status(mac.MacDevice, mac.Inode, mac.MacLinks) : null;
        }
        // glibc 2.33 以前没有导出 fstat，直接发系统调用，各版本都能用。
        return Syscall(x64 ? 5 : 80, file, out var linux) == 0
            ? new Status(linux.Device, linux.Inode, x64 ? linux.LinuxX64Links : linux.LinuxArmLinks)
            : null;
    }

    /// <summary>按路径读取，会跟随符号链接。文件不存在时返回 null，其他原因读不到时抛出 <see cref="IOException"/>。</summary>
    public static Status? ReadStatus(string path)
    {
        using var file = Open(path);
        if (!file.IsInvalid && GetStatus(file) is { } status) return status;
        var error = Marshal.GetLastPInvokeError();
        return error == NotFound ? null : throw new IOException(Marshal.GetPInvokeErrorMessage(error));
    }

    /// <summary>独占锁住，不等待。所有指向它的句柄关闭后由系统释放。</summary>
    public static bool TryLock(SafeFileHandle file) => Retry(() => FLock(file, LockExclusive | LockNonBlocking)) == 0;

    /// <summary>刚才的 <see cref="TryLock"/> 失败，是因为别的进程占着锁，不是出错。</summary>
    public static bool IsLockedElsewhere => Marshal.GetLastPInvokeError() == (OperatingSystem.IsMacOS() ? 35 : 11); // EAGAIN

    // 以下常量在 Linux 和 macOS 上相同，标明的除外。
    private const int LockExclusive = 2, LockNonBlocking = 4, NotFound = 2, Interrupted = 4;
    private static readonly int CloseOnExec = OperatingSystem.IsMacOS() ? 0x1000000 : 0x80000; // O_CLOEXEC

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
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int FLock(SafeFileHandle file, int operation);

    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static extern nint Syscall(nint number, SafeFileHandle file, out NativeStat stat);

    // macOS x64 和 arm64 的导出符号不同。
    [DllImport("libc", EntryPoint = "fstat$INODE64", SetLastError = true)]
    private static extern int FStatIntel(SafeFileHandle file, out NativeStat stat);

    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static extern int FStatArm(SafeFileHandle file, out NativeStat stat);
}
