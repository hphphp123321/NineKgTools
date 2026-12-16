using NineKgTools.Core.Models.Favorites;
using NineKgTools.Core.Models.Media;

namespace NineKgTools.Core.Services.Media.QueryParameters;

public enum MediaSortOption
{
    IdAsc,
    IdDesc,
    TitleAsc,
    TitleDesc,
    SizeAsc,
    SizeDesc,
    ReleaseDateAsc,
    ReleaseDateDesc,
    StoreDateAsc,
    StoreDateDesc,
    LastOpenDateAsc,
    LastOpenDateDesc,
    RatingAsc,
    RatingDesc,
    FavoriteTimeAsc,
    FavoriteTimeDesc
}

/// <summary>
/// 媒体排序规范。
///
/// FavoriteTimeAsc / FavoriteTimeDesc（按收藏时间排序）需要访问 MediaFavorite 连接表，
/// 调用方（MediaService.GetPagedMediaList）通过构造函数传入 <paramref name="favoriteLinks"/>
/// （即 dbContext.MediaFavorites）；若同时传入 <paramref name="favoriteNames"/>，
/// 则只取这些收藏夹内的收藏时间（多个收藏夹取最新一次）。未提供 favoriteLinks 时回退按 Id 排序。
/// </summary>
public class MediaSortSpecification(
    MediaSortOption sortOption,
    IQueryable<MediaFavorite>? favoriteLinks = null,
    List<string>? favoriteNames = null) : ISpecification<MediaBase>
{
    public IQueryable<MediaBase> Apply(IQueryable<MediaBase> query)
    {
        var ordered = sortOption switch
        {
            MediaSortOption.IdAsc => query.OrderBy(m => m.Id),
            MediaSortOption.IdDesc => query.OrderByDescending(m => m.Id),
            MediaSortOption.TitleAsc => query.OrderBy(m => m.Title),
            MediaSortOption.TitleDesc => query.OrderByDescending(m => m.Title),
            MediaSortOption.SizeAsc => query.OrderBy(m => m.Size),
            MediaSortOption.SizeDesc => query.OrderByDescending(m => m.Size),
            MediaSortOption.ReleaseDateAsc => query.OrderBy(m => m.ReleaseDate),
            MediaSortOption.ReleaseDateDesc => query.OrderByDescending(m => m.ReleaseDate),
            MediaSortOption.StoreDateAsc => query.OrderBy(m => m.StoreDate),
            MediaSortOption.StoreDateDesc => query.OrderByDescending(m => m.StoreDate),
            MediaSortOption.LastOpenDateAsc => query.OrderBy(m => m.LastOpenDate),
            MediaSortOption.LastOpenDateDesc => query.OrderByDescending(m => m.LastOpenDate),
            MediaSortOption.RatingAsc => query.OrderBy(m => m.Rating),
            MediaSortOption.RatingDesc => query.OrderByDescending(m => m.Rating),
            MediaSortOption.FavoriteTimeAsc or MediaSortOption.FavoriteTimeDesc => ApplyFavoriteTimeSort(query),
            _ => query.OrderBy(m => m.Title)
        };

        // 拆分查询的每条 SQL 必须取到同一页。Id 和 Title 已有唯一约束，其余排序用 Id 打破平局。
        return sortOption is MediaSortOption.IdAsc or MediaSortOption.IdDesc
            or MediaSortOption.TitleAsc or MediaSortOption.TitleDesc
            ? ordered
            : ordered.ThenBy(m => m.Id);
    }

    /// <summary>
    /// 按收藏时间排序：对每个媒体做关联子查询取其在（指定）收藏夹中最新的 CreatedTime。
    /// 未被收藏的媒体收藏时间为 null——升序排最前、降序排最后（SQLite NULL 排序默认行为）。
    /// </summary>
    private IOrderedQueryable<MediaBase> ApplyFavoriteTimeSort(IQueryable<MediaBase> query)
    {
        if (favoriteLinks == null)
        {
            // 无连接表可查（调用方未传），退化为按 Id 排序保证结果稳定
            return sortOption == MediaSortOption.FavoriteTimeAsc
                ? query.OrderBy(m => m.Id)
                : query.OrderByDescending(m => m.Id);
        }

        var links = favoriteLinks;
        if (favoriteNames is { Count: > 0 })
        {
            links = links.Where(mf => favoriteNames.Contains(mf.Favorite.Name));
        }

        return sortOption == MediaSortOption.FavoriteTimeAsc
            ? query.OrderBy(m => links
                .Where(mf => mf.MediaBaseId == m.Id)
                .Max(mf => (DateTime?)mf.CreatedTime))
            : query.OrderByDescending(m => links
                .Where(mf => mf.MediaBaseId == m.Id)
                .Max(mf => (DateTime?)mf.CreatedTime));
    }
}
