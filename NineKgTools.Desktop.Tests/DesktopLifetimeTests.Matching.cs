using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Websites;
using NineKgTools.Desktop.Services;
using NineKgTools.Desktop.ViewModels.Components;
using NineKgTools.Desktop.ViewModels.Dialogs;
using NineKgTools.Desktop.ViewModels.Pages;
using NineKgTools.Desktop.Views.Components;
using NineKgTools.Desktop.Views.Dialogs;
using NineKgTools.Desktop.Views.Pages;
using NineKgTools.Web.Tests;
using Xunit;

namespace NineKgTools.Desktop.Tests;

// 核对识别结果、换成另一部作品、对照同名作品。
public partial class DesktopLifetimeTests
{
    private Task RunMatchingAsync(Func<ServiceProvider, string, CancellationToken, Task> exercise) =>
        RunDesktopAsync(async (root, folder, ct) =>
        {
            root.GetRequiredService<Config>().Website.Priority.Unknown = ["Example"];
            var factory = root.GetRequiredService<IDbContextFactory<MediaDbContext>>();
            await using (var db = await factory.CreateDbContextAsync(ct))
            {
                await db.PendingIdentifications.ExecuteDeleteAsync(ct);
                await db.MediaSources.Where(s => !s.InDatabase).ExecuteDeleteAsync(ct);
            }
            await exercise(root, folder, ct);
        }, services =>
        {
            services.RemoveAll<IWebsite>();
            services.AddSingleton<IWebsite>(new ExampleSite
            {
                Works = { ["EX-1"] = "月下旅馆", ["EX-2"] = "月下旅馆 II", ["EX-3"] = "月下旅馆 特别篇" },
                Unlisted = { "EX-1" }
            });
        });

    private static async Task<MediaDraft> IdentifyAsync(ServiceProvider root, params string[] folder)
    {
        var path = Directory.CreateDirectory(Path.Combine(folder)).FullName;
        await File.WriteAllTextAsync(Path.Combine(path, "正文.txt"), "test");
        var found = await root.GetRequiredService<ScopedOperation<FilesService>>().RunAsync(s => s.IdentifyAsync(path));
        return Assert.IsType<IdentificationOutcome.Matched>(found).Draft;
    }

    private static async Task<(PendingMediaViewModel Page, Window Window)> OpenPendingAsync(ServiceProvider root)
    {
        FluentAvalonia.Core.FAUISettings.SetAnimationsEnabledAtAppLevel(false);
        var page = root.GetRequiredService<PendingMediaViewModel>();
        await page.OnEnterAsync();
        page.SelectedTabIndex = 1;
        var window = new Window { Content = new PendingMediaPage { DataContext = page }, Width = 1140, Height = 840 };
        window.Show();
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        return (page, window);
    }

