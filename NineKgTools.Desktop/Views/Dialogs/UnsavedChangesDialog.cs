using Avalonia;

namespace NineKgTools.Desktop.Views.Dialogs;

/// <summary>离开后会丢掉没保存的修改时先问一句。</summary>
public static class UnsavedChangesDialog
{
    /// <param name="titles">改过还没保存的作品。</param>
    /// <returns>是否放弃修改，仍然离开。</returns>
    public static Task<bool> ConfirmAsync(Visual? owner, IReadOnlyList<string> titles) =>
        NineKgConfirmDialog.ShowAsync(owner, "还有没保存的修改",
            $"{string.Join("、", titles.Select(title => $"“{title}”"))}改过之后还没有保存，离开后不会保留。",
            DialogIntent.Destructive, confirmText: "不保存，离开", cancelText: "继续编辑", defaultToCancel: true);
}
