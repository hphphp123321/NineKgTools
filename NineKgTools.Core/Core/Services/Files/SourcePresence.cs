using NineKgTools.Core.Models.Media.Source;

namespace NineKgTools.Core.Services.Files;

/// <summary>一次探测的结论。读不到不等于不存在。</summary>
internal enum PathState
{
    /// <summary>路径存在。</summary>
    Present,

    /// <summary>系统明确回答没有这个名字。</summary>
    Missing,

    /// <summary>没有权限、I/O 出错或设备未就绪，无法判断。</summary>
    Unknown
}

/// <summary>区分“来源确实不在了”和“暂时读不到”。后者不能当成缺失处理。</summary>
internal static class SourcePresence
{
    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// File.Exists 和 Directory.Exists 在没有权限或 I/O 出错时同样返回 false，分不出“不在了”和“读不到”。
    /// 这里直接读取属性：只有系统回答没有这个名字才算缺失，其余失败一律是无法判断。
    /// </summary>
    public static PathState Probe(string path) => Read(path, out _);

    /// <summary>
    /// 这个位置现在能不能读到，是不是文件夹。链接还在、指向的位置却读不到，或者文件夹里是空的，都可能只是存储没有接上，无法判断。
    /// </summary>
    public static (PathState State, bool IsFolder) Inspect(string path)
    {
        var state = Read(path, out var attributes);
        var isFolder = attributes.HasFlag(FileAttributes.Directory);
        try
        {
            if (state == PathState.Present && attributes.HasFlag(FileAttributes.ReparsePoint) &&
                (isFolder ? Directory.ResolveLinkTarget(path, true) : File.ResolveLinkTarget(path, true)) is { Exists: false })
                state = PathState.Unknown;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { state = PathState.Unknown; }
        if (state == PathState.Present && isFolder && !CanInspect(path, out _)) state = PathState.Unknown;
        return (state, isFolder);
    }

    private static PathState Read(string path, out FileAttributes attributes)
    {
        attributes = default;
        try
        {
            attributes = File.GetAttributes(path);
            return PathState.Present;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return PathState.Missing;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException or System.Security.SecurityException)
        {
            return PathState.Unknown;
        }
    }

    public static bool Exists(string path) => Probe(path) == PathState.Present;

    /// <summary>还在，而且就叫这个名字，大小写也一样。看不出来的也算。</summary>
    public static bool IsExact(string path) => FindSpelling(path) == path;

    /// <summary>
    /// 按这个写法找得到的，现在叫什么名字。Windows、macOS 和很多移动硬盘、网络盘不区分大小写，只改了大小写的，按原来的写法也找得到，要看文件夹里列出来的是哪一种。
    /// </summary>
    /// <returns>完整的路径。写法没有变的、看不出来的就是 <paramref name="path"/>，不在了的为空。</returns>
    public static string? FindSpelling(string path)
    {
        try { return ReadSpelling(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return path; }
    }

    /// <summary>两个路径只有大小写不一样，从外往里，到哪一级文件夹写法还是一样的。盘符写法不一样时就是盘符。</summary>
    public static string FindCommonFolder(string one, string other)
    {
        while (one != other && Path.GetDirectoryName(one) is { } folder) (one, other) = (folder, Path.GetDirectoryName(other)!);
        return one;
    }

    /// <summary>只有大小写不一样的两个路径，差的只是盘符或者网络共享的名字。它们从来不分大小写，里面的写法一样就是同一个位置。</summary>
    public static bool DifferOnlyInRoot(string one, string other) => one[Path.GetPathRoot(one)!.Length..] == other[Path.GetPathRoot(other)!.Length..];

    /// <summary>同 <see cref="FindCommonFolder"/>，盘符写法不一样的不算。</summary>
    public static string FindFork(string one, string other) => FindCommonFolder(one, Path.GetPathRoot(one) + other[Path.GetPathRoot(other)!.Length..]);

    /// <summary>
    /// 只有大小写不一样的两个路径，第一处不一样的那一级，两种写法都列得出来。那就是两个，不用再看里面：其中一个可能是断开了的网络盘，一看就没有答复。
    /// </summary>
    /// <returns>列不出来的也是 false，要接着往里看。</returns>
    public static bool AreListedApart(string one, string other)
    {
        var folder = FindFork(one, other);
        if (folder == one) return false;
        string GetName(string path) => path[folder.Length..].TrimStart(Path.DirectorySeparatorChar).Split(Path.DirectorySeparatorChar)[0];
        try
        {
            var listed = StorageProbe.Reporting(Directory.EnumerateFileSystemEntries(folder)).Select(entry => Path.GetFileName(entry)).ToHashSet();
            return listed.Contains(GetName(one)) && listed.Contains(GetName(other));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// 按这个写法找得到的，磁盘上实际是哪个位置：从 <paramref name="folder"/> 往里一级一级地看，每一级都换成列出来的写法。两种写法看出来一样的，说的是同一个位置。
    /// </summary>
    /// <returns>不在了的为空。</returns>
    /// <exception cref="IOException">读不到，看不出来。没有权限时是 <see cref="UnauthorizedAccessException"/>。</exception>
    public static string? FindPlace(string path, string folder) => path.Length <= folder.Length ? folder
        : FindPlace(Path.GetDirectoryName(path)!, folder) is { } parent ? ReadSpelling(Path.Combine(parent, Path.GetFileName(path))) : null;

    private static string? ReadSpelling(string path)
    {
        if (Probe(path) is var state and not PathState.Present) return state == PathState.Missing ? null : throw new IOException($"读不到: {path}");
        var (folder, name) = (Path.GetDirectoryName(path)!, Path.GetFileName(path));
        // 换一种大小写就找不到的，区分大小写，不用列出来
        if (FlipCase(name) is var other && (other == name || !Path.Exists(Path.Combine(folder, other)))) return path;
        var same = StorageProbe.Reporting(Directory.EnumerateFileSystemEntries(folder)).Select(entry => Path.GetFileName(entry)).Where(entry => string.Equals(entry, name, StringComparison.OrdinalIgnoreCase)).ToArray();
        return same.Length == 0 || same.Contains(name) ? path : Path.Combine(folder, same[0]);
    }

    /// <summary>大写换成小写，小写换成大写。有英文字母时只换它们，别的字母怎样算一样，每种文件系统不完全相同。</summary>
    public static string FlipCase(string name)
    {
        var hasEnglish = name.Any(char.IsAsciiLetter);
        return string.Concat(name.Select(c => hasEnglish && !char.IsAsciiLetter(c) ? c : char.IsUpper(c) ? char.ToLowerInvariant(c) : char.ToUpperInvariant(c)));
    }

    public static bool IsInside(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
               !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal);
    }

    /// <summary>在它里面，不是它自己。只有大小写不一样的，不知道是同一个还是旁边的另一个，都不算。</summary>
    public static bool IsNested(string root, string path) => IsInside(root, path) && !IsInside(path, root);

    /// <summary>NAS 断开时挂载点本身可能仍存在，但呈现为空目录。只有能列出内容的目录才可信。</summary>
    public static bool CanInspect(string root, out string reason)
    {
        try
        {
            if (Directory.EnumerateFileSystemEntries(root).Any())
            {
                reason = "";
                return true;
            }
            reason = "目录为空";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            reason = ex.GetType().Name;
        }
        return false;
    }

    /// <summary>文件夹读得到，里面什么都没有。</summary>
    public static bool IsEmpty(string folder)
    {
        try { return !Directory.EnumerateFileSystemEntries(folder).Any(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// 系统说没有这个名字，其实是它所在的那块存储没有接上：往上找到还在的那一级文件夹，它是一个指向的位置不在了的链接，或者是空的挂载点。
    /// </summary>
    /// <param name="root">最多往上找到这一级。</param>
    /// <param name="isSeparate">它和 <paramref name="root"/> 不在同一块存储上。在同一块存储上的，空文件夹就是真的空了，不能一直说读不到。</param>
    public static bool IsDisconnected(string path, string root, bool isSeparate, Func<string, FoundFile> inspect)
    {
        for (var folder = Path.GetDirectoryName(path); folder != null && IsInside(root, folder); folder = Path.GetDirectoryName(folder))
            if (inspect(folder).State is var state and not PathState.Missing) return state == PathState.Unknown && (isSeparate || !IsEmpty(folder));
        return false;
    }

    /// <summary>
    /// 来源所在的那一级目录当前读得到，并且里面还有别的内容。
    /// 监控目录本身可读时，里面单独挂载的存储仍可能离线：挂载点只剩一个空目录，或者是一个目标暂时不可达的目录链接。
    /// 这时系统对来源路径的回答同样是“没有这个名字”，只有看它的上一级目录才分辨得出来。
    /// </summary>
    public static bool CanInspectParent(string path)
    {
        var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path));
        return !string.IsNullOrEmpty(parent) && CanInspect(parent, out _);
    }

    /// <summary>
    /// 系统明确回答路径不存在，并且能确认它所在的位置当前是读得到的，才算来源已被移走或删除。
    /// 路径本身读不到（所在子目录没有权限、I/O 出错）时无法判断，不算缺失。
    /// 先看来源的上一级目录，它还位于某个监控目录之下时再看最近的那个监控目录。
    /// 任何一个不存在、读不了或是空的，都可能只是磁盘没接上，同样不算。
    /// 代价是：移走某个文件夹里最后一个来源、或连同上一级文件夹一起移走时，也无法确认，需要用户自己处理。
    /// </summary>
    public static bool IsConfirmedMissing(string path, IEnumerable<string> watchFolders)
    {
        if (Probe(path) != PathState.Missing || !CanInspectParent(path)) return false;
        var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path))!;
        var root = watchFolders.Where(folder => !string.IsNullOrWhiteSpace(folder))
            .Select(folder => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)))
            .Where(folder => IsInside(folder, path)).OrderByDescending(folder => folder.Length).FirstOrDefault();
        // 上一级目录就是监控目录时已经检查过了。
        return root == null || SourceDiscovery.PathComparer.Equals(root, parent) || CanInspect(root, out _);
    }

