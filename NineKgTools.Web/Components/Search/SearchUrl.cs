using System.Globalization;
using Microsoft.AspNetCore.WebUtilities;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Search;

namespace NineKgTools.Components.Search;

internal static class SearchUrl
{
    public static string Build(GlobalSearchOptions options)
    {
        var values = new Dictionary<string, string?> { ["q"] = options.Query };
        if (options.EntityTypes != SearchEntityTypes.All) values["types"] = options.EntityTypes.ToString();
        if (options.EnableVectorSearch) values["vector"] = "true";
        if (options.MaxResultsPerType is int limit) values["limit"] = limit.ToString(CultureInfo.InvariantCulture);
        if (options.MinRelevanceScore is double score) values["score"] = score.ToString(CultureInfo.InvariantCulture);
        if (options.CategoryFilter is { CategoryIds.Count: > 0 } categories)
            values["categories"] = string.Join(',', categories.CategoryIds);
        if (options.TagFilter is { TagIds.Count: > 0 } tags)
        {
            values["tags"] = string.Join(',', tags.TagIds);
            if (tags.Mode == FilterMode.Intersection) values["allTags"] = "true";
        }
        if (options.RatingFilter is { } rating)
        {
            values["minRating"] = rating.MinRating.ToString(CultureInfo.InvariantCulture);
            values["maxRating"] = rating.MaxRating.ToString(CultureInfo.InvariantCulture);
        }
        return QueryHelpers.AddQueryString("/search", values);
    }

    public static GlobalSearchOptions Read(Uri uri)
    {
        var values = QueryHelpers.ParseQuery(uri.Query);
        string? Get(string key) => values.TryGetValue(key, out var value) ? value.FirstOrDefault() : null;
        List<int> Ids(string key) => (Get(key) ?? "").Split(',')
            .Select(s => int.TryParse(s, out var id) ? id : 0).Where(id => id > 0).Distinct().ToList();

        var options = new GlobalSearchOptions { Query = Get("q") ?? "", MaxResultsPerType = 50 };
        if (Enum.TryParse<SearchEntityTypes>(Get("types"), out var types) && types != 0 && (types & ~SearchEntityTypes.All) == 0)
            options.EntityTypes = types;
        if (bool.TryParse(Get("vector"), out var enabled)) options.EnableVectorSearch = enabled;
        if (int.TryParse(Get("limit"), out var limit) && limit > 0) options.MaxResultsPerType = Math.Min(limit, 100);
        if (double.TryParse(Get("score"), CultureInfo.InvariantCulture, out var score) && score is >= 0 and <= 1)
            options.MinRelevanceScore = score;
        if (Ids("categories") is { Count: > 0 } categories) options.CategoryFilter = new() { CategoryIds = categories };
        if (Ids("tags") is { Count: > 0 } tags)
            options.TagFilter = new() { TagIds = tags, Mode = Get("allTags") == "true" ? FilterMode.Intersection : FilterMode.Union };
        if (float.TryParse(Get("minRating"), CultureInfo.InvariantCulture, out var min) &&
            float.TryParse(Get("maxRating"), CultureInfo.InvariantCulture, out var max) && min >= 0 && min <= max && max <= RatingScale.Max)
            options.RatingFilter = new() { MinRating = min, MaxRating = max };
        return options;
    }
}
