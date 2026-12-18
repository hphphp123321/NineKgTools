using NineKgTools.Core.Models.Vectors;
using Serilog;

namespace NineKgTools.Core.Services.Vectors;

/// <summary>
/// VectorService - 标签相关功能
/// </summary>
public partial class VectorService
{
    internal async Task<bool> PublishTagAsync(TagVector record, Func<Task<bool>> isCurrent, CancellationToken ct)
    {
        await InitializeAsync(ct);
        return await PublishAsync(_tagCollection!, record, isCurrent, ct);
    }

    /// <summary>
    /// 删除标签向量记录
    /// </summary>
    public async Task DeleteTagVectorAsync(string id, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);

        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            await _tagCollection!.DeleteAsync(id, cancellationToken: cancellationToken);
        }
        finally
        {
            _writeLock.Release();
        }

        Log.Debug("删除标签向量记录: {Id}", id);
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
