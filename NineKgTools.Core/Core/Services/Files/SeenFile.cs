using System.Collections.Concurrent;
using System.Globalization;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Media.Source;

namespace NineKgTools.Core.Services.Files;

/// <summary>
/// 来源上记着识别时看到的是什么。还没入库时用来发现同一个位置换成了别的内容，入库之后用来在改名、移动时认出它。
/// </summary>
/// <remarks>
/// 内容没有变，或者标识能证明是同一个文件，就没有换过。两样都说明不了的，请用户核对。单看一样会误判：
/// Samba 没有真正的创建时间，播放一次、往文件夹里放张封面，报出来的就变了，把整个库拷到新硬盘后也会变；编辑过标签后，大小和修改时间会变。
/// FAT 和 exFAT 的标识证明不了，见 <see cref="FileIdentity.IsProof"/>，上面的只看内容。
/// 文件夹自己没有换，不能说明里面没有换，所以看里面最能代表作品的那些文件，见 <see cref="SourceContent.MainFiles"/>：最大的那个还在，或者大部分还在，就没有换过。
/// </remarks>
/// <param name="Identity">来源自己的标识，见 <see cref="FileIdentity"/>。文件系统不提供时为空字符串。</param>
/// <param name="MainIdentity">文件夹里最大的那个文件的标识。</param>
/// <param name="Category">按哪一类挑的代表作品的文件。</param>
/// <param name="Size">里面全部的文件一共多大，封面这些也算。</param>
/// <param name="Files">代表作品的文件，从大到小。来源就是单个文件时只有它自己。</param>
/// <param name="Identities">它们各自的标识，最大的那个另外记着，在这里为空。见 <see cref="HasOnlyGrown"/>。</param>
/// <param name="Home">放着它的那个文件夹，见 <see cref="IsAtHome"/>。不知道时为空字符串。</param>
/// <param name="Name">最大的那个文件的相对路径，来源就是单个文件时为空字符串。</param>
internal sealed record SeenFile(string Identity, string MainIdentity, TopCategory Category, long Size, FileStamp[] Files, string?[] Identities, string Home, string Name)
{
    // 里面的文件名。Windows 上只改了大小写的还算那一个
    private static readonly StringComparer Names = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static SeenFile? Parse(string? seen) => seen?.Split('|', 7) is [var identity, var main, var category, var size, var files, var home, var name] &&
        Enum.TryParse<TopCategory>(category, out var kind) && long.TryParse(size, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var length) &&
        files.Split(',').Select(file => file.Split('@', 2)).Select(file => (Stamp: FileStamp.Parse(file[0]), Identity: file.ElementAtOrDefault(1))).ToArray() is { Length: > 0 } parts && parts.All(file => file.Stamp != null)
            ? new SeenFile(identity, main, kind, length, parts.Select(file => file.Stamp!.Value).ToArray(), parts.Select(file => file.Identity).ToArray(), home, name) : null;

    /// <summary>来源就是单个文件时，看到的是哪个文件。</summary>
    public static FileMark? ReadFile(string? seen) => ReadIdentity(seen) is var identity && Parse(seen) is { Name.Length: 0 } before ? new(identity, before.Files[0]) : identity == null ? null : new(identity, null);

    /// <summary>最大的那个文件，和它的相对路径。来源就是单个文件时是它自己。</summary>
    public static (string Name, FileMark File)? ReadLargest(string? seen) =>
        Parse(seen) is { } before ? (before.Name, new(before.Name.Length > 0 ? before.MainIdentity : before.Identity, before.Files[0])) : null;

    /// <summary>文件夹里代表作品的只有一个文件时，是哪一个。不止一个的、来源就是单个文件的为空。</summary>
    public static FileMark? ReadOnlyFile(string? seen) => Parse(seen) is { Name.Length: > 0, Files: [var stamp] } before ? new(before.MainIdentity, stamp) : null;

    /// <summary>来源自己的标识，不知道时为空。</summary>
    public static string? ReadIdentity(string? seen) => seen?.Split('|', 2)[0] is { Length: > 0 } identity ? identity : null;

    /// <summary>看到的时候里面一共多大，不知道时为空。</summary>
    public static long? ReadSize(string? seen) => Parse(seen)?.Size;

    /// <summary>看到的时候按里面的内容算是哪一类，不知道时为空。</summary>
    public static TopCategory? ReadCategory(string? seen) => Parse(seen)?.Category;

    /// <returns>没能读全内容时为空。</returns>
    public static string? Describe(string? identity, SourceContent? content) => content?.MainFiles is not [var largest, ..] files ? null
        : string.Join('|', identity, largest.Identity, content.Category, $"{content.Size:x}", string.Join(',', files.Select(file => file == largest || file.Identity == null ? $"{file.Stamp}" : $"{file.Stamp}@{file.Identity}")),
            GetHome(identity, content.Home), largest.Path);

    /// <summary>单个文件的记录。</summary>
    public static string? Describe(FileMark? file) => file == null ? null : file.Stamp is { } stamp ? $"{file.Identity}||{TopCategory.Unknown}|{stamp.Size:x}|{stamp}||" : file.Identity;

    /// <summary>还是那个文件，只是改了名或者刚入库，记下它现在的标识。</summary>
    public static string? Follow(string? seen, string? identity) => identity == null ? seen : seen?.IndexOf('|') is >= 0 and var i ? identity + seen[i..] : identity;

