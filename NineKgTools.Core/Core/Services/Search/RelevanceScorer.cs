using System;
using NineKgTools.Utils;

namespace NineKgTools.Core.Services.Search;

/// <summary>
/// 搜索相关性评分器
/// </summary>
internal static class RelevanceScorer
{
    public static double Score(string query, string text, string field, bool fuzzy)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        var index = text.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        var ratio = query.Length / (double)text.Length;
        var score = index switch
        {
            0 when query.Length == text.Length => 1,
            0 => 0.8 + 0.1 * ratio,
            > 0 => 0.5 + 0.2 * ratio * (1 - index / (double)text.Length * 0.2),
            _ when fuzzy => StringSimilarityCalculator.GetAverageSimilarity(query.ToLowerInvariant(), text.ToLowerInvariant()) * 0.7,
            _ => 0
        };
        return score * (field switch
        {
            "Title" or "Name" => 1,
            "AliasTitle" or "AliasName" => 0.9,
            "Summary" => 0.7,
            "Description" => 0.6,
            _ => throw new ArgumentOutOfRangeException(nameof(field))
        });
    }
}
