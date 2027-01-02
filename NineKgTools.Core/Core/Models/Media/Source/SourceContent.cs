using System.IO.Enumeration;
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

    /// <summary>没有挑进 <see cref="MainFiles"/> 的，剩下的全部。要比的见 <see cref="IsCounted"/>。</summary>
    internal IReadOnlyList<MainFile> Rest { get; init; } = [];

    /// <summary>放着它的那个文件夹，见 <see cref="FileIdentity"/>。</summary>
    internal string? Home { get; init; }

    /// <summary>里面有的在另一块存储上，见 <see cref="ApartFolder"/>。都在一起的没有。</summary>
    internal IReadOnlyList<ApartFolder> Apart { get; init; } = [];

    /// <summary>链接过来的文件。</summary>
    internal IReadOnlyList<LinkedFile> Linked { get; init; } = [];

    /// <summary>链接过来的文件夹，都还打得开。</summary>
    internal IReadOnlyList<LinkedFolder> Folders { get; init; } = [];

    /// <summary>里面的文件夹，相对来源的路径。空着的、链接过来的也在里面。</summary>
    internal IReadOnlyList<string> Places { get; init; } = [];

    /// <summary>看得到它，却不知道里面有什么的，见 <see cref="HiddenPart"/>。指着作品自己里面的链接不算，那是里面的没有了。</summary>
    internal IReadOnlyList<HiddenPart> Hidden { get; init; } = [];

    /// <summary>最大的那个文件的内容样本，见 <see cref="ContentPrint.ReadBrief"/>。用户点的识别才取，标识就能证明是哪一个的也不取。没有取的为空，没能读到的是空的文字。</summary>
    internal string? Print { get; init; }

    /// <summary>
    /// 同一类里，和最大的那个一样大、修改时间也一样的一共有几个，连它自己。取过样本的那一个不见了的时候，靠它分清是删掉了，还是整个换成了碰巧一样长的另一部。
    /// </summary>
    internal int Alike { get; init; }

    /// <summary>每种扩展名取几个。</summary>
    internal const int Kept = 10;

    /// <summary>一共最多取几个。</summary>
    internal const int MostKept = 30;

    /// <summary>列到一半出错，只看到一部分文件。多半是存储在这时断开了。</summary>
    public bool IsPartial { get; internal init; }

    public int FileCount => Files.Values.Sum();

    /// <summary>里面有多种文件时按这个顺序决定分类。</summary>
    public TopCategory Category => new[] { TopCategory.Game, TopCategory.Video, TopCategory.Audio, TopCategory.Picture, TopCategory.Text }
        .FirstOrDefault(Files.ContainsKey, TopCategory.Unknown);

    /// <summary>逐个列出里面全部的文件。没有权限的文件夹跳过，不影响其他的。</summary>
    private sealed class FileLister(string folder) : FileSystemEnumerator<FileInfo?>(folder, new() { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = true })
    {
        private readonly HashSet<string> _left = [Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder))]; // 还没有列完的，还有列出来是空的：有的 NFS 打得开，列的时候才说没有权限，看上去也是空的
        private readonly HashSet<string> _unseen = []; // 列得出名字，却看不到是什么样的，放着它们的是这些
        private readonly List<(string Path, bool IsLink)> _folders = [];
        private bool _isEmpty = true;

        /// <summary>都走完了之后，哪些没有权限。</summary>
        public IEnumerable<string> Denied => _left.Select(FindDenied).OfType<string>().Concat(_unseen);

        /// <summary>里面的文件夹，是不是链接。断开了的链接（<see cref="IsBroken"/>）只有 Windows 上才在这里：那里它自己也算文件夹，别的系统上和断开的文件链接一样，在列出来的里面。</summary>
        public IReadOnlyList<(string Path, bool IsLink)> Folders => _folders;

        protected override bool ShouldIncludeEntry(ref FileSystemEntry entry)
        {
            _isEmpty = false;
            return !entry.IsDirectory;
        }

        protected override FileInfo? TransformEntry(ref FileSystemEntry entry)
        {
            try { return (FileInfo)entry.ToFileSystemInfo(); }
            catch (UnauthorizedAccessException) when (entry.Directory.Length > entry.RootDirectory.Length)
            {
                _unseen.Add(entry.Directory.ToString());
                return null;
            }
        }

        protected override bool ShouldRecurseIntoEntry(ref FileSystemEntry entry)
        {
            _left.Add(entry.ToFullPath());
            _folders.Add((entry.ToFullPath(), entry.Attributes.HasFlag(FileAttributes.ReparsePoint)));
            return true;
        }

        protected override void OnDirectoryFinished(ReadOnlySpan<char> directory)
        {
            if (!_isEmpty) _left.Remove(directory.ToString());
            _isEmpty = true;
        }

        // 再列一次：空的、正在列的时候删掉了又放进来的不是。放着它的文件夹进不去的，是外面的那一个没有权限
        private static string? FindDenied(string folder)
        {
            try { return !SourcePresence.IsDenied(folder) ? null : Path.GetDirectoryName(folder) is { } outer && !CanEnter(outer) ? outer : folder; }
            catch (IOException) { return null; }
        }

        /// <summary>指向文件夹的链接断开了。Windows 上直接问在不在，说的是链接自己。</summary>
        public static bool IsBroken(string link)
        {
            try { return new DirectoryInfo(link).ResolveLinkTarget(returnFinalTarget: true) is { Exists: false }; }
            catch (IOException) { return true; } // 打不开的也是。刚好删掉了的，下面看不到它指着哪里
            catch (UnauthorizedAccessException) { return false; }
        }

        // 问一个没有的名字，答得出没有就是进得去。别的用户的 sshfs、rclone 连自己是什么样的都不让看，光看它分不清是谁没有权限
        private static bool CanEnter(string folder) => SourcePresence.Probe(Path.Combine(folder, Path.GetRandomFileName())) == PathState.Missing;
    }

    /// <summary>链接自己的大小和修改时间没有意义，要看它指向的文件。指向的文件读不到时只能看链接。</summary>
    internal static FileInfo Follow(FileInfo file)
    {
        try
        {
            return file.Attributes.HasFlag(FileAttributes.ReparsePoint) && file.ResolveLinkTarget(true) is FileInfo { Exists: true } target ? target : file;
        }
        catch (IOException) { return file; }
    }

    /// <param name="denied">哪些文件夹没有权限看，放在这里。不用知道的为空。</param>
    /// <param name="folders">同上，里面有哪些文件夹，见 <see cref="FileLister.Folders"/>。</param>
    internal static IEnumerable<FileInfo> List(string folder, HashSet<string>? denied = null, List<(string Path, bool IsLink)>? folders = null)
    {
        using var files = new FileLister(folder);
        while (files.MoveNext())
        {
            StorageProbe.Report();
            if (files.Current is { } file) yield return file;
        }
        denied?.UnionWith(files.Denied);
        folders?.AddRange(files.Folders);
    }

    /// <summary>系统和 NAS 自己放的不算作品的，里面只有这些时除外。</summary>
    internal static T[] DropSystemFiles<T>(T[] files, Func<T, string> read) => Array.FindAll(files, file => !IsSystemFile(read(file))) is { Length: > 0 } own ? own : files;

    /// <param name="category">按哪一类挑代表作品的文件，默认按里面有什么决定。</param>
    public static SourceContent Read(string path, bool isFolder, TopCategory? category = null)
    {
        var size = 0L;
        var (files, linked, hidden, denied) = (new List<(TopCategory Kind, MainFile File)>(), new List<LinkedFile>(), new List<HiddenPart>(), new HashSet<string>());
        var (listed, places, folders) = (new List<(string Path, bool IsLink)>(), new List<string>(), new List<LinkedFolder>());
        try
        {
            foreach (var entry in isFolder ? List(path, denied, listed) : [new FileInfo(path)])
            {
                if (!entry.Exists) continue;
                var (kind, file) = (MediaSourceExtensions.GetMediaTopCategory(entry.Name), Follow(entry));
                var one = new MainFile(isFolder ? Path.GetRelativePath(path, entry.FullName) : "", FileStamp.Read(file));
                if (isFolder && entry.Attributes.HasFlag(FileAttributes.ReparsePoint) && entry.LinkTarget is { } text) // 云盘还没有下载下来的也带着这个标记，不是链接
                {
                    if (!ReferenceEquals(file, entry)) linked.Add(new(one.Path, LinkTarget.Of(path, entry, text), file.Length));
                    else if (Hide(one.Path, entry, text)) continue; // 不知道指着的是什么，不能把链接自己当成里面的一个文件
                }
                size += file.Length;
                files.Add((kind, one));
            }
            foreach (var (folder, isLink) in listed)
            {
                var at = Path.GetRelativePath(path, folder);
                places.Add(at);
                if (!isLink || new FileInfo(folder) is not { LinkTarget: { } text } link) continue;
                if (FileLister.IsBroken(folder)) Hide(at, link, text);
                else folders.Add(new(at, LinkTarget.Of(path, link, text)));
            }
            if (denied.Any(folder => Path.GetRelativePath(path, folder) == ".")) throw new UnauthorizedAccessException($"没有权限列出里面有什么: {path}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Log.Warning(ex, "没能读全来源的内容：{Path}", path);
            return new SourceContent(0, CountKinds(files)) { IsPartial = true };
        }
        var found = DropSystemFiles([.. files], file => file.File.Path); // 缩略图不能让一本小说算成图片
        var content = new SourceContent(size, CountKinds(found));
        var chosen = category ?? content.Category;
        var own = found.Where(f => chosen is TopCategory.Game or TopCategory.Unknown || f.Kind == chosen).Select(f => f.File).ToArray();
        if (chosen == TopCategory.Unknown && own.Any(file => !IsCompanion(file.Path))) own = [.. own.Where(file => !IsCompanion(file.Path))];
        var main = LargestFirst(own.GroupBy(f => Path.GetExtension(f.Path), StringComparer.OrdinalIgnoreCase).SelectMany(kind => LargestFirst(kind).Take(Kept))).Take(MostKept).ToArray();
        var (pictures, notes) = (found.Where(f => f.Kind == TopCategory.Picture).Select(f => f.File).ToArray(), found.Where(f => f.Kind == TopCategory.Text && IsLoose(f.File)).Select(f => f.File).ToArray());
        return content with
        {
            Chosen = chosen,
            Linked = [.. linked.Where(link => !IsSystemFile(link.Path))],
            Folders = folders,
            Places = places,
            Hidden = [.. hidden.Concat(denied.Select(folder => new HiddenPart(Path.GetRelativePath(path, folder), Target: null, IsDenied: true))).Where(part => !IsSystemFile(part.Path)).OrderBy(part => part.Path, StringComparer.Ordinal)],
            MainFiles = main,
            Rest = [.. found.Select(f => f.File).Except(main)],
            CountsPictures = pictures.Length > Few && SizeOf(pictures) >= SizeOf(own) * (own.Length > Few ? 10 : 1) || own.Length <= Few && pictures.Length >= (chosen == TopCategory.Video ? Kept : Many) && SizeOf(pictures) * 4 >= SizeOf(own) ||
                chosen == TopCategory.Video && SizeOf(own) * 2 < SizeOf(found.Select(f => f.File)),
            CountsNotes = chosen is not (TopCategory.Game or TopCategory.Text) && SizeOf(notes) is var written && written >= Short && written * 10 >= SizeOf(own),
            Alike = main is [var largest, ..] ? found.Count(f => f.Kind == GetKind(largest.Path) && largest.Stamp.Matches(f.File.Stamp)) : 0
        };

        // 断开了的链接记下来，指着作品自己里面的不算。是没有权限的返回 true
        bool Hide(string at, FileInfo link, string text)
        {
            var (target, isDenied) = (LinkTarget.Of(path, link, text), IsDenied(link));
            if (isDenied || !SourcePresence.IsInside(path, target.In(path))) hidden.Add(new(at, target, isDenied));
            return isDenied;
        }

        // 链接指着的位置进不去，还在不在都不知道
        static bool IsDenied(FileInfo link)
        {
            try { _ = File.GetAttributes(link.ResolveLinkTarget(true)?.FullName ?? link.FullName); }
            catch (UnauthorizedAccessException) { return true; }
            catch (IOException) { }
            return false;
        }

        static Dictionary<TopCategory, int> CountKinds(IEnumerable<(TopCategory Kind, MainFile File)> files) => files.CountBy(file => file.Kind).ToDictionary();

        static long SizeOf(IEnumerable<MainFile> files) => files.Sum(f => f.Stamp.Size);
    }

    /// <summary>
    /// 剩下的里面，要整个都一样的时候才比的，见 <see cref="OtherFiles"/>。同一类里没有挑进去的，还有能单独算一部作品的：程序、视频、声音、压缩包、电子书。封面、扫描图、说明不算。
    /// 分类是按里面有什么决定的，小说旁边放一张封面就算图片，几十张图旁边放一段广告就算视频，放一首歌就算音频。所以不太短的文字也比，图片占了大头的（<see cref="CountsPictures"/>）、小说分成很多个很短的文件的（<see cref="CountsNotes"/>）也比。
    /// 游戏里只看程序、图片、声音和视频：存档、日志和设置玩一次就会变，用户打开游戏核对一下，不能就说内容又变了。
    /// </summary>
    internal bool IsCounted(MainFile file) => MayCount(Chosen, file) && (Chosen == TopCategory.Game || !IsLoose(file) || GetKind(file.Path) is var kind && (kind == Chosen || (kind == TopCategory.Picture ? CountsPictures : CountsNotes)));

    /// <summary>图片和很短的文字，平常当作封面、扫描图、说明，不算在要比的里面。旁边的正文没有了的时候，又有了很多的可能是另一部。</summary>
    internal static bool IsLoose(MainFile file) => GetKind(file.Path) is var kind && (kind == TopCategory.Picture || kind == TopCategory.Text && !IsBook(file.Path) && file.Stamp.Size < Short);

    /// <summary>可能代表作品的，见 <see cref="MainFiles"/>：决定分类的那一类。</summary>
    internal static bool MayLead(TopCategory chosen, MainFile file) => !IsSystemFile(file.Path) && (chosen == TopCategory.Game || GetKind(file.Path) == chosen && !(chosen == TopCategory.Unknown && IsCompanion(file.Path)));

    /// <summary>可能要比的。图片和很短的文字比不比另外看，见 <see cref="IsLoose"/>。</summary>
    internal static bool MayCount(TopCategory chosen, MainFile file) =>
        chosen == TopCategory.Game ? GetKind(file.Path) is not (TopCategory.Unknown or TopCategory.Text) : !IsCompanion(file.Path) && !IsSystemFile(file.Path);

    /// <summary>
    /// 多出来的不算变过：封面、扫描图、字幕、歌词、说明、链接，系统和 NAS 自己放的。游戏玩过一次留下的存档、日志和截图也是，新的程序、声音和视频不是玩出来的，存档叫 .bin 的除外。
    /// 本来就在、没有记下来的（<see cref="IsCounted"/>）都在这里面，不然没有变过的也会多出来。
    /// </summary>
    internal static bool MayAdd(TopCategory chosen, MainFile file) => (chosen, GetKind(file.Path)) switch
    {
        _ when IsCompanion(file.Path) || IsSystemFile(file.Path) => true,
        (TopCategory.Game, var kind) => kind is TopCategory.Unknown or TopCategory.Text or TopCategory.Picture || Path.GetExtension(file.Path).Equals(".bin", StringComparison.OrdinalIgnoreCase),
        var (own, kind) when kind == own => false,
        (_, TopCategory.Picture) => true,
        (_, TopCategory.Text) => !IsBook(file.Path),
        _ => false
    };

    /// <summary>不到这么大的文字当作说明。</summary>
    internal const int Short = 16 * 1024;

    /// <summary>决定分类的不超过这么几个，代表作品的可能不是它们。</summary>
    internal const int Few = 3;

    /// <summary>几首歌旁边有这么多张的是一套图，不是扫描图。</summary>
    internal const int Many = 20;

    /// <summary>
    /// 图片也要比，正文多半是它们：决定分类的不超过 <see cref="Few"/> 个，旁边的图片不止几张、比它们还大，或者占到它们的四分之一、又有很多张：视频多半是广告，十张以上就算，电影旁边的剧照一般不到四分之一；
    /// 歌旁边的要有 <see cref="Many"/> 张，单曲的扫描图一般没有这么多。再多的，图片有它们的十倍以上，一张专辑旁边的扫描图常常比歌还大，正文还是歌。视频加起来不到一半的也是。
    /// </summary>
    internal bool CountsPictures { get; init; }

    /// <summary>很短的文字也要比：一个个都像说明，加起来却不短，是分成很多章的小说。歌词、说明加起来一般不到。</summary>
    internal bool CountsNotes { get; init; }

    internal static TopCategory GetKind(string path) => MediaSourceExtensions.GetMediaTopCategory(path);

    private static bool IsBook(string path) => Path.GetExtension(path).ToLowerInvariant() is ".epub" or ".mobi";

    private static bool IsCompanion(string path) => Companions.Contains(Path.GetExtension(path));

    // 字幕、歌词、站点资料、链接、播放列表和校验
    private static readonly HashSet<string> Companions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".srt", ".ass", ".ssa", ".sub", ".idx", ".sup", ".vtt", ".smi", ".lrc", ".nfo", ".json", ".xml", ".yaml", ".yml", ".ini", ".opf", ".xmp", ".db", ".url", ".lnk", ".webloc", ".torrent",
        ".cue", ".log", ".m3u", ".m3u8", ".pls", ".sfv", ".md5", ".sha1", ".sha256"
    };

    // macOS 在不认识的存储上给每个文件另外放一个 ._ 开头的
    internal static bool IsSystemFile(string path) => path.Split(Path.DirectorySeparatorChar) is var parts && (parts.Any(FilesService.IsReserved) || parts[^1].StartsWith("._") || parts[^1] is ".DS_Store" or ".directory" or ".nomedia");

    /// <summary>换成刚刚又看过一遍的。</summary>
    /// <param name="main">还是那几个，有的又写了一些。</param>
    /// <param name="rest">同上，剩下的那些。</param>
    internal SourceContent With(IReadOnlyList<MainFile> main, IReadOnlyList<MainFile> rest) => this with
    {
        Size = Size + main.Concat(rest).Sum(f => f.Stamp.Size) - MainFiles.Concat(Rest).Sum(f => f.Stamp.Size),
        MainFiles = LargestFirst(main).ToArray(),
        Rest = rest
    };

    /// <summary>代表作品的文件还是那几个，大小和时间都一样，剩下的里面要比的也是。</summary>
    /// <param name="byIdentity">标识也都没有变。</param>
    internal bool HasSameFiles(SourceContent other, bool byIdentity = false)
    {
        return !IsPartial && !other.IsPartial && ListFiles(this).SetEquals(ListFiles(other)); // 列出来的先后不一定每次都一样

        HashSet<(string, FileStamp, string?)> ListFiles(SourceContent content) => [.. content.MainFiles.Concat(content.Rest.Where(content.IsCounted)).Select(f => (f.Path, f.Stamp, byIdentity ? f.Identity : null))];
    }

    // 一样大的按名字排，每次选出来的才是同样的几个
    private static IEnumerable<MainFile> LargestFirst(IEnumerable<MainFile> files) => files.OrderByDescending(f => f.Stamp.Size).ThenBy(f => f.Path, StringComparer.Ordinal);
}

