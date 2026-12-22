using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Media;
using MudBlazor;

namespace NineKgTools.Utils;

public static class MediaUIHelper
{
    /// <summary>
    /// 获取媒体类别对应的MudBlazor颜色
    /// </summary>
    /// <param name="category">媒体类别</param>
    /// <returns>对应的MudBlazor颜色</returns>
    public static Color GetMediaColor(TopCategory category) => category switch
    {
        TopCategory.Video => Color.Primary,
        TopCategory.Audio => Color.Secondary,
        TopCategory.Picture => Color.Warning,
        TopCategory.Text => Color.Tertiary,
        TopCategory.Game => Color.Info,
        _ => Color.Default
    };

    public static string GetCategoryIcon(TopCategory category) => category switch
    {
        TopCategory.Video => Icons.Material.Filled.SmartDisplay,
        TopCategory.Audio => Icons.Material.Filled.Headphones,
        TopCategory.Picture => Icons.Material.Filled.Image,
        TopCategory.Text => Icons.Material.Filled.LibraryBooks,
        TopCategory.Game => Icons.Material.Filled.VideogameAsset,
        _ => Icons.Material.Filled.Category
    };

    /// <summary>
    /// 能不能展示这张图片。图片接口在缺图时会去站点下载，“仅缓存”的预览只展示本地已有的
    /// </summary>
    public static bool CanPreview(this MediaBase media, Image image) => !media.CacheOnly ||
        (image.Id > 0 && !string.IsNullOrEmpty(image.Name) &&
         (image.Content is { Length: > 0 } || image.File?.Exists == true));
}
