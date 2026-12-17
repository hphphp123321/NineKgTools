using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Favorites;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Text;
using NineKgTools.Core.Models.Media.Video;
using NineKgTools.Core.Models.Tags;

namespace NineKgTools.Core.Services.Media;

/// <summary>只保留界面草稿和读取时的值，不持有 DbContext 或 EntityEntry。</summary>
public sealed class MediaEdit
{
    public MediaBase Draft { get; }
    internal int Id { get; }
    private readonly string _original;
    private readonly int[] _originalFavorites;

    // Web 收藏选择器即时写入，桌面端则允许在草稿里改收藏。未编辑时保留数据库中的最新值。
    internal bool FavoritesChanged => !_originalFavorites.SequenceEqual(Draft.Favorites.Select(f => f.Id).Order());

    internal MediaEdit(EntityEntry<MediaBase> entry)
    {
        Draft = entry.Entity;
        Id = Draft.Id;
        _original = Snapshot(entry);
        _originalFavorites = Draft.Favorites.Select(f => f.Id).Order().ToArray();
    }

    internal bool Matches(EntityEntry<MediaBase> current) =>
        Draft.Id == Id && Draft.GetType() == current.Entity.GetType() && _original == Snapshot(current)
        && (!FavoritesChanged || _originalFavorites.SequenceEqual(current.Entity.Favorites.Select(f => f.Id).Order()));

    // 标量含分类、社团、海报等外键。多对多只比较成员 ID，避免 EF 返回顺序造成误报。
    // 相关媒体、来源入口和打开时间有独立写入入口，保存详情时不覆盖。
    internal static string Snapshot(EntityEntry<MediaBase> entry)
    {
        var media = entry.Entity;
        return JsonSerializer.Serialize(new
        {
            Values = entry.Properties.Where(p => p.Metadata.Name != nameof(MediaBase.LastOpenDate))
                // SQLite 的 DateTime 列不保存 Kind。按原始刻度比较，避免本地日期回读后误报冲突。
                .ToDictionary(p => p.Metadata.Name, p => p.CurrentValue is DateTime date ? date.Ticks : p.CurrentValue),
            Tags = media.Tags.Select(t => t.Id).Order(),
            Pictures = media.Pictures.Select(i => i.Id).Order(),
            Makers = (media as VideoMedia)?.Makers?.Select(m => m.Id).Order(),
            Roles = CreatorRoles(entry).ToDictionary(r => r.Metadata.Name, r => CreatorIds(r).Order())
        });
    }

    internal static IEnumerable<CollectionEntry> CreatorRoles(EntityEntry<MediaBase> entry) =>
        entry.Collections.Where(c => c.Metadata.TargetEntityType.ClrType == typeof(Creator)
            && c.Metadata.Name != nameof(MediaBase.Creators));

    internal static IEnumerable<Creator> IndependentCreators(EntityEntry<MediaBase> entry)
    {
        var roles = CreatorRoles(entry).SelectMany(CreatorIds);
        if (entry.Entity is TextMedia { Author: { } author }) roles = roles.Append(author.Id);
        return entry.Entity.Creators.ExceptBy(roles, c => c.Id);
    }

    internal static IEnumerable<int> CreatorIds(CollectionEntry role) =>
        role.CurrentValue?.Cast<Creator>().Select(c => c.Id) ?? [];
}

/// <summary>读取和提交草稿必须分属两个操作，防止 EF 返回已被界面改写的跟踪对象。</summary>
public static class MediaEditing
{
    public static Task<MediaEdit?> LoadEditAsync(this ScopedOperation<MediaService> services, int id) =>
        services.RunAsync(service => service.ReadDraftAsync(id));

    public static Task<MediaEdit> SaveEditAsync(this ScopedOperation<MediaService> services, MediaEdit edit) =>
        services.RunAsync(service => service.ApplyDraftAsync(edit));
}

public partial class MediaService
{
    internal async Task<MediaEdit?> ReadDraftAsync(int id)
    {
        var media = await GetMediaAsync(id);
        return media == null ? null : new MediaEdit(_dbContext.Entry(media));
    }

