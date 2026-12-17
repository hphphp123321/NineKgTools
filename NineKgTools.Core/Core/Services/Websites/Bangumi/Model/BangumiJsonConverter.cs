using System.Text.Json;
using System.Text.Json.Serialization;

namespace NineKgTools.Core.Services.Websites.Bangumi.Model;

public class InfoBoxJsonConverter : JsonConverter<Dictionary<string, object>>
{
    public override Dictionary<string, object> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var rows = JsonSerializer.Deserialize<List<Field>>(ref reader, options)
            ?? throw new JsonException("Bangumi infobox 应为列表");
        var result = new Dictionary<string, object>();
        foreach (var field in rows)
        {
            if (string.IsNullOrWhiteSpace(field.Key) ||
                field.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) continue;

            // 保持原有的标量和数组结构。重复键按响应顺序合并，避免丢失别名或链接。
            if (!result.TryGetValue(field.Key, out var existing) && field.Value.ValueKind != JsonValueKind.Array)
            {
                result[field.Key] = field.Value;
                continue;
            }
            var values = existing as List<object> ?? [];
            if (existing is JsonElement previous) values.Add(previous);
            if (field.Value.ValueKind == JsonValueKind.Array)
                values.AddRange(field.Value.EnumerateArray().Cast<object>());
            else
                values.Add(field.Value);
            result[field.Key] = values;
        }
        return result;
    }

    private sealed record Field([property: JsonPropertyName("key")] string? Key,
        [property: JsonPropertyName("value")] JsonElement Value);

    public override void Write(Utf8JsonWriter writer, Dictionary<string, object> value, JsonSerializerOptions options)
    {
        throw new NotImplementedException("This converter does not support serialization.");
    }
}

public class PersonCareerConverter : JsonConverter<List<PersonCareer>>
{
    public override List<PersonCareer> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        // 职业列表会随上游扩展，作品中实际承担的职责来自 relation。
        var values = JsonSerializer.Deserialize<List<string>>(ref reader, options)
            ?? throw new JsonException("Bangumi career 应为列表");
        var careers = new List<PersonCareer>();
        foreach (var value in values)
            if (Enum.TryParse<PersonCareer>(value, true, out var career) && Enum.IsDefined(career))
                careers.Add(career);
        return careers;
    }

    public override void Write(Utf8JsonWriter writer, List<PersonCareer> value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var career in value)
        {
            writer.WriteStringValue(career.ToString());
        }
        writer.WriteEndArray();
    }
}