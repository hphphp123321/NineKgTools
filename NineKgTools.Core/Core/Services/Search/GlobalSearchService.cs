using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Search;
using NineKgTools.Core.Services.Configs;
using Serilog;

namespace NineKgTools.Core.Services.Search;

public sealed class GlobalSearchService(Config config, SearchCacheManager cache, IServiceScopeFactory scopes) : IDisposable
{
    private readonly SemaphoreSlim _slots = new(Math.Max(1, config.Search.MaxConcurrentSearches));

    public async Task<GlobalSearchResult> SearchAsync(GlobalSearchOptions options, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var settings = config.Search;
        if (!settings.EnableGlobalSearch)
            return new() { Query = options.Query, ErrorMessage = "全局搜索功能已禁用" };
        if (string.IsNullOrWhiteSpace(options.Query))
            return new() { ErrorMessage = "搜索关键词不能为空" };

        var request = new SearchRequest(options, config);
        var timer = Stopwatch.StartNew();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var seconds = settings.SearchTimeoutSeconds;
        if (seconds > 0) timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
        var ct = timeout.Token;

        try
        {
            await _slots.WaitAsync(ct);
            try
            {
                var revision = cache.Revision;
                var result = cache.Find(request, revision);
                if (result == null)
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var db = scope.ServiceProvider.GetRequiredService<MediaDbContext>();
                    var media = await SearchReader.LoadMediaAsync(db, request, ct);
                    ct.ThrowIfCancellationRequested();
                    var remaining = seconds > 0 ? Math.Max(0, seconds - timer.Elapsed.TotalSeconds) : double.PositiveInfinity;
                    var vectors = await SearchVectors.LoadAsync(request, scope.ServiceProvider, media, remaining, ct);
                    result = await new SearchReader(db, request, vectors).ReadAsync(media, ct);
                    ct.ThrowIfCancellationRequested();
                    cache.Store(request, result, revision);
                }
                ct.ThrowIfCancellationRequested();
                result.ElapsedMilliseconds = timer.ElapsedMilliseconds;
                return result;
            }
            finally
            {
                _slots.Release();
            }
        }
        catch (Exception ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ct.IsCancellationRequested)
                return new() { Query = request.Query, ErrorMessage = "搜索超时，请缩小搜索范围后重试" };
            Log.Error(ex, "读取搜索结果失败");
            return new() { Query = request.Query, ErrorMessage = "搜索失败，请稍后重试" };
        }
    }

    public void Dispose() => _slots.Dispose();
}
