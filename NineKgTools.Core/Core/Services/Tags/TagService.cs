using System.Collections.Immutable;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models;
using NineKgTools.Core.Models.Tags;
using Microsoft.EntityFrameworkCore;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Vectors;
using Serilog;

namespace NineKgTools.Core.Services.Tags;

public sealed class TagService(MediaDbContext context, TagMatchingService matching, TagVectorIndex vectors)
{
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
        await context.SaveChangesAsync();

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
        await context.SaveChangesAsync();
        
        Log.Information("删除顶层标签：{TopTagName}", topTag.Name);
    }

    /// <summary>
    /// 更新一个顶层标签
    /// </summary>
    public async Task UpdateTopTagAsync(TopTag topTag)
    {
        var dbTopTag = await context.TopTags.FindAsync(topTag.Id)
            ?? throw new MediaConflictException("这个分组已经被删除，没有保存。");
        dbTopTag.Name = topTag.Name;

        await context.SaveChangesAsync();

        Log.Information("更新顶层标签：{TopTagName}", topTag.Name);
    }

    /// <summary>
    /// 添加一个标签
    /// </summary>
    /// <param name="tag">需要新增标签</param>
    /// <param name="written">见 <see cref="UpdateTagAsync"/>。</param>
    public async Task<Tag> AddTagAsync(Tag tag, Action? written = null)
    {
        // 找到对应的数据库顶层标签
        var dbTopTag = await context.TopTags.FindAsync(tag.TopTag.Id)
            ?? throw new MediaConflictException($"分组“{tag.TopTag.Name}”已经被删除，没有添加标签。");
        tag.TopTag = dbTopTag;

        await context.Tags.AddAsync(tag);
        await context.SaveChangesAsync();
        written?.Invoke();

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
        await context.SaveChangesAsync();
        await vectors.AfterDeleteAsync(tag.Id);

        Log.Information("删除标签：{TagName}", tag.Name);
    }

    /// <summary>保存标签，只写用户改过的内容。</summary>
    /// <param name="shown">页面打开时的内容。</param>
    /// <param name="written">写进数据库后调用。之后还要更新搜索索引，可能要等网络，见 <see cref="UntilWritten"/>。</param>
    public async Task UpdateTagAsync(Tag edited, Tag shown, Action? written = null)
    {
        var tag = await context.Tags.FindAsync(shown.Id)
            ?? throw new MediaConflictException("这个标签已经被删除，没有保存。");
        tag.Name = Edited.Text(tag.Name, shown.Name, edited.Name)!;
        tag.Description = Edited.Text(tag.Description, shown.Description, edited.Description);
        if (edited.TopTag.Id != shown.TopTag.Id)
            tag.TopTag = await context.TopTags.FindAsync(edited.TopTag.Id)
                ?? throw new MediaConflictException("标签所在的分组已经被删除，没有保存。");

        await context.SaveChangesAsync();
        written?.Invoke();

        await vectors.AfterCommitAsync(tag.Id);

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
