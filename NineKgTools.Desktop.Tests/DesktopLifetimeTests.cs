using Avalonia;
using Avalonia.Headless;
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
using Xunit;

namespace NineKgTools.Desktop.Tests;

public class DesktopLifetimeTests
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .WithInterFont().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });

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
