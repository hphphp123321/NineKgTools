using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Http;
using NineKgTools.Core.Services.Tags;
using NineKgTools.Core.Services.Tasks.Diagnostics;
using NineKgTools.Core.Services.Tasks.Interfaces;

namespace NineKgTools.Core.Services.Websites.DLsite;

public class DLsiteService : IWebsite
{
    public const string CnLang = "zh-CN";
    public WebsiteDefinition Definition => Site;
    public static WebsiteDefinition Site { get; } = new("DLsite",
        [TopCategory.Audio, TopCategory.Video, TopCategory.Game, TopCategory.Picture],
        new("RJ/VJ/BJ + 6-8位数字", "RJ01081508", DLsiteId.Normalize), Settings: static website => website.DLsite,
        ReadLink: static link => link.Host.EndsWith("dlsite.com", StringComparison.OrdinalIgnoreCase) ? DLsiteId.Extract(link.AbsolutePath) : null);

    private readonly Config _config;
    private readonly DLsiteClient _client;
    private readonly DLsiteSearch _search;
    private readonly TagService _tags;

    public DLsiteService(Config config, HttpService http, TagService tagService, MediaNameSplitterService splitterService)
    {
        _config = config;
        _tags = tagService;
        _client = new DLsiteClient(http);
        _search = new DLsiteSearch(_client, splitterService);
    }

    public async Task<IReadOnlyList<WorkCandidate>> SearchAsync(WebsiteQuery query, CancellationToken cancellationToken = default) =>
        RankedCandidate.ForUser(Site.Name, await _search.SearchTitleAsync(query.Name, query.Category, null, cancellationToken));

    public async Task<WebsiteResult?> GetWorkAsync(WebsiteQuery query,
        IProgressReporter? progressReporter = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var useSelenium = _config.Website.DLsite.UseSeleniumForRating;
        if (await FindPageAsync(query, cancellationToken) is not { } found) return null;
        var (page, match) = found;
        if (progressReporter != null)
            await progressReporter.DebugAsync($"[DLsite] 作品 {page.Id} {page.Title}，分类 {page.Category.Name}");

        var tags = await _tags.ResolveWorkTagsAsync(page.TagNames, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var rating = useSelenium ? await _client.RatingAsync(page.Link, progressReporter, cancellationToken) : 0;
        cancellationToken.ThrowIfCancellationRequested();
        return new WebsiteResult(new WorkMetadata(Site.Name, page.Id, page.Title, page.Details())
        {
            CategoryId = page.Category.Id, CategoryName = page.Category.Name, Category = page.Category.TopCategory,
            Summary = page.Summary, Description = page.Description, ReleaseDate = page.ReleaseDate,
            Tags = tags, Circle = page.Circle, Rating = rating, Links = [page.Link],
            Poster = page.Poster, Pictures = page.Pictures
        }, match);
    }

    private async Task<(DLsiteWorkPage Page, WorkMatch Match)?> FindPageAsync(WebsiteQuery query, CancellationToken ct)
    {
        if (query.ExternalId != null)
        {
            var id = DLsiteId.Normalize(query.ExternalId.Trim());
            if (id == null || await ReadPageAsync(id, DLsiteUtils.GetUrlByDLsiteCode(id)!, ct) is not { } direct) return null;
            return (direct, WorkMatch.ById(Site.Name, direct.Id));
        }

        var code = DLsiteUtils.TryGetDLsiteCodeByName(query.FileName);
        var candidates = code != null
            ? DLsiteSearch.Direct(code, query.Name)
            : await _search.SearchTitleAsync(query.Name, query.Category, _config.Identification.MinSimilarity, ct);

        foreach (var candidate in candidates)
        {
            if (await ReadAsync(candidate, ct) is not { } page) continue;
            IdentificationDiagnosticsContext.MarkChosen(page.Id, candidate.Score);
            // 文件名里写着编号，和用户直接指定编号一样可靠。
            return (page, code != null ? WorkMatch.ById(Site.Name, page.Id)
                : await RankedCandidate.MatchAsync(Site.Name, query, candidate, candidates, async (other, token) => await ReadAsync(other, token) != null, ct));
        }
        return null;

        async Task<DLsiteWorkPage?> ReadAsync(RankedCandidate candidate, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var page = await ReadPageAsync(candidate.Item.Id, candidate.Item.Url!, token);
            if (page == null || code != null || query.Category == TopCategory.Unknown || query.Category == page.Category.TopCategory) return page;
            await IdentificationDiagnosticsContext.DebugAsync($"[DLsite] 跳过 {page.Id}，详情分类为 {page.Category.Name}");
            return null;
        }
    }

    private async Task<DLsiteWorkPage?> ReadPageAsync(string id, string url, CancellationToken ct)
    {
        var document = await _client.LoadAsync(url, ct);
        if (document == null) return null;
        var page = new DLsiteWorkPage(document, id);
        return page.Category.TopCategory == TopCategory.Unknown ? null : page;
    }
}
