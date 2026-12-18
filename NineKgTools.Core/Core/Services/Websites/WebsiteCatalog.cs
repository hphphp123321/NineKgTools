using System.Collections.Immutable;
using NineKgTools.Core.Models.Identification;

namespace NineKgTools.Core.Services.Websites;

/// <summary>可在识别作用域结束后交给界面的站点目录，保留注册顺序。</summary>
public sealed class WebsiteCatalog
{
    private readonly Dictionary<string, WebsiteDefinition> _byName = new(StringComparer.OrdinalIgnoreCase);
    public ImmutableArray<WebsiteDefinition> Sites { get; }
    public ImmutableArray<string> Names { get; }

    public WebsiteCatalog(IEnumerable<WebsiteDefinition> definitions)
    {
        Sites = [.. definitions];
        foreach (var site in Sites)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(site.Name);
            if (!_byName.TryAdd(site.Name, site))
                throw new InvalidOperationException($"识别网站重复注册，请检查站点名称 {site.Name}");
        }
        Names = [.. Sites.Select(site => site.Name)];
    }

    public WebsiteDefinition? Find(string? name) => name == null ? null : _byName.GetValueOrDefault(name);

    public string? ValidateId(string? name, string? id)
    {
        if (Find(name) is not { } site) return "请选择可用的网站";
        if (site.NormalizeId(id) != null) return null;
        var example = site.IdExample.Length == 0 ? "" : $"，例如 {site.IdExample}";
        return $"{site.Name} 的 ID 无效。{site.IdFormat}{example}";
    }

    public string? Validate(IdentificationOptions options)
    {
        var validation = options.Validate();
        if (!validation.IsValid) return validation.GetErrorMessage();
        if (options.PreferredWebsite is { Length: > 0 } preferred)
        {
            if (Find(preferred) == null) return $"网站 {preferred} 不可用，请重新选择";
            if (!string.IsNullOrWhiteSpace(options.WebsiteSpecificId) &&
                ValidateId(preferred, options.WebsiteSpecificId) is { } error)
                return error;
        }

        if (options.WebsiteIds == null) return null;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, id) in options.WebsiteIds)
        {
            if (!names.Add(name)) return $"网站 {name} 的 ID 映射重复";
            if (ValidateId(name, id) is { } error) return error;
        }
        return null;
    }
}
