using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Source;
using Serilog;

namespace NineKgTools.Core.Services.Media;

/// <summary>单个来源只保留一份待确认结果。读取版本必须和批准、丢弃时的版本一致。</summary>
public partial class PendingIdentificationService(MediaDbContext db, SourceDiscovery discovery, StorageProbe storage)
{
    internal async Task<MediaSource> SaveCandidateAsync(MediaDraft draft, CancellationToken ct)
    {
        var candidate = draft.Source;
        var media = draft.Preview;
        var others = await SourceService.EnsureNotKnownAsync(db, storage, candidate.FullPath, ct, candidate.Distinct, candidate.FileKey);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var source = await db.MediaSources.Include(s => s.MediaBase)
            .SingleOrDefaultAsync(s => s.FullPath == candidate.FullPath, ct);
        var pending = source == null ? null : await db.PendingIdentifications
            .SingleOrDefaultAsync(p => p.MediaSourceId == source.Id, ct);

        // 网络请求期间可能已有另一窗口批准。绝不能把正式记录降回待入库。
        if (source != null && source.Classify(source.MediaBase != null, pending != null) == SourceState.Imported)
        {
            // 入库的是换到这个位置上的另一部，这次识别的那一部没有
            if (candidate is { CheckedAt: not null, FileKey: not null } && !SeenFile.MayBeSameWork(source.FileKey, candidate.FileKey, isFirm: candidate.Sight?.Look.IsFirm == true)) throw new MediaConflictException(SourceService.FileChanged);
            var existing = source.Copy();
            existing.Revision = SourceRevision.Read(source, null);
            return existing;
        }
        SourceService.ValidateSnapshot(discovery, candidate, source, pending);
        if (pending != null) EnsureReadable(pending);
        SourceService.EnsureNotDismissed(discovery, candidate, isKnown: source != null);

        if (source == null)
        {
            await SourceService.EnsureNotBeingRenamedAsync(db, discovery, storage, candidate.FullPath, ct);
            await SourceService.EnsureNotKnownAsync(db, storage, candidate.FullPath, ct, others);
            source = candidate.Copy();
            source.Id = 0;
            db.MediaSources.Add(source);
        }
        // 新来源已从候选复制。已有来源使用事务内读到的分类和入口，避免回写过期值，识别时发现类型变了的除外。
        source.CorrectType(candidate);
        source.FileKey = discovery.KeepDoubt(candidate.FullPath, candidate.FileKey, discovery.FindMoment(candidate)); // 识别的时候重新看过，原来的候选上记着的不算了，只有那之后才看出换过的算
        // 用户在界面上填的不记是谁识别的
        var saved = await WriteAsync(db, discovery, source, pending, media, draft.Match, candidate.Sight, isAutomatic: candidate.CheckedAt == null ? null : !candidate.IsRequested, ct);
        await transaction.CommitAsync(ct);
        return saved;
    }

