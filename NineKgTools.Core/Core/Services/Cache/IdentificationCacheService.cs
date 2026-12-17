using Microsoft.Extensions.Caching.Memory;
using NineKgTools.Core.Models.Cache;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Websites;
using Serilog;

namespace NineKgTools.Core.Services.Cache;

/// <summary>
/// 识别缓存服务
/// </summary>
public class IdentificationCacheService
{
    private readonly IMemoryCache _memoryCache;
    private readonly TimeSpan _defaultExpiration;
    private readonly Config _config;
    private long _generation;
    internal long Generation => Interlocked.Read(ref _generation);
    
    // 统计信息
    private long _totalHits = 0;
    private long _totalMisses = 0;
    private long _totalEvictions = 0;
    
    public IdentificationCacheService(IMemoryCache memoryCache, Config config)
    {
        _memoryCache = memoryCache;
        _config = config;
        
        // 默认缓存30分钟，可以从配置中读取
        _defaultExpiration = TimeSpan.FromMinutes(
            config.Cache?.ExpirationMinutes ?? 30);
    }
    
    /// <summary>
    /// 获取缓存统计信息
    /// </summary>
    public CacheStatistics GetStatistics()
    {
        return new CacheStatistics
        {
            TotalHits = _totalHits,
            TotalMisses = _totalMisses,
            TotalEvictions = _totalEvictions,
            HitRate = _totalHits + _totalMisses == 0 ? 0 : 
                (double)_totalHits / (_totalHits + _totalMisses)
        };
    }
    
    /// <summary>
    /// 从缓存获取媒体信息
    /// </summary>
    /// <param name="websiteName">网站名称</param>
    /// <param name="websiteId">网站特定ID</param>
    /// <returns>缓存的媒体信息，如果不存在返回null</returns>
    public Task<MediaBase?> GetAsync(string websiteName, string websiteId) =>
        GetAsync(websiteName, websiteId, null);

    public Task<MediaBase?> GetAsync(string websiteName, string websiteId, IdentificationOptions? options) =>
        Task.FromResult(Find(websiteName, websiteId, options)?.CreatePreview());

    internal WorkMetadata? Find(string websiteName, string websiteId, IdentificationOptions? options)
    {
        if (options?.SkipCache == true || options?.Strategy == IdentificationStrategy.ForceRefresh) return null;
        if (_memoryCache.TryGetValue<WorkMetadata>(GenerateCacheKey(websiteName, websiteId, options), out var work))
        {
            Interlocked.Increment(ref _totalHits);
            return work;
        }
        Interlocked.Increment(ref _totalMisses);
        return null;
    }

    public Task SetAsync(string websiteName, string websiteId, MediaBase media,
        CacheSource source = CacheSource.Automatic, TimeSpan? expiration = null)
    {
        var generation = Generation;
        Store(WebsiteMetadata.Capture(websiteName, websiteId, media), source, generation, expiration);
        return Task.CompletedTask;
    }

    internal void Store(WorkMetadata work, CacheSource source, long generation, TimeSpan? expiration = null)
    {
        if (generation != Generation || string.IsNullOrWhiteSpace(work.ExternalId)) return;
        // 即使 Clear 恰好发生在检查与写入之间，迟到结果也只会落入旧版本。
        var key = BuildKey(work.Website, work.ExternalId, work.Locale, generation);
        var settings = new MemoryCacheEntryOptions
        {
            SlidingExpiration = expiration ?? _defaultExpiration,
            Priority = source == CacheSource.Manual ? CacheItemPriority.High : CacheItemPriority.Normal,
            Size = 1
        };
        settings.RegisterPostEvictionCallback((_, _, _, _) => Interlocked.Increment(ref _totalEvictions));
        _memoryCache.Set(key, work, settings);
    }

    /// <summary>移除指定站点和 ID 的缓存。</summary>
    public void Remove(string websiteName, string websiteId)
    {
        var key = GenerateCacheKey(websiteName, websiteId, null);
        _memoryCache.Remove(key);
        
        Log.Debug("缓存已移除: 网站={Website}, ID={Id}", websiteName, websiteId);
    }
    
    /// <summary>
    /// 仅使识别缓存失效，保留同一 IMemoryCache 中的任务元数据。
    /// </summary>
    public void Clear()
    {
        Interlocked.Increment(ref _generation);
        Interlocked.Exchange(ref _totalHits, 0);
        Interlocked.Exchange(ref _totalMisses, 0);
        Interlocked.Exchange(ref _totalEvictions, 0);
    }
    
    /// <summary>
    /// 生成缓存键
    /// </summary>
    public string GenerateCacheKey(string websiteName, string websiteId, IdentificationOptions? options) =>
        BuildKey(websiteName, websiteId, null, Generation);

    private string BuildKey(string websiteName, string websiteId, WebsiteLocale? requestLocale, long generation)
    {
        // 作品键不包含本地文件名和自定义标题。写入时优先使用这次请求的语言地区。
        var site = websiteName.Trim().ToLowerInvariant();
        var id = websiteId.Trim().ToLowerInvariant();
        var variant = "";
        var isSteam = string.Equals(site, SteamIdValidator.WebsiteName, StringComparison.OrdinalIgnoreCase);
        if (isSteam)
        {
            var locale = requestLocale ?? (_config.Website?.Steam ?? new SteamConfig()).GetLocale();
            variant = $":{Uri.EscapeDataString(locale.CountryCode)}:{Uri.EscapeDataString(locale.Language)}";
        }
        if ((isSteam || string.Equals(site, BangumiIdValidator.WebsiteName, StringComparison.OrdinalIgnoreCase))
            && PositiveWebsiteId.TryParse(id, out var number))
        {
            id = number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        return $"identification:{generation}:{Uri.EscapeDataString(site)}:{Uri.EscapeDataString(id)}{variant}";
    }

    public async Task WarmupAsync(Dictionary<(string website, string id), MediaBase> items)
    {
        Log.Information("开始预热缓存，共 {Count} 项", items.Count);
        
        foreach (var item in items)
        {
            await SetAsync(item.Key.website, item.Key.id, item.Value, 
                CacheSource.Preloaded);
        }
        
        Log.Information("缓存预热完成");
    }
}

/// <summary>
/// 缓存统计信息
/// </summary>
public class CacheStatistics
{
    public long TotalHits { get; set; }
    public long TotalMisses { get; set; }
    public long TotalEvictions { get; set; }
    public double HitRate { get; set; }
}