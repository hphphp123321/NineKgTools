using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Source;
using Serilog;

namespace NineKgTools.Core.Services.Media;

public sealed record PendingItemResult(int SourceId, string FullPath, bool Success, string Message)
{
    public string Name => Path.GetFileName(FullPath) is { Length: > 0 } name ? name : $"来源 #{SourceId}";
}

public sealed record PendingBatchResult(string Action, IReadOnlyList<PendingItemResult> Items)
{
    public int Succeeded { get; } = Items.Count(item => item.Success);
    public int Failed => Items.Count - Succeeded;
    public string Summary => $"{Action}完成，成功 {Succeeded} 项，失败 {Failed} 项";
}

/// <summary>逐项使用独立作用域和原始草稿版本。某一项回滚后继续处理同批的其他来源。</summary>
public sealed class PendingBatchService(
    ScopedOperation<FilesService> files,
    ScopedOperation<PendingIdentificationService> pending,
    ScopedOperation<SourceService> sources)
{
    public Task<PendingBatchResult> ApproveAsync(IEnumerable<MediaDraft> drafts, CancellationToken ct = default) =>
        RunAsync("批量入库", drafts, d => d.Source, async draft =>
        {
            await files.RunAsync(s => s.CommitAsync(draft, ct));
            return draft.MovedFrom == null ? "已入库" : "来源已移动，原来的作品已跟到新位置";
        }, ct);

    public Task<PendingBatchResult> DiscardAsync(IEnumerable<MediaDraft> drafts, CancellationToken ct = default) =>
        RunAsync("批量丢弃", drafts, d => d.Source, async draft =>
        {
            await pending.RunAsync(s => s.DiscardAsync(draft, ct));
            return "已退回待识别";
        }, ct);

    public Task<PendingBatchResult> RemoveAsync(IEnumerable<MediaSource> items, CancellationToken ct = default) =>
        RunAsync("批量移除", items, s => s, async source =>
        {
            await sources.RunAsync(s => s.RemoveUnidentifiedAsync(source.Id, ct));
            return "已移除来源，磁盘文件保留";
        }, ct);

    public Task<PendingBatchResult> QueueAsync(IEnumerable<MediaSource> items, CancellationToken ct = default) =>
        RunAsync("加入识别队列", items, s => s, async source =>
        {
            await files.RunAsync(s => s.QueueUnidentifiedAsync(source, ct));
            return "已加入队列";
        }, ct);

    private static async Task<PendingBatchResult> RunAsync<T>(string action, IEnumerable<T> selected,
        Func<T, MediaSource> sourceOf, Func<T, Task<string>> apply, CancellationToken ct)
    {
        var items = new List<PendingItemResult>();
        foreach (var item in selected.ToArray())
        {
            ct.ThrowIfCancellationRequested();
            var source = sourceOf(item);
            try
            {
                var message = await apply(item);
                items.Add(new(source.Id, source.FullPath, true, message));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                Log.Warning(ex, "{Action}失败 SourceId={SourceId}", action, source.Id);
                var reason = ex switch
                {
                    MediaConflictException => ex.Message,
                    ArgumentException => "来源路径或识别参数无效，请检查文件和过滤规则。",
                    _ => "处理失败，请按来源编号查看日志。"
                };
                items.Add(new(source.Id, source.FullPath, false, reason));
            }
        }
        return new PendingBatchResult(action, items);
    }
}
