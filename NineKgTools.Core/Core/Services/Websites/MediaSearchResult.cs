using System.Collections.Immutable;
using NineKgTools.Core.Models.Identification;

namespace NineKgTools.Core.Services.Websites;

internal sealed record MediaSearchResult
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    /// <summary>同一部作品的另一个名字，例如 Bangumi 的中文名。和标题一起参与比较，取更接近的一个。</summary>
    public string? AltTitle { get; init; }
    public required string SearchKey { get; init; }
    public string? Url { get; init; }
    /// <summary>站点标明的类型，给用户看。</summary>
    public string? Kind { get; init; }
    /// <summary>和按文件猜出的类型不同。只有用户自己查找时才会留下，匹配度相同时排在后面。</summary>
    public bool IsOtherType { get; init; }
}

/// <param name="SameTitle">名称和文件名一致，不只是相近。</param>
internal readonly record struct RankedCandidate(MediaSearchResult Item, double Score, bool SameTitle)
{
    internal static WorkMatch Match(string site, RankedCandidate chosen, IReadOnlyList<RankedCandidate> all) =>
        new(site, chosen.Item.Id, chosen.SameTitle ? WorkMatchKind.SameTitle : WorkMatchKind.SimilarTitle, chosen.Score, ForUser(site, all));

    /// <summary>给用户改选的候选。排在后面的已经很不像了，不全部列出来。</summary>
    internal static ImmutableArray<WorkCandidate> ForUser(string site, IReadOnlyList<RankedCandidate> all) =>
        [.. all.Take(10).Select(c => new WorkCandidate(site, c.Item.Id, c.Item.Title, c.Item.AltTitle, c.Score) { Kind = c.Item.Kind })];
}
