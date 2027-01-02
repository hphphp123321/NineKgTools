using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Services.Progress;
using NineKgTools.Core.Services.Tasks.ScheduledTasks;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Images;
using NineKgTools.Core.Services.Media;

namespace NineKgTools.Tests.IntegrationTests.Library;

public class ImageOwnershipTests : LibraryFixture
{
    private ScopedOperation<MediaDbContext> Database => Root.GetRequiredService<ScopedOperation<MediaDbContext>>();
    private ScopedOperation<MediaService> Library => Root.GetRequiredService<ScopedOperation<MediaService>>();
    private ScopedOperation<ImageService> Images => Root.GetRequiredService<ScopedOperation<ImageService>>();
    private string Cache => Path.Combine(Root.GetRequiredService<Config>().Cache.Path, "Images");

    private static Image Photo(byte value) => new([value, 2, 3], "cover.jpg") { Width = 1, Height = 1 };
    private Task CleanAsync() => Images.RunAsync(s => s.CleanAsync());

    [Fact]
    public async Task SameName_DistinctBytesSurviveReplacementAndCleanup()
    {
        var album = Audio("a.mp3", "A");
        album.Poster = Photo(1);
        album.Pictures = [Photo(2), Photo(3), Photo(2)];
        await SaveAsync(album);
        var edit = (await Library.LoadEditAsync(album.Id))!;
        var old = edit.Draft.Poster!;
        var before = edit.Draft.Pictures;
        Assert.Equal(2, before.Count);
        Assert.DoesNotContain(before, p => p.Id == old.Id);
        edit.Draft.Poster = Photo(4);
        edit.Draft.Pictures = [before[0], Photo(5)];
        await Library.SaveEditAsync(edit);
        await CleanAsync();
        var current = (await Library.LoadEditAsync(album.Id))!.Draft;
        Assert.NotEqual(old.Name, current.Poster!.Name);
        Assert.Equal(Photo(4).Content, current.Poster.Content);
        Assert.Contains(current.Pictures, p => p.Id == before[0].Id);
        Assert.Contains(current.Pictures, p => p.Hash == Photo(5).Hash);
        Assert.Equal(3, await Database.RunAsync(db => db.Images.CountAsync()));
        Assert.False(File.Exists(old.File!.FullName));
        Assert.False(File.Exists(before[1].File!.FullName));
    }

