namespace NineKgTools.Core.Services.Files;

/// <summary>路径仍存在时，系统监听器也可能挂在已移走的目录或原挂载上。</summary>
internal readonly record struct WatchRoot(ulong Device, ulong Inode, ulong Mount, string? Key = null)
{
    /// <summary>和另一个文件夹在同一块存储上。说不出来的不算。</summary>
    public bool IsOnSameStorage(WatchRoot other) => Key?.Split(':', 3) is [var system, var device, _]
        ? other.Key?.StartsWith($"{system}:{device}:", StringComparison.Ordinal) == true : Device != 0 && (Device, Mount) == (other.Device, other.Mount);

    public static WatchRoot? Read(string path)
    {
        if (!Directory.Exists(path)) return null;
        if (!OperatingSystem.IsLinux())
        {
            // 新目录可以继承原目录的创建时间。优先比较卷与目录编号，读不到时才退回时间。
            // Windows 上有编号时不看创建时间，没有真正创建时间的 Samba 上，往里放一个文件它就变了。macOS 的卷编号会重复使用，每个卷的根目录又都是同一个编号，还要看它
            if (FileIdentity.Read(path) is { } key) return new(0, 0, 0, OperatingSystem.IsWindows() ? FileIdentity.GetObject(key) : key);
            return new(0, (ulong)Directory.GetCreationTimeUtc(path).Ticks, 0);
        }

        // Linux 的创建时间可能回退到 ctime，正常增删文件也会变化，不能用来判断是否换了目录。
        // 旧 libc、内核或受限容器缺少 statx 时，仍检查路径可用性并监听 Error。
        return LinuxStat.Read(path) is { } info
            ? new WatchRoot(info.Device, info.Inode, info.Mount)
            : new WatchRoot();
    }
}
