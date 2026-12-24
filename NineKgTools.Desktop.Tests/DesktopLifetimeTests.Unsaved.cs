using Avalonia.Controls;
using Avalonia.VisualTree;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Media;
using NineKgTools.Desktop.Services;
using NineKgTools.Desktop.ViewModels.Pages;
using NineKgTools.Desktop.Views.Dialogs;
using NineKgTools.Web.Tests;
using Xunit;

namespace NineKgTools.Desktop.Tests;

// 有没保存的修改时，会丢掉它的操作先询问。
public partial class DesktopLifetimeTests
{
    [Fact]
    public Task ClosingADetailWindow_AsksOnlyWhenSomethingWasChanged() =>
        RunDesktopAsync(async (root, _, ct) =>
        {
            int[] samples; // 每种类型各取一部，直接关联的创作者和站点带来的首尾空白都不算修改
            await using (var db = await root.GetRequiredService<IDbContextFactory<MediaDbContext>>().CreateDbContextAsync(ct))
            {
                var all = await db.Medias.Include(m => m.Creators).ToListAsync(ct);
                samples = all.GroupBy(m => m.GetType()).Select(g => g.First().Id).ToArray();
                var guest = await db.Creators.FirstAsync(ct);
                foreach (var media in all.Where(m => samples.Contains(m.Id)))
                {
                    media.Summary = $"  {media.Summary}\n";
                    if (media.Creators.All(c => c.Id != guest.Id)) media.Creators.Add(guest);
                }
                await db.SaveChangesAsync(ct);
            }
            Assert.Equal(5, samples.Length);

            FluentAvalonia.Core.FAUISettings.SetAnimationsEnabledAtAppLevel(false);
            var manager = root.GetRequiredService<WindowManager>();
            try
            {
                foreach (var id in samples)
                {
                    var untouched = manager.OpenMediaDetail(id);
                    var vm = Assert.IsType<MediaDetailViewModel>(untouched.DataContext);
                    await WaitUntilAsync(() => vm.MediaTitle.Length > 0 && !vm.IsLoading, ct);
                    vm.EnterEditCommand.Execute(null);
                    Assert.Null(vm.UnsavedChanges);
                    untouched.Close();
                    Assert.False(untouched.IsVisible);
                }

                var window = manager.OpenMediaDetail(samples[0]);
                var page = Assert.IsType<MediaDetailViewModel>(window.DataContext);
                await WaitUntilAsync(() => page.MediaTitle.Length > 0 && !page.IsLoading, ct);
                var original = page.MediaTitle;
                page.EnterEditCommand.Execute(null);
                page.MediaTitle = "改过的标题";
                Assert.Equal("改过的标题", window.UnsavedChanges);

                foreach (var leave in new[] { false, true })
                {
                    window.Close();
                    window.Close(); // 询问期间又点了一次
                    Assert.True(window.IsVisible);
                    var asking = window.GetVisualDescendants().OfType<FluentAvalonia.UI.Controls.FAContentDialog>();
                    await WaitUntilAsync(() => asking.Any(d => d.IsHitTestVisible), ct);
                    var dialog = Assert.Single(asking, d => d.IsHitTestVisible);
                    Assert.Contains("“改过的标题”", Assert.IsType<NineKgTools.Desktop.ViewModels.Dialogs.NineKgConfirmDialogContext>(
                        Assert.IsType<NineKgConfirmDialog>(dialog.Content).DataContext).Message);
                    // 随手按回车不能丢掉修改。
                    if (leave) dialog.Hide(FluentAvalonia.UI.Controls.FAContentDialogResult.Primary);
                    else PressEnter(window);
                    await WaitUntilAsync(() => window.IsVisible != leave && !asking.Any(), ct);
                    if (leave) continue;
                    Assert.Equal(("改过的标题", true), (page.MediaTitle, page.IsEditMode));
                }
                Assert.Equal(original, (await root.GetRequiredService<ScopedOperation<MediaService>>().LoadEditAsync(samples[0]))!.Draft.Title);
            }
            finally { manager.CloseAll(); }
        });

