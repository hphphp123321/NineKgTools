using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Tasks.Diagnostics;
using NineKgTools.Core.Services.Websites.Bangumi.Model;
using NineKgTools.Core.Services.Websites.Search;

namespace NineKgTools.Core.Services.Websites.Bangumi;

internal sealed class BangumiSearch(Config config, BangumiApi api, MediaNameSplitterService splitter)
{
    internal async Task<IReadOnlyList<RankedCandidate>> SearchCandidatesAsync(
        string fileName, TopCategory category, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var keywords = await splitter.ExtractKeywordsAsync(Path.GetFileNameWithoutExtension(fileName), ct);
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
                if (item.Id <= 0 || string.IsNullOrWhiteSpace(item.Name) || !Supports(item.Type, category))
                    continue;
                results.Add(item.ToMediaSearchResult(searchKey));
            }
            await IdentificationDiagnosticsContext.DebugAsync($"[Bangumi] 本次查询有 {results.Count - before} 条候选");
            if (results.Count >= 30 || query.Priority >= 80 && results.Count > before) break;
        }
        return RelevanceScorer.RankById(results, keywords, config.Identification.MinSimilarity);
    }

    // 搜索列表没有漫画标志，必须读取详情后再区分漫画与小说。
    private static bool Supports(SubjectType type, TopCategory category) => type switch
    {
        SubjectType.Book => category is TopCategory.Text or TopCategory.Picture or TopCategory.Unknown,
        SubjectType.Animation => category is TopCategory.Video or TopCategory.Unknown,
        SubjectType.Game => category is TopCategory.Game or TopCategory.Unknown,
        _ => false
    };
}
