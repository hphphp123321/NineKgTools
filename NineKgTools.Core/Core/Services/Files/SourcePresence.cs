namespace NineKgTools.Core.Services.Files;

/// <summary>区分“来源确实不在了”和“所在目录暂时读不到”。后者不能当成缺失处理。</summary>
internal static class SourcePresence
{
    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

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
    /// 路径不存在，并且能确认它所在的位置当前是读得到的，才算来源已被移走或删除。
    /// 参照物是它所在的监控目录；不在任何监控目录下的路径（拖入识别的移动硬盘、已从配置移除的目录）
    /// 以它的上一级目录为准。参照目录不存在、读不了或是空的，都可能只是磁盘没接上，不能当成缺失。
    /// </summary>
    public static bool IsConfirmedMissing(string path, IEnumerable<string> watchFolders)
    {
        if (Exists(path)) return false;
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
}
