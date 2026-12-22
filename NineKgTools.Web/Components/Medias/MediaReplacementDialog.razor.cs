using Microsoft.AspNetCore.Components;
using MudBlazor;
using NineKgTools.Components.Common;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Media;
using Serilog;

namespace NineKgTools.Components.Medias;

public partial class MediaReplacementDialog : ComponentBase
{
    [CascadingParameter] private IMudDialogInstance Dialog { get; set; } = null!;
    [Inject] private ScopedOperation<MediaService> Media { get; set; } = null!;

    [Parameter, EditorRequired] public MediaReplacement Replacement { get; set; } = null!;

    private string _title = "";
    private string? _error;
    private bool _saving;
    private ReplacedField[] Edited => Replacement.Changes.Where(c => c.IsEdited).ToArray();
    private ReplacedField[] Others => Replacement.Changes.Where(c => !c.IsEdited).ToArray();

    /// <returns>是否已经替换。</returns>
    public static async Task<bool> ShowAsync(IDialogService dialogs, MediaReplacement replacement)
    {
        var parameters = new DialogParameters<MediaReplacementDialog> { { d => d.Replacement, replacement } };
        var dialog = await dialogs.ShowAsync<MediaReplacementDialog>("换成另一部作品", parameters,
            new DialogOptions { MaxWidth = MaxWidth.Small, FullWidth = true, CloseOnEscapeKey = true, BackdropClick = false });
        return await dialog.Result is { Canceled: false };
    }

    protected override void OnInitialized() => _title = Replacement.Title;

    private async Task ConfirmAsync()
    {
        if (_saving || string.IsNullOrWhiteSpace(_title)) return;
        _saving = true;
        _error = null;
        if (await Dialog.KeepOpenAsync(ReplaceAsync)) Dialog.Close(DialogResult.Ok(true));
    }

    private async Task<bool> ReplaceAsync()
    {
        try
        {
            Replacement.Title = _title.Trim();
            await Media.ConfirmReplacementAsync(Replacement);
            return true;
        }
        catch (Exception ex)
        {
            if (ex is not MediaConflictException) Log.Error(ex, "替换作品失败，媒体编号 {Id}", Replacement.MediaId);
            _error = ex is MediaConflictException ? ex.Message : "没有替换成功，原来的资料没有变。请稍后重试。";
            return false;
        }
        finally
        {
            _saving = false;
        }
    }
}
