using System.Security.Cryptography;

namespace NineKgTools.Core.Services.Files;

/// <summary>
/// 文件内容的样本：从头到尾均匀地取十六段，每段 4 KB，算成一小段文字。两个文件大小和修改时间都一样时，靠它分清是不是同一份内容。
/// 只给作品的入口取。入口可能是好几 GB 的视频，所以不读全部。
/// </summary>
internal static class ContentPrint
{
    private const int Parts = 16, PartSize = 4096;

    /// <summary>要访问磁盘，通过 <see cref="StorageProbe"/> 调用。</summary>
    /// <returns>读不到时为空。</returns>
    public static string? Read(string path) => ReadParts(path, length: null, Parts) is { } sample ? Convert.ToHexString(SHA256.HashData(sample), 0, 8) : null;

    /// <summary>
    /// 只在开头 <paramref name="length"/> 这么长里取四段，各算各的。用户点了识别的时候取，写进库里之前靠它认出还是那一个：只拷了一半的，之后写长了也认得出来。
    /// 往网络盘上拷的时候常常先占好全部的地方，再一段一段写进去，还没有写到的地方读出来都是 0，所以全是 0 的一段不记。
    /// 挂载的云盘上取一段就要好几百毫秒，所以比入口的少。
    /// </summary>
    /// <returns>读不到、没有这么长时为空，哪一段都没有写到的是空的文字。比较见 <see cref="IsSame"/>。</returns>
    public static string? ReadBrief(string path, long length) => ReadParts(path, length, 4) is not { } sample ? null
        : string.Join('-', sample.Chunk(PartSize).Select(part => part.AsSpan().ContainsAnyExcept((byte)0) ? Convert.ToHexString(SHA256.HashData(part), 0, 6) : "")) is var parts && parts.Trim('-').Length > 0 ? parts : "";

    /// <summary>两次用 <see cref="ReadBrief"/> 取的样本，说的是不是同一份内容。只比两次都写到了的那几段。</summary>
    /// <returns>有一次没有取、没能取到的，没有一段可以比的，说不清，为空。</returns>
    public static bool? IsSame(string? one, string? other)
    {
        if (one is null or "" || other is null or "") return null;
        var (mine, its) = (one.Split('-'), other.Split('-'));
        var both = mine.Zip(its).Where(part => part is { First.Length: > 0, Second.Length: > 0 }).ToArray();
        return mine.Length != its.Length ? false : both.Length == 0 ? null : Array.TrueForAll(both, part => part.First == part.Second);
    }

    /// <summary>
    /// 同上，大小和时间也都没有变的时候用。改标签的软件可以保留修改时间，标签在开头和结尾，所以中间的两段都没有变就还是它，换成另一首的话一定不一样。
    /// 中间两段自己就一模一样的说明不了什么，扫描的图片里可能都是空白，这时每一段都要一样。
    /// </summary>
    public static bool? IsStill(string? then, string? now) => IsSame(then, now) is not false and var isSame ? isSame
        : then!.Split('-') is [_, { Length: > 0 } one, { Length: > 0 } other, _] && one != other && now!.Split('-') is [_, var its, var another, _] && (one, other) == (its, another);

    /// <summary>同上，两次写到了的也是那几段：那时还是 0、现在有了内容的，是之后才写进去的。</summary>
    public static bool IsUntouched(string then, string now) => then.Split('-').Select(part => part.Length > 0).SequenceEqual(now.Split('-').Select(part => part.Length > 0)) && IsStill(then, now) != false;

    private static byte[]? ReadParts(string path, long? length, int parts)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
            var size = length ?? file.Length;
            var sample = new byte[Math.Min(size, parts * PartSize)];
            if (size <= sample.Length) file.ReadExactly(sample);
            else
                for (var i = 0; i < parts; i++)
                {
                    file.Position = (size - PartSize) / (parts - 1) * i;
                    file.ReadExactly(sample, i * PartSize, PartSize);
                }
            return sample;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { return null; }
    }
}
