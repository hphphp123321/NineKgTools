using System.Text.Json;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Services.Http;
using NineKgTools.Core.Services.Tasks.Diagnostics;
using NineKgTools.Core.Services.Websites.Search;
using NineKgTools.Core.Services.Websites.Steam.Models;

namespace NineKgTools.Core.Services.Websites.Steam;

internal sealed class SteamSearch(HttpService http, MediaNameSplitterService splitter)
{
    private const string SearchEndpoint = "https://steamcommunity.com/actions/SearchApps/";

    internal async Task<IReadOnlyList<RankedCandidate>> SearchCandidatesAsync(string name, double? minSimilarity,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // 搜索和评分复用同一份关键词，避免重复分词或请求 AI。
        var keywords = await splitter.ExtractKeywordsAsync(name, cancellationToken);
        IdentificationDiagnosticsContext.RecordKeywords(keywords);
        await IdentificationDiagnosticsContext.DebugAsync(
            $"[Steam] 关键词解析: 主={keywords.PrimaryKeyword}" +
            $"{(string.IsNullOrEmpty(keywords.ProductCode) ? "" : $" 产品代码={keywords.ProductCode}")}" +
            $"{(string.IsNullOrEmpty(keywords.CircleName) ? "" : $" 社团={keywords.CircleName}")}" +
            $"{(keywords.SecondaryKeywords?.Count > 0 ? $" 副={string.Join(",", keywords.SecondaryKeywords)}" : "")}");

        var queries = new SearchQueryBuilder().BuildBangumiSearchQueries(keywords);
        var results = new List<MediaSearchResult>();
        foreach (var query in queries.DistinctBy(q => q.Query).Take(5))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var apps = await SearchAppsByKeyword(query.Query, cancellationToken);
            var before = results.Count;
            foreach (var app in apps)
            {
                if (PositiveWebsiteId.Normalize(app.Appid) is not { } id || string.IsNullOrWhiteSpace(app.Name))
                    continue;
                results.Add(new MediaSearchResult
                {
                    Id = id, SearchKey = query.Query, Title = app.Name, Url = $"https://store.steampowered.com/app/{id}", Kind = "游戏"
                });
            }

            await IdentificationDiagnosticsContext.DebugAsync(
                $"[Steam] 查询 '{query.Query}' 得到 {results.Count - before} 条候选");
            if (results.Count >= 30 || query.Priority >= 80 && results.Count > before) break;
        }

        return RelevanceScorer.RankById(results, keywords, TitleMatch.FromFileName(name, TopCategory.Game), minSimilarity);
    }

    /// <summary>
    /// 通过关键字调用 Steam Community 的 SearchApps 接口
    /// </summary>
    private async Task<List<SteamSearchAppResult>> SearchAppsByKeyword(string query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var url = SearchEndpoint + Uri.EscapeDataString(query);
        var response = await http.Get(url, cancellationToken: cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(response))
            throw new InvalidDataException("Steam 搜索返回空响应");

        return JsonSerializer.Deserialize<List<SteamSearchAppResult>>(response)
            ?? throw new JsonException("Steam 搜索缺少结果列表");
    }
}
