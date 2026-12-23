using System.Globalization;
using NineKgTools.Core.Models.Media.Source;

namespace NineKgTools.Core.Services.Files;

/// <summary>
/// 还没入库的来源上记着识别时看到的是哪个文件，入库时用来发现同一个位置换成了另一个，不作为移动的凭据。
/// 文件夹另外记下里面最能代表作品的那个文件，见 <see cref="SourceContent.Main"/>：里面的内容全换掉了，文件夹自己可能一点都没变。
/// </summary>
/// <remarks>
/// 文件还在时，创建时间不同，而且大小或修改时间也不同，才算换过，单看一样都会误判：
/// Samba 没有真正的创建时间，播放一次、往文件夹里放张封面，报出来的就变了，把整个库拷到新硬盘后也会变；编辑过标签后，大小和修改时间会变。
/// </remarks>
/// <param name="Identity">来源自己的标识，见 <see cref="FileIdentity"/>。文件系统不提供时为空字符串。</param>
/// <param name="MainIdentity">文件夹里那个文件的标识。</param>
/// <param name="Name">文件夹里那个文件的相对路径，来源就是单个文件时为空字符串。</param>
internal sealed record SeenFile(string Identity, long Size, DateTime Modified, string MainIdentity, string Name)
{
    private static SeenFile? Parse(string? seen) => seen?.Split('|', 5) is [var identity, var size, var modified, var main, var name] &&
        long.TryParse(size, CultureInfo.InvariantCulture, out var length) && long.TryParse(modified, CultureInfo.InvariantCulture, out var ticks)
            ? new SeenFile(identity, length, new DateTime(ticks, DateTimeKind.Utc), main, name) : null;

    /// <summary>来源自己的标识。已入库的来源记的就是它。</summary>
    public static string? ReadIdentity(string? seen) => seen?.Split('|', 2)[0];

    /// <returns>没有办法分辨时为空：没能读全，或者单个文件而文件系统不提供标识。</returns>
    public static string? Describe(string? identity, SourceContent? content) =>
        content?.Main is not { } file || identity == null && file.Path.Length == 0 ? null
            : string.Create(CultureInfo.InvariantCulture, $"{identity}|{file.Size}|{file.Modified.Ticks}|{file.Identity}|{file.Path}");

    /// <summary>改名之后还是那个文件，只更新位置带来的标识。</summary>
    public static string? Follow(string? seen, string? identity) => identity != null && seen?.IndexOf('|') is >= 0 and var i ? identity + seen[i..] : seen;

    /// <summary>识别之后，这个位置上的内容怎么变了。要访问磁盘，通过 <see cref="StorageProbe"/> 调用。</summary>
    /// <param name="seen">识别时的记录。没有记录时看不出来，不算换过。</param>
    /// <param name="identity">来源现在的标识。</param>
    /// <returns>换过时说明换了什么，没有换过时为空。</returns>
    /// <exception cref="IOException">里面的内容现在读不到，看不出来。</exception>
    public static string? FindReplacement(string? seen, string? identity, string path, Func<string, FoundFile> inspect)
    {
        if (Parse(seen) is not { } before) return null;
        var isNew = FileIdentity.WasCreatedAtAnotherTime(before.Identity, identity);
        if (before.Name.Length == 0) return isNew && !before.HasSameContent(path) ? "这个位置的文件在识别之后换过" : null;

        var file = Path.Combine(path, before.Name);
        var found = inspect(file);
        switch (found.State)
        {
            case PathState.Present:
                isNew |= FileIdentity.WasCreatedAtAnotherTime(before.MainIdentity, found.Identity);
                return isNew && !before.HasSameContent(file) ? $"文件夹里的“{before.Name}”在识别之后换过" : null;
            case PathState.Missing when before.FindRenamed(path, inspect):
                return null;
            case PathState.Missing when !before.IsOnADisconnectedStorage(path, inspect):
                return $"文件夹里的“{before.Name}”在识别之后不见了";
            default:
                throw new IOException($"读不到识别时看到的文件: {file}");
        }
    }

    /// <summary>还是不是刚才看到的那个文件，一点都没有变。用户核对过的就是它。</summary>
    public static bool IsUnchanged(string seen, string path) => Parse(seen) is { } before && before.HasSameContent(Path.Combine(path, before.Name));

    /// <summary>文件夹里单独挂载的存储断开之后，挂载点是空的，或者链接指向的位置不在了，不能说成里面的文件换过。</summary>
    private bool IsOnADisconnectedStorage(string source, Func<string, FoundFile> inspect)
    {
        for (var folder = Path.GetDirectoryName(Name); !string.IsNullOrEmpty(folder); folder = Path.GetDirectoryName(folder))
            if (inspect(Path.Combine(source, folder)).State is var state and not PathState.Missing) return state == PathState.Unknown;
        return false;
    }

    private bool HasSameContent(string path) => SourceContent.Follow(new FileInfo(path)) is { Exists: true } file &&
        file.Length == Size && IsSameTime(file.LastWriteTimeUtc, Modified);

    /// <summary>只是在文件夹里改了名、挪了位置。改名的同时编辑过标签的，还能从创建时间认出来。</summary>
    private bool FindRenamed(string folder, Func<string, FoundFile> inspect) => SourceContent.List(folder).Any(file => HasSameContent(file.FullName) ||
        string.Equals(file.Extension, Path.GetExtension(Name), StringComparison.OrdinalIgnoreCase) &&
        FileIdentity.WasCreatedAtTheSameTime(MainIdentity, inspect(file.FullName).Identity));

    // 有的文件系统只精确到两秒，拷过去再拷回来，不到一秒的部分就没有了。
    private static bool IsSameTime(DateTime a, DateTime b) => a == b ||
        (a.Ticks % TimeSpan.TicksPerSecond == 0 || b.Ticks % TimeSpan.TicksPerSecond == 0) && (a - b).Duration() <= TimeSpan.FromSeconds(2);
}
