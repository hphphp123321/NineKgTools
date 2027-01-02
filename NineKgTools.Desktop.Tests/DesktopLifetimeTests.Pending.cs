using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Tasks;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Progress;
using NineKgTools.Core.Services.Source;
using NineKgTools.Desktop.Services;
using NineKgTools.Desktop.ViewModels.Pages;
using NineKgTools.Desktop.Views.Pages;
using NineKgTools.Web.Tests;
using Xunit;

namespace NineKgTools.Desktop.Tests;

public partial class DesktopLifetimeTests
{
    [Theory]
    [InlineData(true)] // 后台识别有进展时的更新
    [InlineData(false)] // 用户刚处理完另一项，列表正在刷新
    public Task PendingPage_OvertakenUpdateDoesNotBringBackHandledRows(bool quiet)
    {
        var inbox = new PauseInbox();
        return RunDesktopAsync(async (root, _, ct) =>
        {
            var page = root.GetRequiredService<PendingMediaViewModel>();
            await page.OnEnterAsync();
            try
            {
                var progress = root.GetRequiredService<TaskProgressService>();
                progress.CreateProgressReporter("work", "识别", taskType: TaskType.SingleSourceIdentification);
                await progress.FinishAsync(TaskResult.CreateSuccess("work", "识别", taskType: TaskType.SingleSourceIdentification));
                inbox.Armed = true;
                var update = quiet ? page.FollowActivityAsync() : page.RefreshCommand.ExecuteAsync(null);
                await inbox.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

                // 已经读出旧的来源，用户这时处理掉一项，列表又刷新一次。
                var removed = page.PendingIdentifyItems[0].SourceId;
                await root.GetRequiredService<ScopedOperation<SourceService>>().RunAsync(s => s.RemoveUnidentifiedAsync(removed));
                await page.RefreshCommand.ExecuteAsync(null);
                if (quiet) Assert.Equal(3, page.PendingIdentifyCount);
                inbox.Release.SetResult();
                await update;
                Assert.Equal(3, page.PendingIdentifyCount);
                Assert.DoesNotContain(page.PendingIdentifyItems, row => row.SourceId == removed);
            }
            finally { await page.OnLeaveAsync(); }
        }, services => services.ConfigureDbContext<MediaDbContext>(options => options.AddInterceptors(inbox)));
    }

    [Fact]
    public Task PendingPage_ExplainsOutagesRetriesThemAndFollowsTheResult() =>
        RunDesktopAsync(async (root, folder, ct) =>
        {
            var factory = root.GetRequiredService<IDbContextFactory<MediaDbContext>>();
            var failed = new List<int>();
            await using (var db = await factory.CreateDbContextAsync(ct))
            {
                foreach (var source in await db.MediaSources.Where(s => !s.Identified).OrderBy(s => s.Id).Take(2).ToListAsync(ct))
                {
                    source.FullPath = Path.Combine(folder, $"offline-{source.Id}.mp3");
                    await File.WriteAllTextAsync(source.FullPath, "test", ct);
                    source.SiteFailures = [new("DLsite", SiteProblem.Unreachable), new("Steam", SiteProblem.Unreachable)];
                    failed.Add(source.Id);
                }
                await db.SaveChangesAsync(ct);
            }

            FluentAvalonia.Core.FAUISettings.SetAnimationsEnabledAtAppLevel(false);
            var navigation = root.GetRequiredService<NavigationService>();
            await navigation.NavigateAsRootAsync(typeof(PendingMediaViewModel));
            var page = Assert.IsType<PendingMediaViewModel>(navigation.CurrentPage);
            var window = new Window { Content = new PendingMediaPage { DataContext = page }, Width = 1140, Height = 780 };
            window.Show();
            try
            {
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background, ct);
                string[] Texts() => window.GetVisualDescendants().OfType<TextBlock>()
                    .Where(t => t.IsEffectivelyVisible && t.Text != null).Select(t => t.Text!).ToArray();
                Assert.Contains("2 个作品没能识别", Texts());
                Assert.Contains(Texts(), t => t.StartsWith("连不上 DLsite、Steam，请检查网络或代理。"));
                Assert.Equal(2, Texts().Count(t => t == "连不上 DLsite、Steam"));
                Assert.Equal(2, Texts().Count(t => t == "没有匹配结果"));

                await page.RetryFailedCommand.ExecuteAsync(null);
                Assert.Equal(2, page.LastBatch!.Succeeded);
                Assert.False(page.HasOutage);
                Assert.Equal(failed, page.PendingIdentifyItems.Where(r => r.ReasonText == "正在重新识别").Select(r => r.SourceId).Order());
                Assert.StartsWith("正在识别，还有 2 个作品", page.ActivityText);

                // 其中一部识别完了，另一部仍然连不上：列表自己更新，勾选的行还在。
                page.PendingIdentifyItems.Single(r => r.SourceId == failed[1]).IsSelected = true;
                await using (var db = await factory.CreateDbContextAsync(ct))
                    await db.MediaSources.Where(s => s.Id == failed[0]).ExecuteDeleteAsync(ct);
                var progress = root.GetRequiredService<TaskProgressService>();
                foreach (var task in progress.GetAllActiveProgress().ToArray())
                    await progress.FinishAsync(TaskResult.CreateSuccess(task.TaskId, task.TaskName));
                await page.FollowActivityAsync();
                Assert.Null(page.ActivityText);
                Assert.Equal(3, page.PendingIdentifyCount);
                Assert.Equal(failed[1], Assert.Single(page.Outages).SourceId);
                Assert.Equal(1, page.SelectedCount);

                await page.OpenProxySettingsCommand.ExecuteAsync(null);
                var settings = Assert.IsType<SettingsViewModel>(navigation.CurrentPage);
                Assert.True(settings.IsGroupApplication);
                var proxy = root.GetRequiredService<Config>().App.Proxy;
                settings.ProxyAddress = "127.0.0.1:7890";
                Assert.True(settings.HasProxyAddressError);
                Assert.Null(proxy.ProxyAddr);
                settings.ProxyAddress = " http://127.0.0.1:7890 ";
                Assert.False(settings.HasProxyAddressError);
                Assert.Equal("http://127.0.0.1:7890", proxy.ProxyAddr);
                settings.ProxyAddress = "";
                Assert.Null(proxy.ProxyAddr);
            }
            finally { window.Close(); }
        });
}
