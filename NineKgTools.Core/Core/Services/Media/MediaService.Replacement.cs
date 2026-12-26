using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Game;
using NineKgTools.Core.Models.Media.Picture;
using NineKgTools.Core.Models.Media.Text;
using NineKgTools.Core.Models.Media.Video;

namespace NineKgTools.Core.Services.Media;

/// <summary>
/// 把识别错的记录换成另一部作品，等用户确认。标题、简介、封面、链接、标签和创作者等资料整体替换，
/// 来源、入口文件、收藏、相关作品和入库时间不变。和只补空缺的“更新资料”是两个动作。
/// </summary>
public sealed class MediaReplacement
{
    public int MediaId { get; }
    public string CurrentTitle { get; }
    /// <summary>新作品的资料，只供核对。</summary>
    public MediaBase Work { get; }
    /// <summary>新作品来自哪个站点，怎么找到的。</summary>
    public WorkMatch? Match { get; }
    /// <summary>替换后的标题，默认用站点给出的。</summary>
    public string Title { get; set; }
    /// <summary>会被覆盖的内容，手工改过的排在前面。</summary>
    public IReadOnlyList<ReplacedField> Changes { get; }
    /// <summary>为 false 时这条记录是旧版本入库的，没有记下站点原值，分不出哪些是手工改过的。</summary>
    public bool KnowsEdits { get; }
    internal string Version { get; }
    /// <summary>预览时写入后的样子：分类、社团、创作者和标签各对应到库里的哪一条。</summary>
    internal string Written { get; }

    internal MediaReplacement(MediaBase current, MediaBase work, MediaBase written, WorkMatch? match, string version)
    {
        MediaId = current.Id;
        CurrentTitle = current.Title;
        Work = work;
        Title = work.Title;
        Match = match;
        Changes = MediaFields.Compare(current, written);
        Written = MediaFields.Fingerprint(written);
        KnowsEdits = current.SiteValues != null;
        Version = version;
    }
}

public static class MediaReplacing
{
    /// <param name="draft">按编号识别出来的新作品。它的来源必须是这条记录现在的来源。</param>
    public static Task<MediaReplacement> BeginReplacementAsync(this ScopedOperation<MediaService> services, MediaDraft draft,
        CancellationToken ct = default) => services.RunAsync(service => service.ReadReplacementAsync(draft, ct));

    public static Task<MediaEdit> ConfirmReplacementAsync(this ScopedOperation<MediaService> services, MediaReplacement replacement,
        CancellationToken ct = default) => services.RunAsync(service => service.ReplaceAsync(replacement, ct));
}

public partial class MediaService
{
    internal async Task<MediaReplacement> ReadReplacementAsync(MediaDraft draft, CancellationToken ct)
    {
        var source = draft.Source;
        if (source.Revision?.MediaId is not { } id) throw new MediaConflictException("这个来源还没有入库，请直接确认识别结果。");
        var current = await ReadConversionMediaAsync(id, ct);
        if (current.Source?.Id != source.Id || current.Source.FullPath != source.FullPath)
            throw new MediaConflictException("来源已变更，请刷新后重试。");
        var version = ReadReplacementVersion(current);
        var work = MediaDraft.ForImport(draft.Preview);
        work.Title = draft.SuggestedTitle ?? draft.Preview.Title;
        return new MediaReplacement(current, work, await AsWrittenAsync(work), draft.Match, version);
    }

    // 写入时社团和创作者按名称、别名沿用库里已有的记录，标签和分类也取库里的。比较之前照样对应一遍，只读取，不写入。
    private async Task<MediaBase> AsWrittenAsync(MediaBase work)
    {
        var media = MediaDraft.ForImport(work);
        media.Category = await _categoryService.FindCategoryAsync(media.Category);
        media.Tags = await _tagService.FindTagsAsync(media.Tags);
        if (media.Circle is { } circle) media.Circle = await _creatorService.FindExistingAsync(circle) ?? circle;
        if (media is TextMedia { Author: { } author } text) text.Author = await _creatorService.FindExistingAsync(author) ?? author;
        if (media is VideoMedia { Makers: { } makers })
            for (var i = 0; i < makers.Count; i++) makers[i] = await _creatorService.FindExistingAsync(makers[i]) ?? makers[i];
        foreach (var role in MediaEdit.CreatorRoles(_dbContext.Entry(media)))
            if (role.CurrentValue is List<Creator> people)
                for (var i = 0; i < people.Count; i++) people[i] = await _creatorService.FindExistingAsync(people[i]) ?? people[i];
        media.SyncCreators();
        return media;
    }

    // 只比较会被覆盖的内容，以及这条记录还是不是原来的来源。收藏、相关作品和入口在替换后保留，期间改动不影响。
    private string ReadReplacementVersion(MediaBase media) => JsonSerializer.Serialize(new
    {
        Type = media.GetType().Name,
        Details = MediaEdit.Snapshot(_dbContext.Entry(media)),
        Creators = media.Creators.Select(c => c.Id).Order(),
        Source = media.Source == null ? null : new { media.Source.Id, media.Source.FullPath }
    });

