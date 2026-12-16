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
    private readonly Config _config;
    private readonly IdentificationCacheService _cacheService;

    public Dictionary<string, IWebsite> WebsiteNameMap { get; } = new();

    public Dictionary<TopCategory, List<IWebsite>> Websites { get; } = new()
    {
        { TopCategory.Unknown, new List<IWebsite>() },
        { TopCategory.Audio, new List<IWebsite>() },
        { TopCategory.Video, new List<IWebsite>() },
        { TopCategory.Game, new List<IWebsite>() },
        { TopCategory.Text, new List<IWebsite>() },
        { TopCategory.Picture, new List<IWebsite>() },
    };

    public WebsiteService(Config config, IEnumerable<IWebsite> websites, IdentificationCacheService cacheService)
    {
        _config = config;
        _cacheService = cacheService;

        foreach (var website in websites)
        {
            // 将网站名和网站对象映射
            WebsiteNameMap.TryAdd(website.Name, website);
        }

        // 按照设置给网站优先级排序
        foreach (var websiteString in config.Website.Priority.Unknown)
        {
            if (!WebsiteNameMap.TryGetValue(websiteString, out var website))
            {
                Log.Warning("未找到网站：{WebsiteString}", websiteString);
                continue;
            }

            Websites[TopCategory.Unknown].Add(website);
        }

        foreach (var websiteString in config.Website.Priority.Audio)
        {
            if (!WebsiteNameMap.TryGetValue(websiteString, out var website))
            {
                Log.Warning("未找到网站：{WebsiteString}", websiteString);
                continue;
            }

            if (!website.TopCategories.Contains(TopCategory.Audio))
            {
                Log.Warning("网站{WebsiteName}不包含音频分类", website.Name);
            }

            Websites[TopCategory.Audio].Add(website);
        }
        
        foreach (var websiteString in config.Website.Priority.Video)
        {
            if (!WebsiteNameMap.TryGetValue(websiteString, out var website))
            {
                Log.Warning("未找到网站：{WebsiteString}", websiteString);
                continue;
            }

            if (!website.TopCategories.Contains(TopCategory.Video))
            {
                Log.Warning("网站{WebsiteName}不包含视频分类", website.Name);
            }

            Websites[TopCategory.Video].Add(website);
        }
        
        foreach (var websiteString in config.Website.Priority.Game)
        {
            if (!WebsiteNameMap.TryGetValue(websiteString, out var website))
            {
                Log.Warning("未找到网站：{WebsiteString}", websiteString);
                continue;
            }

            if (!website.TopCategories.Contains(TopCategory.Game))
            {
                Log.Warning("网站{WebsiteName}不包含游戏分类", website.Name);
            }

            Websites[TopCategory.Game].Add(website);
        }
        
        foreach (var websiteString in config.Website.Priority.Text)
        {
            if (!WebsiteNameMap.TryGetValue(websiteString, out var website))
            {
                Log.Warning("未找到网站：{WebsiteString}", websiteString);
                continue;
            }

            if (!website.TopCategories.Contains(TopCategory.Text))
            {
                Log.Warning("网站{WebsiteName}不包含文本分类", website.Name);
            }

            Websites[TopCategory.Text].Add(website);
        }
        
        foreach (var websiteString in config.Website.Priority.Picture)
        {
            if (!WebsiteNameMap.TryGetValue(websiteString, out var website))
            {
                Log.Warning("未找到网站：{WebsiteString}", websiteString);
                continue;
            }

            if (!website.TopCategories.Contains(TopCategory.Picture))
            {
                Log.Warning("网站{WebsiteName}不包含图片分类", website.Name);
            }

            Websites[TopCategory.Picture].Add(website);
        }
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
        var preferred = options?.PreferredWebsite;
        if (options?.Strategy == IdentificationStrategy.CacheOnly)
        {
            IEnumerable<string> names = preferred != null ? [preferred] : options.WebsiteIds?.Keys.AsEnumerable() ?? [];
            foreach (var name in names)
            {
                var id = options.GetWebsiteId(name);
                if (string.IsNullOrWhiteSpace(id) || !WebsiteNameMap.TryGetValue(name, out var site) || !site.Enable)
                    continue;
                if (_cacheService.Find(site.Name, id, options) is { } hit)
                    return Match(hit, source, options, cached: true);
            }
            return new IdentificationOutcome.CacheMiss();
        }

        var manual = options?.Strategy == IdentificationStrategy.Manual;
        if (manual && (string.IsNullOrWhiteSpace(preferred) ||
            options!.GetWebsiteId(preferred) is not { Length: > 0 } manualId ||
            !WebsiteIdValidatorManager.ValidateId(preferred, manualId.Trim())))
            return new IdentificationOutcome.Unavailable("手动识别需要有效的网站和 ID。", false);

        // 首选站点也可能在默认优先级中。一次操作中每个站点最多直查一次、搜索一次。
        var candidates = options?.WebsitePriorityOverride != null
            ? GetWebsitesByPriority(options.WebsitePriorityOverride)
            : GetWebsitesByCategory(source.PossibleTopCategory);
        if (preferred != null)
        {
            if (WebsiteNameMap.TryGetValue(preferred, out var first) && first.Enable)
                candidates = manual ? [first] : candidates.Prepend(first);
            else
            {
                IdentificationDiagnosticsContext.RecordSkippedWebsite(preferred, "未找到或未启用指定网站");
                if (manual) return new IdentificationOutcome.Unavailable("指定网站不存在或未启用。", false);
            }
        }

        IdentificationOutcome.Unavailable? failure = null;
        var attempted = false;
        foreach (var site in candidates.Where(w => w.Enable).DistinctBy(w => w.Name))
        {
            ct.ThrowIfCancellationRequested();
            if (site.Name != preferred && source.PossibleTopCategory != TopCategory.Unknown &&
                !site.TopCategories.Contains(source.PossibleTopCategory))
            {
                IdentificationDiagnosticsContext.RecordSkippedWebsite(site.Name, $"不支持分类 {source.PossibleTopCategory}");
                continue;
            }

            attempted = true;
            if (reporter != null) await reporter.ReportAsync($"尝试网站: {site.Name}");
            var id = options?.GetWebsiteId(site.Name)?.Trim();
            if (!string.IsNullOrWhiteSpace(id))
            {
                if (!manual && _cacheService.Find(site.Name, id, options) is { } hit)
                    return Match(hit, source, options, cached: true);
                var direct = await QueryAsync(site, id, source, options, reporter, ct);
                if (direct is IdentificationOutcome.Matched || manual) return direct;
                if (direct is IdentificationOutcome.Unavailable error) failure = error;
            }

            var search = await QueryAsync(site, null, source, options, reporter, ct);
            if (search is IdentificationOutcome.Matched) return search;
            if (search is IdentificationOutcome.Unavailable unavailable) failure = unavailable;
        }

        if (failure != null) return failure;
        if (!attempted && (preferred != null || options?.WebsitePriorityOverride != null))
            return new IdentificationOutcome.Unavailable("没有可用的指定网站。", false);
        return new IdentificationOutcome.NoMatch(source.FullPath, source.Id);
    }

    private async Task<IdentificationOutcome> QueryAsync(IWebsite site, string? id, MediaSource source,
        IdentificationOptions? options, IProgressReporter? reporter, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var attempt = IdentificationDiagnosticsContext.BeginAttempt(site.Name,
            id == null ? WebsiteAttemptSource.Search : WebsiteAttemptSource.ById, id);
        MediaBase? media;
        try
        {
            // 旧站点可以修改传入来源。禁止把这些修改带入后续站点或入库事务。
            media = id == null
                ? await site.GetMediaInfoAsync(source.Copy(), reporter, ct)
                : await site.GetMediaInfoAsync(id, source.Copy(), reporter, ct);
            ct.ThrowIfCancellationRequested();
            IdentificationDiagnosticsContext.EndAttempt(attempt, media, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            IdentificationDiagnosticsContext.EndAttempt(attempt, null, null, "用户取消");
            throw;
        }
        catch (Exception ex)
        {
            ct.ThrowIfCancellationRequested();
            IdentificationDiagnosticsContext.EndAttempt(attempt, null, ex);
            Log.Warning(ex, "站点 {Website} 识别失败", site.Name);
            if (reporter != null) await reporter.WarningAsync($"[{site.Name}] 识别异常，跳过: {ex.Message}");
            return new IdentificationOutcome.Unavailable($"{site.Name} 识别异常: {ex.Message}", true);
        }

        if (media == null) return new IdentificationOutcome.NoMatch(source.FullPath, source.Id);
        var work = WebsiteMetadata.Capture(site.Name, id ?? attempt?.ResultId, media);
        if (id != null)
            _cacheService.Store(work, options?.Strategy == IdentificationStrategy.Manual ? CacheSource.Manual : CacheSource.Automatic);
        return Match(work, source, options, cached: false);
    }

    private static IdentificationOutcome.Matched Match(WorkMetadata work, MediaSource source,
        IdentificationOptions? options, bool cached)
    {
        var preview = work.CreatePreview();
        preview.Source = source.Copy();
        if (!string.IsNullOrEmpty(source.FullPath)) preview.Size = source.GetSize();
        preview.StoreDate = DateTime.Now;
        preview.CacheOnly = options?.Strategy == IdentificationStrategy.CacheOnly;
        if (options?.Strategy == IdentificationStrategy.Manual && !string.IsNullOrWhiteSpace(options.CustomIdentificationName))
            preview.Title = options.CustomIdentificationName;
        if (cached) IdentificationDiagnosticsContext.RecordCacheHit(work.Website, work.ExternalId!, preview);
        return new IdentificationOutcome.Matched(work, new MediaDraft(preview));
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
        if (!WebsiteNameMap.TryGetValue(websiteName, out var site) || !site.Enable) return null;
        var source = mediaSource ?? new MediaSource();
        IdentificationOutcome outcome;
        if (options?.Strategy == IdentificationStrategy.CacheOnly)
        {
            var hit = _cacheService.Find(site.Name, websiteId, options);
            if (hit == null) return null;
            outcome = Match(hit, source, options, cached: true);
        }
        else
            outcome = await QueryAsync(site, websiteId.Trim(), source, options, progressReporter, cancellationToken);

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
    
    /// <summary>
    /// 根据优先级列表获取网站
    /// </summary>
    /// <param name="priority">网站名称优先级列表</param>
    /// <returns>网站列表</returns>
    private IEnumerable<IWebsite> GetWebsitesByPriority(List<string> priority)
    {
        var websites = new List<IWebsite>();
        
        foreach (var websiteName in priority)
        {
            if (WebsiteNameMap.TryGetValue(websiteName, out var website))
            {
                websites.Add(website);
            }
        }
        
        return websites;
    }
    
    /// <summary>
    /// 根据分类获取网站列表
    /// </summary>
    /// <param name="category">媒体分类</param>
    /// <returns>网站列表</returns>
    private IEnumerable<IWebsite> GetWebsitesByCategory(TopCategory category)
    {
        var websites = new List<IWebsite>();

        // 优先添加该分类的网站
        if (Websites.TryGetValue(category, out var categoryWebsites))
        {
            websites.AddRange(categoryWebsites);
        }

        // 然后添加其他分类的网站
        foreach (var (topCategory, otherWebsites) in Websites)
        {
            if (topCategory == category) continue;

            foreach (var website in otherWebsites)
            {
                if (!websites.Contains(website))
                {
                    websites.Add(website);
                }
            }
        }

        return websites;
    }
}
