using Microsoft.Extensions.Caching.Memory;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Websites;

namespace NineKgTools.Core.Services.Cache;

/// <summary>只缓存不可变作品资料。每次命中后由识别流程绑定当前来源。</summary>
public sealed class IdentificationCacheService(IMemoryCache memory, Config config)
{
    private readonly record struct Key(long Generation, string Website, string Id, WebsiteLocale? Locale);

    private long _generation;
    internal long Generation => Interlocked.Read(ref _generation);

    internal WorkMetadata? Find(WebsiteDefinition site, string id)
    {
        if (site.NormalizeId(id) is not { } normalized) return null;
        var key = new Key(Generation, site.Name, normalized, site.Locale?.Invoke(config.Website));
        return memory.Get<WorkMetadata>(key);
    }

    internal void Store(WorkMetadata work, long generation, bool manual = false)
    {
        if (generation != Generation || string.IsNullOrWhiteSpace(work.ExternalId)) return;
        // 使用请求时的地区和语言。即使清空与写入并发，迟到的结果也只能落到旧版本。
        var key = new Key(generation, work.Website, work.ExternalId, work.Locale);
        memory.Set(key, work, new MemoryCacheEntryOptions
        {
            SlidingExpiration = TimeSpan.FromMinutes(config.Cache?.ExpirationMinutes ?? 30),
            Priority = manual ? CacheItemPriority.High : CacheItemPriority.Normal,
            Size = 1
        });
    }

    /// <summary>仅使识别结果失效，保留共享缓存中的任务元数据。</summary>
    public void Clear() => Interlocked.Increment(ref _generation);
}
