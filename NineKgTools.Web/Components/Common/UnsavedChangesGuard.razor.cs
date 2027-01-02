using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.JSInterop;
using MudBlazor;

namespace NineKgTools.Components.Common;

/// <summary>
/// 有没保存的修改时，站内跳转、刷新和关闭标签页之前先询问。放进带“保存”按钮的页面，由页面说明哪些内容还没保存。
/// 正在保存时站内跳转等它写完再走，没有保存成功就留在原处。刷新和关闭等不了，照样询问，询问框由浏览器提供，文字不能自定。
/// </summary>
/// <remarks>
/// 输入框的内容在离开输入框时才交给服务器。给编辑区域加上 <c>data-unsaved-guard</c>，正在输入时刷新或关闭也会询问，见 js/unsaved.js。
/// </remarks>
public partial class UnsavedChangesGuard : ComponentBase
{
    [Inject] private IDialogService Dialogs { get; set; } = null!;
    [Inject] private ISnackbar Snackbar { get; set; } = null!;
    [Inject] private IJSRuntime Js { get; set; } = null!;

    /// <summary>没保存的内容叫什么，例如“作品资料”。没有修改时返回 null。</summary>
    [Parameter, EditorRequired] public Func<string?> Unsaved { get; set; } = null!;

    /// <summary>正在进行的保存，结束时说明有没有成功。没有在保存时返回 null，有好几次时先返回哪一次都可以。</summary>
    [Parameter, EditorRequired] public Func<Task<bool>?> Saving { get; set; } = null!;

    private Task<bool>? _asking;

    /// <summary>页面上的动作会丢掉没保存的内容时先问一句。没有修改时直接返回 true。</summary>
    public async Task<bool> ConfirmAsync()
    {
        // 写完之前还不知道能不能保存成功，草稿也只在这个页面上，不能先走。同时进行的几次都要等，等的时候又开始的也一样。
        var (saved, told) = (true, false);
        while (Saving() is { } saving)
        {
            if (!told && await Task.WhenAny(saving, Task.Delay(1000)) != saving)
            {
                Snackbar.Add("正在保存，请稍等。", Severity.Info);
                told = true;
            }
            saved &= await saving;
        }
        if (Unsaved() is not { } name) return true;
        // 询问期间又发生一次跳转（例如按了浏览器的后退）时不再弹第二个框，两次用同一个回答。
        return await (_asking ??= AskAsync(name, saved));
    }

    private async Task<bool> AskAsync(string name, bool saved)
    {
        try
        {
            return await NineKgConfirmDialog.ShowAsync(Dialogs, "还有没保存的修改",
                saved ? $"“{name}”改过之后还没有保存。" : $"“{name}”刚才没有保存成功。",
                intent: ConfirmIntent.Destructive, confirmText: "不保存，离开", cancelText: "继续编辑",
                icon: Icons.Material.Filled.EditNote, warningLine: "离开后，这些修改不能恢复");
        }
        finally
        {
            _asking = null;
        }
    }

    private async Task BeforeNavigationAsync(LocationChangingContext context)
    {
        try
        {
            // 正在输入的内容先交上来，否则不知道有没有改过。
            await Js.InvokeVoidAsync("commitInput");
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or OperationCanceledException) { }
        if (!await ConfirmAsync()) context.PreventNavigation();
    }
}
