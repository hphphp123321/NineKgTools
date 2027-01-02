using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using NineKgTools.Core.Models.Identification;

namespace NineKgTools.Core.DbContexts;

/// <summary>
/// 别名、链接和附加信息以 JSON 文本保存，内容里的分号、等号不再影响拆分。
/// 读取时容忍个别损坏的值，单行数据异常不能让整个列表查询失败。
/// </summary>
internal static class JsonColumns
{
    // 库里保留可读的中日文，不转成 \uXXXX。
    private static readonly JsonSerializerOptions Options = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static string Write(IEnumerable<string> values) => JsonSerializer.Serialize(values, Options);

    public static string WriteLinks(IEnumerable<Uri> links) =>
        Write(links.Select(uri => uri.IsAbsoluteUri ? uri.AbsoluteUri : uri.OriginalString));

    public static string Write(Dictionary<string, string> values) => JsonSerializer.Serialize(values, Options);

    public static string Write(IReadOnlyList<SiteFailure> failures) => JsonSerializer.Serialize(failures, Options);

    /// <summary>读不出具体原因时仍按失败处理，来源会在下次扫描时再试。</summary>
    public static IReadOnlyList<SiteFailure> ReadSiteFailures(string json)
    {
        try { return JsonSerializer.Deserialize<List<SiteFailure>>(json, Options) ?? []; }
        catch (JsonException) { return []; }
    }

    public static string Write(WorkMatch match) => JsonSerializer.Serialize(match, Options);

    /// <summary>匹配信息只供核对。读不出来时按没有处理，不影响待入库的资料。</summary>
    public static WorkMatch? ReadMatch(string json)
    {
        try { return JsonSerializer.Deserialize<WorkMatch>(json, Options) is { Site: not null, Candidates.IsDefault: false } match ? match : null; }
        catch (JsonException) { return null; }
    }

    public static List<string> ReadStrings(string? json)
    {
        var values = new List<string>();
        if (Parse(json, JsonValueKind.Array) is not { } document) return values;
        using (document)
        {
            foreach (var item in document.RootElement.EnumerateArray())
                if (Text(item) is { Length: > 0 } text) values.Add(text);
        }
        return values;
    }

    public static List<Uri> ReadLinks(string? json)
    {
        var links = new List<Uri>();
        foreach (var text in ReadStrings(json))
        {
            // Unix 上以斜杠开头的文本会被当成本地文件地址，这里只接受写明协议的链接。
            if (Uri.TryCreate(text, UriKind.Absolute, out var uri) &&
                (!uri.IsFile || text.StartsWith("file:", StringComparison.OrdinalIgnoreCase)))
                links.Add(uri);
        }
        return links;
    }

    public static Dictionary<string, string> ReadInfos(string? json)
    {
        var infos = new Dictionary<string, string>();
        if (Parse(json, JsonValueKind.Object) is not { } document) return infos;
        using (document)
        {
            foreach (var item in document.RootElement.EnumerateObject())
                infos[item.Name] = Text(item.Value) ?? "";
        }
        return infos;
    }

    private static JsonDocument? Parse(string? json, JsonValueKind expected)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind == expected) return document;
            document.Dispose();
        }
        catch (JsonException) { }
        return null;
    }

    private static string? Text(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => value.GetRawText()
    };
}
