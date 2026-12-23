using NineKgTools.Core.Models.Categories;
using Serilog;

namespace NineKgTools.Core.Models.Media.Source;

/// <summary>
/// 来源在磁盘上的内容。文件夹要列出里面的全部文件，断开的网络盘可能一直没有答复，要通过
/// <see cref="Services.Files.StorageProbe"/> 限时读取。
/// </summary>
/// <param name="Size">全部文件的大小，单位字节。没能读全时为 0，不能把一部分当成全部。</param>
/// <param name="Files">每种类型的文件各有几个。</param>
public sealed record SourceContent(long Size, IReadOnlyDictionary<TopCategory, int> Files)
{
    /// <summary>
    /// 最能代表这部作品的文件，之后用它分辨是不是换了内容：决定分类的那种文件里最大的一个，封面和扫描图不算。
    /// 游戏看全部文件里最大的，各个游戏的启动程序可能一模一样。
    /// </summary>
    internal MainFile? Main { get; init; }

    /// <summary>列到一半出错，只看到一部分文件。多半是存储在这时断开了。</summary>
    public bool IsPartial { get; internal init; }

    public int FileCount => Files.Values.Sum();

    /// <summary>里面有多种文件时按这个顺序决定分类。</summary>
    public TopCategory Category => new[] { TopCategory.Game, TopCategory.Video, TopCategory.Audio, TopCategory.Picture, TopCategory.Text }
        .FirstOrDefault(Files.ContainsKey, TopCategory.Unknown);

    // 没有权限的子文件夹跳过，不影响其他的。
    private static readonly EnumerationOptions Everything = new() { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = true };

    /// <summary>链接自己的大小和修改时间没有意义，要看它指向的文件。指向的文件读不到时只能看链接。</summary>
    internal static FileInfo Follow(FileInfo file)
    {
        try
        {
            return file.Attributes.HasFlag(FileAttributes.ReparsePoint) && file.ResolveLinkTarget(true) is FileInfo { Exists: true } target ? target : file;
        }
        catch (IOException) { return file; }
    }

    internal static IEnumerable<FileInfo> List(string folder) => new DirectoryInfo(folder).EnumerateFiles("*", Everything);

    public static SourceContent Read(string path, bool isFolder)
    {
        var files = new Dictionary<TopCategory, int>();
        var size = 0L;
        MainFile? largest = null;
        var largestOf = new Dictionary<TopCategory, MainFile>();
        try
        {
            foreach (var entry in isFolder ? List(path) : [new FileInfo(path)])
            {
                if (!entry.Exists) continue;
                var (kind, file) = (MediaSourceExtensions.GetMediaTopCategory(entry.Name), Follow(entry));
                files[kind] = files.GetValueOrDefault(kind) + 1;
                size += file.Length;
                if (largestOf.GetValueOrDefault(kind) is { } known && file.Length <= known.Size) continue;
                var found = largestOf[kind] = new MainFile(isFolder ? Path.GetRelativePath(path, entry.FullName) : "", file.Length, file.LastWriteTimeUtc);
                if (largest == null || found.Size > largest.Size) largest = found;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Log.Warning(ex, "没能读全来源的内容：{Path}", path);
            return new SourceContent(0, files) { IsPartial = true };
        }
        var content = new SourceContent(size, files);
        return content with { Main = content.Category is TopCategory.Game or TopCategory.Unknown ? largest : largestOf[content.Category] };
    }
}

/// <param name="Path">相对来源的路径，来源就是单个文件时为空。</param>
/// <param name="Identity">见 <see cref="Services.Files.FileIdentity"/>。只有文件夹里的才记，来源自己的另外有。</param>
internal sealed record MainFile(string Path, long Size, DateTime Modified, string? Identity = null);
