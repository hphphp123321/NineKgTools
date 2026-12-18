using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media;

namespace NineKgTools.Core.Services.Media;

/// <summary>识别只返回读取得到的事实。由调用者决定是否暂存或提交，取消始终向上传播。</summary>
public abstract record IdentificationOutcome
{
    private IdentificationOutcome() { }

    public sealed record Existing(int MediaId, string Title, string MediaType) : IdentificationOutcome;
    internal sealed record Pending(MediaBase Preview) : IdentificationOutcome;
    public sealed record Matched(WorkMetadata Metadata, MediaDraft Draft) : IdentificationOutcome;
    // 保留查询前的来源 ID，不能在用户移除记录后把迟到的未匹配结果当成新文件。
    public sealed record NoMatch(string Path, int SourceId = 0) : IdentificationOutcome;
    // 自动扫描不重复查询此前没有结果的来源。来源留在待识别列表，手动识别或重新扫描时再查。
    internal sealed record KnownUnmatched(string Path, int SourceId) : IdentificationOutcome;
    public sealed record CacheMiss : IdentificationOutcome;
    public sealed record Unavailable(string Reason, bool CanRetry) : IdentificationOutcome;

    public string? FailureReason => this switch
    {
        CacheMiss => "仅缓存模式下未找到可用的缓存",
        NoMatch => "所有网站均未找到匹配结果",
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
    public string? FailureMessage => Outcome is IdentificationOutcome.Unavailable { CanRetry: true }
        ? "站点暂时不可用，请稍后重试。" : Outcome.FailureReason;

    internal IdentificationPreview(IdentificationOutcome outcome, MediaBase? existing = null)
    {
        Outcome = outcome;
        Media = Draft?.Preview ?? existing;
    }
}
