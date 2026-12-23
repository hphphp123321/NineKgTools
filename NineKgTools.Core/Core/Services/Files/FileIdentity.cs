using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace NineKgTools.Core.Services.Files;

/// <summary>
/// 持久化的移动凭证。作品链接只能确认作品，不能区分同一作品的两份文件。
/// 同卷改名保留文件编号和创建时间；编号可能复用，缺少创建时间时放弃推断。
/// 只读元数据，不打开媒体内容。无法查询时仍允许入库。
/// </summary>
internal static class FileIdentity
{
    public static string? Read(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0')) return null;
        try
        {
            if (OperatingSystem.IsLinux())
            {
                var stat = LinuxStat.Read(path);
                return stat is { HasBirthTime: true, Inode: not 0 } s
                    ? $"linux:{s.Device:x}:{s.Inode:x}:{s.BirthSeconds:x}:{s.BirthNanos:x}"
                    : null;
            }

            if (OperatingSystem.IsWindows())
            {
                // FILE_READ_ATTRIBUTES，允许其他进程读、写、删除。BACKUP_SEMANTICS 允许读取目录。
                using var handle = CreateFileW(path, 0x80, FileShare.ReadWrite | FileShare.Delete,
                    IntPtr.Zero, FileMode.Open, 0x02000000, IntPtr.Zero);
                if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info) ||
                    info.Created == 0 || info.Volume == 0 || info.Index == 0) return null;
                return $"win:{info.Volume:x}:{info.Index:x}:{info.Created:x}";
            }

            if (OperatingSystem.IsMacOS())
            {
                var error = RuntimeInformation.ProcessArchitecture == Architecture.X64
                    ? StatIntel(path, out var stat) : StatArm(path, out stat);
                if (error != 0 || stat.Inode == 0 || stat.BirthSeconds <= 0) return null;
                return $"mac:{stat.Device:x}:{stat.Inode:x}:{stat.BirthSeconds:x}:{stat.BirthNanos:x}";
            }
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException or IOException
                                       or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
        return null;
    }

    /// <summary>
    /// 能证明是同一个文件：创建时间一样。设备号和文件编号在网络盘重新挂载后都可能变，单独变了不算。
    /// Windows 上刚删掉的名字马上再用，新文件会沿用原来的创建时间，所以同一个卷里文件编号不一样的是另一个。
    /// </summary>
    public static bool IsSame(string? before, string? now) => Split(before) is { } a && Split(now) is { } b && a.System == b.System && a.Created == b.Created &&
        !(a.System == "win" && a.Device == b.Device && a.Index != b.Index);

    /// <summary>都知道所在的设备，而且不是同一个。</summary>
    public static bool IsOnAnotherDevice(string? one, string? other) => Split(one) is { } a && Split(other) is { } b && a.Device != b.Device;

    private static (string System, string Device, string Index, string Created)? Split(string? key) => key?.Split(':', 4) switch
    {
        [var system, var device, var index, var created] => (system, device, index, created),
        _ => null
    };

    // Win32 BY_HANDLE_FILE_INFORMATION。只比较同一平台内的值，文件编号的两个 DWORD 作为整体保存。
    [StructLayout(LayoutKind.Explicit, Size = 52)]
    private struct WinFileInfo
    {
        [FieldOffset(4)] public ulong Created;
        [FieldOffset(28)] public uint Volume;
        [FieldOffset(44)] public ulong Index;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security,
        FileMode mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out WinFileInfo info);

    // Darwin 64 位 inode 版 struct stat，x64 和 arm64 的导出符号不同。
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct MacStat
    {
        [FieldOffset(0)] public uint Device;
        [FieldOffset(8)] public ulong Inode;
        [FieldOffset(80)] public long BirthSeconds;
        [FieldOffset(88)] public long BirthNanos;
    }

    [DllImport("libSystem.B.dylib", EntryPoint = "stat$INODE64")]
    private static extern int StatIntel([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out MacStat info);

    [DllImport("libSystem.B.dylib", EntryPoint = "stat")]
    private static extern int StatArm([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out MacStat info);
}

// linux/stat.h。监听器还需要当前挂载 ID，它在重启后可能改变，不能作为持久化身份。
[StructLayout(LayoutKind.Explicit, Size = 256)]
internal struct LinuxStat
{
    private const uint InodeMask = 0x100, BirthMask = 0x800, MountMask = 0x1000;
    [FieldOffset(0)] private uint _mask;
    [FieldOffset(0x20)] public ulong Inode;
    [FieldOffset(0x50)] public long BirthSeconds;
    [FieldOffset(0x58)] public uint BirthNanos;
    [FieldOffset(0x88)] public ulong Device;
    [FieldOffset(0x90)] public ulong Mount;

    public readonly bool HasBirthTime => (_mask & BirthMask) != 0 && BirthSeconds > 0;

    public static LinuxStat? Read(string path)
    {
        try
        {
            const int atFdcwd = -100;
            if (Statx(atFdcwd, path, 0, InodeMask | BirthMask | MountMask, out var info) == 0 &&
                (info._mask & InodeMask) != 0)
                return info;
        }
        catch (EntryPointNotFoundException) { }
        return null;
    }

    [DllImport("libc", EntryPoint = "statx")]
    private static extern int Statx(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int flags, uint mask, out LinuxStat info);
}
