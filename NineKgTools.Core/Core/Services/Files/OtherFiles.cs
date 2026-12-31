using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Media.Source;

namespace NineKgTools.Core.Services.Files;

/// <summary>
/// 代表作品的文件每种扩展名只挑最大的几个，见 <see cref="SourceContent.MainFiles"/>，剩下的（<see cref="SourceContent.Rest"/>）记在这里：用户核对过的那一份、看出换过一次之后放回来的那一份，它们也要一个都没有变才算。
/// 不多的、读过标识的一个个记着：大小、时间和标识说的是同一个文件，拆开来比的话，两个互相换过内容、有一个没有读到标识的都看不出来。没有读过标识的可能很多，合起来记成一小段。
/// 名字不在里面，改了名、挪了位置的还是它们。
/// </summary>
/// <param name="Files">一个个记着的。合起来记的没有。</param>
/// <param name="Digest">合起来记的：一共几个，和各自大小、修改时间的散列。一个个记着的为空。</param>
internal sealed record OtherFiles(IReadOnlyList<OtherFile> Files, string? Digest)
{
    /// <summary>标识要一个个去读，网络盘上慢。识别的时候比这还多的只看大小和修改时间：一张专辑多半不到这么多，一本漫画有几百页，整个库扫描一遍就太久了。</summary>
    public const int Few = 50;

    /// <summary>同上，用户核对的时候。游戏里零碎的文件可能有几万个。</summary>
    public const int Many = 1000;

    /// <returns>没有剩下的为空。</returns>
    public static OtherFiles? Of(IEnumerable<MainFile> rest) => Of(rest.Select(file => new OtherFile(file.Stamp, file.Identity, SourceContent.GetKind(file.Path))));

    // 列出来的先后不一定每次都一样，所以排好了再记
    private static OtherFiles? Of(IEnumerable<OtherFile> rest) => rest.OrderBy(file => file.ToString(), StringComparer.Ordinal).ToArray() is { Length: > 0 } files ? new(files, null) : null;

    /// <summary>一共几个。</summary>
    public int Count => Digest == null ? Files.Count : int.Parse(Digest.Split('.')[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture);

    /// <summary>见 <see cref="Digest"/>。</summary>
    /// <returns>一个都没有时为空。</returns>
    public static string? Summarize(IEnumerable<FileStamp> stamps) => stamps.Select(stamp => stamp.ToString()).Order(StringComparer.Ordinal).ToArray() is not { Length: > 0 } all ? null
        : $"{all.Length:x}.{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', all))), 0, 8)}";

    /// <summary>两次看到的说得上是同样那些。有一次没有读标识的，两边都只看大小和修改时间。</summary>
    public static bool AreSame(OtherFiles? one, OtherFiles? other) => one?.ToString() == other?.ToString() ||
        one != null && other != null && (HasNoIdentity(one) || HasNoIdentity(other)) && (one.Digest ?? Summarize(one.Files.Select(file => file.Stamp))) == (other.Digest ?? Summarize(other.Files.Select(file => file.Stamp)));

    private static bool HasNoIdentity(OtherFiles one) => one.Files.All(file => file.Identity == null);

    /// <summary>标识全都换过了，留着也对不上，或者不用再逐个比了，只留下大小和修改时间。</summary>
    public OtherFiles ForgetIdentities() => Digest != null ? this : Of(Files.Select(file => file with { Identity = null }))!;

    /// <summary>合起来记成一小段。</summary>
    public OtherFiles Shorten() => Digest != null ? this : new([], Summarize(Files.Select(file => file.Stamp)));

    public static OtherFiles? Parse(string? text) => text?.Split('.') switch
    {
        [var count, { Length: > 0 }] when int.TryParse(count, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _) => new([], text),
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
}

/// <summary>剩下的里面的一个。</summary>
/// <param name="Kind">是哪一类。没有了的和换上来的是不是同一类，见 <see cref="SeenFile.HasBodyBeside(string)"/>。</param>
internal readonly record struct OtherFile(FileStamp Stamp, string? Identity, TopCategory Kind)
{
    public static OtherFile? Parse(string text) => text.Length > 1 && OtherFiles.Read(text[1..]) is [var (stamp, identity)] && Enum.GetValues<TopCategory>().Where(kind => $"{kind}"[0] == text[0]).ToArray() is [var kind] ? new(stamp, identity, kind) : null;

    /// <summary>保存的样子，类别只留第一个字母，和 <see cref="Parse"/> 对应。</summary>
    public override string ToString() => $"{$"{Kind}"[0]}{OtherFiles.Write([(Stamp, Identity)])}";
}
