using Avalonia.Controls;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Desktop.Services;
using NineKgTools.Desktop.ViewModels.Pages;
using Xunit;

namespace NineKgTools.Desktop.Tests;

public partial class DesktopLifetimeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ExitWhileCommitting_WaitsForCommitOrKeepsEditorOnFailure(bool fail)
    {
        var pause = new PauseCommit();
        return RunDesktopAsync(async (root, _, ct) =>
        {
            var shutdown = root.GetRequiredService<DesktopShutdown>();
            var manager = root.GetRequiredService<WindowManager>();
            var factory = root.GetRequiredService<IDbContextFactory<MediaDbContext>>();
            async Task<string> ReadTitleAsync()
            {
                await using var db = await factory.CreateDbContextAsync(ct);
                return await db.Medias.Where(m => m.Id == 1).Select(m => m.Title).SingleAsync(ct);
            }

            var window = manager.OpenMediaDetail(1);
            try
            {
                var page = Assert.IsType<MediaDetailViewModel>(window.DataContext);
                while (page.IsLoading) await Task.Delay(10, ct);
                var previous = await ReadTitleAsync();
                page.EnterEditCommand.Execute(null);
                page.MediaTitle = "退出前的修改";
                pause.Armed = true;
                var save = page.SaveCommand.ExecuteAsync(null);
                await pause.Entered.Task.WaitAsync(ct);

                var exits = 0;
                var exit = shutdown.ExitAsync(() => exits++);
                Assert.False(await shutdown.ExitAsync(() => exits++));
                Assert.False(exit.IsCompleted);
                Assert.Equal(0, exits);
                Assert.Equal(previous, await ReadTitleAsync());
                Assert.True(window.IsVisible);
                if (fail) pause.Release.TrySetException(new IOException("测试提交失败"));
                else pause.Release.TrySetResult();

                await save.WaitAsync(ct);
                Assert.Equal(!fail, await exit.WaitAsync(ct));
                if (fail)
                {
                    Assert.Equal(0, exits);
                    Assert.True(page.IsEditMode);
                    Assert.NotNull(page.SaveError);
                    Assert.Equal(previous, await ReadTitleAsync());
                    pause.Armed = false;
                    await page.SaveCommand.ExecuteAsync(null);
                    Assert.True(await shutdown.ExitAsync(() => exits++));
                }
                Assert.Null(page.SaveError);
                Assert.Equal(1, exits);
                Assert.Equal("退出前的修改", await ReadTitleAsync());
            }
            finally
            {
                pause.Release.TrySetResult();
                manager.CloseAll();
            }
        }, services => services.ConfigureDbContext<MediaDbContext>(options => options.AddInterceptors(pause),
            ServiceLifetime.Singleton));
    }

    [Fact]
    public Task PartialBatchFailure_CancelsThePendingExit() =>
        RunDesktopAsync(async (root, _, ct) =>
        {
            var shutdown = root.GetRequiredService<DesktopShutdown>();
            var batch = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = shutdown.SaveAsync(() => batch.Task, failed => failed == 0);
            var exit = shutdown.ExitAsync(() => throw new InvalidOperationException("批量入库失败时必须留在应用中"));
            batch.SetResult(1);
            Assert.Equal(1, await pending.WaitAsync(ct));
            Assert.False(await exit.WaitAsync(ct));
            Assert.True(await shutdown.ExitAsync(() => { }));
        });

    [Fact]
    public Task ExitWaitsForEveryWrite_IncludingOnesStartedMeanwhile() =>
        RunDesktopAsync(async (root, _, ct) =>
        {
            var shutdown = root.GetRequiredService<DesktopShutdown>();
            var first = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var second = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var a = shutdown.SaveAsync(() => first.Task);
            var b = shutdown.SaveAsync(() => second.Task);
            var exited = false;
            var exit = shutdown.ExitAsync(() => exited = true);
            var third = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var c = shutdown.SaveAsync(() => third.Task); // 窗口还开着，用户又保存了一次
            first.SetResult(1);
            Assert.Equal(1, await a.WaitAsync(ct));
            second.SetResult(2);
            Assert.Equal(2, await b.WaitAsync(ct));
            Assert.False(exit.IsCompleted);
            Assert.False(exited);
            third.SetResult(3);
            Assert.Equal(3, await c.WaitAsync(ct));
            Assert.True(await exit.WaitAsync(ct));
            Assert.True(exited);
        });

    /// <summary>写好之后 AI 服务一直没有答复，用户点了退出，窗口还开着，又接着改。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task EditsMadeWhileExitIsWaiting_AreNotLost(bool saved) =>
        RunWhileIndexingAsync(async (root, index, ct) =>
        {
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
                page.MediaTitle = "退出前保存的标题";
                index.Armed = true;
                await page.SaveCommand.ExecuteAsync(null);
                await index.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                var exits = 0;
                var exit = shutdown.ExitAsync(() => exits++);

                page.EnterEditCommand.Execute(null);
                page.MediaTitle = "等待期间接着改的标题";
                if (saved) await page.SaveCommand.ExecuteAsync(null); // 照常能保存
                Assert.Null(page.SaveError);
                Assert.Equal(0, exits);
                index.Release.TrySetException(new HttpRequestException("offline"));
                if (!saved)
                {
                    var asking = window.GetVisualDescendants().OfType<FAContentDialog>();
                    await WaitUntilAsync(() => asking.Any(d => d.IsHitTestVisible), ct);
                    asking.Single().Hide(FAContentDialogResult.Primary);
                }
                Assert.True(await exit.WaitAsync(TimeSpan.FromSeconds(10), ct));
                Assert.Equal((1, saved ? "等待期间接着改的标题" : "退出前保存的标题"), (exits, await TitleAsync(root)));
            }
            finally { main.Close(); }
        });
}
