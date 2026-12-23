using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.Models.Search;
using NineKgTools.Core.Models.Tags;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Vectors;

namespace NineKgTools.Core.Services.Search;

internal readonly record struct SearchVersion(long Library, long? Vectors);

public sealed class SearchCacheManager(IMemoryCache cache, Config config, IServiceProvider services) : IDisposable
{
    private sealed record Entry(SearchVersion Version, GlobalSearchResult Result);

    private readonly Lock _gate = new();
    private readonly SqliteChangeMonitor _library = new();
    private readonly SqliteChangeMonitor _vectors = new();

    private SearchVersion? ReadVersion(SearchRequest request)
    {
        if (!config.Search.EnableSearchCache || config.Search.CacheExpirationMinutes <= 0) return null;
        if (_library.Read(config.Database.GetConnectionString()) is not long library) return null;
        if (request.Vectors == null) return new(library, null);
        // 向量库不可用时只有关键词结果，本来就不缓存，也不能绕过向量服务去打开它。
        if (services.GetService<VectorService>() is not { } store) return null;
        return _vectors.Read(store.ConnectionString) is long vectors ? new(library, vectors) : null;
    }

    internal GlobalSearchResult? Find(SearchRequest request, out SearchVersion? version)
    {
        lock (_gate) version = ReadVersion(request);
        if (version == null || !cache.TryGetValue<Entry>(request.CacheKey(), out var entry) ||
            entry == null || entry.Version != version) return null;
        return Copy(entry.Result, request.Query);
    }

    internal void Store(SearchRequest request, GlobalSearchResult result, SearchVersion? version)
    {
        if (version == null || result.Mode == SearchMode.TextFallback || !string.IsNullOrEmpty(result.ErrorMessage))
            return;

        var entry = new Entry(version.Value, Copy(result, request.Query));
        lock (_gate)
        {
            // 读取和嵌入请求可能跨过另一个进程的提交。迟到结果不能覆盖新快照。
            if (ReadVersion(request) != version) return;
            cache.Set(request.CacheKey(), entry, new MemoryCacheEntryOptions
            {
                SlidingExpiration = TimeSpan.FromMinutes(config.Search.CacheExpirationMinutes), Size = 1
            });
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _library.Dispose();
            _vectors.Dispose();
        }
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
}
