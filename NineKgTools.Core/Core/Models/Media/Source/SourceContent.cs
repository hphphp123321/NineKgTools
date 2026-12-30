using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Services.Files;
using Serilog;

namespace NineKgTools.Core.Models.Media.Source;

/// <summary>
/// 来源在磁盘上的内容。文件夹要列出里面的全部文件，断开的网络盘可能一直没有答复，要通过
/// <see cref="StorageProbe"/> 限时读取。
/// </summary>
/// <param name="Size">全部文件的大小，单位字节。没能读全时为 0，不能把一部分当成全部。</param>
/// <param name="Files">每种类型的文件各有几个。</param>
public sealed record SourceContent(long Size, IReadOnlyDictionary<TopCategory, int> Files)
{
    /// <summary>
    /// 最能代表这部作品的文件，从大到小，之后用它们分辨是不是换了内容：决定分类的那种文件，封面和扫描图不算。游戏看全部文件，各个游戏的启动程序可能一模一样。
    /// 每种扩展名取最大的几个，这样同一首歌的几种格式都有，删掉其中一种也认得出来。
    /// </summary>
    internal IReadOnlyList<MainFile> MainFiles { get; init; } = [];

    /// <summary>上面这些是按哪一类挑的。</summary>
    internal TopCategory Chosen { get; init; }

    /// <summary>没有挑进 <see cref="MainFiles"/> 的：同一类里剩下的，还有视频旁边的歌，封面、扫描图和字幕不算。游戏是剩下的全部。要合起来比的见 <see cref="IsCounted"/>。</summary>
    internal IReadOnlyList<MainFile> Rest { get; init; } = [];

    /// <summary>剩下的里面要合起来比的，见 <see cref="OtherFiles"/>。游戏里只看程序、图片、声音和视频：存档、日志和设置玩一次就会变，用户打开游戏核对一下，不能就说内容又变了。</summary>
    internal bool IsCounted(MainFile file) => Chosen != TopCategory.Game || MediaSourceExtensions.GetMediaTopCategory(file.Path) is not (TopCategory.Unknown or TopCategory.Text);

    /// <summary>放着它的那个文件夹，见 <see cref="FileIdentity"/>。</summary>
    internal string? Home { get; init; }

    /// <summary>最大的那个文件的内容样本，见 <see cref="ContentPrint.ReadBrief"/>。用户点的识别才取，标识就能证明是哪一个的也不取。没有取的为空，没能读到的是空的文字。</summary>
    internal string? Print { get; init; }

    /// <summary>
    /// 和最大的那个一样大、修改时间也一样的一共有几个，连它自己。取过样本的那一个不见了的时候，靠它分清是删掉了，还是整个换成了碰巧一样长的另一部。
    /// </summary>
    internal int Alike { get; init; }

    /// <summary>每种扩展名取几个。</summary>
    internal const int Kept = 10;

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

    internal static IEnumerable<FileInfo> List(string folder) => StorageProbe.Reporting(new DirectoryInfo(folder).EnumerateFiles("*", Everything));

    /// <param name="category">按哪一类挑代表作品的文件，默认按里面有什么决定。</param>
    public static SourceContent Read(string path, bool isFolder, TopCategory? category = null)
    {
        var files = new Dictionary<TopCategory, int>();
        var size = 0L;
        var found = new List<(TopCategory Kind, MainFile File)>();
        try
        {
            foreach (var entry in isFolder ? List(path) : [new FileInfo(path)])
            {
                if (!entry.Exists) continue;
                var (kind, file) = (MediaSourceExtensions.GetMediaTopCategory(entry.Name), Follow(entry));
                files[kind] = files.GetValueOrDefault(kind) + 1;
                size += file.Length;
                found.Add((kind, new MainFile(isFolder ? Path.GetRelativePath(path, entry.FullName) : "", FileStamp.Read(file))));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Log.Warning(ex, "没能读全来源的内容：{Path}", path);
            return new SourceContent(0, files) { IsPartial = true };
        }
        var content = new SourceContent(size, files);
        var chosen = category ?? content.Category;
        var main = LargestFirst(found.Where(f => chosen is TopCategory.Game or TopCategory.Unknown || f.Kind == chosen).Select(f => f.File)
            .GroupBy(f => Path.GetExtension(f.Path), StringComparer.OrdinalIgnoreCase).SelectMany(kind => LargestFirst(kind).Take(Kept))).Take(30).ToArray();
        var rest = found.Where(f => chosen switch
        {
            TopCategory.Game or TopCategory.Unknown => true,
            TopCategory.Video => f.Kind is TopCategory.Video or TopCategory.Audio,
            _ => f.Kind == chosen
        }).Select(f => f.File).Except(main);
        return content with { Chosen = chosen, MainFiles = main, Rest = [.. rest], Alike = main is [var largest, ..] ? found.Count(f => largest.Stamp.Matches(f.File.Stamp)) : 0 };
    }

    /// <summary>换成刚刚又看过一遍的。</summary>
    /// <param name="main">还是那几个，有的又写了一些。</param>
    /// <param name="rest">同上，剩下的那些。</param>
    internal SourceContent With(IReadOnlyList<MainFile> main, IReadOnlyList<MainFile> rest) => this with
    {
        Size = Size + main.Concat(rest).Sum(f => f.Stamp.Size) - MainFiles.Concat(Rest).Sum(f => f.Stamp.Size),
        MainFiles = LargestFirst(main).ToArray(),
        Rest = rest
    };

    /// <summary>代表作品的文件还是那几个，大小和时间都一样，同一类里别的也是。</summary>
    /// <param name="byIdentity">标识也都没有变。</param>
    internal bool HasSameFiles(SourceContent other, bool byIdentity = false) => !IsPartial && !other.IsPartial && (OtherFiles.Of(Rest.Where(IsCounted)), OtherFiles.Of(other.Rest.Where(other.IsCounted))) is var (mine, its) && (byIdentity ? mine == its : mine?.Stamps == its?.Stamps) &&
        MainFiles.Select(f => (f.Path, f.Stamp, byIdentity ? f.Identity : null)).SequenceEqual(other.MainFiles.Select(f => (f.Path, f.Stamp, byIdentity ? f.Identity : null)));

    // 一样大的按名字排，每次选出来的才是同样的几个
    private static IEnumerable<MainFile> LargestFirst(IEnumerable<MainFile> files) => files.OrderByDescending(f => f.Stamp.Size).ThenBy(f => f.Path, StringComparer.Ordinal);
}

/// <param name="Path">相对来源的路径，来源就是单个文件时为空。</param>
/// <param name="Identity">见 <see cref="FileIdentity"/>。只有文件夹里面的才记，来源自己的另外有。</param>
internal sealed record MainFile(string Path, FileStamp Stamp, string? Identity = null);
