using System.Globalization;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Media.Source;

namespace NineKgTools.Core.Services.Files;

/// <summary>
/// 来源上记着识别时看到的是什么。还没入库时用来发现同一个位置换成了别的内容，入库之后用来在改名、移动时认出它。
/// </summary>
/// <remarks>
/// 内容没有变，或者创建时间能证明是同一个文件，就没有换过。两样都说明不了的，请用户核对。单看一样会误判：
/// Samba 没有真正的创建时间，播放一次、往文件夹里放张封面，报出来的就变了，把整个库拷到新硬盘后也会变；编辑过标签后，大小和修改时间会变。
/// 文件夹自己没有换，不能说明里面没有换，所以看里面最能代表作品的那些文件，见 <see cref="SourceContent.MainFiles"/>：最大的那个还在，或者大部分还在，就没有换过。
/// </remarks>
/// <param name="Identity">来源自己的标识，见 <see cref="FileIdentity"/>。文件系统不提供时为空字符串。</param>
/// <param name="MainIdentity">文件夹里最大的那个文件的标识。</param>
/// <param name="Category">按哪一类挑的代表作品的文件。</param>
/// <param name="Files">代表作品的文件，从大到小。来源就是单个文件时只有它自己。</param>
/// <param name="Name">最大的那个文件的相对路径，来源就是单个文件时为空字符串。</param>
internal sealed record SeenFile(string Identity, string MainIdentity, TopCategory Category, FileStamp[] Files, string Name)
{
    private static SeenFile? Parse(string? seen) => seen?.Split('|', 5) is [var identity, var main, var category, var files, var name] &&
        Enum.TryParse<TopCategory>(category, out var kind) && files.Split(',').Select(FileStamp.Parse).ToArray() is { Length: > 0 } stamps && stamps.All(s => s != null)
            ? new SeenFile(identity, main, kind, stamps.Select(s => s!.Value).ToArray(), name) : null;

    /// <summary>来源自己的标识，不知道时为空。</summary>
    public static string? ReadIdentity(string? seen) => seen?.Split('|', 2)[0] is { Length: > 0 } identity ? identity : null;

    /// <returns>没能读全内容时为空。</returns>
    public static string? Describe(string? identity, SourceContent? content) => content?.MainFiles is not [var largest, ..] files ? null
        : string.Join('|', identity, largest.Identity, content.Category, string.Join(',', files.Select(f => f.Stamp)), largest.Path);

    /// <summary>还是那个文件，只是改了名或者刚入库，记下它现在的标识。</summary>
    public static string? Follow(string? seen, string? identity) => identity == null ? seen : seen?.IndexOf('|') is >= 0 and var i ? identity + seen[i..] : identity;

    /// <summary>识别之后，这个位置上的内容怎么变了。要访问磁盘，通过 <see cref="StorageProbe"/> 调用。</summary>
    /// <param name="seen">识别时的记录。没有记录时看不出来，不算换过。</param>
    /// <param name="identity">来源现在的标识。</param>
    /// <param name="moment">是什么时候记下的，写在说明里。</param>
    /// <returns>换过时说明换了什么，没有换过时为空。</returns>
    /// <exception cref="IOException">里面的内容现在读不到，看不出来。</exception>
    public static string? FindReplacement(string? seen, string? identity, string path, Func<string, FoundFile> inspect, string moment = "识别")
    {
        if (Parse(seen) is not { } before) return null;
        if (before.Name.Length == 0)
            return FileIdentity.IsSame(before.Identity, identity) || before.HasLargest(path) ? null : $"这个位置的文件和{moment}时不一样了";

        var file = Path.Combine(path, before.Name);
        var found = inspect(file);
        if (found.State == PathState.Present && (FileIdentity.IsSame(before.MainIdentity, found.Identity) || before.HasLargest(path))) return null;

        var now = SourceContent.Read(path, isFolder: true, before.Category);
        if (found.State == PathState.Unknown || now.IsPartial) throw new IOException($"读不到识别时看到的文件: {file}");
        if (before.HasMostOf(now.MainFiles) || before.HasRenamedLargest(path, now.MainFiles, inspect)) return null;
        if (found.State == PathState.Present) return $"文件夹里的“{before.Name}”和{moment}时不一样了";
        return SourcePresence.IsDisconnected(file, path, FileIdentity.IsOnAnotherDevice(before.Identity, before.MainIdentity), inspect) ? throw new IOException($"识别时看到的文件所在的存储没有接上: {file}") : $"文件夹里的“{before.Name}”在{moment}之后不见了";
    }

    /// <summary>
    /// 还是用户核对时看着的那一个。他点头的只是那一个，所以比 <see cref="FindReplacement"/> 严：大小和修改时间都一样，标识却明确不同的，是换上来的另一个。
    /// </summary>
    /// <param name="identity">来源现在的标识。</param>
    public static bool IsStill(string? seen, string? identity, string path, Func<string, FoundFile> inspect)
    {
        if (Parse(seen) is not { } before || !before.HasLargest(path)) return false;
        // 往文件夹里放张封面，Samba 报出来的创建时间就变了，所以里面最大的那个认得出来时只看它
        if (before is { Name.Length: > 0, MainIdentity.Length: > 0 } && inspect(Path.Combine(path, before.Name)).Identity is { } main)
            return !FileIdentity.IsAnother(before.MainIdentity, main, before.Files[0].Modified);
        return !FileIdentity.IsAnother(before.Identity, identity, before.Files[0].Modified);
    }

