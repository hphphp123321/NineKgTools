using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Services.Websites.Bangumi.Model;

namespace NineKgTools.Core.Services.Websites.Bangumi;

public partial class BangumiService
{
    private static Category? CategoryOf(SubjectInfo subject) => subject.Type switch
    {
        SubjectType.Animation => StaticCategories.HAnime,
        SubjectType.Game => StaticCategories.OtherGame,
        SubjectType.Book when subject.Tags?.Any(t => t.Name == "漫画") == true ||
            subject.MetaTags?.Contains("漫画") == true || subject.Platform == "漫画" => StaticCategories.Manga,
        SubjectType.Book => StaticCategories.Novel,
        _ => null
    };

    private static WorkDetails CreateDetails(SubjectInfo subject, TopCategory category, BangumiFields fields,
        BangumiCredits credits) => category switch
    {
        TopCategory.Video => new WorkDetails.Video(
            fields.Count("话数", subject.Episodes > 0 ? subject.Episodes : subject.Eps),
            [.. credits.Makers], credits.For(CreatorType.Director), credits.For(CreatorType.VoiceActor),
            credits.For(CreatorType.ScreenWriter), credits.For(CreatorType.Illustrator), credits.For(CreatorType.Musician)),
        TopCategory.Game => new WorkDetails.Game(
            [.. fields.Take("平台").Select(ParsePlatform).Distinct()], credits.For(CreatorType.Author), credits.For(CreatorType.VoiceActor),
            credits.For(CreatorType.ScreenWriter), credits.For(CreatorType.Illustrator), credits.For(CreatorType.Musician)),
        TopCategory.Picture => new WorkDetails.Picture(
            fields.Count("页数"), credits.For(CreatorType.Author), [], credits.For(CreatorType.Illustrator)),
        TopCategory.Text => new WorkDetails.Text(
            fields.Count("册数", subject.Volumes), fields.Count("字数"), credits.For(CreatorType.Author).LastOrDefault(),
            credits.For(CreatorType.Illustrator)),
        _ => throw new NotSupportedException($"不支持的 Bangumi 条目分类 {category}")
    };
}
