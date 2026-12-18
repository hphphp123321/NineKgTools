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
    public static PathState Probe(string path)
    {
        try
        {
            File.GetAttributes(path);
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

    public static bool IsInside(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
               !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal);
    }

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

    /// <summary>
    /// 系统明确回答路径不存在，并且能确认它所在的位置当前是读得到的，才算来源已被移走或删除。
    /// 路径本身读不到（所在子目录没有权限、I/O 出错）时无法判断，不算缺失。
    /// 参照物是它所在的监控目录；不在任何监控目录下的路径（拖入识别的移动硬盘、已从配置移除的目录）
    /// 以它的上一级目录为准。参照目录不存在、读不了或是空的，都可能只是磁盘没接上，同样不算。
    /// </summary>
    public static bool IsConfirmedMissing(string path, IEnumerable<string> watchFolders)
    {
        if (Probe(path) != PathState.Missing) return false;
        var reference = watchFolders.Where(folder => !string.IsNullOrWhiteSpace(folder)).Select(Path.GetFullPath)
            .Where(folder => IsInside(folder, path)).OrderByDescending(folder => folder.Length).FirstOrDefault()
            ?? Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path));
        return !string.IsNullOrEmpty(reference) && CanInspect(reference, out _);
    }

    /// <summary>把位于 <paramref name="from"/> 之下（或就是它）的路径换到 <paramref name="to"/>，其余路径原样返回。</summary>
    public static string? Rebase(string? path, string from, string to)
    {
        if (string.IsNullOrEmpty(path)) return path;
        if (string.Equals(path, from, PathComparison)) return to;
        var prefix = from + Path.DirectorySeparatorChar;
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
