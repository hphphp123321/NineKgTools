using System.Collections.Immutable;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Game;

namespace NineKgTools.Core.Models.Identification;

/// <summary>站点可共享的作品资料。路径、入口、收藏、入库时间和跟踪实体只属于本次操作。</summary>
public sealed record WorkMetadata(string Website, string? ExternalId, string Title, WorkDetails Details)
{
    // 固定本次请求使用的地区和语言，避免请求结束时配置已变更。
    public WebsiteLocale? Locale { get; init; }
    public required int CategoryId { get; init; }
    public required string CategoryName { get; init; }
    public required TopCategory Category { get; init; }
    public required string Summary { get; init; }
    public required string Description { get; init; }
    public string? SummaryTranslated { get; init; }
    public string? DescriptionTranslated { get; init; }
    public DateTime? ReleaseDate { get; init; }
    public float Rating { get; init; }
    public ImmutableArray<string> AliasTitles { get; init; } = [];
    public ImmutableArray<WorkTag> Tags { get; init; } = [];
    public ImmutableArray<WorkCreator> Creators { get; init; } = [];
    public WorkCircle? Circle { get; init; }
    public WorkImage? Poster { get; init; }
    public ImmutableArray<WorkImage> Pictures { get; init; } = [];
    public ImmutableArray<Uri> Links { get; init; } = [];
    public ImmutableArray<string> RelatedTitles { get; init; } = [];
    public ImmutableDictionary<string, string> Infos { get; init; } = ImmutableDictionary<string, string>.Empty;
}

public sealed record WebsiteLocale(string CountryCode, string Language);

public sealed record WorkImage(string Name, Uri? Url, ImmutableArray<byte>? Content, string? Hash, int Width, int Height);
public sealed record WorkTag(string Name, string? Description, string? Group);
public sealed record WorkCircle(string Name, ImmutableArray<string> Aliases, WorkImage? Avatar,
    string? Description, string? DescriptionTranslated);
public sealed record WorkCreator(string Name, ImmutableArray<CreatorType> Types, ImmutableArray<string> Aliases,
    WorkImage? Avatar, string? Description, string? DescriptionTranslated);

public abstract record WorkDetails
{
    /// <summary>站点未给出集数或页数时，可在创建预览时按本次来源估算。缓存只保存站点数据。</summary>
    public bool EstimateCountFromSource { get; init; }

    public sealed record Audio(ImmutableArray<WorkCreator> Authors, ImmutableArray<WorkCreator> VoiceActors,
        ImmutableArray<WorkCreator> ScreenWriters, ImmutableArray<WorkCreator> Illustrators,
        ImmutableArray<WorkCreator> Musicians) : WorkDetails;
    public sealed record Game(ImmutableArray<Platform> Platforms, ImmutableArray<WorkCreator> Authors,
        ImmutableArray<WorkCreator> VoiceActors, ImmutableArray<WorkCreator> ScreenWriters,
        ImmutableArray<WorkCreator> Illustrators, ImmutableArray<WorkCreator> Musicians) : WorkDetails;
    public sealed record Video(int Episodes, ImmutableArray<WorkCircle> Makers,
        ImmutableArray<WorkCreator> Directors, ImmutableArray<WorkCreator> Actors,
        ImmutableArray<WorkCreator> ScreenWriters, ImmutableArray<WorkCreator> Illustrators,
        ImmutableArray<WorkCreator> Musicians) : WorkDetails;
    public sealed record Picture(int PageNum, ImmutableArray<WorkCreator> Authors,
        ImmutableArray<WorkCreator> Actors, ImmutableArray<WorkCreator> Illustrators) : WorkDetails;
    public sealed record Text(int BookNum, int WordCount, WorkCreator? Author,
        ImmutableArray<WorkCreator> Illustrators) : WorkDetails;
    public sealed record Unknown : WorkDetails;
}
