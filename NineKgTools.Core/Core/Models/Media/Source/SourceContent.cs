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
    /// <summary>最大的那个文件，路径相对来源，来源就是单个文件时为空。之后用它分辨是不是换了内容。</summary>
    internal (string Path, long Size, DateTime Modified)? Largest { get; private init; }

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

    public static SourceContent Read(string path, bool isFolder)
    {
        var files = new Dictionary<TopCategory, int>();
        var size = 0L;
        (string, long Size, DateTime)? largest = null;
        try
        {
            foreach (var entry in isFolder ? new DirectoryInfo(path).EnumerateFiles("*", Everything) : [new FileInfo(path)])
            {
                if (!entry.Exists) continue;
                var (kind, file) = (MediaSourceExtensions.GetMediaTopCategory(entry.Name), Follow(entry));
                files[kind] = files.GetValueOrDefault(kind) + 1;
                size += file.Length;
                if (largest is not { } known || file.Length > known.Size)
                    largest = (isFolder ? Path.GetRelativePath(path, entry.FullName) : "", file.Length, file.LastWriteTimeUtc);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Log.Warning(ex, "没能读全来源的内容：{Path}", path);
            return new SourceContent(0, files) { IsPartial = true };
        }
        return new SourceContent(size, files) { Largest = largest };
    }
}
