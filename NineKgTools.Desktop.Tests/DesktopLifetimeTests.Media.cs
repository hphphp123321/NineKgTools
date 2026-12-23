using System.Data.Common;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Audio;
using NineKgTools.Core.Models.Media.Game;
using NineKgTools.Core.Models.Media.Picture;
using NineKgTools.Core.Models.Media.Text;
using NineKgTools.Core.Models.Media.Video;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Cache;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Favorites;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Tasks;
using NineKgTools.Core.Services.Tasks.IdentificationTasks;
using NineKgTools.Desktop.Services;
using NineKgTools.Desktop.ViewModels.Dialogs;
using NineKgTools.Desktop.ViewModels.Pages;
using NineKgTools.Desktop.Views.Dialogs;
using Xunit;

namespace NineKgTools.Desktop.Tests;

public partial class DesktopLifetimeTests
{
    [Theory]
    [InlineData(TopCategory.Audio, ".mp3")]
    [InlineData(TopCategory.Game, ".exe")]
    [InlineData(TopCategory.Picture, ".jpg")]
    [InlineData(TopCategory.Text, ".txt")]
    [InlineData(TopCategory.Video, ".mp4")]
    public Task CachedAndManualMedia_EditAndReopenBothRecords(TopCategory type, string extension) =>
        RunDesktopAsync(async (root, folder, ct) =>
        {
            FluentAvalonia.Core.FAUISettings.SetAnimationsEnabledAtAppLevel(false);
            var path = Path.Combine(folder, "pending" + extension);
            await File.WriteAllTextAsync(path, "fixture", ct);
            (Category Category, WorkDetails Details, Type Expected) sample = type switch
            {
                TopCategory.Audio => (StaticCategories.OtherAudio, new WorkDetails.Audio([],
                    [new WorkCreator("声优", [], [], null, null, null)], [], [], []), typeof(AudioMedia)),
                TopCategory.Game => (StaticCategories.RpgGame, new WorkDetails.Game([Platform.Linux], [], [], [], [], []), typeof(GameMedia)),
                TopCategory.Picture => (StaticCategories.Manga, new WorkDetails.Picture(42, [], [], []), typeof(PictureMedia)),
                TopCategory.Text => (StaticCategories.Novel, new WorkDetails.Text(2, 3500, null, []), typeof(TextMedia)),
                TopCategory.Video => (StaticCategories.OtherVideo, new WorkDetails.Video(11, [], [], [], [], [], []), typeof(VideoMedia)),
                _ => throw new ArgumentOutOfRangeException(nameof(type))
            };
            var (category, details, expected) = sample;
            const string externalId = "RJ12345678";
            var work = new WorkMetadata("DLsite", externalId, "缓存结果", details)
            {
                CategoryId = category.Id, CategoryName = category.Name, Category = type,
                Summary = "", Description = ""
            };
            root.GetRequiredService<Config>().Website.DLsite.Enable = true;
            var cache = root.GetRequiredService<IdentificationCacheService>();
            cache.Store(work, cache.Generation);
            var task = new SingleSourceIdentificationTask(root.GetRequiredService<IServiceScopeFactory>(), path,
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
            var item = Assert.Single(pending.PendingDatabaseItems, row => row.FullPath == path);
            var preview = Assert.IsAssignableFrom<MediaBase>(item.IdentifiedMedia);
            Assert.Equal(expected, preview.GetType());
            if (preview is AudioMedia audio) Assert.Equal("声优", Assert.Single(audio.VoiceActors!).Name);
            preview.Title = "确认后的作品";
            await pending.ImportCommand.ExecuteAsync(item);
            Assert.DoesNotContain(pending.PendingDatabaseItems, row => row.FullPath == path);
            Assert.True(preview.Id > 0);
            await root.GetRequiredService<ScopedOperation<FavoriteService>>()
                .RunAsync(service => service.AddMediaToDefaultFavoriteAsync(preview.Id));
            await navigation.NavigateAsRootAsync(typeof(FavoritesViewModel));
            var favorites = Assert.IsType<FavoritesViewModel>(navigation.CurrentPage);
            Assert.Contains(favorites.Items, card => card.Id == preview.Id && card.Title == "确认后的作品");

            var manager = root.GetRequiredService<WindowManager>();
            await EditAndReopenAsync(manager, preview.Id, type, "确认后的作品", ct);
            var media = root.GetRequiredService<ScopedOperation<MediaService>>();
            var saved = (await media.LoadEditAsync(preview.Id))!.Draft;
            Assert.Equal(expected, saved.GetType());
            Assert.NotEmpty(saved.Favorites);
            switch (saved)
            {
                case AudioMedia a: Assert.Equal("声优", Assert.Single(a.VoiceActors!).Name); break;
                case GameMedia g: Assert.Equal(Platform.Linux, Assert.Single(g.Platforms!)); break;
                case PictureMedia p: Assert.Equal(42, p.PageNum); break;
                case TextMedia t: Assert.Equal((2, 3500), (t.BookNum, t.WordCount)); break;
                case VideoMedia v: Assert.Equal(11, v.Episodes); break;
            }

            var manual = Path.Combine(folder, "manual" + extension);
            await File.WriteAllTextAsync(manual, "fixture", ct);
            var files = root.GetRequiredService<ScopedOperation<FilesService>>();
            var target = await files.RunAsync(s => s.BeginManualAddAsync(manual));
            var owner = new Window { Content = new Border(), Width = 1140, Height = 840 };
            owner.Show();
            int id;
            try
            {
                var submit = ManualAddMediaDialog.ShowAsync(target, root.GetRequiredService<DesktopMediaWriter>(), owner);
                var dialog = await WaitForDialogAsync(owner, submit, ct);
                var form = Assert.IsType<ManualAddMediaDialogContext>(
                    Assert.IsType<ManualAddMediaDialog>(dialog.Content).DataContext);
                form.SelectedTopCategory = form.TopCategoryOptions.Single(c => c.Value == type);
                form.TitleValue = "手动作品";
                form.Summary = "手动简介";
                owner.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                owner.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                id = Assert.IsType<ManualAddMediaDialog.Result>(await submit.WaitAsync(TimeSpan.FromSeconds(6), ct)).MediaId;
            }
            finally { owner.Close(); }
            Assert.NotEqual(preview.Id, id);
            await EditAndReopenAsync(manager, id, type, "手动作品", ct);
            var created = (await media.LoadEditAsync(id))!.Draft;
            Assert.Equal(expected, created.GetType());
            Assert.Equal("手动简介", created.Summary);
            Assert.Equal(manual, created.Source!.FullPath);
        });

    private static async Task EditAndReopenAsync(WindowManager manager, int id, TopCategory type, string title,
        CancellationToken ct)
    {
        var window = manager.OpenMediaDetail(id);
        try
        {
            var page = Assert.IsType<MediaDetailViewModel>(window.DataContext);
            while (page.IsLoading) await Task.Delay(10, ct);
            Assert.Null(page.LoadError);
            Assert.Equal(type, page.TopCategory);
            Assert.Equal(title, page.MediaTitle);
            page.EnterEditCommand.Execute(null);
            page.MediaTitle = title + "已编辑";
            await page.SaveCommand.ExecuteAsync(null);
            Assert.Null(page.SaveError);
        }
        finally { window.Close(); }

        var reopened = manager.OpenMediaDetail(id);
        try
        {
            Assert.NotSame(window, reopened);
            var page = Assert.IsType<MediaDetailViewModel>(reopened.DataContext);
            while (page.IsLoading) await Task.Delay(10, ct);
            Assert.Null(page.LoadError);
            Assert.Equal(type, page.TopCategory);
            Assert.Equal(title + "已编辑", page.MediaTitle);
        }
        finally { reopened.Close(); }
    }

    [Fact]
    public Task DetailRating_KeepsDecimalsUntilAStarIsClicked() =>
        RunDesktopAsync(async (root, _, ct) =>
        {
            await using var db = await root.GetRequiredService<IDbContextFactory<MediaDbContext>>().CreateDbContextAsync(ct);
            await db.Database.ExecuteSqlAsync($"UPDATE Medias SET Rating = 3.7 WHERE Id = 1", ct);
            Task<float> StoredAsync() => db.Medias.Where(m => m.Id == 1).Select(m => m.Rating).SingleAsync(ct);

            var window = root.GetRequiredService<WindowManager>().OpenMediaDetail(1);
            try
            {
                var page = Assert.IsType<MediaDetailViewModel>(window.DataContext);
                while (page.IsLoading) await Task.Delay(10, ct);
                Assert.Null(page.LoadError);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background, ct);
                Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "3.7");
                Assert.NotNull(page.RatingStar4);
                Assert.Same(ResourceLookup.Geometry("IconStarFilled"), page.RatingStar3);
                Assert.Same(ResourceLookup.Geometry("IconStarHalf"), page.RatingStar4);
                Assert.Same(ResourceLookup.Geometry("IconStarOutline"), page.RatingStar5);

                page.EnterEditCommand.Execute(null);
                page.Summary = "只改了简介";
                await page.SaveCommand.ExecuteAsync(null);
                Assert.Null(page.SaveError);
                Assert.Equal(3.7f, await StoredAsync());

                // 小数分点第 4 颗星改成 4，再点同一颗才清除。
                page.EnterEditCommand.Execute(null);
                page.SetRatingCommand.Execute("4");
                Assert.Equal("4.0", page.RatingText);
                page.SetRatingCommand.Execute("4");
                Assert.Equal("未评分", page.RatingText);
                await page.SaveCommand.ExecuteAsync(null);
                Assert.Null(page.SaveError);
                Assert.Equal(0, await StoredAsync());
            }
            finally { window.Close(); }
        });

    // 桌面端的删除按钮在编辑状态里。重名保存失败后，草稿里已经是另一部作品的标题。
    [Fact]
    public Task Delete_NamesTheSavedWorkAfterARejectedRename() =>
        RunDesktopAsync(async (root, _, ct) =>
        {
            await using var db = await root.GetRequiredService<IDbContextFactory<MediaDbContext>>().CreateDbContextAsync(ct);
            Task<Dictionary<int, string>> TitlesAsync() => db.Medias.ToDictionaryAsync(m => m.Id, m => m.Title, ct);
            var expected = await TitlesAsync();

            var window = root.GetRequiredService<WindowManager>().OpenMediaDetail(1);
            try
            {
                var page = Assert.IsType<MediaDetailViewModel>(window.DataContext);
                while (page.IsLoading) await Task.Delay(10, ct);
                Assert.Null(page.LoadError);
                page.EnterEditCommand.Execute(null);
                page.MediaTitle = expected[2];
                await page.SaveCommand.ExecuteAsync(null);
                Assert.Contains("已被其他媒体使用", page.SaveError);

                foreach (var answer in new[] { FAContentDialogResult.None, FAContentDialogResult.Primary })
                {
                    var delete = page.DeleteCommand.ExecuteAsync(window);
                    var dialog = await WaitForDialogAsync(window, delete, ct);
                    var view = Assert.IsType<NineKgConfirmDialog>(dialog.Content);
                    Assert.Equal(expected[1], Assert.IsType<NineKgConfirmDialogContext>(view.DataContext).TargetName);
                    dialog.Hide(answer);
                    await delete.WaitAsync(TimeSpan.FromSeconds(6), ct);
                    if (answer == FAContentDialogResult.Primary) expected.Remove(1);
                    Assert.Equal(expected, await TitlesAsync());
                }
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task Delete_StopsWhenTheWorkWasFavoritedWhileConfirming() =>
        RunDesktopAsync(async (root, _, ct) =>
        {
            await using var db = await root.GetRequiredService<IDbContextFactory<MediaDbContext>>().CreateDbContextAsync(ct);
            await db.MediaFavorites.Where(f => f.MediaBaseId == 1).ExecuteDeleteAsync(ct);
            var window = root.GetRequiredService<WindowManager>().OpenMediaDetail(1);
            try
            {
                var page = Assert.IsType<MediaDetailViewModel>(window.DataContext);
                while (page.IsLoading) await Task.Delay(10, ct);
                Assert.Null(page.LoadError);
                async Task ConfirmAsync(Func<Task>? meanwhile = null)
                {
                    page.EnterEditCommand.Execute(null);
                    var delete = page.DeleteCommand.ExecuteAsync(window);
                    var dialog = await WaitForDialogAsync(window, delete, ct);
                    if (meanwhile != null) await meanwhile();
                    dialog.Hide(FAContentDialogResult.Primary);
                    await delete.WaitAsync(TimeSpan.FromSeconds(6), ct);
                }

                await ConfirmAsync(() => root.GetRequiredService<ScopedOperation<FavoriteService>>()
                    .RunAsync(s => s.AddMediaToFavoriteAsync(1, 1)));
                Assert.Contains("没有移除", page.SaveError);
                Assert.True(await db.MediaFavorites.AnyAsync(f => f.MediaBaseId == 1, ct));

                await page.CancelEditCommand.ExecuteAsync(null);
                await ConfirmAsync();
                Assert.False(await db.Medias.AnyAsync(m => m.Id == 1, ct));
            }
            finally { window.Close(); }
        });

    private sealed class PauseCommit : DbTransactionInterceptor
    {
        public bool Armed { get; set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            // 只停作品的保存。封面在后台重建缓存时也会写库，停住它会占着数据库锁，保存反而走不到这里。
            if (!Armed || !eventData.Context!.ChangeTracker.Entries<MediaBase>().Any()) return result;
            Entered.TrySetResult();
            await Release.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            return result;
        }
    }

    [Fact]
    public Task SaveThatFinishesAfterTheWindowMoved_LeavesTheNewWorkOnScreen()
    {
        var pause = new PauseCommit();
        return RunDesktopAsync(async (root, _, ct) =>
        {
            await using var db = await root.GetRequiredService<IDbContextFactory<MediaDbContext>>().CreateDbContextAsync(ct);
            var other = await db.Medias.Where(m => m.Id == 2).Select(m => m.Title).SingleAsync(ct);
            var window = root.GetRequiredService<WindowManager>().OpenMediaDetail(1);
            try
            {
                var page = Assert.IsType<MediaDetailViewModel>(window.DataContext);
                while (page.IsLoading) await Task.Delay(10, ct);
                page.EnterEditCommand.Execute(null);
                page.MediaTitle = "改好的标题";
                pause.Armed = true;
                var save = page.SaveCommand.ExecuteAsync(null);
                await pause.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                await page.LoadAsync(2); // 独立窗口里点关联作品，在同一个窗口打开
                pause.Release.TrySetResult();
                await save.WaitAsync(ct);

                Assert.Null(page.SaveError);
                Assert.Equal(other, page.MediaTitle);
                Assert.Equal("改好的标题", await db.Medias.Where(m => m.Id == 1).Select(m => m.Title).SingleAsync(ct));
            }
            finally
            {
                pause.Release.TrySetResult();
                window.Close();
            }
        }, services => services.ConfigureDbContext<MediaDbContext>(options => options.AddInterceptors(pause),
            ServiceLifetime.Singleton));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task WhileSaving_TheFormIsLockedAndLateChangesAreKept(bool saved)
    {
        var pause = new PauseCommit();
        return RunDesktopAsync(async (root, _, ct) =>
        {
            var media = root.GetRequiredService<ScopedOperation<MediaService>>();
            var before = (await media.LoadEditAsync(1))!.Draft.Title;
            var window = root.GetRequiredService<WindowManager>().OpenMediaDetail(1);
            try
            {
                var page = Assert.IsType<MediaDetailViewModel>(window.DataContext);
                await WaitUntilAsync(() => page.MediaTitle.Length > 0 && !page.IsLoading, ct);
                page.EnterEditCommand.Execute(null);
                window.UpdateLayout();
                TextBox[] Inputs() => window.GetVisualDescendants().OfType<TextBox>().Where(t => t.IsEffectivelyVisible).ToArray();
                var title = Inputs().Single(t => t.Text == before);
                title.Text = "第一次的标题";
                Assert.NotEmpty(Inputs());
                Assert.All(Inputs(), input => Assert.True(input.IsEffectivelyEnabled));

                pause.Armed = true;
                var save = page.SaveCommand.ExecuteAsync(null);
                await pause.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.All(Inputs(), input => Assert.False(input.IsEffectivelyEnabled));
                // 先前开始的翻译这时才返回。它不经过界面，锁不住。
                page.EditingSummaryTranslated = "迟到的译文";
                if (saved) pause.Release.TrySetResult();
                else pause.Release.TrySetException(new IOException("disk full"));
                await save.WaitAsync(ct);
                pause.Armed = false;

                Assert.All(Inputs(), input => Assert.True(input.IsEffectivelyEnabled));
                Assert.True(page.IsEditMode);
                Assert.Equal(("第一次的标题", "迟到的译文"), (page.MediaTitle, page.EditingSummaryTranslated));
                Assert.Equal("第一次的标题", page.UnsavedChanges);
                Assert.Contains(saved ? "再保存一次" : "保存失败", page.SaveError);
                Assert.Equal(saved ? "第一次的标题" : before, (await media.LoadEditAsync(1))!.Draft.Title);

                await page.SaveCommand.ExecuteAsync(null);
                Assert.Equal((false, null), (page.IsEditMode, page.SaveError));
                var stored = (await media.LoadEditAsync(1))!.Draft;
                Assert.Equal(("第一次的标题", "迟到的译文"), (stored.Title, stored.SummaryTranslated));
            }
            finally
            {
                pause.Release.TrySetResult();
                pause.Armed = false;
                root.GetRequiredService<WindowManager>().CloseAll();
            }
        }, services => services.ConfigureDbContext<MediaDbContext>(options => options.AddInterceptors(pause),
            ServiceLifetime.Singleton));
    }

    [Theory]
    [InlineData(true, false)] // 另一个窗口加入了收藏
    [InlineData(false, false)] // 另一个窗口取消了收藏
    [InlineData(false, true)] // 在这个窗口里取消了收藏
    public Task LateChanges_KeepTheLatestFavorites(bool added, bool here)
    {
        var pause = new PauseCommit();
        return RunDesktopAsync(async (root, _, ct) =>
        {
            var media = root.GetRequiredService<ScopedOperation<MediaService>>();
            var favorites = root.GetRequiredService<ScopedOperation<FavoriteService>>();
            await favorites.RunAsync(s => s.RemoveMediaFromFavoriteAsync(1, 1));
            if (!added) await favorites.RunAsync(s => s.AddMediaToFavoriteAsync(1, 1));
            FluentAvalonia.Core.FAUISettings.SetAnimationsEnabledAtAppLevel(false);
            var window = root.GetRequiredService<WindowManager>().OpenMediaDetail(1);
            try
            {
                var page = Assert.IsType<MediaDetailViewModel>(window.DataContext);
                await WaitUntilAsync(() => page.MediaTitle.Length > 0 && !page.IsLoading, ct);
                var others = page.FavoritePills.Count - (added ? 0 : 1);
                page.EnterEditCommand.Execute(null);
                page.MediaTitle = "第一次的标题";
                if (here) await page.ApplyFavoritesAsync([.. (await media.LoadEditAsync(1))!.Draft.Favorites.Where(f => f.Id != 1)]); // 选择框的结果
                else await favorites.RunAsync(s => added ? s.AddMediaToFavoriteAsync(1, 1) : s.RemoveMediaFromFavoriteAsync(1, 1));

                pause.Armed = true;
                var save = page.SaveCommand.ExecuteAsync(null);
                await pause.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                page.EditingSummaryTranslated = "迟到的译文";
                pause.Release.TrySetResult();
                await save.WaitAsync(ct);
                pause.Armed = false;
                Assert.Contains("再保存一次", page.SaveError);
                Assert.Equal(others + (added ? 1 : 0), page.FavoritePills.Count);

                await page.SaveCommand.ExecuteAsync(null);
                Assert.Null(page.SaveError);
                var stored = (await media.LoadEditAsync(1))!.Draft;
                Assert.Equal(("第一次的标题", "迟到的译文", added), (stored.Title, stored.SummaryTranslated, stored.Favorites.Any(f => f.Id == 1)));
                Assert.Equal(others + (added ? 1 : 0), stored.Favorites.Count);
            }
            finally
            {
                pause.Release.TrySetResult();
                pause.Armed = false;
                root.GetRequiredService<WindowManager>().CloseAll();
            }
        }, services => services.ConfigureDbContext<MediaDbContext>(options => options.AddInterceptors(pause),
            ServiceLifetime.Singleton));
    }

    [Fact]
    public Task CloseDetailWhileCommitting_ReopensTheCompletedWrite()
    {
        var pause = new PauseCommit();
        return RunDesktopAsync(async (root, _, ct) =>
        {
            var manager = root.GetRequiredService<WindowManager>();
            var window = manager.OpenMediaDetail(1);
            var page = Assert.IsType<MediaDetailViewModel>(window.DataContext);
            while (page.IsLoading) await Task.Delay(10, ct);
            Assert.Null(page.LoadError);
            var previous = page.MediaTitle;
            page.EnterEditCommand.Execute(null);
            page.MediaTitle = "关窗前提交";
            pause.Armed = true;
            var save = page.SaveCommand.ExecuteAsync(null);
            try
            {
                await pause.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                window.Close();
                Assert.False(save.IsCompleted);
                Assert.True(window.IsVisible); // 写完之前还不知道结果，先不关
                await using var db = await root.GetRequiredService<IDbContextFactory<MediaDbContext>>().CreateDbContextAsync(ct);
                Assert.Equal(previous, await db.Medias.Where(m => m.Id == 1).Select(m => m.Title).SingleAsync(ct));
            }
            finally { pause.Release.TrySetResult(); }
            await save.WaitAsync(ct);
            Assert.Null(page.SaveError);
            await WaitUntilAsync(() => !window.IsVisible, ct);
            var reopened = manager.OpenMediaDetail(1);
            try
            {
                Assert.NotSame(window, reopened);
                var current = Assert.IsType<MediaDetailViewModel>(reopened.DataContext);
                while (current.IsLoading) await Task.Delay(10, ct);
                Assert.Null(current.LoadError);
                Assert.Equal("关窗前提交", current.MediaTitle);
            }
            finally { reopened.Close(); }
        }, services => services.ConfigureDbContext<MediaDbContext>(options => options.AddInterceptors(pause),
            ServiceLifetime.Singleton));
    }
}
