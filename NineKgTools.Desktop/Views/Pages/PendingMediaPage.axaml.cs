using Avalonia;
using Avalonia.Controls;
using NineKgTools.Desktop.ViewModels.Pages;

namespace NineKgTools.Desktop.Views.Pages;

public partial class PendingMediaPage : UserControl
{
    public PendingMediaPage() => InitializeComponent();

    // 行上命令的参数是那一行，对话框要显示在哪个窗口另外告诉页面模型。
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (DataContext is PendingMediaViewModel page) page.Owner = this;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (DataContext is PendingMediaViewModel page && page.Owner == this) page.Owner = null;
    }
}
