using System.Security.Cryptography;

namespace NineKgTools.Core.Services.Images;

/// <summary>仅管理 Images/sha256 下由内容摘要命名的副本和写入过程中的临时文件。</summary>
internal static class ImageCacheFiles
{
    private static bool IsLink(FileSystemInfo entry) =>
        entry.LinkTarget != null || entry.Exists && entry.Attributes.HasFlag(FileAttributes.ReparsePoint);

    private static DirectoryInfo? ManagedDirectory(string root, bool create)
    {
        if (string.IsNullOrWhiteSpace(root)) return null;
        var dir = new DirectoryInfo(root);
        foreach (var part in new[] { "Images", "sha256" })
        {
            if (IsLink(dir)) return null;
            dir = new DirectoryInfo(Path.Combine(dir.FullName, part));
        }
        if (IsLink(dir)) return null;
        return create || dir.Exists ? dir : null;
    }

    private static FileInfo? Locate(string root, string? hash, bool create)
    {
        if (string.IsNullOrEmpty(hash)) return null;
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        if (!Convert.TryFromBase64String(hash, digest, out var count) || count != digest.Length) return null;
        var hex = Convert.ToHexStringLower(digest);
        var baseDir = ManagedDirectory(root, create);
        if (baseDir == null) return null;
        var directory = new DirectoryInfo(Path.Combine(baseDir.FullName, hex[..2]));
        if (IsLink(directory)) return null;
        if (create) directory.Create();
        var file = new FileInfo(Path.Combine(directory.FullName, hex + ".img"));
        return !IsLink(file) && (create || file.Exists) ? file : null;
    }

    public static FileInfo? Find(string root, string? hash) => Locate(root, hash, false);

    public static FileInfo Destination(string root, string hash) =>
        Locate(root, hash, true) ?? throw new IOException("图片缓存路径不可用或包含链接。");

    internal sealed class PendingWrite(FileInfo file, string temp) : IDisposable
    {
        public void Publish()
        {
            File.Move(temp, file.FullName, overwrite: true);
            file.Refresh();
        }

        public void Dispose() => File.Delete(temp);
    }

    public static async Task<PendingWrite> StageAsync(FileInfo file, byte[] bytes, CancellationToken ct)
    {
        var temp = Path.Combine(file.DirectoryName!, $"ninekg-{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllBytesAsync(temp, bytes, ct);
            return new PendingWrite(file, temp);
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
    }

    public static IEnumerable<(FileInfo File, string? Hash)> Enumerate(string root)
    {
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint };
        var baseDir = ManagedDirectory(root, false);
        if (baseDir == null) yield break;
        foreach (var directory in baseDir.EnumerateDirectories("*", options))
        {
            var prefix = directory.Name;
            if (prefix.Length != 2 || !prefix.All(char.IsAsciiHexDigitLower) || IsLink(directory)) continue;
            foreach (var file in directory.EnumerateFiles("*", options))
            {
                if (IsLink(file)) continue;
                var name = Path.GetFileNameWithoutExtension(file.Name);
                if (file.Extension == ".img" && name.Length == 64 && name.StartsWith(prefix, StringComparison.Ordinal)
                    && name.All(char.IsAsciiHexDigitLower))
                    yield return (file, Convert.ToBase64String(Convert.FromHexString(name)));
                else if (file.Extension == ".tmp" && name.StartsWith("ninekg-", StringComparison.Ordinal)
                         && Guid.TryParseExact(name.AsSpan(7), "N", out _))
                    yield return (file, null);
            }
        }
    }
}
