using Microsoft.AspNetCore.Components;
using MudBlazor;
using NineKgTools.Components.Common;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Source;
using NineKgTools.Utils;

namespace NineKgTools.Components.Medias;

/// <summary>
/// 核对识别结果：看清文件、站点和匹配依据，可以改选别的候选，再决定入库。没有草稿时只展示已入库的作品。
/// </summary>
public partial class MediaInfoDialog : ComponentBase, IDisposable
{
    /// <summary>用户要的不是补空缺，而是把已入库的记录整个换成这部作品。</summary>
    public sealed record ReplaceRequest(MediaDraft Draft);

    [CascadingParameter] private IMudDialogInstance MudDialog { get; set; } = null!;
    [Inject] private IDialogService Dialogs { get; set; } = null!;
    [Inject] private ScopedOperation<FilesService> Files { get; set; } = null!;
    [Inject] private ScopedOperation<MediaService> Medias { get; set; } = null!;
    [Inject] private ScopedOperation<SourceService> Sources { get; set; } = null!;

    /// <summary>要展示的媒体信息。</summary>
    [Parameter] public MediaBase Media { get; set; } = null!;
    /// <summary>等用户确认的结果。为空时只展示。</summary>
    [Parameter] public MediaDraft? Draft { get; set; }

    private DraftReview? _review;
    private bool _showOthers;
    private readonly CancellationTokenSource _closing = new();

    // 改选候选之后和参数不再是同一份。
    private MediaBase? Work => _review?.Work ?? Media;

    protected override async Task OnInitializedAsync()
    {
        if (Draft == null) return;
        _showOthers = Draft.Match is { IsCertain: false };
        _review = new DraftReview(Draft, Files, Medias, Sources);
        _review.Changed += OnChanged;
        await _review.CheckTitleAsync(_closing.Token);
    }

    private void OnChanged() => _ = InvokeAsync(StateHasChanged);

    private async Task PickAsync()
    {
        if (await WorkPickerDialog.ShowAsync(Dialogs, _review!.Draft.Source, _review.Selected) is { } work) await ChooseAsync(work);
    }

    private Task ChooseAsync(WorkCandidate work) => _review!.ChooseAsync(work, _closing.Token);

    private bool CanPreview(Image image) => Work!.CanPreview(image);

    /// <summary>
    /// 关闭（取消）。保存中禁止关闭。
    /// </summary>
    private void Close()
    {
        if (_review is not { IsSaving: true }) MudDialog.Cancel();
    }

    private async Task ConfirmAsync()
    {
        if (await MudDialog.KeepOpenAsync(() =>
                _review!.ImportAsync(draft => Files.RunAsync(service => service.CommitAsync(draft)), _closing.Token)))
            MudDialog.Close(DialogResult.Ok(_review!.Draft));
    }

    public void Dispose()
    {
        _closing.Cancel();
        if (_review != null) _review.Changed -= OnChanged;
    }

    /// <summary>
    /// 为标签生成不同颜色
    /// </summary>
    private Color GetTagColor(int index)
    {
        Color[] colors =
        {
            Color.Primary,
            Color.Secondary,
            Color.Tertiary,
            Color.Info,
            Color.Success,
            Color.Warning,
            Color.Dark
        };

        return colors[index % colors.Length];
    }
}
