using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Audio;
using NineKgTools.Core.Models.Media.Game;
using NineKgTools.Core.Models.Media.Picture;
using NineKgTools.Core.Models.Media.Text;
using NineKgTools.Core.Models.Media.Video;
using NineKgTools.Core.Models.Media.Source;

namespace NineKgTools.Core.Services.Media;

/// <summary>
/// MediaBase 的多态 JSON 序列化器，用于把识别结果持久化暂存到 PendingIdentification 表。
/// 只序列化独立的草稿，不修改调用方或 EF 正在跟踪的导航属性。
/// 反序列化后需要由调用方重新把 Source 绑定到数据库中的 MediaSource 实体，才能送入 EF 追踪。
/// </summary>
public static class MediaBaseJsonSerializer
{
    private static readonly JsonSerializerOptions Options = new()
    {
        ReferenceHandler = ReferenceHandler.IgnoreCycles,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static string Serialize(MediaBase media)
    {
        var snapshot = MediaDraft.ForImport(media);
        snapshot.Source = null;
        snapshot.RelatedMedias = [];
        snapshot.Favorites = [];
        // 指定基类以沿用旧草稿的 $type 鉴别符和五类专有字段。
        return JsonSerializer.Serialize(snapshot, typeof(MediaBase), Options);
    }

    /// <summary>
    /// 反序列化 JSON 到 MediaBase 派生类。调用方需要随后手动把 source 绑到 result.Source 上。
    /// </summary>
    public static MediaBase? Deserialize(string json, MediaSource? source = null)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        var result = JsonSerializer.Deserialize<MediaBase>(json, Options);
        if (result == null) return null;
        result.Source = source;
        // 旧演示库只有 $type 和标题。用明确的子类型选择对应的“其他”分类。
        var fallback = result switch
        {
            AudioMedia => StaticCategories.OtherAudio,
            GameMedia => StaticCategories.OtherGame,
            VideoMedia => StaticCategories.OtherVideo,
            TextMedia => StaticCategories.OtherText,
            PictureMedia => StaticCategories.OtherPicture,
            _ => StaticCategories.Unknown
        };
        if (result.Category is null or { TopCategory: TopCategory.Unknown })
            result.Category = fallback;
        else if (result.Category.TopCategory != fallback.TopCategory)
            throw new JsonException("待入库媒体类型与分类不一致。");
        return result;
    }
}
