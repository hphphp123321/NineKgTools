using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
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
    /// <summary>标识证明不了的存储上，用户点的识别还记下内容的样本，别的为空。</summary>
    public Evidence? Extra { get; init; }

    /// <summary>识别之后换过，用户核对的就是这一份，见 <see cref="Accept"/>。</summary>
    public bool IsAccepted { get; init; }

    /// <summary>这个位置上已经看出换过一次了，见 <see cref="Distrust"/>。</summary>
    public bool IsDoubtful { get; init; }

    /// <summary><see cref="Files"/> 各是哪一类、各叫什么名字（<see cref="StampMatch.HashName"/>）。来源就是单个文件时没有记。</summary>
    public (TopCategory Kind, string? Name)[] Labels { get; init; } = [];

    /// <summary>里面有的在另一块存储上，见 <see cref="ApartFolder"/>。</summary>
    public IReadOnlyList<ApartFolder> Apart { get; init; } = [];

    /// <summary>那时就不知道里面有什么的，见 <see cref="HiddenPart.Key"/>。以后还是这样的不是刚刚断开的、刚刚没有了权限的。</summary>
    public IReadOnlyList<string> Hidden { get; init; } = [];

    /// <summary>那时还有多少平常不比的图片和很短的文字（<see cref="SourceContent.IsLoose"/>）：看得到的都没有了、又多出来很多的，是换成了另一部。正文在旁边的（<see cref="HasBodyBeside(string)"/>）一个个记，别的合起来记。那时一个都没有的是空的，来源就是单个文件的、没有记过的为 null。</summary>
    public OtherFiles? Loose { get; init; }

    /// <summary>很短的文字也在要比的里面，见 <see cref="SourceContent.CountsNotes"/>。</summary>
    public bool CountsNotes { get; init; }

    /// <summary>没有挑进最大的几个里的，见 <see cref="SourceContent.Rest"/>。没有剩下的为空。</summary>
    public OtherFiles? Others { get; init; }

    /// <summary>大小和时间碰巧都一样的另一部，标识又说不清的，靠它们分得清。</summary>
    /// <param name="Print">最大的那个文件的样本，见 <see cref="SourceContent.Print"/>。没能取到的是空的文字，<see cref="Lost"/> 和什么都对不上。</param>
    /// <param name="Alike">和它一样大、时间也一样的一共有几个，见 <see cref="SourceContent.Alike"/>。</param>
    internal sealed record Evidence(string Print, int Alike)
    {
        /// <summary>已经看出换过一次，那时又没有取到样本的，见 <see cref="Distrust"/>。</summary>
        public const string Lost = "?";
    }

    // 里面的文件名。Windows 上只改了大小写的还算那一个
    private static readonly StringComparer Names = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    // 很短的文字也要比的，类别后面有一个 ~。用户核对过的再接着 !，看出换过一次的是 ?。那时有不知道里面有什么的接着 > 和它们，用逗号隔开。有的在另一块存储上的，每一个再接着 > 和它的位置，@ 后面是哪一块、一共多大、几个、合起来的散列、别处还有哪些也叫这个名字、链接指着哪里、那个文件夹的标识。除了最大的几个还有剩下的，接着 + 和它们，见 OtherFiles，还有 Loose 的用 & 隔开。取过样本的再接着 # 和样本，还有一样长的有几个，用 ~ 隔开
    private static SeenFile? Parse(string? seen) => seen?.Split('|', 7) is [var identity, var main, var category, var size, var files, var home, var name] &&
        category.Split('#', 2) is [var whole, .. var extra] && whole.Split('+', 2) is [var head, .. var others] && head.Split('>') is [var type, .. var apart] && Enum.TryParse<TopCategory>(type.TrimEnd('~', '!', '?'), out var kind) && long.TryParse(size, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var length) &&
        OtherFiles.ReadAll(files, kind) is { } parts
            ? new SeenFile(identity, main, kind, length, parts.Select(file => file.Stamp).ToArray(), parts.Select(file => file.Identity).ToArray(), home, name)
            {
                Labels = parts.Select(file => (file.Kind, file.Name)).ToArray(),
                IsAccepted = type.EndsWith('!'),
                IsDoubtful = type.EndsWith('?'),
                CountsNotes = type.Contains('~'),
                Apart = [.. apart.Select(folder => folder.Split('@')).Where(folder => folder.Length == 8).Select(folder => new ApartFolder(Uri.UnescapeDataString(folder[0]), folder[1],
                    new(ReadHex(folder[2]), (int)ReadHex(folder[3]), (uint)ReadHex(folder[4])), folder[6] is "" ? null : folder[6], folder[7] is "" ? null : folder[7], folder[5] is "" ? null : folder[5]))],
                Hidden = apart.FirstOrDefault(part => !part.Contains('@'))?.Split(',') ?? [],
                Others = OtherFiles.Parse(others.FirstOrDefault()?.Split('&')[0]),
                Loose = name.Length == 0 || others.FirstOrDefault() is { } rest && !rest.Contains('&') ? null : OtherFiles.Parse(others.FirstOrDefault()?.Split('&')[1]) ?? new([], null),
                Extra = extra is [var text] && text.Split('~') is [var print, var alike, ..] && int.TryParse(alike, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var count) ? new(print, count) : null
            } : null;

    private static long ReadHex(string text) => long.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var number) ? number : 0;

    /// <summary>保存的样子，和 <see cref="Parse"/> 对应。</summary>
    public override string ToString() => string.Join('|', Identity, MainIdentity, $"{Category}{(CountsNotes ? "~" : "")}{(IsAccepted ? "!" : IsDoubtful ? "?" : "")}{(Hidden.Count == 0 ? "" : $">{string.Join(',', Hidden)}")}{string.Concat(Apart.Select(folder => $">{Uri.EscapeDataString(folder.Path)}@{folder.Device}@{folder.Inside.Size:x}@{folder.Inside.Count:x}@{folder.Inside.Print:x}@{folder.Twins}@{folder.Target}@{folder.Root}"))}{(Others == null && Loose is not { Count: > 0 } ? "" : $"+{Others}")}{(Loose != null && (Others != null || Loose.Count > 0) ? $"&{Loose}" : "")}{(Extra == null ? "" : $"#{Extra.Print}~{Extra.Alike:x}")}", $"{Size:x}",
        Name.Length == 0 ? OtherFiles.Write(Files.Zip(Identities)) : string.Join(',', ListMain().Select((file, i) => file with { Identity = Identities[i] })), Home, Name);

    /// <summary>来源就是单个文件时，看到的是哪个文件。</summary>
    public static FileMark? ReadFile(string? seen) => ReadIdentity(seen) is var identity && Parse(seen) is { Name.Length: 0 } before ? new(identity, before.Files[0]) : identity == null ? null : new(identity, null);

    /// <summary>最大的那个文件，和它的相对路径。来源就是单个文件时是它自己。</summary>
    public static (string Name, FileMark File)? ReadLargest(string? seen) =>
        Parse(seen) is { } before ? (before.Name, new(before.Name.Length > 0 ? before.MainIdentity : before.Identity, before.Files[0])) : null;

    /// <summary>
    /// 看到的文件夹里代表作品的只有一个文件，现在单独放在 <paramref name="path"/> 的就是它。标识要一样，标识证明不了的，大小、时间和取过的样本也都要没有变。
    /// 不止一个的、来源就是单个文件的不算。要访问磁盘，通过 <see cref="StorageProbe"/> 调用。
    /// </summary>
    /// <param name="identity">单独放着的那一个的标识。</param>
    /// <exception cref="UnreadableContentException">见 <see cref="HasSameContent"/>。</exception>
    public static bool IsOnlyFile(string? seen, string? identity, string path) => Parse(seen) is { Name.Length: > 0, Files.Length: 1 } before && before.MainIdentity == identity &&
        (FileIdentity.IsProof(identity) || before.IsLargest(path));

    /// <summary>来源自己的标识，不知道时为空。</summary>
    public static string? ReadIdentity(string? seen) => seen?.Split('|', 2)[0] is { Length: > 0 } identity ? identity : null;

    /// <summary>看到的时候里面一共多大，不知道时为空。</summary>
    public static long? ReadSize(string? seen) => Parse(seen)?.Size;

    /// <summary>见 <see cref="Recorded"/>。</summary>
    /// <param name="beside">现在在那些地方外面的，和是不是链接：链接可能是改成了指着别处，要那时就在本机上的才算。</param>
    public static Recorded? ReadRecorded(string? seen, IEnumerable<(MainFile File, bool IsLink)> beside) => Parse(seen) is { } before ? new(before, beside) : null;

    /// <summary>那时里面的文件，用来看另一块存储上的现在还剩多少，见 <see cref="StorageProbe.FindHidden"/>。名字都是散列（<see cref="StampMatch.HashName"/>），链接过来的是链接自己的。</summary>
    internal sealed class Recorded
    {
        private readonly SeenFile _before;
        private readonly ILookup<string, OtherFile> _files; // 几张碟里的名字可能一样
        private readonly Dictionary<string, List<long>> _lost; // 在外面找不到的，那时多半就在那些地方。从小到大，几千话里每一话的第一页都叫一样的名字，不能一个个比
        private readonly HashSet<long> _sizes; // 同上，只有一个这么大的
        private readonly ILookup<string, long> _extensions;
        private readonly Dictionary<string, bool?> _apart = []; // 见 WasApart

        public Recorded(SeenFile before, IEnumerable<(MainFile File, bool IsLink)> beside)
        {
            _before = before;
            _files = before.ListAll().Where(file => file.Name != null).ToLookup(file => file.Name!);
            _extensions = before.ListMain().Where(file => file.Name != null).ToLookup(file => StampMatch.ReadExtension(file.Name!), file => file.Stamp.Size);
            _lost = _files.ToDictionary(files => files.Key, files => files.Select(file => file.Stamp.Size).Order().ToList());
            // 一模一样大的先抵掉，剩下的是改过标签
            foreach (var (sizes, file) in beside.Select(one => (Name: StampMatch.HashName(one.File.Path), one.File, one.IsLink)).Where(one => !one.IsLink || WasApart(one.Name) == false)
                .Select(one => (Sizes: _lost.GetValueOrDefault(one.Name), one.File)).Where(one => one.Sizes != null && !Take(one.Sizes, one.Sizes.BinarySearch(one.File.Stamp.Size))).ToArray())
                Take(sizes!, FindAlike(sizes!, file));
            _sizes = [.. _lost.Values.SelectMany(sizes => sizes).CountBy(size => size).Where(size => size.Value == 1).Select(size => size.Key)];

            static bool Take(List<long> sizes, int at)
            {
                if (at >= 0) sizes.RemoveAt(at);
                return at >= 0;
            }
        }

        /// <summary>在 <see cref="ApartFolder.Inside"/> 里算多少，和登记的时候一样，见 <see cref="Tally.Of"/>。</summary>
        /// <param name="name">算散列用的名字，链接过来的是指着的那个文件的。</param>
        public Tally Measure(MainFile file, string name) => Tally.Of(name, file.Stamp.Size, _before.Category, _before.Counts(file));

        /// <summary>
        /// 那时就在那些地方的：叫一样的名字、大小差得不多，可能改过标签、嵌进了封面；或者一样大，可能改过名字，几个都一样大的说明不了（分卷的压缩包每一卷都是）。
        /// 不知道的为空：多得合起来记了；游戏的数据包、存档不比，没有都记着，见 <see cref="MayBeLeftOut"/>。
        /// </summary>
        public bool? WasThere(MainFile file, string name) => _sizes.Contains(file.Stamp.Size) || _lost.GetValueOrDefault(name) is { } sizes && FindAlike(sizes, file) >= 0 ? true
            : _before.Others?.Digest != null || !_before.Counts(file) && MayBeLeftOut(file, name) ? null : false;

        // 每种扩展名、一共都只记着最大的几个。记满了的，比它们都小的那时可能就有
        private bool MayBeLeftOut(MainFile file, string name) => _before.Files.Length >= SourceContent.MostKept && file.Stamp.Size <= _before.Files.Min(stamp => stamp.Size) ||
            _extensions[StampMatch.ReadExtension(name)].ToArray() is { Length: >= SourceContent.Kept } sizes && file.Stamp.Size <= sizes.Min();

        // 大小差得不多的，没有时是负数。最接近的就在它的两边
        private static int FindAlike(List<long> sizes, MainFile file) => sizes.BinarySearch(file.Stamp.Size) is var at && at >= 0 ? at
            : ~at < sizes.Count && IsAlike(file, sizes[~at]) ? ~at : ~at > 0 && IsAlike(file, sizes[~at - 1]) ? ~at - 1 : -1;

        // 改过标签。嵌进一张封面的，一首歌一般大不到两成，别的专辑里同名的曲目差得比这多
        private static bool IsAlike(MainFile file, long then) => IsClose(file.Stamp.Size, then) ||
            SourceContent.GetKind(file.Path) == TopCategory.Audio && Math.Abs(file.Stamp.Size - then) * 5 <= Math.Max(file.Stamp.Size, then);

        /// <summary>那时在另一块存储上。没有叫这个名字的、没有标识的不知道，为空。</summary>
        public bool? WasApart(string name)
        {
            if (_apart.TryGetValue(name, out var known)) return known;
            var identities = _files[name].Select(file => file.Identity).Where(identity => !string.IsNullOrEmpty(identity)).ToArray();
            return _apart[name] = identities.Length == 0 || _before.Identity.Length == 0 ? null : Array.Exists(identities, identity => FileIdentity.IsOnAnotherDevice(_before.Identity, identity));
        }
    }

    /// <summary>一个个记着的，不知道时没有。</summary>
    public static IEnumerable<FileStamp> ReadStamps(string? seen) => Parse(seen)?.ListAll().Select(file => file.Stamp) ?? [];

    /// <summary>看到的时候里面哪些在另一块存储上，见 <see cref="Apart"/>。</summary>
    public static IReadOnlyList<ApartFolder> ReadApart(string? seen) => Parse(seen)?.Apart ?? [];

    /// <summary>同上，有没有。</summary>
    public static bool HasApart(string? seen) => ReadApart(seen).Count > 0;

    /// <summary>那时还知道里面有什么，现在不知道了的。</summary>
    /// <exception cref="IOException">列到一半出错，不知道还有没有。</exception>
    public static IEnumerable<HiddenPart> ListHidden(string? seen, SourceContent now) => now.IsPartial ? throw new IOException("没能读全里面的内容") : Parse(seen)?.ListHidden(now) ?? [];

    private IEnumerable<HiddenPart> ListHidden(SourceContent now) => now.Hidden.Where(part => !part.Keys.Any(Hidden.Contains));

    /// <summary>要照现在看得到的重新识别、重新填，那时的却大部分没有了，又有文件夹没有权限看：多半就在它里面，不是换成了另一部，见 <see cref="Difference.IsHidden"/>。少了一些的照看得到的来。</summary>
    /// <exception cref="HiddenPartException">说不清还在不在。</exception>
    public static void EnsureVisible(string? seen, SourceContent now)
    {
        if (Parse(seen) is { } before && before.FindDenied(now) is { } name && before.Compare(now) is { IsHidden: true } difference && difference.Gone > difference.Kept) throw new HiddenPartException(name, isDenied: true);
    }

    /// <summary>要整个都一样才算的（见 <see cref="HasToBeWhole"/>），少了一些，又有文件夹没有权限看：同上，少了的多半在它里面，不能说又变过了。</summary>
    /// <exception cref="HiddenPartException">同上。</exception>
    public static void EnsureWhole(string? seen, SourceContent now)
    {
        if (Parse(seen) is { } before && before.FindDenied(now) is { } name && before.Compare(now).IsHidden) throw new HiddenPartException(name, isDenied: true);
    }

    /// <summary>有文件夹没有权限看的时候，看得到的和那时差多少。</summary>
    /// <param name="Kept">还在的有多大。</param>
    /// <param name="Gone">没有了的有多大。</param>
    /// <param name="Fresh">又有了的有多大。</param>
    /// <param name="Lost">没有了几个。</param>
    /// <param name="Added">又有了几个。</param>
    /// <param name="Loose">平常不比的又有了多大。</param>
    private readonly record struct Difference(long Kept, long Gone, long Fresh, int Lost, int Added, long Loose)
    {
        /// <summary>没有了的多半在那个文件夹里面：看得到的大多是那时就有的，旁边放进来再多的扫描图也是；或者又有了的不到没有了的四分之一，个数也不到一半，换成小得多的另一部的，个数差不多。</summary>
        public bool IsHidden => Gone > 0 && (Kept > 0 && Fresh * 2 <= Kept || (Fresh + Loose) * 4 <= Gone && Added * 2 <= Lost);
    }

    // 合起来记的看不出是哪几个，只看一共差多少
    private Difference Compare(SourceContent now)
    {
        var (all, fresh) = (ListAll().ToArray(), Except(ListThere(now), ListAll()));
        var gone = Except(all, now.MainFiles.Concat(now.Rest).Select(OtherFile.Of));
        var found = new Difference(SizeOf(all) - SizeOf(gone), SizeOf(gone), SizeOf(fresh), gone.Length, fresh.Length, SizeOfNewLoose(now));
        if (Others?.Digest == null) return found;
        // 最大的几个一个都不在了，剩下的也不是那时的那些
        var (then, count, summed) = (Others.Sizes.Values.Sum(), Others.Count, found.Kept > 0 || HasSameDigest(now) ? ListSummed(now) : []);
        var (size, same) = (Math.Min(then, SizeOf(summed)), Math.Min(count, summed.Length));
        return new(found.Kept + size, found.Gone + then - size, found.Fresh - size, found.Lost + count - same, found.Added - same, found.Loose);
    }

    // 大部分没有了。大部分都还在的认得出来，少了的不用管。合起来记的，少了一个就说不清
    private bool IsMostlyGone(IEnumerable<OtherFile> body, SourceContent now) =>
        Others?.Digest != null ? !HasSameDigest(now) : SizeOf(Except(body, now.MainFiles.Concat(now.Rest).Select(OtherFile.Of))) * 2 > SizeOf(body);

    // 现在看得到的里面要比的。游戏的数据包看不出是哪一类，平常和存档一样不比，不到全部的百分之一的才当作存档
    private MainFile[] ListThere(SourceContent now) => [.. now.MainFiles.Concat(now.Rest).Where(file => Counts(file) || file.Path == Name || Category == TopCategory.Game && file.Stamp.Size * 100 > Size)];

    // 那时没有的图片和很短的文字。合起来记的只看一共多了多少。图片只多了几张的是封面，不算
    private long SizeOfNewLoose(SourceContent now)
    {
        if (Loose == null) return 0;
        var loose = now.MainFiles.Concat(now.Rest).Where(IsLoose).ToArray();
        if (Loose.Digest == null) return SizeWithoutCovers(Except(loose, Loose.Files));
        return Math.Max(0, SizeWithoutCovers(loose) - Loose.Sizes.Values.Sum());
    }

    // 一张新的都没有，平常不比的也没有多出来
    private bool HasNoNewLoose(SourceContent now) => Loose == null || now.MainFiles.Concat(now.Rest).Where(IsLoose).ToArray() is var loose &&
        (Loose.Digest == null ? Except(loose, Loose.Files).Length == 0 : loose.Length == 0 || OtherFiles.Summarize(loose.Select(OtherFile.Of)) == Loose.Digest);

    private static long SizeWithoutCovers(MainFile[] files)
    {
        var pictures = files.Where(file => SourceContent.GetKind(file.Path) == TopCategory.Picture).ToArray();
        return SizeOf(files) - (pictures.Length > SourceContent.Few ? 0 : SizeOf(pictures));
    }

    // 那时还看得到，现在没有权限看的
    private string? FindDenied(SourceContent now) => ListHidden(now).FirstOrDefault(part => part.IsDenied).Path;

    /// <summary>少了一些，又有文件夹没有权限看，少了的可能就在它里面：不能把剩下的当成全部。</summary>
    public static bool MayMiss(string? seen, SourceContent now) => Parse(seen) is { } before && before.FindDenied(now) != null &&
        !((before.Others?.Digest == null || before.HasSameDigest(now)) && Except(before.ListAll(), now.MainFiles.Concat(now.Rest).Select(OtherFile.Of)).Length == 0);

    /// <summary>
    /// 有一部分读不到的时候，剩下看得到的还是它的：那时没有的不到还在的一半。大小和时间碰巧都一样，标识或者取过的样本却说得清是另一个的，是换上来的。
    /// </summary>
    /// <param name="identity">来源现在的标识。</param>
    /// <param name="isFirm">见 <see cref="StorageProbe.IsFirmAt"/>。</param>
    /// <exception cref="UnreadableContentException">没能读全里面的内容。</exception>
    public static bool IsMostlyIts(string? seen, string? identity, string path, Func<string, FoundFile> inspect, bool isFirm)
    {
        if (Parse(seen) is not { } before) return false;
        var now = SourceContent.Read(path, isFolder: true, before.Category);
        if (now.IsPartial) throw new UnreadableContentException(path);
        var (files, there) = (before.ListAll().ToArray(), before.ListThere(now));
        var (match, identities) = (new StampMatch(files, there.Select(OtherFile.Of)), new Dictionary<int, string?>());
        match.FindAlike((i, at) => !IsAnother(i, at) && (i > 0 || before.IsSampleOf(Path.Combine(path, there[at].Path)) != false));
        // 本机上的大部分都还在，多出来的图片就是封面、扫描图。大部分没有了的，一张新的都不能有，不然可能是换成了另一部的一套图
        var (kept, fresh) = (SizeOf(files) - SizeOf(match.Gone), SizeOf(match.Left.Select(at => there[at])));
        return fresh * 2 <= kept && (kept > 0 && kept * 2 >= SizeOf(files) - before.Apart.Sum(part => part.Inside.Size) || before.HasNoNewLoose(now));

        bool IsAnother(int i, int at) => files[i].Identity is { Length: > 0 } then && (isFirm ? IsFirmlyAnother(then, Identify(at), identity) : FileIdentity.IsSurelyAnother(then, Identify(at)));

        // 用得着的才读，可能有上千个
        string? Identify(int at)
        {
            if (identities.TryGetValue(at, out var now)) return now;
            StorageProbe.Report();
            return identities[at] = inspect(Path.Combine(path, there[at].Path)).Identity;
        }
    }

    /// <summary>看到的时候按里面的内容算是哪一类，不知道时为空。</summary>
    public static TopCategory? ReadCategory(string? seen) => Parse(seen)?.Category;

    /// <returns>没能读全内容时为空。</returns>
    public static string? Describe(string? identity, SourceContent? content) => content?.MainFiles is not [var largest, ..] files ? null
        : new SeenFile(identity ?? "", largest.Identity ?? "", content.Category, content.Size, [.. files.Select(file => file.Stamp)], [.. files.Select(file => file == largest ? null : file.Identity)],
            GetHome(identity, content.Home) ?? "", largest.Path)
        {
            Labels = largest.Path.Length == 0 ? [] : [.. files.Select(file => (SourceContent.GetKind(file.Path), StampMatch.HashName(file.Path)))],
            Apart = content.Apart,
            Hidden = [.. content.Hidden.Select(part => part.Key).Distinct().Order(StringComparer.Ordinal)],
            CountsNotes = content.CountsNotes,
            Others = OtherFiles.Of(content.Rest.Where(content.IsCounted)),
            Extra = content.Print == null ? null : new(content.Print, content.Alike)
        }.Remember(content).Shorten().ToString();

    private SeenFile Remember(SourceContent content)
    {
        if (Name.Length == 0) return this;
        var loose = OtherFiles.Of(content.Rest.Where(IsLoose).Select(file => file with { Identity = null })) ?? new([], null);
        return this with { Loose = HasBodyBeside(isStrict: true) && loose.Count <= OtherFiles.Most ? loose : loose.Shorten() };
    }

    // 没有读过标识的多了就合起来记。正文在旁边的、有的在另一块存储上的要一个个看，不合起来
    private SeenFile Shorten() => Others is { Files.Count: > OtherFiles.Few } others && others.Files.All(file => file.Identity == null) && !(others.Files.Count <= OtherFiles.Most && (Apart.Count > 0 || HasBodyBeside(isStrict: true))) ? this with { Others = others.Shorten() } : this;

    /// <summary>单个文件的记录。</summary>
    /// <param name="isUnread">想取内容的样本，没能取到。</param>
    public static string? Describe(FileMark? file, bool isUnread = false) => file == null ? null : file.Stamp is not { } stamp ? file.Identity
        : new SeenFile(file.Identity ?? "", "", TopCategory.Unknown, stamp.Size, [stamp], [null], "", "") { Extra = isUnread ? new("", 1) : null }.ToString();

    /// <summary>取过的样本，见 <see cref="SourceContent.Print"/>。没有取过的为空，没能取到的是空的文字。</summary>
    public static string? ReadSample(string? seen) => Parse(seen)?.Extra?.Print is var print && print == Evidence.Lost ? "" : print;

    /// <summary>要靠样本来认，却没有读到内容。标识就认得出来的不用读，网络盘上多半都是。读到了、里面全是 0 的也不算，那是还没有写到。要访问磁盘，通过 <see cref="StorageProbe"/> 调用。</summary>
    public static bool IsUnread(string? seen, string path) => Parse(seen) is { Extra.Print: "" } before && !FileIdentity.IsProof(before.GetIdentity(0)) && ContentPrint.ReadBrief(Path.Combine(path, before.Name), before.Files[0].Size) != "";

    /// <summary>
    /// 要取样本、却没能读到内容的，留着以前在这里取的：最大的那个大小和时间都没有变，说不清还是不是它，入库的时候再比。这时它的标识也照以前的，不然会当成换上来的这一个就是取过样本的那一个。读到了的，以前也没有取过的照旧。
    /// </summary>
    /// <param name="asked">用户点的时候看到的，先看它。标识证明不了、这之后又写长了的也留着，入库的时候请他核对：读不了内容，看不出是接着写完了还是换成了另一个。后来才放进来、比它还大的不是它。</param>
    /// <param name="recorded">以前登记的时候看到的。</param>
    public static string? KeepSample(string? seen, string? asked, string? recorded = null)
    {
        if (Parse(seen) is not { Extra.Print: "" } now) return seen;
        return Keep(asked, isAsked: true) ?? Keep(recorded, isAsked: false) ?? seen;

        // 标识说得清是另一个的不算。一样长的不止一个、又改了名字的，不知道取过样本的是哪一个。里面还是那些文件的，整个照以前的，入库的时候再去找它
        string? Keep(string? one, bool isAsked) => Parse(one) is not { HasSample: true } its || FileIdentity.IsSurelyAnother(its.GetIdentity(0), now.GetIdentity(0)) ? null
            : now.Borrow(its) ?? (HasSameFiles(one, seen) || isAsked && now.Name == its.Name && now.Files[0].Size >= its.Files[0].Size && !FileIdentity.IsProof(its.GetIdentity(0)) ? one : null);
    }

    /// <summary>库里原来的那一部跟到了这里，已经核对过就是它。在这里没有取过、没能取到样本的，留着它以前取的，以后还要靠它认。</summary>
    public static string? Inherit(string? seen, string? former) =>
        Parse(seen) is { Extra: null or { Print: "" } } now && Parse(former) is { HasSample: true } its && now.Borrow(its) is { } kept ? kept : seen;

    // 最大的那个的样本和标识照以前的，别的照现在的。它变过了、看不出是哪一个的为空
    private string? Borrow(SeenFile its)
    {
        if (!its.Files[0].Matches(Files[0])) return null;
        var extra = Extra ?? (its.Files.SequenceEqual(Files) ? its.Extra! : null); // 后台识别的没有想取，不知道一样长的有几个，里面一个都没有变的和以前一样
        if (extra == null || its.Name != Name && (Extra == null || its.Extra!.Alike != 1 || extra.Alike != 1)) return null;
        var (identity, isFile) = (its.GetIdentity(0) ?? "", Name.Length == 0);
        return (this with { Identity = isFile ? identity : Identity, MainIdentity = isFile ? "" : identity, Extra = extra with { Print = its.Extra!.Print } }).ToString();
    }

    /// <summary>
    /// 这个位置上已经看出换过一次了。以后要整个都是那时的样子才算放了回来，里面有一个变过的就要用户核对：放回来的可能只有最大的那一个，别的又换过了。
    /// 取过样本的、标识靠得住的，原来的放回来时认得出来，换上来的也认得出来。没有样本的，以后就算大小和时间又一样了，也说不清是不是它，要用户核对过才算。
    /// </summary>
    public static string? Distrust(string? seen) => Parse(seen) is { } before
        ? (before with { IsDoubtful = !before.IsAccepted, Extra = before.Extra is { Print.Length: > 0 } ? before.Extra : new(Evidence.Lost, 0) }).ToString() : seen;

    /// <summary>里面有一个变过的就要用户核对：他核对过的只是那一份，见 <see cref="Accept"/>，或者已经看出换过一次，见 <see cref="Distrust"/>。</summary>
    public static bool HasToBeWhole(string? seen) => Parse(seen) is { IsAccepted: true } or { IsDoubtful: true };

    /// <summary>
    /// 一个位置上看出 <paramref name="refused"/> 换掉了，<paramref name="seen"/> 是不是也一样：就是它，说的多半是同一部，或者那时在这里的明显不是它。说的是那时在这里的那一个的不算。
    /// </summary>
    /// <param name="found">那时在这里的是什么，没有看清的为空。</param>
    public static bool IsAlsoReplaced(string? seen, string? refused, string? found) =>
        Trust(seen) == Trust(refused) || !(IsSame(seen, found) && OtherFiles.AreSame(Parse(seen)?.Others, Parse(found)?.Others)) && (MayBeSameWork(seen, refused, isFirm: false) || IsReplacedBy(seen, found));

    /// <summary>已经记着换过一次的，说的多半又是同一部，这一份也算。中间改过标签、那时还没有拷完的，记下的不会一点不差。</summary>
    /// <param name="recorded">记着换过一次的那一份。</param>
    public static string? KeepDoubt(string? seen, string? recorded) => HasToBeWhole(recorded) && !HasToBeWhole(seen) && MayBeSameWork(seen, recorded, isFirm: false) ? Distrust(seen) : seen;

    /// <summary>
    /// 识别之后换过，用户看着现在的这一份，说还是这部作品。他点头的只是这一份，以后比的时候里面有一个变过的都不是它，见 <see cref="StorageProbe.FindReplacement"/>。
    /// 没能入库、又退回来的候选也带着，刷新了页面、重新启动之后也一样。
    /// </summary>
    public static string? Accept(string? seen) => Parse(seen) is { } before ? (before with { IsAccepted = true, IsDoubtful = false }).ToString() : seen;

    /// <summary>见 <see cref="Accept"/>。</summary>
    public static bool WasAccepted(string? seen) => Parse(seen) is { IsAccepted: true };

    /// <summary>登记的时候放着它的那个文件夹，见 <see cref="GetHome"/>。不知道时为空。</summary>
    public static string? ReadHome(string? seen) => Parse(seen)?.Home is { Length: > 0 } home ? home : null;

    /// <summary>入了库的就是它，不用再记着换过、核对过，见 <see cref="Distrust"/> 和 <see cref="Accept"/>，也不用再逐个比了，核对的时候读了很多标识的不留在库里。</summary>
    public static string? Trust(string? seen) => Parse(seen) is { } before && (before.IsAccepted || before.IsDoubtful || before.Extra is { Print: Evidence.Lost })
        ? (before with { IsAccepted = false, IsDoubtful = false, Others = before.Others is { Files.Count: > OtherFiles.Few } others ? others.ForgetIdentities() : before.Others, Extra = before.Extra is { Print: Evidence.Lost } ? null : before.Extra }).Shorten().ToString() : seen;

    /// <summary>还是那个文件，只是改了名、挪了位置，或者刚入库，记下它现在的标识。</summary>
    /// <param name="now">不知道的为空，记着的不动。</param>
    public static string? Follow(string? seen, PlaceKeys now)
    {
        if (Parse(seen) is not { } before) return now.Own ?? seen;
        var isInsideKept = before.IsInsideKept(now);
        return (before with
        {
            Identity = now.Own ?? before.Identity,
            Home = now.Home ?? before.Home,
            // 整个库拷到了新硬盘上的，里面的标识也都换了。以前记的再也对不上，留着的话会当成里面都换过了
            MainIdentity = isInsideKept ? before.MainIdentity : now.Main ?? "",
            Identities = isInsideKept ? before.Identities : new string?[before.Files.Length],
            Others = isInsideKept ? before.Others : before.Others?.ForgetIdentities()
        }).Shorten().ToString();
    }

    /// <summary>
    /// 入库之前最后一次核对的时候看到的还是它，照它现在的标识记下，记号也留着。网络盘重新挂载过、放过里面的歌之后，它自己和最大的那个的标识都会变，别的变没变要一个个重新读：
    /// 还照以前的，之后改了名就跟不过去；都不要了，别的换成大小和时间碰巧一样的就看不出来。
    /// </summary>
    /// <param name="read">里面现在有什么，连同各自的标识。都没有变的不用读。</param>
    public static string? Renew(string? seen, PlaceKeys now, Func<SourceContent> read)
    {
        if (Parse(seen) is not { } before) return seen;
        if (before.Name.Length == 0 || before.IsInsideKept(now)) return Follow(seen, now);
        var content = read();
        var left = content.MainFiles.Concat(content.Rest).Select(OtherFile.Of).ToList();
        // 标识没有变的先对上，剩下的看大小和时间。改过的不知道是哪一个，为空
        var files = before.ListAll().ToArray();
        var kept = files.Select(file => file.Identity is { Length: > 0 } then ? Use(it => file.IsAlike(it) && FileIdentity.IsSame(then, it.Identity)) : null).ToArray();
        for (var i = 0; i < files.Length; i++) files[i] = files[i] with { Identity = kept[i] ?? Use(files[i].IsAlike) };
        return (before with
        {
            Identity = now.Own!,
            Home = now.Home ?? before.Home,
            MainIdentity = now.Main ?? "",
            Identities = [.. files.Take(before.Files.Length).Select((file, i) => i == 0 ? null : file.Identity)],
            Others = before.Others is { Digest: null } others ? others with { Files = [.. others.Files.Select((file, i) => file with { Identity = files[before.Files.Length + i].Identity })] } : before.Others
        }).ToString();

        string? Use(Predicate<OtherFile> isIt)
        {
            if (left.FindIndex(isIt) is not (>= 0 and var at)) return null;
            var identity = left[at].Identity;
            left.RemoveAt(at);
            return identity;
        }
    }

    private bool IsInsideKept(PlaceKeys now) => now.Own == null || !FileIdentity.IsProof(now.Own) || FileIdentity.IsSame(Identity, now.Own) || FileIdentity.IsSurelySame(MainIdentity, now.Main);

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

    /// <summary>放着它的那个文件夹的标识，记下来以后比。它自己就是一个挂载点的，外面的文件夹说明不了挂上来的是哪一个，为空。</summary>
    /// <param name="identity">来源的标识。</param>
    public static string? GetHome(string? identity, string? folder) => FileIdentity.IsOnAnotherDevice(identity, folder) ? null : folder;

    /// <summary>一个位置上现在的，<paramref name="seen"/> 比 <paramref name="other"/> 记得准：一点不差的，其次是还在的更多的，再其次是一共的大小更接近的。</summary>
    /// <exception cref="IOException">没能读全里面的内容。</exception>
    public static bool IsMoreAccurate(string? seen, string? other, PresentFiles now)
    {
        return Parse(seen) is { } before && (Parse(other) is not { } its || Rank(before).CompareTo(Rank(its)) > 0);

        (bool, long, long) Rank(SeenFile file)
        {
            var (kept, difference) = (GetKept(file.Main, now.Of(file.Category)), Math.Abs(now.Size - file.Size));
            return (difference == 0 && kept == SizeOf(file.Files), kept, -difference);
        }
    }

    /// <summary>识别之后，这个位置上的内容怎么变了。要访问磁盘，通过 <see cref="StorageProbe"/> 调用。</summary>
    /// <param name="seen">识别时的记录。没有记录时看不出来，不算换过。</param>
    /// <param name="identity">来源现在的标识。</param>
    /// <param name="moment">是什么时候记下的，写在说明里。</param>
    /// <param name="isFirm">见 <see cref="StorageProbe.IsFirmAt"/>。这时大小和时间碰巧都一样、标识却不一样的，是换上来的另一个。标识说不清的，取过内容的样本就看样本。</param>
    /// <param name="isQuick">先不看样本，之后还要再核对一遍。</param>
    /// <param name="isMoved">改了名、挪了位置，记录要自己跟过去。标识证明得了还是那个文件夹的，旁边的改过也跟，不然收藏留在已经没有了的名字上。用户正在入库的不用，可以请他核对。</param>
    /// <returns>换过时说明换了什么，没有换过时为空。</returns>
    /// <exception cref="IOException">里面的内容现在读不到，看不出来。</exception>
    public static string? FindReplacement(string? seen, string? identity, string path, Func<string, FoundFile> inspect, bool isFirm, string moment = "识别", bool isQuick = false, bool isMoved = false)
    {
        if (Parse(seen) is not { } before) return null;
        var file = Path.Combine(path, before.Name);
        if (before.Name.Length == 0) return IsIt(before.Identity, identity) ? null : $"这个位置的文件和{moment}时不一样了";

        var found = inspect(file);
        var isThere = found.State == PathState.Present && IsIt(before.MainIdentity, found.Identity);
        // 用同一个引擎做的两个游戏，最大的可能都是一模一样的运行库，标识证明不了的还要看别的
        if (isThere && (isQuick || before.Category != TopCategory.Game || FileIdentity.IsSurelySame(before.MainIdentity, found.Identity))) return CheckBody();

        var now = SourceContent.Read(path, isFolder: true, before.Category);
        if (found.State == PathState.Unknown || now.IsPartial) throw new IOException($"读不到识别时看到的文件: {file}");
        if (isThere) return before.IsMostlyKept(now) ? null : $"文件夹里的内容和{moment}时不一样了";
        // 标识靠得住的、取过样本的要一对一地对，不能只看大小和时间
        var isLoose = !isFirm && (isQuick || before.Extra == null);
        if (isLoose && before.HasMostOf(now) || before.HasRenamedLargest(path, now.MainFiles, inspect)) return CheckBody();
        if ((isFirm || before.Extra != null) && before.IsMost(SizeOf(before.Files) - SizeOf(before.Pair(path, identity, inspect, spare: 2, isAsked: false, isFirm, isImport: true).Gone), now.MainFiles)) return CheckBody();
        if (before.HasKeptBody(path, now, identity, inspect, isFirm)) return null;
        if (found.State == PathState.Present) return $"文件夹里的“{before.Name}”和{moment}时不一样了";
        return SourcePresence.IsDisconnected(file, path, FileIdentity.IsOnAnotherDevice(before.Identity, before.MainIdentity), inspect) ? throw new IOException($"识别时看到的文件所在的存储没有接上: {file}") : $"文件夹里的“{before.Name}”在{moment}之后不见了";

        string? CheckBody() => isQuick || (isMoved ? FileIdentity.IsSurelySame(before.Identity, identity) || !before.IsAnotherBeside(new(path, isFolder: true)) : !before.IsBodyReplaced(path, identity, inspect, isFirm)) ? null : $"文件夹里的内容和{moment}时不一样了";

        bool IsIt(string? then, string? now) => FileIdentity.IsSurelySame(then, now) || before.HasLargest(path) && !(isFirm && IsFirmlyAnother(then, now, identity)) && (isQuick || before.HasNoOtherSample(file));
    }

    /// <summary>
    /// 代表作品的说明不了是哪一部，也要看旁边的：分类是按里面有什么决定的，压缩包、小说旁边放一张封面就算图片，放一页说明就算文字，几首歌、几十张图旁边放一段广告就算视频。
    /// 同一个发布者的两部，封面、说明、广告可能一模一样。代表作品的不超过三个，旁边又有别的能算作品的才是这样，入库之前还要旁边的不到它们的十分之一的不算。
    /// 超过三个的，旁边的比它们加起来还大才是，不超过十张的图片旁边有它们四分之一大的书就算（几张彩页、一模一样的广告图）。压缩包常常和解开的放在一起，也可能是另一种格式、附赠的，比它们大十倍以上才算在里面（旁边的是几张试看、几段试听），几段视频旁边的都算：视频多半是广告。
    /// </summary>
    public static bool HasBodyBeside(string? seen) => Parse(seen)?.HasBodyBeside() == true;

    /// <param name="isStrict">标识说明不了，全靠内容来认：旁边的再小也要看。</param>
    private bool HasBodyBeside(bool isStrict = false)
    {
        if (Category is TopCategory.Game or TopCategory.Unknown || Others?.Sizes is not { } sizes || sizes.Keys.All(kind => kind == Category)) return false;
        var (own, archives) = (SizeOf(Files) + sizes.GetValueOrDefault(Category), sizes.GetValueOrDefault(TopCategory.Unknown));
        var size = sizes.Sum(kind => kind.Key == Category ? 0 : kind.Value);
        if (Files.Length <= SourceContent.Few && (isStrict || size * 10 >= own) || Category == TopCategory.Text && Files.All(file => file.Size < SourceContent.Short)) return true;
        if (Category != TopCategory.Video && archives < own * 10) size -= archives;
        return size > own || Category == TopCategory.Picture && Files.Length <= SourceContent.Kept && !sizes.ContainsKey(Category) && size * 4 >= own;
    }

    // 代表作品的只是附带的：封面、说明、广告、PV，不到旁边的一半大。歌不算，只剩下扫描图、台本的说不清还是不是这部作品。旁边的只有几张封面的也不算，它们不是正文
    private bool IsMinor() => Category != TopCategory.Audio && (SizeOf(Files) + Others!.Sizes.GetValueOrDefault(Category)) * 2 <= Others.Sizes.Sum(kind => kind.Key == Category ? 0 : kind.Value) &&
        !(Others.Digest == null && ListBeside().ToArray() is { Length: <= SourceContent.Few } beside && Array.TrueForAll(beside, file => file.Kind == TopCategory.Picture));

    private IEnumerable<OtherFile> ListBeside() => (Others?.Files ?? []).Where(file => file.Kind != Category);

    /// <summary>
    /// 旁边的（<see cref="HasBodyBeside(string)"/>）换过了：没有了，又有了别的，不管是不是同一种，图集换成了几首歌、一段视频也是，见 <see cref="BodyChange"/>。没有别的，是删掉了，不算。
    /// 多得合起来记了的（<see cref="OtherFiles.Most"/>），少了一个、变了一个就说不清还是不是那些，当作换过，请用户核对。
    /// </summary>
    /// <param name="identity">来源现在的标识。</param>
    /// <param name="inspect">标识能证明的，改写过也还是它，说得清是另一个的不是。</param>
    /// <param name="isFirm">见 <see cref="StorageProbe.IsFirm"/>，这时标识不一样的就是另一个：先删掉再写的，马上又会用上刚空出来的编号。</param>
    /// <exception cref="UnreadableContentException">没能读全里面的内容。</exception>
    /// <exception cref="HiddenPartException">没有换成别的，可是多半在没有权限看的文件夹里，不是删掉了。</exception>
    private bool IsBodyReplaced(string path, string? identity, Func<string, FoundFile> inspect, bool isFirm)
    {
        if (!HasBodyBeside()) return false;
        var now = SourceContent.Read(path, isFolder: true, Category);
        if (now.IsPartial) throw new UnreadableContentException(path);
        var denied = FindDenied(now);
        var isReplaced = HasChanged(now, change => change.IsReplaced(), file => inspect(Path.Combine(path, file.Path)).Identity, isFirm ? (then, there) => IsFirmlyAnother(then, there, identity) : null);
        if (denied == null || isReplaced && !Compare(now).IsHidden) return isReplaced;
        return isReplaced || IsMostlyGone(ListBeside(), now) ? throw new HiddenPartException(denied, isDenied: true) : false;
    }

    // 代表作品的不见了，它只是附带的，旁边的正文都还在，又没有多少别的：只是整理过。代表作品的已经不是那一个了，叫一样的名字也当作新放进来的
    private bool HasKeptBody(string path, SourceContent now, string? identity, Func<string, FoundFile> inspect, bool isFirm) =>
        HasBodyBeside() && IsMinor() && !HasChanged(now, change => !change.IsKept(), file => inspect(Path.Combine(path, file.Path)).Identity, isFirm ? (then, there) => IsFirmlyAnother(then, there, identity) : null, isNameTrusted: false);

    /// <summary>标识说明不了、全靠内容来认的时候，旁边的换过了。</summary>
    /// <exception cref="IOException">没能读全里面的内容。</exception>
    private bool IsAnotherBeside(PresentFiles now) => HasBodyBeside(isStrict: true) && HasChanged(now.Read(Category), change => change.IsReplaced());

    // 靠内容来认的时候看哪些：代表作品的说明不了是哪一部的，旁边的也算在里面。合起来记着的整个当作一个文件，见 OtherFiles.ToStamp
    private OtherFile[] Content => !HasBodyBeside(isStrict: true) ? Main : Others!.Digest is { } digest ? [.. Main, new(OtherFiles.ToStamp(digest), null, TopCategory.Unknown)] : [.. Main, .. ListBeside().Select(Simplify)];

    // 同上，只有代表作品的那些。来源就是单个文件的，不一定知道是哪一类
    private OtherFile[] Main => Name.Length == 0 ? [new(Files[0], null, TopCategory.Unknown)] : [.. ListMain().Select(Simplify)];

    // 只看是哪一类，大小和时间
    private static OtherFile Simplify(OtherFile file) => file with { Identity = null, Name = null };
    private static OtherFile Simplify(MainFile file) => new(file.Stamp, null, file.Path.Length == 0 ? TopCategory.Unknown : SourceContent.GetKind(file.Path));

    // 现在的里面，和上面这些比的
    private IReadOnlyList<MainFile> In(PresentFiles now)
    {
        if (!HasBodyBeside(isStrict: true)) return now.Of(Category);
        var content = now.Read(Category);
        var beside = content.Rest.Where(file => SourceContent.GetKind(file.Path) is var kind && kind != Category && Others!.Sizes.ContainsKey(kind) && Counts(file));
        if (Others!.Digest == null) return [.. content.MainFiles, .. beside];
        var digest = HasSameDigest(content) ? Others.Digest : OtherFiles.Summarize(beside.Select(OtherFile.Of)); // 都删掉了的不算换过，也不能当作还在
        return digest == null ? content.MainFiles : [.. content.MainFiles, new MainFile(digest, OtherFiles.ToStamp(digest))];
    }

    // 旁边的没有了多少、又有了多少，isIt 是看它算不算变了。合起来记着的都还在的没有变，不都在的当作变了
    /// <param name="identify">为空时只看大小和修改时间，这时全靠内容来认。</param>
    /// <param name="isAnother">两个标识说的是不是两个文件，默认要说得清才算。</param>
    /// <param name="isNameTrusted">代表作品的同一类，名字没有变、大小差得不多的当作改过标签。</param>
    private bool HasChanged(SourceContent now, Func<BodyChange, bool> isIt, Func<MainFile, string?>? identify = null, Func<string?, string?, bool>? isAnother = null, bool isNameTrusted = true)
    {
        if (Others!.Digest != null && HasSameDigest(now)) return false;
        if (Others.Digest != null && ListSummed(now).Length > 0) return true;
        var all = now.MainFiles.Concat(now.Rest).ToArray();
        var files = all.Where(Counts).ToLookup(file => SourceContent.GetKind(file.Path));
        var body = ListBeside().ToArray(); // 合起来记的没有，到这里的都没有了
        var there = body.Select(file => file.Kind).Distinct().SelectMany(kind => files[kind]).ToArray();
        var identities = new Dictionary<MainFile, string?>(ReferenceEqualityComparer.Instance); // 用得着的才读，读过的不再读
        var match = new StampMatch(body, there.Select(OtherFile.Named));
        match.FindByStamp((i, at) => !IsAnother(body[i], there[at]));
        if (!IsChanged()) return false;
        if (identify == null) return true;
        // 改写过的，标识证明得了还是它
        match.Find((i, at) => FileIdentity.IsSurelySame(body[i].Identity, Identify(there[at])), Enumerable.Range(0, body.Length).Where(i => body[i].Identity != null));
        return IsChanged();

        bool IsChanged()
        {
            var (sizes, others) = (Others.Sizes.Where(kind => kind.Key != Category).ToDictionary(), files.Where(same => same.Key != Category && !Others.Sizes.ContainsKey(same.Key)).SelectMany(same => same));
            var (kept, more, covers, replacements) = SplitOwn();
            return isIt(new BodyChange(kept, sizes, Others.Digest != null ? sizes : Sum(match.Gone), Sum(match.Left.Select(at => there[at]).Concat(others).Select(OtherFile.Of)), more + SizeOfNewLoose(now), covers, replacements));
        }

        // 代表作品的同一类，还在的和那时没有的各有多大。标识证明得了还是它的，名字没有变、大小差得不多的，是改过标签；标识说得清是另一个的，名字一样也是换上来的。合起来记的看不出是哪几个，只看一共多了多少
        (long Kept, long More, long Covers, int Count) SplitOwn()
        {
            var (own, then) = (files[Category].ToArray(), ListOwn().ToArray());
            if (Others.Digest != null && Others.Sizes.TryGetValue(Category, out var size)) return (Math.Min(SizeOf(own), size + SizeOf(Files)), Math.Max(0, SizeOf(own) - size - SizeOf(Files)), 0, 0);
            var same = new StampMatch(then, own.Select(OtherFile.Named));
            same.FindAlike((i, at) => !IsAnother(then[i], own[at]));
            same.FindRewritten((i, at) => isNameTrusted && MayBeTagged(then[i].Stamp, own[at].Stamp) && !IsAnother(then[i], own[at]), (i, at) => FileIdentity.IsSurelySame(then[i].Identity, Identify(own[at])));
            var fresh = same.Left.Select(at => own[at]).ToArray();
            return (SizeOf(own) - SizeOf(fresh), SizeWithoutCovers(fresh), SizeOf(fresh) - SizeWithoutCovers(fresh), fresh.Length);
        }

        bool IsAnother(OtherFile then, MainFile file) => then.Identity != null && (isAnother ?? FileIdentity.IsSurelyAnother)(then.Identity, Identify(file));

        string? Identify(MainFile file)
        {
            if (identities.TryGetValue(file, out var identity)) return identity;
            StorageProbe.Report(); // 可能有上千个要看
            return identities[file] = identify?.Invoke(file);
        }

        static Dictionary<TopCategory, long> Sum(IEnumerable<OtherFile> files) => files.GroupBy(file => file.Kind).ToDictionary(same => same.Key, SizeOf);
    }

    // 和代表作品的同一类，一个个记着的
    private IEnumerable<OtherFile> ListOwn() => ListAll().Where(file => file.Kind == Category);

    // 要比的
    private bool Counts(MainFile file) => SourceContent.MayCount(Category, file) && !IsLoose(file);

    // 图片和很短的文字，那时没有算在正文里的另外看，见 Loose
    private bool IsLoose(MainFile file) => Category != TopCategory.Game && SourceContent.IsLoose(file) && SourceContent.GetKind(file.Path) is var kind && kind != Category && !(kind == TopCategory.Picture ? Others?.Sizes.ContainsKey(kind) == true : CountsNotes);

    // 合起来记着的那些都还在，一点没有变
    private bool HasSameDigest(SourceContent now) => ListSummed(now) is { Length: > 0 } left && IsSummed(left, now, _ => true);

    // 现在的里面，合起来记着的那几类
    private MainFile[] ListSummed(SourceContent now)
    {
        var files = now.MainFiles.Concat(now.Rest).Where(Counts).ToLookup(file => SourceContent.GetKind(file.Path));
        return Except(Others!.Sizes.Keys.SelectMany(kind => files[kind]), ListMain());
    }

    /// <summary>
    /// 合起来记着的那些都在里面。比记着的多出几个，后来才有的多半是挤进了最大的几个里的，不然就是最新的那几个。
    /// </summary>
    /// <param name="left">和最大的几个对上了的之外，现在还有的。</param>
    /// <param name="isFine">多出来的是这些，算不算没有变过。</param>
    private bool IsSummed(MainFile[] left, SourceContent now, Func<MainFile[], bool> isFine)
    {
        var (main, order) = (now.MainFiles.ToHashSet(), left.Where(Counts).OrderBy(MayAdd));
        return new[] { order.ThenBy(main.Contains).ThenBy(file => file.Stamp.Modified), order.ThenBy(file => file.Stamp.Modified) }.Any(files =>
        {
            var summed = files.Take(Others?.Digest == null ? 0 : Others.Count).ToHashSet();
            return OtherFiles.Summarize(summed.Select(OtherFile.Of)) == Others?.Digest && isFine([.. left.Where(file => !summed.Contains(file))]);
        });
    }

    // 多出来不算变过。封面、说明不算，正文就是图片、文字的（见 HasBodyBeside）又多了一个的算
    private bool MayAdd(MainFile file) => SourceContent.MayAdd(Category, file) && !(Category != TopCategory.Game && Counts(file) && Others?.Sizes.ContainsKey(SourceContent.GetKind(file.Path)) == true);

    // 取到了样本，可以比
    private bool HasSample => Extra is { Print.Length: > 0 } and not { Print: Evidence.Lost };

    // 这个文件里，最大的那个那时就有的那么长还和取过的样本一样。没有取过、没能取到的，现在读不到的说不清，为空。读得到，那时有内容的那几段现在却都是 0、一段可以比的都没有的不一样
    private bool? IsSampleOf(string file) => Extra?.Print switch
    {
        null or "" => null,
        Evidence.Lost => false,
        var print => ContentPrint.ReadBrief(file, Files[0].Size) is { } now ? now.Length > 0 && ContentPrint.IsStill(print, now) == true : null
    };

    private bool? HasSameSample(string path) => IsSampleOf(Path.Combine(path, Name));

    // 读不了内容的时候，最大的那个还可能是它：大小和时间都没有变，或者取过样本、之后又写长了，正在拷的就是这样，多半也正是拷的那个程序占着。变短了的不是
    private bool MayStillBe(FileStamp now) => now.Matches(Files[0]) || HasSample && now.Size >= Files[0].Size;

    // 没有取过样本的不用比，取过的要一样。现在读不到的说不清，不能当成没有取过
    private bool HasNoOtherSample(string file) => Extra is not { Print.Length: > 0 } || (IsSampleOf(file) ?? throw new UnreadableContentException(file));

    // 用户核对的时候看着的就是这个样子，还没有写到的地方也还没有写到。没有取样本的，还有那时读不到内容、照样请他核对了的，标识都证明得了，看标识就行。现在读不到的说不清，为空
    private bool? IsUntouched(string file) => Extra?.Print switch
    {
        null => true,
        "" when FileIdentity.IsProof(GetIdentity(0)) => true,
        Evidence.Lost => false,
        var print => ContentPrint.ReadBrief(file, Files[0].Size) is { } now ? ContentPrint.IsUntouched(print, now) : null
    };

    // 这个文件就是最大的那一个，或者和它一样
    private bool IsLargest(string file) => FileStamp.Read(file) is { } now && now.Matches(Files[0]) && HasNoOtherSample(file);

    /// <summary>
    /// 还是用户核对时看着的那一个。他点头的只是那一个，所以比 <see cref="FindReplacement"/> 严：大小和修改时间都一样，标识或者样本却明确不同的，是换上来的另一个。那时还没有写到、之后写进了内容的也不是。
    /// </summary>
    /// <param name="identity">来源现在的标识。</param>
    /// <param name="isFirm">见 <see cref="StorageProbe.IsFirmAt"/>。这时标识不一样就是另一个，差不多同时创建的两个，创建时间一样也不算。</param>
    /// <exception cref="UnreadableContentException">要比样本才分得清，现在却读不了内容。</exception>
    public static bool IsStill(string? seen, string? identity, string path, Func<string, FoundFile> inspect, bool isFirm = false)
    {
        if (Parse(seen) is not { } before) return false;
        var file = before.FindLargest(path, inspect); // 名字可能变过
        var (then, there) = (before.Name.Length == 0 ? before.Identity : before.MainIdentity, inspect(file)); // 大小、时间和标识是一次读到的，分开读的话中间可能又换过
        if ((there.Stamp ?? FileStamp.Read(file))?.Matches(before.Files[0]) != true || IsLost(then, there.Identity)) return false;
        if (!FileIdentity.IsSurelySame(then, there.Identity) && !(before.IsUntouched(file) ?? throw new UnreadableContentException(file))) return false;
        // 往文件夹里放张封面，Samba 报出来的创建时间就变了，所以里面最大的那个认得出来时只看它
        (then, var now) = then.Length > 0 && there.Identity != null ? (then, there.Identity) : (before.Identity, identity);
        return !(isFirm && IsFirmlyAnother(then, now, identity)) && !FileIdentity.IsAnother(then, now, before.Files[0].Modified);
    }

    // 最大的那个现在在哪里。原来的名字上没有了、已经是另一个了的，它可能只是改了名、和别的换了名字、挪了位置：大小和时间都一样，标识或者样本又能证明就是它的才算
    private string FindLargest(string path, Func<string, FoundFile> inspect)
    {
        var file = Path.Combine(path, Name);
        if (Name.Length == 0 || inspect(file) is var there && (there.State == PathState.Unknown || there.State == PathState.Present && (there.Stamp ?? FileStamp.Read(file))?.Matches(Files[0]) == true && !FileIdentity.IsSurelyAnother(MainIdentity, there.Identity))) return file;
        var now = SourceContent.Read(path, isFolder: true, Category);
        if (now.IsPartial) throw new UnreadableContentException(path);
        var startedAt = Stopwatch.GetTimestamp(); // 一样长的可能有很多，云盘上读一次样本就要一两秒，读了十秒还没有找到就算了，请用户核对
        return now.MainFiles.Concat(now.Rest).Where(one => one.Stamp.Matches(Files[0])).Select(one => Path.Combine(path, one.Path)).TakeWhile(_ => Stopwatch.GetElapsedTime(startedAt) < TimeSpan.FromSeconds(10)).FirstOrDefault(IsIt) ?? file;

        bool IsIt(string one)
        {
            StorageProbe.Report();
            return FileIdentity.IsSurelySame(MainIdentity, inspect(one).Identity) || HasSample && IsUntouched(one) == true;
        }
    }

    // 那时的标识靠得住，现在读不到了，确认不了还是它
    private static bool IsLost(string? then, string? now) => now == null && FileIdentity.IsProof(then);

    /// <summary>
    /// 里面代表作品的文件一个都没有变，也没有多出来，没有挑进最大的几个里的也是。大小和时间一样、标识却说得清是另一个的也是换过了，标识读不到了的确认不了。一个只能抵一个：两个名字是同一个文件的（硬链接），换掉了一个，剩下的那一个不能抵两次。
    /// 附带的多了少了、游戏玩过一次多出来一点存档，不算变过。
    /// </summary>
    /// <param name="home">标识自己不会变时，来源现在的标识。这时标识不一样的就是另一个。会变的为空。</param>
    public static bool HasSameFiles(string? seen, SourceContent now, string? home = null)
    {
        if (Parse(seen) is not { } before || before.Category != now.Chosen || now.MainFiles.Count == 0) return false;
        if (before.Name.Length == 0) return before.Files[0].Matches(now.MainFiles[0].Stamp); // 来源就是单个文件的，标识记在来源上，见 IsStill
        // 最大的几个和剩下的放在一起对：一样大的改了名，挑出来的就可能换了一个；多出来的存档比记着的大，也会把它们挤到剩下的里面
        var (then, files) = (before.ListAll().ToArray(), now.MainFiles.Concat(now.Rest).ToArray());
        var there = files.Select(OtherFile.Of).ToArray(); // 可能有几千个，两两比的时候不用再算各是哪一类
        var (fileOf, takenBy) = (Enumerable.Repeat(-1, then.Length).ToArray(), Enumerable.Repeat(-1, files.Length).ToArray());
        // 标识说不清、时间差一两秒也算的，对得上的可能不止一个。一点不差的先对上，多出来就算变过的先挑；再给还没有找到记录的找，占着的让它另找一个，已经对上了的不会又落了单
        var needed = Enumerable.Range(0, files.Length).OrderBy(at => before.MayAdd(files[at])).ToArray();
        var records = Enumerable.Range(0, then.Length).ToLookup(i => then[i].Stamp);
        // 合起来记着的，剩下的要正好是那些。没有变过的先照原来的次序对上，不然大小、时间碰巧都一样的，抵掉的可能是另一种
        for (var i = 0; before.Others?.Digest != null && i < Math.Min(before.Files.Length, now.MainFiles.Count); i++)
            if (files[i].Stamp == then[i].Stamp && files[i].Identity == then[i].Identity && MayBe(i, i)) Pair(i, i);
        foreach (var isExact in new[] { true, false })
            foreach (var at in needed)
                if (takenBy[at] < 0 && records[files[at].Stamp].FirstOrDefault(i => fileOf[i] < 0 && (!isExact || files[at].Identity == then[i].Identity) && MayBe(i, at), -1) is >= 0 and var record) Pair(record, at);
        foreach (var at in needed.Where(at => takenBy[at] < 0 && (at < now.MainFiles.Count || before.Counts(files[at])))) FindRecord(at, new bool[then.Length]);
        if (!Enumerable.Range(0, then.Length).All(i => fileOf[i] >= 0 || FindFile(i, new bool[files.Length]))) return false;
        var left = files.Where((_, at) => takenBy[at] < 0).ToArray();
        if (before.Category != TopCategory.Game) return before.IsSummed(left, now, added => added.All(before.MayAdd));

        // 游戏玩过一次多出来的，加起来不到全部的百分之一。存档、数据文件只记了最大的几个，没有挤进去的本来就有，挤了进去的，同一种的已经记满了、又不比记着的大，也可能本来就有
        var largest = files.Where((_, at) => takenBy[at] >= 0 && takenBy[at] < before.Files.Length).ToArray();
        return before.IsSummed(left, now, added => added.All(before.MayAdd) && SizeOf(added.Where(file => now.IsCounted(file) || now.MainFiles.Contains(file) && !MayBeOld(file))) * 100 <= before.Size);

        bool MayBeOld(MainFile file) => before.Files.Length >= SourceContent.MostKept && before.Files.All(stamp => file.Stamp.Size <= stamp.Size) ||
            largest.Where(one => Path.GetExtension(one.Path).Equals(Path.GetExtension(file.Path), StringComparison.OrdinalIgnoreCase)).ToArray() is { Length: >= SourceContent.Kept } same && same.All(one => file.Stamp.Size <= one.Stamp.Size);

        void Pair(int i, int at) => (fileOf[i], takenBy[at]) = (at, i);

        bool FindFile(int i, bool[] tried)
        {
            for (var at = 0; at < files.Length; at++)
            {
                if (tried[at] || !MayBe(i, at)) continue;
                tried[at] = true;
                if (takenBy[at] >= 0 && !FindFile(takenBy[at], tried)) continue;
                Pair(i, at);
                return true;
            }
            return false;
        }

        bool FindRecord(int at, bool[] tried)
        {
            for (var i = 0; i < then.Length; i++)
            {
                if (tried[i] || !MayBe(i, at)) continue;
                tried[i] = true;
                if (fileOf[i] >= 0 && !FindRecord(fileOf[i], tried)) continue;
                Pair(i, at);
                return true;
            }
            return false;
        }

        // 同一类的才能抵：少了一首歌，旁边碰巧一样大的封面不是它。剩下的里面记着的都是要比的，不要比的也不能抵
        bool MayBe(int i, int at) => (then[i], there[at]) is var (one, it) && one.IsAlike(it) && (i < before.Files.Length ? at < now.MainFiles.Count || SourceContent.MayLead(before.Category, files[at]) : before.Counts(files[at])) && !IsLost(one.Identity, it.Identity) &&
            !FileIdentity.IsSurelyAnother(one.Identity, it.Identity) && !(home != null && IsFirmlyAnother(one.Identity, it.Identity, home));
    }

    /// <summary>
    /// 能证明就是看到的那一个，换掉之后又放了回来：内容没有变，标识靠得住，或者取过的样本也一样。标识证明不了、又没有取过样本的不算：exFAT 上空出来的编号和创建时间会给另一个用，大小和时间也可能碰巧一样。
    /// </summary>
    public static bool IsProven(string? seen, string? identity, string path, Func<string, FoundFile> inspect)
    {
        if (Parse(seen) is not { } before) return false;
        var file = before.FindLargest(path, inspect);
        var (then, now) = before.Name.Length == 0 ? (before.Identity, identity) : (before.MainIdentity, inspect(file).Identity);
        return FileStamp.Read(file)?.Matches(before.Files[0]) == true && (FileIdentity.IsSurelySame(then, now) || before.IsSampleOf(file) == true);
    }

    /// <summary>两次看到的内容一样：代表作品的文件一个不多，一个不少，大小和修改时间都没有变。</summary>
    public static bool HasSameFiles(string? one, string? other)
    {
        if (Parse(one) is not { } mine || Parse(other) is not { } its || mine.Files.Length != its.Files.Length || !mine.SharesBodyWith(its)) return false;
        return mine.Name.Length == 0 || its.Name.Length == 0 ? mine.Files[0].Matches(its.Files[0]) : Except(mine.Main, its.Main).Length == 0; // 单个文件是哪一类，只看它自己不一定知道
    }

    /// <summary>
    /// 两次在同一个位置上看到的，光看记下的就能确认是同一个：标识能证明，或者大小、时间和样本都一样。
    /// 文件夹里面的也要没有变：还是那一个文件夹，里面也可能换成了另一张专辑，碰巧每一首的大小和时间都一样。各自的标识、样本对不上的说不清，要到磁盘上核对，见 <see cref="Sight.IsStillAt"/>。
    /// </summary>
    public static bool IsSame(string? one, string? other)
    {
        var (isSure, hasSameSample) = (FileIdentity.IsSurelySame(ReadIdentity(one), ReadIdentity(other)), ContentPrint.IsSame(ReadSample(one), ReadSample(other)));
        if (Parse(one) is not { Name.Length: > 0 } mine || Parse(other) is not { Name.Length: > 0 } its) return isSure || hasSameSample == true && HasSameFiles(one, other);
        if (hasSameSample == false || !isSure && hasSameSample == null || mine.Files.Length != its.Files.Length || !mine.SharesBodyWith(its)) return false;
        var rest = its.ListMain().ToList();
        return mine.ListMain().All(file => rest.FindIndex(it => it.IsAlike(file) && (file.Identity is not { Length: > 0 } || it.Identity is not { Length: > 0 } || FileIdentity.IsSame(file.Identity, it.Identity))) is >= 0 and var at && rest.Remove(rest[at]));
    }

    /// <summary>
    /// 现在读不了那里的内容，看先后两次记下的：后来看到的已经是另一个了。最大的那个大小和时间都一样，样本却不一样的是，不过一样长的有几个、又改过名字的，取的可能不是同一个的，说不清。
    /// 标识说得清是另一个的，和变短了、又证明不了还是它的也是，文件夹里别的大部分都还在的除外。又写长了的可能还是它，正在拷的就是这样。
    /// </summary>
    public static bool IsReplacedBy(string? one, string? other)
    {
        if (Parse(one) is not { } mine || Parse(other) is not { } its) return false;
        var (then, now, isAlike) = (mine.GetIdentity(0), its.GetIdentity(0), mine.Files[0].Matches(its.Files[0]));
        if (isAlike && mine.HasSample && its.HasSample && (mine.Name == its.Name || mine.Extra!.Alike == 1 && its.Extra!.Alike == 1) && ContentPrint.IsStill(mine.Extra!.Print, its.Extra!.Print) is { } isStill) return !isStill;
        if (mine.Name == its.Name && (FileIdentity.IsSurelySame(then, now) || its.Files[0].Size >= mine.Files[0].Size && !FileIdentity.IsSurelyAnother(then, now))) return false;
        return mine.Name.Length == 0 || its.Name.Length == 0 || !mine.SharesMostWith(its, FileIdentity.IsSurelyAnother, isLoose: true);
    }

    /// <summary>在两个位置上看到的可能是同一个：标识能证明，或者内容一样。</summary>
    public static bool IsLike(string? one, string? other)
    {
        var (mine, its) = (ReadIdentity(one), ReadIdentity(other));
        return FileIdentity.IsSurelySame(mine, its) || !FileIdentity.IsCopy(mine, its) && HasSameFiles(one, other) && ContentPrint.IsSame(ReadSample(one), ReadSample(other)) != false;
    }

    /// <summary>两次在同一个位置上看到的可能是同一部。文件夹没有换，里面的也可能换成了另一部，所以大部分都一样才算。大小和时间碰巧都一样的，标识靠得住时看标识，靠不住时最大的那个还要样本一样。</summary>
    /// <param name="isFirm">见 <see cref="StorageProbe.IsFirm"/>。</param>
    public static bool MayBeSameWork(string? one, string? other, bool isFirm)
    {
        if (Parse(one) is not { Name.Length: > 0 } mine || Parse(other) is not { Name.Length: > 0 } its) return IsLike(one, other);
        return !(mine.Files[0].Matches(its.Files[0]) && ContentPrint.IsSame(ReadSample(one), ReadSample(other)) == false) &&
            (IsLater(mine, its, (then, now) => isFirm && IsFirmlyAnother(then, now, its.Identity)) || IsLater(its, mine, (then, now) => isFirm && IsFirmlyAnother(now, then, its.Identity)));

        // 不知道哪一次在前，改过标签的要照先后才说得通
        static bool IsLater(SeenFile before, SeenFile after, Func<string?, string?, bool> isAnother) => before.SharesBodyWith(after) && before.SharesMostWith(after, isAnother);
    }

    // 正文可能在旁边的，旁边的大部分也要一样，见 HasBodyBeside。只有一边有的，另一边是删掉了、解开了，还是换成了和代表作品同一类的别的，见 BodyChange
    private bool SharesBodyWith(SeenFile its)
    {
        if (!HasBodyBeside() || !its.HasBodyBeside()) return !IsTakenOver(this, its) && !IsTakenOver(its, this);
        if (Others!.Digest != null || its.Others!.Digest != null) return OtherFiles.AreSame(Others, its.Others);
        var (body, there) = (ListBeside().ToArray(), its.ListBeside().ToArray());
        var match = new StampMatch(body, there);
        match.FindByStamp((_, _) => true);
        var (size, shared) = (SizeOf(body), (SizeOf(body) - SizeOf(match.Gone)) * 2);
        return shared >= size || shared >= SizeOf(there);

        static bool IsTakenOver(SeenFile one, SeenFile other)
        {
            if (!one.HasBodyBeside() || one.Category != other.Category) return false;
            var (body, sizes) = (one.Others!.Sizes.Where(kind => kind.Key != one.Category).ToDictionary(), other.Others?.Sizes ?? []);
            if ((one.Others.Digest ?? other.Others?.Digest) != null && sizes.Keys.Any(one.Others.Sizes.ContainsKey)) return false; // 合起来记的，还有这几种的看不出变了多少
            var match = new StampMatch(one.ListBeside(), other.ListBeside());
            match.FindByStamp((_, _) => true);
            var (own, now) = (one.ListOwn().ToArray(), other.ListOwn().ToArray());
            var same = new StampMatch(own, now);
            same.FindAlike(MayBe);
            same.FindRewritten((i, at) => MayBeTagged(own[i].Stamp, now[at].Stamp) && MayBe(i, at), (i, at) => FileIdentity.IsSurelySame(own[i].Identity, now[at].Identity));
            var fresh = SizeOf(same.Left.Select(at => now[at]));
            return new BodyChange(SizeOf(other.ListOwn()) - fresh, body, one.Others.Digest != null ? body : Sum(match.Gone), new Dictionary<TopCategory, long>(), fresh).IsReplaced();

            bool MayBe(int i, int at) => !FileIdentity.IsSurelyAnother(own[i].Identity, now[at].Identity); // 名字一样，标识说得清是另一个的，是换上来的
        }

        static Dictionary<TopCategory, long> Sum(IEnumerable<OtherFile> files) => files.GroupBy(file => file.Kind).ToDictionary(same => same.Key, SizeOf);
    }

    // 大小和时间没有变的，占了其中一边的大部分。isLoose 是只要说不清就算，叫什么名字都行，不然换到了别的名字上的要说得通，见 StampMatch
    private bool SharesMostWith(SeenFile its, Func<string?, string?, bool> isAnother, bool isLoose = false)
    {
        var (files, there) = (ListAll().ToArray(), its.ListAll().ToArray());
        var match = new StampMatch(files, there, at => Others?.Digest == null && (Category != TopCategory.Game || there[at].Kind is not (TopCategory.Unknown or TopCategory.Text)) ? true : null,
            Others?.Digest is { } digest ? left => (its.Others?.Digest ?? OtherFiles.Summarize(left.Select(at => there[at]))) == digest : null);
        if (isLoose) match.FindAlike(MayBe);
        else match.FindAlike((i, at) => FileIdentity.IsSurelySame(files[i].Identity, there[at].Identity), Enumerable.Range(0, files.Length).Where(i => files[i].Identity is { Length: > 0 }));
        if (!isLoose) match.FindByStamp(MayBe);
        var shared = SumKept(match) * 2;
        return shared >= SizeOf(Files) || shared >= SizeOf(its.Files);

        bool MayBe(int i, int at) => !isAnother(files[i].Identity, there[at].Identity);
    }

    // 和现在有的一对一地比。合起来记着的看不出有哪些，游戏里零碎的只记最大的几个，封面、链接这些本来就不记
    private StampMatch CreateMatch(MainFile[] now) => new(ListAll(), now.Select(OtherFile.Named), at => !Counts(now[at]) ? SourceContent.MayLead(Category, now[at]) ? null : false : Others?.Digest == null ? true : null,
        Others?.Digest is { } digest ? left => OtherFiles.Summarize(left.Select(at => now[at]).Where(Counts).Select(OtherFile.Of)) == digest : null);

    // 代表作品的那些里，还在的一共多大
    private long SumKept(StampMatch match) => SizeOf(Files.Where((_, i) => !match.IsGone(i)));

    // 来源就是单个文件的，是它自己的
    private string? GetIdentity(int i) => i > 0 ? Identities[i] : Name.Length == 0 ? Identity : MainIdentity;

    // 代表作品的那些
    private IEnumerable<OtherFile> ListMain() => Files.Select((stamp, i) => (Stamp: stamp, Label: Labels.Length > 0 ? Labels[i] : (Category, null), Identity: GetIdentity(i))).Select(file => new OtherFile(file.Stamp, file.Identity, file.Label.Item1, file.Label.Item2));

    // 一个个记着的
    private IEnumerable<OtherFile> ListAll() => ListMain().Concat(Others?.Files ?? []);

    /// <summary>最大的那个文件里，那时就有的那么长还和取过的样本一样。要访问磁盘，通过 <see cref="StorageProbe"/> 调用。</summary>
    /// <returns>没有取过，现在读不到，或者变短了时为空。</returns>
    public static bool? HasSameSample(string? seen, string path) => Parse(seen)?.HasSameSample(path);

    /// <summary>同上，用户核对过的：那时还没有写到、之后写进了内容的也不一样了。</summary>
    public static bool? IsUntouched(string? seen, string path) => Parse(seen) is { } before ? before.IsUntouched(Path.Combine(path, before.Name)) : null;

    /// <summary>读不了内容、比不了样本的时候，看大小和时间，这里的还可能是它：都没有变，或者取过样本、之后又写长了。要访问磁盘，通过 <see cref="StorageProbe"/> 调用。</summary>
    public static bool MayStillBe(string? seen, string path) => Parse(seen) is { } before && FileStamp.Read(Path.Combine(path, before.Name)) is { } now && before.MayStillBe(now);

    /// <summary>最大的那个文件的名字上，现在的还是看到的那一个：标识能证明，在原处改写过的也算，或者大小和修改时间都没有变，标识也没有说是另一个。</summary>
    public static bool IsLargest(string? seen, FoundFile now) => ReadLargest(seen) is { File: var file } &&
        (FileIdentity.IsSurelySame(file.Identity, now.Identity) || file.Stamp is { } stamp && now.Stamp?.Matches(stamp) == true && !FileIdentity.IsSurelyAnother(file.Identity, now.Identity));

    /// <summary>看到的最大的那个文件还在原来的相对位置上，大小和修改时间都没有变。它说明不了是哪一部的，旁边的也没有换过，见 <see cref="HasBodyBeside(string)"/>。</summary>
    /// <exception cref="IOException">要看旁边的，没能读全里面的内容。</exception>
    public static bool HasSameStamp(string? seen, string path) => Parse(seen) is { } before && before.HasLargest(path) && !before.IsAnotherBeside(new(path, isFolder: true));

    /// <summary>同上，取过样本的样本也一样。</summary>
    /// <exception cref="UnreadableContentException">取过样本，现在却读不了内容，看不出还是不是它。</exception>
    public static bool HasSameContent(string? seen, string path) => Parse(seen) is { } before && before.IsLargest(Path.Combine(path, before.Name)) && !before.IsAnotherBeside(new(path, isFolder: true));

    /// <summary>
    /// 看到的那个文件夹现在在这里：里面最大的还是那一个，标识和内容都没有变，其余的一个不少，见 <see cref="HasWholeContent"/>。文件夹自己的标识说不准时用它，见 <see cref="FileIdentity.IsProof"/>。
    /// </summary>
    /// <exception cref="IOException">没能读全里面的内容。</exception>
    public static bool IsMovedTo(string? seen, string path, Func<string, FoundFile> inspect) => Parse(seen) is { Name.Length: > 0 } before &&
        FileIdentity.IsSame(before.MainIdentity, inspect(Path.Combine(path, before.Name)).Identity) && HasWholeContent(seen, path, isFolder: true);

    /// <summary>
    /// 看到的那个文件夹还在这里，没有挪过：里面最大的那个大小和时间都没有变，取过的样本也一样，没有取过、现在读不到的标识一样。别的少了几个也是。
    /// 文件夹自己的标识说不准时用它，不然旁边一份用硬链接做的副本更像是它。
    /// </summary>
    /// <exception cref="IOException">见 <see cref="HasSameStamp"/>。</exception>
    public static bool HasKeptLargest(string? seen, string path, Func<string, FoundFile> inspect) => Parse(seen) is { Name.Length: > 0 } before && HasSameStamp(seen, path) &&
        (before.HasSameSample(path) ?? FileIdentity.IsSame(before.MainIdentity, inspect(Path.Combine(path, before.Name)).Identity));

    /// <summary>内容和看到的完全一样：最大的那个大小和修改时间都没有变，其余的一个不少，见 <see cref="HasAllAndBeside"/>。</summary>
    /// <exception cref="IOException">没能读全里面的内容。</exception>
    public static bool HasWholeContent(string? seen, string path, bool isFolder) =>
        HasSameContent(seen, path) && (!isFolder || HasAllAndBeside(seen, new PresentFiles(path, isFolder: true)));

    /// <summary>
    /// 看到的那些都还是原来的，有的又写长了，其余的是后来放进来的。登记的时候还没有写完、写完之后再看就是这样。
    /// 变过的要标识能证明还是它，而且没有变短，写完之后改了名字的也算。标识对不上的、不在了的都不算，标识证明不了的，分不清是写完了还是换成了别的。
    /// 比全部的百分之一还小的不管：下载工具会在旁边放一个记着进度的文件，写完了自己删掉。用户核对过的不算，他看着的只是那时的样子。看出换过一次的也不算。
    /// </summary>
    /// <param name="identity">来源现在的标识。</param>
    /// <param name="isImported">入了库的，旁边的换过也还是那一部，见 <see cref="HasBodyBeside(string)"/>。还没有入库的不行，不然拿旧资料也能入库。</param>
    /// <exception cref="IOException">没能读全里面的内容。</exception>
    public static bool HasOnlyGrown(string? seen, string? identity, string path, Func<string, FoundFile> inspect, bool isImported = false)
    {
        if (HasToBeWhole(seen) || Parse(seen) is not { } before) return false;
        if (before.Name.Length == 0) return FileIdentity.IsSurelySame(before.Identity, identity) && FileStamp.Read(path)?.Size >= before.Files[0].Size;
        if (FileIdentity.IsCopy(before.Identity, identity)) return false;
        var pair = before.Pair(path, identity, inspect, spare: 100, isAsked: false, isFirm: false);
        return before.IsMostlyLeft(pair.Gone, spare: 100) && (isImported || !before.IsBodyReplaced(path, identity, inspect, isFirm: false)) && (pair.IsUnread ? throw new UnreadableContentException(Path.Combine(path, before.Name)) : true);
    }

    /// <summary>
    /// 用户点了识别的那个文件夹里，还是那时看到的那一部：大部分都还在，又写长了、改过标签的也算。
    /// 文件夹能证明还是那一个的，现在有的大部分是那时就有的（删掉了不要的版本），或者名字和大小都差不多（每一首都重新存过）的也是。证明不了的可能是换成了另一部，现在有的要全都是那时就有的才算。
    /// </summary>
    /// <param name="identity">来源现在的标识。</param>
    /// <param name="isFirm">见 <see cref="StorageProbe.IsFirm"/>。这时标识不一样的就是另一个，大小和时间碰巧一样也不算还在。</param>
    /// <returns>取过样本的那一个现在读不了内容、没能比的，别的都像还是它也说不清，为空。</returns>
    /// <exception cref="IOException">没能读全里面的内容。</exception>
    public static bool? HasStayed(string? seen, string? identity, string path, Func<string, FoundFile> inspect, bool isFirm)
    {
        if (Parse(seen) is not { Name.Length: > 0 } before) return false;
        var pair = before.Pair(path, identity, inspect, spare: 2, isAsked: true, isFirm);
        return !before.HasStayed(pair.Gone, pair.Added, pair.IsSampleGone, identity, path, isFirm) || before.IsBodyReplaced(path, identity, inspect, isFirm) ? false : pair.IsUnread ? null : true;
    }

    private bool HasStayed(List<FileStamp> gone, List<MainFile> added, bool isSampleGone, string? identity, string path, bool isFirm)
    {
        if (IsMostlyLeft(gone, spare: 2)) return true;
        var isSame = FileIdentity.IsSurelySame(Identity, identity);
        var here = new PresentFiles(path, isFolder: true);
        var now = here.Of(Category);
        if (!isFirm && !isSampleGone) return isSame ? HasMostOf(here.Read(Category)) || Compare(here) != Match.None : now.Count > 1 && HasOnlyGrownOrShrunk(here);
        var others = now.Where(file => added.Exists(it => it.Path == file.Path)).ToArray();
        if (!isSame) return now.Count > 1 && others.Length == 0;
        // 重新存过的，名字没有变，大小差不多，时间不一样。大小和时间一点没有变、标识或者样本却说是另一个的不算
        var resaved = now.Where(file => !others.Contains(file) || !gone.Exists(it => it.Matches(file.Stamp))).ToArray();
        return others.Length < now.Count && SizeOf(others) * 2 <= SizeOf(now) || IsLike(Main, resaved) && HasLargestOfAboutTheSameSize(resaved);
    }

    /// <summary>
    /// 看到的那些和现在里面的一对一地对，一个只能抵一个。大小和时间没有变的算，标识明确是另一个的除外；变过的要标识能证明还是它。
    /// 取过样本的那一个没有了的，可能是整个换成了另一部，碰巧每一个都一样长：别的只有大小和时间一样还不够，名字也要没有变，或者说得通，见 <see cref="StampMatch.FindByStamp"/>。
    /// 它没有了，和它一样长的却没有少，或者它的名字上正是碰巧一样长的另一个，就是换过了，别的名字一样也说明不了什么。它也可能只是改了名、和别的换了名字，所以要先去找它。
    /// </summary>
    /// <param name="identity">来源现在的标识。</param>
    /// <param name="spare">少了的不到几分之一就够了，变过的不再逐个看标识。</param>
    /// <param name="isAsked">用户点了识别的，见 <see cref="HasStayed"/>：变短了的也算。</param>
    /// <param name="isFirm">见 <see cref="StorageProbe.IsFirm"/>，这时标识不一样的就是另一个。里面链接到别的存储上的不算。</param>
    /// <param name="isImport">入库之前核对的，见 <see cref="FindReplacement"/>。又写长了的要用户核对。标识靠不住的，不一样也不算变过：网络盘重新挂载之后可能全都变了，exFAT 上改了名、挪进了子文件夹编号就变。文件夹自己的一点没有变的，里面的也没有重新编过，不一样的还是另一个。</param>
    /// <returns>
    /// 看到的里面现在没有了的，现在的里面那时没有的。IsSampleGone 是取过样本的那一个没有了，或者那时就没能取到、现在又不在原来的名字上了。
    /// IsUnread 是它在原来的名字上，大小和时间也没有变（入库之前核对的除外，又写长了的也可能还是它），标识说不清，现在又读不了内容，暂且当作还在。
    /// </returns>
    /// <exception cref="IOException">没能读全里面的内容，或者读不到样本，看不出来。</exception>
    private (List<FileStamp> Gone, List<MainFile> Added, bool IsSampleGone, bool IsUnread) Pair(string path, string? identity, Func<string, FoundFile> inspect, int spare, bool isAsked, bool isFirm, bool isImport = false)
    {
        var now = SourceContent.DropSystemFiles([.. SourceContent.List(path).Select(file => (Path: Path.GetRelativePath(path, file.FullName), File: SourceContent.Follow(file)))
            .Select(file => new MainFile(file.Path, FileStamp.Read(file.File))).OrderByDescending(file => file.Stamp.Size)], file => file.Path);
        var (files, identities, first) = (ListAll().ToArray(), new Dictionary<string, string?>(), Extra == null ? 0 : 1); // 取过样本的那一个另外找
        var match = CreateMatch(now);
        var alike = now.Where(file => files[0].IsAlike(OtherFile.Of(file))).ToArray(); // 和最大的那个一样长、时间也一样的，现在有这些
        var (there, isReplaced, isUnread) = (alike.FirstOrDefault(file => file.Path == Name), false, false);
        // 取过样本的那一个，大小和时间一样还不够，样本也要一样。先看原来的名字上的，又写长了的也在那里，现在读不到内容的说不清，暂且不算变过。标识能证明的不用读，标识说得清是另一个的，读不到也是换过了
        Match(isImport ? there : Array.Find(now, file => file.Path == Name), file =>
        {
            if (HasItsSample(file) is { } hasSame) return hasSame;
            if (!HasSample || IsIt(MainIdentity, file)) return Files[0].Matches(file.Stamp);
            return isUnread = MayStillBe(file.Stamp) && !FileIdentity.IsSurelyAnother(MainIdentity, Identify(file)) && !(isFirm && IsFirmlyAnother(MainIdentity, Identify(file), identity));
        });
        Match(Array.Find(alike, file => FileIdentity.IsProof(MainIdentity) && IsIt(MainIdentity, file)));
        // 标识证明就是它的先对上，几首一样长、时间也一样时才不会对错
        match.FindAlike((i, at) => IsIt(files[i].Identity, now[at]), ListProven(first));
        var isSampleGone = IsSampleGone();
        if (isSampleGone)
        {
            // 一样长的少了，多半是它删掉了、改过标签，别的名字没有变就够了，不用去找。不够的，或者一个都没有少的，才看它在文件夹里改成了什么名字
            var hasFewer = there == null && alike.Length < Extra!.Alike;
            if (hasFewer) MatchRest();
            if (!hasFewer || !IsMostlyLeft(ListGone(), spare)) Match(FindRenamed());
            isSampleGone = IsSampleGone();
            isReplaced = isSampleGone && Extra!.Print.Length > 0 && !hasFewer;
        }
        // 没有取过样本、标识靠得住的也是，名字上的是另一个，别的没有记过标识的就说明不了什么
        else isReplaced = isFirm && there != null && match.IsGone(0) && IsFirmlyAnother(MainIdentity, Identify(there), identity);
        if (!isReplaced) MatchRest();
        // 变过的要逐个看标识，里面可能有几千个，所以大部分都在的就不看了
        if (!IsMostlyLeft(ListGone(), spare)) match.Find((i, at) => (isAsked || now[at].Stamp.Size >= files[i].Stamp.Size) && IsIt(files[i].Identity, now[at]), ListProven(from: 0));
        return (ListGone(), [.. match.Left.Select(at => now[at])], isSampleGone, isUnread);

        // 另外记着的可能有几百个，网络盘上一个个读标识很慢，换到了别的名字上的说不说得通要看它们，别的时候不看
        IEnumerable<int> ListProven(int from) => Enumerable.Range(from, Files.Length - from).Where(i => FileIdentity.IsProof(files[i].Identity));

        List<FileStamp> ListGone() => [.. Files.Where((_, i) => match.IsGone(i))];

        bool IsSampleGone() => Extra != null && match.IsGone(0);

        void Match(MainFile? file, Func<MainFile, bool>? isIt = null)
        {
            if (file != null && IsSampleGone() && Array.IndexOf(now, file) is var at && match.Left.Contains(at) && isIt?.Invoke(file) != false) match.Take(0, at);
        }

        // 别的几个，大小和时间没有变的。取过样本的那一个没有了的，名字也要说得通
        void MatchRest()
        {
            var isNumbered = !isImport && !isSampleGone || FileIdentity.IsSurelySame(Identity, identity);
            bool MayBe(int i, int at) => files[i].Identity is not { Length: > 0 } then || !(isFirm ? IsFirmlyAnother(then, Identify(now[at]), identity) : isNumbered && FileIdentity.IsAnother(then, Identify(now[at]), files[i].Stamp.Modified));
            if (isSampleGone) match.FindByStamp(MayBe, first);
            else match.FindAlike(MayBe, Enumerable.Range(first, Files.Length - first));
        }

        // 取过样本的那一个改成了什么名字，名字像的先读。一样长的可能有很多，云盘上读一次就要一两秒，读了十秒还没有找到就算了，请用户核对
        MainFile? FindRenamed()
        {
            if (!HasSample) return null;
            var (startedAt, isClear) = (Stopwatch.GetTimestamp(), true);
            foreach (var file in alike.Where(file => file != there).OrderBy(file => Rank(file.Path)).ThenBy(file => file.Path, StringComparer.Ordinal)) // 记下的是名字排在最前面的那一个，见 SourceContent.Read
            {
                if (Stopwatch.GetElapsedTime(startedAt) > TimeSpan.FromSeconds(10)) return null;
                switch (HasItsSample(file))
                {
                    case true: return file;
                    case null: isClear = false; break;
                }
            }
            return isClear ? null : throw new UnreadableContentException(Path.Combine(path, Name));
        }

        bool? HasItsSample(MainFile file)
        {
            StorageProbe.Report();
            return IsSampleOf(Path.Combine(path, file.Path));
        }

        // 只是挪进了子文件夹的，前后多了几个字、少了几个字的，多半就是它
        int Rank(string name)
        {
            var (mine, its) = (Path.GetFileNameWithoutExtension(Name), Path.GetFileNameWithoutExtension(name));
            return mine == its ? 0 : its.Contains(mine) || mine.Contains(its) ? 1 : 2;
        }

        bool IsIt(string? then, MainFile file) => FileIdentity.IsSurelySame(then, Identify(file));

        string? Identify(MainFile file)
        {
            if (identities.TryGetValue(file.Path, out var identity)) return identity;
            StorageProbe.Report(); // 可能有几千个要看
            return identities[file.Path] = inspect(Path.Combine(path, file.Path)).Identity;
        }
    }

    /// <summary>少了的不到几分之一。</summary>
    private bool IsMostlyLeft(List<FileStamp> gone, int spare) => SizeOf(gone) * spare <= SizeOf(Files);

    /// <summary>标识靠得住的存储上（<see cref="StorageProbe.IsFirmAt"/>），大小和时间一样的其实是另一个：单个文件看它自己，文件夹看里面最大的那个文件。</summary>
    public static bool IsAnother(string? seen, PlaceKeys now) => Parse(seen) is { } before && (before.Name.Length == 0 ? IsFirmlyAnother(before.Identity, now.Own, now.Own) : IsFirmlyAnother(before.MainIdentity, now.Main, now.Own));

    // 标识自己不会变的磁盘上，两次都有、又不一样的就是另一个。文件夹里链接到别的存储上的，那里的标识可能会变。设备号重新启动之后会变，所以和来源现在的（home）比
    private static bool IsFirmlyAnother(string? then, string? now, string? home) => then is { Length: > 0 } && now is { Length: > 0 } && !FileIdentity.IsSame(then, now) && !FileIdentity.IsOnAnotherDevice(home, now);

    /// <summary>看到的那些一个不少都还在。同一类的才是它：音乐换成了一样长的视频，大小和时间也可能都一样。</summary>
    private bool HasAll(PresentFiles now) => Except(Main, now.Of(Category).Select(Simplify)).Length == 0;

    /// <summary>同上，标识说明不了、全靠内容来认的，旁边的也没有换过，见 <see cref="HasBodyBeside(string)"/>。</summary>
    public static bool HasAllAndBeside(string? seen, PresentFiles now) => Parse(seen) is { } before && before.HasAll(now) && !before.IsAnotherBeside(now);

    /// <summary>这里现在放着的，是其中哪些来源看到的那些。</summary>
    /// <param name="own">应该在这里的那一条看到的。要比它更像才算：用同一个引擎做的两个游戏，最大的可能都是一模一样的运行库。</param>
    /// <param name="read">取出来源上的记录。</param>
    /// <returns>最像的在前面。IsWhole 是它的一个不少都在这里，IsOverOwn 是 own 看到的大部分也还在，或者只是改过标签。</returns>
    public static (T Source, bool IsWhole, bool IsOverOwn)[] FindOwners<T>(string? own, IEnumerable<T> sources, Func<T, string?> read, PresentFiles here)
    {
        var expected = Parse(own);
        var mine = expected?.GetKept(here) ?? 0;
        return sources.Select(source => (Source: source, Seen: Parse(read(source)))).Where(other => other.Seen?.IsSameAs(here) == true)
            .Select(other => (other.Source, Kept: other.Seen!.GetKept(here), Size: SizeOf(other.Seen.Content))).Where(other => other.Kept > mine)
            .OrderByDescending(other => other.Kept).Select(other => (other.Source, other.Kept == other.Size, expected != null &&
                // 每一集都差不多大时，换成了另一集也像是改过标签。那一集的一个不少都在这里、自己的一个都不在的，就不是
                (mine * 2 >= SizeOf(expected.Content) || (mine > 0 || other.Kept < other.Size) && IsLike(expected.Content, expected.In(here))))).ToArray();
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
        var (own, expected) = (Parse(mine), Parse(mine)?.Content ?? []);
        var (itsOnly, mineOnly) = (Except(other.Content, expected), Except(expected, other.Content));
        var (now, then) = (other.In(here), other.In(home));
        if (GetKept(itsOnly, then) is > 0 and var stayed && (stayed * 2 >= SizeOf(itsOnly) || stayed >= GetKept(itsOnly, now))) return Resident.Its;
        var shared = Except(other.Content, itsOnly);
        if (own != null)
        {
            var (there, elsewhere) = (own.In(home), GetKept(mineOnly, own.In(here)));
            // 大部分都在那里，或者那里剩下的全是它的
            if (IsMostlyIn(mineOnly, there, than: elsewhere) || GetKept(mineOnly, there) is var kept && kept > elsewhere && kept == SizeOf(Except(there, shared))) return Resident.Mine;
        }

        // 都对不上的，是登记之后改过，或者换成了别的。改过标签、更新过一版的，名字还是那些，大小只差一点
        var (left, original) = (Except(then, shared), Except(now, shared));
        var size = SizeOf(left);
        var isLikeIts = then.Count > 0 && SizeOf(left.Where(file => original.Any(one => Names.Equals(one.Path, file.Path) && IsClose(one.Stamp.Size, file.Stamp.Size)))) * 2 >= size;
        if (mineOnly.Length > 0 && Except(own!.In(home), shared) is var others && IsLike(mineOnly, others) && IsNearer(SizeOf(others) - SizeOf(mineOnly), size - SizeOf(itsOnly)) &&
            !(isLikeIts && IsMostlyIn(expected, own.In(here), than: 0))) return Resident.LikeMine; // 应该在这里的大部分都还在，就没有换过
        return isLikeIts ? Resident.LikeIts : Resident.Stranger;
    }

    /// <summary>看到的那些大部分都在这里，而且比 <paramref name="than"/> 那里的多。</summary>
    public static bool IsMostlyIn(string? seen, PresentFiles here, PresentFiles than) =>
        Parse(seen) is { } before && IsMostlyIn(before.Content, before.In(here), before.GetKept(than)) && !before.IsAnotherBeside(here);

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
            Parse(fileKey) is { } seen && MatchSizes(seen.Content, seen.In(now)).Matched < SizeOf(seen.Content);
    }

    /// <summary>一个位置上现在的，和看到的是不是同一份。只看大小和修改时间。</summary>
    public static Match Compare(string? seen, PresentFiles now) => Parse(seen)?.Compare(now) ?? Match.None;

    private Match Compare(PresentFiles now) => IsAnotherBeside(now) ? Match.None : IsSameAs(now) ? Except(Content, In(now).Select(Simplify)).Length == 0 ? Match.Exact : Match.Mostly
        : HasOnlyGrownOrShrunk(now) ? Match.Part
        : IsLike(Content, In(now)) && HasLargestOfAboutTheSameSize(In(now)) ? Match.Like : Match.None;

    /// <summary>一个位置上现在的，<paramref name="seen"/> 看到的那些比 <paramref name="other"/> 看到的多。后者一个不少都还在的不算，多出来的是登记之后又加的。</summary>
    public static bool IsMoreAlike(string? seen, string? other, PresentFiles now) => Parse(seen) is { } before && Parse(other) is { } its &&
        its.GetKept(now) is var kept && kept < SizeOf(its.Content) && before.GetKept(now) > kept;

    /// <summary>一个位置上现在的，大小和 <paramref name="seen"/> 更接近，而不是 <paramref name="other"/>。</summary>
    public static bool IsNearer(string? seen, string? other, PresentFiles now) => Parse(seen) is { } before && Parse(other) is { } its &&
        IsNearer(SizeOf(before.In(now)) - SizeOf(before.Content), SizeOf(its.In(now)) - SizeOf(its.Content));

    // 相差无几的分不清：拷过去的一份删掉了一首，和哪一边比都差那么多
    private static bool IsNearer(long one, long other) => Math.Abs(one) * 5 < Math.Abs(other) * 4;

    private static bool IsMostlyIn(OtherFile[] files, IReadOnlyList<MainFile> now, long than) => GetKept(files, now) is var kept && kept > than && kept * 2 >= SizeOf(files);

    // 改过标签、更新过一版的，文件差不多还是那些，每个都只差一点。只比总的大小的话，不同的两部碰巧也会差不多
    private static bool IsLike(OtherFile[] files, IReadOnlyList<MainFile> now) =>
        MatchSizes(files, now) is var (matched, extra) && matched > 0 && matched * 5 >= SizeOf(files) * 4 && extra * 5 <= SizeOf(now);

    /// <summary>同一类、大小只差一点的一对一配起来。</summary>
    /// <returns>看到的里面配上了的一共多大，现在的里面没有配上的一共多大。</returns>
    private static (long Matched, long Extra) MatchSizes(OtherFile[] files, IReadOnlyList<MainFile> now)
    {
        var (rest, matched) = (now.Select(Simplify).OrderByDescending(file => file.Stamp.Size).ToList(), 0L);
        foreach (var file in files.OrderByDescending(file => file.Stamp.Size))
            if (rest.FindIndex(other => other.Kind == file.Kind && IsClose(file.Stamp.Size, other.Stamp.Size)) is >= 0 and var i)
            {
                matched += file.Stamp.Size;
                rest.RemoveAt(i);
            }
        return (matched, SizeOf(rest));
    }

    /// <summary>大小只差一点。</summary>
    public static bool IsClose(FileStamp? one, FileStamp? other) => one is { } a && other is { } b && IsClose(a.Size, b.Size);

    public static bool IsClose(long one, long other) => Math.Abs(one - other) * 20 <= Math.Max(one, other);

    // 名字没有变，改过标签、嵌进了封面的，大小差不到一半
    private static bool MayBeTagged(FileStamp one, FileStamp other) => Math.Max(one.Size, other.Size) * 2 <= Math.Min(one.Size, other.Size) * 3;

    /// <summary>是文件夹里代表作品的文件之一。</summary>
    public static bool HasFile(string? seen, FileMark file) =>
        Parse(seen) is { Name.Length: > 0 } before && (FileIdentity.IsSurelySame(before.MainIdentity, file.Identity) || before.Files.Any(stamp => file.Stamp?.Matches(stamp) == true));

    /// <summary>代表作品的文件里有这么大的。</summary>
    public static bool HasFile(string? seen, long size) => Parse(seen)?.Files.Any(file => file.Size == size) == true;

    /// <summary>文件很多时只记了最大的几个，比那些都小的说不清登记时有没有。</summary>
    public static bool MayHaveFile(string? seen, long size) => Parse(seen) is { Files.Length: >= SourceContent.Kept } before && before.Files.All(file => size <= file.Size);

    // 最大的那个还在原来的相对位置上，一多半也都一样。两个游戏常常带着一模一样的运行库，只看最大的那个会认错
    private bool IsSameAs(PresentFiles here)
    {
        var now = In(here);
        if (now.FirstOrDefault(file => Names.Equals(file.Path, Name)) is not { } largest || !largest.Stamp.Matches(Files[0])) return false;
        var kept = GetKept(here) * 2;
        return kept >= SizeOf(Content) && kept >= SizeOf(now);
    }

    // 改过标签、更新过一版的，名字还是那个。不看名字的话，大小碰巧差不多的别的文件也算进来了
    private bool HasLargestOfAboutTheSameSize(IReadOnlyList<MainFile> now) => now.Any(file => Names.Equals(file.Path, Name) && IsClose(file.Stamp.Size, Files[0].Size));

    // 登记之后又放进来很多，例如只有第一集时就入库的；或者删掉了一大半，剩下的都是登记过的
    private bool HasOnlyGrownOrShrunk(PresentFiles here) => GetKept(here) is > 0 and var kept && (kept == SizeOf(Content) || kept == SizeOf(In(here)));

    private bool HasLargest(string path) => FileStamp.Read(Path.Combine(path, Name)) is { } now && now.Matches(Files[0]);

    // 打过汉化补丁的，语音、运行库这些还在，别的可能都换了：还在的有四分之一，或者只是删掉了一些，那时没有的不到还在的一半
    private bool IsMostlyKept(SourceContent now)
    {
        var (all, summed) = (ListThere(now), Others?.Digest == null ? 0 : Others.Sizes.Values.Sum());
        var match = new StampMatch(ListAll(), all.Select(OtherFile.Named));
        match.FindByStamp((_, _) => true);
        var (then, isSummed) = (SizeOf(ListAll()), summed > 0 && HasSameDigest(now));
        var kept = then - SizeOf(match.Gone) + (isSummed ? summed : 0);
        return kept * 4 >= then + summed || (SizeOf(match.Left.Select(at => all[at])) - (isSummed ? summed : 0)) * 2 <= kept;
    }

    // 删掉了不要的版本、添了别的版本、重新保存过其中几个，大部分都还在。封面和扫描图不在比较的范围里。换到了别的名字上的算不算，见 StampMatch
    private bool HasMostOf(SourceContent now)
    {
        var match = CreateMatch([.. now.MainFiles, .. now.Rest]);
        match.FindByStamp((_, _) => true);
        return IsMost(SumKept(match), now.MainFiles);
    }

    private bool IsMost(long kept, IReadOnlyList<MainFile> now) => kept > 0 && (kept * 2 >= SizeOf(Files) || kept * 2 >= SizeOf(now));

    /// <summary>看到的那些文件，现在还在的一共多大。代表作品的说明不了是哪一部、旁边的又换过了的，一点都不算。</summary>
    private long GetKept(PresentFiles here) => IsAnotherBeside(here) ? 0 : GetKept(Content, In(here));

    private static long GetKept(OtherFile[] files, IReadOnlyList<MainFile> now) => SizeOf(files) - SizeOf(Except(files, now.Select(Simplify)));

    // 一对一地找，几个一模一样大的只剩一个时只能算剩一个。同一类的才能抵。时间完全一样的先配好，再找只精确到两秒的
    private static T[] Except<T>(IEnumerable<T> files, IEnumerable<OtherFile> others, Func<T, OtherFile> read)
    {
        var rest = others.CountBy(file => file).ToDictionary(); // 可能有几千个
        var gone = files.Where(file => !Take(read(file))).OrderBy(file => read(file).Stamp.Modified).ToList();
        if (gone.Count == 0) return [];
        var near = rest.SelectMany(file => Enumerable.Repeat(file.Key, file.Value)).OrderBy(file => file.Stamp.Modified).ToList();
        gone.RemoveAll(file => near.FindIndex(read(file).IsAlike) is >= 0 and var i && near.Remove(near[i]));
        return [.. gone];

        bool Take(OtherFile file)
        {
            if (rest.GetValueOrDefault(file) is not (> 0 and var count)) return false;
            rest[file] = count - 1;
            return true;
        }
    }

    private static OtherFile[] Except(IEnumerable<OtherFile> files, IEnumerable<OtherFile> others) => Except(files, others.Select(Simplify), Simplify);
    private static MainFile[] Except(IEnumerable<MainFile> files, IEnumerable<OtherFile> others) => Except(files, others.Select(Simplify), Simplify);
    private static long SizeOf(IEnumerable<FileStamp> files) => files.Sum(file => file.Size);
    private static long SizeOf(IEnumerable<OtherFile> files) => files.Sum(file => file.Stamp.Size);
    private static long SizeOf(IEnumerable<MainFile> files) => files.Sum(file => file.Stamp.Size);

    // 在文件夹里改了名、挪了位置，同时还编辑过标签的，从标识认出来。一起拷进来的小文件创建时间可能一模一样，所以文件编号也要一样。
    private bool HasRenamedLargest(string path, IReadOnlyList<MainFile> now, Func<string, FoundFile> inspect) =>
        now.Any(file => FileIdentity.IsSurelySame(MainIdentity, inspect(Path.Combine(path, file.Path)).Identity));
}

