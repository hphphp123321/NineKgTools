using MudBlazor;

namespace NineKgTools.Components.Common;

internal static class DialogExtensions
{
    /// <summary>
    /// 写入期间不能用 Esc、右上角的叉或点背景关闭对话框，否则外面会当成用户取消了，实际却已经写入。没有写成时恢复原样。
    /// </summary>
    public static async Task<bool> KeepOpenAsync(this IMudDialogInstance dialog, Func<Task<bool>> save)
    {
        var options = dialog.Options;
        await dialog.SetOptionsAsync(options with { CloseButton = false, CloseOnEscapeKey = false, BackdropClick = false });
        var saved = false;
        try { return saved = await save(); }
        finally
        {
            if (!saved) await dialog.SetOptionsAsync(options);
        }
    }
}
