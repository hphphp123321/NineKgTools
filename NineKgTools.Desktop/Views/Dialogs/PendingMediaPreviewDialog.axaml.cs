using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using FluentAvalonia.UI.Controls;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Desktop.Services;
using NineKgTools.Desktop.ViewModels.Dialogs;

namespace NineKgTools.Desktop.Views.Dialogs;

public partial class PendingMediaPreviewDialog : UserControl
{
    public PendingMediaPreviewDialog() => InitializeComponent();

    /// <summary>
    /// 弹出"待入库识别结果"预览对话框。返回 true = 用户在预览界面点了"确认入库"；
    /// 否则（关闭 / 取消）返回 false——调用方仅做关闭，无需 RefreshAsync。
    /// </summary>
    public static async Task<bool> ShowAsync(MediaBase media, MediaSource? source,
        string? refreshNotice = null, string? suggestedTitle = null)
    {
        ArgumentNullException.ThrowIfNull(media);

        var ctx = new PendingMediaPreviewDialogContext(media, source);
        var view = new PendingMediaPreviewDialog { DataContext = ctx };
        var readOnly = media.Id > 0;
        view.ImportTitle.IsReadOnly = readOnly;
        view.RefreshHint.IsVisible = refreshNotice != null;
        view.RefreshHint.Text = refreshNotice;
        view.UseSuggestion.IsVisible = refreshNotice != null && !string.IsNullOrWhiteSpace(suggestedTitle);
        view.UseSuggestion.Click += (_, _) => view.ImportTitle.Text = suggestedTitle;

        var dialog = new FAContentDialog
        {
            Title = BuildTitleVisual(readOnly ? "已入库" : refreshNotice != null ? "更新媒体资料" : "预览待入库识别结果"),
            Content = view,
            PrimaryButtonText = readOnly ? "" : refreshNotice != null ? "确认更新" : "确认入库",
            CloseButtonText = "关闭",
            DefaultButton = readOnly ? FAContentDialogButton.Close : FAContentDialogButton.Primary,
            IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(media.Title),
        };
        view.ImportTitle.TextChanged += (_, _) =>
            dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(view.ImportTitle.Text);

        var result = await dialog.ShowAsync();
        if (readOnly || result != FAContentDialogResult.Primary || string.IsNullOrWhiteSpace(view.ImportTitle.Text))
            return false;
        if (media.Id == 0 && media.Title != view.ImportTitle.Text)
            media.Title = view.ImportTitle.Text.Trim();
        return true;
    }

    private static Control BuildTitleVisual(string title)
    {
        IBrush iconBrush = ResourceLookup.Brush("SystemFillColorAttentionBrush") ?? Brushes.Gray;

        return new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock
                {
                    Text = "👁",
                    FontSize = 22,
                    Foreground = iconBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                },
                new TextBlock
                {
                    Text = title,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            }
        };
    }
}