    /// <summary>能证明就是看到的那一个，换掉之后又放了回来：标识一样，内容也没有变。文件系统不提供标识时证明不了。</summary>
    public static bool IsProven(string? seen, string? identity, string path, Func<string, FoundFile> inspect) =>
        Parse(seen) is { } before && before.HasLargest(path) && (before.Name.Length == 0 ? FileIdentity.IsSame(before.Identity, identity)
            : FileIdentity.IsSame(before.MainIdentity, inspect(Path.Combine(path, before.Name)).Identity));

    /// <summary>看到的最大的那个文件还在原来的相对位置上，大小和修改时间都没有变。</summary>
    public static bool HasSameContent(string? seen, string path) => Parse(seen) is { } before && before.HasLargest(path);

    /// <summary>现在放在这里的，是其中哪一条来源看到的那些。同一类的只列一遍磁盘，来源再多也一样。</summary>
    /// <param name="read">取出来源上的记录。</param>
    /// <returns>都不是时为空。</returns>
    public static T? FindOwner<T>(IEnumerable<T> sources, Func<T, string?> read, string path, bool isFolder) where T : class
    {
        var lists = new Dictionary<TopCategory, IReadOnlyList<MainFile>>();
        foreach (var source in sources)
        {
            if (Parse(read(source)) is not { } before) continue;
            if (!lists.TryGetValue(before.Category, out var now)) lists[before.Category] = now = SourceContent.Read(path, isFolder, before.Category).MainFiles;
            if (before.IsSameAs(now)) return source;
        }
        return null;
    }

    // 最大的那个还在原来的相对位置上，一多半也都一样。两个游戏常常带着一模一样的运行库，只看最大的那个会认错
    private bool IsSameAs(IReadOnlyList<MainFile> now)
    {
        if (now.FirstOrDefault(file => SourceDiscovery.PathComparer.Equals(file.Path, Name)) is not { } largest || !largest.Stamp.Matches(Files[0])) return false;
        var kept = GetKept(now) * 2;
        return kept >= Files.Sum(file => file.Size) && kept >= now.Sum(file => file.Stamp.Size);
    }

    private bool HasLargest(string path) => FileStamp.Read(Path.Combine(path, Name)) is { } now && now.Matches(Files[0]);

    // 删掉了不要的版本、添了别的版本、重新保存过其中几个，大部分都还在。封面和扫描图不在比较的范围里。
    private bool HasMostOf(IReadOnlyList<MainFile> now)
    {
        var kept = GetKept(now);
        return kept > 0 && (kept * 2 >= Files.Sum(file => file.Size) || kept * 2 >= now.Sum(file => file.Stamp.Size));
    }

    /// <summary>看到的那些文件，现在还在的一共多大。</summary>
    private long GetKept(IReadOnlyList<MainFile> now)
    {
        // 一对一地找，几个一模一样大的只剩一个时只能算剩一个。时间完全一样的先配好，再找只精确到两秒的
        var others = now.Select(file => file.Stamp).OrderBy(file => file.Modified).ToList();
        var gone = Files.Where(before => !others.Remove(before)).OrderBy(file => file.Modified).ToList();
        gone.RemoveAll(before => others.FindIndex(before.Matches) is >= 0 and var i && others.Remove(others[i]));
        return Files.Sum(file => file.Size) - gone.Sum(file => file.Size);
    }

    // 在文件夹里改了名、挪了位置，同时还编辑过标签的，从标识认出来。一起拷进来的小文件创建时间可能一模一样，所以文件编号也要一样。
    private bool HasRenamedLargest(string path, IReadOnlyList<MainFile> now, Func<string, FoundFile> inspect) =>
        now.Any(file => FileIdentity.IsSame(MainIdentity, inspect(Path.Combine(path, file.Path)).Identity));
}

/// <summary>一个文件的大小和修改时间。</summary>
internal readonly record struct FileStamp(long Size, DateTime Modified)
{
    /// <returns>读不到时为空。</returns>
    public static FileStamp? Read(string path) => SourceContent.Follow(new FileInfo(path)) is { Exists: true } file ? new(file.Length, file.LastWriteTimeUtc) : null;

    public static FileStamp? Parse(string text) => text.Split(':') is [var size, var modified] &&
        long.TryParse(size, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var length) && long.TryParse(modified, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var ticks)
            ? new(length, new DateTime(ticks, DateTimeKind.Utc)) : null;

    public override string ToString() => $"{Size:x}:{Modified.Ticks:x}";

    /// <summary>大小一样，修改时间也一样。有的文件系统只精确到两秒，拷过去再拷回来，不到一秒的部分就没有了。</summary>
    public bool Matches(FileStamp other) => Size == other.Size && (Modified == other.Modified ||
        (Modified.Ticks % TimeSpan.TicksPerSecond == 0 || other.Modified.Ticks % TimeSpan.TicksPerSecond == 0) && (Modified - other.Modified).Duration() <= TimeSpan.FromSeconds(2));
}
