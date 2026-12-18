using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Tasks;
using NineKgTools.Core.Services.Cache;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Progress;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Tasks.ScheduledTasks;
using NineKgTools.Core.Services.Vectors;
using System.Net;
using System.Text.Json;

namespace NineKgTools.Tests.IntegrationTests.Library;

public class MediaVectorRecoveryTests : LibraryFixture
{
    private ScopedOperation<MediaService> Library => Root.GetRequiredService<ScopedOperation<MediaService>>();
    private ScopedOperation<MediaDbContext> Database => Root.GetRequiredService<ScopedOperation<MediaDbContext>>();
    private VectorService Vectors => Root.GetRequiredService<VectorService>();
    private int _requests;

    // 只替换网络端点。嵌入服务、缓存和 sqlite-vec 的读写均走生产路径。
    private async Task<WebApplication> StartAsync(Func<string, Task<float[]>> respond)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        app.MapPost("/v1/embeddings", async (JsonElement body) =>
        {
            Interlocked.Increment(ref _requests);
            var values = await respond(body.GetProperty("input").ToString());
            return Results.Json(new { data = new[] { new { index = 0, embedding = values } } });
        });
        await app.StartAsync();
        var ai = Root.GetRequiredService<Config>().Ai;
        ai.UseAi = true;
        ai.OpenAi.ApiKey = "local-test";
        ai.OpenAi.BaseDomain = app.Urls.Single();
        ai.Vector.Db.ConnectionString = $"Data Source={Path.Combine(Folder, "vectors.db")};Pooling=False";
        return app;
    }

    private static float[] Valid()
    {
        var values = new float[1536];
        values[0] = 1;
        return values;
    }

    private Task<TaskResult> SyncAsync(CancellationToken ct = default) =>
        Root.GetRequiredService<ScopedOperation<MediaVectorSyncTask>>().RunAsync(task =>
        {
            task.Parameters = new() { ["batch_size"] = "1" };
            var progress = Root.GetRequiredService<TaskProgressService>().CreateProgressReporter(task.TaskId, task.TaskName);
            return task.ExecuteAsync(progress, ct);
        });

    [Fact]
    public async Task FailedSaveOfVector_RebuildsMissingAndStaleRecordsWithoutReplayingImport()
    {
        var offline = true;
        await using var server = await StartAsync(_ => Task.FromResult(offline ? new float[1536] : Valid()));
        var album = Audio("track.mp3", "Old title", favorite: true);
        await SaveAsync(album);
        Assert.Equal(1, _requests);
        Assert.Null(await Vectors.GetMediaVectorByMediaIdAsync(album.Id));
        var time = await Database.RunAsync(db => db.MediaFavorites.Select(f => f.CreatedTime).SingleAsync());
        var failed = await SyncAsync();
        Assert.False(failed.Success);
        Assert.Equal(1, failed.FailedItems);
        offline = false;
        var inserted = await SyncAsync();
        Assert.True(inserted.Success, inserted.Message);
        Assert.Equal(1, inserted.ProcessedItems);
        var initial = await Vectors.GetMediaVectorByMediaIdAsync(album.Id);
        Assert.Equal("Old title", initial!.MediaTitle);
        Assert.Equal(1f, initial.Embedding!.Value.Span[0]);

        offline = true;
        var edit = (await Library.LoadEditAsync(album.Id))!;
        edit.Draft.Title = "Changed title";
        var saved = await Library.SaveEditAsync(edit);
        Assert.Equal("Old title", (await Vectors.GetMediaVectorByMediaIdAsync(album.Id))!.MediaTitle);
        offline = false;
        Assert.Equal(1, (await SyncAsync()).ProcessedItems);
        var updated = await Vectors.GetMediaVectorByMediaIdAsync(album.Id);
        Assert.Equal("Changed title", updated!.MediaTitle);
        Assert.Equal($"media_{album.Id}", updated.Id);

        var before = _requests;
        Assert.Equal(0, (await SyncAsync()).ProcessedItems);
        saved.Draft.Rating = 4;
        await Library.SaveEditAsync(saved);
        Assert.Equal(4, (await Vectors.GetMediaVectorByMediaIdAsync(album.Id))!.Rating);
        Assert.Equal(before, _requests);
        Assert.Equal(time, await Database.RunAsync(db => db.MediaFavorites.Select(f => f.CreatedTime).SingleAsync()));
        Assert.Equal(1, await Database.RunAsync(db => db.Medias.CountAsync()));
        Assert.Equal(1, await Database.RunAsync(db => db.MediaSources.CountAsync()));
        Assert.Equal(0, Website.Calls);
    }

    [Fact]
    public async Task ExistingZeroVectorAndCacheOnlyImport_AreRepairedBySyncInSeparateBatches()
    {
        await using var server = await StartAsync(_ => Task.FromResult(Valid()));
        var album = Audio("track.mp3", "First");
        await SaveAsync(album);
        var record = (await Vectors.GetMediaVectorByMediaIdAsync(album.Id))!;
        record.Embedding = new float[1536];
        await Vectors.UpdateMediaVectorAsync(record);

        SeedCache(AudioWork("Second", "123"));
        var second = await Root.GetRequiredService<ScopedOperation<FilesService>>().RunAsync(async files =>
        {
            var preview = await files.IdentifyForPreviewAsync(Source("second.mp3").FullPath, new IdentificationOptions
            {
                PreferredWebsite = Website.Definition.Name, WebsiteSpecificId = "123", Strategy = IdentificationStrategy.CacheOnly
            });
            return await files.CommitAsync(preview.Draft!);
        });
        Assert.Equal(1, _requests);
        Assert.Null(await Vectors.GetMediaVectorByMediaIdAsync(second));
        var result = await SyncAsync();
        Assert.True(result.Success);
        Assert.Equal(2, result.ProcessedItems);
        Assert.Equal(1f, (await Vectors.GetMediaVectorByMediaIdAsync(album.Id))!.Embedding!.Value.Span[0]);
        Assert.Equal("Second", (await Vectors.GetMediaVectorByMediaIdAsync(second))!.MediaTitle);
        var change = await Library.BeginConversionAsync((await Library.LoadEditAsync(album.Id))!);
        await Library.ConfirmConversionAsync(change.Preview(StaticCategories.OtherGame.Id));
        Assert.Equal("Game", (await Vectors.GetMediaVectorByMediaIdAsync(album.Id))!.MediaType);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SyncAsync(new CancellationToken(true)));
    }

    [Fact]
    public async Task FailedDelete_KeepsTheVectorUntilTheMediaIsActuallyRemoved()
    {
        await using var server = await StartAsync(_ => Task.FromResult(Valid()));
        var album = Audio("keep.mp3", "Keep");
        await SaveAsync(album);
        await Database.RunAsync(db => db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER reject BEFORE DELETE ON Medias
            BEGIN SELECT RAISE(ABORT, 'simulated failure'); END
            """));
        await Assert.ThrowsAsync<DbUpdateException>(() => Library.RunAsync(m => m.RemoveMediaAsync(album.Id)));
        Assert.NotNull(await Library.LoadEditAsync(album.Id));
        Assert.NotNull(await Vectors.GetMediaVectorByMediaIdAsync(album.Id));
        await Database.RunAsync(db => db.Database.ExecuteSqlRawAsync("DROP TRIGGER reject"));
        await Library.RunAsync(m => m.RemoveMediaAsync(album.Id));
        Assert.Null(await Vectors.GetMediaVectorByMediaIdAsync(album.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DelayedEmbedding_CannotOverwriteNewerTitleOrReviveDeletedMedia(bool delete)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = await StartAsync(async text =>
        {
            if (text.Contains("Slow title"))
            {
                started.TrySetResult();
                await resume.Task.WaitAsync(TimeSpan.FromSeconds(20));
            }
            return Valid();
        });
        var album = Audio("song.mp3", "Original");
        await SaveAsync(album);
        var edit = (await Library.LoadEditAsync(album.Id))!;
        edit.Draft.Title = "Slow title";
        var slow = Library.SaveEditAsync(edit);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (delete) await Library.RunAsync(m => m.RemoveMediaAsync(album.Id));
            else
            {
                var newer = (await Library.LoadEditAsync(album.Id))!;
                newer.Draft.Title = "Latest title";
                await Library.SaveEditAsync(newer);
            }
        }
        finally { resume.TrySetResult(); }
        await slow;
        var record = await Vectors.GetMediaVectorByMediaIdAsync(album.Id);
        if (delete) Assert.Null(record);
        else Assert.Equal("Latest title", record!.MediaTitle);
    }
}
