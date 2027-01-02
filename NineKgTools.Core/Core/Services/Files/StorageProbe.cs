using System.Collections.Concurrent;
using System.Diagnostics;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Media;
using Serilog;

namespace NineKgTools.Core.Services.Files;

/// <param name="Identity">见 <see cref="FileIdentity"/>。文件读得到，但文件系统不提供标识时为空。</param>
internal sealed record FoundFile(PathState State, bool IsFolder, string? Identity)
{
    /// <summary>大小和修改时间，和标识是同一次读到的，说的一定是同一个文件。文件夹没有，读不到的也为空。</summary>
    public FileStamp? Stamp { get; init; }
}

/// <summary>
/// 限时访问文件系统。断开的网络盘可能让系统调用一直不返回，也没有办法中止，等一会儿没有结果就当作没有答复。
/// 没有返回的调用会一直占着一个线程，所以同一个目录上还有这样的调用时，隔一段时间才再试一次，其余的接着等它，等够了就按没有答复处理。
/// 一整批作品都在断开的网络盘上时，合起来只等一次，也不会越积越多。
/// </summary>
public class StorageProbe
{
    /// <summary>没有答复时给用户看的说明，前面接上发生了什么。</summary>
    public const string NoAnswer = "它所在的存储没有答复，请恢复连接后重试";

