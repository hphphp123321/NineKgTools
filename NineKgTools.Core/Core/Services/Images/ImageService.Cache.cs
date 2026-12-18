using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using NineKgTools.Core.Models.Media;
using Serilog;

namespace NineKgTools.Core.Services.Images;

public sealed partial class ImageService
{
    /// <summary>后台重扫只读取当前封面和附图，不请求站点，也不重新提交作品。</summary>
    public Task RestoreLocalImagesAsync(int mediaId, CancellationToken ct = default) =>
        RestoreImagesAsync(mediaId, allowNetwork: false, ct);

    /// <summary>
    /// 补回媒体缺失的图片缓存文件。<paramref name="allowNetwork"/> 为 true 时（用户要求忽略缓存重新扫描），
    /// 本地找不回的图片还会按图片记录里的原地址重新下载。作品资料本身不变。
    /// </summary>
    public async Task RestoreImagesAsync(int mediaId, bool allowNetwork, CancellationToken ct = default)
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
                if (image != null) await EnsureCachedAsync(image, allowNetwork, ct);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Log.Warning(ex, "读取媒体 {MediaId} 的本地图片失败，保留原记录", mediaId);
        }
    }

    internal async Task EnsureMediaImagesAsync(MediaBase media, CancellationToken ct)
    {
        if (media.Poster != null) await EnsureCachedAsync(media.Poster, true, ct);
        foreach (var image in media.Pictures)
            if (image.Id != media.Poster?.Id) await EnsureCachedAsync(image, true, ct);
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
        var hash = image.Hash;
        if (string.IsNullOrEmpty(hash) && image.Content is { Length: > 0 } source)
            hash = Image.CalculateHash(source);
        if (image.File != null && await OpenValidFileAsync(image.File, hash, ct) is { } cached) return cached;

        var bytes = image.Content;
        // 文件引用更新失败或另一条记录已有相同内容时，可离线找回缓存。
        if (bytes is not { Length: > 0 } && ImageCacheFiles.Find(config.Cache.Path, hash) is { } found)
        {
            await using var stream = await OpenValidFileAsync(found, hash, ct);
            if (stream != null)
            {
                using var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer, ct);
                bytes = buffer.ToArray();
            }
        }
        if (bytes is not { Length: > 0 } && allowNetwork && image.Url != null)
            bytes = await http.GetBytes(image.Url.ToString(), cancellationToken: ct);
        if (bytes is not { Length: > 0 }) return null;

        var copy = image.Copy();
        copy.Hash = Image.CalculateHash(bytes);
        if (!string.IsNullOrEmpty(image.Hash) && copy.Hash != image.Hash)
        {
            Log.Warning("图片 {ImageId} 的来源内容已变化，未替换缓存", image.Id);
            return null;
        }

        try
        {
            FillDimensions(copy, bytes);
            var file = ImageCacheFiles.Destination(config.Cache.Path, copy.Hash);
            await using var existing = await OpenValidFileAsync(file, copy.Hash, ct);
            // 在获取 SQLite 写锁前准备好副本。只在发布文件和更新引用时与清理任务互斥。
            using var pending = existing == null ? await ImageCacheFiles.StageAsync(file, bytes, ct) : null;
            await using var publication = await dbContext.Database.BeginTransactionAsync(ct);
            if (pending != null) pending.Publish();
            else if (!File.Exists(file.FullName)) throw new IOException("图片缓存已被回收。");
            // 只更新这张图片，不能通过 SaveChanges 带出同一上下文中未提交的编辑或上一张失败的更新。
            var updated = await dbContext.Images
                .Where(i => i.Id == image.Id && i.Name == image.Name && i.Hash == image.Hash && i.File == image.File)
                .ExecuteUpdateAsync(set => set
                    .SetProperty(i => i.File, file)
                    .SetProperty(i => i.Hash, copy.Hash)
                    .SetProperty(i => i.Width, copy.Width)
                    .SetProperty(i => i.Height, copy.Height), ct);
            await publication.CommitAsync(ct);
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

    private static async Task<Stream?> OpenValidFileAsync(FileInfo file, string? expectedHash, CancellationToken ct)
    {
        FileStream? stream = null;
        try
        {
            stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length == 0)
                return null;
            if (!string.IsNullOrEmpty(expectedHash))
            {
                var hash = await SHA256.HashDataAsync(stream, ct);
                if (Convert.ToBase64String(hash) != expectedHash) return null;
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
}
