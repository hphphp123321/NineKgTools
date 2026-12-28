namespace NineKgTools.Core.Services.Files;

/// <summary>路径仍存在时，系统监听器也可能挂在已移走的目录或原挂载上。</summary>
/// <param name="Born">Linux 上放在磁盘上的文件夹的创建时间，单位纳秒。文件夹删掉之后，马上新建的常常用同一个 inode。不知道的、不在磁盘上的为 0，见 <see cref="LinuxStat.IsOnDisk"/>。</param>
internal readonly record struct WatchRoot(ulong Device, ulong Inode, ulong Mount, string? Key = null, long Born = 0)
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
            // Windows 上有编号时不看创建时间，没有真正创建时间的 Samba 上，往里放一个文件它就变了。编号会给别的文件夹用的，见 HeldFolder。
            // macOS 的卷编号会重复使用，每个卷的根目录又都是同一个编号，还要看它
            if (FileIdentity.Read(path) is { } key) return new(0, 0, 0, OperatingSystem.IsWindows() ? FileIdentity.GetObject(key) : key);
            // FAT 和 exFAT 的根目录没有编号，创建时间也都一样，同一个盘符换了一块盘要看卷
            return new(0, (ulong)Directory.GetCreationTimeUtc(path).Ticks, 0, OperatingSystem.IsWindows() ? FileIdentity.ReadVolume(path) : null);
        }

        // .NET 给出的创建时间可能回退到 ctime，正常增删文件也会变化，不能用来判断是否换了目录，所以用 statx 给的。只看磁盘上的：网络盘上的也会变，见上面的 Samba。
        // 旧 libc、内核或受限容器缺少 statx 时，仍检查路径可用性并监听 Error。
        return LinuxStat.Read(path) is { } info
            ? new WatchRoot(info.Device, info.Inode, info.Mount, Born: info is { HasBirthTime: true, IsOnDisk: true } ? info.BirthSeconds * 1_000_000_000 + info.BirthNanos : 0)
            : new WatchRoot();
    }
}
