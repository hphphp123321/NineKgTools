using Avalonia;
using Avalonia.Controls;
using FluentAvalonia.UI.Controls;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Services.Media;
using NineKgTools.Desktop.ViewModels.Dialogs;

namespace NineKgTools.Desktop.Views.Dialogs;

public enum ReviewAnswer
{
    /// <summary>没有入库，留到以后再处理。</summary>
    Closed,

    Imported,

    /// <summary>不是补空缺，而是把已入库的记录整个换成这部作品。</summary>
    Replace
}

/// <summary>核对识别结果：看清文件、站点和匹配依据，可以改选别的候选，再决定入库。</summary>
public partial class PendingMediaPreviewDialog : UserControl
{
    public PendingMediaPreviewDialog() => InitializeComponent();

    /// <summary>入库在对话框打开时进行，没有成功时留在原处说明原因。</summary>
    public static async Task<ReviewAnswer> ReviewAsync(Visual? owner, DraftReviewViewModel review, Func<MediaDraft, Task> commit)
    {
        var view = new PendingMediaPreviewDialog { DataContext = review };
        var dialog = new FAContentDialog
        {
            Title = review.IsRefresh ? "更新媒体资料" : "核对识别结果",
            Content = view,
            SecondaryButtonText = review.IsRefresh ? "换成这部作品" : "",
            DefaultButton = FAContentDialogButton.Primary
        };

        void Refresh()
        {
            dialog.PrimaryButtonText = review.Review.ImportText;
            dialog.IsPrimaryButtonEnabled = review.CanImport;
            dialog.IsSecondaryButtonEnabled = review.IsIdle;
            dialog.CloseButtonText = review.HasConflict ? "稍后处理" : "取消";
        }

        var imported = false;
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            var typing = view.ImportTitle.IsFocused; // 在标题里按的回车。入库期间输入框不能用，焦点会离开
            try
            {
                // 主按钮禁用时按回车仍然会走到这里，能不能入库由 ImportAsync 再核对一次。
                imported = await review.Review.ImportAsync(commit);
                args.Cancel = !imported;
            }
            finally
            {
                deferral.Complete();
            }
            if (!imported && typing) view.ImportTitle.Focus(); // 没有入库多半是要改标题，接着就能输入
        };

        Refresh();
        review.PropertyChanged += (_, _) => Refresh();
        _ = review.StartAsync();
        var result = await dialog.ShowInAsync(owner);
        return imported ? ReviewAnswer.Imported
            : result == FAContentDialogResult.Secondary ? ReviewAnswer.Replace : ReviewAnswer.Closed;
    }

    /// <summary>只展示已经入库的作品。</summary>
    public static Task ShowExistingAsync(Visual? owner, MediaBase media)
    {
        var view = new PendingMediaPreviewDialog();
        view.ReviewPart.IsVisible = false;
        view.ExistingPart.IsVisible = true;
        view.Details.DataContext = new PendingMediaPreviewDialogContext(media, media.Source);
        return new FAContentDialog
        {
            Title = "已入库",
            Content = view,
            CloseButtonText = "关闭",
            DefaultButton = FAContentDialogButton.Close
        }.ShowInAsync(owner);
    }
}
