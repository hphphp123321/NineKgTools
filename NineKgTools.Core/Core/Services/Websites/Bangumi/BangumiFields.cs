using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;

namespace NineKgTools.Core.Services.Websites.Bangumi;

/// <summary>统一读取 infobox 的标量、数组和带 v 的对象。已经解析成专有字段的键不再写入 Infos。</summary>
internal sealed class BangumiFields(Dictionary<string, object>? source)
{
    private readonly HashSet<string> _consumed = [];

    private IEnumerable<string> Values(string key)
    {
        if (source == null || !source.TryGetValue(key, out var value)) return [];
        IEnumerable<object> entries = value is List<object> list ? list : [value];
        return entries.Select(ReadValue).Where(v => v.Length > 0).Distinct(StringComparer.Ordinal);
    }

    private static string ReadValue(object value)
    {
        if (value is string text) return text.Trim();
        if (value is not JsonElement element) return "";
        if (element.ValueKind == JsonValueKind.Object && !element.TryGetProperty("v", out element)) return "";
        return element.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False
            ? element.ToString().Trim() : "";
    }

    public IEnumerable<string> Take(string key)
    {
        _consumed.Add(key);
        return Values(key);
    }

    public int Count(string key, int fallback = 0)
    {
        if (!int.TryParse(Values(key).FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var count))
            return Math.Max(fallback, 0);
        _consumed.Add(key);
        return count;
    }

    public ImmutableArray<string> Aliases(string? translated, string title) =>
        [.. Values("别名").Prepend(translated?.Trim() ?? "")
            .Where(name => name.Length > 0 && name != title).Distinct(StringComparer.Ordinal)];

    public ImmutableArray<Uri> Links(int id)
    {
        var links = new List<Uri> { new($"https://bgm.tv/subject/{id}") };
        foreach (var key in new[] { "官方网站", "DLsite", "链接" })
        foreach (var value in Values(key))
            if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
                links.Add(uri);
        return [.. links.Distinct()];
    }

    public ImmutableDictionary<string, string> Remaining()
    {
        var infos = ImmutableDictionary.CreateBuilder<string, string>();
        if (source != null)
        {
            foreach (var key in source.Keys)
            {
                if (_consumed.Contains(key)) continue;
                var text = string.Join(", ", Values(key));
                if (text.Length > 0) infos[key] = text;
            }
        }
        return infos.ToImmutable();
    }
}
