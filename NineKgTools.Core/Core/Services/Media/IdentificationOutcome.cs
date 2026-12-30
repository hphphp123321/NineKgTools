using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Source;

namespace NineKgTools.Core.Services.Media;

/// <summary>识别只返回读取得到的事实。由调用者决定是否暂存或提交，取消始终向上传播。</summary>
public abstract record IdentificationOutcome
{
    private IdentificationOutcome() { }

    /// <summary>查询之前来源就已经有识别结果，待入库或者已入库。</summary>
    internal bool HadResult { get; init; }

    /// <summary>识别期间改成了别的名字，那里登记的却是另一个文件，或者原来的位置上换成了另一个、它自己又找不到，结果只能留在原来的名字上。这样的入不了库，先留成候选。</summary>
    internal bool HasLeft { get; init; }

    /// <summary>同上，只是入库的时候读不了内容，看不出换过没有。</summary>
    internal bool IsUnread { get; init; }

    /// <summary>已经从库里退了回来，只是这个位置上另外登记了别的，没有留成候选。</summary>
    internal bool IsTakenBack { get; init; }

    /// <summary>识别时在磁盘上看到的来源。查询可能要等很久，之后登记时不再访问磁盘。</summary>
    internal MediaSource? Found { get; init; }

    public sealed record Existing(int MediaId, string Title, string MediaType) : IdentificationOutcome;
    internal sealed record Pending(MediaBase Preview) : IdentificationOutcome;
    public sealed record Matched(WorkMetadata Metadata, MediaDraft Draft) : IdentificationOutcome;
    // 保留查询前的来源 ID，不能在用户移除记录后把迟到的未匹配结果当成新文件。
    public sealed record NoMatch(string Path, int SourceId = 0) : IdentificationOutcome;
    // 自动扫描不重复查询此前没有结果的来源。来源留在待识别列表，手动识别或重新扫描时再查。
    internal sealed record KnownUnmatched(string Path, int SourceId) : IdentificationOutcome;
    public sealed record CacheMiss : IdentificationOutcome;
    // 有站点没能答复，或者来源所在的存储读不到，不能当成没有匹配。来源同样留在待识别列表，下次扫描照常再试。
    public sealed record SitesFailed(string Path, int SourceId, IReadOnlyList<SiteFailure> Failures) : IdentificationOutcome;
    /// <summary>扫描时读不到，读得到之后发现不是作品，不用识别。</summary>
    internal sealed record Skipped(string Reason) : IdentificationOutcome;
    /// <summary>识别期间改了名，又没有谁会来识别新的名字，要接着按新的名字识别一次。</summary>
    /// <param name="Before">按原来的名字识别的结果。</param>
    internal sealed record Renamed(string NewPath, IdentificationOutcome Before) : IdentificationOutcome;
    /// <summary>来源状态或识别参数不允许这次识别，重试也不会有结果。</summary>
    public sealed record Unavailable(string Reason) : IdentificationOutcome;

    public string? FailureReason => this switch
    {
        CacheMiss => "仅缓存模式下未找到可用的缓存",
        NoMatch => "所有网站均未找到匹配结果",
        SitesFailed failed => SiteFailure.Describe(failed.Failures),
        Unavailable failure => failure.Reason,
        _ => null
    };
}

/// <summary>已入库的结果只供查阅。仅新匹配的结果带有可提交的草稿。</summary>
public sealed class IdentificationPreview
{
    public IdentificationOutcome Outcome { get; }
    public MediaDraft? Draft => (Outcome as IdentificationOutcome.Matched)?.Draft;
    public MediaBase? Media { get; }
    public string? FailureMessage => Outcome.FailureReason;

    internal IdentificationPreview(IdentificationOutcome outcome, MediaBase? existing = null)
    {
        Outcome = outcome;
        Media = Draft?.Preview ?? existing;
    }
}
