using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace NineKgTools.Core.Models.Identification;

[JsonConverter(typeof(JsonStringEnumConverter<WorkMatchKind>))]
public enum WorkMatchKind
{
    /// <summary>按作品编号找到，不看名称。</summary>
    ById,

    /// <summary>站点上的名称和文件名一致。</summary>
    SameTitle,

    /// <summary>名称相近，但有续作编号、副标题等差别，或者说不清是哪一部、是不是同一个版本，要由用户确认。</summary>
    SimilarTitle
}

/// <summary>站点凭什么认定是这部作品。只描述这一次识别，不随作品资料缓存。</summary>
/// <param name="Score">匹配度，0 到 1。只有名称一致或按编号找到时才是 1。</param>
/// <param name="Candidates">同一次搜索里的全部候选，包括选中的这一部，按匹配度排列。</param>
public sealed record WorkMatch(string Site, string? Id, WorkMatchKind Kind, double Score, ImmutableArray<WorkCandidate> Candidates)
{
    /// <summary>站点给出的标题。用户可以在确认前改掉入库标题，核对时仍要看到原来的。</summary>
    public string? Title { get; init; }

    /// <summary>名称一致，但文件名开头括号里的这段内容说不清是什么，可能是另一个版本。没有这种情况时为空。</summary>
    public string? Doubt { get; init; }

    /// <summary>名称一致，但站点上另有一部作品的名称同样对得上，不能确定是哪一部。</summary>
    public bool HasNamesake { get; init; }

    /// <summary>搜索结果里的名称一致，作品页上却是别的名称，例如列表还没有更新。</summary>
    public bool IsListedDifferently { get; init; }

    /// <summary>可以不经用户确认直接入库。</summary>
    [JsonIgnore]
    public bool IsCertain => Kind != WorkMatchKind.SimilarTitle;

    public static WorkMatch ById(string site, string? id) => new(site, id, WorkMatchKind.ById, 1, []);

    /// <summary>要用户确认的原因。</summary>
    [JsonIgnore]
    public string UncertainReason => IsListedDifferently ? $"搜索结果里的名称一致，作品页上写的却是“{Title}”"
        : HasNamesake ? "名称一致，但站点上不止一部叫这个名字"
        : Doubt == null ? "名称不完全一致" : $"名称一致，但不能确定“{Doubt}”是不是另一个版本";

    /// <summary>站点和匹配依据，供用户核对。</summary>
    public string Describe() => Kind switch
    {
        WorkMatchKind.ById => $"{Site} · 按编号{(string.IsNullOrEmpty(Id) ? "" : $" {Id} ")}找到",
        WorkMatchKind.SameTitle => $"{Site} · 名称一致",
        _ when Doubt != null || HasNamesake || IsListedDifferently => $"{Site} · {UncertainReason}",
        _ => $"{Site} · 匹配度 {Score * 100:0}% · {UncertainReason}"
    };
}

/// <summary>站点搜索结果里的一部作品，还没有读取详情。</summary>
/// <param name="AltTitle">同一部作品的另一个名字，例如 Bangumi 的中文名。</param>
public sealed record WorkCandidate(string Site, string Id, string Title, string? AltTitle, double Score)
{
    [JsonIgnore]
    public string DisplayTitle => string.IsNullOrWhiteSpace(AltTitle) || AltTitle == Title ? Title : $"{Title}（{AltTitle}）";

    /// <summary>站点标明的类型，例如“动画”。同名的改编作品要靠它区分。没有标明时为空。</summary>
    public string? Kind { get; init; }

    /// <summary>站点、类型和匹配度。用户自己给出编号或作品页时没有匹配度可言。</summary>
    public string Describe() => Site + (Kind == null ? "" : $" · {Kind}") + (Score is > 0 and < 1 ? $" · 匹配度 {Score * 100:0}%" : "");
}