    [Fact]
    public Task OpeningARelatedWorkInTheSameWindow_AsksBeforeTheDraftIsDropped() =>
        RunDesktopAsync(async (root, _, ct) =>
        {
            const int id = 1, other = 2;
            var media = root.GetRequiredService<ScopedOperation<MediaService>>();
            await media.RunAsync(s => s.UpdateRelatedMediasAsync(id, [other], []));
            var before = (await media.LoadEditAsync(id))!.Draft;
            var otherTitle = (await media.LoadEditAsync(other))!.Draft.Title;

            FluentAvalonia.Core.FAUISettings.SetAnimationsEnabledAtAppLevel(false);
            var manager = root.GetRequiredService<WindowManager>();
            try
            {
                var window = manager.OpenMediaDetail(id);
                var page = Assert.IsType<MediaDetailViewModel>(window.DataContext);
                await WaitUntilAsync(() => page.RelatedMedias.Count == 1 && !page.IsLoading, ct);
                page.EnterEditCommand.Execute(null);
                (page.MediaTitle, page.Summary) = ("改过的标题", "改过的简介");

                // 从界面上的关联作品卡片点，走用户实际会走的入口
                var card = window.GetVisualDescendants().OfType<Button>()
                    .Single(b => b.Command == page.OpenRelatedMediaCommand && b.CommandParameter is RelatedMediaItemViewModel { Id: other });
                Assert.True(card.IsEffectivelyEnabled);
                foreach (var leave in new[] { false, true })
                {
                    card.Command!.Execute(card.CommandParameter);
                    window.Close(); // 正在问的时候又点了关闭，不能问两遍，也不能直接关掉
                    var asking = window.GetVisualDescendants().OfType<FluentAvalonia.UI.Controls.FAContentDialog>();
                    await WaitUntilAsync(() => asking.Any(d => d.IsHitTestVisible), ct);
                    var dialog = Assert.Single(asking, d => d.IsHitTestVisible);
                    Assert.Contains("“改过的标题”", Assert.IsType<NineKgTools.Desktop.ViewModels.Dialogs.NineKgConfirmDialogContext>(
                        Assert.IsType<NineKgConfirmDialog>(dialog.Content).DataContext).Message);
                    dialog.Hide(leave ? FluentAvalonia.UI.Controls.FAContentDialogResult.Primary : FluentAvalonia.UI.Controls.FAContentDialogResult.None);
                    await WaitUntilAsync(() => !asking.Any() && !page.IsLoading && (page.MediaTitle == otherTitle) == leave, ct);
                    Assert.True(window.IsVisible);
                    if (!leave) Assert.Equal(("改过的标题", "改过的简介", true), (page.MediaTitle, page.Summary, page.IsEditMode));
                }
                Assert.False(page.IsEditMode);

                // 没有修改时直接换过去，不多问
                await WaitUntilAsync(() => page.RelatedMedias.Any(r => r.Id == id), ct);
                page.EnterEditCommand.Execute(null);
                await page.OpenRelatedMediaCommand.ExecuteAsync(page.RelatedMedias.Single(r => r.Id == id));
                Assert.Equal(before.Title, page.MediaTitle);

                var saved = (await media.LoadEditAsync(id))!.Draft;
                Assert.Equal((before.Title, before.Summary), (saved.Title, saved.Summary));
            }
            finally { manager.CloseAll(); }
        });