/// <summary>
/// 作品里面的这个文件夹在另一块存储上：那一块单独挂载在这里，或者它是一个链接。作品自己的文件夹还读得到、这里面的却没有了的时候，靠它分清是删掉了，还是那一块没有接上，见 <see cref="StorageProbe.FindHidden"/>。
/// </summary>
/// <param name="Path">挂载点、链接自己的位置，相对来源的路径。一个个链接过去的文件，指着的放在同一个文件夹里的合成一条，这里为空。</param>
/// <param name="Device">是哪一块，见 <see cref="FileIdentity.ReadDevice"/>。</param>
/// <param name="Inside">里面有多少，封面、歌词这些平常不比的不算，见 <see cref="Tally.Of"/>。</param>
/// <param name="Target">链接过去的指着哪里，见 <see cref="LinkTarget.Key"/>，一个个链接过去的文件是 <see cref="LinkTarget.FolderKey"/>。单独挂载的为空。</param>
/// <param name="Root">那一块最上面一层文件夹的标识，见 <see cref="StorageProbe.FindStorage"/>。不提供标识的为空。</param>
/// <param name="Twins">单独挂载的，别处还有哪些文件夹也叫这个名字，位置的散列，用句点隔开。上面的一级改了名，它跟着走，不在里面的就是它。没有的为空。</param>
internal readonly record struct ApartFolder(string Path, string Device, Tally Inside, string? Target = null, string? Root = null, string? Twins = null);

