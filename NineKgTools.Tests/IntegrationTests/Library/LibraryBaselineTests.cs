using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Services.Media;

namespace NineKgTools.Tests.IntegrationTests.Library;

public class LibraryBaselineTests : LibraryFixture
{
    [Fact]
    public async Task ReopeningDatabase_PreservesMediaAndFavorite()
    {
        var media = Audio("A.mp3", "Song", favorite: true);
        await SaveAsync(media);
        using var scope = Root.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDbContext>();
        Assert.Equal(MediaDbContextMigrator.MigrationOutcome.AlreadyUpToDate,
            await MediaDbContextMigrator.EnsureSchemaAsync(db));
        var saved = await db.Medias.Include(m => m.Source).SingleAsync();
        Assert.Equal(media.Id, saved.Id);
        Assert.Equal(media.Source!.FullPath, saved.Source!.FullPath);
        Assert.True(saved.Source.InDatabase);
        Assert.Equal(saved.Id, (await db.MediaFavorites.SingleAsync()).MediaBaseId);
    }

    [Fact]
    public async Task ExistingDemoDatabase_MigratesOnceWithoutLosingFavoritesOrDrafts()
    {
        using var scope = Root.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDbContext>();
        var copy = Path.Combine(Folder, "legacy.db");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "seed", "demo.db"), copy);
        db.Database.SetConnectionString($"Data Source={copy};Pooling=False");
        Assert.Equal(MediaDbContextMigrator.MigrationOutcome.Migrated,
            await MediaDbContextMigrator.EnsureSchemaAsync(db));
        Assert.Equal(MediaDbContextMigrator.MigrationOutcome.AlreadyUpToDate,
            await MediaDbContextMigrator.EnsureSchemaAsync(db));
        Assert.Equal(25, await db.Medias.CountAsync());
        Assert.Equal(18, await db.MediaFavorites.CountAsync(x => x.CreatedTime > DateTime.MinValue));
        Assert.Equal(4, (await scope.ServiceProvider.GetRequiredService<PendingIdentificationService>()
            .GetAllPendingAsync()).Count);
    }
}
