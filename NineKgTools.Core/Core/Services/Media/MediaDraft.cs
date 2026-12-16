using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Favorites;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Audio;
using NineKgTools.Core.Models.Media.Game;
using NineKgTools.Core.Models.Media.Picture;
using NineKgTools.Core.Models.Media.Text;
using NineKgTools.Core.Models.Media.Video;
using NineKgTools.Core.Models.Tags;

namespace NineKgTools.Core.Services.Media;

/// <summary>
/// 只复制正向资料。避免把 EF 反向导航、已跟踪的对象或写入产生的临时 ID 带入另一次操作。
/// </summary>
internal static class MediaDraft
{
    public static MediaBase ForImport(MediaBase media)
    {
        var draft = Metadata(media);
        draft.Id = media.Id;
        draft.CacheOnly = media.CacheOnly;
        draft.Source = media.Source?.Copy();
        draft.Favorites = media.Favorites.Copy();
        draft.Size = media.Size;
        draft.StoreDate = media.StoreDate;
        draft.LastOpenDate = media.LastOpenDate;
        return draft;
    }

    public static MediaBase Metadata(MediaBase media, bool includeFiles = true)
    {
        Image? ImageCopy(Image? image)
        {
            if (image == null) return null;
            var copy = image.Copy();
            copy.Media = null;
            copy.File = includeFiles && image.File != null ? new FileInfo(image.File.FullName) : null;
            copy.Content = image.Content?.ToArray();
            return copy;
        }

        Circle CircleCopy(Circle circle) => new()
        {
            Name = circle.Name, AliasNames = [.. circle.AliasNames], Avatar = ImageCopy(circle.Avatar),
            Description = circle.Description, DescriptionTranslated = circle.DescriptionTranslated
        };

        Creator CreatorCopy(Creator creator) => new()
        {
            Name = creator.Name, Types = [.. creator.Types], AliasNames = [.. creator.AliasNames],
            Avatar = ImageCopy(creator.Avatar), Description = creator.Description,
            DescriptionTranslated = creator.DescriptionTranslated
        };

        List<Creator>? Roles(List<Creator>? people) => people?.Select(CreatorCopy).ToList();

        MediaBase draft = media switch
        {
            AudioMedia a => new AudioMedia
            {
                Authors = Roles(a.Authors), ScreenWriters = Roles(a.ScreenWriters),
                Illustrators = Roles(a.Illustrators), Musicians = Roles(a.Musicians), VoiceActors = Roles(a.VoiceActors)
            },
            GameMedia g => new GameMedia
            {
                Platforms = [.. g.Platforms], Authors = Roles(g.Authors), ScreenWriters = Roles(g.ScreenWriters),
                Illustrators = Roles(g.Illustrators), Musicians = Roles(g.Musicians), VoiceActors = Roles(g.VoiceActors)
            },
            PictureMedia p => new PictureMedia
            {
                PageNum = p.PageNum, Actors = Roles(p.Actors), Authors = Roles(p.Authors), Illustrators = Roles(p.Illustrators)
            },
            VideoMedia v => new VideoMedia
            {
                Episodes = v.Episodes, Makers = v.Makers?.Select(CircleCopy).ToList(), Directors = Roles(v.Directors),
                ScreenWriters = Roles(v.ScreenWriters), Actors = Roles(v.Actors), Illustrators = Roles(v.Illustrators),
                Musicians = Roles(v.Musicians)
            },
            TextMedia t => new TextMedia
            {
                BookNum = t.BookNum, WordCount = t.WordCount, Illustrators = Roles(t.Illustrators),
                Author = t.Author == null ? null : CreatorCopy(t.Author)
            },
            _ when media.GetType() == typeof(MediaBase) => new MediaBase(),
            _ => throw new NotSupportedException($"无法复制媒体类型 {media.GetType().Name}")
        };
        draft.Title = media.Title;
        draft.Category = new Category(media.Category.Id, media.Category.Name, media.Category.TopCategory);
        draft.AliasTitles = [.. media.AliasTitles];
        draft.Circle = media.Circle == null ? null : CircleCopy(media.Circle);
        draft.Creators = Roles(media.Creators) ?? [];
        draft.ReleaseDate = media.ReleaseDate;
        draft.Summary = media.Summary;
        draft.SummaryTranslated = media.SummaryTranslated;
        draft.Description = media.Description;
        draft.DescriptionTranslated = media.DescriptionTranslated;
        draft.Tags = media.Tags.Select(t => new Tag
        {
            Id = t.Id, Name = t.Name, Description = t.Description,
            TopTag = t.TopTag == null ? null! : new TopTag { Id = t.TopTag.Id, Name = t.TopTag.Name }
        }).ToList();
        draft.Links = [.. media.Links];
        draft.Poster = ImageCopy(media.Poster);
        draft.Pictures = media.Pictures.Select(i => ImageCopy(i)!).ToList();
        draft.Rating = media.Rating;
        draft.RelatedMedias = media.RelatedMedias.Select(m => new MediaBase { Title = m.Title }).ToList();
        draft.Infos = new(media.Infos);
        return draft;
    }
}
