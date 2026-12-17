using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Vectors;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Search;
using Serilog;

namespace NineKgTools.Core.Services.Vectors;

internal enum MediaSyncResult { Added, Updated, Current, Changed }

/// <summary>主库是唯一数据源。保存后的即时更新和定时修复走同一路径，不重放入库请求。</summary>
public sealed class MediaVectorIndex(MediaDbContext db, Config config, SearchCacheManager searches, VectorService? store = null,
    VectorEmbeddingService? embeddings = null)
{
    internal bool Enabled => config.Ai is { UseAi: true, Vector.Enable: true, Vector.Media.Enable: true };

    private IQueryable<MediaBase> Records => db.Medias.AsNoTracking().AsSingleQuery()
        .Include(m => m.Category).Include(m => m.Circle).Include(m => m.Tags);

    internal Task<List<MediaBase>> ReadBatchAsync(int afterId, int size, CancellationToken ct) =>
        Records.Where(m => m.Id > afterId).OrderBy(m => m.Id).Take(size).ToListAsync(ct);

    internal async Task AfterCommitAsync(int id)
    {
        if (!Enabled) return;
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
            await store.DeleteMediaVectorAsync($"media_{id}");
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "媒体 {MediaId} 已删除，向量清理失败", id);
        }
    }

    internal async Task<MediaSyncResult> SyncAsync(MediaBase media, bool force, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (store == null) throw new InvalidOperationException("媒体向量库不可用。");
        var next = Describe(media);
        var previous = await store.GetMediaVectorByMediaIdAsync(media.Id, ct);
        if (!force && previous?.Embedding is { } existing && Valid(existing))
        {
            if (previous.HasSameData(next)) return MediaSyncResult.Current;
            // 只改评分、发布日期等非文本字段时，可以复用原嵌入。
            if (previous.Text == next.Text) next.Embedding = existing;
        }

        next.Embedding ??= await GenerateAsync(next.Text, ct);
        async Task<bool> IsCurrent()
        {
            var latest = await Records.SingleOrDefaultAsync(m => m.Id == media.Id, ct);
            return latest != null && next.HasSameData(Describe(latest));
        }

        if (!await store.PublishMediaAsync(next, IsCurrent, ct)) return MediaSyncResult.Changed;
        searches.ClearAll();
        return previous == null ? MediaSyncResult.Added : MediaSyncResult.Updated;
    }

    internal async Task<MediaVector> CreateAsync(MediaBase media, CancellationToken ct)
    {
        var vector = Describe(media);
        vector.Embedding = await GenerateAsync(vector.Text, ct);
        return vector;
    }

    private static bool Valid(ReadOnlyMemory<float> values) =>
        VectorEmbeddingService.IsUsable(values.Span, BaseVector.Dimensions);

    private async Task<ReadOnlyMemory<float>> GenerateAsync(string text, CancellationToken ct)
    {
        if (embeddings == null) throw new InvalidOperationException("媒体向量生成服务不可用。");
        var embedding = await embeddings.GenerateEmbeddingAsync(text, ct);
        ct.ThrowIfCancellationRequested();
        if (!Valid(embedding)) throw new InvalidOperationException("生成的媒体向量为空、维度错误或包含无效数值。");
        return embedding;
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

    internal static string BuildMediaTextForVector(MediaBase media)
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
