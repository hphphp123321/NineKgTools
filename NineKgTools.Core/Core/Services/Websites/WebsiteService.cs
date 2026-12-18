using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Models.Tasks.Diagnostics;
using NineKgTools.Core.Services.Cache;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Tasks.Diagnostics;
using NineKgTools.Core.Services.Tasks.Interfaces;
using Serilog;

namespace NineKgTools.Core.Services.Websites;

public sealed class WebsiteService
{
    private readonly IdentificationCacheService _cacheService;
    private readonly Config _config;
    private readonly Dictionary<string, IWebsite> _providers;
    public WebsiteCatalog Catalog { get; }
    public WebsiteCatalog EnabledCatalog => new(Catalog.Sites.Where(site => site.IsEnabled(_config.Website)));

    // 首选当前分类，再按固定顺序回退。
    private static readonly TopCategory[] PriorityOrder =
        [TopCategory.Unknown, TopCategory.Audio, TopCategory.Video, TopCategory.Game, TopCategory.Text, TopCategory.Picture];

    public WebsiteService(Config config, IEnumerable<IWebsite> websites, IdentificationCacheService cacheService)
    {
        _config = config;
        _cacheService = cacheService;
        var providers = websites.ToArray();
        Catalog = new WebsiteCatalog(providers.Select(site => site.Definition));
        _providers = providers.ToDictionary(site => site.Definition.Name, StringComparer.OrdinalIgnoreCase);
    }

