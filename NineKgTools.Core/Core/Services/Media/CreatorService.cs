using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Services.Images;
using Microsoft.EntityFrameworkCore;
using X.PagedList;
using X.PagedList.Extensions;

namespace NineKgTools.Core.Services.Media;

public class CreatorService
{
    private readonly MediaDbContext _dbContext;
    private readonly ImageService _imageService;

    public CreatorService(MediaDbContext dbContext, ImageService imageService)
    {
        _dbContext = dbContext;
        _imageService = imageService;
    }

    // 已有记录的别名里含有传入的名字时视为同一对象，合并后留下的旧名字因此不会再建出重复记录。
    // 双方别名有交集时沿用原有的匹配规则。
    private static int? MatchAlias(IEnumerable<(int Id, List<string> Aliases)> known, string name, List<string> aliases)
    {
        var candidates = known.ToList();
        if (!string.IsNullOrEmpty(name) && candidates.FirstOrDefault(k => k.Aliases.Contains(name)) is { Id: > 0 } byName)
            return byName.Id;
        var shared = candidates.FirstOrDefault(k => k.Aliases.Any(a => !string.IsNullOrEmpty(a) && aliases.Contains(a)));
        return shared.Id > 0 ? shared.Id : null;
    }

    /// <summary>入库时会沿用的已有记录：名称优先，其次是已维护的别名。没有时返回 null。只读取。</summary>
    internal async Task<Circle?> FindExistingAsync(Circle circle)
    {
        var named = await _dbContext.Circles.Include(c => c.Avatar).FirstOrDefaultAsync(c => c.Name == circle.Name);
        if (named != null) return named;
        var known = await _dbContext.Circles.AsNoTracking().OrderBy(c => c.Id)
            .Select(c => new { c.Id, c.AliasNames }).ToListAsync();
        return MatchAlias(known.Select(c => (c.Id, c.AliasNames)), circle.Name, circle.AliasNames) is int id
            ? await _dbContext.Circles.Include(c => c.Avatar).FirstAsync(c => c.Id == id)
            : null;
    }

    /// <inheritdoc cref="FindExistingAsync(Circle)"/>
    internal async Task<Creator?> FindExistingAsync(Creator creator)
    {
        var named = await _dbContext.Creators.Include(c => c.Avatar)
            .FirstOrDefaultAsync(c => creator.Name == c.Name && !string.IsNullOrEmpty(creator.Name));
        if (named != null) return named;
        var known = await _dbContext.Creators.AsNoTracking().OrderBy(c => c.Id)
            .Select(c => new { c.Id, c.AliasNames }).ToListAsync();
        return MatchAlias(known.Select(c => (c.Id, c.AliasNames)), creator.Name, creator.AliasNames) is int id
            ? await _dbContext.Creators.Include(c => c.Avatar).FirstAsync(c => c.Id == id)
            : null;
    }

    private async Task SaveChangesAsync()
    {
        await _dbContext.SaveChangesAsync();
        if (_dbContext.Database.CurrentTransaction != null) return;
        await _imageService.StoreDeferredImagesAsync(allowNetwork: true);
    }

    public async Task<Circle?> GetCircleAsync(int circleId)
    {
        return await _dbContext.Circles
            .Include(c => c.Avatar)
            .Include(c => c.Medias)
            .ThenInclude(m => m.Poster)
            .FirstOrDefaultAsync(c => c.Id == circleId);
    }

    // 另一个窗口可能已经把它删除或合并。不能当作保存成功，用户填写的内容还要留着。
    private const string CircleGone = "这个社团已经被删除，没有保存。", CreatorGone = "这个创作者已经被删除或合并，没有保存。";

    /// <summary>保存社团资料，只写用户改过的内容。</summary>
    /// <param name="shown">页面打开时的内容。</param>
    public async Task FindAndUpdateCircleAsync(Circle edited, Circle shown)
    {
        var circle = await _dbContext.Circles.FindAsync(shown.Id) ?? throw new MediaConflictException(CircleGone);
        if (edited.Avatar != shown.Avatar) edited.Avatar = await _imageService.ResolveSharedAsync(edited.Avatar);
        circle.Update(edited, shown);
        await SaveChangesAsync();
    }

