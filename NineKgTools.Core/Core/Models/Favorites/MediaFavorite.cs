using NineKgTools.Core.Models.Media;

namespace NineKgTools.Core.Models.Favorites;

/// <summary>
/// Media ↔ Favorite 多对多连接实体（带收藏时间 payload）。
/// MediaBase.Favorites / Favorite.Medias 的 skip navigation 仍然可用——
/// 通过 skip navigation 建立关联时 EF 会自动实例化本类，CreatedTime 由初始化器取当前时间。
/// </summary>
public class MediaFavorite
{
    public int MediaBaseId { get; set; }
    public int FavoriteId { get; set; }

    /// <summary>
    /// 收藏时间（加入该收藏夹的时刻）
    /// </summary>
    public DateTime CreatedTime { get; set; } = DateTime.Now;

    public MediaBase Media { get; set; } = null!;
    public Favorite Favorite { get; set; } = null!;
}
