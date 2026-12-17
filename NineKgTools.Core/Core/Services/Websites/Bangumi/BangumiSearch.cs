using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Http;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Tasks.Diagnostics;
using NineKgTools.Core.Services.Websites.Bangumi.Model;
using NineKgTools.Core.Services.Websites.Search;
using NineKgTools.Utils;

namespace NineKgTools.Core.Services.Websites.Bangumi;

public class BangumiSearch
{
    private readonly Config _config;
    private readonly BangumiApi _api;
    private readonly MediaNameSplitterService _splitter;

    public BangumiSearch(Config config, HttpService http, MediaNameSplitterService splitterService)
        : this(config, new BangumiApi(http, config.Website.Bangumi.ApiKey), splitterService) { }

    internal BangumiSearch(Config config, BangumiApi api, MediaNameSplitterService splitter)
    {
        _config = config;
        _api = api;
        _splitter = splitter;
    }

    public async Task<List<MediaSearchResult>?> SearchSubjects(MediaSource mediaSource,
        CancellationToken cancellationToken = default)
    {
        var (results, _) = await SearchAsync(mediaSource.GetFileName(), TopCategory.Unknown, cancellationToken);
        return results.Count == 0 ? null : results;
    }

    internal async Task<PriorityQueue<MediaSearchResult, double>> SearchCandidatesAsync(
        string fileName, TopCategory category, CancellationToken ct)
    {
        var (results, keywords) = await SearchAsync(fileName, category, ct);
        return GeneratePriorityQueueWithRelevanceScoring(results, keywords);
    }

    private async Task<(List<MediaSearchResult> Results, MediaKeywords Keywords)> SearchAsync(
        string fileName, TopCategory category, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var keywords = await _splitter.ExtractKeywordsAsync(Path.GetFileNameWithoutExtension(fileName), ct);
        IdentificationDiagnosticsContext.RecordKeywords(keywords);
        var queries = new SearchQueryBuilder().BuildBangumiSearchQueries(keywords);
        var results = new List<MediaSearchResult>();
        var searchKey = keywords.GetBestSearchKeyword();
        foreach (var query in queries.DistinctBy(q => q.Query).Take(5))
        {
            ct.ThrowIfCancellationRequested();
            await IdentificationDiagnosticsContext.DebugAsync(
                $"[Bangumi] 尝试搜索查询: '{query.Query}' (类型 {query.Type}, 优先级 {query.Priority})");
            var response = await _api.SearchAsync(query.Query, ct);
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
        return (results, keywords);
    }

    // 搜索列表没有漫画标志，必须读取详情后再区分漫画与小说。
    private static bool Supports(SubjectType type, TopCategory category) => type switch
    {
        SubjectType.Book => category is TopCategory.Text or TopCategory.Picture or TopCategory.Unknown,
        SubjectType.Animation => category is TopCategory.Video or TopCategory.Unknown,
        SubjectType.Game => category is TopCategory.Game or TopCategory.Unknown,
        _ => false
    };

    public async Task<BangumiSearchResult?> SearchSubjectsByKeyword(string name,
        CancellationToken cancellationToken = default) => await _api.SearchAsync(name, cancellationToken);

    public PriorityQueue<MediaSearchResult, double> GeneratePriorityQueueWithRelevanceScoring(
        List<MediaSearchResult> searchResults, MediaKeywords keywords) =>
        RelevanceScorer.RankById(BangumiIdValidator.WebsiteName, searchResults, keywords, _config.Identification.MinSimilarity);

    public async Task<int> MatchSubjectIdByName(List<MediaSearchResult> searchResultList, string name,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var keywords = await _splitter.ExtractKeywordsAsync(name, cancellationToken);
        var candidates = GeneratePriorityQueueWithRelevanceScoring(searchResultList, keywords);
        if (!candidates.TryPeek(out var top, out var priority) || !PositiveWebsiteId.TryParse(top.Id, out var id))
            return 0;
        IdentificationDiagnosticsContext.MarkChosen(top.Id, top.Title, -priority);
        return id;
    }
}
