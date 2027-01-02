using YamlDotNet.Serialization;

namespace NineKgTools.Core.Services.Configs;

public class AppConfig
{
    [YamlMember(Alias = "web_host", Description = "主机地址, 例如: ::")]
    public string WebHost { get; set; } = null!;

    [YamlMember(Alias = "web_port", Description = "端口")]
    public int WebPort { get; set; } = 23333;

    [YamlMember(Alias = "proxy", Description = "代理设置")]
    public ProxyConfig Proxy { get; set; } = null!;

    [YamlMember(Alias = "user_agent", Description = "浏览器User-Agent")]
    public string? UserAgent { get; set; }


    public AppConfig Copy()
    {
        return new AppConfig
        {
            WebHost = WebHost,
            WebPort = WebPort,
            // 必须复制：设置页直接绑定这份副本，共用同一个对象会让没保存的输入立刻影响所有请求。
            Proxy = Proxy?.Copy() ?? new ProxyConfig(),
            UserAgent = UserAgent,
        };
    }
}

public class ProxyConfig
{
    [YamlMember(Alias = "proxy_addr", Description = "代理地址，以http://或https://开头")]
    public string? ProxyAddr { get; set; }
    
    [YamlMember(Alias = "proxy_user", Description = "代理用户名")]
    public string? ProxyUser { get; set; }
    
    [YamlMember(Alias = "proxy_password", Description = "代理密码")]
    public string? ProxyPassword { get; set; }
    
    /// <summary>是否配置了代理。清空输入框得到的空字符串等同于没有配置。</summary>
    [YamlIgnore]
    public bool IsConfigured => !string.IsNullOrWhiteSpace(ProxyAddr);

    /// <summary>代理地址要写完整。只写“127.0.0.1:7890”时每个请求都会失败，保存前就该提示。</summary>
    public static bool IsValidAddress(string? address) =>
        Uri.TryCreate(address?.Trim(), UriKind.Absolute, out var uri) && uri.Host.Length > 0 &&
        uri.Scheme is "http" or "https" or "socks4" or "socks4a" or "socks5";

    public const string AddressHint = "代理地址要写完整，例如 http://127.0.0.1:7890";

    public ProxyConfig Copy()
    {
        return new ProxyConfig
        {
            ProxyAddr = string.IsNullOrWhiteSpace(ProxyAddr) ? null : ProxyAddr.Trim(),
            ProxyUser = string.IsNullOrEmpty(ProxyUser) ? null : ProxyUser,
            ProxyPassword = string.IsNullOrEmpty(ProxyPassword) ? null : ProxyPassword
        };
    }
}
