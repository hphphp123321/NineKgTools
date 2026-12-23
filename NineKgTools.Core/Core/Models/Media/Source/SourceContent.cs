using NineKgTools.Core.Models.Categories;
using Serilog;

namespace NineKgTools.Core.Models.Media.Source;

/// <summary>
/// 来源在磁盘上的内容。文件夹要列出里面的全部文件，断开的网络盘可能一直没有答复，要通过
/// <see cref="Services.Files.StorageProbe"/> 限时读取。
/// </summary>
/// <param name="Size">全部文件的大小，单位字节。</param>
/// <param name="Files">每种类型的文件各有几个。</param>
public sealed record SourceContent(long Size, IReadOnlyDictionary<TopCategory, int> Files)
{
    /// <summary>最大的那个文件，路径相对来源，来源就是单个文件时为空。之后用它分辨是不是换了内容。</summary>
    internal (string Path, long Size, DateTime Modified)? Largest { get; private init; }

    public int FileCount => Files.Values.Sum();

    /// <summary>里面有多种文件时按这个顺序决定分类。</summary>
    public TopCategory Category => new[] { TopCategory.Game, TopCategory.Video, TopCategory.Audio, TopCategory.Picture, TopCategory.Text }
        .FirstOrDefault(Files.ContainsKey, TopCategory.Unknown);

    public static SourceContent Read(string path, bool isFolder)
    {
        var files = new Dictionary<TopCategory, int>();
        var size = 0L;
        (string, long Size, DateTime)? largest = null;
        try
        {
            foreach (var file in isFolder ? new DirectoryInfo(path).GetFiles("*", SearchOption.AllDirectories) : [new FileInfo(path)])
            {
                if (!file.Exists) continue;
                var kind = MediaSourceExtensions.GetMediaTopCategory(file.Name);
                files[kind] = files.GetValueOrDefault(kind) + 1;
                size += file.Length;
                if (largest is not { } known || file.Length > known.Size)
                    largest = (isFolder ? Path.GetRelativePath(path, file.FullName) : "", file.Length, file.LastWriteTimeUtc);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Log.Error(ex, "读取来源的内容失败：{Path}", path);
        }
        return new SourceContent(size, files) { Largest = largest };
    }
}