    public async Task<IdentificationOutcome> IdentifyAsync(MediaSource source, IdentificationOptions? options = null,
        IProgressReporter? reporter = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        options ??= new IdentificationOptions { Timeout = TimeSpan.FromSeconds(_config.Identification?.TimeoutSeconds ?? 30) };
        var preferred = options.PreferredWebsite;
        if (options.Strategy == IdentificationStrategy.CacheOnly)
        {
            IEnumerable<string> names = preferred != null ? [preferred] : options.WebsiteIds?.Keys.AsEnumerable() ?? [];
            foreach (var name in names)
            {
                if (Catalog.Find(name) is not { } site || !site.IsEnabled(_config.Website)) continue;
                if (!options.SkipCache && options.GetWebsiteId(name) is { } id && _cacheService.Find(site, id) is { } hit)
                    return Match(hit, source, options, cached: true);
            }
            return new IdentificationOutcome.CacheMiss();
        }

        if (Catalog.Validate(options) is { } errorMessage)
            return new IdentificationOutcome.Unavailable(errorMessage, false);

        var manual = options.Strategy == IdentificationStrategy.Manual;
        var candidates = options.WebsitePriorityOverride != null
            ? GetWebsitesByPriority(options.WebsitePriorityOverride)
            : GetWebsitesByCategory(source.PossibleTopCategory);
        if (Catalog.Find(preferred) is { } first)
            candidates = options.Strategy == IdentificationStrategy.Hybrid ? candidates.Prepend(first) : [first];

        IdentificationOutcome.Unavailable? failure = null;
        var attempted = false;
        foreach (var site in candidates.DistinctBy(w => w.Name, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!site.IsEnabled(_config.Website))
            {
                IdentificationDiagnosticsContext.RecordSkippedWebsite(site.Name, "网站未启用");
                continue;
            }
            if (!string.Equals(site.Name, preferred, StringComparison.OrdinalIgnoreCase) &&
                !site.Supports(source.PossibleTopCategory))
            {
                IdentificationDiagnosticsContext.RecordSkippedWebsite(site.Name, $"不支持分类 {source.PossibleTopCategory}");
                continue;
            }

            attempted = true;
            if (reporter != null) await reporter.ReportAsync($"尝试网站: {site.Name}");
            cancellationToken.ThrowIfCancellationRequested();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(options.Timeout);
            if (site.NormalizeId(options.GetWebsiteId(site.Name)) is { } id)
            {
                if (!manual && !options.SkipCache && options.Strategy != IdentificationStrategy.ForceRefresh &&
                    _cacheService.Find(site, id) is { } hit)
                    return Match(hit, source, options, cached: true);
                var direct = await QueryAsync(site, id, source, options, reporter, timeout.Token, cancellationToken);
                if (direct is IdentificationOutcome.Matched || manual) return direct;
                if (direct is IdentificationOutcome.Unavailable error) failure = error;
                if (timeout.IsCancellationRequested) continue;
            }

            var search = await QueryAsync(site, null, source, options, reporter, timeout.Token, cancellationToken);
            if (search is IdentificationOutcome.Matched) return search;
            if (search is IdentificationOutcome.Unavailable unavailable) failure = unavailable;
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (failure != null) return failure;
        if (!attempted && (preferred != null || options.WebsitePriorityOverride != null))
            return new IdentificationOutcome.Unavailable("没有可用的指定网站。", false);
        return new IdentificationOutcome.NoMatch(source.FullPath, source.Id);
    }

    private async Task<IdentificationOutcome> QueryAsync(WebsiteDefinition site, string? id, MediaSource source,
        IdentificationOptions options, IProgressReporter? reporter, CancellationToken siteToken, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var attempt = IdentificationDiagnosticsContext.BeginAttempt(site.Name,
            id == null ? WebsiteAttemptSource.Search : WebsiteAttemptSource.ById, id);
        var generation = _cacheService.Generation;
        WorkMetadata? work;
        try
        {
            siteToken.ThrowIfCancellationRequested();
            var query = new WebsiteQuery(source.GetFileName(), source.PossibleTopCategory, id);
            work = await _providers[site.Name].GetWorkAsync(query, reporter, siteToken);
            siteToken.ThrowIfCancellationRequested();
            if (work != null)
            {
                var actual = site.NormalizeId(work.ExternalId);
                if (work.Website != site.Name || (work.ExternalId != null && actual == null) ||
                    (id != null && actual != id))
                    throw new InvalidDataException($"{site.Name} 返回的站点名称或作品 ID 无效");
                if (actual != work.ExternalId) work = work with { ExternalId = actual };
            }
            IdentificationDiagnosticsContext.EndLookup(attempt, work);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            IdentificationDiagnosticsContext.EndLookup(attempt, noMatchReason: "用户取消");
            throw new OperationCanceledException(ct);
        }
        catch (Exception ex) when (siteToken.IsCancellationRequested)
        {
            var timeout = new TimeoutException($"{site.Name} 识别超时", ex);
            IdentificationDiagnosticsContext.EndLookup(attempt, exception: timeout);
            if (reporter != null) await reporter.WarningAsync(timeout.Message);
            return new IdentificationOutcome.Unavailable(timeout.Message, true);
        }
        catch (Exception ex)
        {
            ct.ThrowIfCancellationRequested();
            IdentificationDiagnosticsContext.EndLookup(attempt, exception: ex);
            Log.Warning(ex, "站点 {Website} 识别失败", site.Name);
            if (reporter != null) await reporter.WarningAsync($"[{site.Name}] 识别异常，跳过: {ex.Message}");
            return new IdentificationOutcome.Unavailable($"{site.Name} 识别异常: {ex.Message}", true);
        }

        if (work == null) return new IdentificationOutcome.NoMatch(source.FullPath, source.Id);
        _cacheService.Store(work, generation, manual: options.Strategy == IdentificationStrategy.Manual);
        return Match(work, source, options, cached: false);
    }

    private static IdentificationOutcome.Matched Match(WorkMetadata work, MediaSource source,
        IdentificationOptions options, bool cached)
    {
        var preview = work.CreatePreview(source);
        preview.CacheOnly = options.Strategy == IdentificationStrategy.CacheOnly;
        if (cached) IdentificationDiagnosticsContext.RecordCacheHit(work);
        var draft = new MediaDraft(preview);
        draft.PrepareRefresh(options.Strategy == IdentificationStrategy.Manual ? options.CustomIdentificationName : null);
        return new IdentificationOutcome.Matched(work, draft);
    }

    private IEnumerable<WebsiteDefinition> GetWebsitesByPriority(IEnumerable<string> priority)
    {
        foreach (var name in priority)
        {
            if (Catalog.Find(name) is { } site) yield return site;
            else Log.Warning("优先级中包含未注册的网站 {WebsiteName}", name);
        }
    }

    private IEnumerable<WebsiteDefinition> GetWebsitesByCategory(TopCategory category)
    {
        var priority = _config.Website.Priority;
        var order = PriorityOrder.Where(c => c != category).Prepend(category);
        return GetWebsitesByPriority(order.SelectMany(c => priority.For(c)));
    }
}
