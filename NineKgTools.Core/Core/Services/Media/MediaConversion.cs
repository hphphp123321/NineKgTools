using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Audio;
using NineKgTools.Core.Models.Media.Game;
using NineKgTools.Core.Models.Media.Picture;
using NineKgTools.Core.Models.Media.Text;
using NineKgTools.Core.Models.Media.Video;

namespace NineKgTools.Core.Services.Media;

public sealed record ConversionCategory(int Id, TopCategory Type, string Name)
{
    public override string ToString() => $"{Type.GetCnName()} · {Name}";
}

public sealed record ConversionAuthor(int Id, string Name)
{
    public override string ToString() => $"{Name} (#{Id})";
}

/// <summary>只保存转换前的值和角色，不在用户选择目标时持有数据库上下文。</summary>
public sealed class MediaConversion
{
    internal static readonly ImmutableDictionary<TopCategory, Type> Types = new Dictionary<TopCategory, Type>
    {
        [TopCategory.Audio] = typeof(AudioMedia),
        [TopCategory.Game] = typeof(GameMedia),
        [TopCategory.Video] = typeof(VideoMedia),
        [TopCategory.Picture] = typeof(PictureMedia),
        [TopCategory.Text] = typeof(TextMedia)
    }.ToImmutableDictionary();

    public int MediaId { get; }
    public string Title { get; }
    public ConversionCategory From { get; }
    public ImmutableArray<ConversionCategory> Targets { get; }

    internal string Version { get; }
    internal ImmutableArray<string> SpecificFields { get; }
    internal ImmutableArray<int> IndependentCreators { get; }
    internal ImmutableSortedDictionary<string, ImmutableArray<Credit>> Roles { get; }
    private readonly Dictionary<TopCategory, HashSet<string>> _supported = new();

    internal sealed record Credit(int Id, string Name);

    internal MediaConversion(EntityEntry<MediaBase> entry, IEnumerable<Category> categories)
    {
        var media = entry.Entity;
        MediaId = media.Id;
        Title = media.Title;
        From = new(media.Category.Id, media.Category.TopCategory, media.Category.Name);
        if (!Types.TryGetValue(From.Type, out var actual) || actual != media.GetType())
            throw new MediaConflictException("媒体分类与实际类型不一致，请核对后再转换。");

        Targets = categories.Where(c => c.TopCategory != From.Type && Types.ContainsKey(c.TopCategory))
            .OrderBy(c => c.TopCategory).ThenBy(c => c.Id)
            .Select(c => new ConversionCategory(c.Id, c.TopCategory, c.Name)).ToImmutableArray();

        // 直接取目标类型的创作者导航。文本是唯一使用单值外键表示作者的类型。
        foreach (var (type, clrType) in Types)
        {
            var roles = entry.Context.Model.FindEntityType(clrType)!.GetSkipNavigations()
                .Where(n => n.TargetEntityType.ClrType == typeof(Creator) && n.Name != nameof(MediaBase.Creators))
                .Select(n => n.Name).ToHashSet();
            if (type == TopCategory.Text) roles.Add(nameof(AudioMedia.Authors));
            _supported[type] = roles;
        }

        var credits = ImmutableSortedDictionary.CreateBuilder<string, ImmutableArray<Credit>>(StringComparer.Ordinal);
        foreach (var role in MediaEdit.CreatorRoles(entry))
        {
            var members = role.CurrentValue?.Cast<Creator>().OrderBy(c => c.Id)
                .Select(c => new Credit(c.Id, c.Name)).ToImmutableArray() ?? [];
            if (members.Length > 0) credits.Add(role.Metadata.Name, members);
        }
        if (media is TextMedia { Author: { } author })
            credits.Add(nameof(AudioMedia.Authors), [new Credit(author.Id, author.Name)]);
        Roles = credits.ToImmutable();
        SpecificFields = DescribeFields(media).ToImmutableArray();

        // 创作者页也允许直接关联作品。只从汇总中移除随旧职责消失的成员。
        IndependentCreators = MediaEdit.IndependentCreators(entry).Select(c => c.Id).Order().ToImmutableArray();
        Version = JsonSerializer.Serialize(new
        {
            Snapshot = MediaEdit.Snapshot(entry), From, Roles, SpecificFields,
            Creators = media.Creators.Select(c => c.Id).Order(),
            SourceId = media.Source?.Id, Path = media.Source?.FullPath
        });
    }

