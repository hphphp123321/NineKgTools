using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Search;
using NineKgTools.Core.Services.Vectors;
using Serilog;

namespace NineKgTools.Core.Services.Search;

internal sealed class SearchVectors(SearchMode mode)
{
    public SearchMode Mode { get; } = mode;
    public Dictionary<int, double> Media { get; private set; } = [];
    public Dictionary<int, double> Tags { get; } = [];

    public static async Task<SearchVectors> LoadAsync(SearchRequest request, IServiceProvider services,
        List<MediaBase> media, double remainingSeconds, CancellationToken ct)
    {
        if (request.Vectors is not { } plan) return new(SearchMode.Text);

        // 给本地查询预留时间。用户取消和整次超时由外层处理。
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(Math.Min(5, remainingSeconds / 2)));
        var token = budget.Token;
        try
        {
            var store = services.GetRequiredService<VectorService>();
            var embeddings = services.GetRequiredService<VectorEmbeddingService>();
            var query = await embeddings.GenerateEmbeddingAsync(request.Query, token);
            var scores = new SearchVectors(SearchMode.Hybrid);
            if (plan.MediaThreshold is { } mediaThreshold)
            {
                if (request.Categories.Length > 0 || request.Tags.Length > 0 || request.Rating != null)
                {
                    // 先筛选主库，再对符合条件的候选打分，避免全库前几名挤掉筛选范围内的命中。
                    scores.Media = await store.ScoreMediaAsync(query, media.Select(m => m.Id), mediaThreshold, token);
                }
                else
                {
                    var matches = await store.SearchMediaAsync(query, request.Limit * 2, mediaThreshold, token);
                    foreach (var match in matches) scores.Media.TryAdd(match.Record.MediaId, match.Score);
                }
            }
            if (plan.TagThreshold is { } tagThreshold)
            {
                var matches = await store.SearchTagsAsync(query, plan.TagLimit, tagThreshold, token);
                foreach (var match in matches) scores.Tags.TryAdd(match.Record.TagId, match.Score);
            }
            token.ThrowIfCancellationRequested();
            return scores;
        }
        catch (Exception ex)
        {
            ct.ThrowIfCancellationRequested();
            Log.Warning("向量查询未完成，改用关键词搜索。原因 {Reason}", budget.IsCancellationRequested ? "超时" : ex.GetType().Name);
            return new(SearchMode.TextFallback);
        }
    }
}