    /// <summary>
    /// 登记的时候放着它的，还是现在这个文件夹。是的话，里面叫这个名字的换过内容也还是它。存储断开时露出来的挂载点、同一个位置上轮流接的另一块盘，都是另一个文件夹，同名的不是一回事。
    /// </summary>
    /// <param name="identity">现在叫这个名字的那一个的标识。</param>
    /// <param name="home">那个文件夹现在的标识。FAT 和 exFAT 的根目录没有标识，看是不是同一个卷。</param>
    /// <returns>不知道时为空。</returns>
    public static bool? IsAtHome(string? seen, string? identity, string? home) =>
        IsInSameFolder(seen, identity, home) ?? (FileIdentity.IsOnSameVolume(ReadIdentity(seen), identity) ? true : null);

    /// <summary>登记的时候放着它的，还是现在这个文件夹。Windows 上的 Samba 往里放过东西，创建时间就变了，在同一个卷上、只变了一半的也算。</summary>
    /// <returns>没有记过，或者现在没有标识时为空。</returns>
    public static bool? IsInSameFolder(string? seen, string? identity, string? home) => Parse(seen)?.Home is { Length: > 0 } then && GetHome(identity, home) is { } now
        ? FileIdentity.IsSame(then, now) || !FileIdentity.IsProof(now) && FileIdentity.IsUnclear(then, now) && FileIdentity.IsOnSameVolume(then, now) : null;

    // 它自己就是一个挂载点的，外面的文件夹说明不了挂上来的是哪一个
    private static string? GetHome(string? identity, string? folder) => FileIdentity.IsOnAnotherDevice(identity, folder) ? null : folder;

    /// <summary>一个位置上现在的，<paramref name="seen"/> 比 <paramref name="other"/> 记得准：一点不差的，其次是还在的更多的，再其次是一共的大小更接近的。</summary>
    /// <exception cref="IOException">没能读全里面的内容。</exception>
    public static bool IsMoreAccurate(string? seen, string? other, PresentFiles now)
    {
        return Parse(seen) is { } before && (Parse(other) is not { } its || Rank(before).CompareTo(Rank(its)) > 0);

        (bool, long, long) Rank(SeenFile file)
        {
            var (kept, difference) = (GetKept(file.Files, now.Of(file.Category)), Math.Abs(now.Size - file.Size));
            return (difference == 0 && kept == SizeOf(file.Files), kept, -difference);
        }
    }

