using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SkiaSharp;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Images;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Tasks;
using NineKgTools.Core.Services.Tasks.IdentificationTasks;

namespace NineKgTools.Tests.IntegrationTests.Library;

public class ImageRecoveryTests : LibraryFixture
{
    private ScopedOperation<ImageService> Images => Root.GetRequiredService<ScopedOperation<ImageService>>();
    private ScopedOperation<MediaDbContext> Database => Root.GetRequiredService<ScopedOperation<MediaDbContext>>();
    private ScopedOperation<MediaService> Media => Root.GetRequiredService<ScopedOperation<MediaService>>();

    private static Image Photo(byte value, string name) =>
        new([value, 2, 3], name) { Width = 1, Height = 1 };

    private async Task<byte[]> ReadAsync(string name)
    {
        await using var stream = await Images.RunAsync(s => s.GetImageByNameAsync(name));
        Assert.NotNull(stream);
        using var data = new MemoryStream();
        await stream.CopyToAsync(data);
        return data.ToArray();
    }

    private static byte[] Encode(SKEncodedImageFormat format)
    {
        using var bitmap = new SKBitmap(47, 29);
        bitmap.Erase(SKColors.Teal);
        using var data = bitmap.Encode(format, 90);
        return data.ToArray();
    }

    [Theory]
    [InlineData(SKEncodedImageFormat.Jpeg)]
    [InlineData(SKEncodedImageFormat.Png)]
    [InlineData(SKEncodedImageFormat.Webp)]
    public async Task ImageHeader_ComesFromContentAndSurvivesCacheRebuild(SKEncodedImageFormat format)
    {
        var bytes = Encode(format);
        var image = await Images.RunAsync(s => s.SaveUploadAsync(new Image(bytes, "misleading.gif"), default));
        Assert.Equal((47, 29), (image.Width, image.Height));
        Assert.Equal(Image.CalculateHash(bytes), image.Hash);
        File.Delete(image.File!.FullName);
        Assert.Equal(bytes, await ReadAsync(image.Name));
        var row = await Database.RunAsync(db => db.Images.SingleAsync(i => i.Id == image.Id));
        Assert.Equal((47, 29), (row.Width, row.Height));
        Assert.Equal(bytes, row.Content);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(row.File!.FullName));
    }

    [Theory]
    [InlineData("R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw==")]
    [InlineData("Qk06AAAAAAAAADYAAAAoAAAAAQAAAAEAAAABABgAAAAAAAQAAAAAAAAAAAAAAAAAAAAAAAAA/wAAAA==")]
    public async Task GifAndBmp_StoreDimensionsFromHeaders(string encoded)
    {
        var bytes = Convert.FromBase64String(encoded);
        var image = await Images.RunAsync(s => s.SaveUploadAsync(new Image(bytes), default));
        Assert.Equal((1, 1), (image.Width, image.Height));
        Assert.Equal(bytes, await ReadAsync(image.Name));
    }

    [Fact]
    public async Task LocalPoster_RecordsDimensionsEvenWhenOriginalFileIsAlreadyReadable()
    {
        var path = Path.Combine(Folder, "poster.jpg");
        var bytes = Encode(SKEncodedImageFormat.Jpeg);
        await File.WriteAllBytesAsync(path, bytes);
        var album = Audio("original.mp3", "Local dimensions");
        album.Poster = new Image(new FileInfo(path));
        await SaveAsync(album);

        var stored = (await Media.LoadEditAsync(album.Id))!.Draft.Poster!;
        Assert.Equal((47, 29), (stored.Width, stored.Height));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        Assert.Equal(bytes, await ReadAsync(stored.Name));
    }

    [Fact]
    public async Task ReusedPoster_FillsMissingDimensionsOnTheExistingRow()
    {
        var bytes = Encode(SKEncodedImageFormat.Png);
        var saved = await Images.RunAsync(s => s.SaveUploadAsync(new Image(bytes, "first.png"), default));
        await Database.RunAsync(db => db.Images.Where(i => i.Id == saved.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(i => i.Width, 0).SetProperty(i => i.Height, 0)));

        var reused = await Images.RunAsync(s => s.SaveUploadAsync(new Image(bytes, "second.png"), default));
        Assert.Equal(saved.Id, reused.Id);
        var row = await Database.RunAsync(db => db.Images.SingleAsync(i => i.Hash == saved.Hash));
        Assert.Equal((47, 29), (row.Width, row.Height));
        Assert.Equal(bytes, await ReadAsync(row.Name));
    }

    [Fact]
    public async Task UnrecognizedHeader_PreservesOriginalWithoutInventingDimensions()
    {
        byte[] bytes = [137, 80, 78, 71, 13, 10, 26, 10];
        var image = await Images.RunAsync(s => s.SaveUploadAsync(new Image(bytes, "partial.png"), default));
        Assert.Equal((0, 0), (image.Width, image.Height));
        Assert.Equal(bytes, await ReadAsync(image.Name));
    }

    [Fact]
    public async Task RemotePoster_StoresDimensionsAndCanBeReadOffline()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        var bytes = Encode(SKEncodedImageFormat.Webp);
        app.MapGet("/cover", () => Results.Bytes(bytes, "image/webp"));
        await app.StartAsync();
        var image = new Image(new Uri(app.Urls.Single() + "/cover")) { Name = "remote" };
        await Database.RunAsync(async db =>
        {
            db.Images.Add(image);
            await db.SaveChangesAsync();
        });

        Assert.Equal(bytes, await ReadAsync(image.Name));
        await app.StopAsync();
        var saved = await Database.RunAsync(db => db.Images.SingleAsync(i => i.Id == image.Id));
        Assert.Equal((47, 29), (saved.Width, saved.Height));
        Assert.Equal(Image.CalculateHash(bytes), saved.Hash);
        Assert.Null(saved.Content);
        Assert.Equal(bytes, await ReadAsync(image.Name));
    }

    private async Task RescanAsync(string path)
    {
        var task = new SingleSourceIdentificationTask(Root.GetRequiredService<IServiceScopeFactory>(), path,
            new IdentificationOptions { Strategy = IdentificationStrategy.CacheOnly });
        var result = await Root.GetRequiredService<UnifiedTaskService>().ExecuteTaskImmediatelyAsync(task);
        Assert.True(result.Success, result.ErrorMessage);
    }

    [Fact]
    public async Task UnwritableCache_StillServesBlobAndRescanRestoresOnlyMissingLocalFiles()
    {
        var config = Root.GetRequiredService<Config>();
        var cache = config.Cache.Path;
        var blocker = Path.Combine(Folder, "not-a-directory");
        await File.WriteAllTextAsync(blocker, "occupied");
        config.Cache.Path = blocker;
        var album = Audio("A.mp3", "Album", favorite: true);
        album.Poster = Photo(1, "poster.jpg");
        album.Pictures = [Photo(2, "art.jpg")];
        await SaveAsync(album);
        var stored = (await Media.LoadEditAsync(album.Id))!.Draft;
        Assert.Null(stored.Poster!.File);
        Assert.Equal(stored.Poster.Content, await ReadAsync(stored.Poster.Name));
        var time = await Database.RunAsync(db => db.MediaFavorites.Select(f => f.CreatedTime).SingleAsync());
        config.Cache.Path = cache;
        await RescanAsync(stored.Source!.FullPath);
        var repaired = (await Media.LoadEditAsync(album.Id))!.Draft;
        var picture = Assert.Single(repaired.Pictures);
        Assert.NotNull(picture.File);
        Assert.NotNull(repaired.Poster!.File);
        Assert.Equal(picture.Content, await File.ReadAllBytesAsync(picture.File.FullName));
        Assert.Equal(stored.Poster.Content, await File.ReadAllBytesAsync(repaired.Poster.File.FullName));
        var firstWrite = picture.File.LastWriteTimeUtc;
        await File.WriteAllBytesAsync(repaired.Poster.File.FullName, []);
        await RescanAsync(stored.Source.FullPath);
        Assert.Equal(stored.Poster.Content, await File.ReadAllBytesAsync(repaired.Poster.File.FullName));
        Assert.Equal(firstWrite, File.GetLastWriteTimeUtc(picture.File.FullName));
        Assert.Equal(time, await Database.RunAsync(db => db.MediaFavorites.Select(f => f.CreatedTime).SingleAsync()));
        Assert.Equal(1, await Database.RunAsync(db => db.Medias.CountAsync()));
        Assert.Equal(2, await Database.RunAsync(db => db.Images.CountAsync()));
        Assert.Equal("occupied", await File.ReadAllTextAsync(blocker));
        Assert.Equal(0, Website.Calls);
    }

    [Fact]
    public async Task FailedImageReference_DoesNotBlockOtherImagesOrSaveUnrelatedChanges()
    {
        await Database.RunAsync(db => db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER reject BEFORE UPDATE OF File ON Images WHEN NEW.Id = 1
            BEGIN SELECT RAISE(ABORT, 'simulated failure'); END
            """));
        var album = Audio("B.mp3", "Original");
        album.Poster = Photo(1, "cover.jpg");
        album.Pictures = [Photo(2, "gallery.jpg")];
        await SaveAsync(album);
        var rows = await Database.RunAsync(db => db.Images.OrderBy(i => i.Id).ToListAsync());
        Assert.Null(rows[0].File);
        Assert.True(rows[1].File?.Exists);
        Assert.Equal(rows[0].Content, await ReadAsync(rows[0].Name));
        await using (var scope = Root.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MediaDbContext>();
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER reject");
            (await db.Medias.SingleAsync()).Title = "Uncommitted";
            await scope.ServiceProvider.GetRequiredService<ImageService>().RestoreLocalImagesAsync(album.Id);
        }
        Assert.Equal("Original", (await Media.LoadEditAsync(album.Id))!.Draft.Title);
        var repaired = await Database.RunAsync(db => db.Images.SingleAsync(i => i.Id == rows[0].Id));
        Assert.True(repaired.File?.Exists);
        Assert.Equal(rows[0].Hash, repaired.Hash);
        Assert.Equal(2, await Database.RunAsync(db => db.Images.CountAsync()));
    }

    [Fact]
    public async Task CorruptFile_RepairedByConcurrentReadersAfterRename_WithoutChangingOriginalPath()
    {
        var album = Audio("C.mp3", "Original");
        album.Poster = Photo(9, "cover.jpg");
        await SaveAsync(album);
        var edit = (await Media.LoadEditAsync(album.Id))!;
        var poster = edit.Draft.Poster!;
        var path = poster.File!.FullName;
        edit.Draft.Title = "Renamed";
        await Media.SaveEditAsync(edit);
        await File.WriteAllBytesAsync(path, [6, 6, 6]);
        var reads = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => ReadAsync(poster.Name)));
        Assert.All(reads, data => Assert.Equal(poster.Content, data));
        Assert.Equal(poster.Content, await File.ReadAllBytesAsync(path));
        Assert.Empty(Directory.EnumerateFiles(poster.File.DirectoryName!, "*.tmp"));
        Assert.Equal(path, (await Media.LoadEditAsync(album.Id))!.Draft.Poster!.File!.FullName);
    }

    [Fact]
    public async Task ForcedRescan_DownloadsAMissingPosterFromItsRecordedAddress_OrdinaryRescanDoesNot()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        var bytes = Encode(SKEncodedImageFormat.Png);
        var requests = 0;
        app.MapGet("/cover", () =>
        {
            Interlocked.Increment(ref requests);
            return Results.Bytes(bytes, "image/png");
        });
        await app.StartAsync();
        var album = Audio("E.mp3", "Remote cover");
        await SaveAsync(album);
        var edit = (await Media.LoadEditAsync(album.Id))!;
        edit.Draft.Poster = new Image(new Uri(app.Urls.Single() + "/cover"));
        await Media.SaveEditAsync(edit);
        var path = album.Source!.FullPath;

        await RescanAsync(path);
        Assert.Equal(0, requests);
        Assert.Null((await Media.LoadEditAsync(album.Id))!.Draft.Poster!.File);

        // 用户要求忽略缓存重新扫描：作品资料不动，也不查询站点，只把缺失的图片按原地址补回来。
        var forced = new SingleSourceIdentificationTask(Root.GetRequiredService<IServiceScopeFactory>(), path,
            new IdentificationOptions { SkipCache = true });
        var result = await Root.GetRequiredService<UnifiedTaskService>().ExecuteTaskImmediatelyAsync(forced);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(1, requests);
        Assert.Equal(0, Website.Calls);
        var poster = (await Media.LoadEditAsync(album.Id))!.Draft.Poster!;
        Assert.Equal(bytes, await File.ReadAllBytesAsync(poster.File!.FullName));
        Assert.Equal((47, 29), (poster.Width, poster.Height));
        Assert.Equal("Remote cover", (await Media.LoadEditAsync(album.Id))!.Draft.Title);
    }

    [Fact]
    public async Task Rescan_DoesNotDownloadRemoteOnlyPosterOrReplaceOriginalFile()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var album = Audio("D.mp3", "Remote");
        await SaveAsync(album);
        var userFile = Path.Combine(Folder, "original.jpg");
        await File.WriteAllBytesAsync(userFile, [7, 7, 7]);
        var edit = (await Media.LoadEditAsync(album.Id))!;
        edit.Draft.Poster = new Image(new Uri($"http://{listener.LocalEndpoint}/remote.jpg"));
        edit.Draft.Pictures = [new Image(new FileInfo(userFile)) { Width = 1, Height = 1 }];
        await Media.SaveEditAsync(edit);
        await RescanAsync(album.Source!.FullPath);
        Assert.False(listener.Pending());
        var stored = (await Media.LoadEditAsync(album.Id))!.Draft;
        Assert.Null(stored.Poster!.File);
        Assert.Equal(userFile, Assert.Single(stored.Pictures).File!.FullName);
        Assert.Equal(new byte[] { 7, 7, 7 }, await File.ReadAllBytesAsync(userFile));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Images.RunAsync(s => s.RestoreLocalImagesAsync(album.Id, new CancellationToken(true))));
    }
}