    private async Task<string> ReadKeptDataAsync(MediaBase media, CancellationToken ct) => JsonSerializer.Serialize(new
    {
        Source = media.Source?.Copy(),
        media.StoreDate,
        media.LastOpenDate,
        Related = media.RelatedMedias.Select(m => m.Id).Order(),
        RelatedFrom = await ReadIncomingRelationsAsync(media.Id, ct),
        Favorites = await _dbContext.MediaFavorites.AsNoTracking().Where(f => f.MediaBaseId == media.Id)
            .OrderBy(f => f.FavoriteId).Select(f => new { f.FavoriteId, f.CreatedTime }).ToListAsync(ct)
    });

    // 确认框里的清单已经过时，再点一次确认也不会成功。
    private const string LookAgain = "请取消后重新选择作品，再核对一次。";

    internal async Task<MediaEdit> ReplaceAsync(MediaReplacement replacement, CancellationToken ct)
    {
        var id = replacement.MediaId;
        var title = replacement.Title.Trim();
        // 失败后用户可以改标题再试，不能动到确认界面上的那一份。
        var work = MediaDraft.ForImport(replacement.Work);
        MediaBase current;
        await using (var transaction = await _dbContext.Database.BeginTransactionAsync(ct))
        {
            try
            {
                current = await ReadConversionMediaAsync(id, ct);
                if (ReadReplacementVersion(current) != replacement.Version)
                    throw new MediaConflictException("作品在核对期间被修改过，没有替换。" + LookAgain);
                // 社团、创作者和标签按名称查找。核对期间改过名的会查不到，或者查到另一条，写入的就不是用户看过的内容。
                if (MediaFields.Fingerprint(await AsWrittenAsync(work)) != replacement.Written)
                    throw new MediaConflictException("新作品用到的标签、社团或创作者在核对期间改过，没有替换。" + LookAgain);
                await CheckTitleAsync(title, id);
                var kept = await ReadKeptDataAsync(current, ct);

                var category = await _categoryService.FindCategoryAsync(work.Category);
                if (current.GetType() != work.GetType())
                {
                    await SwitchSubtypeAsync(id, current.Category, category, ct);
                    _dbContext.ChangeTracker.Clear();
                    current = await ReadConversionMediaAsync(id, ct);
                    category = await _categoryService.FindCategoryAsync(work.Category);
                }

                // 先解析好所有关联再改记录，避免中途保存出只换了一半的作品。
                var circle = work.Circle == null ? null : await _creatorService.AddOrUpdateCircle(work.Circle);
                var tags = await _tagService.FindTagsAsync(work.Tags);
                var poster = await _imageService.ResolveSharedAsync(work.Poster, ct);
                var pictures = await _imageService.ResolveGalleryAsync(work.Pictures, id);
                var makers = work is VideoMedia { Makers: { } studios } ? await _creatorService.AddOrUpdateCircles(studios) : [];
                var author = work is TextMedia { Author: { } writer } ? await _creatorService.AddOrUpdateCreator(writer) : null;
                var entry = _dbContext.Entry(current);
                var people = new Dictionary<string, List<Creator>>();
                foreach (var role in MediaEdit.CreatorRoles(entry))
                    people[role.Metadata.Name] = await _creatorService.AddOrUpdateCreators(
                        role.Metadata.PropertyInfo!.GetValue(work) as List<Creator> ?? []);

                current.Title = title;
                current.Category = category;
                current.AliasTitles = work.AliasTitles;
                current.Circle = circle;
                current.ReleaseDate = work.ReleaseDate;
                current.Summary = work.Summary;
                current.SummaryTranslated = work.SummaryTranslated;
                current.Description = work.Description;
                current.DescriptionTranslated = work.DescriptionTranslated;
                current.Rating = work.Rating;
                current.Tags = tags;
                current.Links = work.Links;
                current.Infos = work.Infos;
                current.Poster = poster;
                current.Pictures = pictures;
                if (current.Size == 0) current.Size = work.Size;
                foreach (var role in MediaEdit.CreatorRoles(entry)) role.CurrentValue = people[role.Metadata.Name];
                switch (current, work)
                {
                    case (GameMedia game, GameMedia other): game.Platforms = other.Platforms; break;
                    case (PictureMedia picture, PictureMedia other): picture.PageNum = other.PageNum; break;
                    case (VideoMedia video, VideoMedia other): (video.Episodes, video.Makers) = (other.Episodes, makers); break;
                    case (TextMedia text, TextMedia other): (text.BookNum, text.WordCount, text.Author) = (other.BookNum, other.WordCount, author); break;
                }
                current.SyncCreators();
                await _dbContext.SaveChangesAsync(ct);
                current.SiteValues = MediaFields.Record(current, ImportOrigin.Site(replacement.Work.Title));
                await _dbContext.SaveChangesAsync(ct);
                if (kept != await ReadKeptDataAsync(current, ct))
                    throw new MediaConflictException("来源、收藏或相关作品校验失败，已取消替换。");
                ct.ThrowIfCancellationRequested();
                await transaction.CommitAsync(ct);
            }
            catch
            {
                _imageService.DiscardDeferredImages();
                _dbContext.ChangeTracker.Clear();
                throw;
            }
        }

        await _imageService.StoreDeferredImagesAsync(allowNetwork: !work.CacheOnly);
        // 仅缓存的结果不访问外部服务，向量留给同步任务更新。
        if (!work.CacheOnly) await _index.AfterCommitAsync(id);
        return new MediaEdit(_dbContext.Entry(current));
    }
}
