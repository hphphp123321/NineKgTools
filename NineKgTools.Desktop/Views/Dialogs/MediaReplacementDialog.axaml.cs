using Avalonia;
using Avalonia.Controls;
using FluentAvalonia.UI.Controls;
using NineKgTools.Core.Services.Media;
using Serilog;

namespace NineKgTools.Desktop.Views.Dialogs;

/// <summary>确认“换成另一部作品”。</summary>
public partial class MediaReplacementDialog : UserControl
{
    public MediaReplacementDialog() => InitializeComponent();

    /// <param name="confirm">实际替换的一步。没有成功时对话框留在原处，改了标题可以再试。</param>
    /// <returns>是否已经替换。</returns>
    public static async Task<bool> ShowAsync(Visual? owner, MediaReplacement replacement, Func<MediaReplacement, Task> confirm)
    {
        var view = new MediaReplacementDialog();
        var edited = replacement.Changes.Where(c => c.IsEdited).ToArray();
        var others = replacement.Changes.Where(c => !c.IsEdited).ToArray();
        view.Heading.Text = $"把“{replacement.CurrentTitle}”换成“{replacement.Work.Title}”，标题、简介、封面、链接、标签和创作者等资料全部换掉。";
        view.WorkTitle.Text = replacement.Work.Title;
        view.WorkSource.Text = replacement.Match?.Describe();
        view.WorkSource.IsVisible = replacement.Match != null;
        view.WorkSummary.Text = replacement.Work.Summary;
        view.WorkSummary.IsVisible = !string.IsNullOrWhiteSpace(replacement.Work.Summary);
        view.NewTitle.Text = replacement.Title;
        view.EditedPart.IsVisible = edited.Length > 0;
        view.EditedHeading.Text = $"你手工改过的 {edited.Length} 项会被覆盖，换了之后不能恢复";
        view.Edited.ItemsSource = edited;
        view.UnknownPart.IsVisible = !replacement.KnowsEdits && replacement.Changes.Count > 0;
        view.OthersPart.IsVisible = others.Length > 0;
        view.OthersPart.Header = $"{(edited.Length > 0 ? "其他" : "")}会换掉的资料，共 {others.Length} 项";
        view.OthersPart.IsExpanded = !replacement.KnowsEdits;
        view.Others.ItemsSource = others;

        var dialog = new FAContentDialog
        {
            Title = "换成另一部作品",
            Content = view,
            PrimaryButtonText = "换成这部作品",
            CloseButtonText = "取消",
            // 会覆盖已有资料，回车不能直接确认。
            DefaultButton = FAContentDialogButton.None
        };
        view.NewTitle.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(view.NewTitle.Text);

        var replaced = false;
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            view.IsEnabled = false;
            view.FailurePart.IsVisible = false;
            try
            {
                replacement.Title = view.NewTitle.Text!.Trim();
                await confirm(replacement);
                replaced = true;
            }
            catch (Exception ex)
            {
                if (ex is not MediaConflictException) Log.Error(ex, "替换作品失败，媒体编号 {Id}", replacement.MediaId);
                view.Failure.Text = ex is MediaConflictException ? ex.Message : "没有替换成功，原来的资料没有变。请稍后重试。";
                view.FailurePart.IsVisible = true;
                args.Cancel = true;
            }
            finally
            {
                view.IsEnabled = true;
                deferral.Complete();
            }
        };

        await dialog.ShowInAsync(owner);
        return replaced;
    }
}
