using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Tags;
using NineKgTools.Core.Models.Tasks;
using NineKgTools.Core.Models.Vectors;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Progress;
using NineKgTools.Core.Services.Tags;
using NineKgTools.Core.Services.Tasks.Base;
using NineKgTools.Core.Services.Tasks.ScheduledTasks;
using NineKgTools.Core.Services.Vectors;

namespace NineKgTools.Tests.IntegrationTests.Library;

public class VectorCleanupTests : VectorLibraryFixture
{
    private VectorService Store => Root.GetRequiredService<VectorService>();
    private ScopedOperation<MediaDbContext> Database => Root.GetRequiredService<ScopedOperation<MediaDbContext>>();

    private Task<TaskResult> RunAsync<T>(object? cleanup = null, string? type = null, CancellationToken ct = default)
        where T : ScheduledTaskBase =>
        Root.GetRequiredService<ScopedOperation<T>>().RunAsync(task =>
        {
            task.Parameters = new() { ["batch_size"] = "1" };
            if (cleanup != null) task.Parameters["cleanup_orphans"] = cleanup;
            if (type != null) task.Parameters["media_type"] = type;
            var progress = Root.GetRequiredService<TaskProgressService>().CreateProgressReporter(task.TaskId, task.TaskName);
            return task.ExecuteAsync(progress, ct);
        });

    private Task<bool> AddMediaAsync(int id, string? key = null) =>
        Store.PublishMediaAsync(new MediaVector
        {
            Id = key ?? $"media_{id}", MediaId = id, MediaTitle = "Lost", MediaType = "Audio",
            Text = "Lost", Embedding = Valid()
        }, () => Task.FromResult(true), CancellationToken.None);

    private Task<bool> AddTagAsync(int id, string? key = null) =>
        Store.PublishTagAsync(new TagVector
        {
            Id = key ?? $"tag_{id}", TagId = id, Text = "Lost", Embedding = Valid()
        }, () => Task.FromResult(true), CancellationToken.None);

    [Fact]
    public async Task FullMediaSync_OnlyDeletesVerifiedOrphansWhenRequested()
    {
        await using var server = await StartAsync((_, _) => Task.FromResult(Valid()));
        var album = Audio("current.mp3", "Current");
        await SaveAsync(album);
        foreach (int id in new[] { 20, 21, 22 }) await AddMediaAsync(id);
        await AddMediaAsync(23, "media_24");
        await AddTagAsync(25);
        Assert.True((await RunAsync<MediaVectorSyncTask>()).Success);
        Assert.True((await RunAsync<MediaVectorSyncTask>(false)).Success);
        Assert.NotNull(await Store.GetMediaVectorByMediaIdAsync(20));
        var result = await RunAsync<MediaVectorSyncTask>("true");
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Null(await Store.GetMediaVectorByMediaIdAsync(20));
        Assert.Null(await Store.GetMediaVectorByMediaIdAsync(21));
        Assert.Null(await Store.GetMediaVectorByMediaIdAsync(22));
        Assert.NotNull(await Store.GetMediaVectorByMediaIdAsync(24));
        Assert.NotNull(await Store.GetMediaVectorByMediaIdAsync(album.Id));
        Assert.NotNull(await Store.GetTagAsync(25, default));
        Assert.Contains("清理 3", result.Message);
        Assert.Equal(3, result.ProcessedItems);
        Assert.Equal(0, (await RunAsync<MediaVectorSyncTask>(true)).ProcessedItems);
        Assert.Equal(1, Requests);
    }

    [Fact]
    public async Task FullTagSync_LeavesLiveTagsAndUnrecognizedKeysIntact()
    {
        await using var server = await StartAsync((_, _) => Task.FromResult(Valid()));
        var tags = Root.GetRequiredService<ScopedOperation<TagService>>();
        var group = await tags.RunAsync(s => s.AddTopTagAsync(new TopTag { Name = "Group" }));
        var tag = await tags.RunAsync(s => s.AddTagAsync(new Tag { Name = "Stars", TopTag = group }));
        await AddTagAsync(20);
        await AddTagAsync(21);
        await AddTagAsync(22, "custom");
        await AddMediaAsync(23);
        Assert.True((await RunAsync<TagVectorSyncTask>()).Success);
        Assert.NotNull(await Store.GetTagAsync(20, default));
        var result = await RunAsync<TagVectorSyncTask>(true);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Null(await Store.GetTagAsync(20, default));
        Assert.Null(await Store.GetTagAsync(21, default));
        Assert.NotNull(await Store.GetTagAsync(tag.Id, default));
        Assert.Contains(await Store.SearchTagsAsync(Valid()), hit => hit.Record.Id == "custom");
        Assert.NotNull(await Store.GetMediaVectorByMediaIdAsync(23));
        Assert.Contains("清理 2", result.Message);
        Assert.Equal(2, result.ProcessedItems);
        Assert.Equal(0, (await RunAsync<TagVectorSyncTask>(true)).ProcessedItems);
    }