    /// <summary>
    /// 看出这个位置上换过，没有入库，或者没有识别，存着的候选上也要记下，不能只有那一个窗口知道：别的窗口里早就打开着的、刷新之后重新打开的，之后都要照 <see cref="SeenFile.Distrust"/> 说的核对。
    /// 候选的版本不变，别的窗口里改选过、重新识别过的照旧。说的就是那时在这里的那一个的不动。
    /// </summary>
    /// <param name="refused">说的是哪个文件。可能是在对话框里刚识别的，后台这期间才登记，也可能正要记的时候改了名，来源跟着走了。</param>
    /// <param name="found">那时在这里的是什么，没有看清的为空。</param>
    internal async Task DistrustAsync(MediaSource refused, string? found)
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        foreach (var source in await db.PendingIdentifications.Where(p => p.MediaSourceId == refused.Id || p.MediaSource!.FullPath == refused.FullPath).Select(p => new { p.MediaSource!.Id, p.MediaSource.FileKey }).ToListAsync())
            if (SeenFile.IsAlsoReplaced(source.FileKey, refused.FileKey, found) && SeenFile.Distrust(source.FileKey) is var doubted && doubted != source.FileKey)
                await db.MediaSources.Where(s => s.Id == source.Id).ExecuteUpdateAsync(set => set.SetProperty(s => s.FileKey, doubted));
        await transaction.CommitAsync();
    }

    /// <summary>把资料存成这条来源的候选，在写事务里调用。</summary>
    /// <param name="sight">见 <see cref="SourceDiscovery.RecordSaved"/>。</param>
    /// <param name="isAutomatic">是后台识别的，还是用户点的识别。用户自己填的为空。</param>
    internal static async Task<MediaSource> WriteAsync(MediaDbContext db, SourceDiscovery discovery, MediaSource source, PendingIdentification? pending, MediaBase media, WorkMatch? match, Sight? sight, bool? isAutomatic, CancellationToken ct)
    {
        source.MarkPending();
        if (pending == null)
        {
            pending = new PendingIdentification { MediaSource = source };
            db.PendingIdentifications.Add(pending);
        }
        pending.MediaTypeName = media.GetType().Name;
        pending.MediaBaseJson = MediaBaseJsonSerializer.Serialize(media);
        pending.Match = match;
        var now = DateTime.UtcNow;
        pending.IdentifiedAt = pending.Id != 0 && pending.IdentifiedAt >= now
            ? pending.IdentifiedAt.AddTicks(1) : now;
        await db.SaveChangesAsync(ct);
        discovery.RecordSaved(source, sight);
        if (isAutomatic is { } isBackground) discovery.RecordIdentified(PendingRevision.Read(pending)!, isBackground); // 要在提交之前，不然别处看到的时候当作是用户填的
        var saved = source.Copy();
        saved.Revision = SourceRevision.Read(source, pending);
        return saved;
    }

    /// <summary>入库的时候用掉的那一份照原样放回去，在写事务里调用。编号和时间都不变，别的窗口里打开着的还是它。</summary>
    internal static async Task<MediaSource> RestoreAsync(MediaDbContext db, MediaSource source, UsedCandidate used, CancellationToken ct)
    {
        source.MarkPending();
        var pending = new PendingIdentification { Id = used.Pending.Id, MediaSource = source, MediaTypeName = used.Pending.MediaTypeName, MediaBaseJson = used.Pending.MediaBaseJson, Match = used.Pending.Match, IdentifiedAt = used.Pending.IdentifiedAt };
        db.PendingIdentifications.Add(pending);
        await db.SaveChangesAsync(ct);
        used.Remember(source.Id);
        var saved = source.Copy();
        saved.Revision = SourceRevision.Read(source, pending);
        return saved;
    }

    internal static MediaBase EnsureReadable(PendingIdentification entry, bool logFailure = true)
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
            if (logFailure) Log.Warning(ex, "待入库资料解析失败，保留原文 PendingId={Id}", entry.Id);
        }
        throw new MediaConflictException($"待入库记录 {entry.Id} 无法读取，已保留原始资料，请检查记录。");
    }

    private static MediaDraft ReadDraft(PendingIdentification entry)
    {
        var source = entry.MediaSource ?? throw new MediaConflictException("待入库来源不存在。");
        if (source.Classify(source.MediaBase != null, true) != SourceState.Pending)
            throw new MediaConflictException($"待入库记录 {entry.Id} 的来源状态异常，请核对。");
        return BindDraft(source, entry, EnsureReadable(entry));
    }

    private static MediaDraft BindDraft(MediaSource source, PendingIdentification entry, MediaBase media)
    {
        media.Source = source.Copy();
        media.Source.Revision = SourceRevision.Read(source, entry);
        return new MediaDraft(media, entry.Match) { IsStored = true };
    }

    private IQueryable<PendingIdentification> ReadEntries() =>
        db.PendingIdentifications.AsNoTracking().Include(p => p.MediaSource).ThenInclude(s => s!.MediaBase);

    public async Task<MediaDraft?> LoadDraftAsync(int sourceId, CancellationToken ct = default)
    {
        var entry = await ReadEntries().SingleOrDefaultAsync(p => p.MediaSourceId == sourceId, ct);
        return entry == null ? null : ReadDraft(entry);
    }

    public async Task<List<MediaDraft>> GetDraftsAsync(CancellationToken ct = default)
    {
        var result = new List<MediaDraft>();
        await ReadInboxAsync(null, result, null, ct);
        return result;
    }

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
        discovery.RecordDismissal(SourceService.SeenSource.Of(source, media: null, entry)); // 排队的旧任务不会再把它找回来。要在提交之前，见 SourceService.RemoveUnidentifiedAsync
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

    public async Task<int> CountAsync(CancellationToken ct = default) => (await GetInboxCountsAsync(ct)).Pending;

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
