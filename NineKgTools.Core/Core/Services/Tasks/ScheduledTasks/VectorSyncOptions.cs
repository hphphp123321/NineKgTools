namespace NineKgTools.Core.Services.Tasks.ScheduledTasks;

/// <summary>手动执行和定时配置共享同一套解析规则。只有显式开启的全量同步可以回收向量。</summary>
internal sealed record VectorSyncOptions(int BatchSize, bool Force, bool Cleanup, string? MediaType)
{
    private static readonly string[] MediaTypes = ["Audio", "Video", "Game", "Picture", "Text"];

    internal static VectorSyncOptions? Parse(Dictionary<string, object>? parameters, int defaultSize, bool media)
    {
        int size = Math.Clamp(defaultSize, 1, 1000);
        if (parameters == null) return new(size, false, false, null);
        if (parameters.TryGetValue("batch_size", out var batch) &&
            (!int.TryParse(batch?.ToString(), out size) || size is < 1 or > 1000)) return null;

        bool force = false, cleanup = false;
        if (parameters.TryGetValue("force_update", out var update) &&
            !bool.TryParse(update?.ToString(), out force)) return null;
        if (parameters.TryGetValue("cleanup_orphans", out var clean) &&
            !bool.TryParse(clean?.ToString(), out cleanup)) return null;

        string? type = null;
        if (parameters.TryGetValue("media_type", out var filter))
        {
            if (!media || string.IsNullOrWhiteSpace(filter?.ToString())) return null;
            if (!string.Equals(filter.ToString(), "All", StringComparison.OrdinalIgnoreCase))
            {
                type = filter.ToString();
                if (cleanup || !MediaTypes.Contains(type, StringComparer.OrdinalIgnoreCase)) return null;
            }
        }
        return new(size, force, cleanup, type);
    }
}
