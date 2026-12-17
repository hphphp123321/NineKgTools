using System.Net;
using System.Net.Sockets;
using Microsoft.EntityFrameworkCore;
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
