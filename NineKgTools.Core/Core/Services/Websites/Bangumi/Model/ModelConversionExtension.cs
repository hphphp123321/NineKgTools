using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media;

namespace NineKgTools.Core.Services.Websites.Bangumi.Model;

public static class ModelConversionExtension
{
    private static Uri? ImageUrl(BangumiImage? image)
    {
        if (image == null) return null;
        foreach (var value in new[] { image.Common, image.Large, image.Medium, image.Grid, image.Small })
            if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
                return uri;
        return null;
    }

    internal static WorkImage? ToWorkImage(this BangumiImage? image) =>
        ImageUrl(image) is { } uri ? new WorkImage("", uri, null, null, 0, 0) : null;

    public static Image? ToImage(this BangumiImage? bangumiImage) =>
        ImageUrl(bangumiImage) is { } uri ? new Image(uri) : null;

    public static Circle ToCircle(this PersonDetail person)
    {
        return new Circle
        {
            Name = person.Name,
            Avatar = person.Images.ToImage(),
            Description = person.Summary
        };
    }

    internal static CreatorType? CreatorRole(string relation) => relation switch
    {
        "原画" or "插画" or "人物原案" or "人物设计" or "人物设定" or "分镜" or "第二原画" or "作画监督" or "色彩设计"
            or "色彩指定" or "背景美术" or "补间动画" => CreatorType.Illustrator,
        "剧本" or "编剧" or "脚本" or "原作" => CreatorType.ScreenWriter,
        "音乐" or "音响" or "录音" => CreatorType.Musician,
        "导演" or "剪辑" => CreatorType.Director,
        "声优" => CreatorType.VoiceActor,
        "演员" => CreatorType.Actor,
        "作者" => CreatorType.Author,
        _ => null
    };

    public static Creator ToCreator(this PersonDetail person)
    {
        var creatorType = CreatorRole(person.Relation) ?? CreatorType.Author;
        return new Creator
        {
            Name = person.Name,
            Avatar = person.Images.ToImage(),
            Description = person.Summary,
            Types = new List<CreatorType> { creatorType }
        };
    }

    public static Category ToCategory(this SubjectType type)
    {
        return type switch
        {
            SubjectType.Book => StaticCategories.Novel,
            SubjectType.Animation => StaticCategories.HAnime,
            SubjectType.Music => StaticCategories.OtherAudio, // 后续细分
            SubjectType.Game => StaticCategories.OtherGame, // 后续细分
            SubjectType.Real => StaticCategories.Unknown, // 三次元先分为未知
            _ => StaticCategories.Unknown
        };
    }

    public static MediaSearchResult ToMediaSearchResult(this BangumiSearchResultInstance instance, string searchKey)
    {
        return new MediaSearchResult
        {
            SearchKey = searchKey,
            Title = instance.Name,
            Url = instance.Url,
            Id = Convert.ToString(instance.Id),
            Category = instance.Type.ToCategory(),
            Poster = instance.Images.ToImage()
        };
    }
}