    /// <summary>识别之后，这个位置上的内容怎么变了。要访问磁盘，通过 <see cref="StorageProbe"/> 调用。</summary>
    /// <param name="seen">识别时的记录。没有记录时看不出来，不算换过。</param>
    /// <param name="identity">来源现在的标识。</param>
    /// <param name="moment">是什么时候记下的，写在说明里。</param>
    /// <param name="isFirm">见 <see cref="StorageProbe.IsFirmAt"/>。这时大小和时间碰巧都一样、标识却不一样的，是换上来的另一个。</param>
    /// <returns>换过时说明换了什么，没有换过时为空。</returns>
    /// <exception cref="IOException">里面的内容现在读不到，看不出来。</exception>
    public static string? FindReplacement(string? seen, string? identity, string path, Func<string, FoundFile> inspect, string moment = "识别", bool isFirm = false)
    {
        if (Parse(seen) is not { } before) return null;
        if (before.Name.Length == 0) return IsIt(before.Identity, identity) ? null : $"这个位置的文件和{moment}时不一样了";

        var file = Path.Combine(path, before.Name);
        var found = inspect(file);
        if (found.State == PathState.Present && IsIt(before.MainIdentity, found.Identity)) return null;

        var now = SourceContent.Read(path, isFolder: true, before.Category);
        if (found.State == PathState.Unknown || now.IsPartial) throw new IOException($"读不到识别时看到的文件: {file}");
        var added = isFirm ? before.Pair(path, identity, inspect, spare: 2, isAsked: false, print: null, isFirm).Added : [];
        if (before.HasMostOf([.. now.MainFiles.Where(it => !added.Exists(other => other.Path == it.Path))], now.MainFiles) || before.HasRenamedLargest(path, now.MainFiles, inspect)) return null;
        if (found.State == PathState.Present) return $"文件夹里的“{before.Name}”和{moment}时不一样了";
        return SourcePresence.IsDisconnected(file, path, FileIdentity.IsOnAnotherDevice(before.Identity, before.MainIdentity), inspect) ? throw new IOException($"识别时看到的文件所在的存储没有接上: {file}") : $"文件夹里的“{before.Name}”在{moment}之后不见了";

        bool IsIt(string? then, string? now) => FileIdentity.IsSurelySame(then, now) || before.HasLargest(path) && !(isFirm && IsFirmlyAnother(then, now, identity));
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

    /// <summary>里面代表作品的文件一个都没有变。</summary>
    public static bool HasSameFiles(string? seen, SourceContent now) => Parse(seen) is { } before &&
        before.Category == now.Category && before.Files.Length == now.MainFiles.Count && before.GetKept(now.MainFiles) == before.Files.Sum(file => file.Size);

    /// <summary>能证明就是看到的那一个，换掉之后又放了回来：标识一样，内容也没有变。文件系统不提供标识时证明不了。</summary>
    public static bool IsProven(string? seen, string? identity, string path, Func<string, FoundFile> inspect) =>
        Parse(seen) is { } before && before.HasLargest(path) && (before.Name.Length == 0 ? FileIdentity.IsSame(before.Identity, identity)
            : FileIdentity.IsSame(before.MainIdentity, inspect(Path.Combine(path, before.Name)).Identity));

    /// <summary>两次看到的内容一样：代表作品的文件一个不多，一个不少，大小和修改时间都没有变。</summary>
    public static bool HasSameFiles(string? one, string? other) => Parse(one) is { } mine && Parse(other) is { } its && mine.Files.Length == its.Files.Length && Except(mine.Files, its.Files).Length == 0;

    /// <summary>两次在同一个位置上看到的，光看记下的就能确认是同一个：标识能证明，文件夹里面的也没有变。别的要到磁盘上核对，见 <see cref="Sight.IsStillAt"/>。</summary>
    public static bool IsSame(string? one, string? other) => FileIdentity.IsSurelySame(ReadIdentity(one), ReadIdentity(other)) && (Parse(one) is not { Name.Length: > 0 } || HasSameFiles(one, other));

    /// <summary>在两个位置上看到的可能是同一个：标识能证明，或者内容一样。</summary>
    public static bool IsLike(string? one, string? print, string? other, string? otherPrint)
    {
        var (mine, its) = (ReadIdentity(one), ReadIdentity(other));
        return FileIdentity.IsSurelySame(mine, its) || !FileIdentity.IsCopy(mine, its) && HasSameFiles(one, other) && ContentPrint.IsSame(print, otherPrint) != false;
    }

    /// <summary>两次在同一个位置上看到的可能是同一部。文件夹没有换，里面的也可能换成了另一部，所以大部分都一样才算。大小和时间碰巧都一样的，标识靠得住时看标识，靠不住时最大的那个还要样本一样。</summary>
    /// <param name="isFirm">见 <see cref="StorageProbe.IsFirm"/>。</param>
    public static bool MayBeSameWork(string? one, string? print, string? other, string? otherPrint, bool isFirm)
    {
        if (Parse(one) is not { Name.Length: > 0 } mine || Parse(other) is not { Name.Length: > 0 } its) return IsLike(one, print, other, otherPrint);
        if (mine.Files[0].Matches(its.Files[0]) && ContentPrint.IsSame(print, otherPrint) == false) return false;
        var rest = its.Files.Select((stamp, i) => (Stamp: stamp, Identity: its.GetIdentity(i))).ToList();
        var shared = mine.Files.Where((stamp, i) => rest.FindIndex(file => file.Stamp.Matches(stamp) && !(isFirm && IsFirmlyAnother(mine.GetIdentity(i), file.Identity, its.Identity))) is >= 0 and var at && rest.Remove(rest[at])).Sum(stamp => stamp.Size);
        return shared * 2 >= SizeOf(mine.Files) || shared * 2 >= SizeOf(its.Files);
    }

    private string? GetIdentity(int i) => i == 0 ? MainIdentity : Identities[i];

    /// <summary>最大的那个文件里，那时就有的那么长现在的样本，见 <see cref="ContentPrint.ReadBrief"/>。要访问磁盘，通过 <see cref="StorageProbe"/> 调用。</summary>
    /// <returns>没有记过，读不到，或者变短了时为空。</returns>
    public static string? ReadPrint(string? seen, string path) => Parse(seen) is { } before ? ContentPrint.ReadBrief(Path.Combine(path, before.Name), before.Files[0].Size) : null;

    /// <summary>看到的最大的那个文件还在原来的相对位置上，大小和修改时间都没有变。</summary>
    public static bool HasSameContent(string? seen, string path) => Parse(seen) is { } before && before.HasLargest(path);

    /// <summary>
    /// 看到的那个文件夹现在在这里：里面最大的还是那一个，标识和内容都没有变，其余的一个不少。文件夹自己的标识说不准时用它，见 <see cref="FileIdentity.IsProof"/>。
    /// </summary>
    /// <exception cref="IOException">没能读全里面的内容。</exception>
    public static bool IsMovedTo(string? seen, string path, Func<string, FoundFile> inspect) => Parse(seen) is { Name.Length: > 0 } before && before.HasLargest(path) &&
        FileIdentity.IsSame(before.MainIdentity, inspect(Path.Combine(path, before.Name)).Identity) && HasAll(seen, new PresentFiles(path, isFolder: true));

    /// <summary>内容和看到的完全一样：最大的那个大小和修改时间都没有变，其余的一个不少。</summary>
    /// <exception cref="IOException">没能读全里面的内容。</exception>
    public static bool HasWholeContent(string? seen, string path, bool isFolder) =>
        HasSameContent(seen, path) && (!isFolder || HasAll(seen, new PresentFiles(path, isFolder: true)));

    /// <summary>
    /// 看到的那些都还是原来的，有的又写长了，其余的是后来放进来的。登记的时候还没有写完、写完之后再看就是这样。
    /// 变过的要标识能证明还是它，而且没有变短，写完之后改了名字的也算。标识对不上的、不在了的都不算，标识证明不了的，分不清是写完了还是换成了别的。
    /// 比全部的百分之一还小的不管：下载工具会在旁边放一个记着进度的文件，写完了自己删掉。
    /// </summary>
    /// <param name="identity">来源现在的标识。</param>
    /// <exception cref="IOException">没能读全里面的内容。</exception>
    public static bool HasOnlyGrown(string? seen, string? identity, string path, Func<string, FoundFile> inspect) => Parse(seen) is { } before &&
        (before.Name.Length == 0 ? FileIdentity.IsSurelySame(before.Identity, identity) && FileStamp.Read(path)?.Size >= before.Files[0].Size
            : !FileIdentity.IsCopy(before.Identity, identity) && before.IsMostlyLeft(before.Pair(path, identity, inspect, spare: 100, isAsked: false, print: null, isFirm: false).Gone, spare: 100));

    /// <summary>
    /// 用户点了识别的那个文件夹里，还是那时看到的那一部：大部分都还在，又写长了、改过标签的也算。
    /// 文件夹能证明还是那一个的，现在有的大部分是那时就有的（删掉了不要的版本），或者名字和大小都差不多（每一首都重新存过）的也是。证明不了的可能是换成了另一部，现在有的要全都是那时就有的才算。
    /// </summary>
    /// <param name="identity">来源现在的标识。</param>
    /// <param name="print">最大的那个文件那时的样本，见 <see cref="ReadPrint"/>。没有取过的为空。</param>
    /// <param name="isFirm">见 <see cref="StorageProbe.IsFirm"/>。这时标识不一样的就是另一个，大小和时间碰巧一样也不算还在。</param>
    /// <exception cref="IOException">没能读全里面的内容。</exception>
    public static bool HasStayed(string? seen, string? print, string? identity, string path, Func<string, FoundFile> inspect, bool isFirm)
    {
        if (Parse(seen) is not { Name.Length: > 0 } before) return false;
        // 大小和时间一点没有变，内容却不一样，是另一部里碰巧一样长的。别的几个也可能只是碰巧一样
        if (print is { Length: > 0 } && before.HasLargest(path) && ContentPrint.IsSame(print, ReadPrint(seen, path)) == false) return false;
        var (gone, added) = before.Pair(path, identity, inspect, spare: 2, isAsked: true, print, isFirm);
        var here = new PresentFiles(path, isFolder: true);
        if (print is { Length: > 0 } && before.IsSampleOutnumbered(here, gone)) return false;
        if (before.IsMostlyLeft(gone, spare: 2)) return true;
        var isSame = FileIdentity.IsSurelySame(before.Identity, identity);
        var now = here.Of(before.Category);
        if (!isFirm) return isSame ? before.HasMostOf(now, now) || Compare(seen, here) != Match.None : now.Count > 1 && before.HasOnlyGrownOrShrunk(now);
        var others = now.Where(file => added.Exists(it => it.Path == file.Path)).ToArray();
        if (!isSame) return now.Count > 1 && others.Length == 0;
        // 重新存过的，名字没有变，大小差不多，时间不一样。大小和时间一点没有变、标识却是另一个的不算
        var resaved = now.Where(file => !others.Contains(file) || !gone.Exists(it => it.Matches(file.Stamp))).ToArray();
        return others.Length < now.Count && SizeOf(others) * 2 <= SizeOf(now) || IsLike(before.Files, resaved) && before.HasLargestOfAboutTheSameSize(resaved);
    }

    // 取过样本的那一个没有了，和它一样大、时间也一样的却没有少：换成了另一部里碰巧一样长的几首，叫别的名字。记着的不是全部时说不清
    private bool IsSampleOutnumbered(PresentFiles here, List<FileStamp> gone) => gone.Exists(file => file.Equals(Files[0])) && Files.Count(Files[0].Matches) is var then && then < SourceContent.Kept &&
        here.Of(Category).Count(file => Files[0].Matches(file.Stamp)) >= then;

    /// <summary>
    /// 看到的那些和现在里面的一对一地对，一个只能抵一个。大小和时间没有变的算，标识明确是另一个的除外；变过的要标识能证明还是它。
    /// </summary>
    /// <param name="identity">来源现在的标识。</param>
    /// <param name="spare">少了的不到几分之一就够了，变过的不再逐个看标识。</param>
    /// <param name="isAsked">用户点了识别的，见 <see cref="HasStayed"/>：变短了的也算。</param>
    /// <param name="isFirm">见 <see cref="StorageProbe.IsFirm"/>，这时标识不一样的就是另一个。里面链接到别的存储上的不算。</param>
    /// <returns>看到的里面现在没有了的，现在的里面那时没有的。</returns>
    private (List<FileStamp> Gone, List<MainFile> Added) Pair(string path, string? identity, Func<string, FoundFile> inspect, int spare, bool isAsked, string? print, bool isFirm)
    {
        var left = SourceContent.List(path).Select(file => (Path: Path.GetRelativePath(path, file.FullName), File: SourceContent.Follow(file)))
            .Select(file => new MainFile(file.Path, FileStamp.Read(file.File))).OrderByDescending(file => file.Stamp.Size).ToList();
        var identities = new Dictionary<string, string?>();
        var isSampled = print is { Length: > 0 };
        var gone = Files.Select((stamp, i) => (Stamp: stamp, Identity: GetIdentity(i), IsSampled: i == 0 && isSampled)).ToList();
        // 取过样本的，大小和时间一样还不够，样本也要一样，在文件夹里改了名的也认得出来。现在读不到内容的说不清，不算变过
        gone.RemoveAll(file => file.IsSampled && (Use(now => now.Path == Name && (IsSampleOf(now) ?? file.Stamp.Matches(now.Stamp))) || Use(now => file.Stamp.Matches(now.Stamp) && IsSampleOf(now) == true)));
        // 标识证明就是它的先对上，几首一样长、时间也一样时才不会对错
        gone.RemoveAll(file => FileIdentity.IsProof(file.Identity) && Use(now => file.Stamp.Matches(now.Stamp) && IsIt(file.Identity, now)));
        gone.RemoveAll(file =>
        {
            bool IsAnother(MainFile now) => isFirm ? IsFirmlyAnother(file.Identity, Identify(now), identity) : FileIdentity.IsAnother(file.Identity, Identify(now), file.Stamp.Modified);
            return !file.IsSampled && (Use(now => file.Stamp.Equals(now.Stamp) && !IsAnother(now)) || Use(now => file.Stamp.Matches(now.Stamp) && !IsAnother(now)));
        });
        // 变过的要逐个看标识，里面可能有几千个，所以大部分都在的就不看了
        if (!IsMostlyLeft([.. gone.Select(file => file.Stamp)], spare)) gone.RemoveAll(file => FileIdentity.IsProof(file.Identity) && (Use(now => now.Stamp.Size >= file.Stamp.Size && IsIt(file.Identity, now)) || isAsked && Use(now => IsIt(file.Identity, now))));
        return ([.. gone.Select(file => file.Stamp)], left);

        bool? IsSampleOf(MainFile now) => ContentPrint.IsSame(print, ContentPrint.ReadBrief(Path.Combine(path, now.Path), Files[0].Size));

        bool IsIt(string? identity, MainFile now) => FileIdentity.IsSurelySame(identity, Identify(now));

        bool Use(Predicate<MainFile> isIt)
        {
            var i = left.FindIndex(isIt);
            if (i >= 0) left.RemoveAt(i);
            return i >= 0;
        }

        string? Identify(MainFile file)
        {
            if (identities.TryGetValue(file.Path, out var identity)) return identity;
            StorageProbe.Report(); // 可能有几千个要看
            return identities[file.Path] = inspect(Path.Combine(path, file.Path)).Identity;
        }
    }

    /// <summary>少了的不到几分之一。</summary>
    private bool IsMostlyLeft(List<FileStamp> gone, int spare) => SizeOf(gone) * spare <= SizeOf(Files);

    // 标识自己不会变的磁盘上，两次都有、又不一样的就是另一个。文件夹里链接到别的存储上的，那里的标识可能会变。设备号重新启动之后会变，所以和来源现在的（home）比
    private static bool IsFirmlyAnother(string? then, string? now, string? home) => then is { Length: > 0 } && now is { Length: > 0 } && !FileIdentity.IsSame(then, now) && !FileIdentity.IsOnAnotherDevice(home, now);

    /// <summary>看到的那些一个不少都还在。</summary>
    public static bool HasAll(string? seen, PresentFiles now) => Parse(seen) is { } before && Except(before.Files, now.Of(before.Category).Select(file => file.Stamp)).Length == 0;

    /// <summary>这里现在放着的，是其中哪些来源看到的那些。</summary>
    /// <param name="own">应该在这里的那一条看到的。要比它更像才算：用同一个引擎做的两个游戏，最大的可能都是一模一样的运行库。</param>
    /// <param name="read">取出来源上的记录。</param>
    /// <returns>最像的在前面。IsWhole 是它的一个不少都在这里，IsOverOwn 是 own 看到的大部分也还在，或者只是改过标签。</returns>
    public static (T Source, bool IsWhole, bool IsOverOwn)[] FindOwners<T>(string? own, IEnumerable<T> sources, Func<T, string?> read, PresentFiles here)
    {
        var expected = Parse(own);
        var mine = expected == null ? 0 : GetKept(expected.Files, here.Of(expected.Category));
        return sources.Select(source => (Source: source, Seen: Parse(read(source)))).Where(other => other.Seen?.IsSameAs(here.Of(other.Seen.Category)) == true)
            .Select(other => (other.Source, Kept: GetKept(other.Seen!.Files, here.Of(other.Seen.Category)), Size: SizeOf(other.Seen.Files))).Where(other => other.Kept > mine)
            .OrderByDescending(other => other.Kept).Select(other => (other.Source, other.Kept == other.Size, expected != null &&
                // 每一集都差不多大时，换成了另一集也像是改过标签。那一集的一个不少都在这里、自己的一个都不在的，就不是
                (mine * 2 >= SizeOf(expected.Files) || (mine > 0 || other.Kept < other.Size) && IsLike(expected.Files, here.Of(expected.Category))))).ToArray();
    }

    /// <summary>两个位置的内容换没换过：另一部的在这里，那么它自己的位置上现在是谁的。</summary>
    /// <param name="its">那一部看到的。</param>
    /// <param name="mine">应该在这里的那一条看到的。没有记过时为空。</param>
    /// <param name="here">这里现在有的。</param>
    /// <param name="home">那一部自己的位置上现在有的。</param>
    public static Resident FindResident(string? its, string? mine, PresentFiles here, PresentFiles home)
    {
        if (Parse(its) is not { } other) return Resident.Stranger;
        // 两部都带着的说明不了什么，例如同一个引擎的运行库
        var (own, expected) = (Parse(mine), Parse(mine)?.Files ?? []);
        var (itsOnly, mineOnly) = (Except(other.Files, expected), Except(expected, other.Files));
        var (now, then) = (here.Of(other.Category), home.Of(other.Category));
        if (GetKept(itsOnly, then) is > 0 and var stayed && (stayed * 2 >= SizeOf(itsOnly) || stayed >= GetKept(itsOnly, now))) return Resident.Its;
        var shared = Except(other.Files, itsOnly);
        if (own != null)
        {
            var (there, elsewhere) = (home.Of(own.Category), GetKept(mineOnly, here.Of(own.Category)));
            // 大部分都在那里，或者那里剩下的全是它的
            if (IsMostlyIn(mineOnly, there, than: elsewhere) || GetKept(mineOnly, there) is var kept && kept > elsewhere && kept == SizeOf(Except(there, shared))) return Resident.Mine;
        }

        // 都对不上的，是登记之后改过，或者换成了别的。改过标签、更新过一版的，名字还是那些，大小只差一点
        var (left, original) = (Except(then, shared), Except(now, shared));
        var size = SizeOf(left);
        var isLikeIts = then.Count > 0 && SizeOf(left.Where(file => original.Any(one => Names.Equals(one.Path, file.Path) && IsClose(one.Stamp.Size, file.Stamp.Size)))) * 2 >= size;
        if (mineOnly.Length > 0 && Except(home.Of(own!.Category), shared) is var others && IsLike(mineOnly, others) && IsNearer(SizeOf(others) - SizeOf(mineOnly), size - SizeOf(itsOnly)) &&
            !(isLikeIts && IsMostlyIn(expected, here.Of(own.Category), than: 0))) return Resident.LikeMine; // 应该在这里的大部分都还在，就没有换过
        return isLikeIts ? Resident.LikeIts : Resident.Stranger;
    }

    /// <summary>看到的那些大部分都在这里，而且比 <paramref name="than"/> 那里的多。</summary>
    public static bool IsMostlyIn(string? seen, PresentFiles here, PresentFiles than) =>
        Parse(seen) is { } before && IsMostlyIn(before.Files, here.Of(before.Category), GetKept(before.Files, than.Of(before.Category)));

    /// <summary>
    /// 看得出已经换成了另一个。叫原来的名字、大小只差一点的说不清，多半是改过标签，不算。
    /// 改标签的软件会换掉文件，不会换掉文件夹。所以标识说了是同一块存储上的另一个文件夹的，看到的每一个都要在，或者只差一点，才算它：用同一个引擎的游戏大部分都一样。
    /// </summary>
    /// <param name="identity">那里现在的标识。</param>
    /// <exception cref="IOException">里面的内容现在读不了。</exception>
    public static bool IsReplaced(string fileKey, string path, bool isFolder, string? identity)
    {
        var (before, now) = (ReadIdentity(fileKey), new PresentFiles(path, isFolder));
        return Compare(fileKey, now) == Match.None || isFolder && FileIdentity.IsSurelyAnother(before, identity) && !FileIdentity.IsOnAnotherDevice(before, identity) &&
            Parse(fileKey) is { } seen && MatchSizes(seen.Files, now.Of(seen.Category)).Matched < SizeOf(seen.Files);
    }

    /// <summary>一个位置上现在的，和看到的是不是同一份。只看大小和修改时间。</summary>
    public static Match Compare(string? seen, PresentFiles now) => Parse(seen) is not { } before ? Match.None
        : before.IsSameAs(now.Of(before.Category)) ? HasAll(seen, now) ? Match.Exact : Match.Mostly
        : before.HasOnlyGrownOrShrunk(now.Of(before.Category)) ? Match.Part
        : IsLike(before.Files, now.Of(before.Category)) && before.HasLargestOfAboutTheSameSize(now.Of(before.Category)) ? Match.Like : Match.None;

    /// <summary>一个位置上现在的，<paramref name="seen"/> 看到的那些比 <paramref name="other"/> 看到的多。后者一个不少都还在的不算，多出来的是登记之后又加的。</summary>
    public static bool IsMoreAlike(string? seen, string? other, PresentFiles now) => Parse(seen) is { } before && Parse(other) is { } its &&
        GetKept(its.Files, now.Of(its.Category)) is var kept && kept < SizeOf(its.Files) && GetKept(before.Files, now.Of(before.Category)) > kept;

    /// <summary>一个位置上现在的，大小和 <paramref name="seen"/> 更接近，而不是 <paramref name="other"/>。</summary>
    public static bool IsNearer(string? seen, string? other, PresentFiles now) => Parse(seen) is { } before && Parse(other) is { } its &&
        IsNearer(SizeOf(now.Of(before.Category)) - SizeOf(before.Files), SizeOf(now.Of(its.Category)) - SizeOf(its.Files));

    // 相差无几的分不清：拷过去的一份删掉了一首，和哪一边比都差那么多
    private static bool IsNearer(long one, long other) => Math.Abs(one) * 5 < Math.Abs(other) * 4;

    private static bool IsMostlyIn(FileStamp[] files, IReadOnlyList<MainFile> now, long than) => GetKept(files, now) is var kept && kept > than && kept * 2 >= SizeOf(files);

    // 改过标签、更新过一版的，文件差不多还是那些，每个都只差一点。只比总的大小的话，不同的两部碰巧也会差不多
    private static bool IsLike(FileStamp[] files, IReadOnlyList<MainFile> now) =>
        MatchSizes(files, now) is var (matched, extra) && matched > 0 && matched * 5 >= SizeOf(files) * 4 && extra * 5 <= SizeOf(now);

    /// <summary>大小只差一点的一对一配起来。</summary>
    /// <returns>看到的里面配上了的一共多大，现在的里面没有配上的一共多大。</returns>
    private static (long Matched, long Extra) MatchSizes(FileStamp[] files, IReadOnlyList<MainFile> now)
    {
        var (rest, matched) = (now.Select(file => file.Stamp.Size).OrderDescending().ToList(), 0L);
        foreach (var size in files.Select(file => file.Size).OrderDescending())
            if (rest.FindIndex(other => IsClose(size, other)) is >= 0 and var i)
            {
                matched += size;
                rest.RemoveAt(i);
            }
        return (matched, rest.Sum());
    }

    /// <summary>大小只差一点。</summary>
    public static bool IsClose(FileStamp? one, FileStamp? other) => one is { } a && other is { } b && IsClose(a.Size, b.Size);

    public static bool IsClose(long one, long other) => Math.Abs(one - other) * 20 <= Math.Max(one, other);

    /// <summary>是文件夹里代表作品的文件之一。</summary>
    public static bool HasFile(string? seen, FileMark file) =>
        Parse(seen) is { Name.Length: > 0 } before && (FileIdentity.IsSurelySame(before.MainIdentity, file.Identity) || before.Files.Any(stamp => file.Stamp?.Matches(stamp) == true));

    /// <summary>代表作品的文件里有这么大的。</summary>
    public static bool HasFile(string? seen, long size) => Parse(seen)?.Files.Any(file => file.Size == size) == true;

    /// <summary>文件很多时只记了最大的几个，比那些都小的说不清登记时有没有。</summary>
    public static bool MayHaveFile(string? seen, long size) => Parse(seen) is { Files.Length: >= SourceContent.Kept } before && before.Files.All(file => size <= file.Size);

    // 最大的那个还在原来的相对位置上，一多半也都一样。两个游戏常常带着一模一样的运行库，只看最大的那个会认错
    private bool IsSameAs(IReadOnlyList<MainFile> now)
    {
        if (now.FirstOrDefault(file => Names.Equals(file.Path, Name)) is not { } largest || !largest.Stamp.Matches(Files[0])) return false;
        var kept = GetKept(now) * 2;
        return kept >= SizeOf(Files) && kept >= SizeOf(now);
    }

    // 改过标签、更新过一版的，名字还是那个。不看名字的话，大小碰巧差不多的别的文件也算进来了
    private bool HasLargestOfAboutTheSameSize(IReadOnlyList<MainFile> now) => now.Any(file => Names.Equals(file.Path, Name) && IsClose(file.Stamp.Size, Files[0].Size));

    // 登记之后又放进来很多，例如只有第一集时就入库的；或者删掉了一大半，剩下的都是登记过的
    private bool HasOnlyGrownOrShrunk(IReadOnlyList<MainFile> now) => GetKept(now) is > 0 and var kept && (kept == SizeOf(Files) || kept == SizeOf(now));

    private bool HasLargest(string path) => FileStamp.Read(Path.Combine(path, Name)) is { } now && now.Matches(Files[0]);

    // 删掉了不要的版本、添了别的版本、重新保存过其中几个，大部分都还在。封面和扫描图不在比较的范围里。
    private bool HasMostOf(IReadOnlyList<MainFile> same, IReadOnlyList<MainFile> now)
    {
        var kept = GetKept(same);
        return kept > 0 && (kept * 2 >= SizeOf(Files) || kept * 2 >= SizeOf(now));
    }

    /// <summary>看到的那些文件，现在还在的一共多大。</summary>
    private long GetKept(IReadOnlyList<MainFile> now) => GetKept(Files, now);

    private static long GetKept(FileStamp[] files, IReadOnlyList<MainFile> now) => SizeOf(files) - SizeOf(Except(files, now.Select(file => file.Stamp)));

    // 一对一地找，几个一模一样大的只剩一个时只能算剩一个。时间完全一样的先配好，再找只精确到两秒的
    private static T[] Except<T>(IEnumerable<T> files, IEnumerable<FileStamp> others, Func<T, FileStamp> read)
    {
        var rest = others.OrderBy(file => file.Modified).ToList();
        var gone = files.Where(file => !rest.Remove(read(file))).OrderBy(file => read(file).Modified).ToList();
        gone.RemoveAll(file => rest.FindIndex(read(file).Matches) is >= 0 and var i && rest.Remove(rest[i]));
        return [.. gone];
    }

    private static FileStamp[] Except(IEnumerable<FileStamp> files, IEnumerable<FileStamp> others) => Except(files, others, file => file);
    private static MainFile[] Except(IEnumerable<MainFile> files, IEnumerable<FileStamp> others) => Except(files, others, file => file.Stamp);
    private static long SizeOf(IEnumerable<FileStamp> files) => files.Sum(file => file.Size);
    private static long SizeOf(IEnumerable<MainFile> files) => files.Sum(file => file.Stamp.Size);

    // 在文件夹里改了名、挪了位置，同时还编辑过标签的，从标识认出来。一起拷进来的小文件创建时间可能一模一样，所以文件编号也要一样。
    private bool HasRenamedLargest(string path, IReadOnlyList<MainFile> now, Func<string, FoundFile> inspect) =>
        now.Any(file => FileIdentity.IsSurelySame(MainIdentity, inspect(Path.Combine(path, file.Path)).Identity));
}

/// <summary>登记时看到的，和一个位置上现在的。</summary>
internal enum Match
{
    /// <summary>不是。</summary>
    None,

