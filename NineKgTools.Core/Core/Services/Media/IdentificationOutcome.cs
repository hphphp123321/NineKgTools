using NineKgTools.Core.Models.Identification;

namespace NineKgTools.Core.Services.Media;

/// <summary>识别只返回读取得到的事实。由调用者决定是否暂存或提交，取消始终向上传播。</summary>
public abstract record IdentificationOutcome
{
    private IdentificationOutcome() { }

    public sealed record Existing(int MediaId, string Title, string MediaType) : IdentificationOutcome;
    public sealed record Matched(WorkMetadata Metadata, MediaDraft Draft) : IdentificationOutcome;
    // 保留查询前的来源 ID，不能在用户移除记录后把迟到的未匹配结果当成新文件。
    public sealed record NoMatch(string Path, int SourceId = 0) : IdentificationOutcome;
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
