using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;

namespace NineKgTools.Desktop.Views.Dialogs;

internal static class DialogExtensions
{
    /// <summary>窗口里是否开着对话框。对话框没有处理的按键会继续传到窗口，这时窗口自己的快捷键不能起作用，否则动的是背后的页面。</summary>
    public static bool HasOpenDialog(this Window window) =>
        OverlayLayer.GetOverlayLayer(window)?.GetVisualDescendants().OfType<FAContentDialog>().Any() == true;

    /// <summary>
    /// 在发起操作的窗口里显示对话框，没有给出时用当前窗口。
    /// FluentAvalonia 不会在宿主窗口关闭时自动结束等待，窗口关闭或页面离开时按取消处理。
    /// </summary>
    public static async Task<FAContentDialogResult> ShowInAsync(this FAContentDialog dialog, Visual? ownerVisual)
    {
        dialog.Opened += (_, _) =>
        {
            if (!dialog.IsKeyboardFocusWithin) FocusInside(dialog);
        };
        var owner = ownerVisual != null ? TopLevel.GetTopLevel(ownerVisual) as Window
            : (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Windows.FirstOrDefault(w => w.IsActive);
        if (owner == null) return await dialog.ShowAsync();

        using var closed = new CancellationTokenSource();
        void Cancel(object? sender, EventArgs args)
        {
            if (closed.IsCancellationRequested) return;
            closed.Cancel();
            dialog.Hide();
        }

        // 有焦点的按钮被禁用之后，焦点会离开对话框，按键也就到不了它。收到按键时把焦点接回来，Esc 照常关闭。
        void KeepFocus(object? sender, KeyEventArgs args)
        {
            if (owner.FocusManager?.GetFocusedElement() is InputElement { IsEffectivelyEnabled: true } focused &&
                focused.FindAncestorOfType<OverlayLayer>() != null) return;
            args.Handled = true;
            FocusInside(dialog);
            if (args.Key == Key.Escape) dialog.Hide();
        }

        owner.Closed += Cancel;
        owner.AddHandler(InputElement.KeyDownEvent, KeepFocus, RoutingStrategies.Tunnel);
        if (ownerVisual != null) ownerVisual.DetachedFromVisualTree += Cancel;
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
            owner.RemoveHandler(InputElement.KeyDownEvent, KeepFocus);
            if (ownerVisual != null) ownerVisual.DetachedFromVisualTree -= Cancel;
        }
    }

    private static void FocusInside(FAContentDialog dialog) => dialog.GetVisualDescendants().OfType<InputElement>()
        .FirstOrDefault(e => e is { Focusable: true, IsEffectivelyEnabled: true, IsEffectivelyVisible: true } && KeyboardNavigation.GetIsTabStop(e))
        ?.Focus();
}
