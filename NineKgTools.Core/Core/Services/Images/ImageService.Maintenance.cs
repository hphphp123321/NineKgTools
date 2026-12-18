using Microsoft.EntityFrameworkCore;
using NineKgTools.Core.Models.Media;
using Serilog;

namespace NineKgTools.Core.Services.Images;

internal readonly record struct ImageCleanupResult(int Records, int Files, long Bytes);

public sealed partial class ImageService
{
    // 临时文件是写入中断留下的残片，正常写入只存在几秒。它和缓存保留天数无关，超过一天即可回收。
    private static readonly TimeSpan TempFileLifetime = TimeSpan.FromDays(1);

    internal async Task<ImageCleanupResult> CleanAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (dbContext.Database.CurrentTransaction != null)
            throw new InvalidOperationException("图片清理必须在独立的数据库操作中执行。");

        // 在同一条 SQL 中检查全部引用并删除。语句提交失败时，绝不动磁盘。
        var records = await dbContext.Images.Where(i => EF.Property<int?>(i, "MediaId") == null
            && !dbContext.Medias.Any(m => EF.Property<int?>(m, "PosterId") == i.Id)
            && !dbContext.Circles.Any(c => EF.Property<int?>(c, "AvatarId") == i.Id)
            && !dbContext.Creators.Any(c => EF.Property<int?>(c, "AvatarId") == i.Id))
            .ExecuteDeleteAsync(ct);
        await RepairMetadataAsync(ct);

        var options = config.Tasks.CacheCleanup;
        var cutoff = options.MaxAgeDays > 0 ? DateTime.UtcNow.AddDays(-options.MaxAgeDays) : DateTime.MinValue;
        var tempCutoff = DateTime.UtcNow - TempFileLifetime;
        var refs = await dbContext.Images.AsNoTracking().Select(i => new { i.Hash, i.File }).ToListAsync(ct);
        var hashes = refs.Select(r => r.Hash).OfType<string>().ToHashSet();
        var paths = refs.Select(r => r.File?.FullName).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        int files = 0;
        long bytes = 0;
        foreach (var (file, hash) in ImageCacheFiles.Enumerate(config.Cache.Path))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (hash == null)
                {
                    if (!options.CleanupTempFiles || file.LastWriteTimeUtc >= tempCutoff || paths.Contains(file.FullName))
                        continue;
                }
                else
                {
                    var expired = options.CleanupImageCache && file.LastAccessTimeUtc < cutoff;
                    if (!expired && (hashes.Contains(hash) || paths.Contains(file.FullName))) continue;
                    await using var verified = await OpenValidFileAsync(file, hash, ct);
                    if (verified == null) continue;
                }
                var length = file.Length;
                if (!await TryDeleteAsync(file, hash, cutoff, ct)) continue;
                files++;
                bytes += length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warning(ex, "图片缓存文件 {Name} 暂时不可读写，留待下次清理", file.Name);
            }
        }
        return new ImageCleanupResult(records, files, bytes);
    }

    private async Task<bool> TryDeleteAsync(FileInfo file, string? hash, DateTime cutoff, CancellationToken ct)
    {
        // SQLite 写事务阻止其他连接在最后复核与删除之间提交新引用。
        await using var transaction = await dbContext.Database.BeginTransactionAsync(ct);
        var references = dbContext.Images.Where(i => i.File == file || hash != null && i.Hash == hash);
        if (await references.AnyAsync(ct))
        {
            // 远端地址、另一份文件或未验证的 BLOB 均不足以保证过期副本能够离线重建。
            if (hash == null || !config.Tasks.CacheCleanup.CleanupImageCache || file.LastAccessTimeUtc >= cutoff)
                return false;
            await foreach (var data in references.Select(i => i.Content).AsAsyncEnumerable().WithCancellation(ct))
                if (data is not { Length: > 0 } || Image.CalculateHash(data) != hash) return false;
        }
        ct.ThrowIfCancellationRequested();
        file.Delete();
        await transaction.CommitAsync(ct);
        return true;
    }

    private async Task RepairMetadataAsync(CancellationToken ct)
    {
        int lastId = 0;
        while (true)
        {
            var batch = await dbContext.Images.AsNoTracking()
                .Where(i => i.Id > lastId && (i.File != null || i.Content != null)
                    && (i.Hash == null || i.Hash == "" || i.Width <= 0 || i.Height <= 0))
                .OrderBy(i => i.Id).Take(16).ToListAsync(ct);
            if (batch.Count == 0) return;
            foreach (var image in batch)
            {
                ct.ThrowIfCancellationRequested();
                lastId = image.Id;
                try
                {
                    var data = image.Content;
                    if (data is not { Length: > 0 } && image.File != null)
                        data = await File.ReadAllBytesAsync(image.File.FullName, ct);
                    if (data is not { Length: > 0 }) continue;
                    var hash = Image.CalculateHash(data);
                    if (!string.IsNullOrEmpty(image.Hash) && hash != image.Hash) continue;
                    var copy = image.Copy();
                    FillDimensions(copy, data);
                    if (hash == image.Hash && copy.Width == image.Width && copy.Height == image.Height) continue;
                    await dbContext.Images.Where(i => i.Id == image.Id && i.Name == image.Name
                            && i.Hash == image.Hash && i.File == image.File)
                        .ExecuteUpdateAsync(set => set.SetProperty(i => i.Hash, hash)
                            .SetProperty(i => i.Width, copy.Width).SetProperty(i => i.Height, copy.Height), ct);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log.Warning(ex, "图片 {ImageId} 暂时不可读，保留原资料", image.Id);
                }
            }
        }
    }
}
