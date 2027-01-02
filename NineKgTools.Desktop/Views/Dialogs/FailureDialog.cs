using NineKgTools.Core.Services.Media;

namespace NineKgTools.Desktop.Views.Dialogs;

/// <summary>在对话框里填写的内容没有写成时说明原因。这些操作完成后没有别的提示，不说明就像是成功了。</summary>
public static class FailureDialog
{
    public static Task ShowAsync(string title, Exception ex) => NineKgConfirmDialog.ShowAsync(null, title,
        ex is MediaConflictException ? ex.Message : "操作没有成功，请稍后重试。", confirmText: "知道了", cancelText: "");
}
