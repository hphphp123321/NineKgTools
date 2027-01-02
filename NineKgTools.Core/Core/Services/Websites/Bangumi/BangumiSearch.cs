using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Tasks.Diagnostics;
using NineKgTools.Core.Services.Websites.Bangumi.Model;
using NineKgTools.Core.Services.Websites.Search;

namespace NineKgTools.Core.Services.Websites.Bangumi;

internal sealed class BangumiSearch(BangumiApi api, MediaNameSplitterService splitter)
{
    /// <param name="minSimilarity">自动识别时的最低相似度。用户自己挑选时为 null，类型不符的也列出来。</param>
    internal async Task<IReadOnlyList<RankedCandidate>> SearchCandidatesAsync(
        string name, TopCategory category, double? minSimilarity, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var keywords = await splitter.ExtractKeywordsAsync(name, ct);
        IdentificationDiagnosticsContext.RecordKeywords(keywords);
        var queries = new SearchQueryBuilder().BuildBangumiSearchQueries(keywords);
        var results = new List<MediaSearchResult>();
        var searchKey = keywords.GetBestSearchKeyword();
        foreach (var query in queries.DistinctBy(q => q.Query).Take(5))
        {
            ct.ThrowIfCancellationRequested();
            await IdentificationDiagnosticsContext.DebugAsync(
                $"[Bangumi] 尝试搜索查询: '{query.Query}' (类型 {query.Type}, 优先级 {query.Priority})");
            var response = await api.SearchAsync(query.Query, ct);
            var before = results.Count;
            foreach (var item in response.List ?? [])
            {
                if (item.Id <= 0 || string.IsNullOrWhiteSpace(item.Name) || KindOf(item.Type) is not { } kind) continue;
                var fits = Supports(item.Type, category);
                if (!fits && minSimilarity != null) continue;
                results.Add(item.ToMediaSearchResult(searchKey) with { Kind = kind, IsOtherType = !fits });
            }
            await IdentificationDiagnosticsContext.DebugAsync($"[Bangumi] 本次查询有 {results.Count - before} 条候选");
            if (results.Count >= 30 || query.Priority >= 80 && results.Count > before) break;
        }
        return RelevanceScorer.RankById(results, keywords, TitleMatch.FromFileName(name, category), minSimilarity);
    }

    // 音乐和三次元条目暂不支持。
    private static string? KindOf(SubjectType type) => type switch
    {
        SubjectType.Book => "书籍",
        SubjectType.Animation => "动画",
        SubjectType.Game => "游戏",
        _ => null
    };

    // 搜索列表没有漫画标志，必须读取详情后再区分漫画与小说。
    private static bool Supports(SubjectType type, TopCategory category) => type switch
    {
        SubjectType.Book => category is TopCategory.Text or TopCategory.Picture or TopCategory.Unknown,
        SubjectType.Animation => category is TopCategory.Video or TopCategory.Unknown,
        SubjectType.Game => category is TopCategory.Game or TopCategory.Unknown,
        _ => false
    };
}