    /// <summary>只是给用户看状态时等多久。</summary>
    internal TimeSpan Limit { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>要入库或加入队列时等多久。休眠的硬盘转起来常常要十秒左右，太早放弃会让整批作品都失败。</summary>
    internal TimeSpan PatientLimit { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// 列出文件夹里的内容时，多久没有进展就当作没有答复。文件很多时本来就慢，只要还在一个个往下列就接着等，见 <see cref="Reporting"/>。
    /// </summary>
    internal TimeSpan ListLimit { get; set; } = TimeSpan.FromMinutes(2);
    internal TimeSpan RetryAfter { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>强制重新挂载之后，原来卡住的调用可能永远不返回，只能靠再试一次发现已经恢复，所以间隔不能无限加倍。</summary>
    internal TimeSpan MaxRetryAfter { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>等放进来的文件写完时，多久看一次，见 <see cref="FileStabilityChecker"/>。</summary>
    internal TimeSpan SettleInterval { get; init; } = TimeSpan.FromSeconds(2);

    /// <param name="Call">没有返回的调用。它返回就说明存储恢复了。</param>
    /// <param name="Wait">再试一次之前等多久。每次仍然没有答复就加倍，最长 <see cref="MaxRetryAfter"/>。</param>
    private sealed record Stuck(Task Call, DateTime StartedAt, DateTime RetryAt, TimeSpan Wait);

    private readonly ConcurrentDictionary<string, Stuck> _stuck = new(SourceDiscovery.PathComparer);

    /// <summary>一次读取最近有进展的时间。</summary>
    private sealed class Progress { public long At = Stopwatch.GetTimestamp(); }
    [ThreadStatic] private static Progress? _reading; // 读取在单独的线程上执行

    /// <summary>逐个列出，每列出一个就记一次进展。在 <see cref="ReadAsync{T}(string, Func{T}, CancellationToken, bool)"/> 执行的读取里使用。</summary>
    public static IEnumerable<T> Reporting<T>(IEnumerable<T> items)
    {
        foreach (var item in items)
        {
            Report();
            yield return item;
        }
    }

    /// <summary>记一次进展，见 <see cref="Reporting"/>。</summary>
    public static void Report() { if (_reading is { } progress) Volatile.Write(ref progress.At, Stopwatch.GetTimestamp()); }

    /// <param name="path">要访问的位置。</param>
    /// <param name="read">读取的内容，在单独的线程上执行。</param>
    /// <param name="ct">取消后立刻不再等待。</param>
    /// <param name="patient">结果决定要不要写入时多等一会儿，见 <see cref="PatientLimit"/>。</param>
    /// <returns>存储没有答复时 Answered 为 false。</returns>
    public Task<(bool Answered, T? Value)> ReadAsync<T>(string path, Func<T> read, CancellationToken ct = default, bool patient = false) =>
        ReadAsync(path, read, patient ? PatientLimit : Limit, ct);

    /// <summary>读取时要列出文件夹里的内容，见 <see cref="ListLimit"/>。先确认它有答复，断开时不用等那么久。</summary>
    public async Task<(bool Answered, T? Value)> ListAsync<T>(string path, Func<T> read, CancellationToken ct = default) =>
        (await ReadAsync(path, () => true, ct, patient: true)).Answered ? await ReadAsync(path, read, ListLimit, ct) : (false, default);

    /// <summary>多久看一次监视着的文件夹还在不在，见 <see cref="FolderMonitor"/>。</summary>
    internal TimeSpan CheckInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>开始监视的时候就在那里的，这么久以内还变过，多半正在往里写。</summary>
    internal TimeSpan WritingLimit { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// 刚刚还变过，见 <see cref="WritingLimit"/>。时间在将来的不算，那是文件自己的时间不对，每次看都一样。链接只看它自己的，指向的可能在别的存储上，不能等它。在限时的读取里调用。
    /// </summary>
    /// <param name="limit">多久以内的算，不给时是 <see cref="WritingLimit"/>。</param>
    internal bool IsRecent(string path, TimeSpan? limit = null)
    {
        try { return (DateTime.UtcNow - File.GetLastWriteTimeUtc(path)).Duration() < (limit ?? WritingLimit); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException) { return false; } // 时间可能是坏的，.NET 表示不了
    }

    /// <summary>
    /// 系统的通知不太准，macOS 就是这样：来得慢，挨得很近的几次改名合并成一条，说出来的可能只有一半，开始监听之前刚建好的也补发一条。
    /// </summary>
    internal bool HasLooseNotices { get; set; } = OperatingSystem.IsMacOS();

    /// <summary>监听一个文件夹的第一层有什么名字出现、没有了、改了。还没有开始，要由调用的一方打开。</summary>
    internal virtual FileSystemWatcher Watch(string folder) => new(folder) { NotifyFilter = NotifyFilters.DirectoryName | NotifyFilters.FileName };

    /// <summary>监视的位置上现在是哪一个文件夹。测试用它模拟移走之后新建的用了同一个编号。</summary>
    internal virtual WatchRoot? ReadRoot(string folder) => WatchRoot.Read(folder);

    /// <summary>监听期间一直开着它，见 <see cref="HeldFolder"/>。不用开着的为空。</summary>
    internal virtual HeldFolder? Hold(string folder) => HeldFolder.Open(folder);

    /// <summary>别的电脑也会改这里，而且系统不会通知：挂载在 Linux 和 macOS 上的网络盘。要访问磁盘，通过 <see cref="StorageProbe"/> 调用。</summary>
    internal virtual bool IsShared(string folder)
    {
        if (OperatingSystem.IsLinux() && LinuxVolume.ReadType(folder) is { } type && LinuxVolume.IsNetwork(type)) return true;
        try { return !OperatingSystem.IsWindows() && new DriveInfo(folder).DriveType == DriveType.Network; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    /// <summary>文件的时间是另一台电脑记的，和本机的时钟没法比：网络盘，Windows 上的也是，虽然那里别的电脑改了系统也通知。要访问磁盘，通过 <see cref="StorageProbe"/> 调用。</summary>
    internal bool IsRemote(string folder)
    {
        if (IsShared(folder) || folder.StartsWith(@"\\")) return true;
        try { return OperatingSystem.IsWindows() && new DriveInfo(folder).DriveType == DriveType.Network; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return true; }
    }

    /// <summary>
    /// 改名、从别处挪进来，也记在它自己的变更时间（<see cref="FileIdentity.ReadChanged"/>）里。FAT32 和 exFAT 不记，macOS 上的移动硬盘常常是；网络盘刚改完看到的可能还是原来的，FUSE 的说不准，都当作不记。
    /// 要访问磁盘，通过 <see cref="StorageProbe"/> 调用。
    /// </summary>
    internal virtual bool RecordsRenames(string folder)
    {
        if (IsRemote(folder)) return false;
        if (OperatingSystem.IsWindows()) return HasFolderTimes(folder);
        if (OperatingSystem.IsLinux()) return LinuxVolume.ReadType(folder) is { } type && !LinuxVolume.IsFat(type) && !LinuxVolume.IsFuse(type);
        try { return new DriveInfo(folder).DriveFormat is "apfs" or "hfs"; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    /// <summary>一个文件夹的第一层有什么。在限时的读取里调用。测试用它模拟别的电脑放进来的，系统不会通知。</summary>
    internal virtual IEnumerable<string> List(string folder) => Reporting(Directory.EnumerateFileSystemEntries(folder));

    /// <summary>同上，连同大小和修改时间。Windows 上这些是一起列出来的，一个个另外去问的话，网络盘上要慢很多。</summary>
    internal virtual IEnumerable<FileSystemInfo> ListEntries(string folder) => Reporting(new DirectoryInfo(folder).EnumerateFileSystemInfos());

    private readonly ConcurrentDictionary<string, (Names Names, DateTime Modified, long At, TimeSpan Took)> _names = new(SourceDiscovery.PathComparer);

    /// <summary>往里放了东西、改了名，文件夹的修改时间会变。Windows 上的 FAT32 和 exFAT 不会，别的说不准的也当作不会。要访问磁盘，通过 <see cref="StorageProbe"/> 调用。</summary>
    internal virtual bool HasFolderTimes(string folder) => !OperatingSystem.IsWindows() || FileIdentity.ReadFileSystem(folder) is "NTFS" or "ReFS";

    /// <summary>
    /// 这个文件夹里有哪些名字，各是什么样。拖进来几千个文件时每一个都要看，所以刚列过、文件夹的修改时间又没有变的不再列，列得慢的隔得久一点。
    /// </summary>
    /// <param name="path">正在看里面的哪一个，刚列过的可以接着用。里面没有它的是改名之前列的，不能用。为空时要现在的，再列一遍。</param>
    /// <returns>没有答复、没能列全的为空。</returns>
    internal async Task<Names?> ListNamesAsync(string folder, CancellationToken ct, string? path = null)
    {
        try { return (await ListAsync(folder, ListNames, ct)).Value; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }

        Names ListNames()
        {
            var (modified, startedAt, last) = (FileStamp.ReadTime(new DirectoryInfo(folder)), Stopwatch.GetTimestamp(), _names.GetValueOrDefault(folder));
            if (path != null && last.Names?.CountAlike(path, path) > 0 && last.Modified == modified && Stopwatch.GetElapsedTime(last.At) < TimeSpan.FromSeconds(2) + last.Took * 20 && HasFolderTimes(folder)) return last.Names;
            var names = ReadNames(ListEntries(folder));
            _names[folder] = (names, modified, Stopwatch.GetTimestamp(), Stopwatch.GetElapsedTime(startedAt));
            return names;
        }
    }

    internal static Names ReadNames(IEnumerable<FileSystemInfo> entries)
    {
        return new(Reporting(entries).Select(entry => (entry.Name, entry is FileInfo file ? Read(file) : Names.Folder)));

        static FileStamp? Read(FileInfo file)
        {
            try { return FileStamp.Read(SourceContent.Follow(file)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }
    }

    /// <summary>按磁盘上现在的样子描述这个来源，记下看到的是哪个文件。文件夹的分类要看里面的全部文件。一直在换、说不清是哪一个的，和没有答复一样，过一会儿再试。</summary>
    /// <param name="takesPrint">连同内容的样本，见 <see cref="SourceContent.Print"/>。</param>
    internal async Task<(bool Answered, MediaSource? Value)> DescribeAsync(string path, CancellationToken ct, bool takesPrint = false) =>
        await ListAsync(path, () => See(path, takesPrint), ct) is (true, { } source) ? (true, source) : (false, null);

    /// <summary>这个位置现在是什么，用户看着它填资料、核对，记下来以后比，见 <see cref="SeenFile"/>。没有答复、不在了、没能读全，或者一直在换的为空。</summary>
    internal Task<string?> SeeAsync(string path, CancellationToken ct) => SeeAsync(path, isClear: false, ct);

    /// <summary>同上，请用户核对之前看的。他点头的只是这时在这里的这一个，要靠内容的样本来认、现在却读不了内容的，之后又换掉了就看不出来，所以也为空，等读得了再请他核对。</summary>
    internal Task<string?> SeeClearlyAsync(string path, CancellationToken ct) => SeeAsync(path, isClear: true, ct);

    private async Task<string?> SeeAsync(string path, bool isClear, CancellationToken ct)
    {
        try
        {
            return (await ListAsync(path, () => Inspect(path).State == PathState.Present && See(path, takesPrint: true, isWhole: isClear)?.FileKey is { } seen && !(isClear && SeenFile.IsUnread(seen, path)) ? seen : null, ct)).Value;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug(ex, "看不清现在是什么: {Path}", path);
            return null;
        }
    }

    /// <summary>存储有答复，这里却什么都没有。断开之后只剩下空挂载点的也是这样。没有答复、读不到的说不清，不算。</summary>
    internal async Task<bool> IsMissingAsync(string path, CancellationToken ct)
    {
        try { return await ReadAsync(path, () => Inspect(path).State, ct) is (true, PathState.Missing); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// 标识和内容是分开读的，中间可能换成了另一个，不能把两个文件的拼在一起记下来。前后两次的标识一样才算，不一样的重新看，最多看三遍。
    /// 标识在变、内容却没有变的也算：往 Samba 的文件夹里放东西，它给的创建时间就会变。这时编号要没有变，记下的标识也要确实是这一份内容的：
    /// 单个文件的和大小、时间一次读到，文件夹的在两遍一样的内容中间读到，里面的文件也都还是那几个。编号也每次都不一样的存储，当作不提供标识。
    /// 在限时的读取里调用。
    /// </summary>
    /// <param name="isWhole">见 <see cref="DescribeWithIdentity"/>。</param>
    /// <returns>三遍都在换的说不清是哪一个，为空。后来读不到标识的也是，多半是刚刚断开了，再看也没有用。</returns>
    private MediaSource? See(string path, bool takesPrint, bool isWhole = false)
    {
        var isFolder = Directory.Exists(path);
        var (before, last) = (Look(), default(SourceContent));
        for (var tries = 1; tries <= 3; tries++)
        {
            var source = DescribeWithIdentity(path, isWhole);
            // 在后一次看标识之前读：读的时候换了的不算数，读过之后 Samba 给的创建时间可能也变了
            if (takesPrint && source.Content is { } content) source.Content = TakePrint(path, before.Identity, content);
            var now = Look();
            var isUnchanged = now.Identity == before.Identity;
            var hasSameContent = isFolder ? last != null && source.Content?.HasSameFiles(last) == true : source.Content?.MainFiles is [var file] && file.Stamp == now.Stamp;
            var isIts = hasSameContent && FileIdentity.GetObject(now.Identity) == FileIdentity.GetObject(before.Identity) && (!isFolder || source.Content!.HasSameFiles(last!, byIdentity: true));
            if (isUnchanged || now.Identity != null && (isIts || hasSameContent && tries == 3))
            {
                source.FileKey = SeenFile.Describe(isUnchanged || isIts && !isFolder ? now.Identity : isIts ? before.Identity : null, source.Content);
                return source;
            }
            if (now.Identity == null) break;
            (before, last) = (now, source.Content);
        }
        Log.Information("看的时候一直在换，说不清是哪一个，过一会儿再试: {Path}", path);
        return null;

        FoundFile Look() => isFolder ? new(PathState.Present, IsFolder: true, Identify(path)) : Inspect(path);
    }

    /// <summary>
    /// 取内容的样本，见 <see cref="SourceContent.Print"/>。标识就能证明是哪一个的不用。链接到另一块磁盘上的，放着它的文件夹说明不了那一块换过没有，标识靠不靠得住以后看不出来，也要取。
    /// 文件夹就在本机的磁盘上、只有里面取样的那一个是这样的也一样。在限时的读取里调用。
    /// </summary>
    internal SourceContent TakePrint(string path, string? identity, SourceContent content)
    {
        if (content.MainFiles is not [var largest, ..]) return content;
        var isBeside = largest.Path.Length == 0 || FileIdentity.IsProof(largest.Identity) && !FileIdentity.IsOnAnotherDevice(identity, largest.Identity);
        return isBeside && IsFirm(path, identity) && SeenFile.GetHome(identity, content.Home) != null ? content
            : content with { Print = ContentPrint.ReadBrief(Path.Combine(path, largest.Path), largest.Stamp.Size) ?? "" };
    }

    /// <summary>标识证明得了是哪一个，自己也不会变：标识不一样的一定是另一个。网络盘上的会变，Linux 上别的不在磁盘上的也可能会。要访问磁盘，通过 <see cref="StorageProbe"/> 调用。</summary>
    internal bool IsFirm(string path, string? identity) => FileIdentity.IsProof(identity) && (Path.GetDirectoryName(path) ?? path) is var folder &&
        !IsShared(folder) && HasFixedNumbers(folder) && !(OperatingSystem.IsLinux() && LinuxStat.Read(path) is { IsOnDisk: false });

    /// <summary>
    /// 标识不一样的就是换上来的另一个：标识自己不会变，记着的又是在这一块磁盘上看到的，放着它的还是登记时的那个文件夹，或者它自己就是文件夹、还是那一个。
    /// 整个库拷到新硬盘之后标识全都会变，那时两样都不是原来的那一个。要访问磁盘。
    /// </summary>
    /// <param name="seen">登记的时候看到的，见 <see cref="SeenFile"/>。</param>
    /// <param name="identity">来源现在的标识。</param>
    /// <param name="from">登记在哪里，刚刚从那里挪到了 <paramref name="path"/>。没有挪过的为空。</param>
    internal bool IsFirmAt(string path, string? seen, string? identity, string? from = null) => IsFirm(path, identity) &&
        (SeenFile.ReadLargest(seen) is { Name.Length: > 0 } && FileIdentity.IsSurelySame(SeenFile.ReadIdentity(seen), identity) ||
            SeenFile.IsInSameFolder(seen, identity, IdentifyHome(from ?? path, identity)) == true);

    /// <summary>放着它的那个文件夹的标识，见 <see cref="SeenFile.GetHome"/>。读不到的不影响它自己，为空。要访问磁盘。</summary>
    /// <param name="identity">它自己现在的标识。</param>
    internal string? IdentifyHome(string path, string? identity)
    {
        try { return Path.GetDirectoryName(path) is { } folder ? SeenFile.GetHome(identity, Identify(folder)) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>见 <see cref="SeenFile.FindReplacement"/>。用户核对过的（<see cref="SeenFile.Accept"/>）、看出换过一次的（<see cref="SeenFile.Distrust"/>）逐个比，有一个变过的就不是了，见 <see cref="IsStill"/>。在限时的读取里调用。</summary>
    /// <exception cref="UnreadableContentException">要逐个比的，没能读全里面的内容，看不出来。</exception>
    internal string? FindReplacement(string? seen, string? identity, string path, string moment = "识别", bool isQuick = false, bool isMoved = false)
    {
        if (FindHidden(seen, path) is var (name, isSure, isDenied))
        {
            // 改了名的，标识证明得了还是那个文件夹，看得到的又都是它的，就跟过去，不用等它接上。别的照看得到的比。入库之前都会再核对
            if (isMoved && FileIdentity.IsSurelySame(SeenFile.ReadIdentity(seen), identity) && SeenFile.IsMostlyIts(seen, identity, path, Inspect, IsFirmAt(path, seen, identity))) return null;
            if (!isMoved) return isSure ? throw new HiddenPartException(name, isDenied) : $"作品里面的“{name}”原来在另一块存储上，可能没有接上（接好之后再试），也可能已经不用了，现在里面和{moment}时不一样";
        }
        if (SeenFile.WasAccepted(seen)) return IsStill(seen!, identity, path, isQuick ? null : ReadWhole()) ? null : "这个位置的内容和你核对时不一样了";
        var isFirm = IsFirmAt(path, seen, identity);
        var difference = SeenFile.FindReplacement(seen, identity, path, Inspect, isFirm, moment, isQuick, isMoved);
        return difference != null || isQuick || !SeenFile.HasToBeWhole(seen) || SeenFile.HasSameFiles(seen, ReadWhole(), isFirm ? identity : null) ? difference : $"这个位置换过内容，现在的和{moment}时不完全一样";

        SourceContent ReadWhole() => DescribeWithIdentity(path, isWhole: true, seen).Content is { IsPartial: false } read ? read : throw new UnreadableContentException(path);
    }

    /// <summary>
    /// 作品里面有的放在另一块存储上，那一块现在没有接上。单独断开了的，作品自己的文件夹照样读得到，那一块上的没有了，和删掉了一模一样，要看它原来的位置上现在是什么：
    /// 一个都没有变的不用看。还在那一块上的，少了的是真的删掉了。挂载点、链接自己也没有了的，是用户不要了。不在那一块上了、那时的差不多都还在的（改过标签、改过名字也算），是拷过来了，或者换了一块。
    /// 别的都是没有接上，露出来的是本机上的空文件夹、占位的文件，或者毫不相干的什么，指向的位置不在了的链接也是。还接着、大半却在没有权限看的文件夹里的也一样，不知道里面的还在不在。在限时的读取里调用。
    /// </summary>
    /// <returns>是作品里面的哪一个，相对作品的文件夹。都读得到的为空。IsSure 为 false 的说不清：那里还有几个文件，可能是挂载之前就留在那里的，也可能是不再用那一块、换成了别的。</returns>
    /// <exception cref="IOException">列到一半出错。</exception>
    internal (string Name, bool IsSure, bool IsDenied)? FindHidden(string? seen, string path)
    {
        if (SeenFile.ReadApart(seen) is not { Count: > 0 } apart) return null;
        var content = SourceContent.Read(path, isFolder: true, SeenFile.ReadCategory(seen));
        var hidden = SeenFile.ListHidden(seen, content).ToArray();
        var (foldersAt, places) = (Index(content.Folders, link => link.Target.Keys), new Lazy<ILookup<string, string>>(() => content.Places.ToLookup(at => Path.GetFileName(at))));
        // 在那些地方外面的先和记着的对上，剩下的才是那时在里面的
        var known = apart.Select(one => one.Target).ToHashSet();
        var tops = apart.Where(one => one.Path != "").SelectMany(Locate).ToHashSet();
        var links = content.Linked.ToDictionary(link => link.Path, link => link.Target.FolderKeys.Any(known.Contains));
        if (SeenFile.ReadRecorded(seen, content.MainFiles.Concat(content.Rest).Where(file => !links.GetValueOrDefault(file.Path) && !IsInside(file.Path)).Select(file => (file, links.ContainsKey(file.Path)))) is not { } recorded) return null;
        // 可能有几千个，散列、每个文件夹里有多少都只算一遍。后一个是其中那时就有的，不知道的也算
        var inside = new Dictionary<string, (Tally All, Tally Kept)>();
        foreach (var file in content.MainFiles.Concat(content.Rest).Where(file => Path.GetDirectoryName(file.Path) != ""))
        {
            var name = StampMatch.HashName(file.Path);
            var (one, isKept) = (recorded.Measure(file, name), recorded.WasThere(file, name) != false);
            for (var at = Path.GetDirectoryName(file.Path)!; at != ""; at = Path.GetDirectoryName(at)!) inside[at] = Add(inside.GetValueOrDefault(at), one, isKept);
        }
        var (broken, linked) = (hidden.Where(part => part.Target != null).ToArray(), content.Linked.Where(link => recorded.Measure(link.AsFile(), link.Target.Name) != default).ToArray());
        var (brokenAt, brokenIn) = (Index(broken, part => part.Target!.Value.Keys), Index(broken, part => part.Target!.Value.FolderKeys));
        var linkedIn = Index(linked, link => link.Target.FolderKeys);
        // 那时在另一块存储上，之后改成了指着别处的：又断了的（改过名字的不知道那时在哪里，也算），还打得开、却不是那时的那个文件的。封面、歌词断了不管
        var stray = broken.FirstOrDefault(part => !part.Target!.Value.Keys.Concat(part.Target.Value.FolderKeys).Any(known.Contains) &&
            recorded.Measure(new(part.Path, default), part.Target.Value.Name) != default && recorded.WasApart(StampMatch.HashName(part.Path)) != false);
        var moved = Array.FindAll(linked, link => !link.Target.FolderKeys.Any(known.Contains) && WasThere(link) == false && WasApart(link) != false);
        var left = new Lazy<((Tally All, Tally Kept) Now, bool WereApart)>(() => (Sum(moved), Array.TrueForAll(moved, link => WasApart(link) == true))); // 也可能有几千个，每一处要看的都是它们
        (string Name, bool IsSure, bool IsDenied)? unsure = null;
        foreach (var one in apart)
            if ((one.Path.Length == 0 ? CheckFiles(one) : CheckFolder(one)) is not { } part) continue;
            else if (part.IsSure) return part;
            else unsure ??= part;
        return unsure;

        bool IsInside(string file)
        {
            for (var at = Path.GetDirectoryName(file)!; at != ""; at = Path.GetDirectoryName(at)!)
                if (tops.Contains(at)) return true;
            return false;
        }

        // 那个文件夹现在在哪里。链接改过名字的，指着的还是那里。上面的一级改了名的，挂载点跟着走，自己还叫那个名字，那时没有的都可能是它。找不到的还是原来的位置
        string[] Locate(ApartFolder one)
        {
            if (one.Target != null) return foldersAt[one.Target].Select(link => link.Path).ToArray() is { Length: > 0 } links && !links.Contains(one.Path) ? links : [one.Path];
            if (!IsMissing(one.Path)) return [one.Path];
            var twins = one.Twins?.Split('.') ?? [];
            return [.. places.Value[Path.GetFileName(one.Path)].Where(at => !twins.Contains(StampMatch.Hash(at))).OrderBy(at => at.Length).DefaultIfEmpty(one.Path)];
        }

        bool IsMissing(string name) => Inspect(Path.Combine(path, name)).State == PathState.Missing; // 上面的一级没有权限看的，列不出来，还在

        // 单独挂载、链接过去的文件夹
        (string Name, bool IsSure, bool IsDenied)? CheckFolder(ApartFolder one)
        {
            var now = Locate(one);
            if (Array.Exists(now, place => inside.GetValueOrDefault(place).All == one.Inside)) return null; // 一个都没有变，不用一个个去访问
            var at = now[0];
            if (one.Target != null && brokenAt[one.Target].Concat(broken.Where(part => part.Path == at)).FirstOrDefault() is { Path: not null } part) return CheckBroken(one, part);
            if (FindDenied(folder => IsIn(folder, at)) is { } closed) return (closed, true, true); // 放着它的哪一级没有权限看
            if (IsMissing(at)) return one.Target == null ? FindDenied(_ => true) is { } unknown ? (unknown, true, true) : null // 上面的一级改了名，又没有权限看，可能就在那里面
                : stray.Path != null ? CheckBroken(one, stray) : null;
            if (one.Target == null && at != one.Path) at = Array.Find(now, place => IsAttached(one, place)) ?? now.MinBy(place => inside.GetValueOrDefault(place).Kept.Count)!; // 都没有接着的，里面那时就有的文件最少的才是它
            if (!IsAttached(one, at)) return Judge(one, at, inside.GetValueOrDefault(at));
            return !inside.GetValueOrDefault(at).Kept.IsAtLeast(one.Inside, 5) && FindDenied(folder => folder == at || IsIn(at, folder)) is { } denied ? (denied, true, true) : null;
        }

        // 登记之后才没有权限看的文件夹
        string? FindDenied(Func<string, bool> isIt) => hidden.FirstOrDefault(part => part is { Target: null, IsDenied: true } && isIt(part.Path)).Path;

        // 一个个链接过去的文件
        (string Name, bool IsSure, bool IsDenied)? CheckFiles(ApartFolder one)
        {
            var (lost, there) = (brokenIn[one.Target!].OrderByDescending(part => part.IsDenied).ToArray(), linkedIn[one.Target!].OrderBy(link => link.Path, StringComparer.Ordinal).ToArray());
            var now = Sum(there);
            // 差不多都还打得开的，是换了一块，少了的没有拷过来。拷到了本机、只有大半的说不清
            if (lost is [var first, ..]) return there.Length > 0 && IsEnough(one, there[0].Path, now.Kept) || CheckBroken(one, first) is not { } gone ? null : gone with { IsSure = gone.IsSure && !now.All.IsAtLeast(one.Inside, 5) };
            // 都打得开。还有的都没有变，少了的链接是用户不要了，也可能改成了指着别处的
            if (now.All == one.Inside) return null;
            if (stray.Path != null && CheckBroken(one, stray) is { } found) return found;
            if (there.Length > 0) return Array.TrueForAll(there, link => WasThere(link) == true) || IsAttached(one, there[0].Path) ? null : Judge(one, there[0].Path, now);
            // 不知道那时在哪里的，可能本来就在本机，只问一次
            return moved.Length == 0 || IsAttached(one, moved[0].Path) || Judge(one, moved[0].Path, left.Value.Now) is not { } other ? null : other with { IsSure = other.IsSure && left.Value.WereApart };
        }

        (Tally All, Tally Kept) Sum(LinkedFile[] links) => links.Aggregate(default((Tally All, Tally Kept)), (sum, link) => Add(sum, recorded.Measure(link.AsFile(), link.Target.Name), WasThere(link) != false));

        bool? WasThere(LinkedFile link) => recorded.WasThere(link.AsFile(), StampMatch.HashName(link.Path));

        bool? WasApart(LinkedFile link) => recorded.WasApart(StampMatch.HashName(link.Path));

        // 链接断了。那一块还接着、放着它的文件夹也还在的，是真的删掉了。文件夹也不在了的说不清，可能一起删掉、挪走了，也可能那里面另外挂载的没有接上
        (string Name, bool IsSure, bool IsDenied)? CheckBroken(ApartFolder one, HiddenPart link)
        {
            if (!IsAttached(one, link.Path)) return (link.Path, true, link.IsDenied);
            return IsThere(Path.GetDirectoryName(FindEnd(Path.Combine(path, link.Path)))!) == true ? null : (link.Path, false, false);
        }

        static ILookup<string, T> Index<T>(IEnumerable<T> parts, Func<T, IEnumerable<string>> read) => parts.SelectMany(part => read(part).Select(key => (Key: key, Part: part))).ToLookup(part => part.Key, part => part.Part);

        static bool IsIn(string folder, string file) => file.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.Ordinal);

        static (Tally All, Tally Kept) Add((Tally All, Tally Kept) sum, Tally one, bool isKept) => (sum.All + one, isKept ? sum.Kept + one : sum.Kept);

        // 还是那一块，那里的没有了就是真的删掉了。和作品在一起的，是没有接上，除非整个作品也搬到了那一块上。不提供标识的只能看设备号
        bool IsAttached(ApartFolder one, string name) => FindStorage(Path.Combine(path, name)) is ({ } now, var root) && (now == ReadOutside(name)
            ? now == one.Device && FileIdentity.IsSurelySame(one.Root, root)
            : FileIdentity.IsSurelySame(one.Root, root) || now == one.Device && !FileIdentity.IsSurelyAnother(one.Root, root));

        // 不在那一块上了，要看那时的还剩多少。露出来的里面有什么、有多大，都说明不了那一块上的还在不在。
        // 容器里挂载进来的文件夹，宿主机上的存储没有接上时，挂载进来的是宿主机上的空文件夹，所以还挂载着的也不一定是接上了
        (string Name, bool IsSure, bool IsDenied)? Judge(ApartFolder one, string name, (Tally All, Tally Kept) now) =>
            IsEnough(one, name, now.Kept) ? null : (name, !IsMounted(name) && now.All.Size * 100 < one.Inside.Size, false);

        // 拷到了本机的要差不多都在。挂着另外一块的有大半就算，少了一些是那一块上就没有
        bool IsEnough(ApartFolder one, string name, Tally kept) => kept.IsAtLeast(one.Inside, IsMounted(name) ? 5 : 9);

        bool IsMounted(string name) => ReadDevice(Path.Combine(path, name)) is { } device && device != ReadOutside(name);

        string? ReadOutside(string name) => ReadDevice(Path.GetDirectoryName(Path.Combine(path, name))!);
    }

    /// <summary>
    /// 在哪一块存储上，链接看它最后指着哪里。除了设备号，还有那一块最上面一层文件夹的标识：重新启动、重新挂载之后设备号会变，它还是原来的；拔掉之后接上的另一块，设备号常常还是刚空出来的那一个，它却不是。
    /// 已经没有了的从还在的上一级看起：还在那一块上的是删掉了，没有接上的时候看到的是外面那一块。读取出错的不知道还在不在，都为空。
    /// </summary>
    /// <param name="read">同 <see cref="ReadDevice"/>，看很多个的时候看过的不用再看。</param>
    internal (string? Device, string? Root) FindStorage(string path, Func<string, string?>? read = null)
    {
        read ??= ReadDevice;
        var at = FindEnd(path);
        while (IsThere(at) == false && Path.GetDirectoryName(at) is { } outer) at = outer;
        if (IsThere(at) != true || read(at) is not { } device) return default;
        while (Path.GetDirectoryName(at) is { } outer && read(outer) == device) at = outer;
        return (device, Identify(at));
    }

    // 有没有它，空着的文件夹也有。读取出错的不知道，为空
    private bool? IsThere(string path) => Inspect(path) is var found && (found.IsFolder || found.State == PathState.Present) ? true : found.State == PathState.Missing ? false : null;

    /// <summary>
    /// 链接指着的又是一个链接的，最后指着哪里，都照链接上写的。已经断开的，是断开的那一处。不是链接的就是它自己。
    /// 不用 <see cref="FileSystemInfo.ResolveLinkTarget"/>：Windows 上打得开的，它给的是系统换算过的位置，中间经过的别的链接、短的文件名都换掉了，断开之后换算不了，前后两次对不上。
    /// </summary>
    internal static string FindEnd(string path)
    {
        try { for (var left = 40; left > 0 && new FileInfo(path).LinkTarget is { } text; left--) path = Path.GetFullPath(text, Path.GetDirectoryName(path)!); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return path;
    }

    /// <summary>见 <see cref="FindHidden"/>。</summary>
    /// <param name="isStrict">说不清的也当作没有接上。</param>
    /// <returns>都读得到。说不清的为 false。</returns>
    /// <exception cref="HiddenPartException">有一部分读不到，少了的不知道还在不在。</exception>
    internal bool EnsureVisible(string? seen, string path, bool isStrict = false)
    {
        if (FindHidden(seen, path) is not var (name, isSure, isDenied)) return true;
        return isSure || isStrict ? throw new HiddenPartException(name, isDenied) : false;
    }

    /// <summary>同上，限时看。</summary>
    /// <returns>没有答复、读不到的为 false。</returns>
    internal async Task<bool> EnsureVisibleAsync(string? seen, string path, bool isStrict, CancellationToken ct)
    {
        if (!SeenFile.HasApart(seen)) return true;
        try { return (await ListAsync(path, () => { EnsureVisible(seen, path, isStrict); return true; }, ct)).Value; }
        catch (Exception ex) when (ex is not HiddenPartException && ex is IOException or UnauthorizedAccessException)
        {
            Log.Information(ex, "里面有的放在另一块存储上，现在读不到: {Path}", path);
            return false;
        }
    }

    /// <summary>在哪一块存储上，见 <see cref="FileIdentity.ReadDevice"/>。测试用它模拟单独挂载在里面的。</summary>
    internal virtual string? ReadDevice(string path) => FileIdentity.ReadDevice(path);

    /// <summary>代表它的那一个文件，见 <see cref="FilesService.Look.Main"/>。</summary>
    /// <param name="found">来源自己。</param>
    /// <param name="seen">按哪一份记录找最大的那个。</param>
    internal FoundFile? InspectMain(FoundFile found, string path, string? seen) =>
        !found.IsFolder ? found : SeenFile.ReadLargest(seen) is { Name: { Length: > 0 } name } ? Inspect(Path.Combine(path, name)) : null;

    /// <summary>
    /// 刚刚还读得到标识，现在读不到了，多半是存储出了问题：大小和时间都一样也核实不了还是不是它，和没有答复一样。一直都没有标识的不算。要整个都一样才算的不用另外看，读不到标识的本来就不一样，直接请用户核对。
    /// </summary>
    /// <param name="before">最后一次核对的时候看到的，见 <see cref="FilesService.Look.Main"/>。</param>
    /// <param name="now">来源现在的样子。</param>
    /// <exception cref="IOException">核实不了。</exception>
    internal void EnsureIdentified(FoundFile? before, FoundFile now, string path, string? seen)
    {
        if (!SeenFile.HasToBeWhole(seen) && FileIdentity.IsProof(before?.Identity) && InspectMain(now, path, seen) is { State: PathState.Present, Identity: null }) throw new IOException($"刚才还读得到标识，现在读不到了: {path}");
    }

    /// <summary>入库的那一下换成了另一个。库里原来的那一部跟过来的，也要还是它，和入库之前一样看：类型没有变的，里面的和它上面记着的对得上，用户核对过现在这一份的不用；类型变了的，认出它来的那个文件还在。在限时的读取里调用。</summary>
    /// <param name="former">跟过来的是库里原来的哪一部，不是的为空。</param>
    /// <exception cref="UnreadableContentException">看不出来。</exception>
    internal bool IsReplaced(string? seen, FormerWork? former, MediaSource source, string? identity) => FindReplacement(seen, identity, source.FullPath) != null ||
        former != null && (former.Source.IsFolder != source.IsFolder ? !former.FindIn(source, identity, this).IsIt : !SeenFile.WasAccepted(seen) && FindReplacement(former.Source.FileKey, identity, source.FullPath) != null);

    /// <summary>还是用户核对时看着的那一个，里面代表作品的一个都没有变，见 <see cref="SeenFile.IsStill"/>。在限时的读取里调用。</summary>
    /// <param name="content">里面现在有什么，连同各自的标识。这一次先不看里面的为空。</param>
    /// <exception cref="UnreadableContentException">要比内容的样本才分得清，现在却读不了。</exception>
    internal bool IsStill(string seen, string? identity, string path, SourceContent? content)
    {
        EnsureVisible(seen, path);
        var isFirm = IsFirmAt(path, seen, identity);
        if (!SeenFile.IsStill(seen, identity, path, Inspect, isFirm)) return false;
        if (content == null || SeenFile.HasSameFiles(seen, content, isFirm ? identity : null)) return true;
        SeenFile.EnsureWhole(seen, content);
        return false;
    }

    /// <summary>识别时看到的那一个又放了回来：能证明就是它，见 <see cref="SeenFile.IsProven"/>，里面代表作品的也一个都没有变。从备份里另拷了一份回来、标识说得清是另一个文件的不算。在限时的读取里调用。</summary>
    internal bool IsBack(string? seen, string? identity, string path, SourceContent? content) => SeenFile.IsProven(seen, identity, path, Inspect) && IsStill(seen!, identity, path, content);

    /// <summary>
    /// 记录要跟到这里来，照什么标识记下。单个文件大小和时间都没有变、标识和取过的样本也没有说是另一个的，文件夹里最大的那个是这样的，才当作还是它。
    /// 不是的不能记成现在的这一个，不然换过的就再也看不出来了：记着的标识不动。这时放着它的文件夹还要记下来，之后才知道记着的靠不靠得住。在限时的读取里调用。
    /// </summary>
    /// <param name="seen">登记的时候看到的，见 <see cref="SeenFile"/>。</param>
    /// <param name="identity">它现在的标识。</param>
    /// <param name="from">登记在哪里。</param>
    /// <param name="isKnown">已经知道就是它。</param>
    internal (PlaceKeys Keys, bool IsIt) ReadKeys(string path, string? seen, string? identity, string from, bool isKnown = false)
    {
        isKnown |= FileIdentity.IsSurelySame(SeenFile.ReadIdentity(seen), identity);
        var isUnchanged = IsUnchanged();
        // 看过它之后存储可能刚好断开，这时看到的是空的挂载点。它已经不在这里的，放着它的是哪一个文件夹说不清
        var home = IdentifyHome(path, identity) is { } folder && Inspect(path).State == PathState.Present ? folder : null;
        var keys = new PlaceKeys(identity, home, isUnchanged && SeenFile.ReadLargest(seen) is { Name: { Length: > 0 } name } ? Inspect(Path.Combine(path, name)).Identity : null);
        if (isKnown) return (keys, true);
        var isFirm = IsFirmAt(path, seen, identity, from);
        return isUnchanged && !(isFirm && SeenFile.IsAnother(seen, keys)) ? (keys, true) : (new(Own: null, isFirm ? keys.Home : null), false);

        // 取过样本的，样本也要一样才算。现在读不到的说不清，不能照现在的记。标识证明不了的记成哪一个都不要紧，以后总要看样本，架子改名时里面的可能有很多，不用一个个读
        bool IsUnchanged()
        {
            try { return SeenFile.HasSameStamp(seen, path) && (isKnown || !FileIdentity.IsProof(identity) || (SeenFile.HasSameSample(seen, path) ?? SeenFile.ReadSample(seen) == null)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; } // 在没有权限的文件夹里，连大小都看不到。只是不知道它变过没有，记录照样跟过来
        }
    }

    /// <summary>文件编号不会自己变。Linux 和 macOS 上的 FAT32、exFAT 没有固定的编号，过一会儿再看常常就换了一个，Windows 上的从编号就看得出来，见 <see cref="FileIdentity.IsProof"/>。测试用它模拟。</summary>
    internal virtual bool HasFixedNumbers(string folder)
    {
        if (OperatingSystem.IsLinux()) return LinuxVolume.ReadType(folder) is { } type && !LinuxVolume.IsFat(type);
        try { return OperatingSystem.IsWindows() || new DriveInfo(folder).DriveFormat is not ("msdos" or "exfat"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    /// <summary>同 <see cref="SourcePresence.AreListedApart"/>，限时看。没有答复的也是 false。</summary>
    public async Task<bool> AreListedApartAsync(string one, string other, CancellationToken ct) =>
        (await ListAsync(SourcePresence.FindFork(one, other), () => SourcePresence.AreListedApart(one, other), ct)).Value;

    /// <summary>限时看只有大小写不一样的两个路径是不是同一个位置，见 <see cref="SourcePresence.AreSamePlace"/>。</summary>
    /// <returns>没有答复、读不到、看不出来时为空。</returns>
    public async Task<bool?> AreSamePlaceAsync(string one, string other, CancellationToken ct)
    {
        if (SourcePresence.DifferOnlyInRoot(one, other)) return true; // 不用看磁盘
        try
        {
            // 两种写法都列得出来的是两个，不用再看：其中一个可能一看就没有答复。不然先看它们自己有没有答复，卡住的时候才知道是哪一级，不会连累旁边的
            if (await AreListedApartAsync(one, other, ct)) return false;
            foreach (var path in new[] { one, other })
                if (!(await ReadAsync(path, () => true, ct, patient: true)).Answered) return null;
            return (await ListAsync(SourcePresence.FindFork(one, other), () => SourcePresence.AreSamePlace(one, other), ct)).Value;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Information(ex, "看不出是不是同一个位置: {One}，{Other}", one, other);
            return null;
        }
    }

    /// <summary>按磁盘上现在的样子描述这个来源，里面的文件带着各自的标识。在限时的读取里调用。</summary>
    /// <param name="isWhole">要整个都一样才算：没有挑进最大的几个里的（<see cref="SourceContent.Rest"/>）多一些也读各自的标识，见 <see cref="OtherFiles.Many"/>。平常不多的时候才读，网络盘上慢。</param>
    /// <param name="seen">要和以前记下的比的，照那时的那一类挑：小说旁边后来放了一张封面，算出来的就是另一类了。没有时照现在有什么。</param>
    internal MediaSource DescribeWithIdentity(string path, bool isWhole = false, string? seen = null)
    {
        var source = Describe(path);
        if (SeenFile.ReadCategory(seen) is { } kind && source is { IsFolder: true, Content: { IsPartial: false } other } && other.Chosen != kind) source.Content = SourceContent.Read(source.FullPath, isFolder: true, kind);
        if (source.Content is not { MainFiles.Count: > 0 } content) return source;
        // 剩下的只读要比的，很多的都不读。记着的可能就是它的总要读：那时最大的几个会让后来多出来的存档挤到这里，那时不多的后来也可能多了
        if (source.IsFolder) content = FindApart(source.FullPath, content); // 读标识要花好一会儿，趁刚刚列完先看好
        var (isFew, seenFiles) = (content.Rest.Count(content.IsCounted) <= (isWhole ? OtherFiles.Many : OtherFiles.Few), SeenFile.ReadStamps(seen).ToLookup(stamp => stamp.Size));
        if (source.IsFolder) content = content.With(IdentifyAll(content.MainFiles), IdentifyAll(content.Rest, file => isFew && content.IsCounted(file) || seenFiles[file.Stamp.Size].Any(file.Stamp.Matches)));
        source.Content = content with { Home = Path.GetDirectoryName(source.FullPath) is { } folder ? Identify(folder) : null };
        return source;

        MainFile[] IdentifyAll(IReadOnlyList<MainFile> files, Func<MainFile, bool>? isNeeded = null) => [.. Reporting(files).Select(file => isNeeded?.Invoke(file) == false ? file : IdentifyInside(source.FullPath, file))];
    }

    /// <summary>
    /// 里面哪些在另一块存储上：单独挂载的、链接过去的文件夹，一个个链接过来的文件，各有多大，见 <see cref="ApartFolder"/>。有几千个的也都看一遍，不然最小的那几个断开了看不出来。
    /// 那里只有封面、歌词这些平常不比的，断开了也不影响，不记。游戏的数据包看不出是哪一类，也是平常不比的，占不到全部的百分之一才不记。
    /// </summary>
    private SourceContent FindApart(string path, SourceContent content)
    {
        if (ReadDevice(path) is not { } own) return content;
        var (devices, storages, folders) = (new Dictionary<string, string?> { [""] = own }, new Dictionary<string, string?>(), new Dictionary<string, List<MainFile>>());
        foreach (var part in Reporting(content.MainFiles.Concat(content.Rest).GroupBy(file => Path.GetDirectoryName(file.Path)!)))
            for (var at = part.Key; at != ""; at = Path.GetDirectoryName(at)!)
                if (IsApart(at)) (folders.TryGetValue(at, out var inside) ? inside : folders[at] = []).AddRange(part);
        var twins = new Lazy<ILookup<string, string>>(() => content.Places.ToLookup(at => Path.GetFileName(at)));
        var groups = content.Linked.GroupBy(link => link.Target.FolderKey).Select(group => group.ToArray()); // 指着的放在一起的，就在一块上
        return content with
        {
            Apart = [.. Reporting(groups).Where(group => IsApart(group[0].Path) && IsNeeded([.. group.Select(link => link.AsFile())]))
                .Select(group => new ApartFolder("", Find(group[0].Path)!, Sum(group.Select(link => (link.AsFile(), link.Target.Name))), group[0].Target.FolderKey, FindStorage(Path.Combine(path, group[0].Path), Read).Root))
                .Concat(Reporting(folders).Where(folder => IsNeeded(folder.Value)).Select(folder => Describe(folder.Key, folder.Value))).OrderBy(one => one.Path, StringComparer.Ordinal).ThenBy(one => one.Target, StringComparer.Ordinal)]
        };

        bool IsNeeded(IReadOnlyCollection<MainFile> part) => part.Any(content.IsCounted) || content.Chosen == TopCategory.Game && part.Sum(file => file.Stamp.Size) * 100 >= content.Size;

        // 怎么算要和核对的时候一样，见 SeenFile.Recorded
        Tally Sum(IEnumerable<(MainFile File, string Name)> files) => files.Aggregate(default(Tally), (sum, one) => sum + Tally.Of(one.Name, one.File.Stamp.Size, content.Chosen, content.IsCounted(one.File)));

        bool IsApart(string at) => Find(at) is { } device && Find(Path.GetDirectoryName(at)!) is { } outside && device != outside;
        string? Find(string at) => devices.TryGetValue(at, out var device) ? device : devices[at] = ReadDevice(Path.Combine(path, at));
        string? Read(string at) => storages.TryGetValue(at, out var device) ? device : storages[at] = ReadDevice(at);

        ApartFolder Describe(string at, IEnumerable<MainFile> part)
        {
            var folder = new DirectoryInfo(Path.Combine(path, at));
            var target = folder.LinkTarget is { } text ? LinkTarget.Of(path, folder, text).Key : null;
            var others = target != null ? [] : twins.Value[Path.GetFileName(at)].Where(other => other != at).Take(50).Select(StampMatch.Hash).ToArray();
            return new(at, Find(at)!, Sum(part.Select(file => (file, StampMatch.HashName(file.Path)))), target, FindStorage(folder.FullName, Read).Root, others.Length == 0 ? null : string.Join('.', others));
        }
    }

    /// <summary>
    /// 文件夹里的一个文件，列出来之后可能换掉了，也可能又写了一些。大小和时间要和标识一次读到的一样，或者读它们的前后标识一样，才是同一个文件的。
    /// 只看前一种不行：一直在往里写的，每次看都不一样，没有标识的话，写完之后就证明不了还是它。
    /// </summary>
    private MainFile IdentifyInside(string folder, MainFile file)
    {
        var (path, before) = (Path.Combine(folder, file.Path), default(string));
        for (var tries = 1; tries <= 3; tries++)
        {
            var now = Inspect(path);
            if (now.Stamp == file.Stamp || tries > 1 && now.Identity == before) return file with { Identity = now.Identity };
            if (FileStamp.Read(path) is not { } stamp) break; // 刚刚删掉或者改了名
            (before, file) = (now.Identity, file with { Stamp = stamp });
        }
        return file;
    }

    /// <summary>测试用它模拟列到一半出错。</summary>
    internal virtual MediaSource Describe(string path) => new(path);

    private async Task<(bool Answered, T? Value)> ReadAsync<T>(string path, Func<T> read, TimeSpan limit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        path = Path.GetFullPath(path);
        foreach (var (_, stuck) in FindStuck(path))
        {
            var rest = stuck.StartedAt + limit - DateTime.UtcNow;
            if (rest > TimeSpan.Zero) await Task.WhenAny(stuck.Call, Task.Delay(rest, ct));
            ct.ThrowIfCancellationRequested();
            if (!stuck.Call.IsCompleted) return (false, default);
        }

        var (current, startedAt, progress) = (path, DateTime.UtcNow, new Progress());
        var call = Task.Factory.StartNew(() =>
        {
            _reading = progress;
            // 从上往下逐级访问，卡住时就知道没有答复的是哪个目录，不会连累别的存储。
            foreach (var folder in Parents(path)) Touch(current = folder);
            Touch(current = path);
            return read();
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        // 调用方取消之后，卡住的调用仍然要记下来。
        return await ReturnsAsync(call, limit, startedAt, progress, () => current).WaitAsync(ct) ? (true, await call) : (false, default);
    }

    /// <summary>它所在的目录上没有返回、而且还没到再试一次的时间的调用。</summary>
    private KeyValuePair<string, Stuck>[] FindStuck(string path) => _stuck.Where(s =>
        !s.Value.Call.IsCompleted && DateTime.UtcNow < s.Value.RetryAt && SourcePresence.IsInside(s.Key, path)).ToArray();

    internal bool IsStuck(string path) => FindStuck(path).Length > 0;

    /// <summary>访问一级目录或文件，存储没有答复时不会返回。测试用它模拟断开的网络盘。</summary>
    protected virtual void Touch(string path) => SourcePresence.Probe(path);

    /// <summary>这个位置现在有什么。测试用它模拟读取出错、文件系统不提供标识。</summary>
    internal virtual FoundFile Inspect(string path)
    {
        var (state, isFolder) = SourcePresence.Inspect(path);
        var (identity, stamp) = state == PathState.Present ? FileIdentity.ReadWithStamp(path) : default;
        return new FoundFile(state, isFolder, identity) { Stamp = isFolder ? null : stamp };
    }

    /// <summary>文件夹自己的标识，里面空着也给。测试用它模拟换了一块存储、文件系统不提供标识。</summary>
    internal virtual string? Identify(string folder) => FileIdentity.Read(folder);

    private async Task<bool> ReturnsAsync(Task call, TimeSpan limit, DateTime startedAt, Progress progress, Func<string> current)
    {
        while (limit - Stopwatch.GetElapsedTime(Volatile.Read(ref progress.At)) is var rest && rest > TimeSpan.Zero)
        {
            try
            {
                await call.WaitAsync(rest);
                return true;
            }
            catch (TimeoutException) when (!call.IsCompleted) { } // 等的时候可能有了进展
        }
        if (call.IsCompleted) return true;
        var folder = current();
        var wait = _stuck.TryGetValue(folder, out var earlier) && !earlier.Call.IsCompleted ? earlier.Wait * 2 : RetryAfter;
        if (wait > MaxRetryAfter) wait = MaxRetryAfter;
        var stuck = _stuck[folder] = new(call, startedAt, DateTime.UtcNow + wait, wait);
        _ = call.ContinueWith(_ => _stuck.TryRemove(KeyValuePair.Create(folder, stuck)), TaskScheduler.Default);
        Log.Warning("存储没有答复，暂时按不可访问处理: {Path}", folder);
        return false;
    }

    private static Stack<string> Parents(string path)
    {
        var parents = new Stack<string>();
        for (var folder = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path)); !string.IsNullOrEmpty(folder);
             folder = Path.GetDirectoryName(folder))
            parents.Push(folder);
        return parents;
    }
}
