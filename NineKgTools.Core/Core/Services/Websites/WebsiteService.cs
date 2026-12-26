using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Models.Tasks.Diagnostics;
using NineKgTools.Core.Services.Cache;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Tasks.Diagnostics;
using NineKgTools.Core.Services.Tasks.Interfaces;
using NineKgTools.Core.Services.Websites.Search;
using Serilog;

namespace NineKgTools.Core.Services.Websites;

/// <param name="Works">各站点的候选，按匹配度排列。</param>
/// <param name="Failures">没能答复的站点。其他站点的结果仍然可用。</param>
public sealed record WorkSearch(IReadOnlyList<WorkCandidate> Works, IReadOnlyList<SiteFailure> Failures)
{
    /// <summary>没有结果时告诉用户接下来可以做什么。</summary>
    public string? EmptyNote { get; init; }
}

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
                    return Match(hit, WorkMatch.ById(site.Name, hit.ExternalId), source, options, cached: true);
            }
            return new IdentificationOutcome.CacheMiss();
        }

        if (Catalog.Validate(options) is { } errorMessage)
            return new IdentificationOutcome.Unavailable(errorMessage);

        var manual = options.Strategy == IdentificationStrategy.Manual;
        var candidates = options.WebsitePriorityOverride != null
            ? GetWebsitesByPriority(options.WebsitePriorityOverride)
            : GetWebsitesByCategory(source.PossibleTopCategory);
        if (Catalog.Find(preferred) is { } first)
            candidates = options.Strategy == IdentificationStrategy.Hybrid ? candidates.Prepend(first) : [first];

        var failures = new List<SiteFailure>();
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
                    return Match(hit, WorkMatch.ById(site.Name, hit.ExternalId), source, options, cached: true);
                var direct = await QueryAsync(site, id, source, options, reporter, timeout.Token, cancellationToken);
                if (direct is IdentificationOutcome.Matched || manual) return direct;
                if (direct is IdentificationOutcome.SitesFailed error) failures.AddRange(error.Failures);
                if (timeout.IsCancellationRequested) continue;
            }

            var search = await QueryAsync(site, null, source, options, reporter, timeout.Token, cancellationToken);
            if (search is IdentificationOutcome.Matched) return search;
            if (search is IdentificationOutcome.SitesFailed failed) failures.AddRange(failed.Failures);
        }

        cancellationToken.ThrowIfCancellationRequested();
        // 只要有一个站点没答复，就不能断定没有匹配：漏掉的可能正是收录了这部作品的那个。
        if (failures.Count > 0)
            return new IdentificationOutcome.SitesFailed(source.FullPath, source.Id, failures.DistinctBy(f => f.Site).ToArray());
        if (!attempted && (preferred != null || options.WebsitePriorityOverride != null))
            return new IdentificationOutcome.Unavailable("没有可用的指定网站。");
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
        WorkMatch match;
        try
        {
            siteToken.ThrowIfCancellationRequested();
            // 用户给出的名称代替文件名去搜索。手动模式按编号直查，那里的名称是入库标题。
            var name = options.Strategy == IdentificationStrategy.Manual ? null : options.CustomIdentificationName?.Trim();
            var query = string.IsNullOrEmpty(name)
                ? new WebsiteQuery(source.GetFileName(), source.PossibleTopCategory, id, source.IsFolder)
                : new WebsiteQuery(name, source.PossibleTopCategory, id, IsFolder: true);
            query = query with { CrossCheckLimit = options.Timeout / 3 };
            var result = await _providers[site.Name].GetWorkAsync(query, reporter, siteToken);
            siteToken.ThrowIfCancellationRequested();
            work = result?.Work;
            // 用户给出的编号总是可靠的，不由站点决定。
            match = id != null || result == null ? WorkMatch.ById(site.Name, id) : result.Match;
            // 站点按搜索列表判断名称是否一致，读到作品页之后再核对一遍。还有说不通的地方就请用户确认。
            if (result != null && match.Kind == WorkMatchKind.SameTitle)
            {
                if (!TitleMatch.IsNamed(query.Name, query.Category, result.Work))
                    match = match with { Kind = WorkMatchKind.SimilarTitle, IsListedDifferently = true };
                else if (TitleMatch.FindUnexplained(query.Name, query.Category, result.Work) is { } doubt)
                    match = match with { Kind = WorkMatchKind.SimilarTitle, Doubt = doubt };
            }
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
            return await FailAsync(new TimeoutException($"{options.Timeout.TotalSeconds:0.#} 秒内没有答复", ex));
        }
        catch (Exception ex)
        {
            ct.ThrowIfCancellationRequested();
            return await FailAsync(ex);
        }

        if (work == null) return new IdentificationOutcome.NoMatch(source.FullPath, source.Id);
        _cacheService.Store(work, generation, manual: options.Strategy == IdentificationStrategy.Manual);
        return Match(work, match, source, options, cached: false);

        // 说明原因给用户看，异常原文留在任务日志和诊断里供排查。
        async Task<IdentificationOutcome> FailAsync(Exception ex)
        {
            var failure = SiteFailure.From(site.Name, ex);
            var reason = $"{SiteFailure.Describe([failure])}（{ex.Message}）";
            IdentificationDiagnosticsContext.EndLookup(attempt, failure: reason);
            Log.Warning(ex, "站点 {Website} 识别失败", site.Name);
            if (reporter != null) await reporter.WarningAsync($"[{site.Name}] {reason}");
            return new IdentificationOutcome.SitesFailed(source.FullPath, source.Id, [failure]);
        }
    }

    /// <summary>
    /// 在已启用的站点上按名称查找，供用户自己挑选。<paramref name="text"/> 是作品编号或作品页地址时，直接给出那一部，不再搜索。
    /// </summary>
    /// <param name="category">按文件猜出的类型，只影响排序。它可能猜错，所以不据此跳过站点或筛掉结果。</param>
    public async Task<WorkSearch> SearchAsync(string text, TopCategory category, CancellationToken cancellationToken = default)
    {
        text = text.Trim();
        var sites = EnabledCatalog.Sites;
        if (sites.IsEmpty) return new WorkSearch([], []) { EmptyNote = "没有启用任何站点，请先到站点管理里启用。" };
        if (Uri.TryCreate(text, UriKind.Absolute, out var link) && link.Scheme is "http" or "https")
        {
            var works = Direct(site => site.ReadId(link));
            return new WorkSearch(works, [])
            {
                EmptyNote = works.Length > 0 ? null : "没有认出这个地址。请粘贴已启用站点的作品页地址，或者按名称查找。"
            };
        }
        // 纯数字在几个站点上都可能是编号，也可能就是作品名，两种都给出来。
        var byId = text.Any(char.IsAsciiDigit) ? Direct(site => site.IdRule == null ? null : site.NormalizeId(text)) : [];
        if (byId.Any(work => !work.Id.All(char.IsAsciiDigit))) return new WorkSearch(byId, []);

        var answers = await Task.WhenAll(sites.Select(async site =>
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, _config.Identification?.TimeoutSeconds ?? 30)));
            try
            {
                var query = new WebsiteQuery(text, category, IsFolder: true);
                return (Works: await _providers[site.Name].SearchAsync(query, timeout.Token), Failure: (SiteFailure?)null);
            }
            catch (Exception ex)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Log.Warning(ex, "在 {Website} 上按名称查找失败", site.Name);
                return (Works: (IReadOnlyList<WorkCandidate>)[], Failure: SiteFailure.From(site.Name, ex));
            }
        }));
        WorkCandidate[] found = [.. byId, .. answers.SelectMany(a => a.Works).OrderByDescending(work => work.Score)];
        var failures = answers.Select(a => a.Failure).OfType<SiteFailure>().ToArray();
        return new WorkSearch(found, failures)
        {
            EmptyNote = found.Length > 0 ? null : failures.Length > 0 ? "没有拿到结果。" : "没有找到。可以换个写法，或者粘贴作品页的地址。"
        };

        WorkCandidate[] Direct(Func<WebsiteDefinition, string?> read) => sites
            .Select(site => read(site) is { } id ? new WorkCandidate(site.Name, id, $"编号 {id}", null, 1) : null)
            .OfType<WorkCandidate>().ToArray();
    }

    private static IdentificationOutcome.Matched Match(WorkMetadata work, WorkMatch match, MediaSource source,
        IdentificationOptions options, bool cached)
    {
        var preview = work.CreatePreview(source);
        preview.CacheOnly = options.Strategy == IdentificationStrategy.CacheOnly;
        if (cached) IdentificationDiagnosticsContext.RecordCacheHit(work);
        var draft = new MediaDraft(preview, match with { Title = work.Title });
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