    /// <summary>名字没有变，大小只差一点，可能是登记之后改过标签、更新过一版。</summary>
    Like,

    /// <summary>登记过的都在，但是又放进来了很多；或者剩下的都是登记过的，但是删掉了很多。</summary>
    Part,

    /// <summary>最大的和其余的大部分都在。可能是改过其中几个，也可能只是用了同一个引擎。</summary>
    Mostly,

    /// <summary>一个不少都在，大小和修改时间都一样。</summary>
    Exact,

    /// <summary>标识说明就是那一个。</summary>
    Same
}

/// <summary>另一部自己的位置上，现在是谁的。</summary>
internal enum Resident
{
    /// <summary>不认识的。</summary>
    Stranger,

    /// <summary>还是它自己的。</summary>
    Its,

    /// <summary>应该在这里的那些，两边换过了。</summary>
    Mine,

    /// <summary>和它自己的只差一点，是它登记之后改过。</summary>
    LikeIts,

    /// <summary>和应该在这里的只差一点，是登记之后改过，又换过去的。</summary>
    LikeMine
}

/// <summary>一个位置上现在有哪些代表作品的文件。在限时的读取里用。同一类的只列一遍磁盘，要比的来源再多也一样。</summary>
/// <param name="path">来源的位置。</param>
/// <param name="isFolder">是文件夹。单个文件时只有它自己，相对路径为空。</param>
internal sealed class PresentFiles(string path, bool isFolder)
{
    private readonly ConcurrentDictionary<TopCategory, SourceContent> _contents = []; // 没有答复的那次读取之后可能又回来了

