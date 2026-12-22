using HtmlAgilityPack;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Tasks.Diagnostics;
using NineKgTools.Core.Services.Websites.Search;

namespace NineKgTools.Core.Services.Websites.DLsite;

internal sealed class DLsiteSearch(DLsiteClient client, MediaNameSplitterService splitter)
{
    internal static IReadOnlyList<RankedCandidate> Direct(string id, string title)
    {
        var item = new MediaSearchResult
        {
            Id = id, SearchKey = id, Title = title, Url = DLsiteUtils.GetUrlByDLsiteCode(id)
        };
        RankedCandidate[] candidates = [new(item, 1, SameTitle: false)];
        IdentificationDiagnosticsContext.RecordCandidates(candidates, 1);
        return candidates;
    }

    /// <param name="minSimilarity">自动识别时的最低相似度。用户自己挑选时为 null，类型不符的也列出来。</param>
    internal async Task<IReadOnlyList<RankedCandidate>> SearchTitleAsync(string name,
        TopCategory category, double? minSimilarity, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var keywords = await splitter.ExtractKeywordsAsync(name, ct);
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
                var page = await client.LoadAsync(url, ct);
                var rows = page?.DocumentNode.SelectNodes("//ul[@id='search_result_img_box']/li");
                if (rows == null) continue;
                foreach (var row in rows)
                {
                    ct.ThrowIfCancellationRequested();
                    if (Parse(row, query.Query, category) is { } item && (!item.IsOtherType || minSimilarity == null)) results.Add(item);
                }
            }

            await IdentificationDiagnosticsContext.DebugAsync(
                $"[DLsite] 查询 '{query.Query}' 得到 {results.Count - before} 条候选");
            if (results.Count >= 30 || query.Priority >= 80 && results.Count > before) break;
        }

        return RelevanceScorer.RankById(results, keywords, TitleMatch.FromFileName(name, category), minSimilarity);
    }

    private static MediaSearchResult? Parse(HtmlNode row, string query, TopCategory requested)
    {
        var anchor = row.SelectSingleNode(".//div[contains(@class,'multiline_truncate')]/a");
        if (DLsiteUtils.ProductLink(DLsiteWorkPage.Attribute(anchor, "href")) is not { } product) return null;
        var title = DLsiteWorkPage.CleanTitle(DLsiteWorkPage.Text(anchor));
        if (title.Length == 0) return null;

        var category = row.SelectSingleNode(".//dd[contains(@class,'work_category_free_sample')]");
        // 列表缺少分类时保留候选，由详情决定是否匹配。
        var actual = DLsiteWorkPage.Classify(DLsiteWorkPage.Text(category)).TopCategory;
        var url = product.Link.AbsoluteUri;
        DLsiteUtils.AddUrlLocaleSuffix(ref url, DLsiteService.CnLang);
        return new MediaSearchResult
        {
            Id = product.Id, SearchKey = query, Title = title, Url = url,
            Kind = actual == TopCategory.Unknown ? null : actual.GetCnName(),
            IsOtherType = requested != TopCategory.Unknown && actual != TopCategory.Unknown && actual != requested
        };
    }
}