    [Fact]
    public Task Navigation_AsksBeforeAPageWithUnsavedChangesIsDropped() =>
        RunDesktopAsync(async (root, _, ct) =>
        {
            var navigation = root.GetRequiredService<NavigationService>();
            var asked = new List<string>();
            var answer = false;
            navigation.ConfirmDiscard = titles =>
            {
                asked.AddRange(titles);
                return Task.FromResult(answer);
            };
            Assert.True(await navigation.NavigateAsRootAsync(typeof(FavoritesViewModel)));
            await navigation.NavigateToAsync<MediaDetailViewModel>(vm => vm.RequestOpenDetail(1));
            var page = Assert.IsType<MediaDetailViewModel>(navigation.CurrentPage);
            page.EnterEditCommand.Execute(null);
            page.MediaTitle = "改过的标题";

            // 退格键返回、点侧栏都会丢掉这一页。选择继续编辑时什么都不变。
            await navigation.NavigateBackAsync();
            Assert.False(await navigation.NavigateAsRootAsync(typeof(SourcesViewModel)));
            Assert.Equal(["改过的标题", "改过的标题"], asked);
            Assert.Same(page, navigation.CurrentPage);

            // 往前打开别的页面时，这一页连同草稿留在历史里，不用问。清空历史时才问。
            await navigation.NavigateToAsync<SourcesViewModel>();
            Assert.Equal(2, asked.Count);
            Assert.False(await navigation.NavigateAsRootAsync(typeof(FavoritesViewModel)));
            Assert.Equal(3, asked.Count);
            await navigation.NavigateBackAsync();
            Assert.Same(page, navigation.CurrentPage);
            Assert.Equal("改过的标题", page.MediaTitle);

            answer = true;
            Assert.True(await navigation.NavigateAsRootAsync(typeof(FavoritesViewModel)));
            Assert.Equal(4, asked.Count);
            Assert.Empty(await NavigationService.FindUnsavedAsync(navigation.Pages));
            Assert.False(navigation.CanGoBack);
        });

    /// <summary>停在写入数据库的半路上，再按给出的结果结束。</summary>
    private Task RunWhileSavingAsync(Func<ServiceProvider, PauseCommit, CancellationToken, Task> exercise)
    {
        var pause = new PauseCommit();
        return RunDesktopAsync(async (root, _, ct) =>
        {
            FluentAvalonia.Core.FAUISettings.SetAnimationsEnabledAtAppLevel(false);
            try { await exercise(root, pause, ct); }
            finally
            {
                pause.Release.TrySetResult();
                pause.Armed = false;
                root.GetRequiredService<WindowManager>().CloseAll();
            }
        }, services => services.ConfigureDbContext<MediaDbContext>(options => options.AddInterceptors(pause), ServiceLifetime.Singleton));
    }

    private static async Task<Task> StartSavingAsync(MediaDetailViewModel page, PauseCommit pause, CancellationToken ct)
    {
        await WaitUntilAsync(() => page.MediaTitle.Length > 0 && !page.IsLoading, ct);
        page.EnterEditCommand.Execute(null);
        page.MediaTitle = "改过的标题";
        pause.Armed = true;
        var save = page.SaveCommand.ExecuteAsync(null);
        await pause.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        return save;
    }

    private static void Finish(PauseCommit pause, bool succeeds)
    {
        if (succeeds) pause.Release.TrySetResult();
        else pause.Release.TrySetException(new IOException("disk full"));
        pause.Armed = false;
    }

    private static async Task<string> TitleAsync(ServiceProvider root) =>
        (await root.GetRequiredService<ScopedOperation<MediaService>>().LoadEditAsync(1))!.Draft.Title;

    /// <summary>等询问框出来，选择继续编辑，然后确认草稿还在，而且能再保存一次。</summary>
    private static async Task KeepEditingAsync(ServiceProvider root, Window window, MediaDetailViewModel page, CancellationToken ct)
    {
        var asking = window.GetVisualDescendants().OfType<FluentAvalonia.UI.Controls.FAContentDialog>();
        await WaitUntilAsync(() => asking.Any(d => d.IsHitTestVisible), ct);
        PressEnter(window);
        await WaitUntilAsync(() => !asking.Any(), ct);
        Assert.True(window.IsVisible);
        await SaveAgainAsync(root, page);
    }

