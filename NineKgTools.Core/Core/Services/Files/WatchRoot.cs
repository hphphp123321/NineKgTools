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
        // 旧 libc、内核或受限容器缺少 statx 时，仍检查路径可用性并监听 Error。
        return LinuxStat.Read(path) is { } info
            ? new WatchRoot(info.Device, info.Inode, info.Mount)
            : new WatchRoot();
    }
}
