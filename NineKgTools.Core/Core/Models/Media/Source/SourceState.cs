namespace NineKgTools.Core.Models.Media.Source;

/// <summary>按实际关联核对旧库中的两个标志。只有三个有效状态，其他组合必须保留给用户核对。</summary>
internal enum SourceState { Unidentified, Pending, Imported, NeedsReview }

internal static class SourceStates
{
    public static SourceState Classify(this MediaSource source, bool hasMedia, bool hasPending) =>
        (source.Identified, source.InDatabase, hasMedia, hasPending) switch
        {
            (false, false, false, false) => SourceState.Unidentified,
            (true, false, false, true) => SourceState.Pending,
            (true, true, true, false) => SourceState.Imported,
            _ => SourceState.NeedsReview
        };

    public static void MarkPending(this MediaSource source)
    {
        source.Identified = true;
        source.InDatabase = false;
        source.SiteFailures = null;
    }

    public static void MarkImported(this MediaSource source)
    {
        source.Identified = true;
        source.InDatabase = true;
        source.SiteFailures = null;
    }

    public static string DescribeConflict(this MediaSource source, bool hasMedia, bool hasPending)
    {
        if (hasMedia && hasPending) return "同一来源同时关联正式媒体和待入库结果。";
        if (hasMedia) return "已关联正式媒体，但来源未标记为已识别并入库。";
        if (source.InDatabase) return "来源标记为已入库，但找不到关联的正式媒体。";
        if (hasPending) return "已有待入库结果，但来源仍标记为待识别。";
        return "来源标记为已识别，但找不到待入库结果或正式媒体。";
    }
}
