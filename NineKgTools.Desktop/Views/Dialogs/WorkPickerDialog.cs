using Avalonia;
using FluentAvalonia.UI.Controls;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Desktop.ViewModels.Components;
using NineKgTools.Desktop.Views.Components;

namespace NineKgTools.Desktop.Views.Dialogs;

/// <summary>让用户自己指出是哪一部作品。打开时先按文件名查找一次。</summary>
public static class WorkPickerDialog
{
    /// <returns>用户选中的作品，取消时为 null。</returns>
    public static async Task<WorkCandidate?> ShowAsync(Visual? owner, WorkSearchViewModel search)
    {
        WorkCandidate? picked = null;
        var panel = new WorkSearchPanel { DataContext = search, MinWidth = 460, MaxWidth = 620 };
        var dialog = new FAContentDialog
        {
            Title = "查找作品",
            Content = panel,
            CloseButtonText = "取消",
            DefaultButton = FAContentDialogButton.None
        };
        dialog.Opened += (_, _) => panel.FocusQuery();

        void Choose(WorkCandidate work)
        {
            picked = work;
            dialog.Hide();
        }

        search.Chosen += Choose;
        try
        {
            if (search.SearchCommand.CanExecute(null)) search.SearchCommand.Execute(null);
            await dialog.ShowInAsync(owner);
            return picked;
        }
        finally
        {
            search.Chosen -= Choose;
        }
    }
}
