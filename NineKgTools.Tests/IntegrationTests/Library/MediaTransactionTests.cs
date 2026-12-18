using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;

namespace NineKgTools.Tests.IntegrationTests.Library;

public class MediaTransactionTests : LibraryFixture
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedApproval_RollsBackAllChangesAndCanRetry(bool afterInsert)
    {
        var draft = Audio("A.mp3", "Album", favorite: true);
        draft.Poster = new Image([1, 2, 3], "poster.jpg") { Width = 1, Height = 1 };
        draft.Circle = new Circle { Name = "Test Circle" };
        using (var scope = Root.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<FilesService>().SavePendingAsync(new MediaDraft(draft));
            var db = scope.ServiceProvider.GetRequiredService<MediaDbContext>();
            await db.Database.ExecuteSqlRawAsync(afterInsert
                ? "CREATE TRIGGER reject BEFORE DELETE ON PendingIdentifications BEGIN SELECT RAISE(ABORT, 'test failure'); END"
                : "CREATE TRIGGER reject BEFORE INSERT ON Medias BEGIN SELECT RAISE(ABORT, 'test failure'); END");
        }

        var error = await Record.ExceptionAsync(() => SaveAsync(draft));
        Assert.NotNull(error);
        Assert.Equal(19, Assert.IsType<SqliteException>(error.GetBaseException()).SqliteErrorCode);
        using (var scope = Root.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MediaDbContext>();
            Assert.False(await db.Medias.AnyAsync());
            Assert.False(await db.Circles.AnyAsync());
            Assert.False(await db.Images.AnyAsync());
            Assert.False(Directory.Exists(Path.Combine(Path.GetDirectoryName(Folder)!, "cache", "Images")));
            Assert.False(await db.MediaFavorites.AnyAsync());
            Assert.False((await db.MediaSources.SingleAsync()).InDatabase);
            Assert.Single(await db.PendingIdentifications.ToListAsync());
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER reject");
        }
        Assert.Equal(0, draft.Id);
        Assert.False(draft.Source!.InDatabase);
        await SaveAsync(draft);
        using var verify = Root.CreateScope();
        var read = verify.ServiceProvider.GetRequiredService<MediaDbContext>();
        Assert.False(await read.PendingIdentifications.AnyAsync());
        Assert.True((await read.MediaSources.SingleAsync()).InDatabase);
        Assert.Equal(draft.Id, (await read.MediaFavorites.SingleAsync()).MediaBaseId);
        Assert.True((await read.Images.SingleAsync()).File?.Exists);
    }

    [Fact]
    public async Task LateApproval_DoesNotOverwriteAnAlreadyConfirmedTitle()
    {
        var first = Audio("A.mp3", "Candidate");
        using var scope = Root.CreateScope();
        var files = scope.ServiceProvider.GetRequiredService<FilesService>();
        await files.SavePendingAsync(new MediaDraft(first));
        var pending = scope.ServiceProvider.GetRequiredService<PendingIdentificationService>();
        var late = await pending.LoadDraftAsync(first.Source!.Id);
        Assert.NotNull(late);

        first.Title = "Approved";
        await SaveAsync(first);
        await Assert.ThrowsAsync<MediaConflictException>(() => files.CommitAsync(late));
        using var verify = Root.CreateScope();
        var db = verify.ServiceProvider.GetRequiredService<MediaDbContext>();
        Assert.Equal("Approved", (await db.Medias.SingleAsync()).Title);
        Assert.False(await db.PendingIdentifications.AnyAsync());
    }

    [Fact]
    public async Task LateApproval_DoesNotRecreateARemovedSource()
    {
        var draft = Audio("A.mp3", "Removed");
        using var scope = Root.CreateScope();
        var files = scope.ServiceProvider.GetRequiredService<FilesService>();
        await files.SavePendingAsync(new MediaDraft(draft));
        await files.RemoveMediaByPath(draft.Source!.FullPath);
        await Assert.ThrowsAsync<MediaConflictException>(() => SaveAsync(draft));
        await Assert.ThrowsAsync<MediaConflictException>(() => files.SavePendingAsync(new MediaDraft(draft)));
        using var verify = Root.CreateScope();
        var db = verify.ServiceProvider.GetRequiredService<MediaDbContext>();
        Assert.False(await db.MediaSources.AnyAsync());
        Assert.False(await db.Medias.AnyAsync());
    }

    [Fact]
    public async Task DuplicateApproval_UsesOneIdentity()
    {
        var first = Audio("A.mp3", "Album", favorite: true);
        var second = Audio("A.mp3", "Album", favorite: true);
        await Task.WhenAll(Task.Run(() => SaveAsync(first)), Task.Run(() => SaveAsync(second)));
        using var scope = Root.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDbContext>();
        Assert.Equal(first.Id, second.Id);
        Assert.Equal(first.Id, (await db.Medias.SingleAsync()).Id);
        Assert.Single(await db.MediaFavorites.ToListAsync());
        Assert.Single(await db.MediaSources.ToListAsync());
    }
}
