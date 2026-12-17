using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Media.Game;

namespace NineKgTools.Core.Services.Websites.Bangumi;

public partial class BangumiService
{
    private static Platform ParsePlatform(string platform) => platform.ToLowerInvariant() switch
    {
        "windows" or "pc" => Platform.Windows,
        "android" => Platform.Android,
        "ios" => Platform.iOS,
        "mac" or "macos" => Platform.Mac,
        "linux" => Platform.Linux,
        _ => Platform.Other
    };

    private static Category ParseCategory(string? genre) => genre?.ToUpperInvariant() switch
    {
        "SLG" or "SLN" => StaticCategories.SlgGame,
        "AVG" or "ADV" => StaticCategories.AvgGame,
        "ACT" or "ACN" => StaticCategories.ActGame,
        "RPG" => StaticCategories.RpgGame,
        "STG" => StaticCategories.StgGame,
        _ => StaticCategories.OtherGame
    };
}
