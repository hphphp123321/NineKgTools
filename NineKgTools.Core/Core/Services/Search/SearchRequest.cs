using NineKgTools.Core.Models.Search;
using NineKgTools.Core.Services.Configs;

namespace NineKgTools.Core.Services.Search;

// UI 会在请求尚未完成时修改筛选项。查询、排序和缓存只读本次请求的快照。
internal sealed class SearchRequest(GlobalSearchOptions options, Config config)
{
    public string Query { get; } = options.Query.Trim();
    public SearchEntityTypes Types { get; } = options.EntityTypes;
    public int Limit { get; } = Math.Max(1, options.MaxResultsPerType ?? config.Search.DefaultMaxResultsPerType);
    public double Minimum { get; } = options.MinRelevanceScore ?? config.Search.DefaultMinRelevanceScore;
    public int[] Categories { get; } = options.CategoryFilter?.CategoryIds.Distinct().Order().ToArray() ?? [];
    public int[] Tags { get; } = options.TagFilter?.TagIds.Distinct().Order().ToArray() ?? [];
    public bool RequireAllTags { get; } = options.TagFilter?.Mode == FilterMode.Intersection;
    public RatingFilter? Rating { get; } = options.RatingFilter is { } rating ? rating with { } : null;
    public bool Highlight { get; } = config.Search.TextSearch.EnableHighlighting;
    public VectorPlan? Vectors { get; } = VectorPlan.Create(options, config);
    public TagMatchingConfig Matching { get; } = config.TagMatching.Copy();

    public bool Includes(SearchEntityTypes type) => (Types & type) != 0;

    public object CacheKey(long revision) => new
    {
        revision, Query = Vectors == null ? Query.ToUpperInvariant() : Query, Types, Limit, Minimum,
        Categories = string.Join(',', Categories), Tags = string.Join(',', Tags), RequireAllTags, Rating,
        Highlight, Vectors, Matching.EnableFuzzyMatching, Matching.EnableNormalizedMatching,
        Matching.EnableContainsMatching, Matching.SimilarityThreshold, Matching.MaxMatchResults
    };
}

internal sealed record VectorPlan(double? MediaThreshold, double? TagThreshold, int TagLimit, double Weight,
    string? Endpoint, string? ApiVersion)
{
    public static VectorPlan? Create(GlobalSearchOptions options, Config config)
    {
        if (!options.EnableVectorSearch || config.Ai is not { UseAi: true, Vector.Enable: true } ai) return null;
        var vector = ai.Vector;
        var media = options.EntityTypes.HasFlag(SearchEntityTypes.Media) && vector.Media.Enable;
        var tags = options.EntityTypes.HasFlag(SearchEntityTypes.Tag) && vector.Tag.Enable;
        if (!media && !tags) return null;

        return new(media ? vector.Media.MinSimilarity : null, tags ? vector.Tag.SimilarityThreshold : null,
            vector.Tag.SearchTopK, vector.Search.Weight, ai.OpenAi.BaseDomain, ai.OpenAi.ApiVersion);
    }
}
