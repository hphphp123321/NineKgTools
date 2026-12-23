using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;

namespace NineKgTools.Desktop.Services;

/// <summary>跟踪用户已确认的媒体写入，等待范围包含 Core 作用域的释放。</summary>
public sealed class DesktopMediaWriter(DesktopShutdown shutdown, ScopedOperation<FilesService> files,
    ScopedOperation<MediaService> media, PendingBatchService batches)
{
    public Task<int> CommitAsync(MediaDraft draft) =>
        shutdown.SaveAsync(() => files.RunAsync(service => service.CommitAsync(draft)));

    public Task<MediaEdit> SaveEditAsync(MediaEdit edit, Action? written = null) =>
        shutdown.SaveAsync(() => media.SaveEditAsync(edit, written));

    public Task<MediaEdit> ConfirmConversionAsync(MediaConversionPreview preview) =>
        shutdown.SaveAsync(() => media.ConfirmConversionAsync(preview));

    public Task<MediaEdit> ConfirmReplacementAsync(MediaReplacement replacement) =>
        shutdown.SaveAsync(() => media.ConfirmReplacementAsync(replacement));

    public Task<PendingBatchResult> ApproveAsync(IEnumerable<MediaDraft> drafts) =>
        shutdown.SaveAsync(() => batches.ApproveAsync(drafts), result => result.Failed == 0);
}
