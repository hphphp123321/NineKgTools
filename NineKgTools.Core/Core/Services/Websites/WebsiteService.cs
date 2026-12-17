using NineKgTools.Core.Models.Cache;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Models.Tasks.Diagnostics;
using NineKgTools.Core.Services.Cache;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Tasks.Diagnostics;
using NineKgTools.Core.Services.Tasks.Interfaces;
using Serilog;

namespace NineKgTools.Core.Services.Websites;

public class WebsiteService
{
    private readonly IdentificationCacheService _cacheService;
    private readonly Config _config;
    private readonly TimeSpan _defaultTimeout;
    public WebsiteCatalog Catalog { get; }
    public WebsiteCatalog EnabledCatalog => new(WebsiteNameMap.Values.Select(w => w.Definition)
        .Where(site => site.IsEnabled(_config.Website)));

    public Dictionary<string, IWebsite> WebsiteNameMap { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<TopCategory, List<IWebsite>> Websites { get; } = [];

    // 旧配置的跨分类回退顺序与 TopCategory 的枚举顺序不同。
    private static readonly TopCategory[] PriorityOrder =
        [TopCategory.Unknown, TopCategory.Audio, TopCategory.Video, TopCategory.Game, TopCategory.Text, TopCategory.Picture];

    public WebsiteService(Config config, IEnumerable<IWebsite> websites, IdentificationCacheService cacheService)
    {
        _config = config;
        _cacheService = cacheService;
        _defaultTimeout = TimeSpan.FromSeconds(config.Identification?.TimeoutSeconds ?? 30);
        foreach (var site in websites)
        {
            if (site.Definition.Name != site.Name || !WebsiteNameMap.TryAdd(site.Name, site))
                throw new InvalidOperationException($"识别网站重复注册或名称不一致，请检查 {site.Name}");
        }

        Catalog = new WebsiteCatalog(WebsiteNameMap.Values.Select(w => w.Definition));
        foreach (var category in PriorityOrder)
            Websites[category] = [.. GetWebsitesByPriority(config.Website.Priority.For(category))];
    }

    public void LogWebsites()
    {
        foreach (var (topCategory, websiteList) in Websites)
        {
            var websiteNames = websiteList.Select(website => website.Name).ToList();
            Log.Debug("顶层分类：{TopCategory}，网站：{WebsiteNames}", topCategory, websiteNames);
        }
    }

    /// <summary>
    /// 获取媒体信息的对外接口
    /// </summary>
    /// <param name="mediaSource">包装好的媒体源</param>
    /// <returns></returns>
    public async Task<MediaBase?> GetMediaInfoAsync(MediaSource mediaSource)
    {
        return await GetMediaInfoAsync(mediaSource, null, null, CancellationToken.None);
    }

    public async Task<MediaBase?> GetMediaInfoAsync(MediaSource mediaSource, IdentificationOptions? options,
        IProgressReporter? progressReporter = null, CancellationToken cancellationToken = default)
    {
        var outcome = await IdentifyAsync(mediaSource, options, progressReporter, cancellationToken);
        return (outcome as IdentificationOutcome.Matched)?.Draft.Preview;
    }

    internal async Task<IdentificationOutcome> IdentifyAsync(MediaSource source, IdentificationOptions? options,
        IProgressReporter? reporter, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        options ??= new IdentificationOptions { Timeout = _defaultTimeout };
        var preferred = options.PreferredWebsite;
        if (options.Strategy == IdentificationStrategy.CacheOnly)
        {
            IEnumerable<string> names = preferred != null ? [preferred] : options.WebsiteIds?.Keys.AsEnumerable() ?? [];
            foreach (var name in names)
            {
                var id = options.GetWebsiteId(name)?.Trim();
                if (id == null || !WebsiteNameMap.TryGetValue(name, out var site) || !site.Definition.IsEnabled(_config.Website) ||
                    Catalog.ValidateId(name, id) != null) continue;
                if (_cacheService.Find(site.Name, id, options) is { } hit)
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
        if (!string.IsNullOrEmpty(preferred))
        {
            var first = WebsiteNameMap[preferred];
            candidates = options.Strategy == IdentificationStrategy.Hybrid ? candidates.Prepend(first) : [first];
        }

        IdentificationOutcome.Unavailable? failure = null;
        var attempted = false;
        foreach (var site in candidates.DistinctBy(w => w.Name, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            if (!site.Definition.IsEnabled(_config.Website))
            {
                IdentificationDiagnosticsContext.RecordSkippedWebsite(site.Name, "网站未启用");
                continue;
            }
            if (!string.Equals(site.Name, preferred, StringComparison.OrdinalIgnoreCase) &&
                !site.Definition.Supports(source.PossibleTopCategory))
            {
                IdentificationDiagnosticsContext.RecordSkippedWebsite(site.Name, $"不支持分类 {source.PossibleTopCategory}");
                continue;
            }

            attempted = true;
            if (reporter != null) await reporter.ReportAsync($"尝试网站: {site.Name}");
            ct.ThrowIfCancellationRequested();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(options.Timeout);
            var id = options.GetWebsiteId(site.Name)?.Trim();
            if (!string.IsNullOrWhiteSpace(id))
            {
                if (!manual && _cacheService.Find(site.Name, id, options) is { } hit)
                    return Match(hit, source, options, cached: true);
                var direct = await QueryAsync(site, id, source, options, reporter, timeout.Token, ct);
                if (direct is IdentificationOutcome.Matched || manual) return direct;
                if (direct is IdentificationOutcome.Unavailable error) failure = error;
                if (timeout.IsCancellationRequested) continue;
            }

            var search = await QueryAsync(site, null, source, options, reporter, timeout.Token, ct);
            if (search is IdentificationOutcome.Matched) return search;
            if (search is IdentificationOutcome.Unavailable unavailable) failure = unavailable;
        }

        ct.ThrowIfCancellationRequested();
        if (failure != null) return failure;
        if (!attempted && (preferred != null || options.WebsitePriorityOverride != null))
            return new IdentificationOutcome.Unavailable("没有可用的指定网站。", false);
        return new IdentificationOutcome.NoMatch(source.FullPath, source.Id);
    }

    private async Task<IdentificationOutcome> QueryAsync(IWebsite site, string? id, MediaSource source,
        IdentificationOptions? options, IProgressReporter? reporter, CancellationToken siteToken, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var attempt = IdentificationDiagnosticsContext.BeginAttempt(site.Name,
            id == null ? WebsiteAttemptSource.Search : WebsiteAttemptSource.ById, id);
        var generation = _cacheService.Generation;
        var provider = site as MetadataWebsiteProvider;
        WorkMetadata? work;
        try
        {
            siteToken.ThrowIfCancellationRequested();
            if (provider != null)
            {
                work = await provider.GetWorkAsync(WebsiteQuery.From(source, id), reporter, siteToken);
                if (work != null && (work.Website != site.Name ||
                    work.ExternalId != null && !site.Definition.IsValidId(work.ExternalId)))
                    throw new InvalidDataException($"{site.Name} 返回的站点名称或作品 ID 无效");
            }
            else
            {
                // 旧接口允许修改来源。副本和实体只在兼容路径中使用。
                var media = id == null
                    ? await site.GetMediaInfoAsync(source.Copy(), reporter, siteToken)
                    : await site.GetMediaInfoAsync(id, source.Copy(), reporter, siteToken);
                siteToken.ThrowIfCancellationRequested();
                work = media == null ? null : WebsiteMetadata.Capture(site.Name, id ?? attempt?.ResultId, media);
            }
            siteToken.ThrowIfCancellationRequested();
            IdentificationDiagnosticsContext.EndLookup(attempt, work);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            IdentificationDiagnosticsContext.EndAttempt(attempt, null, null, "用户取消");
            throw new OperationCanceledException(ct);
        }
        catch (Exception ex) when (siteToken.IsCancellationRequested)
        {
            var timeout = new TimeoutException($"{site.Name} 识别超时", ex);
            IdentificationDiagnosticsContext.EndAttempt(attempt, null, timeout);
            if (reporter != null) await reporter.WarningAsync(timeout.Message);
            return new IdentificationOutcome.Unavailable(timeout.Message, true);
        }
        catch (Exception ex)
        {
            ct.ThrowIfCancellationRequested();
            IdentificationDiagnosticsContext.EndAttempt(attempt, null, ex);
            Log.Warning(ex, "站点 {Website} 识别失败", site.Name);
            if (reporter != null) await reporter.WarningAsync($"[{site.Name}] 识别异常，跳过: {ex.Message}");
            return new IdentificationOutcome.Unavailable($"{site.Name} 识别异常: {ex.Message}", true);
        }

        if (work == null) return new IdentificationOutcome.NoMatch(source.FullPath, source.Id);
        // 新站点的搜索结果携带已核对的作品 ID。旧站点的候选诊断不能作为缓存依据。
        if (id != null || provider != null)
        {
            var origin = options?.Strategy == IdentificationStrategy.Manual ? CacheSource.Manual : CacheSource.Automatic;
            _cacheService.Store(work, origin, generation);
        }
        return Match(work, source, options, cached: false);
    }

    private static IdentificationOutcome.Matched Match(WorkMetadata work, MediaSource source,
        IdentificationOptions? options, bool cached)
    {
        var preview = work.CreatePreview(source);
        preview.CacheOnly = options?.Strategy == IdentificationStrategy.CacheOnly;
        if (cached) IdentificationDiagnosticsContext.RecordCacheHit(work.Website, work.ExternalId!, preview);
        var draft = new MediaDraft(preview);
        draft.PrepareRefresh(options?.Strategy == IdentificationStrategy.Manual ? options.CustomIdentificationName : null);
        return new IdentificationOutcome.Matched(work, draft);
    }

    public async Task<IEnumerable<MediaBase>> GetMediaInfoAsync(IEnumerable<MediaSource> mediaSources)
    {
        var tasks = mediaSources.Select(async mediaSource =>
        {
            var media = await GetMediaInfoAsync(mediaSource, null, null, CancellationToken.None);
            return new { mediaSource, media };
        });

        var results = await Task.WhenAll(tasks);

        return results
            .Where(result => result.media != null)
            .Select(result => result.media!);
    }
    
    /// <summary>
    /// 通过特定网站和ID识别媒体
    /// </summary>
    /// <param name="websiteName">网站名称</param>
    /// <param name="websiteId">网站特定ID</param>
    /// <param name="mediaSource">媒体源（可选）</param>
    /// <param name="options">识别选项（可选）</param>
    /// <param name="progressReporter">进度报告器（可选）</param>
    /// <param name="cancellationToken">取消令牌</param>
    /// <returns>媒体信息</returns>
    public async Task<MediaBase?> IdentifyBySpecificWebsiteAsync(
        string websiteName,
        string websiteId,
        MediaSource? mediaSource = null,
        IdentificationOptions? options = null,
        IProgressReporter? progressReporter = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(websiteName) || !WebsiteNameMap.TryGetValue(websiteName, out var site) ||
            !site.Definition.IsEnabled(_config.Website) ||
            Catalog.ValidateId(websiteName, websiteId) != null) return null;
        websiteId = websiteId.Trim();
        var source = mediaSource ?? new MediaSource();
        IdentificationOutcome outcome;
        if (options?.Strategy == IdentificationStrategy.CacheOnly)
        {
            var hit = _cacheService.Find(site.Name, websiteId, options);
            if (hit == null) return null;
            outcome = Match(hit, source, options, cached: true);
        }
        else
        {
            options ??= new IdentificationOptions { Timeout = _defaultTimeout };
            // 此入口的站点与 ID 由参数提供，无需调用方在选项中重复填写。
            if (!options.HasValidTimeout) return null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(options.Timeout);
            outcome = await QueryAsync(site, websiteId, source, options, progressReporter, timeout.Token, cancellationToken);
        }

        if (outcome is not IdentificationOutcome.Matched matched) return null;
        var preview = matched.Draft.Preview;
        if (mediaSource == null) preview.Source = null;
        if (!string.IsNullOrWhiteSpace(options?.CustomIdentificationName)) preview.Title = options.CustomIdentificationName;
        return preview;
    }

    public IWebsite? GetWebsiteByName(string websiteName)
    {
        return WebsiteNameMap.TryGetValue(websiteName, out var website) ? website : null;
    }
    
    private IEnumerable<IWebsite> GetWebsitesByPriority(IEnumerable<string> priority)
    {
        foreach (var name in priority)
        {
            if (WebsiteNameMap.TryGetValue(name, out var website)) yield return website;
            else Log.Warning("优先级中包含未注册的网站 {WebsiteName}", name);
        }
    }

    private IEnumerable<IWebsite> GetWebsitesByCategory(TopCategory category) =>
        Websites.GetValueOrDefault(category, [])
            .Concat(PriorityOrder.Where(c => c != category).SelectMany(c => Websites[c]));
}
