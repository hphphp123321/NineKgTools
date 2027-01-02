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
    ScopedOperation<FilesService> files, ScopedOperation<MediaService> media)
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
        return options != null && await IdentifyAsync(path, options, expectedSource, IdentificationGoal.Import);
    }

    /// <summary>用户自己指出是哪一部作品：按名称查找，或者给出编号、作品页地址。</summary>
    /// <param name="goal">选好之后做什么。已入库的来源可以直接整体替换。</param>
    public async Task<bool> RematchAsync(MediaSource source, IdentificationGoal goal = IdentificationGoal.Import) =>
        await WorkPickerDialog.ShowAsync(dialogs, source) is { } work &&
        await IdentifyAsync(source.FullPath, IdentificationOptions.CreateManual(work.Site, work.Id), source, goal);

    private async Task<bool> IdentifyAsync(string path, IdentificationOptions options, MediaSource? expectedSource, IdentificationGoal goal)
    {
        try
        {
            var preview = await RunWithProgressAsync(path, options, expectedSource);
            if (preview.Media == null)
            {
                snackbar.Add(preview.FailureMessage ?? "未能识别媒体", Severity.Warning);
                return false;
            }
            return goal == IdentificationGoal.Replace && preview.Draft != null
                ? await ReplaceAsync(preview.Draft) : await ShowAsync(preview.Media, preview.Draft);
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

    /// <summary>不打开预览，直接入库。遇到同名作品，或者文件在识别之后换过时，改为打开预览，让用户核对再决定。</summary>
    public async Task<bool> ImportAsync(MediaDraft draft)
    {
        try
        {
            await files.RunAsync(service => service.CommitAsync(draft));
            snackbar.Add(DescribeSaved(draft, refresh: false), Severity.Success);
            return true;
        }
        catch (MediaConflictException ex) when (ex.Existing != null || ex.IsFileReplaced)
        {
            return await ShowPreviewAsync(draft);
        }
        catch (MediaConflictException ex)
        {
            snackbar.Add(ex.Message, Severity.Warning);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "入库失败: {Path}", draft.Source.FullPath);
            snackbar.Add("没有入库成功，请稍后重试。", Severity.Error);
        }
        return false;
    }

    private static string DescribeSaved(MediaDraft draft, bool refresh) => draft.MovedFrom != null
        ? $"来源已移动，“{draft.Preview.Title}”已跟到新位置"
        : $"{(refresh ? "已更新" : "已入库")}：{draft.Preview.Title}";

    private async Task<bool> ShowAsync(MediaBase work, MediaDraft? draft)
    {
        var refresh = draft?.OriginalTitle != null; // 入库之后草稿会换成新的来源信息
        var title = draft == null ? "已入库" : refresh ? "更新媒体资料" : "核对识别结果";
        var dialog = await dialogs.ShowAsync<MediaInfoDialog>(title, new DialogParameters
        {
            { nameof(MediaInfoDialog.Media), work },
            { nameof(MediaInfoDialog.Draft), draft }
        }, Options);
        switch (await dialog.Result)
        {
            case { Canceled: false, Data: MediaInfoDialog.ReplaceRequest request }:
                return await ReplaceAsync(request.Draft);
            case { Canceled: false, Data: MediaDraft saved }:
                snackbar.Add(DescribeSaved(saved, refresh), Severity.Success);
                return true;
            default:
                return false;
        }
    }

    /// <summary>把已入库的记录整个换成草稿里的这部作品。替换前列出会失去的内容。</summary>
    private async Task<bool> ReplaceAsync(MediaDraft draft)
    {
        try
        {
            var replacement = await media.BeginReplacementAsync(draft);
            if (!await MediaReplacementDialog.ShowAsync(dialogs, replacement)) return false;
            snackbar.Add($"已换成：{replacement.Title}", Severity.Success);
            return true;
        }
        catch (MediaConflictException ex)
        {
            snackbar.Add(ex.Message, Severity.Warning);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "核对替换内容失败: {Path}", draft.Source.FullPath);
            snackbar.Add("没有替换，请稍后重试。", Severity.Error);
        }
        return false;
    }
}

/// <summary>识别出作品之后做什么。</summary>
public enum IdentificationGoal
{
    /// <summary>入库。来源已经入库时，只补上原来空着的资料。</summary>
    Import,

    /// <summary>把已入库的记录整个换成识别出的作品。</summary>
    Replace
}