    /// <summary>把位于 <paramref name="from"/> 之下（或就是它）的路径换到 <paramref name="to"/>，其余路径原样返回。</summary>
    public static string? Rebase(string? path, string from, string to)
    {
        if (string.IsNullOrEmpty(path)) return path;
        if (string.Equals(path, from, PathComparison)) return to;
        var prefix = Path.EndsInDirectorySeparator(from) ? from : from + Path.DirectorySeparatorChar; // 盘符的根目录自己就带着
        return path.StartsWith(prefix, PathComparison) ? Path.Combine(to, path[prefix.Length..]) : path;
    }

    /// <summary>
    /// 库记录从 <paramref name="old"/> 改挂到 <paramref name="target"/> 之后使用的入口文件。
    /// 来源可能从单个文件变成文件夹（整理进专辑目录），也可能反过来，只替换路径前缀会得到一个目录或不存在的路径。
    /// 依次尝试：原入口在新位置的对应文件、新文件夹里的同名文件、本次识别为新来源确定的入口、新来源本身（单个文件）。
    /// 取第一个确实存在的文件；都不成立时返回 null，由用户重新选择。
    /// </summary>
    public static string? ResolveEntry(MediaSource old, MediaSource target)
    {
        var candidates = new List<string?>();
        if (old.EntryFilePath is { Length: > 0 } entry)
        {
            candidates.Add(Rebase(entry, old.FullPath, target.FullPath));
            if (target.IsFolder) candidates.Add(Path.Combine(target.FullPath, Path.GetFileName(entry)));
        }
        candidates.Add(target.EntryFilePath);
        if (!target.IsFolder) candidates.Add(target.FullPath);
        return candidates.FirstOrDefault(candidate => !string.IsNullOrEmpty(candidate) && File.Exists(candidate));
    }
}
