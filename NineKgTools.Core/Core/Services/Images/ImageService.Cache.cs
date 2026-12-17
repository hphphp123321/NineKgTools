using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using NineKgTools.Core.Models.Media;
using Serilog;

namespace NineKgTools.Core.Services.Images;

public partial class ImageService
{
    /// <summary>后台重扫只读取当前封面和附图，不请求站点，也不重新提交作品。</summary>
    public async Task RestoreLocalImagesAsync(int mediaId, CancellationToken ct = default)
    {
        try
        {
            // 正常重扫只检查路径和文件长度，避免为整个媒体库加载 BLOB 或计算哈希。
            var images = dbContext.Images.AsNoTracking().Where(i =>
                EF.Property<int?>(i, "MediaId") == mediaId ||
                dbContext.Medias.Any(m => m.Id == mediaId && m.Poster != null && m.Poster.Id == i.Id));
            var files = await images.Select(i => new { i.Id, i.File }).ToListAsync(ct);
            foreach (var item in files)
            {
                ct.ThrowIfCancellationRequested();
                if (item.File is { Exists: true, Length: > 0 }) continue;
                var image = await images.SingleOrDefaultAsync(i => i.Id == item.Id, ct);
                if (image != null) await EnsureCachedAsync(image, false, ct);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Log.Warning(ex, "读取媒体 {MediaId} 的本地图片失败，保留原记录", mediaId);
        }
    }

    public Task EnsureMediaImagesAsync(MediaBase media, CancellationToken ct = default) =>
        EnsureImagesAsync(media.Poster, media.Pictures, true, ct);

    // 旧调用方传入的标题不再用作缓存目录。已存在的旧文件仍按数据库中的路径读取。
    public Task EnsureImageCacheFileAsync(Image image, string parentDirName) =>
        EnsureCachedAsync(image, true, CancellationToken.None);

    private async Task EnsureImagesAsync(Image? poster, List<Image> pictures, bool allowNetwork, CancellationToken ct)
    {
        if (poster != null) await EnsureCachedAsync(poster, allowNetwork, ct);
        foreach (var image in pictures)
            if (image.Id != poster?.Id) await EnsureCachedAsync(image, allowNetwork, ct);
    }

    private async Task EnsureCachedAsync(Image image, bool allowNetwork, CancellationToken ct)
    {
        try
        {
            await using var stream = await OpenOrRebuildAsync(image, allowNetwork, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Log.Warning(ex, "图片 {ImageId} 暂时无法恢复，保留原资料", image.Id);
        }
    }

    private async Task<Stream?> OpenOrRebuildAsync(Image image, bool allowNetwork, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (image.File != null && await OpenValidFileAsync(image, ct) is { } cached) return cached;

        var bytes = image.Content;
        if (bytes is not { Length: > 0 } && allowNetwork && image.Url != null)
            bytes = await http.GetBytes(image.Url.ToString(), cancellationToken: ct);
        if (bytes is not { Length: > 0 }) return null;

        var copy = image.Copy();
        copy.Hash = Convert.ToBase64String(SHA256.HashData(bytes));
        if (!string.IsNullOrEmpty(image.Hash) && copy.Hash != image.Hash)
        {
            Log.Warning("图片 {ImageId} 的来源内容已变化，未替换缓存", image.Id);
            return null;
        }

        try
        {
            FillDimensions(copy, bytes);
            var file = await WriteCacheAsync(image, bytes, ct);
            // 只更新这张图片，不能通过 SaveChanges 带出同一上下文中未提交的编辑或上一张失败的更新。
            var updated = await dbContext.Images
                .Where(i => i.Id == image.Id && i.Name == image.Name && i.Hash == image.Hash && i.File == image.File)
                .ExecuteUpdateAsync(set => set
                    .SetProperty(i => i.File, file)
                    .SetProperty(i => i.Hash, copy.Hash)
                    .SetProperty(i => i.Width, copy.Width)
                    .SetProperty(i => i.Height, copy.Height), ct);
            if (updated == 1)
            {
                image.File = file;
                image.Hash = copy.Hash;
                image.Width = copy.Width;
                image.Height = copy.Height;
                var entry = dbContext.Entry(image);
                if (entry.State != EntityState.Detached)
                {
                    entry.Property(i => i.File).OriginalValue = file;
                    entry.Property(i => i.Hash).OriginalValue = copy.Hash;
                    entry.Property(i => i.Width).OriginalValue = copy.Width;
                    entry.Property(i => i.Height).OriginalValue = copy.Height;
                }
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // 原始内容仍能用于本次显示。下次读取或重扫会再次尝试修复引用。
            Log.Warning(ex, "图片 {ImageId} 的缓存写入失败，将在下次读取时重试", image.Id);
        }
        return new MemoryStream(bytes, writable: false);
    }

    private static async Task<Stream?> OpenValidFileAsync(Image image, CancellationToken ct)
    {
        FileStream? stream = null;
        try
        {
            stream = new FileStream(image.File!.FullName, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length == 0 || image.Content is { Length: > 0 } data && stream.Length != data.Length)
                return null;
            if (!string.IsNullOrEmpty(image.Hash))
            {
                var hash = await SHA256.HashDataAsync(stream, ct);
                if (Convert.ToBase64String(hash) != image.Hash) return null;
                stream.Position = 0;
            }
            var verified = stream;
            stream = null;
            return verified;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            if (stream != null) await stream.DisposeAsync();
        }
    }

    private async Task<FileInfo> WriteCacheAsync(Image image, byte[] bytes, CancellationToken ct)
    {
        if (image.Id <= 0 || string.IsNullOrWhiteSpace(image.Name) || image.Name is "." or ".." ||
            image.Name != Path.GetFileName(image.Name) || image.Name.Contains('\\'))
            throw new InvalidDataException("图片编号或缓存文件名无效。");

        // 图片名有唯一索引。按 ID 分目录，改名或移动媒体后仍能找到同一个缓存位置。
        var directory = Path.Combine(config.Cache.Path, ImgCacheName, $"img-{image.Id % 256:x2}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, image.Name);
        var temp = Path.Combine(directory, $"{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllBytesAsync(temp, bytes, ct);
            ct.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite: true);
            return new FileInfo(path);
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