    /// <summary>
    /// 获取或者插入一个GameCircle
    /// </summary>
    /// <returns></returns>
    public async Task<Circle> AddOrUpdateCircle(Circle circle)
    {
        var dbGameCircle = await FindExistingAsync(circle);
        circle.Avatar = await _imageService.ResolveSharedAsync(circle.Avatar);
        if (dbGameCircle != null)
        {
            dbGameCircle.Merge(circle);
            circle = dbGameCircle;
        }
        else
        {
            _dbContext.Circles.Add(circle);
        }

        await SaveChangesAsync();
        return circle;
    }

    public async Task<List<Circle>> AddOrUpdateCircles(List<Circle> circles)
    {
        var dbCircles = new List<Circle>();
        foreach (var circle in circles)
        {
            var dbCircle = await AddOrUpdateCircle(circle);
            dbCircles.Add(dbCircle);
        }

        return dbCircles.ToList();
    }

    /// <summary>
    /// 获取或者插入一个Creator
    /// </summary>
    /// <returns>与数据库数据一致的Creator</returns>
    public async Task<Creator> AddOrUpdateCreator(Creator creator)
    {
        var dbGameCreator = await FindExistingAsync(creator);
        creator.Avatar = await _imageService.ResolveSharedAsync(creator.Avatar);
        if (dbGameCreator != null)
        {
            dbGameCreator.Merge(creator);
            creator = dbGameCreator;
        }
        else
        {
            _dbContext.Creators.Add(creator);
        }

        await SaveChangesAsync();
        return creator;
    }

    public async Task<List<Creator>> AddOrUpdateCreators(List<Creator> creators)
    {
        var dbCreators = new List<Creator>();
        foreach (var creator in creators)
        {
            var dbCreator = await AddOrUpdateCreator(creator);
            dbCreators.Add(dbCreator);
        }

        return dbCreators;
    }

    /// <summary>
    /// 根据ID获取Creator信息
    /// </summary>
    /// <param name="creatorId">Creator的ID</param>
    /// <returns>Creator信息，包含头像</returns>
    public async Task<Creator?> GetCreatorAsync(int creatorId)
    {
        return await _dbContext.Creators
            .Include(c => c.Avatar)
            .FirstOrDefaultAsync(c => c.Id == creatorId);
    }

    /// <summary>保存创作者资料，只写用户改过的内容。</summary>
    /// <param name="shown">页面打开时的内容。</param>
    public async Task FindAndUpdateCreatorAsync(Creator edited, Creator shown)
    {
        var creator = await _dbContext.Creators.FindAsync(shown.Id) ?? throw new MediaConflictException(CreatorGone);
        if (edited.Avatar != shown.Avatar) edited.Avatar = await _imageService.ResolveSharedAsync(edited.Avatar);
        creator.Update(edited, shown);
        await SaveChangesAsync();
    }

    /// <summary>
    /// 获取Creator关联的所有媒体作品
    /// 使用统一的 Creator-Media 多对多关系进行查询
    /// </summary>
    /// <param name="creatorId">Creator的ID</param>
    /// <returns>关联的媒体作品列表，按发售日期降序排列</returns>
    public async Task<List<MediaBase>> GetCreatorMediasAsync(int creatorId)
    {
        // 通过新的统一多对多关系查询，一次查询即可获取所有关联媒体
        var creator = await _dbContext.Creators
            .AsNoTracking()
            .Include(c => c.Medias)
                .ThenInclude(m => m.Poster)
            .Include(c => c.Medias)
                .ThenInclude(m => m.Category)
            .FirstOrDefaultAsync(c => c.Id == creatorId);

        if (creator == null || creator.Medias == null)
        {
            return new List<MediaBase>();
        }

        // 按发售日期降序排列
        return creator.Medias
            .OrderByDescending(m => m.ReleaseDate)
            .ToList();
    }

    /// <summary>
    /// 获取所有Creator
    /// </summary>
    /// <returns>所有Creator列表</returns>
    public async Task<List<Creator>> GetAllCreatorsAsync()
    {
        return await _dbContext.Creators
            .AsNoTracking()
            .Include(c => c.Avatar)
            .OrderBy(c => c.Name)
            .ToListAsync();
    }

