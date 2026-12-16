using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Source;
using Serilog;

namespace NineKgTools.Core.Services.Media;

/// <summary>单个来源只保留一份待确认结果。读取版本必须和批准、丢弃时的版本一致。</summary>
public class PendingIdentificationService(MediaDbContext db)
{
    internal async Task<MediaSource> SaveCandidateAsync(MediaSource candidate, MediaBase media, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var source = await db.MediaSources.Include(s => s.MediaBase)
            .SingleOrDefaultAsync(s => s.FullPath == candidate.FullPath, ct);
        var pending = source == null ? null : await db.PendingIdentifications
            .SingleOrDefaultAsync(p => p.MediaSourceId == source.Id, ct);

        // 网络请求期间可能已有另一窗口批准。绝不能把正式记录降回待入库。
        if (source is { InDatabase: true, Identified: true, MediaBase: not null } && pending == null)
        {
            var existing = source.Copy();
            existing.Revision = SourceRevision.Read(source, null);
            return existing;
        }
        SourceService.ValidateSnapshot(candidate, source, pending);
        if (pending != null) EnsureReadable(pending);

        if (source == null)
        {
            source = candidate.Copy();
            source.Id = 0;
            source.InDatabase = false;
            db.MediaSources.Add(source);
        }
        source.Identified = true;
        source.PossibleTopCategory = candidate.PossibleTopCategory;
        source.IsFolder = candidate.IsFolder;
        source.EntryFilePath ??= candidate.EntryFilePath;

        if (pending == null)
        {
            pending = new PendingIdentification { MediaSource = source };
            db.PendingIdentifications.Add(pending);
        }
        pending.MediaTypeName = media.GetType().Name;
        pending.MediaBaseJson = MediaBaseJsonSerializer.Serialize(media);
        var now = DateTime.UtcNow;
        pending.IdentifiedAt = pending.Id != 0 && pending.IdentifiedAt >= now
            ? pending.IdentifiedAt.AddTicks(1) : now;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        var saved = source.Copy();
        saved.Revision = SourceRevision.Read(source, pending);
        return saved;
    }

    internal static MediaBase EnsureReadable(PendingIdentification entry)
    {
        try
        {
            var media = MediaBaseJsonSerializer.Deserialize(entry.MediaBaseJson);
            if (media != null && !string.IsNullOrWhiteSpace(media.Title) && media.GetType() != typeof(MediaBase) &&
                (string.IsNullOrEmpty(entry.MediaTypeName) || entry.MediaTypeName == media.GetType().Name))
                return media;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            Log.Warning(ex, "待入库资料解析失败，保留原文 PendingId={Id}", entry.Id);
        }
        throw new MediaConflictException($"待入库记录 {entry.Id} 无法读取，已保留原始资料，请检查记录。");
    }

    private static MediaDraft ReadDraft(PendingIdentification entry)
    {
        var source = entry.MediaSource ?? throw new MediaConflictException("待入库来源不存在。");
        if (source.InDatabase || !source.Identified || source.MediaBase != null)
            throw new MediaConflictException($"待入库记录 {entry.Id} 的来源状态异常，请核对。");
        var media = EnsureReadable(entry);
        media.Source = source.Copy();
        media.Source.Revision = SourceRevision.Read(source, entry);
        return new MediaDraft(media);
    }

    private IQueryable<PendingIdentification> ReadEntries() =>
        db.PendingIdentifications.AsNoTracking().Include(p => p.MediaSource).ThenInclude(s => s!.MediaBase);

    public async Task<MediaDraft?> LoadDraftAsync(int sourceId, CancellationToken ct = default)
    {
        var entry = await ReadEntries().SingleOrDefaultAsync(p => p.MediaSourceId == sourceId, ct);
        return entry == null ? null : ReadDraft(entry);
    }

    public async Task<MediaBase?> LoadAsync(int mediaSourceId, CancellationToken ct = default) =>
        (await LoadDraftAsync(mediaSourceId, ct))?.Preview;

    public async Task<List<MediaDraft>> GetDraftsAsync(CancellationToken ct = default)
    {
        var entries = await ReadEntries().OrderByDescending(p => p.IdentifiedAt).ToListAsync(ct);
        var result = new List<MediaDraft>(entries.Count);
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            try { result.Add(ReadDraft(entry)); }
            catch (MediaConflictException ex)
            {
                Log.Warning(ex, "跳过异常待入库记录 PendingId={Id} SourceId={SourceId}", entry.Id, entry.MediaSourceId);
            }
        }
        return result;
    }

    public async Task<List<(MediaSource source, MediaBase media)>> GetAllPendingAsync(CancellationToken ct = default) =>
        (await GetDraftsAsync(ct)).Select(d => (d.Source, d.Preview)).ToList();

    public async Task DiscardAsync(MediaDraft draft, CancellationToken ct = default)
    {
        var source = draft.Source;
        var version = source.Revision?.Pending
            ?? throw new MediaConflictException("缺少待入库版本，请刷新后重试。");
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var entry = await ReadEntries().SingleOrDefaultAsync(p => p.MediaSourceId == source.Id, ct);
        if (entry == null || version != PendingRevision.Read(entry))
            throw new MediaConflictException("识别结果已变更或已被处理，请刷新后重试。");
        ReadDraft(entry);
        await RemoveAsync([source.Id], ct);
        await transaction.CommitAsync(ct);
    }

    private async Task RemoveAsync(int[] ids, CancellationToken ct)
    {
        var removed = await db.PendingIdentifications.Where(p => ids.Contains(p.MediaSourceId)).ExecuteDeleteAsync(ct);
        var reset = await db.MediaSources
            .Where(s => ids.Contains(s.Id) && s.Identified && !s.InDatabase && s.MediaBase == null)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.Identified, false), ct);
        if (removed != ids.Length || reset != ids.Length)
            throw new MediaConflictException("来源状态已变更，请刷新后重试。");
    }

    public Task<int> CountAsync(CancellationToken ct = default) => db.PendingIdentifications.CountAsync(ct);

    public async Task<int> CleanupExpiredAsync(int retentionDays, CancellationToken ct = default)
    {
        if (retentionDays <= 0) return 0;
        var threshold = DateTime.UtcNow.AddDays(-retentionDays);
        // 先解析候选，进入 SQLite 写事务后重查 ID 和版本，避免清理期间删除刚替换的结果。
        var expired = await ReadEntries().Where(p => p.IdentifiedAt < threshold).ToListAsync(ct);
        var versions = new Dictionary<int, PendingRevision>();
        foreach (var entry in expired)
        {
            ct.ThrowIfCancellationRequested();
            try { versions.Add(entry.MediaSourceId, ReadDraft(entry).Source.Revision!.Pending!); }
            catch (MediaConflictException ex) { Log.Warning(ex, "过期清理保留异常记录 PendingId={Id}", entry.Id); }
        }
        if (versions.Count == 0) return 0;

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var ids = versions.Keys.ToArray();
        var current = await db.PendingIdentifications.AsNoTracking()
            .Where(p => ids.Contains(p.MediaSourceId) && p.IdentifiedAt < threshold &&
                p.MediaSource!.Identified && !p.MediaSource.InDatabase && p.MediaSource.MediaBase == null)
            .ToListAsync(ct);
        var unchanged = current.Where(p => versions[p.MediaSourceId] == PendingRevision.Read(p))
            .Select(p => p.MediaSourceId).ToArray();
        if (unchanged.Length > 0) await RemoveAsync(unchanged, ct);
        await transaction.CommitAsync(ct);
        return unchanged.Length;
    }
}
