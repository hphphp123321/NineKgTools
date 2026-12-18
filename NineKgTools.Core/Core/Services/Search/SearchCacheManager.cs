using System;
using Microsoft.Extensions.Caching.Memory;
using NineKgTools.Core.Models.Search;
using NineKgTools.Core.Models.Tags;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Configs;

namespace NineKgTools.Core.Services.Search;

public sealed class SearchCacheManager(IMemoryCache cache, Config config)
{
    private long _revision;
    internal long Revision => Interlocked.Read(ref _revision);

    public void ClearAll() => Interlocked.Increment(ref _revision);

    internal GlobalSearchResult? Find(SearchRequest request, long revision) =>
        config.Search.EnableSearchCache && revision == Revision &&
        cache.TryGetValue<GlobalSearchResult>(request.CacheKey(revision), out var cached) && cached != null
            ? Copy(cached, request.Query) : null;

    internal void Store(SearchRequest request, GlobalSearchResult result, long revision)
    {
        if (!config.Search.EnableSearchCache || revision != Revision || result.Mode == SearchMode.TextFallback ||
            !string.IsNullOrEmpty(result.ErrorMessage) || config.Search.CacheExpirationMinutes <= 0) return;

        cache.Set(request.CacheKey(revision), Copy(result, request.Query), new MemoryCacheEntryOptions
        {
            SlidingExpiration = TimeSpan.FromMinutes(config.Search.CacheExpirationMinutes), Size = 1
        });
    }

    private static GlobalSearchResult Copy(GlobalSearchResult result, string query)
    {
        var snapshot = MediaSnapshot.Search;
        return new GlobalSearchResult
        {
            Query = query,
            Mode = result.Mode,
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
            Highlight = item.Highlight
        }).ToList();

    /// <summary>
    /// 生成缓存键
    /// </summary>
}
