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
    public static string? Read(string path) => Read(path, length: null, Parts);

    /// <summary>
    /// 只在开头 <paramref name="length"/> 这么长里取四段。用户点了识别的时候取，写进库里之前靠它认出还是那一个：只拷了一半的，之后写长了也认得出来。
    /// 挂载的云盘上取一段就要好几百毫秒，所以比入口的少。
    /// </summary>
    /// <returns>读不到、没有这么长时为空。</returns>
    public static string? ReadBrief(string path, long length) => Read(path, length, 4);

    private static string? Read(string path, long? length, int parts)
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
            return Convert.ToHexString(SHA256.HashData(sample), 0, 8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { return null; }
    }
}
