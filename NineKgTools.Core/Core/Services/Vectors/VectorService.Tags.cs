using NineKgTools.Core.Models.Vectors;

namespace NineKgTools.Core.Services.Vectors;

/// <summary>
/// VectorService - 标签相关功能
/// </summary>
public sealed partial class VectorService
{
    internal async Task<bool> PublishTagAsync(TagVector record, Func<Task<bool>> isCurrent, CancellationToken ct)
    {
        await InitializeAsync(ct);
        return await PublishAsync(_tagCollection!, record, isCurrent, ct);
    }

    internal async Task<TagVector?> GetTagAsync(int id, CancellationToken ct)
    {
        await InitializeAsync(ct);
        return await _tagCollection!.GetAsync($"tag_{id}",
            new Microsoft.Extensions.VectorData.RecordRetrievalOptions { IncludeVectors = true }, ct);
    }

    /// <summary>
    /// 标签向量搜索
    /// </summary>
    public async Task<List<Models.Vectors.VectorSearchResult<TagVector>>> SearchTagsAsync(
        ReadOnlyMemory<float> queryEmbedding,
        int topK = 10,
        double threshold = 0.05,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        return await SearchAsync(_tagCollection!, queryEmbedding, topK, threshold, cancellationToken);
    }
}
