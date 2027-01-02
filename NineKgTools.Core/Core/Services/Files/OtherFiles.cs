using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Media.Source;

namespace NineKgTools.Core.Services.Files;

/// <summary>
/// 代表作品的文件每种扩展名只挑最大的几个，见 <see cref="SourceContent.MainFiles"/>，剩下的（<see cref="SourceContent.Rest"/>）记在这里：用户核对过的那一份、看出换过一次之后放回来的那一份，它们也要一个都没有变才算。
/// 不多的、读过标识的一个个记着：大小、时间和标识说的是同一个文件，拆开来比的话，两个互相换过内容、有一个没有读到标识的都看不出来。没有读过标识的可能很多，合起来记成一小段。
/// 合起来记的没有名字，一个个记的名字只留散列：改了名、挪了位置的还是它们，只在说不清是不是它的时候才看，见 <see cref="StampMatch"/>。
/// </summary>
/// <param name="Files">一个个记着的。合起来记的没有。</param>
/// <param name="Digest">合起来记的：一共几个，各自类别、大小、修改时间的散列，和每一类一共多大。一个个记着的为空。</param>
internal sealed record OtherFiles(IReadOnlyList<OtherFile> Files, string? Digest)
{
    /// <summary>标识要一个个去读，网络盘上慢。识别的时候比这还多的只看大小和修改时间：一张专辑多半不到这么多，一本漫画有几百页，整个库扫描一遍就太久了。</summary>
    public const int Few = 50;

    /// <summary>同上，用户核对的时候。游戏里零碎的文件可能有几万个。</summary>
    public const int Many = 1000;

    /// <summary>没有读过标识的多了就合起来记。正文就是它们的（见 <see cref="SeenFile.HasBodyBeside(string)"/>）要一个个看，再多才合起来：一本漫画可能有上千页。合起来的只看得出一点没有变，变了的说不清变了多少。</summary>
    public const int Most = 5000;

    /// <returns>没有剩下的为空。</returns>
    public static OtherFiles? Of(IEnumerable<MainFile> rest) => Of(rest.Select(OtherFile.Named));

    // 列出来的先后不一定每次都一样，所以排好了再记
    private static OtherFiles? Of(IEnumerable<OtherFile> rest) => rest.OrderBy(file => file.ToString(), StringComparer.Ordinal).ToArray() is { Length: > 0 } files ? new(files, null) : null;

