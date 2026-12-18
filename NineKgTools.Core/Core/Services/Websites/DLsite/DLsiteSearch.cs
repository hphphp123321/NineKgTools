using HtmlAgilityPack;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Http;
using NineKgTools.Core.Services.Tasks.Diagnostics;
using NineKgTools.Core.Services.Websites.Search;

namespace NineKgTools.Core.Services.Websites.DLsite;

public class DLsiteSearch
{
    private readonly Config _config;
    private readonly DLsiteClient _client;
    private readonly MediaNameSplitterService _splitter;

    // 兼容旧构造入口。搜索不再依赖负责生成作品资料的服务。
    public DLsiteSearch(Config config, HttpService http, DLsiteService dlsiteService, MediaNameSplitterService splitterService)
        : this(config, new DLsiteClient(http), splitterService) { }

    internal DLsiteSearch(Config config, DLsiteClient client, MediaNameSplitterService splitter)
    {
        _config = config;
        _client = client;
        _splitter = splitter;
    }

    public Task<PriorityQueue<MediaSearchResult, double>> TrySearchUrlsByName(string name,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return DLsiteUtils.TryGetDLsiteCodeByName(name) is { } id
            ? Task.FromResult(Direct(id, name))
            : SearchTitleAsync(name, TopCategory.Unknown, cancellationToken);
    }

    internal static PriorityQueue<MediaSearchResult, double> Direct(string id, string title)
    {
        var queue = new PriorityQueue<MediaSearchResult, double>();
        queue.Enqueue(new MediaSearchResult
        {
            Id = id, SearchKey = id, Title = title, Url = DLsiteUtils.GetUrlByDLsiteCode(id),
            Category = StaticCategories.Unknown
        }, -1);
        IdentificationDiagnosticsContext.RecordCandidates(queue, 1, 0);
        return queue;
    }

    internal async Task<PriorityQueue<MediaSearchResult, double>> SearchTitleAsync(string name,
        TopCategory category, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var keywords = await _splitter.ExtractKeywordsAsync(name, ct);
        IdentificationDiagnosticsContext.RecordKeywords(keywords);
        var queries = new MultiKeywordSearchStrategy().GenerateSearchQueries(keywords);
        var results = new List<MediaSearchResult>();
        foreach (var query in queries.DistinctBy(q => q.Query).Take(5))
        {
            ct.ThrowIfCancellationRequested();
            var before = results.Count;
            foreach (var section in new[] { "maniax", "books", "pro" })
            {
                var url = SearchQueryBuilder.DLsiteSearchUrl(query.Query, section, DLsiteService.CnLang);
                var page = await _client.LoadAsync(url, ct);
                var rows = page?.DocumentNode.SelectNodes("//ul[@id='search_result_img_box']/li");
                if (rows == null) continue;
                foreach (var row in rows)
                {
                    ct.ThrowIfCancellationRequested();
                    if (Parse(row, query.Query) is not { } item) continue;
                    // 列表缺少分类时保留候选，由详情决定是否匹配。
                    if (category != TopCategory.Unknown && item.Category.TopCategory != TopCategory.Unknown &&
                        item.Category.TopCategory != category) continue;
                    results.Add(item);
                }
            }

            await IdentificationDiagnosticsContext.DebugAsync(
                $"[DLsite] 查询 '{query.Query}' 得到 {results.Count - before} 条候选");
            if (results.Count >= 30 || query.Priority >= 80 && results.Count > before) break;
        }

        return RelevanceScorer.RankById(DLsiteIdValidator.WebsiteName, results, keywords, _config.Identification.MinSimilarity);
    }

    private static MediaSearchResult? Parse(HtmlNode row, string query)
    {
        var anchor = row.SelectSingleNode(".//div[contains(@class,'multiline_truncate')]/a");
        if (DLsiteUtils.ProductLink(DLsiteWorkPage.Attribute(anchor, "href")) is not { } product) return null;
        var title = DLsiteWorkPage.CleanTitle(DLsiteWorkPage.Text(anchor));
        if (title.Length == 0) return null;

        var category = row.SelectSingleNode(".//dd[contains(@class,'work_category_free_sample')]");
        var image = row.SelectSingleNode(".//img[@ref='popup_img']");
        var poster = DLsiteWorkPage.ImageUrl(DLsiteWorkPage.Attribute(image, "src"));
        var url = product.Link.AbsoluteUri;
        DLsiteUtils.AddUrlLocaleSuffix(ref url, DLsiteService.CnLang);
        return new MediaSearchResult
        {
            Id = product.Id, SearchKey = query, Title = title, Url = url,
            Category = DLsiteWorkPage.Classify(DLsiteWorkPage.Text(category)),
            Poster = poster == null ? null : new Image(poster)
        };
    }
}