/// <summary>一些文件一共有多少。</summary>
/// <param name="Print">各叫什么、多大，合起来的散列，和先后没有关系。一样的就是一个都没有变。只看一共多大不行：挂载点没有接上的时候，露出来的可能是一个更大的、毫不相干的文件。</param>
internal readonly record struct Tally(long Size, int Count, uint Print)
{
    /// <summary>
    /// 一个文件。平常不比的不算，为空：里面的歌都没有了，只剩一张大的封面，看着还像是大半都在。
    /// 游戏里不比的也算：数据包看不出是哪一类。存档、日志可能有几千个，所以不算个数。
    /// </summary>
    /// <param name="name">文件名的散列，见 <see cref="StampMatch.HashName"/>。</param>
    /// <param name="chosen">作品是哪一类。</param>
    /// <param name="isCounted">是不是要比的，见 <see cref="SourceContent.IsCounted"/>。</param>
    public static Tally Of(string name, long size, TopCategory chosen, bool isCounted) =>
        !isCounted && chosen != TopCategory.Game ? default : new(size, isCounted ? 1 : 0, Convert.ToUInt32(StampMatch.Hash($"{name}:{size:x}"), 16));

    public static Tally operator +(Tally one, Tally other) => unchecked(new(one.Size + other.Size, one.Count + other.Count, one.Print + other.Print));

    /// <summary>大小和个数都有 <paramref name="then"/> 的十分之几。只看大小的话，一个特别大的能抵掉其余的全部。</summary>
    public bool IsAtLeast(Tally then, int tenths) => Size * 10 >= then.Size * tenths && Count * 10L >= then.Count * (long)tenths;
}

