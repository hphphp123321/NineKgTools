using System.Runtime.InteropServices;

namespace NineKgTools.Core.Services.Files;

/// <summary>路径仍存在时，系统监听器也可能挂在已移走的目录或原挂载上。</summary>
internal readonly record struct WatchRoot(ulong Device, ulong Inode, ulong Mount)
{
    public static WatchRoot? Read(string path)
    {
        if (!Directory.Exists(path)) return null;
        if (!OperatingSystem.IsLinux())
            return new(0, (ulong)Directory.GetCreationTimeUtc(path).Ticks, 0);

        // Linux 的创建时间可能回退到 ctime，正常增删文件也会变化，不能用来判断是否换了目录。
        try
        {
            const int atFdcwd = -100;
            const uint inode = 0x100, mountId = 0x1000;
            if (Statx(atFdcwd, path, 0, inode | mountId, out var info) == 0)
                return new(info.Device, info.Inode, info.Mount);
        }
        catch (EntryPointNotFoundException) { }
        // 旧 libc、内核或受限容器缺少 statx 时，仍检查路径可用性并监听 Error。
        return new WatchRoot();
    }

    // linux/stat.h 的 struct statx 固定 256 字节。只读 inode、设备主次编号及挂载 ID。
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct StatxInfo
    {
        [FieldOffset(0x20)] public ulong Inode;
        [FieldOffset(0x88)] public ulong Device;
        [FieldOffset(0x90)] public ulong Mount;
    }

    [DllImport("libc", EntryPoint = "statx")]
    private static extern int Statx(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
        int flags, uint mask, out StatxInfo info);
}