    [Fact]
    public async Task NewOwnerCommittedAfterCandidateScan_IsRecheckedBeforeDeletion()
    {
        await using var server = await StartAsync((_, _) => Task.FromResult(Valid()));
        await AddMediaAsync(1);
        var album = Audio("restored.mp3", "Restored");
        var options = new DbContextOptionsBuilder<MediaDbContext>()
            .UseSqlite(Root.GetRequiredService<Config>().Database.GetConnectionString())
            .AddInterceptors(new BeforeGuard(() => SaveAsync(album))).Options;
        await using var cleaner = new MediaDbContext(options);
        Assert.Equal(0, await Store.CleanMediaAsync(cleaner, 1, default));
        Assert.Equal(1, album.Id);
        Assert.Equal("Restored", (await Store.GetMediaVectorByMediaIdAsync(album.Id))!.MediaTitle);
    }

    // 精确控制“初筛已结束、尚未开始复核事务”的时间点，避免依赖线程调度或延时。
    private sealed class BeforeGuard(Func<Task> restore) : DbTransactionInterceptor
    {
        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            await restore();
            return result;
        }
    }

    [Fact]
    public async Task UnreadableOwnerTable_IsNotAnEmptyLibrary()
    {
        await using var server = await StartAsync((_, _) => Task.FromResult(Valid()));
        await AddMediaAsync(20);
        await AddTagAsync(21);
        await Database.RunAsync(db => db.Database.ExecuteSqlRawAsync(
            "ALTER TABLE Medias RENAME TO OfflineMedias; ALTER TABLE Tags RENAME TO OfflineTags;"));
        Assert.False((await RunAsync<MediaVectorSyncTask>(true)).Success);
        Assert.False((await RunAsync<TagVectorSyncTask>(true)).Success);
        Assert.NotNull(await Store.GetMediaVectorByMediaIdAsync(20));
        Assert.NotNull(await Store.GetTagAsync(21, default));
    }

    [Fact]
    public async Task FailedSync_SkipsCleanupUntilACompleteRetry()
    {
        var offline = true;
        await using var server = await StartAsync((_, _) => Task.FromResult(offline ? new float[1536] : Valid()));
        var album = Audio("retry.mp3", "Retry");
        await SaveAsync(album);
        await AddMediaAsync(20);
        var failed = await RunAsync<MediaVectorSyncTask>(true);
        Assert.False(failed.Success);
        Assert.Contains("跳过清理", failed.ErrorMessage);
        Assert.NotNull(await Store.GetMediaVectorByMediaIdAsync(20));
        offline = false;
        var retry = await RunAsync<MediaVectorSyncTask>(true, "All");
        Assert.True(retry.Success, retry.ErrorMessage);
        Assert.Equal(2, retry.ProcessedItems);
        Assert.NotNull(await Store.GetMediaVectorByMediaIdAsync(album.Id));
        Assert.Null(await Store.GetMediaVectorByMediaIdAsync(20));
    }

    [Fact]
    public async Task CleanupDuringAnUncommittedDeletion_CannotRemoveTheVector()
    {
        await using var server = await StartAsync((_, _) => Task.FromResult(Valid()));
        var album = Audio("rollback.mp3", "Rollback");
        await SaveAsync(album);
        await Database.RunAsync(async db =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM Medias WHERE Id = {album.Id}");
            await Assert.ThrowsAsync<InvalidOperationException>(() => Store.CleanMediaAsync(db, 1, default));
            await transaction.RollbackAsync();
        });
        Assert.NotNull(await Store.GetMediaVectorByMediaIdAsync(album.Id));
    }

    [Fact]
    public async Task InvalidOptionsPartialSyncOrCancellation_CannotTriggerAFullPurge()
    {
        await using var server = await StartAsync((_, _) => Task.FromResult(Valid()));
        await AddMediaAsync(20);
        await AddTagAsync(20);
        Assert.False((await RunAsync<MediaVectorSyncTask>(true, "Audio")).Success);
        Assert.False((await RunAsync<TagVectorSyncTask>("invalid")).Success);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RunAsync<MediaVectorSyncTask>(true, ct: new CancellationToken(true)));
        Assert.NotNull(await Store.GetMediaVectorByMediaIdAsync(20));
        Assert.NotNull(await Store.GetTagAsync(20, default));
    }
}
