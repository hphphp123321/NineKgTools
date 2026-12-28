using Microsoft.Win32.SafeHandles;

namespace NineKgTools.Core.Services.Files;

/// <summary>
/// 监听期间一直开着的文件夹。Windows 上 FAT 和 exFAT 的编号是目录项的位置，Samba 的是 inode，文件夹移走、删掉之后，在原来的位置上新建的同名文件夹可能用到同一个编号，旧的监听就以为它还在。
/// 开着的始终是原来那一个，移到哪里都是。两个文件夹同时在的时候编号不会一样，所以拿它现在的编号和那个位置上现在的比。
/// </summary>
internal abstract class HeldFolder : IDisposable
{
    /// <summary>它现在的编号，见 <see cref="WatchRoot.Key"/>。读不到了为空，多半是存储断开了。</summary>
    public abstract string? ReadKey();

    public abstract void Dispose();

    /// <returns>不用开着的为空：NTFS 的编号不会给别的文件夹用；Linux 和 macOS 上一直开着的话，移动硬盘就弹不出来了。系统给不出编号的也为空，开着也比不了。</returns>
    public static HeldFolder? Open(string folder)
    {
        if (!OperatingSystem.IsWindows() || FileIdentity.IsProof(FileIdentity.Read(folder))) return null;
        var held = new WindowsFolder(FileIdentity.Hold(folder));
        if (held.ReadKey() is { } key && key == FileIdentity.GetObject(FileIdentity.Read(folder))) return held;
        held.Dispose();
        return null;
    }

    private sealed class WindowsFolder(SafeFileHandle handle) : HeldFolder
    {
        public override string? ReadKey()
        {
            try { return FileIdentity.ReadObject(handle); }
            catch (ObjectDisposedException) { return null; }
        }

        public override void Dispose() => handle.Dispose();
    }
}
