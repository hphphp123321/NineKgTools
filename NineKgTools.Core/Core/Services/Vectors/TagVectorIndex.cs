using Microsoft.EntityFrameworkCore;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Tags;
using NineKgTools.Core.Models.Vectors;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Search;
using Serilog;

namespace NineKgTools.Core.Services.Vectors;

public sealed class TagVectorIndex(MediaDbContext db, Config config, SearchCacheManager searches,
    VectorService? store = null, VectorEmbeddingService? embeddings = null)
{
    internal bool Enabled => config.Ai is { UseAi: true, Vector.Enable: true, Vector.Tag.Enable: true };
    private IQueryable<Tag> Records => db.Tags.AsNoTracking().Include(t => t.TopTag);

    internal async Task AfterCommitAsync(int id)
    {
        if (!Enabled) return;
        try
        {
            var tag = await Records.SingleOrDefaultAsync(t => t.Id == id);
            if (tag != null) await SyncAsync(tag, false, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "标签 {TagId} 已保存，向量待同步任务修复", id);
        }
    }

    internal async Task AfterDeleteAsync(int id)
    {
        if (!Enabled || store == null) return;
        try { await store.DeleteTagVectorAsync($"tag_{id}"); }
        catch (Exception ex) { Log.Warning(ex, "删除标签 {TagId} 的向量失败", id); }
    }

    internal async Task InitializeAsync()
    {
        if (!Enabled) return;
        try
        {
            await SyncAllAsync(Math.Clamp(config.Ai.Vector.Db.BatchSize, 1, 1000), false, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "标签向量初始化失败，待同步任务修复");
        }
    }

    internal async Task<(int Written, int Failed)> SyncAllAsync(int size, bool force, CancellationToken ct)
    {
        int after = 0, written = 0, failed = 0;
        while (true)
        {
            var batch = await Records.Where(t => t.Id > after).OrderBy(t => t.Id).Take(size).ToListAsync(ct);
            foreach (var tag in batch)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (!await SyncAsync(tag, force, ct)) continue;
                    if (++written % 10 == 0) await Task.Delay(100, ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    Log.Warning(ex, "标签 {TagId} 向量同步失败", tag.Id);
                    failed++;
                }
            }
            ct.ThrowIfCancellationRequested();
            if (batch.Count < size) return (written, failed);
            after = batch[^1].Id;
        }
    }

    private async Task<bool> SyncAsync(Tag tag, bool force, CancellationToken ct)
    {
        if (store == null || embeddings == null) throw new InvalidOperationException("标签向量服务不可用。");
        var previous = await store.GetTagAsync(tag.Id, ct);
        var text = BuildText(tag);
        if (!force && previous?.Text == text && previous.TopTagId == tag.TopTag?.Id &&
            previous.Embedding is { } existing && VectorEmbeddingService.IsUsable(existing.Span)) return false;

        var record = new TagVector
        {
            Id = $"tag_{tag.Id}", TagId = tag.Id, Text = text, Description = tag.Description,
            TopTagName = tag.TopTag?.Name, TopTagId = tag.TopTag?.Id,
            Embedding = await embeddings.GenerateEmbeddingAsync(text, ct)
        };
        async Task<bool> IsCurrent()
        {
            var latest = await Records.SingleOrDefaultAsync(t => t.Id == tag.Id, ct);
            return latest != null && latest.TopTag?.Id == record.TopTagId && BuildText(latest) == text;
        }
        if (!await store.PublishTagAsync(record, IsCurrent, ct)) return false;
        searches.ClearAll();
        return true;
    }

    private static string BuildText(Tag tag)
    {
        var parts = new List<string> { tag.Name };
        if (!string.IsNullOrWhiteSpace(tag.Description)) parts.Add(tag.Description);
        if (tag.TopTag != null) parts.Add($"类别:{tag.TopTag.Name}");
        return string.Join(" ", parts);
    }
}
