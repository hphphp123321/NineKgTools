using Avalonia;
using Avalonia.Headless;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Avalonia.Threading;
using FluentAvalonia.UI.Controls;
using Hangfire;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Audio;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Cache;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Favorites;
using NineKgTools.Core.Services.Tasks;
using NineKgTools.Core.Services.Tasks.IdentificationTasks;
using NineKgTools.Core.Services.Logger;
using NineKgTools.Desktop.Services;
using NineKgTools.Desktop.ViewModels;
using NineKgTools.Desktop.ViewModels.Pages;
using NineKgTools.Desktop.Views.Pages;
using Xunit;

namespace NineKgTools.Desktop.Tests;

public class DesktopLifetimeTests
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
        .WithInterFont()
        // 弹窗浮层不一定继承 Window 字体，Headless 的默认字体无法渲染半粗体。
        .With(new Avalonia.Media.FontManagerOptions { DefaultFamilyName = "avares://Avalonia.Fonts.Inter/Assets#Inter" });

    [Fact]
    public Task DesktopHost_NavigationAndWindowsKeepStateWithoutHoldingAContext() =>
        RunDesktopAsync(ExerciseDesktopAsync);

    [Fact]
    public Task CachedAudio_ApprovePendingThenOpenDefaultFavorite() =>
        RunDesktopAsync(async (root, folder, ct) =>
        {
            var audio = Path.Combine(folder, "pending.mp3");
            await File.WriteAllTextAsync(audio, "fixture", ct);
            var cache = root.GetRequiredService<IdentificationCacheService>();
            const string externalId = "RJ12345678";
            root.GetRequiredService<Config>().Website.DLsite.Enable = true;
            await cache.SetAsync("DLsite", externalId, new AudioMedia
            {
                Title = "缓存音频", Category = StaticCategories.OtherAudio,
                VoiceActors = [new Creator { Name = "声优", Types = [] }]
            });
            var task = new SingleSourceIdentificationTask(root.GetRequiredService<IServiceScopeFactory>(), audio,
                new IdentificationOptions
                {
                    PreferredWebsite = "DLsite", WebsiteSpecificId = externalId,
                    Strategy = IdentificationStrategy.CacheOnly, AutoAddToDatabase = false
                });
            var result = await root.GetRequiredService<UnifiedTaskService>().ExecuteTaskImmediatelyAsync(task);
            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal("Pending", result.ResultData!["outcome"]);

            var navigation = root.GetRequiredService<NavigationService>();
            await navigation.NavigateAsRootAsync(typeof(PendingMediaViewModel));
            var pending = Assert.IsType<PendingMediaViewModel>(navigation.CurrentPage);
            var item = Assert.Single(pending.PendingDatabaseItems, row => row.FullPath == audio);
            var preview = Assert.IsType<AudioMedia>(item.IdentifiedMedia);
            Assert.Equal("声优", Assert.Single(preview.VoiceActors!).Name);
            preview.Title = "确认后的音频";
            await pending.ApproveDatabaseCommand.ExecuteAsync(item);
            Assert.DoesNotContain(pending.PendingDatabaseItems, row => row.FullPath == audio);
            Assert.True(preview.Id > 0);
            await root.GetRequiredService<ScopedOperation<FavoriteService>>()
                .RunAsync(service => service.AddMediaToDefaultFavoriteAsync(preview.Id));

            await navigation.NavigateAsRootAsync(typeof(FavoritesViewModel));
            var favorites = Assert.IsType<FavoritesViewModel>(navigation.CurrentPage);
            Assert.Contains(favorites.Items, card => card.Id == preview.Id && card.Title == "确认后的音频");
        });

    [Fact]
    public Task PendingPage_SeparatesIssuesAndRejectsReplacedDraftDuringBatchDiscard() =>
        RunDesktopAsync(async (root, _, ct) =>
        {
            var factory = root.GetRequiredService<IDbContextFactory<MediaDbContext>>();
            await using (var db = await factory.CreateDbContextAsync(ct))
            {
                await db.PendingIdentifications.Where(p => p.Id == 4)
                    .ExecuteUpdateAsync(set => set.SetProperty(p => p.MediaBaseJson, "broken"), ct);
                await db.MediaSources.Where(s => s.Id == 7)
                    .ExecuteUpdateAsync(set => set.SetProperty(s => s.Identified, false), ct);
            }

            FluentAvalonia.Core.FAUISettings.SetAnimationsEnabledAtAppLevel(false);
            var page = root.GetRequiredService<PendingMediaViewModel>();
            await page.OnEnterAsync();
            Assert.Equal(2, page.Issues.Count);
            Assert.Equal(2, page.PendingDatabaseCount);
            Assert.Equal(4, page.PendingIdentifyCount);
            Assert.DoesNotContain(page.PendingIdentifyItems, item => item.SourceId == 7);
            var window = new Window { Content = new PendingMediaPage { DataContext = page }, Width = 1140, Height = 780 };
            window.Show();
            try
            {
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background, ct);
                var tabs = Assert.Single(window.GetVisualDescendants().OfType<TabControl>());
                Assert.Equal(3, tabs.ItemCount);
                page.ToggleAllCommand.Execute(null);
                Assert.Equal(4, page.SelectedCount);
                tabs.SelectedIndex = 1;
                Assert.False(page.HasSelection);
                Assert.All(page.PendingIdentifyItems, row => Assert.False(row.IsSelected));
                page.PendingDatabaseItems[0].IsSelected = true;
                Assert.Equal(1, page.SelectedCount);
                page.ToggleAllCommand.Execute(null);
                Assert.Equal(2, page.SelectedCount);
                tabs.SelectedIndex = 2;
                Assert.False(page.ShowBatchActions);
                Assert.False(page.HasSelection);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background, ct);
                Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(),
                    text => text.Text?.Contains("来源 #7") == true);
                tabs.SelectedIndex = 1;
                page.ToggleAllCommand.Execute(null);

                async Task<FAContentDialog> WaitForConfirmationAsync(Task action)
                {
                    for (int i = 0; i < 200; i++)
                    {
                        if (action.IsCompleted)
                        {
                            await action;
                            throw new InvalidOperationException("命令未等待用户确认。");
                        }
                        var hit = window.GetVisualDescendants().OfType<FAContentDialog>().SingleOrDefault();
                        if (hit != null) return hit;
                        await Task.Delay(10, ct);
                    }
                    throw new TimeoutException("未显示批量确认对话框。");
                }

                var cancel = page.SecondaryBatchCommand.ExecuteAsync(window.Content);
                var dialog = await WaitForConfirmationAsync(cancel);
                Assert.Equal("批量丢弃", dialog.PrimaryButtonText);
                dialog.Hide();
                await cancel.WaitAsync(ct);
                Assert.Equal(2, page.SelectedCount);
                Assert.False(page.HasBatchResult);

                // 在确认框打开时替换一项。只有还与预览版本匹配的另一项可被丢弃。
                var submit = page.SecondaryBatchCommand.ExecuteAsync(window.Content);
                dialog = await WaitForConfirmationAsync(submit);
                await using (var db = await factory.CreateDbContextAsync(ct))
                    await db.PendingIdentifications.Where(p => p.Id == 2)
                        .ExecuteUpdateAsync(set => set.SetProperty(p => p.IdentifiedAt, DateTime.UtcNow), ct);
                dialog.Hide(FAContentDialogResult.Primary);
                await submit.WaitAsync(ct);
                Assert.Equal(2, page.Issues.Count);
                Assert.Equal(5, page.PendingIdentifyCount);
                Assert.Equal(6, Assert.Single(page.PendingDatabaseItems).SourceId);
                Assert.Equal(1, page.LastBatch!.Succeeded);
                Assert.Equal(1, page.LastBatch.Failed);
                Assert.True(page.ReportExpanded);
                Assert.False(page.HasSelection);
            }
            finally { window.Close(); }
        });

    private static async Task RunDesktopAsync(Func<ServiceProvider, string, CancellationToken, Task> exercise)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(DesktopLifetimeTests));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await session.Dispatch(async () =>
        {
            var temp = Directory.CreateTempSubdirectory("ninekg-ui-");
            try
            {
                await WithLibraryAsync(temp.FullName, timeout.Token, exercise);
            }
            finally
            {
                using var connection = new SqliteConnection($"Data Source={Path.Combine(temp.FullName, "library.db")}");
                SqliteConnection.ClearPool(connection);
                temp.Delete(true);
            }
            return true;
        }, timeout.Token);
    }

    private static async Task WithLibraryAsync(string folder, CancellationToken cancellationToken,
        Func<ServiceProvider, string, CancellationToken, Task> exercise)
    {
        var path = Path.Combine(folder, "library.db");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "seed", "demo.db"), path);
        var config = new Config
        {
            App = new() { Proxy = new() }, Database = new() { Path = path }, Log = new(),
            Cache = new() { Path = Path.Combine(folder, "cache") },
            Ai = new() { OpenAi = new() }, Source = new() { WatchFolders = [] },
            Files = new() { MinimumFileSize = 0 }, Tasks = new(), TagMatching = new(),
            Search = new(), Identification = new(),
            Website = new() { Priority = new(), DLsite = new(), Bangumi = new() }
        };
        await using var root = Program.BuildServices(config, new LoggerService(config), DesktopPreferences.Load(folder));
        Assert.Throws<InvalidOperationException>(() => root.GetRequiredService<MediaDbContext>());
        var factory = root.GetRequiredService<IDbContextFactory<MediaDbContext>>();
        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
            await MediaDbContextMigrator.EnsureSchemaAsync(db, cancellationToken);
        root.GetRequiredService<IGlobalConfiguration>();
        await exercise(root, folder, cancellationToken);
    }

    private static async Task ExerciseDesktopAsync(ServiceProvider root, string folder, CancellationToken cancellationToken)
    {
        var factory = root.GetRequiredService<IDbContextFactory<MediaDbContext>>();
        List<string> names;
        List<int> ids;
        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
        {
            names = await db.Images.OrderBy(i => i.Id).Select(i => i.Name).Take(4).ToListAsync(cancellationToken);
            ids = await db.Medias.OrderBy(m => m.Id).Select(m => m.Id).Take(2).ToListAsync(cancellationToken);
        }

        root.GetRequiredService<MainWindowViewModel>();
        var images = root.GetRequiredService<ImageCacheService>();
        Assert.Equal(4, names.Count);
        var bitmaps = await Task.WhenAll(names.Select(images.GetOrLoadAsync));
        Assert.All(bitmaps, Assert.NotNull);

        var navigation = root.GetRequiredService<NavigationService>();
        await navigation.NavigateAsRootAsync(typeof(FavoritesViewModel));
        var favorites = Assert.IsType<FavoritesViewModel>(navigation.CurrentPage);
        Assert.NotEmpty(favorites.Favorites);
        var selected = favorites.SelectedFavorite;
        Assert.NotNull(selected);
        await navigation.NavigateToAsync<MediaDetailViewModel>(vm => vm.RequestOpenDetail(ids[0]));
        var page = Assert.IsType<MediaDetailViewModel>(navigation.CurrentPage);
        Assert.Null(page.LoadError);
        page.EnterEditCommand.Execute(null);
        page.MediaTitle = "主窗草稿";

        await navigation.NavigateToAsync<SourcesViewModel>();
        var preferences = root.GetRequiredService<DesktopPreferences>();
        preferences.SetUseGlassBackground(true);
        Assert.False(page.UseGlassBackground);
        await navigation.NavigateBackAsync();
        Assert.Same(page, navigation.CurrentPage);
        Assert.True(page.UseGlassBackground);
        preferences.SetUseGlassBackground(false);
        Assert.False(page.UseGlassBackground);
        Assert.Equal("主窗草稿", page.MediaTitle);

        var manager = root.GetRequiredService<WindowManager>();
        var first = manager.OpenMediaDetail(ids[0]);
        var second = manager.OpenMediaDetail(ids[1]);
        try
        {
            Assert.Same(first, manager.OpenMediaDetail(ids[0]));
            Assert.True(first.IsVisible && second.IsVisible);
            var editor = Assert.IsType<MediaDetailViewModel>(first.DataContext);
            var other = Assert.IsType<MediaDetailViewModel>(second.DataContext);
            while (editor.IsLoading || other.IsLoading) await Task.Delay(10, cancellationToken);
            Assert.Null(editor.LoadError);
            Assert.Null(other.LoadError);
            editor.EnterEditCommand.Execute(null);
            editor.MediaTitle = "窗口里编辑的标题";
            await editor.SaveCommand.ExecuteAsync(null);
            Assert.Null(editor.SaveError);
            await page.SaveCommand.ExecuteAsync(null);
            Assert.NotNull(page.SaveError);
            Assert.True(page.IsEditMode);
            Assert.Equal("主窗草稿", page.MediaTitle);
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            Assert.Equal("窗口里编辑的标题", (await db.Medias.SingleAsync(m => m.Id == ids[0], cancellationToken)).Title);
        }
        finally
        {
            manager.CloseAll();
        }
        Assert.False(first.IsVisible || second.IsVisible);
        preferences.SetUseGlassBackground(true);
        Assert.False(((MediaDetailViewModel)first.DataContext!).UseGlassBackground);
        Assert.True(page.UseGlassBackground);
        preferences.SetUseGlassBackground(false);
        await navigation.NavigateBackAsync();
        Assert.Same(favorites, navigation.CurrentPage);
        Assert.Same(selected, favorites.SelectedFavorite);

        // 仅使用内存队列，不启动后台识别或访问外部站点。
        var dispatcher = root.GetRequiredService<DragDropDispatcher>();
        var submitted = false;
        dispatcher.TaskSubmitted += (_, _) => submitted = true;
        var audio = Path.Combine(folder, "example.mp3");
        await File.WriteAllBytesAsync(audio, [1, 2, 3], cancellationToken);
        Assert.True(await dispatcher.HandleDropAsync([audio]));
        Assert.True(submitted);
    }
}
