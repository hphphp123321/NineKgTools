using Avalonia;
using Avalonia.Headless;
using Avalonia.Input;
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
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Logger;
using NineKgTools.Desktop.Services;
using NineKgTools.Desktop.ViewModels;
using NineKgTools.Desktop.ViewModels.Pages;
using NineKgTools.Desktop.ViewModels.Dialogs;
using NineKgTools.Desktop.Views.Dialogs;
using NineKgTools.Desktop.Views.Pages;
using Xunit;

namespace NineKgTools.Desktop.Tests;

// 复用 Headless 的工作线程。每次 Dispatch 仍建立独立的 Application 和 Dispatcher。
public sealed class DesktopSession : IDisposable
{
    public HeadlessUnitTestSession Session { get; } =
        HeadlessUnitTestSession.StartNew(typeof(DesktopLifetimeTests), AvaloniaTestIsolationLevel.PerTest);

    public void Dispose() => Session.Dispose();
}

public partial class DesktopLifetimeTests(DesktopSession desktop) : IClassFixture<DesktopSession>
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
        .WithAppFonts();

    [Fact]
    public Task DefaultFont_CanRenderPopupDemiBold() =>
        RunDesktopAsync((_, _, _) =>
        {
            var typeface = new Avalonia.Media.Typeface(Avalonia.Media.FontFamily.Default,
                weight: Avalonia.Media.FontWeight.DemiBold);
            Assert.NotNull(typeface.GlyphTypeface);
            return Task.CompletedTask;
        });

    [Fact]
    public Task SearchPageAndFlyout_KeepTextResultsWhenTheEndpointIsOffline() =>
        RunDesktopAsync(async (root, folder, ct) =>
        {
            // 端口只绑定，不监听。故障请求留在本机，向量库创建在测试目录。
            using var socket = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
            socket.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
            var ai = root.GetRequiredService<Config>().Ai;
            ai.UseAi = true;
            ai.OpenAi.BaseDomain = $"http://127.0.0.1:{((System.Net.IPEndPoint)socket.LocalEndPoint!).Port}";
            ai.OpenAi.ApiKey = "local-test";
            ai.Vector.Db.ConnectionString = $"Data Source={Path.Combine(folder, "vectors.db")};Pooling=False";
            var page = root.GetRequiredService<SearchResultViewModel>();
            page.EnableVectorSearch = true;
            page.Query = "演示音频 001";
            await page.OnEnterAsync();
            Assert.True(page.MediaCount > 0);
            Assert.Null(page.ErrorMessage);
            Assert.Contains("已按关键词搜索", page.SummaryText);
            page.EnableVectorSearch = false;
            await page.ExecuteSearchCommand.ExecuteAsync(null);
            Assert.DoesNotContain("已按关键词搜索", page.SummaryText);
            await page.OnLeaveAsync();

            var flyout = root.GetRequiredService<GlobalSearchFlyoutViewModel>();
            flyout.EnableVectorSearch = true;
            flyout.Query = page.Query;
            while (!flyout.HasAnyResults && !flyout.HasError) await Task.Delay(10, ct);
            Assert.Null(flyout.ErrorMessage);
            Assert.Contains("已按关键词搜索", flyout.SummaryText);
            flyout.Query = "";
            Assert.False(flyout.HasAnyResults);
        });

    [Fact]
    public Task DesktopHost_NavigationAndWindowsKeepStateWithoutHoldingAContext() =>
        RunDesktopAsync(ExerciseDesktopAsync);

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

                var cancel = page.SecondaryBatchCommand.ExecuteAsync(window.Content);
                var dialog = await WaitForDialogAsync(window, cancel, ct);
                Assert.Equal("丢弃结果", dialog.PrimaryButtonText);
                dialog.Hide();
                await cancel.WaitAsync(ct);
                Assert.Equal(2, page.SelectedCount);
                Assert.False(page.HasBatchResult);

                // 在确认框打开时替换一项。只有还与预览版本匹配的另一项可被丢弃。
                var submit = page.SecondaryBatchCommand.ExecuteAsync(window.Content);
                dialog = await WaitForDialogAsync(window, submit, ct);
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

    [Fact]
    public Task ManualDialog_RejectsAnOlderFormAndKeepsTheTypedTitle() =>
        RunDesktopAsync(async (root, folder, ct) =>
        {
            var path = Path.Combine(folder, "manual.mp3");
            await File.WriteAllTextAsync(path, "fixture", ct);
            var files = root.GetRequiredService<ScopedOperation<FilesService>>();
            var first = await files.RunAsync(s => s.BeginManualAddAsync(path));
            var stale = await files.RunAsync(s => s.BeginManualAddAsync(path));
            FluentAvalonia.Core.FAUISettings.SetAnimationsEnabledAtAppLevel(false);
            var window = new Window { Content = new Border(), Width = 1140, Height = 840 };
            window.Show();
            try
            {
                var submit = ManualAddMediaDialog.ShowAsync(first, root.GetRequiredService<DesktopMediaWriter>(), window);
                var dialog = await WaitForDialogAsync(window, submit, ct);
                var view = Assert.IsType<ManualAddMediaDialog>(dialog.Content);
                var fields = Assert.IsType<ManualAddMediaDialogContext>(view.DataContext);
                Assert.Equal(TopCategory.Audio, fields.SelectedTopCategory?.Value);
                fields.TitleValue = "Desktop first";
                fields.Summary = "Notes";
                Assert.Equal("创建", dialog.PrimaryButtonText);
                window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                var result = Assert.IsType<ManualAddMediaDialog.Result>(await submit.WaitAsync(TimeSpan.FromSeconds(6), ct));
                Assert.True(result.FullyFilled);

                var retry = ManualAddMediaDialog.ShowAsync(stale, root.GetRequiredService<DesktopMediaWriter>(), window);
                dialog = await WaitForDialogAsync(window, retry, ct);
                view = Assert.IsType<ManualAddMediaDialog>(dialog.Content);
                fields = Assert.IsType<ManualAddMediaDialogContext>(view.DataContext);
                fields.TitleValue = "Desktop second";
                window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                for (int i = 0; i < 200 && string.IsNullOrEmpty(fields.ErrorMessage); i++)
                    await Task.Delay(10, ct);
                Assert.Contains("已变更", fields.ErrorMessage);
                Assert.Equal("Desktop second", fields.TitleValue);
                Assert.False(retry.IsCompleted);
                dialog.Hide();
                Assert.Null(await retry.WaitAsync(ct));
                var factory = root.GetRequiredService<IDbContextFactory<MediaDbContext>>();
                await using var db = await factory.CreateDbContextAsync(ct);
                var saved = await db.Audios.SingleAsync(m => m.Source!.FullPath == path, ct);
                Assert.Equal(result.MediaId, saved.Id);
                Assert.Equal("Desktop first", saved.Title);
                Assert.Equal("Notes", saved.Summary);
            }
            finally { window.Close(); }
        });

    /// <summary>资料是对着打开时的那个文件填的。之后换掉了，填写的内容要留着，说明的话要看得完整，用户核对之后再点一次才入库。</summary>
    [Fact]
    public Task ManualDialog_KeepsTheInputWhenTheFileWasReplacedMeanwhile() =>
        RunDesktopAsync(async (root, folder, ct) =>
        {
            var path = Path.Combine(Directory.CreateDirectory(Path.Combine(folder, "专辑")).FullName, "01 - 名字比较长的一首歌.mp3");
            await File.WriteAllTextAsync(path, "原来的", ct);
            var target = await root.GetRequiredService<ScopedOperation<FilesService>>().RunAsync(s => s.BeginManualAddAsync(Path.GetDirectoryName(path)!));
            FluentAvalonia.Core.FAUISettings.SetAnimationsEnabledAtAppLevel(false);
            var window = new Window { Content = new Border(), Width = 1140, Height = 840 };
            window.Show();
            try
            {
                var submit = ManualAddMediaDialog.ShowAsync(target, root.GetRequiredService<DesktopMediaWriter>(), window);
                var view = Assert.IsType<ManualAddMediaDialog>((await WaitForDialogAsync(window, submit, ct)).Content);
                var fields = Assert.IsType<ManualAddMediaDialogContext>(view.DataContext);
                (fields.TitleValue, fields.Summary) = ("自己填的标题", "写了很久");
                File.Move(path, Path.Combine(folder, "移走的.mp3"));
                await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(path)!, "另一首.mp3"), "完全不同的另一张", ct);
                void PressEnter()
                {
                    window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                    window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                }
                PressEnter();
                await WaitUntilAsync(() => fields.HasError, ct);
                Assert.Equal("文件夹里的“01 - 名字比较长的一首歌.mp3”在填写之后不见了，没有入库。填写的内容都还在，请核对还是不是这部作品，是的话再提交一次。", fields.ErrorMessage);
                Assert.Equal(("自己填的标题", "写了很久", false), (fields.TitleValue, fields.Summary, submit.IsCompleted));
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background, ct);
                var notice = view.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == fields.ErrorMessage);
                Assert.True(notice.Bounds.Height > 2 * notice.FontSize && notice.Bounds.Right <= view.Bounds.Width, $"{notice.Bounds}"); // 换了行，没有伸到对话框外面

                await Task.Delay(1100, ct); // 说明刚出来，紧接着的一下不算看过
                PressEnter();
                var id = Assert.IsType<ManualAddMediaDialog.Result>(await submit.WaitAsync(TimeSpan.FromSeconds(6), ct)).MediaId;
                await using var db = await root.GetRequiredService<IDbContextFactory<MediaDbContext>>().CreateDbContextAsync(ct);
                Assert.Equal("自己填的标题", (await db.Medias.SingleAsync(m => m.Id == id, ct)).Title);
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task TypeConversion_RequiresAuthorAndAcknowledgmentThenReloadsTheSameDetail() =>
        RunDesktopAsync(async (root, _, ct) =>
        {
            var factory = root.GetRequiredService<IDbContextFactory<MediaDbContext>>();
            await using (var seed = await factory.CreateDbContextAsync(ct))
            {
                await seed.Database.ExecuteSqlRawAsync(
                    "INSERT INTO AudioAuthor (AudioMediaId, AuthorId) VALUES (1, 1), (1, 2)", ct);
            }
            FluentAvalonia.Core.FAUISettings.SetAnimationsEnabledAtAppLevel(false);
            var manager = root.GetRequiredService<WindowManager>();
            var window = manager.OpenMediaDetail(1);
            try
            {
                var page = Assert.IsType<MediaDetailViewModel>(window.DataContext);
                while (page.IsLoading) await Task.Delay(10, ct);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background, ct);
                Assert.Null(page.LoadError);
                var button = Assert.Single(window.GetVisualDescendants().OfType<Button>(),
                    b => b.Content as string == "转换类型");
                Assert.Same(button, button.CommandParameter);
                var cancel = page.ConvertTypeCommand.ExecuteAsync(button.CommandParameter);
                var dialog = await WaitForDialogAsync(window, cancel, ct);
                Assert.False(dialog.IsPrimaryButtonEnabled);
                dialog.Hide();
                await cancel.WaitAsync(ct);
                Assert.Equal(TopCategory.Audio, page.TopCategory);

                var submit = page.ConvertTypeCommand.ExecuteAsync(button);
                dialog = await WaitForDialogAsync(window, submit, ct);
                var view = Assert.IsType<MediaConversionDialog>(dialog.Content);
                var target = view.FindControl<ComboBox>("Target")!;
                var author = view.FindControl<ComboBox>("Author")!;
                var check = view.FindControl<CheckBox>("Acknowledge")!;
                target.SelectedItem = target.Items.OfType<ConversionCategory>().Single(c => c.Id == StaticCategories.Novel.Id);
                Assert.Equal(2, author.ItemCount);
                Assert.False(dialog.IsPrimaryButtonEnabled);
                author.SelectedIndex = 0;
                Assert.True(check.IsVisible);
                Assert.False(dialog.IsPrimaryButtonEnabled);
                check.IsChecked = true;
                Assert.True(dialog.IsPrimaryButtonEnabled);
                author.SelectedIndex = 1;
                Assert.False(dialog.IsPrimaryButtonEnabled);
                Assert.False(check.IsChecked);
                var chosen = Assert.IsType<ConversionAuthor>(author.SelectedItem);
                check.IsChecked = true;
                Assert.True(dialog.IsPrimaryButtonEnabled);
                dialog.Hide(FAContentDialogResult.Primary);
                await submit.WaitAsync(ct);
                Assert.Null(page.SaveError);
                Assert.Equal(TopCategory.Text, page.TopCategory);
                Assert.Equal(chosen.Name, Assert.Single(page.Authors));
                Assert.Empty(page.VoiceActors);
                await using var verify = await factory.CreateDbContextAsync(ct);
                var saved = await verify.Texts.Include(m => m.Author).SingleAsync(m => m.Id == 1, ct);
                Assert.Equal(chosen.Id, saved.Author!.Id);
                Assert.False(await verify.Audios.AnyAsync(m => m.Id == 1, ct));
            }
            finally { manager.CloseAll(); }
        });

    [Fact]
    public Task TypeConversion_CanVisitEveryDirectionWithoutReopeningTheDetail() =>
        RunDesktopAsync(async (root, _, ct) =>
        {
            FluentAvalonia.Core.FAUISettings.SetAnimationsEnabledAtAppLevel(false);
            var manager = root.GetRequiredService<WindowManager>();
            var window = manager.OpenMediaDetail(1);
            try
            {
                var page = Assert.IsType<MediaDetailViewModel>(window.DataContext);
                while (page.IsLoading) await Task.Delay(10, ct);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background, ct);
                Assert.Null(page.LoadError);
                var factory = root.GetRequiredService<IDbContextFactory<MediaDbContext>>();
                Category[] categories =
                [
                    StaticCategories.OtherAudio, StaticCategories.OtherText, StaticCategories.OtherGame,
                    StaticCategories.OtherPicture, StaticCategories.OtherVideo
                ];
                // 每一轮从音频出发，按固定步长走一圈。五类的四种步长覆盖所有有向组合。
                Assert.Equal(TopCategory.Audio, page.TopCategory);
                for (int step = 1; step < categories.Length; step++)
                for (int i = 1; i <= categories.Length; i++)
                {
                    var expected = categories[i * step % categories.Length];
                    var button = Assert.Single(window.GetVisualDescendants().OfType<Button>(),
                        b => b.Content as string == "转换类型");
                    Assert.True(button.IsEffectivelyEnabled);
                    var action = page.ConvertTypeCommand.ExecuteAsync(button.CommandParameter);
                    var dialog = await WaitForDialogAsync(window, action, ct);
                    var view = Assert.IsType<MediaConversionDialog>(dialog.Content);
                    var target = view.FindControl<ComboBox>("Target")!;
                    Assert.DoesNotContain(target.Items.OfType<ConversionCategory>(), c => c.Type == page.TopCategory);
                    target.SelectedItem = target.Items.OfType<ConversionCategory>().Single(c => c.Id == expected.Id);
                    var check = view.FindControl<CheckBox>("Acknowledge")!;
                    if (check.IsVisible) check.IsChecked = true;
                    Assert.True(dialog.IsPrimaryButtonEnabled);
                    dialog.Hide(FAContentDialogResult.Primary);
                    await action.WaitAsync(ct);

                    Assert.Null(page.SaveError);
                    Assert.Equal(expected.TopCategory, page.TopCategory);
                    Assert.Equal(expected.Name, page.CategorySubName);
                    await using var db = await factory.CreateDbContextAsync(ct);
                    Assert.Equal(expected.Id, await db.Medias.Where(m => m.Id == 1).Select(m => m.Category.Id).SingleAsync(ct));
                }
            }
            finally { manager.CloseAll(); }
        });

    [Fact]
    public Task TypeConversion_ClosingWindowDuringReviewCannotCommit() =>
        RunDesktopAsync(async (root, _, ct) =>
        {
            FluentAvalonia.Core.FAUISettings.SetAnimationsEnabledAtAppLevel(false);
            var manager = root.GetRequiredService<WindowManager>();
            var window = manager.OpenMediaDetail(1);
            try
            {
                var page = Assert.IsType<MediaDetailViewModel>(window.DataContext);
                while (page.IsLoading) await Task.Delay(10, ct);
                var action = page.ConvertTypeCommand.ExecuteAsync(window);
                var dialog = await WaitForDialogAsync(window, action, ct);
                var view = Assert.IsType<MediaConversionDialog>(dialog.Content);
                var target = view.FindControl<ComboBox>("Target")!;
                target.SelectedItem = target.Items.OfType<ConversionCategory>().Single(c => c.Id == StaticCategories.OtherGame.Id);
                Assert.True(dialog.IsPrimaryButtonEnabled);
                window.Close();
                await action.WaitAsync(TimeSpan.FromSeconds(4), ct);
                Assert.Null(page.SaveError);
                Assert.False(page.IsSaving);
                var factory = root.GetRequiredService<IDbContextFactory<MediaDbContext>>();
                await using var db = await factory.CreateDbContextAsync(ct);
                Assert.True(await db.Audios.AnyAsync(m => m.Id == 1, ct));
                Assert.False(await db.Games.AnyAsync(m => m.Id == 1, ct));
            }
            finally { manager.CloseAll(); }
        });

    private static async Task<FAContentDialog> WaitForDialogAsync(Window window, Task action, CancellationToken ct)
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
        throw new TimeoutException("未显示确认对话框。");
    }


    private async Task RunDesktopAsync(Func<ServiceProvider, string, CancellationToken, Task> exercise,
        Action<IServiceCollection>? configure = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await desktop.Session.Dispatch(async () =>
        {
            var temp = Directory.CreateTempSubdirectory("ninekg-ui-");
            try
            {
                await WithLibraryAsync(temp.FullName, timeout.Token, exercise, configure);
            }
            finally
            {
                using var connection = new SqliteConnection($"Data Source={Path.Combine(temp.FullName, "library.db")}");
                // Windows 上还开着的文件删不掉。刚放开的后台更新、测试里启动的脚本，都要过一会儿才结束
                for (var attempt = 1; ; attempt++)
                {
                    try
                    {
                        SqliteConnection.ClearPool(connection);
                        temp.Delete(true);
                        break;
                    }
                    catch (IOException) when (attempt < 50) { await Task.Delay(100); }
                }
            }
            return true;
        }, timeout.Token);
    }

    private static async Task WithLibraryAsync(string folder, CancellationToken cancellationToken,
        Func<ServiceProvider, string, CancellationToken, Task> exercise, Action<IServiceCollection>? configure)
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
        var store = new ConfigStore(Path.Combine(folder, "Config"), config);
        await using var root = Program.BuildServices(store, new LoggerService(config), DesktopPreferences.Load(folder), configure);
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
        string[] asked = [];
        navigation.ConfirmDiscard = titles =>
        {
            asked = [.. titles];
            return Task.FromResult(true);
        };
        await navigation.NavigateBackAsync(); // 返回会丢掉主窗草稿，先问过才离开
        Assert.Equal(["主窗草稿"], asked);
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