    /// <exception cref="IOException">没能读全。</exception>
    public IReadOnlyList<MainFile> Of(TopCategory category) => Read(isFolder ? category : TopCategory.Unknown).MainFiles;

    /// <summary>一共多大，封面这些也算。</summary>
    /// <exception cref="IOException">没能读全。</exception>
    public long Size => (_contents.Values.FirstOrDefault() ?? Read(TopCategory.Unknown)).Size;

    private SourceContent Read(TopCategory category) => _contents.GetOrAdd(category, _ =>
        SourceContent.Read(path, isFolder, category) is { IsPartial: false } content ? content : throw new IOException($"没能读全里面的内容: {path}"));
}

/// <summary>是哪一个文件。文件系统不提供标识，或者重新挂载之后标识变了的，靠大小和修改时间认。这两样也碰巧一样的，再看内容的样本。</summary>
/// <param name="Print">见 <see cref="ContentPrint"/>。没有取过，或者读不了时为空，这时只看大小和修改时间，要不要紧见 <see cref="IsUnclearFrom"/>。</param>
internal sealed record FileMark(string? Identity, FileStamp? Stamp, string? Print = null)
{
    /// <returns>不在了，或者读不到时为空。</returns>
    public static FileMark? Read(string path, Func<string, FoundFile> inspect) =>
        inspect(path) is { State: PathState.Present } found ? new(found.Identity, found.IsFolder ? null : found.Stamp ?? FileStamp.Read(path)) : null;