    private static async Task SaveAgainAsync(ServiceProvider root, MediaDetailViewModel page)
    {
        Assert.Equal(("改过的标题", true), (page.MediaTitle, page.IsEditMode));
        Assert.Contains("保存失败", page.SaveError);
        await page.SaveCommand.ExecuteAsync(null);
        Assert.Equal((false, null), (page.IsEditMode, page.SaveError));
        Assert.Equal("改过的标题", await TitleAsync(root));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ClosingADetailWindowWhileSaving_WaitsForTheResult(bool succeeds) =>
        RunWhileSavingAsync(async (root, pause, ct) =>
        {
            var original = await TitleAsync(root);
            var window = root.GetRequiredService<WindowManager>().OpenMediaDetail(1);
            var page = Assert.IsType<MediaDetailViewModel>(window.DataContext);
            var save = await StartSavingAsync(page, pause, ct);
            window.Close();
            window.Close(); // 等的时候又点了一次
            await Task.Delay(50, ct);
            Assert.True(window.IsVisible);
            Assert.Empty(window.GetVisualDescendants().OfType<FluentAvalonia.UI.Controls.FAContentDialog>());
            Assert.Equal(original, await TitleAsync(root));

            Finish(pause, succeeds);
            await save.WaitAsync(ct);
            if (!succeeds)
            {
                await KeepEditingAsync(root, window, page, ct);
                window.Close();
            }
            await WaitUntilAsync(() => !window.IsVisible, ct);
            Assert.Equal("改过的标题", await TitleAsync(root));
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task LeavingAPageWhileSaving_WaitsForTheResult(bool succeeds) =>
        RunWhileSavingAsync(async (root, pause, ct) =>
        {
            var navigation = root.GetRequiredService<NavigationService>();
            var asked = new List<string>();
            navigation.ConfirmDiscard = titles =>
            {
                asked.AddRange(titles);
                return Task.FromResult(false);
            };
            await navigation.NavigateAsRootAsync(typeof(FavoritesViewModel));
            await navigation.NavigateToAsync<MediaDetailViewModel>(vm => vm.RequestOpenDetail(1));
            var page = Assert.IsType<MediaDetailViewModel>(navigation.CurrentPage);
            var save = await StartSavingAsync(page, pause, ct);
            var back = navigation.NavigateBackAsync();
            var root2 = navigation.NavigateAsRootAsync(typeof(SourcesViewModel)); // 等的时候又点了侧栏
            await Task.Delay(50, ct);
            Assert.Equal((false, false), (back.IsCompleted, root2.IsCompleted));
            Assert.Same(page, navigation.CurrentPage);
            Assert.Empty(asked);

            Finish(pause, succeeds);
            await save.WaitAsync(ct);
            await back.WaitAsync(ct);
            Assert.Equal(succeeds, await root2.WaitAsync(ct));
            if (succeeds)
            {
                Assert.IsType<SourcesViewModel>(navigation.CurrentPage);
                Assert.Empty(asked);
                Assert.Equal("改过的标题", await TitleAsync(root));
                return;
            }
            Assert.Equal(["改过的标题", "改过的标题"], asked);
            Assert.Same(page, navigation.CurrentPage);
            await SaveAgainAsync(root, page);
        });

    /// <summary>作品已经写进数据库，搜索索引停在半路，直到 <paramref name="exercise"/> 结束。</summary>
    private Task RunWhileIndexingAsync(Func<ServiceProvider, PauseIndex, CancellationToken, Task> exercise)
    {
        var index = new PauseIndex();
        return RunDesktopAsync(async (root, _, ct) =>
        {
            FluentAvalonia.Core.FAUISettings.SetAnimationsEnabledAtAppLevel(false);
            var ai = root.GetRequiredService<Config>().Ai;
            ai.UseAi = ai.Vector.Enable = ai.Vector.Media.Enable = true;
            try { await exercise(root, index, ct); }
            finally
            {
                index.Release.TrySetException(new HttpRequestException("offline"));
                root.GetRequiredService<WindowManager>().CloseAll();
            }
        }, services => services.ConfigureDbContext<MediaDbContext>(options => options.AddInterceptors(index), ServiceLifetime.Singleton));
    }

    [Theory]
    [InlineData("标题")]
    [InlineData("收藏")]
    public Task SearchIndexStillBeingUpdated_DoesNotHoldUpTheWindow(string kind) =>
        RunWhileIndexingAsync(async (root, index, ct) =>
        {
            var media = root.GetRequiredService<ScopedOperation<MediaService>>();
            await media.RunAsync(s => s.UpdateRelatedMediasAsync(1, [2], []));
            var favorites = await root.GetRequiredService<ScopedOperation<NineKgTools.Core.Services.Favorites.FavoriteService>>()
                .RunAsync(async s => (await s.GetAllFavoritesAsync()).Take(2).ToList());
            var window = root.GetRequiredService<WindowManager>().OpenMediaDetail(1);
            var page = Assert.IsType<MediaDetailViewModel>(window.DataContext);
            await WaitUntilAsync(() => page.RelatedMedias.Count == 1 && !page.IsLoading, ct);
            index.Armed = true;
            if (kind == "收藏") await page.ApplyFavoritesAsync(favorites).WaitAsync(TimeSpan.FromSeconds(5), ct);
            else
            {
                page.EnterEditCommand.Execute(null);
                page.MediaTitle = "改过的标题";
                await page.SaveCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5), ct);
            }
            await index.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct); // AI 服务还没有答复

            // 马上接着编辑，不会被当成在别处改过，草稿也不会被换掉
            Assert.False(page.IsSaving);
            page.EnterEditCommand.Execute(null);
            page.MediaTitle = "接着改的标题";
            Assert.True(page.SaveCommand.CanExecute(null));
            await page.SaveCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal((null, false), (page.SaveError, page.IsEditMode));
            var saved = (await media.LoadEditAsync(1))!.Draft;
            Assert.Equal("接着改的标题", saved.Title);
            if (kind == "收藏") Assert.Equal(favorites.Select(f => f.Id).Order(), saved.Favorites.Select(f => f.Id).Order());

            // 换到下一部作品，那一部没有被锁住。关窗口也不用等
            await page.OpenRelatedMediaCommand.ExecuteAsync(page.RelatedMedias.Single()).WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal((await media.LoadEditAsync(2))!.Draft.Title, page.MediaTitle);
            Assert.False(page.IsSaving);
            window.Close();
            Assert.False(window.IsVisible);
        });

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public Task ExitingWhileSaving_WaitsForTheResult(bool inWindow, bool succeeds) =>
        RunWhileSavingAsync(async (root, pause, ct) =>
        {
            var manager = root.GetRequiredService<WindowManager>();
            var navigation = root.GetRequiredService<NavigationService>();
            var main = new Window { Width = 1140, Height = 780 };
            main.Show();
            try
            {
                Window window = main;
                if (inWindow) window = manager.OpenMediaDetail(1);
                else await navigation.NavigateToAsync<MediaDetailViewModel>(vm => vm.RequestOpenDetail(1));
                var page = Assert.IsType<MediaDetailViewModel>(inWindow ? window.DataContext : navigation.CurrentPage);
                Assert.Empty((await manager.CanExitAsync(main))!);

                var save = await StartSavingAsync(page, pause, ct);
                var exit = manager.CanExitAsync(main);
                await Task.Delay(50, ct);
                Assert.False(exit.IsCompleted);
                Finish(pause, succeeds);
                await save.WaitAsync(ct);
                if (!succeeds) await KeepEditingAsync(root, window, page, ct);
                Assert.Equal(succeeds, await exit.WaitAsync(ct) != null);
                Assert.Equal("改过的标题", await TitleAsync(root));
            }
            finally { main.Close(); }
        });
}
