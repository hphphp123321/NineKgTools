using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Http;
using NineKgTools.Core.Services.Tags;
using NineKgTools.Core.Services.Tasks.Diagnostics;
using NineKgTools.Core.Services.Tasks.Interfaces;

namespace NineKgTools.Core.Services.Websites.DLsite;

public class DLsiteService : MetadataWebsiteProvider
{
    public const string CnLang = "zh-CN";
    public static WebsiteDefinition Site { get; } = new(DLsiteIdValidator.WebsiteName,
        [TopCategory.Audio, TopCategory.Video, TopCategory.Game, TopCategory.Picture],
        new DLsiteIdValidator(), Settings: static website => website.DLsite);

    private readonly DLsiteClient _client;
    private readonly DLsiteSearch _search;
    private readonly TagService _tags;

    public DLsiteService(Config config, HttpService http, TagService tagService, MediaNameSplitterService splitterService)
        : base(config, Site)
    {
        _tags = tagService;
        _client = new DLsiteClient(http);
        _search = new DLsiteSearch(config, _client, splitterService);
    }

    public override Task<PriorityQueue<MediaSearchResult, double>> SearchMediaAsync(MediaSource mediaSource,
        CancellationToken cancellationToken = default) =>
        _search.TrySearchUrlsByName(Path.GetFileNameWithoutExtension(mediaSource.GetFileName()), cancellationToken);

    public override async Task<WorkMetadata?> GetWorkAsync(WebsiteQuery query,
        IProgressReporter? progressReporter = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var useSelenium = Settings.DLsite.UseSeleniumForRating;
        var page = await FindPageAsync(query, cancellationToken);
        if (page == null) return null;
        if (progressReporter != null)
            await progressReporter.DebugAsync($"[DLsite] 作品 {page.Id} {page.Title}，分类 {page.Category.Name}");

        var tags = await ResolveTagsAsync(_tags, page.TagNames, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var rating = useSelenium ? await _client.RatingAsync(page.Link, progressReporter, cancellationToken) : 0;
        cancellationToken.ThrowIfCancellationRequested();
        return new WorkMetadata(Name, page.Id, page.Title, page.Details())
        {
            CategoryId = page.Category.Id, CategoryName = page.Category.Name, Category = page.Category.TopCategory,
            Summary = page.Summary, Description = page.Description, ReleaseDate = page.ReleaseDate,
            Tags = tags, Circle = page.Circle, Rating = rating, Links = [page.Link],
            Poster = page.Poster, Pictures = page.Pictures
        };
    }

    private async Task<DLsiteWorkPage?> FindPageAsync(WebsiteQuery query, CancellationToken ct)
    {
        if (query.ExternalId != null)
        {
            var id = DLsiteIdValidator.Normalize(query.ExternalId.Trim());
            if (id == null) return null;
            return await ReadPageAsync(id, DLsiteUtils.GetUrlByDLsiteCode(id)!, ct);
        }

        var name = Path.GetFileNameWithoutExtension(query.FileName);
        var code = DLsiteUtils.TryGetDLsiteCodeByName(query.FileName);
        var candidates = code != null
            ? DLsiteSearch.Direct(code, name)
            : await _search.SearchTitleAsync(name, query.Category, ct);

        while (candidates.TryDequeue(out var candidate, out var priority))
        {
            ct.ThrowIfCancellationRequested();
            var page = await ReadPageAsync(candidate.Id, candidate.Url!, ct);
            if (page == null) continue;
            if (code == null && query.Category != TopCategory.Unknown && query.Category != page.Category.TopCategory)
            {
                await IdentificationDiagnosticsContext.DebugAsync($"[DLsite] 跳过 {page.Id}，详情分类为 {page.Category.Name}");
                continue;
            }
            IdentificationDiagnosticsContext.MarkChosen(page.Id, page.Title, -priority);
            return page;
        }
        return null;
    }

    private async Task<DLsiteWorkPage?> ReadPageAsync(string id, string url, CancellationToken ct)
    {
        var document = await _client.LoadAsync(url, ct);
        if (document == null) return null;
        var page = new DLsiteWorkPage(document, id);
        return page.Category.TopCategory == TopCategory.Unknown ? null : page;
    }
}
