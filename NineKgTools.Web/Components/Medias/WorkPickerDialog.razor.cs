using Microsoft.AspNetCore.Components;
using MudBlazor;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Websites;
using Serilog;

namespace NineKgTools.Components.Medias;

public partial class WorkPickerDialog : ComponentBase, IDisposable
{
    [CascadingParameter] private IMudDialogInstance Dialog { get; set; } = null!;
    [Inject] private ScopedOperation<WebsiteService> Websites { get; set; } = null!;

    /// <summary>打开时先按它查找一次，通常是文件夹名。</summary>
    [Parameter] public string Name { get; set; } = "";
    [Parameter] public TopCategory Category { get; set; }
    /// <summary>现在认定的作品，在结果里标出来。</summary>
    [Parameter] public WorkCandidate? Current { get; set; }

    private string _text = "";
    private bool _searching;
    private WorkSearch? _found;
    private CancellationTokenSource? _search;

    /// <returns>用户选中的作品，取消时为 null。</returns>
    public static async Task<WorkCandidate?> ShowAsync(IDialogService dialogs, MediaSource source, WorkCandidate? current = null)
    {
        var parameters = new DialogParameters<WorkPickerDialog>
        {
            { d => d.Name, source.GetWorkName() },
            { d => d.Category, source.PossibleTopCategory },
            { d => d.Current, current }
        };
        var dialog = await dialogs.ShowAsync<WorkPickerDialog>("查找作品", parameters,
            new DialogOptions { MaxWidth = MaxWidth.Small, FullWidth = true, CloseButton = true, CloseOnEscapeKey = true });
        return await dialog.Result is { Canceled: false, Data: WorkCandidate work } ? work : null;
    }

    protected override async Task OnInitializedAsync()
    {
        _text = Name;
        if (_text.Length > 0) await SearchAsync();
    }

    private async Task SearchAsync()
    {
        var text = _text.Trim();
        if (text.Length == 0) return;
        // 又查了别的名字时，前一次的结果作废。
        _search?.Cancel();
        var search = _search = new CancellationTokenSource();
        _searching = true;
        _found = null;
        StateHasChanged();
        try
        {
            var found = await Websites.RunAsync(service => service.SearchAsync(text, Category, search.Token));
            if (search == _search) _found = found;
        }
        catch (Exception) when (search.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Log.Error(ex, "查找作品失败: {Text}", text);
            _found = new WorkSearch([], []) { EmptyNote = "查找时出错，请稍后重试。" };
        }
        finally
        {
            if (search == _search) _searching = false;
        }
    }

    private void Choose(WorkCandidate work) => Dialog.Close(DialogResult.Ok(work));

    public void Dispose()
    {
        _search?.Cancel();
        _search = null;
    }
}
