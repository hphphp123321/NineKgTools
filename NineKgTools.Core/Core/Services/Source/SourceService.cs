using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Services.Media;
using Microsoft.EntityFrameworkCore;

namespace NineKgTools.Core.Services.Source;

/// <summary>
/// 媒体源服务，负责处理媒体源的增删改查
/// </summary>
public class SourceService
{
    private readonly MediaDbContext _dbContext;

    public SourceService(MediaDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    /// <summary>
    /// 寻找数据库中的MediaSource
    /// </summary>
    public async Task<MediaSource?> FindMediaSourceAsync(MediaSource mediaSource)
    {
        return await _dbContext.MediaSources
            .Include(m => m.MediaBase)
            .SingleOrDefaultAsync(m => m.FullPath == mediaSource.FullPath);
    }

    // 同一条 SQL 取得来源、正式关联和待入库版本。快照不持有 EF 导航。
    internal async Task<(MediaSource Source, MediaBase? Pending)> ReadForIdentificationAsync(MediaSource candidate, CancellationToken ct)
    {
        var row = await _dbContext.MediaSources.AsNoTracking().Where(s => s.FullPath == candidate.FullPath)
            .Select(s => new
            {
                Source = s, Media = s.MediaBase,
                HasPoster = s.MediaBase != null && s.MediaBase.Poster != null,
                HasPictures = s.MediaBase != null && s.MediaBase.Pictures.Any(),
                Pending = _dbContext.PendingIdentifications.FirstOrDefault(p => p.MediaSourceId == s.Id)
            }).SingleOrDefaultAsync(ct);
        var pending = row?.Pending == null ? null : PendingIdentificationService.EnsureReadable(row.Pending);
        var source = row?.Source ?? candidate;
        source.MediaBase = row?.Media;
        source.Revision = SourceRevision.Read(source, row?.Pending);
        if (row?.Media != null)
            source.FieldsAtRead = MediaRefresh.Present(row.Media, row.HasPoster, row.HasPictures);
        if (pending != null) pending.Source = source.Copy();
        return (source, pending);
    }

    // 在写事务中验证。旧预览不能消费后来替换的草稿，也不能在删除后复活来源。
    internal static void ValidateSnapshot(MediaSource snapshot, MediaSource? current, PendingIdentification? pending)
    {
        var version = SourceRevision.Read(current, pending);
        if (current != null && !version.IsConsistent(current))
            throw new MediaConflictException("来源和入库记录状态不一致，请核对后重试。");

        if (snapshot.Revision is { } expected)
        {
            if (expected != version)
                throw new MediaConflictException("来源或待入库结果已变更，请刷新后重试。");
        }
        else if (pending != null)
            throw new MediaConflictException("已有待入库结果，请刷新后重新确认。");
        else if (snapshot.Id != 0 && (current == null || current.Id != snapshot.Id ||
            (snapshot.Identified && !current.Identified)))
            throw new MediaConflictException("来源已移除或状态已变更，请刷新后重试。");
    }

    internal async Task RememberUnmatchedAsync(string path, CancellationToken ct)
    {
        await using var transaction = await _dbContext.Database.BeginTransactionAsync(ct);
        if (!await _dbContext.MediaSources.AnyAsync(s => s.FullPath == path, ct))
        {
            _dbContext.MediaSources.Add(new MediaSource(path));
            await _dbContext.SaveChangesAsync(ct);
        }
        await transaction.CommitAsync(ct);
    }

    /// <summary>
    /// 批量查询给定路径列表中已存在 MediaSource 记录的 path→Id 映射。
    /// 用于 SourcesPage 等场景判断哪些路径已经被识别过，决定是否显示"查看详情"按钮。
    /// 不在数据库的路径不会出现在结果字典中。
    /// </summary>
    public Task<Dictionary<string, int>> GetIdsForPathsAsync(IEnumerable<string> paths) =>
        GetIdsForPathsAsync(paths, CancellationToken.None);

    internal async Task<Dictionary<string, int>> GetIdsForPathsAsync(IEnumerable<string> paths, CancellationToken ct)
    {
        var pathList = paths.ToList();
        if (pathList.Count == 0)
            return new Dictionary<string, int>();

        var found = await _dbContext.MediaSources
            .Where(m => pathList.Contains(m.FullPath))
            .Select(m => new { m.FullPath, m.Id })
            .ToListAsync(ct);

        return found.ToDictionary(x => x.FullPath, x => x.Id);
    }
    
    public async Task<MediaSource?> GetDetailsAsync(int id)
    {
        var row = await _dbContext.MediaSources.AsNoTracking()
            .Include(s => s.MediaBase).ThenInclude(m => m!.Poster)
            .Where(s => s.Id == id)
            .Select(s => new
            {
                Source = s, Pending = _dbContext.PendingIdentifications.FirstOrDefault(p => p.MediaSourceId == s.Id)
            }).SingleOrDefaultAsync();
        if (row == null) return null;
        row.Source.Revision = SourceRevision.Read(row.Source, row.Pending);
        return row.Source;
    }

    // 查询和条件删除共用完全相同的条件。即使标志被旧版本写错也不能级联删除关联。
    internal static IQueryable<MediaSource> Unidentified(MediaDbContext db) =>
        db.MediaSources.Where(s => !s.Identified && !s.InDatabase && s.MediaBase == null &&
            !db.PendingIdentifications.Any(p => p.MediaSourceId == s.Id));

    internal Task<bool> IsUnidentifiedAsync(MediaSource source, CancellationToken ct) =>
        Unidentified(_dbContext).AnyAsync(s => s.Id == source.Id && s.FullPath == source.FullPath, ct);

    public Task<List<MediaSource>> GetUnidentifiedAsync() =>
        Unidentified(_dbContext).AsNoTracking().OrderByDescending(s => s.FullPath).ToListAsync();

    public async Task SetCategoryAsync(MediaSource snapshot, TopCategory category)
    {
        var changed = await _dbContext.MediaSources
            .Where(s => s.Id == snapshot.Id && s.PossibleTopCategory == snapshot.PossibleTopCategory)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.PossibleTopCategory, category));
        if (changed != 1) throw new MediaConflictException("来源分类已变更，请刷新后重试。");
    }

    public async Task SetEntryFileAsync(MediaSource snapshot, string path)
    {
        var changed = await _dbContext.MediaSources
            .Where(s => s.Id == snapshot.Id && s.EntryFilePath == snapshot.EntryFilePath)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.EntryFilePath, path));
        if (changed != 1) throw new MediaConflictException("来源入口已变更，请刷新后重试。");
    }

    // 界面列表可能早于另一个窗口的确认操作，不能直接删除从列表传来的实体。
    public async Task RemoveUnidentifiedAsync(int id, CancellationToken ct = default)
    {
        var removed = await Unidentified(_dbContext).Where(s => s.Id == id).ExecuteDeleteAsync(ct);
        if (removed != 1) throw new MediaConflictException("来源已被处理或移除，请刷新后重试。");
    }

    public async Task RemoveMediaSourceAsync(MediaSource mediaSource)
    {
        _dbContext.MediaSources.Remove(mediaSource);
        await _dbContext.SaveChangesAsync();
    }

    public async Task<MediaSource> AddMediaSourceAsync(MediaSource mediaSource)
    {
        await _dbContext.MediaSources.AddAsync(mediaSource);
        await _dbContext.SaveChangesAsync();
        
        return mediaSource;
    }
}
