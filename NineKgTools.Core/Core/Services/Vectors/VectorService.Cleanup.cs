using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.VectorData;
using Microsoft.SemanticKernel.Connectors.SqliteVec;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Vectors;

namespace NineKgTools.Core.Services.Vectors;

public sealed partial class VectorService
{
    internal async Task<int> CleanMediaAsync(MediaDbContext db, int size, CancellationToken ct)
    {
        await InitializeAsync(ct);
        var options = new FilteredRecordRetrievalOptions<MediaVector> { OrderBy = o => o.Ascending(m => m.MediaId) };
        return await ScanAsync(after => _mediaCollection!.GetAsync(m => m.MediaId > after, size, options, ct),
            m => m.MediaId, ids => RemoveMissingMediaAsync(db, ids, ct), ct);
    }

    internal async Task<int> CleanTagsAsync(MediaDbContext db, int size, CancellationToken ct)
    {
        await InitializeAsync(ct);
        var options = new FilteredRecordRetrievalOptions<TagVector> { OrderBy = o => o.Ascending(t => t.TagId) };
        return await ScanAsync(after => _tagCollection!.GetAsync(t => t.TagId > after, size, options, ct),
            t => t.TagId, ids => RemoveMissingTagsAsync(db, ids, ct), ct);
    }

    private static async Task<int> ScanAsync<T>(Func<int, IAsyncEnumerable<T>> readPage, Func<T, int> ownerId,
        Func<HashSet<int>, Task<int>> remove, CancellationToken ct)
    {
        int after = 0, removed = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            // 仅读取元数据。结束本批读取后再删除，避免 SQLite 读锁阻塞写入。
            var ids = new HashSet<int>();
            await foreach (var row in readPage(after).WithCancellation(ct))
                ids.Add(ownerId(row));
            if (ids.Count == 0) return removed;
            after = ids.Max();
            removed += await remove(ids);
        }
    }

    internal async Task<int> RemoveMissingMediaAsync(MediaDbContext db, HashSet<int> ids, CancellationToken ct)
    {
        await InitializeAsync(ct);
        return await RemoveMissingAsync(db, db.Medias.Select(m => m.Id), ids, _mediaCollection!, "Media", m => m.MediaId, ct);
    }

    internal async Task<int> RemoveMissingTagsAsync(MediaDbContext db, HashSet<int> ids, CancellationToken ct)
    {
        await InitializeAsync(ct);
        return await RemoveMissingAsync(db, db.Tags.Select(t => t.Id), ids, _tagCollection!, "Tag", t => t.TagId, ct);
    }

    private async Task<int> RemoveMissingAsync<T>(MediaDbContext db, IQueryable<int> owners, HashSet<int> ids,
        SqliteCollection<string, T> collection, string kind, Func<T, int> ownerId, CancellationToken ct)
        where T : BaseVector
    {
        if (db.Database.CurrentTransaction != null)
            throw new InvalidOperationException("向量清理必须在主库提交后执行。");

        // 正常批次只有在用记录，无需占用主库写锁。
        var current = await owners.Where(id => ids.Contains(id)).ToListAsync(ct);
        var candidates = ids.Except(current).Where(id => id > 0).ToHashSet();
        if (candidates.Count == 0) return 0;

        // 和发布保持相同的加锁顺序。其他进程不能在复核与删除之间恢复归属。
        await using var guard = await db.Database.BeginTransactionAsync(ct);
        candidates.ExceptWith(await owners.Where(id => candidates.Contains(id)).ToListAsync(ct));
        if (candidates.Count == 0) return 0;

        await _writeLock.WaitAsync(ct);
        try
        {
            // 重新读取规范键，保留自定义键、类型不符和键值不一致的记录。
            var prefix = kind.ToLowerInvariant() + "_";
            var keys = candidates.Select(id => prefix + id);
            var verified = new List<string>();
            await foreach (var record in collection.GetAsync(keys, cancellationToken: ct))
            {
                var id = ownerId(record);
                if (candidates.Contains(id) && record.Id == prefix + id && record.RecordType == kind)
                    verified.Add(record.Id);
            }
            ct.ThrowIfCancellationRequested();
            if (verified.Count > 0)
                await collection.DeleteAsync(verified, cancellationToken: ct);
            await guard.CommitAsync(ct);
            return verified.Count;
        }
        finally { _writeLock.Release(); }
    }
}
