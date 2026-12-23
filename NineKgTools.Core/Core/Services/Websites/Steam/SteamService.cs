using System.Globalization;
using System.Text.Json;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Http;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Tags;
using NineKgTools.Core.Services.Tasks.Diagnostics;
using NineKgTools.Core.Services.Tasks.Interfaces;
using NineKgTools.Core.Services.Websites.Search;
using NineKgTools.Core.Services.Websites.Steam.Models;

namespace NineKgTools.Core.Services.Websites.Steam;

/// <summary>
/// Steam网站服务，通过公开Storefront API获取游戏数据
/// </summary>
public partial class SteamService(Config config, HttpService http, TagService tagService, MediaNameSplitterService splitterService)
    : IWebsite
{
    private readonly SteamSearch _steamSearch = new(http, splitterService);

    private const string StorefrontBaseUrl = "https://store.steampowered.com/api";

    public WebsiteDefinition Definition => Site;
    public static WebsiteDefinition Site { get; } = new("Steam",
        [TopCategory.Game, TopCategory.Unknown],
        new("Steam AppID（纯数字）", "730", PositiveWebsiteId.Normalize), Settings: static website => website.Steam,
        Locale: static website => website.Steam.GetLocale(),
        ReadLink: WebsiteDefinition.LinkUnder("app", "store.steampowered.com", "steamcommunity.com"));

    public async Task<IReadOnlyList<WorkCandidate>> SearchAsync(WebsiteQuery query, CancellationToken cancellationToken = default) =>
        RankedCandidate.ForUser(Site.Name, await _steamSearch.SearchCandidatesAsync(query.Name, null, cancellationToken));

    public async Task<WebsiteResult?> GetWorkAsync(WebsiteQuery query,
        IProgressReporter? progressReporter = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var locale = config.Website.Steam.GetLocale();
        int appId;
        var match = WorkMatch.ById(Site.Name, query.ExternalId);
        IReadOnlyList<RankedCandidate> candidates = [];
        if (query.ExternalId is { } id)
        {
            if (!PositiveWebsiteId.TryParse(id.Trim(), out appId))
            {
                if (progressReporter != null) await progressReporter.WarningAsync("[Steam] AppID 格式无效");
                return null;
            }
        }
        else
        {
            if (progressReporter != null) await progressReporter.DebugAsync($"[Steam] 开始解析: {query.FileName}");
            candidates = await _steamSearch.SearchCandidatesAsync(query.Name, config.Identification.MinSimilarity, cancellationToken);
            if (candidates.Count == 0) return null;
            var (top, score, _) = candidates[0];
            IdentificationDiagnosticsContext.MarkChosen(top.Id, score);
            await IdentificationDiagnosticsContext.DebugAsync($"[Steam] 选中候选: AppID={top.Id} (得分 {score:F3}) {top.Title}");
            appId = int.Parse(top.Id, CultureInfo.InvariantCulture);
        }

        if (progressReporter != null) await progressReporter.DebugAsync($"[Steam] 获取 AppID {appId} 的详情");
        var data = await FetchAppDetailsAsync(appId, locale, cancellationToken);
        if (data == null)
        {
            if (progressReporter != null) await progressReporter.DebugAsync($"[Steam] AppID {appId} 没有可用的游戏详情");
            return null;
        }
        if (candidates.Count > 0)
            match = await RankedCandidate.MatchAsync(Site.Name, query, candidates[0], candidates, async (other, token) =>
                await FetchAppDetailsAsync(int.Parse(other.Item.Id, CultureInfo.InvariantCulture), locale, token) != null, cancellationToken);

        var work = await CreateGameAsync(data, locale, progressReporter, cancellationToken);
        // 搜索列表多半给出英文名，作品页给出的是设置里那种语言的名字。对不上时再看一眼英文名，两个都留着，都能搜到。
        if (match.Kind == WorkMatchKind.SameTitle && locale.Language != English && !TitleMatch.IsNamed(query.Name, TopCategory.Game, work) &&
            await query.CrossCheckAsync("Steam 英文名", async token => (await FetchAppDetailsAsync(appId, locale with { Language = English }, token))?.Name?.Trim(),
                otherwise: null, cancellationToken) is { } english && english != data.Name)
            work = work with { AliasTitles = [english] };
        return new WebsiteResult(work, match);
    }

    private const string English = "english";

    private async Task<SteamAppData?> FetchAppDetailsAsync(int appId, WebsiteLocale locale, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = appId.ToString(CultureInfo.InvariantCulture);
        var url = $"{StorefrontBaseUrl}/appdetails?appids={key}&cc={Uri.EscapeDataString(locale.CountryCode)}&l={Uri.EscapeDataString(locale.Language)}";
        var response = await http.Get(url, cancellationToken: ct);
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(response))
            throw new InvalidDataException($"Steam AppID {key} 的详情响应为空");

        var envelope = JsonSerializer.Deserialize<Dictionary<string, SteamAppDetailsEntry>>(response);
        if (envelope?.GetValueOrDefault(key) is not { } entry)
            throw new JsonException($"Steam 详情缺少 AppID {key} 对应的条目");

        // 明确的不可用和非游戏按未命中处理。损坏的响应不能形成候选或污染其他作品的缓存。
        if (!entry.Success) return null;
        if (entry.Data is not { } data || data.SteamAppid != appId || string.IsNullOrWhiteSpace(data.Type))
            throw new JsonException($"Steam AppID {key} 的详情缺失或编号不一致");
        if (!string.Equals(data.Type, "game", StringComparison.OrdinalIgnoreCase)) return null;
        if (string.IsNullOrWhiteSpace(data.Name)) throw new JsonException($"Steam AppID {key} 缺少游戏名称");
        return data;
    }
}