    /// <summary>
    /// 搜索Creator (按名称和别名)
    /// </summary>
    /// <param name="searchTerm">搜索关键词</param>
    /// <param name="maxResults">最大结果数</param>
    /// <returns>匹配的Creator列表</returns>
    public async Task<List<Creator>> SearchCreatorsByNameAsync(string searchTerm, int maxResults = 50)
    {
        if (string.IsNullOrWhiteSpace(searchTerm))
        {
            return await GetAllCreatorsAsync();
        }

        var allCreators = await _dbContext.Creators
            .AsNoTracking()
            .Include(c => c.Avatar)
            .ToListAsync();

        // 在内存中进行名称和别名的模糊匹配
        return allCreators
            .Where(c => c.Name.Contains(searchTerm, StringComparison.OrdinalIgnoreCase) ||
                        c.AliasNames.Any(alias => alias.Contains(searchTerm, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(c => c.Name)
            .Take(maxResults)
            .ToList();
    }

    /// <summary>
    /// 创建新Creator (仅需名称)
    /// </summary>
    /// <param name="name">Creator名称</param>
    /// <param name="types">Creator类型列表</param>
    /// <returns>创建的Creator</returns>
    public async Task<Creator> CreateCreatorAsync(string name, List<CreatorType>? types = null)
    {
        var creator = new Creator
        {
            Name = name,
            Types = types ?? new List<CreatorType>()
        };

        await _dbContext.Creators.AddAsync(creator);
        await SaveChangesAsync();

        return creator;
    }

    /// <summary>
    /// 更新Creator关联的媒体作品列表（直接管理多对多关联表，不触发SyncCreators拦截器）。
    /// 只改这次加入和移除的，别处刚建立的关联不受影响。
    /// </summary>
    public async Task UpdateCreatorMediasAsync(int creatorId, IReadOnlyCollection<int> add, IReadOnlyCollection<int> remove)
    {
        var creator = await _dbContext.Creators
            .Include(c => c.Medias)
            .FirstOrDefaultAsync(c => c.Id == creatorId);

        if (creator == null) throw new MediaConflictException(CreatorGone);

        var added = await _dbContext.Medias.Where(m => add.Contains(m.Id)).ToListAsync();
        creator.Medias.AddRange(added.Except(creator.Medias));
        creator.Medias.RemoveAll(m => remove.Contains(m.Id));

        await SaveChangesAsync();
    }

    /// <summary>
    /// 获取Creator总数
    /// </summary>
    /// <returns>Creator总数</returns>
    public async Task<int> GetCreatorCountAsync()
    {
        return await _dbContext.Creators.CountAsync();
    }

    /// <summary>
    /// 分页查询 Creator，支持搜索词 + 类型筛选。
    /// 搜索涉及别名匹配（JSON 列存储），无法纯 SQL 完成，
    /// 因此先在内存中做模糊匹配再用 X.PagedList 截取页面。
    /// </summary>
    public async Task<IPagedList<Creator>> GetPagedCreatorsAsync(
        int pageNumber, int pageSize,
        string? searchTerm = null,
        CreatorType? filterType = null)
    {
        var allCreators = await _dbContext.Creators
            .AsNoTracking()
            .Include(c => c.Avatar)
            .ToListAsync();

        IEnumerable<Creator> filtered = allCreators;

        if (!string.IsNullOrWhiteSpace(searchTerm))
        {
            filtered = filtered.Where(c =>
                c.Name.Contains(searchTerm, StringComparison.OrdinalIgnoreCase) ||
                c.AliasNames.Any(alias => alias.Contains(searchTerm, StringComparison.OrdinalIgnoreCase)));
        }

        if (filterType.HasValue)
        {
            filtered = filtered.Where(c => c.Types.Contains(filterType.Value));
        }

        return filtered.OrderBy(c => c.Name).ToPagedList(pageNumber, pageSize);
    }

    /// <summary>
    /// 按类型筛选Creator
    /// </summary>
    /// <param name="type">Creator类型</param>
    /// <returns>匹配类型的Creator列表</returns>
    public async Task<List<Creator>> GetCreatorsByTypeAsync(CreatorType type)
    {
        var allCreators = await _dbContext.Creators
            .AsNoTracking()
            .Include(c => c.Avatar)
            .ToListAsync();

        return allCreators
            .Where(c => c.Types.Contains(type))
            .OrderBy(c => c.Name)
            .ToList();
    }

    /// <summary>
    /// 把一位创作者并入另一位：作品关联、各类型的职责和文本作者全部转给目标，再删除被合并的记录。
    /// </summary>
    public async Task MergeCreatorsAsync(int sourceId, int targetId, CancellationToken ct = default)
    {
        if (sourceId == targetId) throw new MediaConflictException("不能把创作者合并到自身。");
        await using var transaction = await _dbContext.Database.BeginTransactionAsync(ct);
        var source = await _dbContext.Creators.Include(c => c.Avatar).SingleOrDefaultAsync(c => c.Id == sourceId, ct);
        var target = await _dbContext.Creators.Include(c => c.Avatar).SingleOrDefaultAsync(c => c.Id == targetId, ct);
        if (source == null || target == null)
            throw new MediaConflictException("创作者已被删除或合并，请刷新后重试。");

        // 表名和列名取自模型：通用关联表、每种媒体各自的职责表，以及文本作者列。
        // 拼进 SQL 的只有这些来自模型的标识符，两个 ID 仍然以参数传入。
#pragma warning disable EF1002
        var creators = _dbContext.Model.FindEntityType(typeof(Creator))!;
        foreach (var reference in creators.GetReferencingForeignKeys())
        {
            var table = reference.DeclaringEntityType.GetTableName();
            var column = reference.Properties.Single().GetColumnName();
            var isLink = reference.DeclaringEntityType.FindPrimaryKey()!.Properties.Contains(reference.Properties.Single());
            if (isLink)
            {
                // 双方已在同一作品担任同一职责时保留目标的那一行。
                await _dbContext.Database.ExecuteSqlRawAsync(
                    $"UPDATE OR IGNORE \"{table}\" SET \"{column}\" = {{0}} WHERE \"{column}\" = {{1}}",
                    [targetId, sourceId], ct);
                await _dbContext.Database.ExecuteSqlRawAsync(
                    $"DELETE FROM \"{table}\" WHERE \"{column}\" = {{0}}", [sourceId], ct);
            }
            else
            {
                await _dbContext.Database.ExecuteSqlRawAsync(
                    $"UPDATE \"{table}\" SET \"{column}\" = {{0}} WHERE \"{column}\" = {{1}}",
                    [targetId, sourceId], ct);
            }
        }
#pragma warning restore EF1002

        target.Merge(source);
        _dbContext.Creators.Remove(source);
        await _dbContext.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    /// <summary>
    /// 删除Creator
    /// </summary>
    /// <param name="creatorId">Creator的ID</param>
    public async Task DeleteCreatorAsync(int creatorId)
    {
        var creator = await _dbContext.Creators.FindAsync(creatorId);
        if (creator != null) await DeleteAsync(creator, creatorId);
    }

    // 作品上直接记着编号的列（社团、文本作者）要先清空，不然数据库拒绝删除。关联表里的行会跟着删除。
    private async Task DeleteAsync(object entity, int id)
    {
        await using var transaction = await _dbContext.Database.BeginTransactionAsync();
        foreach (var reference in _dbContext.Entry(entity).Metadata.GetReferencingForeignKeys().Where(key => !key.IsRequired))
        {
            var column = reference.Properties.Single().GetColumnName();
#pragma warning disable EF1002 // 拼进 SQL 的只有来自模型的表名和列名
            await _dbContext.Database.ExecuteSqlRawAsync(
                $"UPDATE \"{reference.DeclaringEntityType.GetTableName()}\" SET \"{column}\" = NULL WHERE \"{column}\" = {{0}}", id);
#pragma warning restore EF1002
        }
        _dbContext.Remove(entity);
        await SaveChangesAsync();
        await transaction.CommitAsync();
    }

    // ===== Circle 管理方法 =====

    /// <summary>
    /// 获取所有 Circle
    /// </summary>
    public async Task<List<Circle>> GetAllCirclesAsync()
    {
        return await _dbContext.Circles
            .AsNoTracking()
            .Include(c => c.Avatar)
            .OrderBy(c => c.Name)
            .ToListAsync();
    }

    /// <summary>
    /// 按名称/别名搜索 Circle
    /// </summary>
    public async Task<List<Circle>> SearchCirclesByNameAsync(string searchTerm, int maxResults = 50)
    {
        if (string.IsNullOrWhiteSpace(searchTerm))
        {
            return await GetAllCirclesAsync();
        }

        var allCircles = await _dbContext.Circles
            .AsNoTracking()
            .Include(c => c.Avatar)
            .ToListAsync();

        return allCircles
            .Where(c => c.Name.Contains(searchTerm, StringComparison.OrdinalIgnoreCase) ||
                        c.AliasNames.Any(alias => alias.Contains(searchTerm, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(c => c.Name)
            .Take(maxResults)
            .ToList();
    }

    /// <summary>
    /// 创建新 Circle（仅需名称）
    /// </summary>
    public async Task<Circle> CreateCircleAsync(string name)
    {
        var circle = new Circle { Name = name };
        await _dbContext.Circles.AddAsync(circle);
        await SaveChangesAsync();
        return circle;
    }

    /// <summary>
    /// 获取 Circle 总数
    /// </summary>
    public async Task<int> GetCircleCountAsync()
    {
        return await _dbContext.Circles.CountAsync();
    }

    /// <summary>
    /// 分页查询 Circle，支持搜索词。别名匹配走内存，和 Creator 同一模式。
    /// </summary>
    public async Task<IPagedList<Circle>> GetPagedCirclesAsync(
        int pageNumber, int pageSize,
        string? searchTerm = null)
    {
        var allCircles = await _dbContext.Circles
            .AsNoTracking()
            .Include(c => c.Avatar)
            .ToListAsync();

        IEnumerable<Circle> filtered = allCircles;

        if (!string.IsNullOrWhiteSpace(searchTerm))
        {
            filtered = filtered.Where(c =>
                c.Name.Contains(searchTerm, StringComparison.OrdinalIgnoreCase) ||
                c.AliasNames.Any(alias => alias.Contains(searchTerm, StringComparison.OrdinalIgnoreCase)));
        }

        return filtered.OrderBy(c => c.Name).ToPagedList(pageNumber, pageSize);
    }

    /// <summary>
    /// 删除 Circle
    /// </summary>
    public async Task DeleteCircleAsync(int circleId)
    {
        var circle = await _dbContext.Circles.FindAsync(circleId);
        if (circle != null) await DeleteAsync(circle, circleId);
    }

    /// <summary>
    /// 获取 Circle 关联的所有媒体作品
    /// </summary>
    public async Task<List<MediaBase>> GetCircleMediasAsync(int circleId)
    {
        var circle = await _dbContext.Circles
            .AsNoTracking()
            .Include(c => c.Medias)
                .ThenInclude(m => m.Poster)
            .Include(c => c.Medias)
                .ThenInclude(m => m.Category)
            .FirstOrDefaultAsync(c => c.Id == circleId);

        if (circle == null || circle.Medias == null)
        {
            return new List<MediaBase>();
        }

        return circle.Medias
            .OrderByDescending(m => m.ReleaseDate)
            .ToList();
    }

    /// <summary>
    /// 更新 Circle 关联媒体作品列表。只改这次加入和移除的，别处刚建立的关联不受影响。
    /// </summary>
    public async Task UpdateCircleMediasAsync(int circleId, IReadOnlyCollection<int> add, IReadOnlyCollection<int> remove)
    {
        var circle = await _dbContext.Circles
            .Include(c => c.Medias)
            .FirstOrDefaultAsync(c => c.Id == circleId);

        if (circle == null) throw new MediaConflictException(CircleGone);

        var added = await _dbContext.Medias.Where(m => add.Contains(m.Id)).ToListAsync();
        circle.Medias.AddRange(added.Except(circle.Medias));
        circle.Medias.RemoveAll(m => remove.Contains(m.Id));

        await SaveChangesAsync();
    }
}