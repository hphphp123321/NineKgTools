using System.Numerics.Tensors;
using Microsoft.Extensions.VectorData;
using NineKgTools.Core.Models.Vectors;
using Serilog;

namespace NineKgTools.Core.Services.Vectors;

/// <summary>
/// VectorService - 媒体相关功能
/// </summary>
public partial class VectorService
{
    internal async Task<bool> PublishMediaAsync(MediaVector record, Func<Task<bool>> isCurrent, CancellationToken ct)
    {
        await InitializeAsync(ct);
        return await PublishAsync(_mediaCollection!, record, isCurrent, ct);
    }

    /// <summary>
    /// 删除媒体向量记录
    /// </summary>
    public async Task DeleteMediaVectorAsync(string id, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);

        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            await _mediaCollection!.DeleteAsync(id, cancellationToken: cancellationToken);
        }
        finally
        {
            _writeLock.Release();
        }

        Log.Debug("删除媒体向量记录: {Id}", id);
    }

    /// <summary>
    /// 媒体向量搜索
    /// </summary>
    public async Task<List<Models.Vectors.VectorSearchResult<MediaVector>>> SearchMediaAsync(
        ReadOnlyMemory<float> queryEmbedding,
        int topK = 10,
        double threshold = 0.05,
        CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        return await SearchAsync(_mediaCollection!, queryEmbedding, topK, threshold, cancellationToken);
    }

    internal async Task<Dictionary<int, double>> ScoreMediaAsync(ReadOnlyMemory<float> query, IEnumerable<int> ids,
        double threshold, CancellationToken ct)
    {
        await InitializeAsync(ct);
        var scores = new Dictionary<int, double>();
        var options = new RecordRetrievalOptions { IncludeVectors = true };
        foreach (var batch in ids.Chunk(128))
        {
            var keys = batch.Select(id => $"media_{id}");
            await foreach (var record in _mediaCollection!.GetAsync(keys, options, ct))
            {
                ct.ThrowIfCancellationRequested();
                if (record.Embedding is not { } values || !VectorEmbeddingService.IsUsable(values.Span)) continue;
                var similarity = TensorPrimitives.CosineSimilarity(query.Span, values.Span);
                if (similarity >= threshold) scores[record.MediaId] = Math.Min(similarity, 1);
            }
        }
        return scores;
    }

    /// <summary>
    /// 通过媒体ID获取向量记录
    /// </summary>
    public async Task<MediaVector?> GetMediaVectorByMediaIdAsync(int mediaId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);

        // 同步必须区分“没有记录”和“读取失败”，也要识别旧版本写入的空向量。
        return await _mediaCollection!.GetAsync($"media_{mediaId}",
            new RecordRetrievalOptions { IncludeVectors = true }, cancellationToken);
    }
}
