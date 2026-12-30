using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using NineKgTools.Core.Models.Media.Source;

namespace NineKgTools.Core.Services.Files;

/// <summary>
/// 代表作品的文件每种扩展名只挑最大的几个，见 <see cref="SourceContent.MainFiles"/>。剩下的（<see cref="SourceContent.Rest"/>）可能很多，不一个个记，合起来记成一小段：
/// 用户核对过的那一份、看出换过一次之后放回来的那一份，它们也要一个都没有变才算。名字不在里面，改了名、挪了位置的还是它们。
/// </summary>
/// <param name="Count">一共几个。</param>
/// <param name="Stamps">各自的大小和修改时间。</param>
/// <param name="Keys">各自的标识，见 <see cref="FileIdentity.GetKey"/>。没有读过的，还有读不到的为空，下面两样也是。</param>
/// <param name="Numbers">只有文件编号，见 <see cref="FileIdentity.GetHalves"/>。</param>
/// <param name="Births">只有创建时间。编号就说得清是哪一个的不用它，为空：Windows 上换上来的会沿用原来那个名字的创建时间。</param>
internal sealed record OtherFiles(int Count, string Stamps, string Keys, string Numbers, string Births)
{
    /// <summary>标识要一个个去读，网络盘上慢。识别的时候比这还多的只看大小和修改时间：一张专辑多半不到这么多，一本漫画有几百页，整个库扫描一遍就太久了。</summary>
    public const int Few = 50;

    /// <summary>同上，用户核对的时候。游戏里零碎的文件可能有几万个。</summary>
    public const int Many = 1000;

    /// <returns>没有剩下的为空。</returns>
    public static OtherFiles? Of(IEnumerable<MainFile> rest)
    {
        if (rest.ToArray() is not { Length: > 0 } files) return null;
        string[] keys = [.. files.Select(file => FileIdentity.GetKey(file.Identity)).OfType<string>()], halves = [.. files.SelectMany(file => FileIdentity.GetHalves(file.Identity))];
        var (hasAll, isSureByNumber) = (keys.Length == files.Length, files.Any(file => file.Identity?.StartsWith("win:") == true && FileIdentity.IsProof(file.Identity)));
        return new(files.Length, Hash(files.Select(file => $"{file.Stamp}")), hasAll ? Hash(keys) : "", hasAll ? Hash(halves.Where(half => half.Contains('#'))) : "",
            hasAll && !isSureByNumber ? Hash(halves.Where(half => half.Contains('@'))) : "");
    }

    // 列出来的先后不一定每次都一样
    private static string Hash(IEnumerable<string> parts) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', parts.Order(StringComparer.Ordinal)))), 0, 8);

    /// <summary>一个都没有变。</summary>
    /// <param name="isFirm">标识自己不会变，不一样的就是另一个。会变的，编号和创建时间有一样都没有变就行：Samba 上播放过一次、网络盘重新挂载过。</param>
    public static bool AreSame(OtherFiles? then, OtherFiles? now, bool isFirm) => then == null || now == null ? then == now
        : (then.Count, then.Stamps) == (now.Count, now.Stamps) && (then.Keys.Length == 0 || now.Keys.Length > 0 &&
            (then.Keys == now.Keys || !isFirm && (then.Numbers == now.Numbers || then.Births.Length > 0 && then.Births == now.Births)));

    /// <summary>标识全都换过了，留着也对不上，只留下大小和修改时间。</summary>
    public OtherFiles ForgetIdentities() => this with { Keys = "", Numbers = "", Births = "" };

    public static OtherFiles? Parse(string? text) => text?.Split('.') is [var count, var stamps, var keys, var numbers, var births] &&
        int.TryParse(count, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var parsed) ? new(parsed, stamps, keys, numbers, births) : null;

    /// <summary>保存的样子，和 <see cref="Parse"/> 对应。</summary>
    public override string ToString() => $"{Count:x}.{Stamps}.{Keys}.{Numbers}.{Births}";
}
