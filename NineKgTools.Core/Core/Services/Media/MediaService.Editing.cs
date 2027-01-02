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
    private readonly string _content;
    private readonly int[] _originalFavorites;

    /// <summary>草稿里有还没保存的修改。收藏单独看 <see cref="FavoritesChanged"/>，相关作品和入口文件是即时保存的，都不算在内。</summary>
    public bool HasChanges => _content != Content;

    /// <summary>草稿此刻的内容。保存前后各取一次，就知道保存期间有没有又改过。</summary>
    public string Content => MediaFields.Fingerprint(Draft);

    /// <summary>保存期间草稿又有改动时告诉用户的话。</summary>
    public const string ChangedWhileSaving = "已经保存。保存期间又有新的修改还没有保存，请核对后再保存一次。";

    // Web 收藏选择器即时写入，桌面端则允许在草稿里改收藏。未编辑时保留数据库中的最新值。
    public bool FavoritesChanged => !_originalFavorites.SequenceEqual(Draft.Favorites.Select(f => f.Id).Order());

    internal MediaEdit(EntityEntry<MediaBase> entry)
    {
        Draft = entry.Entity;
        Id = Draft.Id;
        _original = Snapshot(entry);
        _content = MediaFields.Fingerprint(Draft);
        _originalFavorites = Draft.Favorites.Select(f => f.Id).Order().ToArray();
    }

    private MediaEdit(MediaBase draft, MediaEdit saved) => (Draft, Id, _original, _content, _originalFavorites) =
        (draft, saved.Id, saved._original, saved._content, saved._originalFavorites);

    /// <summary>接着编辑同一份草稿，以刚保存的版本为准比较和核对。用于保存期间草稿又有改动的时候，那些改动不能被保存的结果盖掉。</summary>
    public MediaEdit ContinueFrom(MediaEdit saved)
    {
        // 没有在草稿里改过收藏时跟上最新的。另一个窗口可能刚改过，留着旧的，下次保存会把它改回去。
        if (!FavoritesChanged) Draft.Favorites = [.. saved.Draft.Favorites];
        return new MediaEdit(Draft, saved);
    }

    internal bool Matches(EntityEntry<MediaBase> current) =>
        Draft.Id == Id && Draft.GetType() == current.Entity.GetType() && _original == Snapshot(current)
        && (!FavoritesChanged || _originalFavorites.SequenceEqual(current.Entity.Favorites.Select(f => f.Id).Order()));

    // 标量含分类、社团、海报等外键。多对多只比较成员 ID，避免 EF 返回顺序造成误报。
    // 相关媒体、来源入口和打开时间有独立写入入口，大小由监控按磁盘上的更新，保存详情时不覆盖。
    internal static string Snapshot(EntityEntry<MediaBase> entry)
    {
        var media = entry.Entity;
        return JsonSerializer.Serialize(new
        {
            Values = entry.Properties.Where(p => p.Metadata.Name is not (nameof(MediaBase.LastOpenDate) or nameof(MediaBase.Size)))
                // SQLite 的 DateTime 列不保存 Kind。按原始刻度比较，避免本地日期回读后误报冲突。链接存的是规范的写法，站点给的可能不是。
                .ToDictionary(p => p.Metadata.Name, p => p.CurrentValue switch { DateTime date => date.Ticks, IEnumerable<Uri> links => links.Select(link => link.AbsoluteUri), var value => value }),
            Tags = media.Tags.Select(t => t.Id).Order(),
            Pictures = media.Pictures.Select(i => i.Id).Order(),
            // 站点把同一个人、同一家社团列了两遍的，库里只有一条关联
            Makers = (media as VideoMedia)?.Makers?.Select(m => m.Id).Distinct().Order(),
            Roles = CreatorRoles(entry).ToDictionary(r => r.Metadata.Name, r => CreatorIds(r).Distinct().Order())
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

    /// <param name="written">写进数据库后，带着保存的结果调用。之后还要更新搜索索引，可能要等网络，见 <see cref="UntilWritten"/>。</param>
    public static Task<MediaEdit> SaveEditAsync(this ScopedOperation<MediaService> services, MediaEdit edit, Action<MediaEdit>? written = null) =>
        services.RunAsync(service => service.ApplyDraftAsync(edit, written));
}

public partial class MediaService
{
    internal async Task<MediaEdit?> ReadDraftAsync(int id)
    {
        var media = await GetMediaAsync(id);
        return media == null ? null : new MediaEdit(_dbContext.Entry(media));
    }

    internal async Task<MediaEdit> ApplyDraftAsync(MediaEdit edit, Action<MediaEdit>? written = null)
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
                var poster = await _imageService.ResolveSharedAsync(draft.Poster);
                var pictures = await _imageService.ResolveGalleryAsync(draft.Pictures, edit.Id);

                // 在改动任何职责（包括文本作者外键）之前，区分直接建立的关联。
                var independent = MediaEdit.IndependentCreators(entry).ToArray();
                var kept = (current.LastOpenDate, current.Size);
                entry.CurrentValues.SetValues(draft);
                (current.LastOpenDate, current.Size) = kept;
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

        await _imageService.StoreDeferredImagesAsync(allowNetwork: false);
        return await FinishAsync(current, written);
    }

    // 内容已经写好，先把结果交出去，再更新搜索索引
    private async Task<MediaEdit> FinishAsync(MediaBase current, Action<MediaEdit>? written)
    {
        var saved = new MediaEdit(_dbContext.Entry(current));
        _dbContext.ChangeTracker.Clear(); // 界面拿到之后马上可能接着编辑，不能再由这里带进数据库
        written?.Invoke(saved);
        await _index.AfterCommitAsync(saved.Id);
        return saved;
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
