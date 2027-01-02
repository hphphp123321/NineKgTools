using System.Collections.Immutable;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services.Configs;

namespace NineKgTools.Core.Services.Websites;

/// <summary>将合法输入转成统一的作品 ID，无效输入返回 null。</summary>
public sealed record WebsiteIdRule(string Format, string Example, Func<string, string?> Normalize);

/// <summary>站点的静态声明。只保存无状态的校验器和配置访问器，不持有作用域服务或凭证。</summary>
public sealed record WebsiteDefinition(
    string Name,
    ImmutableArray<TopCategory> Categories,
    WebsiteIdRule? IdRule = null,
    bool EnabledByDefault = false,
    Func<WebsiteConfig, IWebsiteSettings>? Settings = null,
    Func<WebsiteConfig, WebsiteLocale>? Locale = null,
    Func<Uri, string?>? ReadLink = null)
{
    public bool Supports(TopCategory category) => category == TopCategory.Unknown || Categories.Contains(category);
    public string IdFormat => IdRule?.Format ?? "请输入作品 ID";
    public string IdExample => IdRule?.Example ?? string.Empty;

    /// <summary>从用户粘贴的作品页地址里取出作品编号，不是这个站点的作品页时返回 null。</summary>
    public string? ReadId(Uri link) => ReadLink?.Invoke(link) is { } id ? NormalizeId(id) : null;

    // 地址形如 https://主机/目录/编号/…，编号后面可以跟标题和查询参数。
    internal static Func<Uri, string?> LinkUnder(string folder, params string[] hosts) => link =>
        link.Scheme is "http" or "https" && hosts.Contains(link.Host, StringComparer.OrdinalIgnoreCase) &&
        link.AbsolutePath.Trim('/').Split('/') is [var first, var id, ..] && first == folder ? id : null;

    public string? NormalizeId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        return IdRule == null ? id.Trim() : IdRule.Normalize(id.Trim());
    }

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