    /// <summary>连同内容的样本一起读。</summary>
    /// <param name="recorded">要和它比的。标识能证明就是它的，或者它没有取过样本的，不用读内容。</param>
    public static FileMark? Read(string path, Func<string, FoundFile> inspect, FileMark? recorded)
    {
        var file = Read(path, inspect);
        return file == null || recorded?.Print == null || FileIdentity.IsSurelySame(recorded.Identity, file.Identity) ? file : file.TakePrint(path);
    }

    /// <summary>看得出这里的就是它。大小、时间都一样，标识却说是拷出来的另一份的不算，现在读不了内容、说不清的也不算，见 <see cref="IsUnclearFrom"/>。在限时的读取里调用。</summary>
    public bool IsAt(string path, Func<string, FoundFile> inspect) => Read(path, inspect, this) is { } now && now.IsSame(this) && !now.IsUnclearFrom(this) && !FileIdentity.IsCopy(Identity, now.Identity);

    public FileMark TakePrint(string path) => Stamp == null ? this : this with { Print = ContentPrint.Read(path) };

    public static FileMark? Parse(string? text) => text?.Split('|') is [var identity, .. var rest]
        ? new(identity.Length > 0 ? identity : null, rest is [var stamp, ..] ? FileStamp.Parse(stamp) : null, rest is [_, var print] ? print : null) : null;