    private static string[] TextsIn(Visual root) => root.GetVisualDescendants().OfType<TextBlock>()
        .Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text)).Select(t => t.Text!).ToArray();

    /// <summary>等一个指定内容的对话框打开。前一个对话框可能还在关闭。</summary>
    private static async Task<(FAContentDialog Dialog, T Content)> WaitForAsync<T>(Window window, Task action, CancellationToken ct) where T : Control
    {
        for (var i = 0; i < 500; i++)
        {
            if (action.IsCompleted) await action;
            Assert.False(action.IsCompleted, "没有等用户确认就结束了。");
            if (window.GetVisualDescendants().OfType<FAContentDialog>().LastOrDefault(d => d.Content is T && d.IsHitTestVisible) is { } dialog)
                return (dialog, (T)dialog.Content!);
            await Task.Delay(10, ct);
        }
        throw new TimeoutException($"没有显示 {typeof(T).Name}。");
    }

    private static async Task WaitUntilAsync(Func<bool> done, CancellationToken ct)
    {
        for (var i = 0; i < 500 && !done(); i++) await Task.Delay(10, ct);
        Assert.True(done());
    }

    private static void Press(Window window, PhysicalKey key)
    {
        window.KeyPressQwerty(key, RawInputModifiers.None);
        window.KeyReleaseQwerty(key, RawInputModifiers.None);
    }

    private static void PressEnter(Window window) => Press(window, PhysicalKey.Enter);

    private static void PressPrimary(FAContentDialog dialog) =>
        dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "PrimaryButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    [Fact]
    public Task Review_ExplainsTheMatchAndImportsTheCandidateTheUserPicks() =>
        RunMatchingAsync(async (root, folder, ct) =>
        {
            var files = root.GetRequiredService<ScopedOperation<FilesService>>();
            await files.RunAsync(async s => await s.SavePendingAsync(await IdentifyAsync(root, folder, "月下旅馆")));
            var (page, window) = await OpenPendingAsync(root);
            try
            {
                Assert.Contains("识别为 月下旅馆 II", TextsIn(window));
                Assert.Contains("Example · 匹配度 90% · 名称不完全一致", TextsIn(window));

                // 每行只有一个主要动作，其余收在菜单里，并且都指向这一行。
                var more = window.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible && b.Content as string == "更多");
                var menu = Assert.IsType<MenuFlyout>(more.Flyout);
                menu.ShowAt(more);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                var items = menu.Items.OfType<MenuItem>().Where(m => m.IsVisible).ToArray();
                Assert.Equal(["直接入库", "重新匹配", "按识别选项识别", "丢弃识别结果"], items.Select(m => m.Header));
                Assert.All(items, m => Assert.True(m.Command?.CanExecute(m.CommandParameter) == true && m.CommandParameter == page.PendingDatabaseItems[0]));
                menu.Hide();

                var action = page.ReviewCommand.ExecuteAsync(page.PendingDatabaseItems[0]);
                var (dialog, view) = await WaitForAsync<PendingMediaPreviewDialog>(window, action, ct);
                var review = Assert.IsType<DraftReviewViewModel>(view.DataContext);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                Assert.Contains("Example · 匹配度 90% · 名称不完全一致，请核对", TextsIn(dialog));
                Assert.Equal(["月下旅馆 II", "月下旅馆 特别篇"], review.Search.Works.Select(w => w.Title));
                Assert.Equal([true, false], review.Search.Works.Select(w => w.IsCurrent));

                // 在查找框里按回车只查找，不能当成按了“入库”，哪怕框里是空的。
                var query = dialog.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "Query");
                Assert.True(query.Focus());
                query.Text = "";
                PressEnter(window);
                await Task.Delay(50, ct);
                Assert.False(action.IsCompleted);
                Assert.Equal(2, review.Search.Works.Count);
                query.Text = "特别篇";
                PressEnter(window);
                await WaitUntilAsync(() => review.Search.Works.Count == 1 && !review.Search.IsSearching, ct);
                Assert.False(action.IsCompleted);

                review.Search.ChooseCommand.Execute(review.Search.Works[0]);
                await WaitUntilAsync(() => review.MatchText.Contains("EX-3") && review.IsIdle, ct);
                Assert.Equal("月下旅馆 特别篇", review.Title);
                Assert.Contains(TextsIn(dialog), t => t == "月下旅馆 特别篇的简介");
                Assert.True(view.ImportTitle.Focus());
                PressEnter(window);
                await action.WaitAsync(TimeSpan.FromSeconds(10), ct);
                Assert.Equal(0, page.PendingDatabaseCount);
                await using var db = await root.GetRequiredService<IDbContextFactory<MediaDbContext>>().CreateDbContextAsync(ct);
                Assert.True(await db.Medias.AnyAsync(m => m.Title == "月下旅馆 特别篇", ct));
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task SameTitle_OpensTheComparisonAndCannotBeForcedWithEnter() =>
        RunMatchingAsync(async (root, folder, ct) =>
        {
            var files = root.GetRequiredService<ScopedOperation<FilesService>>();
            var original = await IdentifyAsync(root, folder, "NAS", "月下旅馆");
            await files.RunAsync(s => s.CommitAsync(original));
            await files.RunAsync(async s => await s.SavePendingAsync(await IdentifyAsync(root, folder, "月下旅馆")));
            var (page, window) = await OpenPendingAsync(root);
            try
            {
                Assert.Contains("库里已有同名作品，请核对", TextsIn(window));
                var action = page.ImportCommand.ExecuteAsync(page.PendingDatabaseItems[0]);
                var (dialog, view) = await WaitForAsync<PendingMediaPreviewDialog>(window, action, ct);
                var review = Assert.IsType<DraftReviewViewModel>(view.DataContext);
                await WaitUntilAsync(() => review.ConflictChecked, ct);
                Assert.Contains("它的文件还在原位置", review.ConflictText);
                Assert.Equal((original.Source.FullPath, Path.Combine(folder, "月下旅馆")), (review.OriginalPath, review.NewPath));
                Assert.Equal(("稍后处理", false), (dialog.CloseButtonText, dialog.IsPrimaryButtonEnabled));
                // 有焦点的“入库”刚被禁用，按 Esc 仍然能关掉。
                Press(window, PhysicalKey.Escape);
                await action.WaitAsync(TimeSpan.FromSeconds(10), ct);
                Assert.Equal(1, page.PendingDatabaseCount);

                action = page.ReviewCommand.ExecuteAsync(page.PendingDatabaseItems[0]);
                (dialog, view) = await WaitForAsync<PendingMediaPreviewDialog>(window, action, ct);
                review = Assert.IsType<DraftReviewViewModel>(view.DataContext);
                await WaitUntilAsync(() => review.ConflictChecked, ct);
                Assert.True(view.ImportTitle.Focus());
                PressEnter(window); // 主按钮禁用时，框架仍然会把回车当成点击
                await Task.Delay(50, ct);
                Assert.False(action.IsCompleted);

                Directory.Move(original.Source.FullPath, Path.Combine(folder, "断开"));
                await review.RecheckCommand.ExecuteAsync(null);
                Assert.Contains("原位置暂不可访问，已保留原关联和候选", review.ConflictText);
                Assert.False(dialog.IsPrimaryButtonEnabled);
                review.Title = "月下旅馆 II（另一份）";
                Assert.Equal(("取消", true), (dialog.CloseButtonText, dialog.IsPrimaryButtonEnabled));
                dialog.Hide();
                await action.WaitAsync(TimeSpan.FromSeconds(10), ct);
                Assert.Equal(1, page.PendingDatabaseCount);
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task DetailWindow_ReplacesAWronglyIdentifiedWork() =>
        RunMatchingAsync(async (root, folder, ct) =>
        {
            var media = root.GetRequiredService<ScopedOperation<MediaService>>();
            var id = await root.GetRequiredService<ScopedOperation<FilesService>>()
                .RunAsync(async s => await s.CommitAsync(await IdentifyAsync(root, folder, "月下旅馆")));
            var edit = (await media.LoadEditAsync(id))!;
            edit.Draft.Summary = "月下旅馆的简介 <我的笔记>"; // 去掉尖括号里的字就和新作品的一样
            await media.SaveEditAsync(edit);
            FluentAvalonia.Core.FAUISettings.SetAnimationsEnabledAtAppLevel(false);
            var manager = root.GetRequiredService<WindowManager>();
            try
            {
                var window = manager.OpenMediaDetail(id);
                var page = Assert.IsType<MediaDetailViewModel>(window.DataContext);
                await WaitUntilAsync(() => page.MediaTitle == "月下旅馆 II" && !page.IsLoading, ct);

                // 编辑中不能替换，完成后会重新读取，没保存的内容会丢。
                page.EnterEditCommand.Execute(null);
                await page.ReplaceWorkCommand.ExecuteAsync(window.Content);
                await page.CancelEditCommand.ExecuteAsync(null);

                var action = page.ReplaceWorkCommand.ExecuteAsync(window.Content);
                await WaitForAsync<WorkSearchPanel>(window, action, ct);
                Press(window, PhysicalKey.Escape);
                await action.WaitAsync(TimeSpan.FromSeconds(10), ct);
                Assert.Equal("月下旅馆 II", page.MediaTitle);

                action = page.ReplaceWorkCommand.ExecuteAsync(window.Content);
                var (picker, panel) = await WaitForAsync<WorkSearchPanel>(window, action, ct);
                var search = Assert.IsType<WorkSearchViewModel>(panel.DataContext);
                Assert.Equal("月下旅馆", search.Text);
                await WaitUntilAsync(() => search.Works.Count == 2, ct);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                // 打开后不用先点输入框，直接打字就换掉原来的名称，回车查找。
                Assert.True(panel.FindControl<TextBox>("Query")!.IsFocused);
                window.KeyTextInput("https://example.invalid/work/EX-1");
                PressEnter(window);
                await WaitUntilAsync(() => search.Works.Count == 1 && !search.IsSearching, ct);
                search.ChooseCommand.Execute(Assert.Single(search.Works));

                var (dialog, view) = await WaitForAsync<MediaReplacementDialog>(window, action, ct);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                Assert.True(dialog.IsKeyboardFocusWithin);
                Assert.Contains("你手工改过的 1 项会被覆盖，换了之后不能恢复", TextsIn(view));
                Assert.Contains("月下旅馆的简介 <我的笔记>", TextsIn(view));
                Assert.Contains("→ 月下旅馆的简介", TextsIn(view));

                // 标题已被别的作品占用时留在对话框里，改了就能继续。
                view.NewTitle.Text = (await media.LoadEditAsync(1))!.Draft.Title;
                PressPrimary(dialog);
                await WaitUntilAsync(() => view.FailurePart.IsVisible, ct);
                Assert.Contains("已被其他媒体使用", view.Failure.Text);
                view.NewTitle.Text = "月下旅馆";
                PressPrimary(dialog);
                await action.WaitAsync(TimeSpan.FromSeconds(10), ct);
                await WaitUntilAsync(() => page.MediaTitle == "月下旅馆", ct);
                Assert.Equal("月下旅馆的简介", (await media.LoadEditAsync(id))!.Draft.Summary);
            }
            finally { manager.CloseAll(); }
        });
}
