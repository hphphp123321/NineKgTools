using Microsoft.AspNetCore.Components;
using MudBlazor;
using NineKgTools.Components.FileExplorer;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Media;
using Serilog;

namespace NineKgTools.Components.Medias;

public sealed class ManualAddMediaHelper(IDialogService dialogService, ScopedOperation<FilesService> files,
    ISnackbar snackbar, NavigationManager navigation)
{
    /// <summary>先选文件夹还是单个文件，再选路径，最后填写资料。</summary>
    public async Task PickAndOpenAsync()
    {
        if (await MediaKindPickerDialog.ShowAsync(dialogService) is not { } kind) return;

        var mode = kind == MediaKind.Folder ? FileSelectMode.Folder : FileSelectMode.File;
        if (await FileExplorer.FileExplorer.ShowAsync(dialogService, mode) is { } path) await OpenByPathAsync(path);
    }

    public async Task OpenByPathAsync(string path, int? expectedUnidentifiedId = null)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            snackbar.Add("路径为空，无法手动添加媒体", Severity.Warning);
            return;
        }

        ManualAddTarget target;
        try
        {
            target = await files.RunAsync(s => s.BeginManualAddAsync(path, expectedUnidentifiedId));
            if (target.ExistingMediaId is int id)
            {
                snackbar.Add("该路径已有媒体，已跳转到详情", Severity.Info);
                navigation.NavigateTo($"/media/{id}");
                return;
            }
        }
        catch (MediaConflictException ex)
        {
            snackbar.Add(ex.Message, Severity.Warning);
            return;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "手动添加媒体前的路径检测失败: {Path}", path);
            snackbar.Add("检测路径状态失败，请稍后重试。", Severity.Error);
            return;
        }

        var parameters = new DialogParameters
        {
            { nameof(ManualAddMediaDialog.Target), target }
        };
        var options = new DialogOptions
        {
            MaxWidth = MaxWidth.Small,
            FullWidth = true,
            CloseButton = true,
            CloseOnEscapeKey = true,
            Position = DialogPosition.Center
        };

        var dialog = await dialogService.ShowAsync<ManualAddMediaDialog>(
            "手动添加媒体", parameters, options);
        var result = await dialog.Result;

        if (result is { Canceled: false, Data: ManualAddMediaResult ok })
        {
            snackbar.Add("已入库", Severity.Success);

            // FullyFilled=true 表示用户在对话框里就填完了选填项，不再强制切到编辑模式
            var suffix = ok.FullyFilled ? string.Empty : "?edit=true";
            navigation.NavigateTo($"/media/{ok.MediaId}{suffix}");
        }
    }
}
