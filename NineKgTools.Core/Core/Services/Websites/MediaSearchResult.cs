namespace NineKgTools.Core.Services.Websites;

internal sealed record MediaSearchResult
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string SearchKey { get; init; }
    public string? Url { get; init; }
}

internal readonly record struct RankedCandidate(MediaSearchResult Item, double Score);
