using Microsoft.AspNetCore.Components;
using MudBlazor;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Tasks.Progress;
using Serilog;

namespace NineKgTools.Components.Medias;

/// <summary>选项、进度和确认共用一次识别结果。等待用户期间不持有数据库上下文。</summary>
public sealed class IdentificationDialogService(IDialogService dialogs, ISnackbar snackbar, Config config,
    ScopedOperation<FilesService> files)
{
    private static readonly DialogOptions Options = new()
    {
        MaxWidth = MaxWidth.Medium, FullWidth = true, CloseButton = true,
        CloseOnEscapeKey = true, Position = DialogPosition.Center
    };

    public async Task<IdentificationOptions?> ChooseOptionsAsync(string path, IdentificationOptions? initial = null)
    {
        var dialog = await dialogs.ShowAsync<IdentificationOptionsDialog>("识别选项配置", new DialogParameters
        {
            { nameof(IdentificationOptionsDialog.SourcePath), path },
            { nameof(IdentificationOptionsDialog.InitialOptions), initial }
        }, Options);
        return await dialog.Result is { Canceled: false, Data: IdentificationOptions options } ? options : null;
    }

    public async Task<bool> IdentifyAsync(string path, MediaSource? expectedSource = null, bool refresh = false)
    {
        var initial = config.Identification.ToIdentificationOptions();
        initial.AutoAddToDatabase = false;
        initial.SourcePath = path;
        if (refresh) initial.SkipCache = true;
        var options = await ChooseOptionsAsync(path, initial);
        if (options == null) return false;

        try
        {
            var preview = await RunWithProgressAsync(path, options, expectedSource);
            if (preview.Media == null)
            {
                snackbar.Add(preview.FailureMessage ?? "未能识别媒体", Severity.Warning);
                return false;
            }
            return await ShowAsync(preview.Media, preview.Draft);
        }
        catch (OperationCanceledException)
        {
            snackbar.Add("识别已取消", Severity.Info);
        }
        catch (MediaConflictException ex)
        {
            snackbar.Add(ex.Message, Severity.Warning);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "识别媒体失败: {Path}", path);
            snackbar.Add("识别失败，请稍后重试。", Severity.Error);
        }
        return false;
    }

    private async Task<IdentificationPreview> RunWithProgressAsync(string path, IdentificationOptions options,
        MediaSource? expectedSource)
    {
        using var cancellation = new CancellationTokenSource();
        var loading = await dialogs.ShowAsync<IdentificationLoadingDialog>("", new DialogParameters
        {
            { nameof(IdentificationLoadingDialog.OnCancel), EventCallback.Factory.Create(this, () => cancellation.Cancel()) }
        }, new DialogOptions
        {
            NoHeader = true, CloseButton = false, BackdropClick = false,
            CloseOnEscapeKey = false, Position = DialogPosition.Center
        });
        try
        {
            var reporter = new DialogProgressReporter();
            if (loading.Dialog is IdentificationLoadingDialog progress) reporter.OnProgress += progress.HandleProgress;
            var preview = await files.RunAsync(s => s.IdentifyForPreviewAsync(path, options, reporter,
                cancellation.Token, expectedSource));
            cancellation.Token.ThrowIfCancellationRequested();
            return preview;
        }
        finally
        {
            loading.Close();
        }
    }

    public Task<bool> ShowPreviewAsync(MediaDraft draft) => ShowAsync(draft.Preview, draft);

    private async Task<bool> ShowAsync(MediaBase media, MediaDraft? draft)
    {
        var refresh = draft?.OriginalTitle != null;
        var parameters = new DialogParameters
        {
            { nameof(MediaInfoDialog.Media), media },
            { nameof(MediaInfoDialog.HideConfirmButton), draft == null }
        };
        if (draft != null)
        {
            parameters.Add(nameof(MediaInfoDialog.OnConfirmAsync),
                new Func<MediaBase, Task>(_ => files.RunAsync(s => s.CommitAsync(draft))));
            if (refresh)
            {
                parameters.Add(nameof(MediaInfoDialog.ConfirmText), "确认更新");
                parameters.Add(nameof(MediaInfoDialog.RefreshNotice), draft.RefreshNotice);
                parameters.Add(nameof(MediaInfoDialog.SuggestedTitle), draft.SuggestedTitle);
            }
        }

        var dialog = await dialogs.ShowAsync<MediaInfoDialog>(draft == null ? "已入库" : "媒体信息", parameters, Options);
        if (await dialog.Result is not { Canceled: false } || draft == null) return false;
        snackbar.Add(refresh ? $"已更新媒体 {media.Title}" : $"添加媒体到数据库成功: {media.Title}", Severity.Success);
        return true;
    }
}