    [Fact]
    public async Task MatchingHashWithNoUsableCopy_ReuploadRestoresAllOwners()
    {
        var album = Audio("lost.mp3", "Lost");
        album.Poster = Photo(4);
        await SaveAsync(album);
        var old = (await Library.LoadEditAsync(album.Id))!.Draft.Poster!;
        File.Move(old.File!.FullName, old.File.FullName + ".offline");
        await Database.RunAsync(db => db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE Images SET Content = NULL WHERE Id = {old.Id}"));
        var upload = await Images.RunAsync(s => s.SaveUploadAsync(Photo(4), CancellationToken.None));
        Assert.Equal(old.Id, upload.Id);
        Assert.Equal(Photo(4).Content, upload.Content);
        Assert.Equal(Photo(4).Content, await File.ReadAllBytesAsync(old.File.FullName));
        await using var stream = await Images.RunAsync(s => s.GetImageByNameAsync(old.Name));
        Assert.NotNull(stream);
    }

    [Fact]
    public async Task EditingContentWithAnOldIdAndHash_NeverChangesAnotherOwner()
    {
        var a = Audio("a.mp3", "A");
        var b = Audio("b.mp3", "B");
        a.Poster = Photo(1);
        b.Poster = Photo(1);
        await SaveAsync(a);
        await SaveAsync(b);
        var edit = (await Library.LoadEditAsync(a.Id))!;
        edit.Draft.Poster!.Content = Photo(2).Content;
        var changed = (await Library.SaveEditAsync(edit)).Draft.Poster!;
        var other = (await Library.LoadEditAsync(b.Id))!.Draft.Poster!;
        Assert.NotEqual(other.Id, changed.Id);
        Assert.EndsWith(".jpg", changed.Name);
        Assert.Equal(Photo(1).Content, await File.ReadAllBytesAsync(other.File!.FullName));
        Assert.Equal(Photo(2).Content, await File.ReadAllBytesAsync(changed.File!.FullName));
    }

    [Fact]
    public async Task DifferentRemoteSources_WithSameBasenameAreNotMerged()
    {
        var album = Audio("urls.mp3", "URLs");
        await SaveAsync(album);
        var edit = (await Library.LoadEditAsync(album.Id))!;
        edit.Draft.Poster = new Image(new Uri("https://example.invalid/one/a.png"));
        edit.Draft.Pictures = [new Image(new Uri("https://example.invalid/two/a.png")),
            new Image(new Uri("https://example.invalid/three/a.png"))];
        var saved = await Library.SaveEditAsync(edit);
        Assert.Equal(2, saved.Draft.Pictures.Count);
        Assert.DoesNotContain(saved.Draft.Pictures, p => p.Id == saved.Draft.Poster!.Id);
        Assert.All(saved.Draft.Pictures, p => Assert.EndsWith(".png", p.Name));
    }

    [Fact]
    public async Task IdenticalBytes_CanBeSharedAcrossPostersAndAvatars_WithoutOwningAGallery()
    {
        var a = Audio("a.mp3", "A");
        var b = Audio("b.mp3", "B");
        a.Poster = Photo(1);
        b.Poster = Photo(1);
        a.Pictures = [Photo(1)];
        await SaveAsync(a);
        await SaveAsync(b);
        var poster = (await Library.LoadEditAsync(b.Id))!.Draft.Poster!;
        var original = (await Library.LoadEditAsync(a.Id))!.Draft;
        Assert.Equal(original.Poster!.Id, poster.Id);
        Assert.NotEqual(Assert.Single(original.Pictures).Id, poster.Id);
        var people = Root.GetRequiredService<ScopedOperation<CreatorService>>();
        var creator = await people.RunAsync(s => s.AddOrUpdateCreator(new Creator { Name = "Person", Types = [], Avatar = Photo(1) }));
        var circle = await people.RunAsync(s => s.AddOrUpdateCircle(new Circle { Name = "Circle", Avatar = Photo(1) }));
        Assert.Equal(poster.Id, creator.Avatar!.Id);
        Assert.Equal(poster.Id, circle.Avatar!.Id);

        await Library.RunAsync(s => s.RemoveMediaAsync(a.Id));
        await Library.RunAsync(s => s.RemoveMediaAsync(b.Id));
        await CleanAsync();
        Assert.True(File.Exists(poster.File!.FullName));
        Assert.Equal(poster.Id, await Database.RunAsync(db => db.Images.Select(i => i.Id).SingleAsync()));
        await people.RunAsync(s => s.FindAndUpdateCreatorAsync(new Creator { Name = "Person", Types = [], Avatar = Photo(9) }, creator));
        await CleanAsync();
        Assert.Equal(poster.Id, (await people.RunAsync(s => s.GetCircleAsync(circle.Id)))!.Avatar!.Id);
        Assert.Equal(Photo(9).Hash, (await people.RunAsync(s => s.GetCreatorAsync(creator.Id)))!.Avatar!.Hash);
    }

    [Fact]
    public async Task LegacyGalleryUsedAsAnotherPoster_SurvivesOwnerDeletion()
    {
        var a = Audio("a.mp3", "A");
        a.Pictures = [Photo(1)];
        await SaveAsync(a);
        var b = Audio("b.mp3", "B");
        await SaveAsync(b);
        var picture = Assert.Single((await Library.LoadEditAsync(a.Id))!.Draft.Pictures);
        await Database.RunAsync(db => db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE Medias SET PosterId = {picture.Id} WHERE Id = {b.Id}"));
        await Library.RunAsync(s => s.RemoveMediaAsync(a.Id));
        await CleanAsync();
        Assert.Equal(picture.Id, (await Library.LoadEditAsync(b.Id))!.Draft.Poster!.Id);
        Assert.Equal(picture.Content, await File.ReadAllBytesAsync(picture.File!.FullName));
    }

    [Fact]
    public async Task Cleanup_PreservesUserOriginalsAndUnknownFiles()
    {
        var original = Path.Combine(Folder, "photo.jpg");
        await File.WriteAllBytesAsync(original, [1, 2, 3]);
        var other = Path.Combine(Cache, "old", "other.jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(other)!);
        await File.WriteAllBytesAsync(other, [4, 5, 6]);
        await Database.RunAsync(async db =>
        {
            db.Images.Add(new Image(new FileInfo(original)) { Name = "unused.jpg" });
            await db.SaveChangesAsync();
        });
        await CleanAsync();
        Assert.True(File.Exists(original));
        Assert.True(File.Exists(other));
        Assert.False(await Database.RunAsync(db => db.Images.AnyAsync()));
    }

    [Fact]
    public async Task FailureAfterUnlinkingLoadedGallery_RollsBackTheWholeDeletion()
    {
        var album = Audio("rollback.mp3", "Rollback");
        album.Poster = Photo(1);
        album.Pictures = [Photo(2)];
        await SaveAsync(album);
        await Database.RunAsync(db => db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER reject BEFORE DELETE ON Medias
            BEGIN SELECT RAISE(ABORT, 'simulated failure'); END
            """));
        await Assert.ThrowsAsync<DbUpdateException>(() => Library.RunAsync(async service =>
        {
            var current = await service.GetMediaAsync(album.Id);
            Assert.Single(current!.Pictures);
            await service.RemoveMediaAsync(album.Id);
        }));
        await CleanAsync();
        var restored = (await Library.LoadEditAsync(album.Id))!.Draft;
        Assert.Equal(Photo(1).Content, restored.Poster!.Content);
        Assert.Equal(Photo(2).Content, Assert.Single(restored.Pictures).Content);
        Assert.True(File.Exists(restored.Poster.File!.FullName));
        Assert.True(File.Exists(restored.Pictures[0].File!.FullName));
    }

    [Fact]
    public async Task Rename_DoesNotCollapseExistingGalleryRowsWithMatchingBytes()
    {
        var album = Audio("gallery.mp3", "Gallery");
        album.Pictures = [Photo(1), Photo(2)];
        await SaveAsync(album);
        var pictures = (await Library.LoadEditAsync(album.Id))!.Draft.Pictures;
        var first = pictures[0];
        await Database.RunAsync(db => db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE Images SET Content = {first.Content}, Hash = {first.Hash}, File = {first.File!.FullName} WHERE Id = {pictures[1].Id}"));
        var edit = (await Library.LoadEditAsync(album.Id))!;
        edit.Draft.Title = "Renamed";
        await Library.SaveEditAsync(edit);
        await CleanAsync();
        var saved = (await Library.LoadEditAsync(album.Id))!.Draft.Pictures;
        Assert.Equal(pictures.Select(p => p.Id).Order(), saved.Select(p => p.Id).Order());
        Assert.True(File.Exists(first.File!.FullName));
    }

    [Fact]
    public async Task SharedCache_ExpiresOnlyWhenEveryReferenceCanRecoverOffline()
    {
        var album = Audio("expiry.mp3", "Expiry");
        album.Poster = Photo(8);
        album.Pictures = [Photo(8)];
        await SaveAsync(album);
        var saved = (await Library.LoadEditAsync(album.Id))!.Draft;
        var poster = saved.Poster!;
        var picture = Assert.Single(saved.Pictures);
        var path = poster.File!.FullName;
        Assert.Equal(path, picture.File!.FullName);
        var settings = Root.GetRequiredService<Config>().Tasks.CacheCleanup;
        settings.MaxAgeDays = 3;
        var old = DateTime.UtcNow.AddDays(-7);
        await Database.RunAsync(db => db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE Images SET Content = NULL WHERE Id = {picture.Id}"));
        File.SetLastAccessTimeUtc(path, old);
        await RunTaskAsync();
        Assert.True(File.Exists(path));

        await Database.RunAsync(db => db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE Images SET Content = {Photo(3).Content} WHERE Id = {picture.Id}"));
        File.SetLastAccessTimeUtc(path, old);
        await RunTaskAsync();
        Assert.True(File.Exists(path));

        await Database.RunAsync(db => db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE Images SET Content = {poster.Content} WHERE Id = {picture.Id}"));
        settings.CleanupImageCache = false;
        File.SetLastAccessTimeUtc(path, old);
        await RunTaskAsync();
        Assert.True(File.Exists(path));

        settings.CleanupImageCache = true;
        await RunTaskAsync();
        Assert.False(File.Exists(path));
        await using var stream = await Images.RunAsync(s => s.GetImageByNameAsync(poster.Name));
        Assert.NotNull(stream);
        Assert.Equal(poster.Content, await File.ReadAllBytesAsync(path));
    }

    private async Task RunTaskAsync()
    {
        var result = await Root.GetRequiredService<ScopedOperation<CacheCleanupTask>>().RunAsync(task =>
        {
            var progress = Root.GetRequiredService<TaskProgressService>().CreateProgressReporter(task.TaskId, task.TaskName);
            return task.ExecuteAsync(progress);
        });
        Assert.True(result.Success, result.ErrorMessage);
    }

    [Fact]
    public async Task ScheduledCleanup_OnlyRemovesOwnedFilesAndRespectsTheTempSetting()
    {
        var album = Audio("owned.mp3", "Owned");
        album.Poster = Photo(3);
        await SaveAsync(album);
        var file = (await Library.LoadEditAsync(album.Id))!.Draft.Poster!.File!;
        await Library.RunAsync(s => s.RemoveMediaAsync(album.Id));
        var temp = Path.Combine(file.DirectoryName!, $"ninekg-{Guid.NewGuid():N}.tmp");
        var unknown = Path.Combine(file.DirectoryName!, "other.cache");
        var userFile = Path.Combine(Cache, "original.tmp");
        foreach (var path in new[] { temp, unknown, userFile, file.FullName })
        {
            await File.WriteAllTextAsync(path, "unrelated");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-8));
        }
        var settings = Root.GetRequiredService<Config>().Tasks.CacheCleanup;
        settings.MaxAgeDays = 1;
        settings.CleanupTempFiles = false;
        await RunTaskAsync();
        Assert.True(File.Exists(temp));
        settings.CleanupTempFiles = true;
        await RunTaskAsync();
        Assert.False(File.Exists(temp));
        Assert.True(File.Exists(unknown));
        Assert.True(File.Exists(userFile));
        Assert.Equal("unrelated", await File.ReadAllTextAsync(file.FullName));
    }

    [Fact]
    public async Task ScheduledCleanup_RemovesStaleTempFilesEvenWhenAgeBasedCleanupIsOff()
    {
        var album = Audio("temp.mp3", "Temp");
        album.Poster = Photo(4);
        await SaveAsync(album);
        var directory = (await Library.LoadEditAsync(album.Id))!.Draft.Poster!.File!.DirectoryName!;
        var stale = Path.Combine(directory, $"ninekg-{Guid.NewGuid():N}.tmp");
        var inFlight = Path.Combine(directory, $"ninekg-{Guid.NewGuid():N}.tmp");
        await File.WriteAllTextAsync(stale, "left behind by an interrupted write");
        await File.WriteAllTextAsync(inFlight, "being written right now");
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddDays(-2));

        // 默认配置 max_age_days 为 0（不按时间清理缓存），残留的临时文件仍应回收。
        var settings = Root.GetRequiredService<Config>().Tasks.CacheCleanup;
        Assert.Equal(0, settings.MaxAgeDays);
        Assert.True(settings.CleanupTempFiles);
        await RunTaskAsync();

        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(inFlight));
        Assert.True((await Library.LoadEditAsync(album.Id))!.Draft.Poster!.File!.Exists);
    }

    [Fact]
    public async Task LinkedCacheFolder_IsNeverWrittenOrTraversed()
    {
        if (OperatingSystem.IsWindows()) return; // 创建符号链接可能需要管理员权限。
        var target = Directory.CreateDirectory(Path.Combine(Folder, "external"));
        Directory.CreateDirectory(Cache);
        Directory.CreateSymbolicLink(Path.Combine(Cache, "sha256"), target.FullName);
        var album = Audio("link.mp3", "Link");
        album.Poster = Photo(1);
        await SaveAsync(album);
        Assert.Empty(target.EnumerateFileSystemInfos());
        var orphan = ImageCacheFiles.Destination(Folder, Photo(1).Hash!);
        await File.WriteAllBytesAsync(orphan.FullName, Photo(1).Content!);
        Directory.Move(orphan.DirectoryName!, Path.Combine(target.FullName, orphan.Directory!.Name));
        await Library.RunAsync(s => s.RemoveMediaAsync(album.Id));
        await RunTaskAsync();
        Assert.Single(target.EnumerateFiles("*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task MissingMetadata_RepairsOnlyVerifiableLocalDataAndNeverCommitsPendingChanges()
    {
        var album = Audio("repair.mp3", "Repair");
        album.Poster = Photo(8);
        album.Pictures = [Photo(2)];
        await SaveAsync(album);
        var saved = (await Library.LoadEditAsync(album.Id))!.Draft;
        var picture = Assert.Single(saved.Pictures);
        await Database.RunAsync(db => db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE Images SET Hash = NULL, Content = NULL WHERE Id = {picture.Id}"));
        await Database.RunAsync(db => db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE Images SET Hash = NULL WHERE Id = {saved.Poster!.Id}"));
        var offline = picture.File!.FullName + ".offline";
        File.Move(picture.File.FullName, offline);
        using (var scope = Root.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MediaDbContext>();
            (await db.Medias.SingleAsync()).Title = "Pending";
            await scope.ServiceProvider.GetRequiredService<ImageService>().CleanAsync();
        }
        var repaired = (await Library.LoadEditAsync(album.Id))!.Draft;
        Assert.Equal("Repair", repaired.Title);
        Assert.Equal(Photo(8).Hash, repaired.Poster!.Hash);
        Assert.Null(Assert.Single(repaired.Pictures).Hash);
        File.Move(offline, picture.File.FullName);
        await CleanAsync();
        var restored = (await Library.LoadEditAsync(album.Id))!.Draft;
        Assert.Equal(Photo(2).Hash, Assert.Single(restored.Pictures).Hash);
    }

    [Fact]
    public async Task CancellationOrAmbientTransaction_CannotStartCleanup()
    {
        var image = await Images.RunAsync(s => s.SaveUploadAsync(Photo(3), CancellationToken.None));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Images.RunAsync(s => s.CleanAsync(new CancellationToken(true))));
        using (var scope = Root.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MediaDbContext>();
            await using var tx = await db.Database.BeginTransactionAsync();
            var service = scope.ServiceProvider.GetRequiredService<ImageService>();
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.CleanAsync());
        }
        Assert.True(File.Exists(image.File!.FullName));
        Assert.True(await Database.RunAsync(db => db.Images.AnyAsync()));
    }

    [Fact]
    public async Task FailedCleanup_CannotDeleteAFileBeforeDatabaseCommit()
    {
        var album = Audio("cleanup.mp3", "Cleanup");
        album.Poster = Photo(7);
        await SaveAsync(album);
        var edit = (await Library.LoadEditAsync(album.Id))!;
        var poster = edit.Draft.Poster!;
        edit.Draft.Poster = null;
        await Library.SaveEditAsync(edit);
        await Database.RunAsync(db => db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER reject BEFORE DELETE ON Images
            BEGIN SELECT RAISE(ABORT, 'simulated failure'); END
            """));
        var failure = await Record.ExceptionAsync(CleanAsync);
        Assert.NotNull(failure);
        Assert.True(File.Exists(poster.File!.FullName));
        Assert.Equal(1, await Database.RunAsync(db => db.Images.CountAsync()));
        await Database.RunAsync(db => db.Database.ExecuteSqlRawAsync("DROP TRIGGER reject"));
        await CleanAsync();
        Assert.False(File.Exists(poster.File.FullName));
    }
}