/// <summary>大小和时间都没有变，要比内容的样本才分得清还是不是它，现在却读不了内容：没有权限，或者别的程序占着。和没有取过样本的不一样，不能当成没有变过，等读得了再看。</summary>
internal sealed class UnreadableContentException(string path) : IOException($"读不到内容，看不出还是不是它: {path}");

/// <summary>作品的文件夹读得到，里面有一部分却不知道还在不在：放在另一块存储上，那一块没有接上，或者没有权限列出来，见 <see cref="StorageProbe.FindHidden"/>。</summary>
/// <param name="name">是里面的哪一个，相对作品的文件夹。</param>
/// <param name="isDenied">没有权限。</param>
internal sealed class HiddenPartException(string name, bool isDenied) : IOException($"作品里面有一部分读不到: {name}，{(isDenied ? "没有权限" : "存储没有接上")}")
{
    public string Name { get; } = name;
    public bool IsDenied { get; } = isDenied;

    /// <summary>给用户看的。</summary>
    public (string Fact, string Advice) Explain() => Explain(Name, IsDenied);

    /// <summary>不再用那一块存储的，也说明怎样才能接着做。没有权限的不能这样说，里面的多半都还在。</summary>
    public static (string Fact, string Advice) Explain(string name, bool isDenied) => isDenied ? ($"没有权限读取作品里面的“{name}”", "请检查它的权限，能读取之后再试")
        : ($"作品里面的“{name}”所在的存储没有接上", "请恢复连接后重试，不再用那一块的，先删掉这个空的文件夹或者断开的链接");
}

/// <summary>一个位置上现在的标识，记录跟过来的时候照它记下，见 <see cref="SeenFile.Follow"/>。</summary>
/// <param name="Own">来源自己的。看不出还是不是记着的那一个的为空。</param>
/// <param name="Home">放着它的那个文件夹的，见 <see cref="SeenFile.GetHome"/>。</param>
/// <param name="Main">里面最大的那个文件的。来源就是单个文件的、大小和时间变过的为空。</param>
internal readonly record struct PlaceKeys(string? Own, string? Home = null, string? Main = null);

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

    /// <exception cref="IOException">没能读全。</exception>
    public SourceContent Read(TopCategory category) => _contents.GetOrAdd(category, _ =>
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
    public bool Matches(FileStamp other) => Size == other.Size && HasSameTime(other);

    /// <summary>见 <see cref="Matches"/>。</summary>
    public bool HasSameTime(FileStamp other) => Modified == other.Modified ||
        (Modified.Ticks % TimeSpan.TicksPerSecond == 0 || other.Modified.Ticks % TimeSpan.TicksPerSecond == 0) && (Modified - other.Modified).Duration() <= TimeSpan.FromSeconds(2);
}
