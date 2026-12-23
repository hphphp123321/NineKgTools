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
    /// <summary>名称一致时写法差多少，见 <see cref="FileTitle.DistanceTo"/>。</summary>
    public int Distance { get; init; }

    /// <summary>站点上不止一部叫这个名字时，例如旧版和新版、动画和漫画，只看名称分不出是哪一部，要由用户来选。</summary>
    /// <param name="fits">读取详情，看名称同样接近的另一部是不是也说得通。</param>
    internal static async Task<WorkMatch> MatchAsync(string site, WebsiteQuery query, RankedCandidate chosen, IReadOnlyList<RankedCandidate> all,
        Func<RankedCandidate, CancellationToken, Task<bool>> fits, CancellationToken ct)
    {
        var match = new WorkMatch(site, chosen.Item.Id, chosen.SameTitle ? WorkMatchKind.SameTitle : WorkMatchKind.SimilarTitle,
            chosen.Score, ForUser(site, all));
        if (!chosen.SameTitle) return match;
        // 排在前面的已经看过详情，都不合适。另一部读不到时说不清是哪一部，留给用户选。
        foreach (var other in all.SkipWhile(c => c.Item.Id != chosen.Item.Id).Skip(1))
            if (other.SameTitle && other.Distance == chosen.Distance &&
                await query.CrossCheckAsync($"{site} 上的同名作品 {other.Item.Id}", token => fits(other, token), otherwise: true, ct))
                return match with { Kind = WorkMatchKind.SimilarTitle, HasNamesake = true };
        return match;
    }

    /// <summary>给用户改选的候选。排在后面的已经很不像了，不全部列出来。</summary>
    internal static ImmutableArray<WorkCandidate> ForUser(string site, IReadOnlyList<RankedCandidate> all) =>
        [.. all.Take(10).Select(c => new WorkCandidate(site, c.Item.Id, c.Item.Title, c.Item.AltTitle, c.Score) { Kind = c.Item.Kind })];
}
