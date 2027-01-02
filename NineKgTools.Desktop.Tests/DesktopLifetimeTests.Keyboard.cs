using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using Image = NineKgTools.Core.Models.Media.Image;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Files;
using NineKgTools.Desktop.Services;
using NineKgTools.Desktop.ViewModels;
using NineKgTools.Desktop.ViewModels.Dialogs;
using NineKgTools.Desktop.ViewModels.Pages;
using NineKgTools.Desktop.Views;
using NineKgTools.Desktop.Views.Dialogs;
using Xunit;

namespace NineKgTools.Desktop.Tests;

// 对话框打开时和独立窗口里的按键。
public partial class DesktopLifetimeTests
{
    private static async Task InMainWindowAsync(ServiceProvider root, Func<Window, NavigationService, Task> exercise)
    {
        var services = typeof(Program).GetProperty(nameof(Program.Services))!;
        var before = services.GetValue(null);
        services.SetValue(null, root);
        try
        {
            var window = new MainWindow { DataContext = root.GetRequiredService<MainWindowViewModel>(), Width = 1280, Height = 860 };
            await WithActiveWindowAsync(window, () => exercise(window, root.GetRequiredService<NavigationService>()));
        }
        finally { services.SetValue(null, before); }
    }

    /// <summary>把焦点放到对话框里的一个控件上。对话框刚打开时会自己安排焦点，可能把它抢走，稳定一会儿才算放好。</summary>
    private static async Task FocusAsync(Control control, CancellationToken ct)
    {
        var steady = 0;
        await WaitUntilAsync(() =>
        {
            if (control.IsFocused) return ++steady > 40;
            steady = 0;
            control.Focus();
            return false;
        }, ct);
    }

    [Fact]
    public Task KeysPressedInADialog_DoNotReachThePageBehindIt() =>
        RunDesktopAsync((root, _, ct) => InMainWindowAsync(root, async (window, navigation) =>
        {
            await navigation.NavigateAsRootAsync(typeof(FavoritesViewModel));
            await navigation.NavigateToAsync<MediaDetailViewModel>(p => { p.Mode = MediaDetailMode.EmbeddedPage; p.RequestOpenDetail(1); });
            var page = Assert.IsType<MediaDetailViewModel>(navigation.CurrentPage);
            await WaitUntilAsync(() => page.MediaTitle.Length > 0 && !page.IsLoading, ct);
            page.EnterEditCommand.Execute(null);
            var edit = page.EditTagsCommand.ExecuteAsync(null);
            var (dialog, _) = await WaitForAsync<TagSelectorDialog>(window, edit, ct);
            ToggleButton[] chips = [];
            await WaitUntilAsync(() => (chips = [.. dialog.GetVisualDescendants().OfType<ToggleButton>().Where(b => b is { IsEffectivelyVisible: true, Focusable: true })]).Length > 0, ct);
            await FocusAsync(chips[0], ct); // 点过一个标签之后，焦点就在它上面
            Press(window, PhysicalKey.Backspace);
            window.KeyPressQwerty(PhysicalKey.Digit1, RawInputModifiers.Control);
            await Task.Delay(100, ct);
            Assert.False(edit.IsCompleted);
            Assert.Same(page, navigation.CurrentPage);

            dialog.Hide();
            await edit.WaitAsync(ct);
            await WaitUntilAsync(() => !window.HasOpenDialog(), ct);
            page.CancelEditCommand.Execute(null);
            window.FocusManager!.Focus(null);
            Press(window, PhysicalKey.Backspace); // 对话框关掉之后照常返回上一页
            await WaitUntilAsync(() => navigation.CurrentPage is FavoritesViewModel, ct);
        }));

    [Fact]
    public Task RefusedImport_LeavesTheCaretInTheTitle() =>
        RunMatchingAsync((root, folder, ct) => InMainWindowAsync(root, async (window, navigation) =>
        {
            await root.GetRequiredService<ScopedOperation<FilesService>>().RunAsync(async s => await s.SavePendingAsync(await IdentifyAsync(root, folder, "月下旅馆")));
            await navigation.NavigateAsRootAsync(typeof(HomeViewModel));
            await navigation.NavigateToAsync<PendingMediaViewModel>();
            var page = Assert.IsType<PendingMediaViewModel>(navigation.CurrentPage);
            await WaitUntilAsync(() => page.PendingDatabaseCount == 1 && page.Owner != null, ct);
            page.SelectedTabIndex = 1;
            var action = page.ReviewCommand.ExecuteAsync(page.PendingDatabaseItems[0]);
            var (dialog, view) = await WaitForAsync<PendingMediaPreviewDialog>(window, action, ct);
            var review = Assert.IsType<DraftReviewViewModel>(view.DataContext);
            await WaitUntilAsync(() => review.IsIdle, ct);
            await FocusAsync(view.ImportTitle, ct);
            view.ImportTitle.Text = "写错一个字的标题";
            view.ImportTitle.CaretIndex = view.ImportTitle.Text.Length;
            Directory.Move(Path.Combine(folder, "月下旅馆"), Path.Combine(folder, "断开")); // 网络盘正好断开
            PressEnter(window);
            await WaitUntilAsync(() => review.HasError && review.IsIdle, ct);
            await WaitUntilAsync(() => view.ImportTitle.IsFocused, ct);
            Press(window, PhysicalKey.Backspace); // 接着改标题，不用再点一下输入框
            Assert.Equal("写错一个字的标", review.Title);
            Assert.False(action.IsCompleted);
            Assert.Same(page, navigation.CurrentPage);
            dialog.Hide();
            await action.WaitAsync(ct);
        }));

    [Fact]
    public Task ArrowKeysInTheDetailWindow_TurnPicturesOnlyWhenNothingElseUsesThem() =>
        RunDesktopAsync(async (root, _, ct) =>
        {
            FluentAvalonia.Core.FAUISettings.SetAnimationsEnabledAtAppLevel(false);
            await using (var db = await root.GetRequiredService<IDbContextFactory<MediaDbContext>>().CreateDbContextAsync(ct))
            {
                (await db.Medias.Include(m => m.Pictures).SingleAsync(m => m.Id == 1, ct)).Pictures.AddRange([new Image([1], "one.png"), new Image([2], "two.png")]);
                await db.SaveChangesAsync(ct);
            }
            var manager = root.GetRequiredService<WindowManager>();
            var window = manager.OpenMediaDetail(1);
            try
            {
                var page = Assert.IsType<MediaDetailViewModel>(window.DataContext);
                await WaitUntilAsync(() => page.Pictures.Count > 1 && !page.IsLoading, ct);
                window.FocusManager!.Focus(null);
                Press(window, PhysicalKey.ArrowRight);
                Assert.Equal(1, page.SelectedPictureIndex);
                Press(window, PhysicalKey.ArrowLeft);
                Assert.Equal(0, page.SelectedPictureIndex);

                page.EnterEditCommand.Execute(null);
                TextBox? title = null;
                await WaitUntilAsync(() => (title = window.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(t => t.IsEffectivelyVisible && t.Text == page.MediaTitle)) != null, ct);
                Assert.True(title!.Focus());
                title.CaretIndex = title.Text!.Length;
                Press(window, PhysicalKey.ArrowLeft);
                Assert.Equal((title.Text.Length - 1, 0), (title.CaretIndex, page.SelectedPictureIndex));
                title.CaretIndex = title.Text.Length;
                Press(window, PhysicalKey.ArrowRight); // 已经在末尾，也不翻图
                Assert.Equal(0, page.SelectedPictureIndex);
            }
            finally { manager.CloseAll(); }
        });
}
