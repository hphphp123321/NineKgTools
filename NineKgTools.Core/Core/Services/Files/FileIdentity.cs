using System.Globalization;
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
    public static string? Read(string? path) => ReadWithStamp(path).Identity;

    /// <summary>
    /// 标识，和同一次系统调用给出的大小、修改时间。分开读的话，中间可能换成了另一个，两个文件的就拼在了一起。
    /// </summary>
    /// <returns>各自读不到时为空。文件夹的大小没有意义。</returns>
    public static (string? Identity, FileStamp? Stamp) ReadWithStamp(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0')) return default;
        try
        {
            if (OperatingSystem.IsLinux())
            {
                if (LinuxStat.Read(path) is not { } s) return default;
                return (s is { HasBirthTime: true, Inode: not 0 } ? $"linux:{s.Device:x}:{s.Inode:x}:{s.BirthSeconds:x}:{s.BirthNanos:x}" : null,
                    s.HasStamp ? ToStamp(s.Size, s.ModifiedSeconds, s.ModifiedNanos) : null);
            }

            if (OperatingSystem.IsWindows())
            {
                using var handle = Hold(path);
                if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info)) return default;
                return (info.Created == 0 || info.Volume == 0 || info.Index == 0 ? null : $"win:{info.Volume:x}:{info.Index:x}:{info.Created:x}",
                    ToStamp((long)info.SizeHigh << 32 | info.SizeLow, info.Modified));
            }

            if (OperatingSystem.IsMacOS())
            {
                if (ReadMac(path) is not { } stat) return default;
                return (stat.Inode == 0 || stat.BirthSeconds <= 0 ? null : $"mac:{stat.Device:x}:{stat.Inode:x}:{stat.BirthSeconds:x}:{stat.BirthNanos:x}",
                    ToStamp(stat.Size, stat.ModifiedSeconds, stat.ModifiedNanos));
            }
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException or IOException
                                       or UnauthorizedAccessException or ArgumentException)
        {
            return default;
        }
        return default;
    }

    /// <summary>打开一个文件或者文件夹，只读它的属性。只有 Windows 上能用，打不开时 <see cref="SafeHandle.IsInvalid"/> 为 true。</summary>
    // FILE_READ_ATTRIBUTES，允许其他进程读、写、改名、删除。BACKUP_SEMANTICS 允许读取目录。
    public static SafeFileHandle Hold(string path) => CreateFileW(path, 0x80, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, FileMode.Open, 0x02000000, IntPtr.Zero);

    /// <summary><see cref="Hold"/> 打开的那一个现在的编号，格式同 <see cref="GetObject"/>。读不到时为空。</summary>
    public static string? ReadObject(SafeFileHandle handle) =>
        !handle.IsInvalid && GetFileInformationByHandle(handle, out var info) && info is { Volume: not 0, Index: not 0 } ? $"win:{info.Volume:x}:{info.Index:x}" : null;

    /// <summary>放在什么文件系统上，例如 NTFS、exFAT。Samba 说的是 NTFS。只有 Windows 上能用，读不到时为空。</summary>
    public static string? ReadFileSystem(string path)
    {
        using var handle = Hold(path);
        var name = new char[64];
        return !handle.IsInvalid && GetVolumeInformationByHandleW(handle, IntPtr.Zero, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, name, name.Length) ? new string(name).TrimEnd('\0') : null;
    }

    /// <summary>在哪一个卷上，格式同 <see cref="GetObject"/>。FAT 和 exFAT 的根目录没有编号，只有它知道。只有 Windows 上能用，读不到时为空。</summary>
    public static string? ReadVolume(string path)
    {
        using var handle = Hold(path);
        return !handle.IsInvalid && GetFileInformationByHandle(handle, out var info) && info.Volume != 0 ? $"win:{info.Volume:x}:0" : null;
    }

    /// <summary>在哪一块存储上，格式同 <see cref="GetDevice"/>。不提供创建时间、没有标识的也知道，挂载在 Linux 上的 NFS 常常就是这样。读不到时为空。</summary>
    public static string? ReadDevice(string path)
    {
        try
        {
            if (OperatingSystem.IsLinux()) return LinuxStat.Read(path) is { } s ? $"linux:{s.Device:x}" : null;
            if (OperatingSystem.IsWindows()) return GetDevice(ReadVolume(path) + ":0");
            return OperatingSystem.IsMacOS() && ReadMac(path) is { } stat ? $"mac:{stat.Device:x}" : null;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException or IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    /// <summary>标识里说的是哪一块存储。设备号重新挂载、重新启动之后会变，只在同一段时间里比。</summary>
    public static string? GetDevice(string? identity) => Split(identity) is { } file ? $"{file.System}:{file.Device}" : null;

    /// <summary>
    /// 只有这一个名字：没有别的硬链接，自己也不是链接。文件夹没有硬链接，不是链接就是。标识一样、又只有一个名字的，登记在别的名字上的那一条说的一定也是它。
    /// </summary>
    /// <returns>看不出来的为 false。</returns>
    public static bool HasOneName(string path)
    {
        try
        {
            FileSystemInfo entry = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
            return entry.LinkTarget == null && (entry is DirectoryInfo || CountNames(path) == 1);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EntryPointNotFoundException or DllNotFoundException) { return false; }
    }

    private static uint CountNames(string path)
    {
        if (OperatingSystem.IsLinux()) return LinuxStat.Read(path, isFresh: true)?.Names ?? 0;
        if (OperatingSystem.IsMacOS()) return ReadMac(path)?.Names ?? 0u;
        if (!OperatingSystem.IsWindows()) return 0;
        using var handle = Hold(path);
        return !handle.IsInvalid && GetFileInformationByHandle(handle, out var info) ? info.Names : 0;
    }

    private static MacStat? ReadMac(string path) => (RuntimeInformation.ProcessArchitecture == Architecture.X64 ? StatIntel(path, out var stat) : StatArm(path, out stat)) == 0 ? stat : null;

    // 和 FileStamp.Read 换算得一样，不然同一个文件前后两次读到的对不上
    private static FileStamp ToStamp(long size, long seconds, long nanos) =>
        new(size, seconds is > -62135596800 and < 253402300800 ? DateTime.UnixEpoch.AddTicks(seconds * TimeSpan.TicksPerSecond + nanos / 100) : DateTime.MinValue);

    private static FileStamp ToStamp(long size, long fileTime) => new(size, fileTime >= 0 && fileTime <= DateTime.MaxValue.ToFileTimeUtc() ? DateTime.FromFileTimeUtc(fileTime) : DateTime.MinValue);

    /// <summary>它上次变是什么时候（ctime）：写过、改过名、从别处挪过来都算，和修改时间不一样，不能改回去。放着它的文件夹改名不算。</summary>
    /// <returns>读不到时为空，FAT 和 exFAT 上没有。</returns>
    public static DateTime? ReadChanged(string path)
    {
        try
        {
            if (OperatingSystem.IsLinux()) return LinuxStat.Read(path) is { HasChangeTime: true } s ? Read(s.ChangedSeconds, s.ChangedNanos) : null;
            if (OperatingSystem.IsMacOS()) return ReadMac(path) is { } stat ? Read(stat.ChangedSeconds, stat.ChangedNanos) : null;
            if (!OperatingSystem.IsWindows()) return null;
            using var handle = Hold(path);
            return !handle.IsInvalid && GetFileInformationByHandleEx(handle, 0, out var times, Marshal.SizeOf<WinFileTimes>()) && times.Changed > 0 ? ToStamp(0, times.Changed).Modified : null;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException or IOException or UnauthorizedAccessException or ArgumentException) { return null; }

        // 有的文件系统只记到秒，实际的可能晚一点
        static DateTime Read(long seconds, long nanos) => ToStamp(0, nanos == 0 ? seconds + 1 : seconds, nanos).Modified;
    }

    /// <summary>
    /// 能证明是同一个文件：文件编号和创建时间都一样。设备号在网络盘重新挂载后会变，不比较。
    /// 只有创建时间一样还不够：访达、robocopy 和 rsync -N 拷出来的另一份会保留它，Windows 上刚空出来的名字马上再用时新文件会沿用它，Samba 还可能拿修改时间代替。
    /// NTFS 上反过来，创建时间变了也还是它，见 <see cref="GetKey"/>。
    /// </summary>
    public static bool IsSame(string? before, string? now) =>
        HasSameCreationTime(before, now) && Split(before)?.Index == Split(now)?.Index || GetKey(before) is { } key && key == GetKey(now);

    /// <summary>
    /// 用来查找，两个一样就是 <see cref="IsSame"/>。设备号在网络盘重新挂载后会变，不在里面。
    /// NTFS 的文件编号带着第几次使用，在一个卷上不会重复，只看卷和编号：互换两个文件的名字时，它们会沿用那个名字原来的创建时间。
    /// </summary>
    public static string? GetKey(string? identity) => Split(identity) is not { } file ? null
        : HasSequence(file.System, file.Index) ? $"{file.System}:{file.Device}:{file.Index}" : $"{file.System}:{file.Index}:{file.Created}";

    /// <summary>记着它的凭据里一定有的一段，在库里找谁记着它的时候用。哪些算一样见 <see cref="GetKey"/>。</summary>
    public static string? GetTrace(string? identity) => Split(identity) is not { } file ? null
        : HasSequence(file.System, file.Index) ? $"{file.System}:{file.Device}:{file.Index}:" : $":{file.Index}:{file.Created}";

    /// <summary>只有卷和编号，不看创建时间。同一段时间里用来看是不是还是那一个。</summary>
    public static string? GetObject(string? identity) => Split(identity) is { } file ? $"{file.System}:{file.Device}:{file.Index}" : null;

    // FAT、exFAT 的编号是目录项在盘上的字节位置，Samba 的是 inode，都没有这一段。编号的高低两半是连在一起读的，次数在低半边的高 16 位。
    // 低半边的低 16 位是文件编号超过 40 亿的部分，实际的卷上总是 0。有的网络盘拿路径算出来的散列当编号，系统给不出编号时全是 1，这一段都不是 0
    private static bool HasSequence(string system, string index) => system == "win" &&
        ulong.TryParse(index, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var number) && (number >> 16 & 0xffff) != 0 && (number & 0xffff) == 0;

    /// <summary>
    /// 大小和修改时间都没有变时，看标识说得清是另一个文件。编号和创建时间只有一样变了的，不一定是换过：
    /// 没有真正创建时间的 Samba 拿访问和修改时间里早的那个代替，播放一次就变成了修改时间；没有固定编号的网络盘重新挂载之后，编号会变。
    /// Windows 上编号变了就是另一个：马上又用刚空出来的名字时，新文件会沿用原来的创建时间。
    /// </summary>
    public static bool IsAnother(string? before, string? now, DateTime modified)
    {
        if (Split(before) is not { } a || Split(now) is not { } b || a.System != b.System || IsSame(before, now)) return false;
        if (a.Index != b.Index) return a.Created != b.Created || b.System == "win";
        return ReadCreated(now) is not { } created || (modified - created).Duration() >= TimeSpan.FromSeconds(1);
    }

    /// <summary>
    /// 大小和修改时间都一样，标识说明不是同一个，是拷出来的另一份：编号和创建时间都不一样。只有创建时间一样的，访达拷出来的会保留它，也是另一份。
    /// 别的说不清：有的网络盘没有固定的编号，重新挂载之后会变。Windows 上只有 NTFS 的编号说得清，FAT 和 exFAT 换了名字之后编号会变，创建时间也可能换成那个名字原来的。
    /// </summary>
    public static bool IsCopy(string? one, string? other) => Split(one) is { } a && Split(other) is { } b && a.System == b.System && a.Index != b.Index &&
        (a.System == "win" ? HasSequence(a.System, a.Index) : a.Created != b.Created || a.System == "mac");

    /// <summary>
    /// 标识一样就一定是同一个文件。Windows 上的 FAT 和 exFAT 不一定：编号是目录项的位置，空出来之后会给别的文件用，刚空出来的名字马上再用时创建时间也会沿用，换上去的另一个可能两样都一样。
    /// </summary>
    public static bool IsProof(string? identity) => Split(identity) is { } file && (file.System != "win" || HasSequence(file.System, file.Index));

    /// <summary>不用看内容就能证明是同一个，见 <see cref="IsProof"/>。</summary>
    public static bool IsSurelySame(string? before, string? now) => IsProof(now) && IsSame(before, now);

    /// <summary>不用看内容就能证明是另一个：编号和创建时间都不一样。NTFS 的同一个卷上，编号不一样就是，马上又用刚空出来的名字时，新文件会沿用原来的创建时间。</summary>
    public static bool IsSurelyAnother(string? before, string? now) => Split(before) != null && IsProof(now) && !IsSame(before, now) &&
        (!IsUnclear(before, now) || IsProof(before) && IsOnSameVolume(before, now));

    /// <summary>两次的标识不一样，但是说不清是不是另一个：都没有，或者编号和创建时间里有一样没有变。</summary>
    public static bool IsUnclear(string? before, string? now) => Split(before) is { } a
        ? Split(now) is { } b && a.System == b.System && (a.Index == b.Index || a.Created == b.Created) : Split(now) == null;

    /// <summary>编号和创建时间。两个标识要有一样相同，<see cref="IsUnclear"/> 和 <see cref="HasSameCreationTime"/> 才可能成立，要在很多里面找时先用它查。</summary>
    public static string[] GetHalves(string? identity) => Split(identity) is { } file ? [$"{file.System}#{file.Index}", $"{file.System}@{file.Created}"] : [];

    /// <summary>
    /// 改了名的可能还是它。Windows 上的 FAT 和 exFAT 改名之后文件编号会变，只有创建时间不变。
    /// 别的系统上文件编号不会变，编号不同、创建时间一样的是拷出来的另一份。
    /// </summary>
    public static bool CanBeRenamed(string? before, string? now) => HasSameCreationTime(before, now) && Split(now)?.System == "win" && !IsProof(now);

    public static bool HasSameCreationTime(string? before, string? now) =>
        Split(before) is { } a && Split(now) is { } b && (a.System, a.Created) == (b.System, b.Created);

    /// <summary>创建时间，不知道时为空。.NET 在 Linux 上给出的其实是修改时间，拷贝时保留下来的话会很早，看不出文件是刚出现的。</summary>
    public static DateTime? ReadCreated(string? key)
    {
        if (Split(key) is not { } file || file.Created.Split(':') is not [var whole, .. var rest] || !long.TryParse(whole, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var time) || time <= 0) return null;
        var nanos = rest is [var fraction] && long.TryParse(fraction, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
        try { return file.System == "win" ? DateTime.FromFileTimeUtc(time) : DateTime.UnixEpoch.AddSeconds(time).AddTicks(nanos / 100); }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    /// <summary>在同一个卷上。只有 Windows 的卷有序列号，别的系统上设备号会给另一块盘用，说明不了，都为 false。</summary>
    public static bool IsOnSameVolume(string? one, string? other) => Split(one) is { System: "win" } a && Split(other) is { System: "win" } b && a.Device == b.Device;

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
        [FieldOffset(20)] public long Modified;
        [FieldOffset(28)] public uint Volume;
        [FieldOffset(32)] public uint SizeHigh;
        [FieldOffset(36)] public uint SizeLow;
        [FieldOffset(40)] public uint Names; // nNumberOfLinks
        [FieldOffset(44)] public ulong Index;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security,
        FileMode mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out WinFileInfo info);

    // Win32 FILE_BASIC_INFO，只有它带着 ChangeTime
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct WinFileTimes
    {
        [FieldOffset(24)] public long Changed;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out WinFileTimes info, int size);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern bool GetVolumeInformationByHandleW(SafeFileHandle file, IntPtr label, int labelSize, IntPtr serial, IntPtr maxNameLength, IntPtr flags, [Out] char[] fileSystem, int fileSystemSize);

    // Darwin 64 位 inode 版 struct stat，x64 和 arm64 的导出符号不同。
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct MacStat
    {
        [FieldOffset(0)] public uint Device;
        [FieldOffset(6)] public ushort Names; // st_nlink
        [FieldOffset(8)] public ulong Inode;
        [FieldOffset(48)] public long ModifiedSeconds;
        [FieldOffset(56)] public long ModifiedNanos;
        [FieldOffset(64)] public long ChangedSeconds;
        [FieldOffset(72)] public long ChangedNanos;
        [FieldOffset(80)] public long BirthSeconds;
        [FieldOffset(88)] public long BirthNanos;
        [FieldOffset(96)] public long Size;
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
    // 内核 6.8 起可以要一个不会重复使用的挂载 ID。普通的那个，卸载之后马上再挂载常常还是同一个
    private const uint NamesMask = 0x4, InodeMask = 0x100, BirthMask = 0x800, MountMask = 0x1000 | 0x4000, StampMask = 0x40 | 0x200, ChangeMask = 0x80;
    [FieldOffset(0)] private uint _mask;
    [FieldOffset(0x10)] private uint _names; // stx_nlink
    [FieldOffset(0x20)] public ulong Inode;
    [FieldOffset(0x28)] public long Size;
    [FieldOffset(0x50)] public long BirthSeconds;
    [FieldOffset(0x58)] public uint BirthNanos;
    [FieldOffset(0x60)] public long ChangedSeconds;
    [FieldOffset(0x68)] public uint ChangedNanos;
    [FieldOffset(0x70)] public long ModifiedSeconds;
    [FieldOffset(0x78)] public uint ModifiedNanos;
    [FieldOffset(0x88)] public ulong Device;
    [FieldOffset(0x90)] public ulong Mount;

    public readonly bool HasBirthTime => (_mask & BirthMask) != 0 && BirthSeconds > 0;

    /// <summary>
    /// 放在磁盘上，有主设备号。网络盘、FUSE、overlay 这些没有对应的磁盘，内核给的主设备号是 0，它们的标识自己可能会变。
    /// 不用 <see cref="DriveInfo"/> 看：挂载点的名字里有空格的，它认不出来，说成是外面那一块上的。
    /// </summary>
    public readonly bool IsOnDisk => (uint)Device != 0;
    public readonly bool HasStamp => (_mask & StampMask) == StampMask;
    public readonly bool HasChangeTime => (_mask & ChangeMask) != 0;

    /// <summary>有几个硬链接，不知道时为空。</summary>
    public readonly uint? Names => (_mask & NamesMask) != 0 ? _names : null;

    /// <param name="isFresh">网络盘上也重新去问，不用记着的。刚列过文件夹的时候，Samba 那边没有说有几个硬链接，记着的都是一个。</param>
    public static LinuxStat? Read(string path, bool isFresh = false)
    {
        try
        {
            const int atFdcwd = -100, forceSync = 0x2000;
            if (Statx(atFdcwd, path, isFresh ? forceSync : 0, NamesMask | InodeMask | BirthMask | MountMask | StampMask | ChangeMask, out var info) == 0 &&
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

/// <summary>Linux 上放在什么文件系统上，编号见 linux/magic.h。<see cref="DriveInfo"/> 认不出名字里有空格的挂载点（移动硬盘常见的 My Passport），说成是外面那一块上的。</summary>
[StructLayout(LayoutKind.Explicit, Size = 256)]
internal struct LinuxVolume
{
    [FieldOffset(0)] private uint _type; // f_type 在 64 位的系统上占 8 个字节，编号只用低的 4 个

    /// <returns>读不到时为空。</returns>
    public static uint? ReadType(string path)
    {
        try { return Statfs(path, out var info) == 0 ? info._type : null; }
        catch (EntryPointNotFoundException) { return null; }
    }

    /// <summary>FAT32 和 exFAT。</summary>
    public static bool IsFat(uint type) => type is 0x4d44 or 0x2011bab0;

    /// <summary>sshfs、rclone、mergerfs 这些。记什么、不记什么各不一样。</summary>
    public static bool IsFuse(uint type) => type == 0x65735546;

    /// <summary>NFS、Samba、AFS、Coda、9P（虚拟机共享的文件夹、WSL 里的 Windows 磁盘）和 Ceph。</summary>
    public static bool IsNetwork(uint type) => type is 0x6969 or 0x517b or 0xff534d42 or 0xfe534d42 or 0x5346414f or 0x73757245 or 0x01021997 or 0x00c36400;

    [DllImport("libc", EntryPoint = "statfs")]
    private static extern int Statfs([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out LinuxVolume info);
}