/// <summary>里面的一个文件链接到了别处。</summary>
/// <param name="Path">链接自己的位置，相对来源的路径。</param>
/// <param name="Size">指着的文件多大。</param>
internal readonly record struct LinkedFile(string Path, LinkTarget Target, long Size)
{
    /// <summary>当作放在这里的一个文件。</summary>
    public MainFile AsFile() => new(Path, new(Size, default));
}

/// <summary>里面的一个文件夹是链接，还打得开。</summary>
/// <param name="Path">链接自己的位置，相对来源的路径。</param>
internal readonly record struct LinkedFolder(string Path, LinkTarget Target);

/// <summary>里面的链接最后指着哪里，和链接自己叫什么名字没有关系。中间经过放链接的文件夹的也看最后，同一个文件夹里的链接可能指着两块存储。</summary>
/// <param name="Place">写的是相对路径的，从放着链接的文件夹算起，再换成相对来源的：同样的写法放在两个文件夹里，指着的不是一处，来源挪了位置还是那一处。写的是完整路径的照旧。</param>
/// <param name="Other">换成另一种写法。链接重新建过，原来写的是相对路径、现在写完整的，指着的还是那一处。</param>
internal readonly record struct LinkTarget(string Place, string Other)
{
    /// <param name="text">链接上写的。</param>
    public static LinkTarget Of(string source, FileSystemInfo link, string text)
    {
        var end = StorageProbe.FindEnd(Path.GetFullPath(text, Path.GetDirectoryName(link.FullName)!));
        var relative = Path.GetRelativePath(source, end);
        return Path.IsPathFullyQualified(text) ? new(end, relative) : new(relative, end);
    }

    /// <summary>完整的路径。</summary>
    public string In(string source) => Path.GetFullPath(Place, source);

    /// <summary>记在来源上的，只留散列。</summary>
    public string Key => StampMatch.Hash(Place);

    /// <summary>叫什么，同上。</summary>
    public string Name => StampMatch.HashName(Place);

    /// <summary>放着它的那个文件夹，同上。</summary>
    public string FolderKey => HashFolder(Place);

    /// <summary>来源上可能记着的，两种写法都算。</summary>
    public IEnumerable<string> Keys => [Key, StampMatch.Hash(Other)];

    /// <summary>放着它的那个文件夹，同上。</summary>
    public IEnumerable<string> FolderKeys => [FolderKey, HashFolder(Other)];

    private static string HashFolder(string place) => StampMatch.Hash(Path.GetDirectoryName(place) + Path.DirectorySeparatorChar);
}

/// <summary>作品里面看得到它、却不知道里面有什么的：没有权限看的文件夹，指向的位置现在没有了、没有权限看的链接，指向文件夹的也是。</summary>
/// <param name="Path">它自己的位置，相对来源的路径。</param>
/// <param name="Target">链接指着哪里。不是链接的为空。</param>
/// <param name="IsDenied">是没有权限。</param>
internal readonly record struct HiddenPart(string Path, LinkTarget? Target, bool IsDenied = false)
{
    /// <summary>记在来源上的，只留散列。断开的链接改了名字，指着的还是那里；另外一个刚刚断开的，指着的是别处。</summary>
    public string Key => Target?.Key ?? StampMatch.Hash(Path + System.IO.Path.DirectorySeparatorChar);

    /// <summary>来源上可能记着的，见 <see cref="LinkTarget.Keys"/>。</summary>
    public IEnumerable<string> Keys => Target?.Keys ?? [Key];
}

/// <param name="Path">相对来源的路径，来源就是单个文件时为空。</param>
/// <param name="Identity">见 <see cref="FileIdentity"/>。只有文件夹里面的才记，来源自己的另外有。</param>
internal sealed record MainFile(string Path, FileStamp Stamp, string? Identity = null);
