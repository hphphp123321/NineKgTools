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

/// <summary>每次从作品资料创建独立的媒体预览，只在这里绑定本地来源。</summary>
internal static class WorkPreview
{
    internal static MediaBase CreatePreview(this WorkMetadata work, MediaSource source)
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
        media.Source = source.Copy();
        if (!string.IsNullOrEmpty(source.FullPath))
        {
            media.Size = source.GetSize();
            if (work.Details.EstimateCountFromSource)
            {
                if (media is VideoMedia { Episodes: 0 } video)
                    video.Episodes = source.GetFileCount(TopCategoryExtensions.GetExtensions(TopCategory.Video));
                if (media is PictureMedia { PageNum: 0 } picture)
                    picture.PageNum = source.GetFileCount(TopCategoryExtensions.GetExtensions(TopCategory.Picture));
            }
        }
        media.StoreDate = DateTime.Now;
        return media;
    }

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
