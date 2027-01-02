using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using NineKgTools.Core.Services.Files;

namespace NineKgTools.Core.Models.Identification;

/// <summary>站点这次没能给出答案的原因。站点正常回答“没有这部作品”不算。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SiteProblem>))]
public enum SiteProblem
{
    /// <summary>拿到答复后处理出错，详情在日志里。</summary>
    Internal,

    /// <summary>连接不上，包括域名解析、代理和证书问题。</summary>
    Unreachable,

    /// <summary>限定时间内没有答复。</summary>
    Timeout,

    /// <summary>站点拒绝了请求，或自身出错。</summary>
    Rejected,

    /// <summary>答复不是预期的内容，例如被代理或登录页替换。</summary>
    Unreadable,

    /// <summary>不是站点的问题：作品所在的存储没有答复，或者读不到，还没有轮到查询站点。</summary>
    Storage,

    /// <summary>同上，作品里面的一个文件夹没有权限读取。</summary>
    Denied
}

/// <summary>一次识别里某个站点的失败，或者作品所在的存储读不到。随来源保存，界面据此说明原因，下次扫描也据此重试。</summary>
/// <param name="Site">存储读不到的没有站点，只有作品里面的一个文件夹读不到时，是它的名字。</param>
/// <param name="Status">站点返回的错误状态码。没有收到答复时为空。</param>
public sealed record SiteFailure(string Site, SiteProblem Problem, int? Status = null)
{
    /// <summary>作品所在的存储读不到。</summary>
    internal static SiteFailure Storage { get; } = new("", SiteProblem.Storage);

    /// <summary>不是站点的问题，能读到了就再试。</summary>
    [JsonIgnore]
    public bool IsStorage => Problem is SiteProblem.Storage or SiteProblem.Denied;

    public static SiteFailure From(string site, Exception exception) => exception switch
    {
        HttpRequestException { StatusCode: { } status } => new(site, SiteProblem.Rejected, (int)status),
        HttpRequestException => new(site, SiteProblem.Unreachable),
        TimeoutException or OperationCanceledException => new(site, SiteProblem.Timeout),
        InvalidDataException or JsonException => new(site, SiteProblem.Unreadable),
        _ => new(site, SiteProblem.Internal)
    };

    /// <summary>发生了什么、该怎么办。同一种问题的站点合在一起说，例如“连不上 DLsite、Steam，请检查网络或代理。”。</summary>
    public static string Describe(IEnumerable<SiteFailure> failures) => Join(failures, withAdvice: true) + "。";

    /// <summary>只说发生了什么，用在列表的每一行，例如“连不上 DLsite、Steam”。</summary>
    public static string Summarize(IEnumerable<SiteFailure> failures) => Join(failures, withAdvice: false);

    private static string Join(IEnumerable<SiteFailure> failures, bool withAdvice)
    {
        var parts = failures.GroupBy(f => (f.Problem, f.Status, HasName: f.Site.Length > 0)).OrderByDescending(g => g.Count()).Select(group =>
        {
            var (fact, advice) = Explain(string.Join("、", group.Select(f => f.Site).Distinct()), group.Key.Problem, group.Key.Status);
            return withAdvice ? $"{fact}，{advice}" : fact;
        }).ToArray();
        return parts.Length == 0 ? "站点没有给出结果" : string.Join("；", parts);
    }

    private static (string Fact, string Advice) Explain(string sites, SiteProblem problem, int? status) => (problem, status) switch
    {
        (SiteProblem.Unreachable, _) => ($"连不上 {sites}", "请检查网络或代理"),
        (SiteProblem.Timeout, _) => ($"{sites} 没有及时响应", "请检查网络或代理"),
        (SiteProblem.Rejected, (int)HttpStatusCode.Unauthorized) => ($"{sites} 没有通过身份验证（401）", "请检查站点设置里的密钥"),
        (SiteProblem.Rejected, (int)HttpStatusCode.TooManyRequests) => ($"{sites} 限制了请求次数（429）", "请过一会儿再试"),
        (SiteProblem.Rejected, >= 500) => ($"{sites} 暂时出错（{status}）", "请过一会儿再试"),
        (SiteProblem.Rejected, _) => ($"{sites} 拒绝了请求（{status}）", "请检查代理和站点设置"),
        (SiteProblem.Unreadable, _) => ($"{sites} 返回的内容读不懂", "可能被代理或登录页拦截"),
        (SiteProblem.Storage or SiteProblem.Denied, _) => sites.Length > 0 ? HiddenPartException.Explain(sites, problem == SiteProblem.Denied) : ("所在的存储读不到", "请检查 NAS 或硬盘有没有接上"),
        _ => ($"处理 {sites} 的资料时出错", "详情见日志")
    };
}
