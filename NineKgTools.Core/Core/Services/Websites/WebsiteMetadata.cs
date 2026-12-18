using System.Collections.Immutable;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Audio;
using NineKgTools.Core.Models.Media.Game;
using NineKgTools.Core.Models.Media.Picture;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Models.Media.Text;
using NineKgTools.Core.Models.Media.Video;
using NineKgTools.Core.Models.Tags;

namespace NineKgTools.Core.Services.Websites;

/// <summary>旧 IWebsite 返回的对象只在这里读取。每次预览从不可变资料创建独立的正向关系。</summary>
internal static class WebsiteMetadata
{
    internal static WorkMetadata Capture(string website, string? id, MediaBase media)
    {
        WorkDetails details = media switch
        {
            AudioMedia a => new WorkDetails.Audio(People(a.Authors), People(a.VoiceActors),
                People(a.ScreenWriters), People(a.Illustrators), People(a.Musicians)),
            GameMedia g => new WorkDetails.Game([.. g.Platforms], People(g.Authors), People(g.VoiceActors),
                People(g.ScreenWriters), People(g.Illustrators), People(g.Musicians)),
            VideoMedia v => new WorkDetails.Video(v.Episodes, [.. (v.Makers ?? []).Select(Group)],
                People(v.Directors), People(v.Actors), People(v.ScreenWriters), People(v.Illustrators), People(v.Musicians)),
            PictureMedia p => new WorkDetails.Picture(p.PageNum, People(p.Authors), People(p.Actors), People(p.Illustrators)),
            TextMedia t => new WorkDetails.Text(t.BookNum, t.WordCount, t.Author == null ? null : Person(t.Author), People(t.Illustrators)),
            _ when media.GetType() == typeof(MediaBase) => new WorkDetails.Unknown(),
            _ => throw new NotSupportedException($"不支持的站点媒体类型 {media.GetType().Name}")
        };

        return new WorkMetadata(website.Trim(), id?.Trim(), media.Title, details)
        {
            CategoryId = media.Category.Id, CategoryName = media.Category.Name, Category = media.Category.TopCategory,
            Summary = media.Summary, SummaryTranslated = media.SummaryTranslated,
            Description = media.Description, DescriptionTranslated = media.DescriptionTranslated,
            ReleaseDate = media.ReleaseDate, Rating = media.Rating, AliasTitles = [.. media.AliasTitles],
            Tags = [.. media.Tags.Select(t => new WorkTag(t.Name, t.Description, t.TopTag?.Name))],
            Creators = People(media.Creators), Circle = media.Circle == null ? null : Group(media.Circle),
            Poster = Artwork(media.Poster), Pictures = [.. media.Pictures.Select(p => Artwork(p)!)],
            Links = [.. media.Links], RelatedTitles = [.. media.RelatedMedias.Select(m => m.Title)],
            Infos = media.Infos.ToImmutableDictionary()
        };
    }

    internal static MediaBase CreatePreview(this WorkMetadata work, MediaSource? source)
    {
        var preview = work.CreatePreview();
        preview.Source = source?.Copy();
        if (!string.IsNullOrEmpty(source?.FullPath))
        {
            preview.Size = source.GetSize();
            if (work.Details.EstimateCountFromSource)
            {
                if (preview is VideoMedia { Episodes: 0 } video)
                    video.Episodes = source.GetFileCount(TopCategoryExtensions.GetExtensions(TopCategory.Video));
                if (preview is PictureMedia { PageNum: 0 } picture)
                    picture.PageNum = source.GetFileCount(TopCategoryExtensions.GetExtensions(TopCategory.Picture));
            }
        }
        preview.StoreDate = DateTime.Now;
        return preview;
    }

