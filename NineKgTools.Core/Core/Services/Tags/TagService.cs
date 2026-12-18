using System.Collections.Immutable;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Tags;
using Microsoft.EntityFrameworkCore;
using NineKgTools.Core.Services.Search;
using NineKgTools.Core.Services.Vectors;
using Serilog;

namespace NineKgTools.Core.Services.Tags;

public sealed class TagService(MediaDbContext context, TagMatchingService matching, TagVectorIndex vectors,
    SearchCacheManager searches)
{
    private async Task SaveChangesAsync()
    {
        // 媒体入库事务由外层在提交后统一失效。独立标签编辑在本次保存后生效。
        if (await context.SaveChangesAsync() > 0 && context.Database.CurrentTransaction == null)
            searches.ClearAll();
    }

    public async Task<List<Tag>> GetByIdsAsync(IEnumerable<int> ids)
    {
        var keys = ids.ToArray();
        var tags = await context.Tags.AsNoTracking().Where(t => keys.Contains(t.Id))
            .ToDictionaryAsync(t => t.Id);
        return keys.Where(tags.ContainsKey).Select(id => tags[id]).ToList();
    }

    public Tag? GetTagById(int id)
    {
        return context.Tags
            .Include(t => t.Medias)
            .Include(t => t.TopTag)
            .FirstOrDefault(x => x.Id == id);
    }
    
    /// <summary>
    /// 获取所有的顶级标签复制体，不包含标签以及相关媒体
    /// </summary>
    public async Task<List<TopTag>> GetCopiedTopTagsAsync()
    {
        var topTags = await context.TopTags.ToListAsync();
        return topTags.Copy();
    }
    
    /// <summary>
    /// 获取一个顶级标签包含的标签以及相关媒体
    /// </summary>
    /// <param name="topTagId"></param>
    /// <returns></returns>
    public async Task<List<Tag>> GetTagsByTopTagIdAsync(int topTagId)
    {
        var topTag = await context.TopTags
            .Include(t => t.Tags)
            .ThenInclude(t => t.Medias)
            .FirstOrDefaultAsync(t => t.Id == topTagId);
        
        return topTag == null ? [] : topTag.Tags;
    }
    
    /// <summary>
    /// 添加一个新的顶层标签
    /// </summary>
    public async Task<TopTag> AddTopTagAsync(TopTag topTag)
    {
        await context.TopTags.AddAsync(topTag);
        await SaveChangesAsync();

        Log.Information("添加新的顶层标签：{TopTagName}", topTag.Name);
        return topTag;
    }

    /// <summary>
    /// 删除一个顶层标签
    /// </summary>
    public async Task RemoveTopTagAsync(TopTag topTag)
    {
        var dbTopTag = await context.TopTags.FindAsync(topTag.Id);
        if (dbTopTag == null)
        {
            Log.Warning("删除顶层标签失败，未找到对应标签：{TopTagName}", topTag.Name);
            return;
        }

        context.TopTags.Remove(dbTopTag);
        await SaveChangesAsync();
        
        Log.Information("删除顶层标签：{TopTagName}", topTag.Name);
    }

    /// <summary>
    /// 更新一个顶层标签
    /// </summary>
    public async Task UpdateTopTagAsync(TopTag topTag)
    {
        var dbTopTag = await context.TopTags.FindAsync(topTag.Id);
        if (dbTopTag == null)
        {
            Log.Warning("更新顶层标签失败，未找到对应标签：{TopTagName}", topTag.Name);
            return;
        }

        dbTopTag.Name = topTag.Name;

        await SaveChangesAsync();

        Log.Information("更新顶层标签：{TopTagName}", topTag.Name);
    }

    /// <summary>
    /// 添加一个标签
    /// </summary>
    /// <param name="tag">需要新增标签</param>
    public async Task<Tag> AddTagAsync(Tag tag)
    {
        // 找到对应的数据库顶层标签
        var dbTopTag = await context.TopTags.FindAsync(tag.TopTag.Id);
        if (dbTopTag == null)
        {
            Log.Warning("添加标签失败，未找到对应的顶层标签：{TopTagName}", tag.TopTag.Name);
            return tag;
        }

        tag.TopTag = dbTopTag;

        await context.Tags.AddAsync(tag);
        await SaveChangesAsync();

        await vectors.AfterCommitAsync(tag.Id);

        Log.Information("在顶层标签{TopTagName}下添加新的标签：{TagName}", dbTopTag.Name, tag.Name);
        return tag;
    }

    /// <summary>
    /// 删除一个标签
    /// </summary>
    public async Task RemoveTagAsync(Tag tag)
    {
        var dbTag = await context.Tags.FindAsync(tag.Id);
        if (dbTag == null)
        {
            Log.Warning("删除标签失败，未找到对应标签：{TagName}", tag.Name);
            return;
        }

        context.Tags.Remove(dbTag);
        await SaveChangesAsync();
        await vectors.AfterDeleteAsync(tag.Id);

        Log.Information("删除标签：{TagName}", tag.Name);
    }

    public async Task UpdateTagAsync(Tag tag)
    {
        var dbTag = await context.Tags.FindAsync(tag.Id);
        if (dbTag == null)
        {
            Log.Warning("更新标签失败，未找到对应标签：{TagName}", tag.Name);
            return;
        }

        var parent = await context.TopTags.FindAsync(tag.TopTag.Id)
            ?? throw new InvalidOperationException("顶层标签已被删除，请刷新后重试。");
        dbTag.Name = tag.Name;
        dbTag.Description = tag.Description;
        dbTag.TopTag = parent;

        await SaveChangesAsync();

        await vectors.AfterCommitAsync(dbTag.Id);

        Log.Information("更新标签：{TagName}", tag.Name);
    }

    /// <summary>
    /// 找到数据库中的标签
    /// </summary>
    /// <param name="tags"></param>
    public async Task<List<Tag>> FindTagsAsync(List<Tag> tags)
    {
        var names = tags.Select(t => t.Name).Distinct().ToArray();
        if (names.Length == 0) return [];
        var matches = await context.Tags.Include(t => t.TopTag)
            .Where(t => names.Contains(t.Name)).OrderBy(t => t.Id).ToListAsync();
        var byName = matches.ToLookup(t => t.Name);
        return names.Select(name => byName[name].FirstOrDefault()).OfType<Tag>().ToList();
    }

    public async Task<Tag?> FindTagAsync(Tag tag)
    {
        // 从数据库中查找
        var dbTag = await context.Tags
            .Include(t => t.TopTag)
        .FirstOrDefaultAsync(t => t.Name == tag.Name);

        return dbTag;
    }

    /// <summary>
    /// 获取所有标签，支持按名称搜索过滤
    /// </summary>
    /// <param name="searchTerm">搜索关键词，为空时返回所有标签</param>
    /// <returns>标签列表</returns>
    public async Task<List<Tag>> GetAllTagsAsync(string? searchTerm = null)
    {
        var query = context.Tags.Include(t => t.TopTag).AsQueryable();

        if (!string.IsNullOrWhiteSpace(searchTerm))
        {
            query = query.Where(t => t.Name.Contains(searchTerm) || 
                                    (t.Description != null && t.Description.Contains(searchTerm)));
        }

        return await query.OrderBy(t => t.TopTag.Name).ThenBy(t => t.Name).ToListAsync();
    }

    /// <summary>
    /// 获取媒体的所有标签，包括顶层标签信息
    /// </summary>
    /// <param name="mediaId">媒体ID</param>
    /// <returns>标签列表</returns>
    public async Task<List<Tag>> GetMediaTagsAsync(int mediaId)
    {
        return await context.Tags
            .Include(t => t.TopTag)
            .Where(t => t.Medias.Any(m => m.Id == mediaId))
            .OrderBy(t => t.TopTag.Name)
            .ThenBy(t => t.Name)
            .ToListAsync();
    }

    internal async Task<ImmutableArray<WorkTag>> ResolveWorkTagsAsync(
        IEnumerable<string?> names, CancellationToken ct)
    {
        var tags = ImmutableArray.CreateBuilder<WorkTag>();
        foreach (var name in names.OfType<string>().Where(n => !string.IsNullOrWhiteSpace(n))
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var tag = (await matching.FindBestMatchAsync(name))?.Tag;
            if (tag != null) tags.Add(new WorkTag(tag.Name, tag.Description, tag.TopTag?.Name));
        }
        return tags.ToImmutable();
    }
}
