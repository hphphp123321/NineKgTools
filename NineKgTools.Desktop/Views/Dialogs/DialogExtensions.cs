using Avalonia;
using Avalonia.Controls;
using FluentAvalonia.UI.Controls;

namespace NineKgTools.Desktop.Views.Dialogs;

internal static class DialogExtensions
{
    /// <summary>
    /// 在发起操作的窗口里显示对话框，没有给出时由框架选当前窗口。
    /// FluentAvalonia 不会在宿主窗口关闭时自动结束等待，窗口关闭或页面离开时按取消处理。
    /// </summary>
    public static async Task<FAContentDialogResult> ShowInAsync(this FAContentDialog dialog, Visual? ownerVisual)
    {
        if (ownerVisual == null || TopLevel.GetTopLevel(ownerVisual) is not Window owner) return await dialog.ShowAsync();

        using var closed = new CancellationTokenSource();
        void Cancel(object? sender, EventArgs args)
        {
            if (closed.IsCancellationRequested) return;
            closed.Cancel();
            dialog.Hide();
        }

        owner.Closed += Cancel;
        ownerVisual.DetachedFromVisualTree += Cancel;
        try
        {
            return await dialog.ShowAsync(owner).WaitAsync(closed.Token);
        }
        catch (OperationCanceledException) when (closed.IsCancellationRequested)
        {
            return FAContentDialogResult.None;
        }
        finally
        {
            owner.Closed -= Cancel;
            ownerVisual.DetachedFromVisualTree -= Cancel;
        }
    }
}
