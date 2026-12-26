using Microsoft.EntityFrameworkCore;
using NineKgTools.Core.Models.Media.Source;

namespace NineKgTools.Core.Services.Media;

/// <summary>只读核对信息，不向宿主返回原始 JSON、可提交的草稿或被跟踪实体。</summary>
public sealed record SourceIssue(int SourceId, string? FullPath, int? MediaId, int? PendingId, string Reason)
{
    public string Reference => $"来源 #{SourceId}"
        + (MediaId is int media ? $" · 媒体 #{media}" : "")
        + (PendingId is int pending ? $" · 待入库 #{pending}" : "");
}

/// <param name="Failed">待识别的来源里，因为站点没能答复而没识别成的数量。</param>
public sealed record InboxCounts(int Unidentified, int Pending, int NeedsReview, int Failed);

/// <param name="NothingImported">库里没有任何作品和来源，用户还没有导入过。</param>
/// <param name="TakenTitles">待入库的标题里，库里已经有同名作品的那些。</param>
public sealed record PendingInbox(IReadOnlyList<MediaSource> Unidentified, IReadOnlyList<MediaDraft> Drafts,
    IReadOnlyList<SourceIssue> Issues, bool NothingImported, IReadOnlySet<string> TakenTitles)
{
    /// <summary>因为站点没能答复而没识别成的来源，网络恢复后可以直接重试。</summary>
    public IReadOnlyList<MediaSource> Failed { get; } = Unidentified.Where(s => s.SiteFailures != null).ToArray();
}

public partial class PendingIdentificationService
{
    public async Task<PendingInbox> LoadInboxAsync(CancellationToken ct = default)
    {
        var unidentified = new List<MediaSource>();
        var drafts = new List<MediaDraft>();
        var issues = new List<SourceIssue>();
        await ReadInboxAsync(unidentified, drafts, issues, ct);
        var nothingImported = unidentified.Count + drafts.Count + issues.Count == 0 && !await db.Medias.AnyAsync(ct);
        var titles = drafts.Select(d => d.Preview.Title).Distinct().ToArray();
        var taken = titles.Length == 0 ? [] : await db.Medias.Where(m => titles.Contains(m.Title)).Select(m => m.Title).ToListAsync(ct);
        return new PendingInbox(unidentified, drafts, issues, nothingImported, taken.ToHashSet());
    }

    public Task<InboxCounts> GetInboxCountsAsync(CancellationToken ct = default) =>
        ReadInboxAsync(null, null, null, ct);

    // 用同一次来源查询区分两种可操作记录，避免另一窗口在两个列表加载之间确认或丢弃。
    // 首页也校验 JSON，但只累计数量，不构造或持有整批预览和版本摘要。
    private async Task<InboxCounts> ReadInboxAsync(List<MediaSource>? unidentified, List<MediaDraft>? drafts,
        List<SourceIssue>? issues, CancellationToken ct)
    {
        var rows = from source in db.MediaSources.AsNoTracking()
                   join candidate in db.PendingIdentifications.AsNoTracking()
                       on source.Id equals candidate.MediaSourceId into candidates
                   from pending in candidates.DefaultIfEmpty()
                   where !source.Identified || !source.InDatabase || source.MediaBase == null || pending != null
                   select new { Source = source, MediaId = (int?)source.MediaBase!.Id, Pending = pending };

        if (drafts != null)
            rows = rows.OrderByDescending(r => r.Pending!.IdentifiedAt).ThenBy(r => r.Source.Id);

        int unrecognized = 0, failed = 0, ready = 0, invalid = 0;
        await foreach (var row in rows.AsAsyncEnumerable().WithCancellation(ct))
        {
            ct.ThrowIfCancellationRequested();
            var source = row.Source;
            var pending = row.Pending;
            string reason;
            switch (source.Classify(row.MediaId.HasValue, pending != null))
            {
                case SourceState.Unidentified:
                    unidentified?.Add(source);
                    unrecognized++;
                    if (source.SiteFailures != null) failed++;
                    continue;
                case SourceState.Imported:
                    continue;
                case SourceState.Pending:
                    try
                    {
                        var media = EnsureReadable(pending!, logFailure: drafts != null);
                        drafts?.Add(BindDraft(source, pending!, media));
                        ready++;
                        continue;
                    }
                    catch (MediaConflictException ex)
                    {
                        reason = ex.Message;
                    }
                    break;
                default:
                    reason = source.DescribeConflict(row.MediaId.HasValue, pending != null);
                    break;
            }
            invalid++;
            issues?.Add(new SourceIssue(source.Id, source.FullPath, row.MediaId, pending?.Id, reason));
        }

        // 旧库可能在禁用外键检查时留下孤立记录。显式反连接，避免必需导航的内连接隐藏它们。
        var orphans = db.PendingIdentifications.AsNoTracking()
            .Where(p => !db.MediaSources.Any(s => s.Id == p.MediaSourceId))
            .Select(p => new { p.Id, p.MediaSourceId });
        await foreach (var orphan in orphans.AsAsyncEnumerable().WithCancellation(ct))
        {
            invalid++;
            issues?.Add(new SourceIssue(orphan.MediaSourceId, null, null, orphan.Id, "待入库结果关联的来源已不存在。"));
        }
        return new InboxCounts(unrecognized, ready, invalid, failed);
    }
}
