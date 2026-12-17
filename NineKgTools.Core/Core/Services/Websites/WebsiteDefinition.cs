using System.Collections.Immutable;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services.Configs;

namespace NineKgTools.Core.Services.Websites;

/// <summary>站点的静态声明。只保存无状态的校验器和配置访问器，不持有作用域服务或凭证。</summary>
public sealed record WebsiteDefinition(
    string Name,
    ImmutableArray<TopCategory> Categories,
    IWebsiteIdValidator? IdValidator,
    bool EnabledByDefault = false,
    Func<WebsiteConfig, IWebsiteSettings>? Settings = null)
{
    public bool Supports(TopCategory category) => category == TopCategory.Unknown || Categories.Contains(category);
    public string IdFormat => IdValidator?.GetIdFormat() ?? "请输入作品 ID";
    public string IdExample => IdValidator?.GetIdExample() ?? string.Empty;

    public bool IsValidId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && (IdValidator?.IsValidId(id.Trim()) ?? true);

    public bool IsEnabled(WebsiteConfig config) =>
        Settings?.Invoke(config).Enable ?? config.Extensions?.GetValueOrDefault(Name, EnabledByDefault) ?? EnabledByDefault;

    public void SetEnabled(WebsiteConfig config, bool enabled)
    {
        if (Settings != null) Settings(config).Enable = enabled;
        else
        {
            config.Extensions ??= new(StringComparer.OrdinalIgnoreCase);
            config.Extensions[Name] = enabled;
        }
    }
}