    /// <summary>一共几个。</summary>
    public int Count => Digest == null ? Files.Count : int.Parse(Digest.Split('.')[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture);

    /// <summary>有哪几类，每一类一共多大。</summary>
    public Dictionary<TopCategory, long> Sizes => _sizes.Value;

    private readonly Lazy<Dictionary<TopCategory, long>> _sizes = new(() => Digest == null ? Files.GroupBy(file => file.Kind).ToDictionary(same => same.Key, same => same.Sum(file => file.Stamp.Size))
        : Digest.Split('.').Skip(2).ToDictionary(kind => OtherFile.Kinds[kind[0]], kind => long.Parse(kind.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture)));

    /// <summary>见 <see cref="Digest"/>。标识和名字不算在里面。</summary>
    /// <returns>一个都没有时为空。</returns>
    public static string? Summarize(IEnumerable<OtherFile> files)
    {
        var all = files.Select(file => (file.Kind, file.Stamp.Size, Text: (file with { Identity = null, Name = null }).ToString())).OrderBy(file => file.Text, StringComparer.Ordinal).ToArray();
        return all.Length == 0 ? null : string.Join('.', [$"{all.Length:x}", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', all.Select(file => file.Text)))), 0, 8),
            .. all.GroupBy(file => file.Kind).Select(same => $"{$"{same.Key}"[0]}{same.Sum(file => file.Size):x}")]);
    }

    /// <summary>合起来记的整个当作一个文件来比：大小是一共多大，修改时间用散列代替，有一点不一样就对不上。</summary>
    public static FileStamp ToStamp(string digest) => new(new OtherFiles([], digest).Sizes.Values.Sum(), new DateTime((long)(ulong.Parse(digest.Split('.')[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture) % (ulong)DateTime.MaxValue.Ticks), DateTimeKind.Utc));

    /// <summary>两次看到的说得上是同样那些，叫什么名字不管。有一次没有读标识的，两边都只看大小和修改时间。</summary>
    public static bool AreSame(OtherFiles? one, OtherFiles? other) => Describe(one) == Describe(other) ||
        one != null && other != null && (HasNoIdentity(one) || HasNoIdentity(other)) && (one.Digest ?? Summarize(one.Files)) == (other.Digest ?? Summarize(other.Files));

    private static string? Describe(OtherFiles? one) => one?.Digest ?? (one == null ? null : string.Join(',', one.Files.Select(file => (file with { Name = null }).ToString()).Order(StringComparer.Ordinal)));

    private static bool HasNoIdentity(OtherFiles one) => one.Files.All(file => file.Identity == null);

    /// <summary>标识全都换过了，留着也对不上，或者不用再逐个比了，只留下大小和修改时间。</summary>
    public OtherFiles ForgetIdentities() => Digest != null ? this : Of(Files.Select(file => file with { Identity = null }))!;

    /// <summary>合起来记成一小段。</summary>
    public OtherFiles Shorten() => Digest != null ? this : new([], Summarize(Files));

    public static OtherFiles? Parse(string? text) => text?.Split('.') switch
    {
        [var count, var hash, .. var kinds] when int.TryParse(count, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _) && ulong.TryParse(hash, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _) &&
            kinds.All(kind => kind.Length > 1 && OtherFile.Kinds.ContainsKey(kind[0]) && long.TryParse(kind.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _)) => new([], text),
        [_] when text.Split(',').Select(OtherFile.Parse).ToArray() is var files && files.All(file => file != null) => new([.. files.Select(file => file!.Value)], null),
        _ => null
    };

    /// <summary>保存的样子，和 <see cref="Parse"/> 对应。</summary>
    public override string ToString() => Digest ?? string.Join(',', Files);

    /// <summary>最大的几个，用逗号隔开，标识在 @ 后面。</summary>
    public static string Write(IEnumerable<(FileStamp Stamp, string? Identity)> files) => string.Join(',', files.Select(file => file.Identity == null ? $"{file.Stamp}" : $"{file.Stamp}@{file.Identity}"));

    /// <summary>和 <see cref="Write"/> 对应。</summary>
    /// <returns>有一个读不出来的为空。</returns>
    public static (FileStamp Stamp, string? Identity)[]? Read(string text) =>
        text.Split(',').Select(file => file.Split('@', 2)).Select(file => (Stamp: FileStamp.Parse(file[0]), Identity: file.ElementAtOrDefault(1))).ToArray() is var files && files.All(file => file.Stamp != null)
            ? [.. files.Select(file => (file.Stamp!.Value, file.Identity))] : null;

    /// <summary>最大的几个，连同各是哪一类、叫什么名字。</summary>
    /// <param name="kind">没有写是哪一类的，来源就是单个文件的就没有写。</param>
    public static OtherFile[]? ReadAll(string text, TopCategory kind) => text.Length > 0 && !char.IsUpper(text[0]) ? Read(text)?.Select(file => new OtherFile(file.Stamp, file.Identity, kind)).ToArray()
        : text.Split(',').Select(OtherFile.Parse).ToArray() is var files && files.All(file => file != null) ? [.. files.Select(file => file!.Value)] : null; // 大小写成小写的十六进制，类别是大写的
}

/// <summary>里面的一个文件。</summary>
/// <param name="Kind">是哪一类。不同类的，大小和时间碰巧一样也不是它。</param>
/// <param name="Name">见 <see cref="StampMatch.HashName"/>。没有记过的为空。</param>
internal readonly record struct OtherFile(FileStamp Stamp, string? Identity, TopCategory Kind, string? Name = null)
{
    /// <summary>不用看名字的，不去算它的散列，里面可能有几千个。</summary>
    public static OtherFile Of(MainFile file) => new(file.Stamp, file.Identity, SourceContent.GetKind(file.Path));

    public static OtherFile Named(MainFile file) => Of(file) with { Name = StampMatch.HashName(file.Path) };

    /// <summary>同一类，大小和时间没有变。</summary>
    public bool IsAlike(OtherFile now) => Stamp.Matches(now.Stamp) && Kind == now.Kind;

    public static OtherFile? Parse(string text) => text.Length > 1 && Kinds.TryGetValue(text[0], out var kind) && text[1..].Split('@', 2) is [var file, .. var identity] && file.Split('~', 2) is [var stamp, .. var name] && FileStamp.Parse(stamp) is { } read
        ? new(read, identity.FirstOrDefault(), kind, name.FirstOrDefault()) : null;

    /// <summary>保存的时候类别只留第一个字母。</summary>
    internal static readonly Dictionary<char, TopCategory> Kinds = Enum.GetValues<TopCategory>().ToDictionary(kind => $"{kind}"[0]);

    /// <summary>保存的样子，和 <see cref="Parse"/> 对应：类别只留第一个字母，~ 后面是名字，@ 后面是标识。</summary>
    public override string ToString() => $"{$"{Kind}"[0]}{Stamp}{(Name == null ? "" : "~" + Name)}{(Identity == null ? "" : "@" + Identity)}";
}
