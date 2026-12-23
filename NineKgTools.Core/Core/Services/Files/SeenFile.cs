using System.Globalization;
using NineKgTools.Core.Models.Media.Source;

namespace NineKgTools.Core.Services.Files;

/// <summary>
/// 还没入库的来源上记着识别时看到的是哪个文件，入库时用来发现同一个位置换成了另一个，不作为移动的凭据。
/// 创建时间不同，而且最大的那个文件的大小或修改时间也不同，才算换过，单看一样都会误判：
/// Samba 没有真正的创建时间，播放一次、往文件夹里放张封面，报出来的就变了，把整个库拷到新硬盘后也会变；编辑过标签后，大小和修改时间会变。
/// </summary>
internal static class SeenFile
{
    /// <param name="identity">见 <see cref="FileIdentity"/>。文件系统不提供时没有办法分辨，返回空。</param>
    public static string? Describe(string? identity, SourceContent? content) => identity == null ? null
        : content?.Largest is { } file ? string.Create(CultureInfo.InvariantCulture, $"{identity}|{file.Size}|{file.Modified.Ticks}|{file.Path}") : identity;

    /// <summary>改名之后还是那个文件，只更新位置带来的标识。</summary>
    public static string? Follow(string? seen, string? identity) =>
        seen?.IndexOf('|') is > 0 and var i && identity != null ? identity + seen[i..] : seen;

    /// <summary>这个位置上是不是换成了另一个文件。要访问磁盘，通过 <see cref="StorageProbe"/> 调用。</summary>
    /// <param name="seen">识别时的记录。没有记录或者记录不全时看不出来，不算换过。</param>
    /// <param name="identity">现在的标识。</param>
    public static bool IsReplaced(string? seen, string? identity, string path)
    {
        if (seen?.Split('|', 4) is not [var before, var size, var modified, var name] || !FileIdentity.WasCreatedAtAnotherTime(before, identity)) return false;
        var file = SourceContent.Follow(new FileInfo(name.Length == 0 ? path : Path.Combine(path, name)));
        return !file.Exists || file.Length != long.Parse(size, CultureInfo.InvariantCulture) ||
               !IsSameTime(file.LastWriteTimeUtc, new DateTime(long.Parse(modified, CultureInfo.InvariantCulture), DateTimeKind.Utc));
    }

    // 有的文件系统只精确到两秒，拷过去再拷回来，不到一秒的部分就没有了。
    private static bool IsSameTime(DateTime a, DateTime b) => a == b ||
        (a.Ticks % TimeSpan.TicksPerSecond == 0 || b.Ticks % TimeSpan.TicksPerSecond == 0) && (a - b).Duration() <= TimeSpan.FromSeconds(2);
}
