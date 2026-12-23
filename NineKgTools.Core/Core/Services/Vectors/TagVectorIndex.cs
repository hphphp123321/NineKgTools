using Microsoft.EntityFrameworkCore;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Tags;
using NineKgTools.Core.Models.Vectors;
using NineKgTools.Core.Services.Configs;
using Serilog;

namespace NineKgTools.Core.Services.Vectors;

public sealed class TagVectorIndex(MediaDbContext db, Config config,
    VectorService? store = null, VectorEmbeddingService? embeddings = null)
{
    internal bool Enabled => config.Ai is { UseAi: true, Vector.Enable: true, Vector.Tag.Enable: true };

    /// <summary>已启用但向量库不可用时，原因在创建它时已经记入日志。这时不要读取记录，否则每条都会失败。</summary>
    internal bool Available => store != null;

    private IQueryable<Tag> Records => db.Tags.AsNoTracking().Include(t => t.TopTag);

    internal async Task AfterCommitAsync(int id)
    {
        if (!Enabled || !Available) return;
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
        try { await store.RemoveMissingTagsAsync(db, [id], CancellationToken.None); }
        catch (Exception ex) { Log.Warning(ex, "删除标签 {TagId} 的向量失败", id); }
    }

    internal async Task InitializeAsync()
    {
        if (!Enabled || !Available) return;
        try
        {
            await SyncAllAsync(Math.Clamp(config.Ai.Vector.Db.BatchSize, 1, 1000), false, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "标签向量初始化失败，待同步任务修复");
        }
    }

    internal Task<int> CleanAsync(int size, CancellationToken ct) =>
        (store ?? throw new InvalidOperationException("标签向量库不可用。")).CleanTagsAsync(db, size, ct);

    internal async Task<(int Written, int Failed, int Changed)> SyncAllAsync(int size, bool force, CancellationToken ct)
    {
        // 先确认向量库能打开。否则要读完全部标签，每个各失败一次。
        await (store ?? throw new InvalidOperationException("标签向量库不可用。")).InitializeAsync(ct);
        int after = 0, written = 0, failed = 0, changed = 0;
        while (true)
        {
            var batch = await Records.Where(t => t.Id > after).OrderBy(t => t.Id).Take(size).ToListAsync(ct);
            foreach (var tag in batch)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var result = await SyncAsync(tag, force, ct);
                    if (result == VectorSyncResult.Current) continue;
                    if (result == VectorSyncResult.Changed) { changed++; continue; }
                    if (++written % 10 == 0) await Task.Delay(100, ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    Log.Warning(ex, "标签 {TagId} 向量同步失败", tag.Id);
                    failed++;
                }
            }
            ct.ThrowIfCancellationRequested();
            if (batch.Count < size) return (written, failed, changed);
            after = batch[^1].Id;
        }
    }

    private async Task<VectorSyncResult> SyncAsync(Tag tag, bool force, CancellationToken ct)
    {
        if (store == null || embeddings == null) throw new InvalidOperationException("标签向量服务不可用。");
        var previous = await store.GetTagAsync(tag.Id, ct);
        var text = BuildText(tag);
        if (!force && previous?.Text == text && previous.TopTagId == tag.TopTag?.Id &&
            previous.Embedding is { } existing && VectorEmbeddingService.IsUsable(existing.Span)) return VectorSyncResult.Current;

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
        await using var guard = await db.Database.BeginTransactionAsync(ct);
        if (!await store.PublishTagAsync(record, IsCurrent, ct)) return VectorSyncResult.Changed;
        await guard.CommitAsync(ct);
        return previous == null ? VectorSyncResult.Added : VectorSyncResult.Updated;
    }

    private static string BuildText(Tag tag)
    {
        var parts = new List<string> { tag.Name };
        if (!string.IsNullOrWhiteSpace(tag.Description)) parts.Add(tag.Description);
        if (tag.TopTag != null) parts.Add($"类别:{tag.TopTag.Name}");
        return string.Join(" ", parts);
    }
}
