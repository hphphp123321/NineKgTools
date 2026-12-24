using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Vectors;
using NineKgTools.Core.Services.Configs;
using Serilog;

namespace NineKgTools.Core.Services.Vectors;

internal enum VectorSyncResult { Added, Updated, Current, Changed }

/// <summary>主库是唯一数据源。保存后的即时更新和定时修复走同一路径，不重放入库请求。</summary>
public sealed class MediaVectorIndex(MediaDbContext db, Config config, VectorService? store = null,
    VectorEmbeddingService? embeddings = null)
{
    internal bool Enabled => config.Ai is { UseAi: true, Vector.Enable: true, Vector.Media.Enable: true };

    /// <summary>已启用但向量库不可用时，原因在创建它时已经记入日志。这时不要读取记录，否则每条都会失败。</summary>
    internal bool Available => store != null;

    private IQueryable<MediaBase> Records => db.Medias.AsNoTracking().AsSingleQuery()
        .Include(m => m.Category).Include(m => m.Circle).Include(m => m.Tags);

    /// <summary>批量同步之前先确认向量库能打开。否则要读完全部媒体，每部各失败一次。</summary>
    internal Task OpenAsync(CancellationToken ct) =>
        (store ?? throw new InvalidOperationException("媒体向量库不可用。")).InitializeAsync(ct);

    internal Task<List<MediaBase>> ReadBatchAsync(int afterId, int size, CancellationToken ct) =>
        Records.Where(m => m.Id > afterId).OrderBy(m => m.Id).Take(size).ToListAsync(ct);

    internal async Task AfterCommitAsync(int id)
    {
        if (!Enabled || !Available) return;
        try
        {
            var media = await Records.SingleOrDefaultAsync(m => m.Id == id);
            if (media != null) await SyncAsync(media, false, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "媒体 {MediaId} 已保存，向量更新失败，待媒体向量同步任务修复", id);
        }
    }

    internal async Task AfterDeleteAsync(int id)
    {
        if (!Enabled || store == null) return;
        try
        {
            await store.RemoveMissingMediaAsync(db, [id], CancellationToken.None);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "媒体 {MediaId} 已删除，向量清理失败", id);
        }
    }

    internal Task<int> CleanAsync(int size, CancellationToken ct) =>
        (store ?? throw new InvalidOperationException("媒体向量库不可用。")).CleanMediaAsync(db, size, ct);

    internal async Task<VectorSyncResult> SyncAsync(MediaBase media, bool force, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (store == null) throw new InvalidOperationException("媒体向量库不可用。");
        var next = Describe(media);
        var previous = await store.GetMediaVectorByMediaIdAsync(media.Id, ct);
        if (!force && previous?.Embedding is { } existing && VectorEmbeddingService.IsUsable(existing.Span))
        {
            if (previous.HasSameData(next)) return VectorSyncResult.Current;
            // 只改评分、发布日期等非文本字段时，可以复用原嵌入。
            if (previous.Text == next.Text) next.Embedding = existing;
        }

        if (next.Embedding == null)
        {
            if (embeddings == null) throw new InvalidOperationException("媒体向量生成服务不可用。");
            next.Embedding = await embeddings.GenerateEmbeddingAsync(next.Text, ct);
        }
        async Task<bool> IsCurrent()
        {
            var latest = await Records.SingleOrDefaultAsync(m => m.Id == media.Id, ct);
            return latest != null && next.HasSameData(Describe(latest));
        }

        // 嵌入生成不持锁。只在最终复核、发布期间与主库写入和清理互斥。
        await using var guard = await db.Database.BeginTransactionAsync(ct);
        if (!await store.PublishMediaAsync(next, IsCurrent, ct)) return VectorSyncResult.Changed;
        await guard.CommitAsync(ct);
        return previous == null ? VectorSyncResult.Added : VectorSyncResult.Updated;
    }

    private static MediaVector Describe(MediaBase media) => new()
    {
        Id = $"media_{media.Id}",
        MediaId = media.Id,
        MediaTitle = media.Title,
        Text = BuildMediaTextForVector(media),
        MediaType = GetMediaType(media),
        CategoryName = media.Category?.Name,
        CategoryId = media.Category?.Id,
        CircleName = media.Circle?.Name,
        CircleId = media.Circle?.Id,
        Summary = media.Summary,
        ReleaseDateString = media.ReleaseDate?.ToString("yyyy-MM-dd"),
        Rating = media.Rating,
        TagsJson = JsonSerializer.Serialize(media.Tags.OrderBy(t => t.Id).Select(t => t.Name)),
        AliasesJson = JsonSerializer.Serialize(media.AliasTitles)
    };

    private static string BuildMediaTextForVector(MediaBase media)
    {
        var parts = new List<string> { media.Title };
        parts.AddRange(media.AliasTitles);
        if (!string.IsNullOrWhiteSpace(media.Summary)) parts.Add(media.Summary);
        if (media.Category != null) parts.Add($"分类:{media.Category.Name}");
        if (media.Circle != null) parts.Add($"社团:{media.Circle.Name}");
        if (media.Tags.Count > 0)
            parts.Add($"标签:{string.Join(",", media.Tags.OrderBy(t => t.Id).Select(t => t.Name))}");
        return string.Join(" ", parts);
    }

    /// <summary>
    /// 获取媒体类型
    /// </summary>
    internal static string GetMediaType(MediaBase media) => media.GetType().Name.Replace("Media", "");
}
