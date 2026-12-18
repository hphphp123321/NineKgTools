using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace NineKgTools.Core.Models.Identification;

/// <summary>
/// 网站ID验证器接口
/// </summary>
public interface IWebsiteIdValidator
{
    /// <summary>
    /// 验证ID是否有效
    /// </summary>
    bool IsValidId(string id);
    
    /// <summary>
    /// 获取ID格式说明
    /// </summary>
    string GetIdFormat();
    
    /// <summary>
    /// 获取ID示例
    /// </summary>
    string GetIdExample();
}

/// <summary>
/// DLsite ID验证器
/// </summary>
public partial class DLsiteIdValidator : IWebsiteIdValidator
{
    public const string WebsiteName = "DLsite";

    private const string Pattern = @"[RVB]J[0-9]{6,8}";

    [GeneratedRegex(@"\A" + Pattern + @"\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExactId();

    [GeneratedRegex(Pattern + @"(?!\d)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EmbeddedId();

    internal static string? Normalize(string? id) =>
        id != null && ExactId().IsMatch(id) ? id.ToUpperInvariant() : null;

    internal static string? Extract(string name) =>
        EmbeddedId().Match(name) is { Success: true } match ? match.Value.ToUpperInvariant() : null;

    public bool IsValidId(string id) => Normalize(id) != null;

    public string GetIdFormat() => "RJ/VJ/BJ + 6-8位数字";
    
    public string GetIdExample() => "RJ01081508";
}

internal static class PositiveWebsiteId
{
    public static bool TryParse(string id, out int number) =>
        int.TryParse(id, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out number)
        && number > 0;
}

/// <summary>
/// Bangumi ID验证器
/// </summary>
public class BangumiIdValidator : IWebsiteIdValidator
{
    public const string WebsiteName = "Bangumi";

    public bool IsValidId(string id) => PositiveWebsiteId.TryParse(id, out _);

    public string GetIdFormat() => "纯数字ID";

    public string GetIdExample() => "22905";
}

/// <summary>
/// Steam AppID 验证器（纯数字）
/// </summary>
public class SteamIdValidator : IWebsiteIdValidator
{
    public const string WebsiteName = "Steam";

    public bool IsValidId(string id) => PositiveWebsiteId.TryParse(id, out _);

    public string GetIdFormat() => "Steam AppID（纯数字）";

    public string GetIdExample() => "730";
}

/// <summary>
/// 网站ID验证器管理器
/// </summary>
public static class WebsiteIdValidatorManager
{
    // 兼容旧调用方。运行中的识别和界面使用该宿主通过 DI 注册的目录。
    private static readonly ConcurrentDictionary<string, IWebsiteIdValidator> Validators = new(StringComparer.OrdinalIgnoreCase)
    {
        [DLsiteIdValidator.WebsiteName] = new DLsiteIdValidator(),
        [BangumiIdValidator.WebsiteName] = new BangumiIdValidator(),
        [SteamIdValidator.WebsiteName] = new SteamIdValidator()
    };

    /// <summary>
    /// 获取指定网站的验证器
    /// </summary>
    public static IWebsiteIdValidator? GetValidator(string websiteName)
    {
        return Validators.GetValueOrDefault(websiteName);
    }
    
    /// <summary>
    /// 验证网站ID
    /// </summary>
    public static bool ValidateId(string websiteName, string id)
    {
        var validator = GetValidator(websiteName);
        return validator?.IsValidId(id) ?? !string.IsNullOrWhiteSpace(id);
    }
    
    /// <summary>
    /// 获取ID格式说明
    /// </summary>
    public static string GetIdFormat(string websiteName)
    {
        var validator = GetValidator(websiteName);
        return validator?.GetIdFormat() ?? "请输入有效的ID";
    }
    
    /// <summary>
    /// 获取ID示例
    /// </summary>
    public static string GetIdExample(string websiteName)
    {
        var validator = GetValidator(websiteName);
        return validator?.GetIdExample() ?? "";
    }
    
    /// <summary>
    /// 注册新的验证器
    /// </summary>
    public static void RegisterValidator(string websiteName, IWebsiteIdValidator validator)
    {
        Validators[websiteName] = validator;
    }
    
    /// <summary>
    /// 获取所有支持的网站
    /// </summary>
    public static IEnumerable<string> GetSupportedWebsites()
    {
        return Validators.Keys;
    }
}