    internal async Task<MediaEdit> ApplyDraftAsync(MediaEdit edit)
    {
        var draft = edit.Draft;
        MediaBase current;
        await using (var transaction = await _dbContext.Database.BeginTransactionAsync())
        {
            try
            {
                current = await GetMediaAsync(edit.Id)
                    ?? throw new MediaConflictException("媒体记录已不存在，请刷新后重试。");
                var entry = _dbContext.Entry(current);
                if (!edit.Matches(entry))
                    throw new MediaConflictException("媒体已被其他窗口或任务修改，请刷新后重新编辑。");

                var category = await RequireAsync<Category>(draft.Category.Id);
                if (current.Category.TopCategory != category.TopCategory)
                    throw new MediaConflictException("请退出编辑后使用“转换类型”，已保留原记录。");
                await CheckTitleAsync(draft.Title, edit.Id);

                // 新图只在验证通过后写入。保留原图记录供其他引用使用，孤立图片由缓存清理流程处理。
                var poster = draft.Poster == null ? null : await ResolveImageAsync(draft.Poster, draft.Title);
                var pictures = new List<Image>();
                foreach (var image in draft.Pictures)
                {
                    var picture = await ResolveImageAsync(image, draft.Title);
                    // 附图是一对多关系，复用另一条记录的附图会把原关联移走。
                    var owner = _dbContext.Entry(picture).Property<int?>("MediaId").CurrentValue;
                    if (owner.HasValue && owner.Value != edit.Id)
                        throw new MediaConflictException("图片已属于其他媒体，请移除该图片后重试。");
                    if (!pictures.Contains(picture)) pictures.Add(picture);
                }

                // 在改动任何职责（包括文本作者外键）之前，区分直接建立的关联。
                var independent = MediaEdit.IndependentCreators(entry).ToArray();
                var lastOpened = current.LastOpenDate;
                entry.CurrentValues.SetValues(draft);
                current.LastOpenDate = lastOpened;
                current.Category = category;
                current.Circle = draft.Circle == null ? null : await RequireAsync<Circle>(draft.Circle.Id);
                current.Poster = poster;
                current.Pictures = pictures;
                current.Tags = await ResolveAsync<Tag>(draft.Tags.Select(t => t.Id));
                if (edit.FavoritesChanged)
                    current.Favorites = await ResolveAsync<Favorite>(draft.Favorites.Select(f => f.Id));

                // 五类媒体的创作者职责由现有 EF 导航定义。只写入当前上下文解析的实体。
                var input = _dbContext.Entry(draft);
                foreach (var role in MediaEdit.CreatorRoles(entry))
                    role.CurrentValue = await ResolveAsync<Creator>(MediaEdit.CreatorIds(input.Collection(role.Metadata.Name)));
                if (current is TextMedia text && draft is TextMedia book)
                    text.Author = book.Author == null ? null : await RequireAsync<Creator>(book.Author.Id);
                if (current is VideoMedia video && draft is VideoMedia film)
                    video.Makers = await ResolveAsync<Circle>(film.Makers?.Select(m => m.Id) ?? []);
                current.SyncCreators(independent);

                await _dbContext.SaveChangesAsync();
                await transaction.CommitAsync();
            }
            catch
            {
                _imageService.DiscardDeferredImages();
                _dbContext.ChangeTracker.Clear();
                throw;
            }
        }

        _searchCache.ClearAll();
        await _imageService.StoreDeferredImagesAsync(allowNetwork: false);
        await _index.AfterCommitAsync(current.Id);
        return new MediaEdit(_dbContext.Entry(current));
    }

    private async Task<Image> ResolveImageAsync(Image image, string title)
    {
        if (image.Id != 0) return await RequireAsync<Image>(image.Id);
        var copy = image.Copy();
        copy.Media = null;
        return await _imageService.AddOrFindImageAsync(copy, title)
            ?? throw new MediaConflictException("无法保存图片。");
    }

    private async Task<T> RequireAsync<T>(int id) where T : class =>
        await _dbContext.Set<T>().FindAsync(id)
            ?? throw new MediaConflictException("关联记录已被删除，请刷新后重新编辑。");

    private async Task<List<T>> ResolveAsync<T>(IEnumerable<int> ids) where T : class
    {
        var keys = ids.Distinct().ToArray();
        if (keys.Length == 0) return [];
        var entities = await _dbContext.Set<T>().Where(e => keys.Contains(EF.Property<int>(e, "Id"))).ToListAsync();
        if (entities.Count != keys.Length)
            throw new MediaConflictException("关联记录已被删除，请刷新后重新编辑。");
        return entities;
    }
}
