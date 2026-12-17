using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using NineKgTools.Core.Models.Search;
using NineKgTools.Core.Models.Tags;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Configs;

namespace NineKgTools.Core.Services.Search;

/// <summary>
/// 搜索缓存管理器
/// </summary>
public class SearchCacheManager
{
    private readonly IMemoryCache _cache;
    private readonly SearchConfig _searchConfig;
    private readonly TimeSpan _defaultExpiration;
    
    public SearchCacheManager(IMemoryCache cache, SearchConfig? searchConfig = null)
    {
        _cache = cache;
        _searchConfig = searchConfig ?? new SearchConfig();
        _defaultExpiration = TimeSpan.FromMinutes(_searchConfig.CacheExpirationMinutes);
    }
    
    // 跨作用域共享版本号。即使旧查询在清除之后才结束，也只能写入旧版本的键。
    private long _revision;
    internal long Revision => Interlocked.Read(ref _revision);

    public void ClearAll() => Interlocked.Increment(ref _revision);

    public Task<GlobalSearchResult?> GetCachedResultAsync(GlobalSearchOptions options)
    {
        if (_searchConfig.EnableSearchCache &&
            _cache.TryGetValue<GlobalSearchResult>((Revision, GenerateCacheKey(options)), out var cached) && cached != null)
            return Task.FromResult<GlobalSearchResult?>(Copy(cached, options.Query));
        return Task.FromResult<GlobalSearchResult?>(null);
    }

    public Task SetCachedResultAsync(GlobalSearchOptions options, GlobalSearchResult result,
        TimeSpan? expiration = null, long? revision = null)
    {
        var version = revision ?? Revision;
        if (!_searchConfig.EnableSearchCache || version != Revision || result.WasCancelled ||
            !string.IsNullOrEmpty(result.ErrorMessage) || string.IsNullOrWhiteSpace(options.Query))
            return Task.CompletedTask;

        _cache.Set((version, GenerateCacheKey(options)), Copy(result, options.Query),
            new MemoryCacheEntryOptions { SlidingExpiration = expiration ?? _defaultExpiration, Size = 1 });
        return Task.CompletedTask;
    }

    private static GlobalSearchResult Copy(GlobalSearchResult result, string query)
    {
        var snapshot = MediaSnapshot.Search;
        return new GlobalSearchResult
        {
            Query = query,
            UsedVectorSearch = result.UsedVectorSearch,
            MediaResults = Items(result.MediaResults, snapshot.Copy),
            CreatorResults = Items(result.CreatorResults, snapshot.CreatorCopy),
            CircleResults = Items(result.CircleResults, circle =>
            {
                var copy = snapshot.CircleCopy(circle);
                copy.Medias = circle.Medias.Select(snapshot.Copy).ToList();
                return copy;
            }),
            TagResults = Items(result.TagResults, tag => new Tag
            {
                Id = tag.Id, Name = tag.Name, Description = tag.Description,
                TopTag = tag.TopTag == null ? null! : new TopTag { Id = tag.TopTag.Id, Name = tag.TopTag.Name },
                Medias = tag.Medias.Select(snapshot.Copy).ToList()
            })
        };
    }

    private static List<SearchResultItem<T>> Items<T>(IEnumerable<SearchResultItem<T>> items, Func<T, T> copy) =>
        items.Select(item => new SearchResultItem<T>
        {
            Entity = copy(item.Entity),
            RelevanceScore = item.RelevanceScore,
            MatchType = item.MatchType,
            MatchDetails = item.MatchDetails,
            Highlights = item.Highlights.Select(h => new HighlightSnippet
            {
                FieldName = h.FieldName, OriginalText = h.OriginalText, HighlightedText = h.HighlightedText
            }).ToList()
        }).ToList();

    /// <summary>
    /// 生成缓存键
    /// </summary>
    private string GenerateCacheKey(GlobalSearchOptions options)
    {
        var keyBuilder = new StringBuilder();
        keyBuilder.Append("search:");
        keyBuilder.Append(options.Query?.ToLowerInvariant() ?? "");
        keyBuilder.Append(":");
        keyBuilder.Append(options.EnableVectorSearch);
        keyBuilder.Append(":");
        keyBuilder.Append((int)options.EntityTypes);
        
        // 添加过滤器到键
        if (options.CategoryFilter != null)
        {
            keyBuilder.Append(":cat:");
            keyBuilder.Append(string.Join(",", options.CategoryFilter.CategoryIds));
            keyBuilder.Append(":");
            keyBuilder.Append(options.CategoryFilter.Mode);
        }
        
        if (options.TagFilter != null)
        {
            keyBuilder.Append(":tag:");
            keyBuilder.Append(string.Join(",", options.TagFilter.TagIds));
            keyBuilder.Append(":");
            keyBuilder.Append(options.TagFilter.Mode);
        }
        
        if (options.RatingFilter != null)
        {
            keyBuilder.Append(":rating:");
            keyBuilder.Append(options.RatingFilter.MinRating);
            keyBuilder.Append("-");
            keyBuilder.Append(options.RatingFilter.MaxRating);
        }
        
        keyBuilder.Append(":");
        keyBuilder.Append(options.MaxResultsPerType);
        keyBuilder.Append(":");
        keyBuilder.Append(options.MinRelevanceScore);
        
        // 为了避免键过长，使用哈希
        var keyString = keyBuilder.ToString();
        if (keyString.Length > 100)
        {
            using var sha256 = SHA256.Create();
            var hashBytes = sha256.ComputeHash(Encoding.UTF8.GetBytes(keyString));
            return "search:" + Convert.ToBase64String(hashBytes);
        }
        
        return keyString;
    }
}