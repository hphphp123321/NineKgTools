using Avalonia;
using Avalonia.Controls;
using FluentAvalonia.UI.Controls;
using NineKgTools.Core.Services.Media;

namespace NineKgTools.Desktop.Views.Dialogs;

public partial class MediaConversionDialog : UserControl
{
    public MediaConversionDialog() => InitializeComponent();

    public static async Task<MediaConversionPreview?> ShowAsync(Visual? ownerVisual, MediaConversion conversion)
    {
        var view = new MediaConversionDialog();
        view.MediaTitle.Text = conversion.Title;
        view.CurrentCategory.Text = $"当前分类　{conversion.From}";
        view.Target.ItemsSource = conversion.Targets;
        var dialog = new FAContentDialog
        {
            Title = "转换媒体类型",
            Content = view,
            PrimaryButtonText = "确认转换",
            CloseButtonText = "取消",
            IsPrimaryButtonEnabled = false
        };

        MediaConversionPreview? preview = null;
        bool CanConfirm() => preview is { NeedsAuthor: false } &&
            (preview.Losses.IsEmpty || view.Acknowledge.IsChecked == true);

        void Refresh(MediaConversionPreview? selected)
        {
            preview = selected;
            view.Acknowledge.IsChecked = false;
            view.Acknowledge.IsVisible = selected is { NeedsAuthor: false, Losses.IsEmpty: false };
            view.Warning.IsVisible = selected is { Losses.IsEmpty: false };
            view.NoLoss.IsVisible = selected is { NeedsAuthor: false, Losses.IsEmpty: true };
            view.Kept.IsVisible = selected is { RetainedRoles.IsEmpty: false };
            view.Losses.Text = selected == null ? null : string.Join(Environment.NewLine, selected.Losses);
            view.Kept.Text = selected == null ? null : "保留的创作者职责\n" + string.Join("，", selected.RetainedRoles);
            dialog.IsPrimaryButtonEnabled = CanConfirm();
        }

        view.Target.SelectionChanged += (_, _) =>
        {
            var next = view.Target.SelectedItem is ConversionCategory target ? conversion.Preview(target.Id) : null;
            view.Author.SelectedIndex = -1;
            view.Author.ItemsSource = next?.AuthorChoices;
            view.AuthorPanel.IsVisible = next is { AuthorChoices.Length: > 0 };
            Refresh(next);
        };
        view.Author.SelectionChanged += (_, _) =>
        {
            if (view.Target.SelectedItem is ConversionCategory target)
                Refresh(conversion.Preview(target.Id, (view.Author.SelectedItem as ConversionAuthor)?.Id));
        };
        view.Acknowledge.IsCheckedChanged += (_, _) => dialog.IsPrimaryButtonEnabled = CanConfirm();

        if (ownerVisual == null || TopLevel.GetTopLevel(ownerVisual) is not Window owner) return null;

        // FluentAvalonia 不会在宿主窗口关闭时自动完成 ShowAsync。视图离开时显式取消等待。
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
            var result = await dialog.ShowAsync(owner).WaitAsync(closed.Token);
            return result == FAContentDialogResult.Primary && CanConfirm() ? preview : null;
        }
        catch (OperationCanceledException) when (closed.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            owner.Closed -= Cancel;
            ownerVisual.DetachedFromVisualTree -= Cancel;
        }
    }
}