    public override string ToString() => $"{Identity}|{Stamp}" + (Print == null ? "" : "|" + Print);

    public bool HasSameStamp(FileMark? other) => Stamp is { } mine && other?.Stamp is { } its && mine.Matches(its);

    /// <summary>大小和修改时间都一样，两边都取过样本的，样本也一样。</summary>
    public bool HasSameContent(FileMark? other) => HasSameStamp(other) && (Print == null || other!.Print == null || Print == other.Print);

    /// <summary>
    /// 要比内容的样本才分得清是不是记着的那一个，现在却读不了内容：没有权限，或者别的程序占着。大小和修改时间碰巧一样的另一个也是这样，不能当成就是它，等读得了再看。
    /// </summary>
    public bool IsUnclearFrom(FileMark recorded) => recorded.Print != null && Print == null && HasSameStamp(recorded) && !FileIdentity.IsSurelySame(recorded.Identity, Identity);

    /// <summary>就是它，或者和它一模一样。</summary>
    public bool IsSame(FileMark? other) => other != null && (FileIdentity.IsSurelySame(other.Identity, Identity) || HasSameContent(other));
}

/// <summary>一个文件的大小和修改时间。</summary>
internal readonly record struct FileStamp(long Size, DateTime Modified)
{
    /// <returns>读不到时为空。</returns>
    public static FileStamp? Read(string path) => SourceContent.Follow(new FileInfo(path)) is { Exists: true } file ? Read(file) : null;

    public static FileStamp Read(FileInfo file) => new(file.Length, ReadTime(file));

    /// <summary>修改时间。时间坏了、.NET 表示不了的当作公元元年，不能因为一个文件，整个文件夹都读不了。</summary>
    public static DateTime ReadTime(FileSystemInfo file)
    {
        try { return file.LastWriteTimeUtc; }
        catch (ArgumentOutOfRangeException) { return DateTime.MinValue; }
    }

    public static FileStamp? Parse(string text) => text.Split(':') is [var size, var modified] &&
        long.TryParse(size, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var length) && long.TryParse(modified, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var ticks)
            ? new(length, new DateTime(ticks, DateTimeKind.Utc)) : null;

    public override string ToString() => $"{Size:x}:{Modified.Ticks:x}";

    /// <summary>大小一样，修改时间也一样。有的文件系统只精确到两秒，拷过去再拷回来，不到一秒的部分就没有了。</summary>
    public bool Matches(FileStamp other) => Size == other.Size && (Modified == other.Modified ||
        (Modified.Ticks % TimeSpan.TicksPerSecond == 0 || other.Modified.Ticks % TimeSpan.TicksPerSecond == 0) && (Modified - other.Modified).Duration() <= TimeSpan.FromSeconds(2));
}
