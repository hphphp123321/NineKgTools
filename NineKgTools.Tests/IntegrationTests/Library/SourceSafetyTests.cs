using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Progress;
using NineKgTools.Core.Services.Tasks.ScheduledTasks;
using NineKgTools.Core.Services.Tasks;

namespace NineKgTools.Tests.IntegrationTests.Library;

public class SourceSafetyTests : LibraryFixture
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cleanup_PreservesLibraryAndFavoritesUntilExplicitRemoval(bool offline)
    {
        await SaveAsync(Audio("A.mp3", "Song", favorite: true));
        using (var scope = Root.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<FilesService>()
                .SavePendingAsync(new MediaDraft(Audio("B.mp3", "Other")));
        }

        var path = offline ? Folder : Path.Combine(Folder, "A.mp3");
        var missing = path + "-offline";
        if (offline) Directory.Move(path, missing);
        else File.Move(path, missing);
        using (var scope = Root.CreateScope())
        {
            var cleanup = scope.ServiceProvider.GetRequiredService<MediaCleanupTask>();
            var result = await Root.GetRequiredService<UnifiedTaskService>().ExecuteTaskImmediatelyAsync(cleanup);
            Assert.True(result.Success);
            Assert.Contains(offline ? "跳过 1" : "疑似缺失 1", result.Message);
        }
        if (offline) Directory.Move(missing, path);
        else File.Move(missing, path);
        using var verify = Root.CreateScope();
        var db = verify.ServiceProvider.GetRequiredService<MediaDbContext>();
        Assert.Single(await db.Medias.ToListAsync());
        Assert.Single(await db.MediaFavorites.ToListAsync());
        Assert.Single(await db.PendingIdentifications.ToListAsync());
        var recovered = await Root.GetRequiredService<UnifiedTaskService>()
            .ExecuteTaskImmediatelyAsync(verify.ServiceProvider.GetRequiredService<MediaCleanupTask>());
        Assert.Contains("疑似缺失 0", recovered.Message);

        await verify.ServiceProvider.GetRequiredService<FilesService>().RemoveMediaByPath(Path.Combine(Folder, "A.mp3"));
        Assert.False(await db.Medias.AnyAsync());
        Assert.Single(await db.PendingIdentifications.ToListAsync());
        Assert.True(File.Exists(Path.Combine(Folder, "A.mp3")));
    }

    [Fact]
    public async Task Cleanup_SourceInAnUnreadableSubfolder_IsSkippedRatherThanReportedMissing()
    {
        // Windows 的目录权限不是这套模型。
        if (OperatingSystem.IsWindows()) return;
        var folder = Directory.CreateDirectory(Path.Combine(Folder, "volume")).FullName;
        await SaveAsync(Audio(Path.Combine("volume", "A.mp3"), "Song"));
        // 监控目录里还有别的内容，目录本身是读得到的。
        Source("other.mp3");
        var mode = File.GetUnixFileMode(folder);
        try
        {
            File.SetUnixFileMode(folder, UnixFileMode.None);
            // 特权进程（root）不受目录权限限制，无法模拟这种情形。
            if (File.Exists(Path.Combine(folder, "A.mp3"))) return;
            using var scope = Root.CreateScope();
            var result = await Root.GetRequiredService<UnifiedTaskService>()
                .ExecuteTaskImmediatelyAsync(scope.ServiceProvider.GetRequiredService<MediaCleanupTask>());
            Assert.True(result.Success);
            Assert.Contains("疑似缺失 0，跳过 1", result.Message);
        }
        finally
        {
            File.SetUnixFileMode(folder, mode);
        }
    }

    [Fact]
    public async Task Cleanup_SourceOnAnOfflineVolumeInsideTheWatchFolder_IsSkippedRatherThanReportedMissing()
    {
        var mount = Directory.CreateDirectory(Path.Combine(Folder, "volume")).FullName;
        await SaveAsync(Audio(Path.Combine("volume", "A.mp3"), "Song"));
        // 监控目录里还有别的内容，目录本身是读得到的。
        Source("other.mp3");
        // 单独挂载的存储离线后，挂载点只剩一个空目录。
        var detached = Folder + "-detached";
        Directory.Move(mount, detached);
        Directory.CreateDirectory(mount);
        try
        {
            using var scope = Root.CreateScope();
            var result = await Root.GetRequiredService<UnifiedTaskService>()
                .ExecuteTaskImmediatelyAsync(scope.ServiceProvider.GetRequiredService<MediaCleanupTask>());
            Assert.True(result.Success);
            Assert.Contains("疑似缺失 0，跳过 1", result.Message);
        }
        finally
        {
            Directory.Delete(mount);
            Directory.Move(detached, mount);
        }
    }

    [Fact]
    public async Task Watcher_DeleteEventOnlyReportsMissingFile()
    {
        var media = Audio("A.mp3", "Song", favorite: true);
        await SaveAsync(media);
        var monitor = Root.GetRequiredService<MonitorService>();
        var progress = Root.GetRequiredService<TaskProgressService>();
        const string taskId = "watch";
        Assert.True(await monitor.StartAsync(Folder, taskId, null));
        try
        {
            File.Delete(media.Source!.FullPath);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (progress.GetProgress(taskId)?.CurrentMessage?.Contains("保留") != true)
                await Task.Delay(20, timeout.Token);

            using var scope = Root.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MediaDbContext>();
            Assert.Equal(media.Id, (await db.MediaFavorites.SingleAsync()).MediaBaseId);
            Assert.Single(await db.MediaSources.ToListAsync());
        }
        finally
        {
            await monitor.StopAsync(Folder);
        }
    }
}