    public MediaConversionPreview Preview(int categoryId, int? authorId = null)
    {
        var target = Targets.FirstOrDefault(t => t.Id == categoryId)
            ?? throw new MediaConflictException("请选择另一个媒体类型下的有效分类。");
        return new MediaConversionPreview(this, target, _supported[target.Type], authorId);
    }

    private static IEnumerable<string> DescribeFields(MediaBase media)
    {
        switch (media)
        {
            case GameMedia { Platforms.Count: > 0 } game:
                yield return $"游戏平台 · {string.Join("、", game.Platforms)}";
                break;
            case PictureMedia { PageNum: not 0 } picture:
                yield return $"页数 · {picture.PageNum}";
                break;
            case VideoMedia video:
                if (video.Episodes != 0) yield return $"集数 · {video.Episodes}";
                foreach (var circle in (video.Makers ?? []).OrderBy(c => c.Id))
                    yield return $"制作社团 · {circle.Name} (#{circle.Id})";
                break;
            case TextMedia text:
                if (text.BookNum != 0) yield return $"卷数 · {text.BookNum}";
                if (text.WordCount != 0) yield return $"字数 · {text.WordCount}";
                break;
        }
    }
}

public sealed class MediaConversionPreview
{
    public MediaConversion Source { get; }
    public ConversionCategory Target { get; }
    public ImmutableArray<ConversionAuthor> AuthorChoices { get; } = [];
    public int? SelectedAuthorId { get; }
    public bool NeedsAuthor => AuthorChoices.Length > 0 && SelectedAuthorId == null;
    public ImmutableArray<string> Losses { get; }
    public ImmutableArray<string> RetainedRoles { get; }
    internal ImmutableSortedDictionary<string, ImmutableArray<MediaConversion.Credit>> Roles { get; }

    internal MediaConversionPreview(MediaConversion source, ConversionCategory target,
        HashSet<string> supported, int? authorId)
    {
        Source = source;
        Target = target;
        var losses = source.SpecificFields.ToBuilder();
        var retained = ImmutableArray.CreateBuilder<string>();
        var roles = source.Roles.ToBuilder();
        foreach (var (role, members) in source.Roles)
        {
            var keep = supported.Contains(role);
            var chooseAuthor = role == nameof(AudioMedia.Authors) && target.Type == TopCategory.Text && members.Length > 1;
            if (chooseAuthor)
            {
                AuthorChoices = members.Select(c => new ConversionAuthor(c.Id, c.Name)).ToImmutableArray();
                if (authorId == null) continue;
                roles[role] = members.Where(c => c.Id == authorId).ToImmutableArray();
            }
            if (!keep) roles.Remove(role);
            foreach (var member in members)
            {
                var list = keep && (!chooseAuthor || member.Id == authorId) ? retained : losses;
                list.Add($"{RoleName(role)} · {member.Name} (#{member.Id})");
            }
        }
        if (authorId != null && !AuthorChoices.Any(c => c.Id == authorId))
            throw new MediaConflictException("请选择当前作品的一名作者。");
        SelectedAuthorId = authorId;
        Roles = roles.ToImmutable();
        Losses = losses.ToImmutable();
        RetainedRoles = retained.ToImmutable();
    }

    private static string RoleName(string role) => role switch
    {
        nameof(AudioMedia.Authors) => "作者",
        nameof(AudioMedia.Illustrators) => "插画",
        nameof(AudioMedia.Musicians) => "音乐",
        nameof(AudioMedia.ScreenWriters) => "编剧",
        nameof(AudioMedia.VoiceActors) => "配音",
        nameof(VideoMedia.Actors) => "演员",
        nameof(VideoMedia.Directors) => "导演",
        _ => throw new MediaConflictException("存在未支持的创作者职责，无法安全转换。")
    };
}
