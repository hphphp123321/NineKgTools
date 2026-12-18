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
                var exit = shutdown.TryExitAsync(() => exits++);
                Assert.False(await shutdown.TryExitAsync(() => exits++));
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
                    Assert.True(await shutdown.TryExitAsync(() => exits++));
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
            var exit = shutdown.TryExitAsync(() => throw new InvalidOperationException("批量入库失败时必须留在应用中"));
            batch.SetResult(1);
            Assert.Equal(1, await pending.WaitAsync(ct));
            Assert.False(await exit.WaitAsync(ct));
            Assert.True(await shutdown.TryExitAsync(() => { }));
        });

    [Fact]
    public Task ExitWaitsForEveryWindowAndRejectsNewWrites() =>
        RunDesktopAsync(async (root, _, ct) =>
        {
            var shutdown = root.GetRequiredService<DesktopShutdown>();
            var first = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var second = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var a = shutdown.SaveAsync(() => first.Task);
            var b = shutdown.SaveAsync(() => second.Task);
            var exited = false;
            var exit = shutdown.TryExitAsync(() => exited = true);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                shutdown.SaveAsync<int>(() => throw new InvalidDataException("不应执行")));
            first.SetResult(1);
            Assert.Equal(1, await a.WaitAsync(ct));
            Assert.False(exit.IsCompleted);
            Assert.False(exited);
            second.SetResult(2);
            Assert.Equal(2, await b.WaitAsync(ct));
            Assert.True(await exit.WaitAsync(ct));
            Assert.True(exited);
        });
}
