using Avalonia.Controls;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Media;
using NineKgTools.Desktop.Services;
using NineKgTools.Desktop.ViewModels.Pages;
using NineKgTools.Desktop.Views.Pages;
using Xunit;

namespace NineKgTools.Desktop.Tests;

// 离开的几条旁路：询问框所在的窗口被关掉、人物和社团页、即时写入的收藏、删除作品。
public partial class DesktopLifetimeTests
{
    [Fact]
    public Task ClosingTheWindowThatAsksBeforeExit_StillAllowsExitingLater() =>
        RunDesktopAsync(async (root, _, ct) =>
        {
            FluentAvalonia.Core.FAUISettings.SetAnimationsEnabledAtAppLevel(false);
            var (manager, shutdown) = (root.GetRequiredService<WindowManager>(), root.GetRequiredService<DesktopShutdown>());
            var main = new Window { Width = 1140, Height = 780 };
            main.Show();
            shutdown.ConfirmExit = () => manager.CanExitAsync(main);
            try
            {
                var window = manager.OpenMediaDetail(1);
                var page = Assert.IsType<MediaDetailViewModel>(window.DataContext);
                await WaitUntilAsync(() => page.MediaTitle.Length > 0 && !page.IsLoading, ct);
                page.EnterEditCommand.Execute(null);
                page.MediaTitle = "改过的标题";
                var exits = 0;
                var first = shutdown.ExitAsync(() => exits++);
                var asking = window.GetVisualDescendants().OfType<FAContentDialog>();
                await WaitUntilAsync(() => asking.Any(d => d.IsHitTestVisible), ct);

                window.Close(); // 不理退出的询问，点了这个窗口的叉
                await WaitUntilAsync(() => asking.Count() == 2, ct);
                asking.Last().Hide(FAContentDialogResult.Primary); // 不保存，离开
                await WaitUntilAsync(() => !window.IsVisible, ct);
                Assert.False(await first.WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal(0, exits);
                Assert.True(await shutdown.ExitAsync(() => exits++).WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal(1, exits);
            }
            finally
            {
                manager.CloseAll();
                main.Close();
            }
        });

    [Theory]
    [InlineData("创作者")]
    [InlineData("社团")]
    public Task CreatorsAndCircles_AskBeforeTheDraftIsDropped(string kind) =>
        RunDesktopAsync(async (root, _, ct) =>
        {
            var navigation = root.GetRequiredService<NavigationService>();
            var (asked, answer) = (new List<string>(), false);
            Task<bool> Ask(IReadOnlyList<string> titles)
            {
                asked.AddRange(titles);
                return Task.FromResult(answer);
            }
            navigation.ConfirmDiscard = Ask;
            Task<MediaDbContext> DbAsync() => root.GetRequiredService<IDbContextFactory<MediaDbContext>>().CreateDbContextAsync(ct);
            int id;
            string name;
            await using (var db = await DbAsync())
            {
                var (person, group) = (await db.Creators.FirstAsync(ct), await db.Circles.FirstAsync(ct));
                person.DescriptionTranslated = group.DescriptionTranslated = "Web 上写的译文";
                await db.SaveChangesAsync(ct);
                (id, name) = kind == "社团" ? (group.Id, group.Name) : (person.Id, person.Name);
            }
            async Task<(string?, string?)> StoredAsync()
            {
                await using var db = await DbAsync();
                return kind == "社团"
                    ? await db.Circles.Where(c => c.Id == id).Select(c => new ValueTuple<string?, string?>(c.Description, c.DescriptionTranslated)).SingleAsync(ct)
                    : await db.Creators.Where(c => c.Id == id).Select(c => new ValueTuple<string?, string?>(c.Description, c.DescriptionTranslated)).SingleAsync(ct);
            }

            await navigation.NavigateAsRootAsync(typeof(FavoritesViewModel));
            if (kind == "社团") await navigation.NavigateToAsync<CirclesViewModel>(vm => vm.RequestOpenDetail(id));
            else await navigation.NavigateToAsync<CreatorsViewModel>(vm => vm.RequestOpenDetail(id));
            var page = navigation.CurrentPage!;
            page.ConfirmDiscard = Ask;
            var (circles, creators) = (page as CirclesViewModel, page as CreatorsViewModel);
            await WaitUntilAsync(() => (circles?.ShowDetail ?? creators!.ShowDetail) && !(circles?.DetailLoading ?? creators!.DetailLoading), ct);
            Task RunAsync(CommunityToolkit.Mvvm.Input.IAsyncRelayCommand command) => command.ExecuteAsync(null);
            void Edit() { if (circles != null) circles.EnterDetailEditCommand.Execute(null); else creators!.EnterDetailEditCommand.Execute(null); }
            void Describe(string text) { if (circles != null) circles.EditingDescription = text; else creators!.EditingDescription = text; }
            Edit();
            Assert.Null(page.UnsavedChanges);
            Describe("写了很久的介绍");
            Assert.Equal(name, page.UnsavedChanges);

            // 点侧栏、返回上一页、返回列表都会丢掉草稿。
            Assert.False(await navigation.NavigateAsRootAsync(typeof(SourcesViewModel)));
            await navigation.NavigateBackAsync();
            await RunAsync(circles?.GoBackToListCommand ?? creators!.GoBackToListCommand);
            Assert.Equal([name, name, name], asked);
            Assert.Same(page, navigation.CurrentPage);
            Assert.True(circles?.IsDetailEditMode ?? creators!.IsDetailEditMode);

            await RunAsync(circles?.SaveDetailCommand ?? creators!.SaveDetailCommand);
            Assert.Null(page.UnsavedChanges);
            Assert.Equal(("写了很久的介绍", "Web 上写的译文"), await StoredAsync());

            Edit();
            Describe("不要的内容");
            answer = true;
            await RunAsync(circles?.GoBackToListCommand ?? creators!.GoBackToListCommand);
            Assert.True(circles?.ShowList ?? creators!.ShowList);
            Assert.Null(page.UnsavedChanges);
            Assert.Equal(4, asked.Count);
            Assert.True(await navigation.NavigateAsRootAsync(typeof(SourcesViewModel)));
            Assert.Equal(4, asked.Count);
            Assert.Equal("写了很久的介绍", (await StoredAsync()).Item1);
        });

    [Theory]
    [InlineData("创作者", "这个创作者已经被删除或合并，没有保存。")]
    [InlineData("社团", "这个社团已经被删除，没有保存。")]
    public Task CreatorOrCircleDeletedMeanwhile_KeepsTheDraft(string kind, string reason) =>
        RunDesktopAsync(async (root, _, ct) =>
        {
            int id;
            await using (var db = await root.GetRequiredService<IDbContextFactory<MediaDbContext>>().CreateDbContextAsync(ct))
                id = kind == "社团" ? await db.Circles.Select(c => c.Id).FirstAsync(ct) : await db.Creators.Select(c => c.Id).FirstAsync(ct);
            Task DeleteAsync() => root.GetRequiredService<ScopedOperation<CreatorService>>()
                .RunAsync(s => kind == "社团" ? s.DeleteCircleAsync(id) : s.DeleteCreatorAsync(id));
            const string text = "写了很久的介绍";
            if (kind == "社团")
            {
                var page = root.GetRequiredService<CirclesViewModel>();
                page.RequestOpenDetail(id);
                await page.OnEnterAsync();
                await WaitUntilAsync(() => page.ShowDetail && !page.DetailLoading, ct);
                page.EnterDetailEditCommand.Execute(null);
                page.EditingDescription = text;
                await DeleteAsync();
                await page.SaveDetailCommand.ExecuteAsync(null);
                Assert.Equal((reason, true, text), (page.DetailSaveError, page.IsDetailEditMode, page.EditingDescription));
                Assert.NotNull(page.UnsavedChanges);
            }
            else
            {
                var page = root.GetRequiredService<CreatorsViewModel>();
                page.RequestOpenDetail(id);
                await page.OnEnterAsync();
                await WaitUntilAsync(() => page.ShowDetail && !page.DetailLoading, ct);
                page.EnterDetailEditCommand.Execute(null);
                page.EditingDescription = text;
                await DeleteAsync();
                await page.SaveDetailCommand.ExecuteAsync(null);
                Assert.Equal((reason, true, text), (page.DetailSaveError, page.IsDetailEditMode, page.EditingDescription));
                Assert.NotNull(page.UnsavedChanges);
            }
        });

    [Theory]
    [InlineData(true)] // 停在提交之前，换作品要等
    [InlineData(false)] // 停在更新搜索索引，已经写好了，可以先换
    public Task FavoritesStillBeingWritten_AreNotMixedIntoTheNextWork(bool beforeCommit)
    {
        var (commit, index) = (new PauseCommit(), new PauseIndex());
        return RunDesktopAsync(async (root, _, ct) =>
        {
            var media = root.GetRequiredService<ScopedOperation<MediaService>>();
            await media.RunAsync(s => s.UpdateRelatedMediasAsync(1, [2], []));
            var (first, second) = ((await media.LoadEditAsync(1))!.Draft, (await media.LoadEditAsync(2))!.Draft);
            var ai = root.GetRequiredService<NineKgTools.Core.Services.Configs.Config>().Ai;
            ai.UseAi = ai.Vector.Enable = ai.Vector.Media.Enable = !beforeCommit;
            var manager = root.GetRequiredService<WindowManager>();
            try
            {
                var window = manager.OpenMediaDetail(1);
                var page = Assert.IsType<MediaDetailViewModel>(window.DataContext);
                await WaitUntilAsync(() => page.RelatedMedias.Count == 1 && !page.IsLoading, ct);
                if (beforeCommit) commit.Armed = true;
                else index.Armed = true;
                var favorites = page.ApplyFavoritesAsync([]);
                await (beforeCommit ? commit.Entered : index.Entered).Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

                var opening = page.OpenRelatedMediaCommand.ExecuteAsync(page.RelatedMedias.Single());
                await Task.Delay(50, ct);
                Assert.Equal(beforeCommit, !opening.IsCompleted);
                commit.Release.TrySetResult();
                if (beforeCommit) await favorites.WaitAsync(ct);
                await opening.WaitAsync(ct);
                index.Release.TrySetException(new HttpRequestException("offline"));
                await favorites.WaitAsync(ct);
                commit.Armed = false;
                Assert.Equal(second.Title, page.MediaTitle);

                page.EnterEditCommand.Execute(null);
                page.MediaTitle = "给第二部改的标题";
                await page.SaveCommand.ExecuteAsync(null);
                Assert.Null(page.SaveError);
                var (one, two) = ((await media.LoadEditAsync(1))!.Draft, (await media.LoadEditAsync(2))!.Draft);
                Assert.Equal((first.Title, first.Summary, 0), (one.Title, one.Summary, one.Favorites.Count));
                Assert.Equal(("给第二部改的标题", second.Summary), (two.Title, two.Summary));
            }
            finally
            {
                commit.Release.TrySetResult();
                index.Release.TrySetResult();
                manager.CloseAll();
            }
        }, services => services.ConfigureDbContext<MediaDbContext>(options => options.AddInterceptors(commit, index), ServiceLifetime.Singleton));
    }

    [Fact]
    public Task FavoritesThatAreNotSaved_KeepTheWindowOpen()
    {
        var commit = new PauseCommit { Armed = true };
        return RunDesktopAsync(async (root, _, ct) =>
        {
            FluentAvalonia.Core.FAUISettings.SetAnimationsEnabledAtAppLevel(false);
            var manager = root.GetRequiredService<WindowManager>();
            try
            {
                var window = manager.OpenMediaDetail(1);
                var page = Assert.IsType<MediaDetailViewModel>(window.DataContext);
                await WaitUntilAsync(() => page.MediaTitle.Length > 0 && !page.IsLoading, ct);
                var favorites = page.ApplyFavoritesAsync([]);
                await commit.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                window.Close();
                Assert.True(window.IsVisible); // 还不知道结果
                commit.Release.TrySetException(new IOException("磁盘已满"));
                await Assert.ThrowsAnyAsync<Exception>(() => favorites);
                var asking = window.GetVisualDescendants().OfType<FAContentDialog>();
                await WaitUntilAsync(() => asking.Any(d => d.IsHitTestVisible), ct);
                asking.Single().Hide(FAContentDialogResult.None); // 继续编辑
                await WaitUntilAsync(() => !asking.Any(), ct);
                Assert.True(window.IsVisible);

                commit.Armed = false;
                await page.ApplyFavoritesAsync([]);
                Assert.Null(page.UnsavedChanges);
                window.Close();
                Assert.False(window.IsVisible);
            }
            finally
            {
                commit.Release.TrySetResult();
                manager.CloseAll();
            }
        }, services => services.ConfigureDbContext<MediaDbContext>(options => options.AddInterceptors(commit), ServiceLifetime.Singleton));
    }

    [Fact]
    public Task DeletingAWorkInTheMainWindow_GoesBackWithoutAskingAboutItsDraft() =>
        RunDesktopAsync(async (root, _, ct) =>
        {
            FluentAvalonia.Core.FAUISettings.SetAnimationsEnabledAtAppLevel(false);
            var navigation = root.GetRequiredService<NavigationService>();
            navigation.ConfirmDiscard = _ => throw new InvalidOperationException("作品已经删除，不该再问");
            await navigation.NavigateAsRootAsync(typeof(FavoritesViewModel));
            var list = navigation.CurrentPage;
            await navigation.NavigateToAsync<MediaDetailViewModel>(vm => vm.RequestOpenDetail(1));
            var page = Assert.IsType<MediaDetailViewModel>(navigation.CurrentPage);
            var window = new Window { Content = new MediaDetailPage { DataContext = page }, Width = 1140, Height = 780 };
            window.Show();
            try
            {
                await WaitUntilAsync(() => page.MediaTitle.Length > 0 && !page.IsLoading, ct);
                page.EnterEditCommand.Execute(null);
                page.MediaTitle = "改了一半";
                var deleting = page.DeleteCommand.ExecuteAsync(window);
                var asking = window.GetVisualDescendants().OfType<FAContentDialog>();
                await WaitUntilAsync(() => asking.Any(d => d.IsHitTestVisible), ct);
                asking.Single().Hide(FAContentDialogResult.Primary);
                await deleting.WaitAsync(TimeSpan.FromSeconds(6), ct);
                await using var db = await root.GetRequiredService<IDbContextFactory<MediaDbContext>>().CreateDbContextAsync(ct);
                Assert.False(await db.Medias.AnyAsync(m => m.Id == 1, ct));
                Assert.Same(list, navigation.CurrentPage);
            }
            finally { window.Close(); }
        });
}
