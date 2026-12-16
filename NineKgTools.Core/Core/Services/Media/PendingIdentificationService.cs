using Microsoft.EntityFrameworkCore;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Source;
using Serilog;

namespace NineKgTools.Core.Services.Media;

/// <summary>
/// 管理"已识别但尚未入库"的媒体识别结果。
/// 与正式的 Medias 表分离，避免污染全局媒体查询。
/// </summary>
public class PendingIdentificationService
{
    private readonly MediaDbContext _dbContext;

    public PendingIdentificationService(MediaDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    /// <summary>
    /// 在写事务中重新检查来源，避免后台识别期间用户已完成批准，又把正式记录降为待入库。
    /// </summary>
    internal async Task<MediaSource> SaveCandidateAsync(MediaSource candidate, MediaBase media, CancellationToken ct)
    {
        await using var transaction = await _dbContext.Database.BeginTransactionAsync(ct);
        var source = await _dbContext.MediaSources.Include(s => s.MediaBase)
            .SingleOrDefaultAsync(s => s.FullPath == candidate.FullPath, ct);
        SourceService.ValidateSnapshot(candidate, source);
        if (source is { InDatabase: true } || source?.MediaBase != null)
            return source.Copy();

        if (source == null)
        {
            source = candidate.Copy();
            source.Id = 0;
            source.Identified = true;
            source.InDatabase = false;
            _dbContext.MediaSources.Add(source);
            await _dbContext.SaveChangesAsync(ct);
        }
        else
        {
            source.Identified = true;
            source.PossibleTopCategory = candidate.PossibleTopCategory;
            source.IsFolder = candidate.IsFolder;
            source.EntryFilePath ??= candidate.EntryFilePath;
        }

        await SaveAsync(source, media, ct);
        await transaction.CommitAsync(ct);
        return source.Copy();
    }

    /// <summary>
    /// 把识别结果暂存到 PendingIdentification 表。
    /// 如果该 MediaSource 已经有一条 pending 记录，则覆盖。
    /// </summary>
    public async Task<PendingIdentification> SaveAsync(MediaSource source, MediaBase media, CancellationToken ct = default)
    {
        if (source.Id <= 0)
            throw new InvalidOperationException("保存 PendingIdentification 前 MediaSource 必须已入库（Id > 0）");

        var json = MediaBaseJsonSerializer.Serialize(media);
        var typeName = media.GetType().Name;

        var existing = await _dbContext.PendingIdentifications
            .FirstOrDefaultAsync(p => p.MediaSourceId == source.Id, ct);

        if (existing != null)
        {
            existing.MediaTypeName = typeName;
            existing.MediaBaseJson = json;
            existing.IdentifiedAt = DateTime.UtcNow;
        }
        else
        {
            existing = new PendingIdentification
            {
                MediaSourceId = source.Id,
                MediaTypeName = typeName,
                MediaBaseJson = json,
                IdentifiedAt = DateTime.UtcNow
            };
            await _dbContext.PendingIdentifications.AddAsync(existing, ct);
        }

        await _dbContext.SaveChangesAsync(ct);
        return existing;
    }

    /// <summary>
    /// 读取指定 MediaSource 的 pending 识别结果并反序列化为 MediaBase 派生类实例。
    /// 反序列化后的 Source 已绑定到当前 MediaSource 实体（若提供）。
    /// </summary>
    public async Task<MediaBase?> LoadAsync(int mediaSourceId, CancellationToken ct = default)
    {
        var entry = await _dbContext.PendingIdentifications
            .Include(p => p.MediaSource)
            .FirstOrDefaultAsync(p => p.MediaSourceId == mediaSourceId, ct);

        if (entry == null)
            return null;

        return MediaBaseJsonSerializer.Deserialize(entry.MediaBaseJson, entry.MediaSource);
    }

    /// <summary>同一事务中核对待入库状态、丢弃结果并按用户操作保留或移除来源。</summary>
    public async Task DiscardAsync(int sourceId, bool removeSource, CancellationToken ct = default)
    {
        await using var transaction = await _dbContext.Database.BeginTransactionAsync(ct);
        var entry = await _dbContext.PendingIdentifications.Include(p => p.MediaSource)
            .SingleOrDefaultAsync(p => p.MediaSourceId == sourceId
                && !p.MediaSource!.InDatabase && p.MediaSource.MediaBase == null, ct);
        if (entry?.MediaSource == null)
            throw new MediaConflictException("此识别结果已被处理，请刷新后重试。");

        _dbContext.PendingIdentifications.Remove(entry);
        if (removeSource) _dbContext.MediaSources.Remove(entry.MediaSource);
        else entry.MediaSource.Identified = false;
        await _dbContext.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    /// <summary>
    /// 加载所有 pending 识别结果及其关联的 MediaSource，用于"待处理"页面的"待入库" Tab。
    /// 批量反序列化时使用同一 DbContext 加载 MediaSource 实体一次性获取。
    /// </summary>
    public async Task<List<(MediaSource source, MediaBase media)>> GetAllPendingAsync(CancellationToken ct = default)
    {
        var entries = await _dbContext.PendingIdentifications
            .Include(p => p.MediaSource)
            .OrderByDescending(p => p.IdentifiedAt)
            .ToListAsync(ct);

        var result = new List<(MediaSource, MediaBase)>(entries.Count);
        foreach (var entry in entries)
        {
            if (entry.MediaSource == null) continue;

            try
            {
                var media = MediaBaseJsonSerializer.Deserialize(entry.MediaBaseJson, entry.MediaSource);
                if (media != null)
                    result.Add((entry.MediaSource, media));
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "反序列化 PendingIdentification 失败: MediaSourceId={Id}", entry.MediaSourceId);
            }
        }
        return result;
    }

    /// <summary>
    /// 统计 pending 记录数量（给统计卡片用）。
    /// </summary>
    public async Task<int> CountAsync(CancellationToken ct = default)
    {
        return await _dbContext.PendingIdentifications.CountAsync(ct);
    }

    /// <summary>
    /// 清理超过保留期限的 pending 识别结果（被 PendingIdentificationCleanupService 调用）。
    /// 同时把对应 MediaSource 的 Identified 置回 false，使其回到"待识别"状态。
    /// </summary>
    /// <param name="retentionDays">保留天数，0 表示永不清理</param>
    /// <returns>被清理的记录数</returns>
    public async Task<int> CleanupExpiredAsync(int retentionDays, CancellationToken ct = default)
    {
        if (retentionDays <= 0) return 0;

        var threshold = DateTime.UtcNow.AddDays(-retentionDays);
        var expired = await _dbContext.PendingIdentifications
            .Include(p => p.MediaSource)
            .Where(p => p.IdentifiedAt < threshold)
            .ToListAsync(ct);

        if (expired.Count == 0) return 0;

        foreach (var entry in expired)
        {
            if (entry.MediaSource != null)
                entry.MediaSource.Identified = false;
            _dbContext.PendingIdentifications.Remove(entry);
        }

        await _dbContext.SaveChangesAsync(ct);
        Log.Information("清理超期 pending 识别结果: {Count} 条（保留天数={Days}）", expired.Count, retentionDays);
        return expired.Count;
    }
}
