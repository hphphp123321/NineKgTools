using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using NineKgTools.Core.Models.Vectors;
using NineKgTools.Core.Services.AI;
using NineKgTools.Core.Services.Configs;

namespace NineKgTools.Core.Services.Vectors;

public sealed class VectorEmbeddingService(OpenaiService client, IMemoryCache cache, Config config)
{
    public async Task<ReadOnlyMemory<float>> GenerateEmbeddingAsync(string text, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (config.Ai.Vector.Db.Dimension != BaseVector.Dimensions)
            throw new InvalidOperationException($"向量库需要 {BaseVector.Dimensions} 维嵌入。");

        var api = config.Ai.OpenAi;
        var key = (api.BaseDomain, api.ApiVersion, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))));
        if (cache.TryGetValue<float[]>(key, out var cached) && cached != null) return cached;

        var embedding = await client.EmbedAsync(text, cancellationToken);
        var values = embedding.Select(d => (float)d).ToArray();
        if (!IsUsable(values)) throw new InvalidDataException("嵌入向量为空、维度错误或包含无效数值。");

        cancellationToken.ThrowIfCancellationRequested();
        cache.Set(key, values, new MemoryCacheEntryOptions { SlidingExpiration = TimeSpan.FromHours(24), Size = 1 });
        return values;
    }

    internal static bool IsUsable(ReadOnlySpan<float> values)
    {
        if (values.Length != BaseVector.Dimensions) return false;
        var norm = 0f;
        foreach (var value in values) norm += value * value;
        return float.IsFinite(norm) && norm > 0;
    }
}
