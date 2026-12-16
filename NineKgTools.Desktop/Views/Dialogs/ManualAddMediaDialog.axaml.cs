using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Media;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using FluentAvalonia.UI.Controls;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Files;
using NineKgTools.Desktop.Services;
using NineKgTools.Desktop.ViewModels.Dialogs;
using Serilog;

namespace NineKgTools.Desktop.Views.Dialogs;

public partial class ManualAddMediaDialog : UserControl
{
    public ManualAddMediaDialog() => InitializeComponent();

    /// <summary>
    /// ShowAsync 成功创建后的返回值。
    /// </summary>
    /// <param name="MediaId">新建媒体的数据库 Id。</param>
    /// <param name="FullyFilled">用户在对话框内填了至少一个选填字段——调用方可据此决定
    /// 是否在打开详情时附加"立即编辑"信号（FullyFilled=true 时通常直接进只读详情）。</param>
    public sealed record Result(int MediaId, bool FullyFilled);

    /// <summary>
    /// 弹出"手动添加媒体"对话框。用户确认 + 入库成功 → 返回 Result；取消或失败 → null。
    ///
    /// 入库失败时不关闭对话框，把错误显示在 InfoBar 上让用户改后重试。
    /// </summary>
    public static async Task<Result?> ShowAsync(ManualAddTarget target, ScopedOperation<FilesService> filesService,
        Visual? ownerVisual = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        var source = target.Source;
        ArgumentNullException.ThrowIfNull(filesService);

        var ctx = new ManualAddMediaDialogContext(source);
        var view = new ManualAddMediaDialog { DataContext = ctx };

        view.PendingHint.IsVisible = target.ReplacesPending;
        var dialog = new FAContentDialog
        {
            Title = BuildTitleVisual(source),
            Content = view,
            PrimaryButtonText = ctx.ConfirmButtonText,
            CloseButtonText = "取消",
            DefaultButton = FAContentDialogButton.Primary,
            IsPrimaryButtonEnabled = ctx.CanSubmit,
        };

        // 把 context 的派生属性同步到 dialog UI（按钮可用 / 主按钮文字）
        ctx.PropertyChanged += (_, e) =>
        {
            switch (e.PropertyName)
            {
                case nameof(ctx.CanSubmit):
                    dialog.IsPrimaryButtonEnabled = ctx.CanSubmit;
                    break;
                case nameof(ctx.ConfirmButtonText):
                    dialog.PrimaryButtonText = ctx.ConfirmButtonText;
                    break;
            }
        };

        Result? result = null;

        // 拦截主按钮点击：异步入库——成功才让 dialog 关闭，失败时取消关闭并把错误显示在 InfoBar 上
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            if (!ctx.CanSubmit)
            {
                args.Cancel = true;
                return;
            }

            var deferral = args.GetDeferral();
            try
            {
                var draft = target.CreateDraft(ctx.TitleValue, ctx.SelectedTopCategory!.Value,
                    ctx.SelectedSubCategory, ctx.Summary, ctx.Rating);
                var id = await filesService.RunAsync(service => service.CommitAsync(draft));
                Log.Information("桌面端手动创建媒体: Id={Id}, Title={Title}", id, draft.Preview.Title);
                result = new Result(id, ctx.HasOptionalContent);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "桌面端手动创建媒体失败: Path={Path}", source.FullPath);
                ctx.ErrorMessage = ex is MediaConflictException ? ex.Message : "创建失败，请稍后重试。";
                args.Cancel = true; // 保持 dialog 打开让用户看到错误
            }
            finally
            {
                deferral.Complete();
            }
        };

        if (ownerVisual != null && TopLevel.GetTopLevel(ownerVisual) is { } owner)
            await dialog.ShowAsync(owner);
        else
            await dialog.ShowAsync();
        return result;
    }

    private static Control BuildTitleVisual(MediaSource source)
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
                    Text = "✚",
                    FontSize = 22,
                    Foreground = iconBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                },
                new TextBlock
                {
                    Text = source.IsFolder ? "手动添加媒体（文件夹）" : "手动添加媒体（文件）",
                    VerticalAlignment = VerticalAlignment.Center,
                },
            }
        };
    }
}
