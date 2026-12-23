using Avalonia.Controls;
using Avalonia.VisualTree;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Media;
using NineKgTools.Desktop.Services;
using NineKgTools.Desktop.ViewModels.Pages;
using NineKgTools.Desktop.Views.Dialogs;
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
                Assert.Equal(window, Assert.Single(manager.Unsaved));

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
            Assert.Empty(navigation.Unsaved);
            Assert.False(navigation.CanGoBack);
        });
}