    internal static MediaBase CreatePreview(this WorkMetadata work)
    {
        MediaBase media = work.Details switch
        {
            WorkDetails.Audio a => new AudioMedia
            {
                Authors = Roles(a.Authors), VoiceActors = Roles(a.VoiceActors), ScreenWriters = Roles(a.ScreenWriters),
                Illustrators = Roles(a.Illustrators), Musicians = Roles(a.Musicians)
            },
            WorkDetails.Game g => new GameMedia
            {
                Platforms = [.. g.Platforms], Authors = Roles(g.Authors), VoiceActors = Roles(g.VoiceActors),
                ScreenWriters = Roles(g.ScreenWriters), Illustrators = Roles(g.Illustrators), Musicians = Roles(g.Musicians)
            },
            WorkDetails.Video v => new VideoMedia
            {
                Episodes = v.Episodes, Makers = v.Makers.Select(ToCircle).ToList(), Directors = Roles(v.Directors),
                Actors = Roles(v.Actors), ScreenWriters = Roles(v.ScreenWriters), Illustrators = Roles(v.Illustrators),
                Musicians = Roles(v.Musicians)
            },
            WorkDetails.Picture p => new PictureMedia
            {
                PageNum = p.PageNum, Authors = Roles(p.Authors), Actors = Roles(p.Actors), Illustrators = Roles(p.Illustrators)
            },
            WorkDetails.Text t => new TextMedia
            {
                BookNum = t.BookNum, WordCount = t.WordCount, Author = t.Author == null ? null : ToCreator(t.Author),
                Illustrators = Roles(t.Illustrators)
            },
            WorkDetails.Unknown => new MediaBase(),
            _ => throw new NotSupportedException()
        };
        media.Title = work.Title;
        media.Category = new Category(work.CategoryId, work.CategoryName, work.Category);
        media.Summary = work.Summary;
        media.SummaryTranslated = work.SummaryTranslated;
        media.Description = work.Description;
        media.DescriptionTranslated = work.DescriptionTranslated;
        media.ReleaseDate = work.ReleaseDate;
        media.Rating = work.Rating;
        media.AliasTitles = [.. work.AliasTitles];
        media.Tags = work.Tags.Select(t => new Tag
        {
            Name = t.Name, Description = t.Description, TopTag = t.Group == null ? null! : new TopTag { Name = t.Group }
        }).ToList();
        media.Creators = Roles(work.Creators);
        media.Circle = work.Circle == null ? null : ToCircle(work.Circle);
        media.Poster = ToImage(work.Poster);
        media.Pictures = work.Pictures.Select(p => ToImage(p)!).ToList();
        media.Links = [.. work.Links];
        media.RelatedMedias = work.RelatedTitles.Select(t => new MediaBase { Title = t }).ToList();
        media.Infos = new(work.Infos);
        return media;
    }

    private static WorkImage? Artwork(Image? i) => i == null ? null :
        new(i.Name, i.Url, i.Content == null ? null : [.. i.Content], i.Hash, i.Width, i.Height);
    private static WorkCircle Group(Circle c) =>
        new(c.Name, [.. c.AliasNames], Artwork(c.Avatar), c.Description, c.DescriptionTranslated);
    private static WorkCreator Person(Creator c) =>
        new(c.Name, [.. c.Types], [.. c.AliasNames], Artwork(c.Avatar), c.Description, c.DescriptionTranslated);
    private static ImmutableArray<WorkCreator> People(List<Creator>? people) => [.. (people ?? []).Select(Person)];

    private static Image? ToImage(WorkImage? i) => i == null ? null : new Image
    {
        Name = i.Name, Url = i.Url, Content = i.Content?.ToArray(),
        Hash = i.Hash, Width = i.Width, Height = i.Height
    };
    private static Circle ToCircle(WorkCircle c) => new()
    {
        Name = c.Name, AliasNames = [.. c.Aliases], Avatar = ToImage(c.Avatar),
        Description = c.Description, DescriptionTranslated = c.DescriptionTranslated
    };
    private static Creator ToCreator(WorkCreator c) => new()
    {
        Name = c.Name, Types = [.. c.Types], AliasNames = [.. c.Aliases], Avatar = ToImage(c.Avatar),
        Description = c.Description, DescriptionTranslated = c.DescriptionTranslated
    };
    private static List<Creator> Roles(ImmutableArray<WorkCreator> people) => people.Select(ToCreator).ToList();
}
