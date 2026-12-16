using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Images;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Media.QueryParameters;

namespace NineKgTools.Tests.IntegrationTests.Library;

public class DatabaseCompatibilityTests : LibraryFixture
{
    private async Task<MediaDbContext> OpenDemoAsync(IServiceProvider services)
    {
        var copy = Path.Combine(Folder, "demo.db");
        await CopyLegacyDemoAsync(copy);
        var db = services.GetRequiredService<MediaDbContext>();
        db.Database.SetConnectionString(new SqliteConnectionStringBuilder { DataSource = copy, Pooling = false }.ToString());
        await MediaDbContextMigrator.EnsureSchemaAsync(db);
        return db;
    }

    [Fact]
    public async Task LargeIdLists_FilterAndCleanUpImagesWithoutExceedingSqliteLimits()
    {
        await SaveAsync(Audio("large.mp3", "图片清理"));
        using var scope = Root.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MediaDbContext>();
        var mediaId = await db.Medias.Select(m => m.Id).SingleAsync();
        // 让真实清理流程构造超过 SQLite 默认变量上限的 HashSet，另加一条孤立记录。
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH RECURSIVE ids(i) AS (VALUES(1) UNION ALL SELECT i + 1 FROM ids WHERE i < 40000)
            INSERT INTO Images (Name, MediaId) SELECT 'image-' || i, {mediaId} FROM ids;
            INSERT INTO Images (Name) VALUES ('unused');
            """);
        await services.GetRequiredService<ImageService>().RemoveUnusedImgCache();

        var factory = services.GetRequiredService<IDbContextFactory<MediaDbContext>>();
        await using var read = await factory.CreateDbContextAsync();
        Assert.NotSame(db, read);
        Assert.Equal(40_000, await read.Images.CountAsync());
        Assert.False(await read.Images.AnyAsync(i => i.Name == "unused"));
        var ids = Enumerable.Range(mediaId, 40_000).ToList();
        var filtered = read.Medias.Where(m => ids.Contains(m.Id)).Select(m => m.Id);
        Assert.Contains("json_each", filtered.ToQueryString());
        Assert.Equal(mediaId, await filtered.SingleAsync());
    }

    [Fact]
    public async Task LegacyTimestamps_PreserveLocalFavoriteAndReadExplicitOffsetAsUtc()
    {
        using var scope = Root.CreateScope();
        var db = await OpenDemoAsync(scope.ServiceProvider);
        await db.Database.ExecuteSqlRawAsync("""
            UPDATE MediaFavorite SET CreatedTime = '2024-08-18 12:10:11.1234567';
            UPDATE Medias SET StoreDate = '2024-08-18 12:10:11+08:00';
            """);
        var favorite = await db.MediaFavorites.Select(f => f.CreatedTime).Distinct().SingleAsync();
        Assert.Equal(DateTimeKind.Unspecified, favorite.Kind);
        Assert.Equal(new DateTime(2024, 8, 18, 12, 10, 11).AddTicks(1234567), favorite);
        var stored = await db.Medias.Select(m => m.StoreDate).Distinct().SingleAsync();
        Assert.Equal(DateTimeKind.Utc, stored?.Kind);
        Assert.Equal(new DateTime(2024, 8, 18, 4, 10, 11, DateTimeKind.Utc), stored);
    }

    [Fact]
    public async Task PendingCleanup_UsesUtcForTheRetentionBoundary()
    {
        using var scope = Root.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<PendingIdentificationService>();
        var cutoff = DateTime.UtcNow.AddDays(-30);
        var expired = Source("expired.mp3");
        var recent = Source("recent.mp3");
        expired.Identified = recent.Identified = true;
        var json = MediaBaseJsonSerializer.Serialize(Audio("pending.mp3", "Pending"));
        db.PendingIdentifications.AddRange(
            new PendingIdentification { MediaBaseJson = json, MediaSource = expired, IdentifiedAt = cutoff.AddHours(-1) },
            new PendingIdentification { MediaBaseJson = json, MediaSource = recent, IdentifiedAt = cutoff.AddHours(1) });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        Assert.Equal(0, await service.CleanupExpiredAsync(0));
        Assert.Equal(1, await service.CleanupExpiredAsync(30));
        db.ChangeTracker.Clear();
        Assert.Equal(recent.Id, await db.PendingIdentifications.Select(p => p.MediaSourceId).SingleAsync());
        Assert.Equal(recent.Id, await db.MediaSources.Where(s => s.Identified).Select(s => s.Id).SingleAsync());
        Assert.True(await db.MediaSources.AnyAsync(s => s.Id == expired.Id && !s.Identified));
    }

    [Fact]
    public async Task FavoriteTime_WhenAllLinksAreBackfilledTogether_LoadsEveryCollectionOnThePage()
    {
        using var scope = Root.CreateScope();
        var db = await OpenDemoAsync(scope.ServiceProvider);
        await db.Database.ExecuteSqlRawAsync("UPDATE MediaFavorite SET CreatedTime = '2024-08-18 12:10:11.1234567'");
        var filter = new MediaQueryParameters { FavoriteNames = ["默认收藏夹", "正在游玩"] };
        var query = new MediaFilterSpecification(filter).Apply(
            db.Medias.AsNoTracking().Include(m => m.Favorites).Include(m => m.Tags));
        var sort = new MediaSortSpecification(MediaSortOption.FavoriteTimeDesc, db.MediaFavorites, filter.FavoriteNames);
        var page = await sort.Apply(query).Take(4).ToListAsync();

        Assert.Equal(4, page.Count);
        Assert.All(page, m => Assert.NotEmpty(m.Favorites));
        Assert.All(page, m => Assert.NotEmpty(m.Tags));
    }

    [Theory]
    [InlineData(MediaSortOption.FavoriteTimeAsc)]
    [InlineData(MediaSortOption.FavoriteTimeDesc)]
    [InlineData(MediaSortOption.RatingDesc)]
    public async Task SplitPages_WithTies_ReturnEveryMediaAndItsOwnCollections(MediaSortOption sort)
    {
        using var scope = Root.CreateScope();
        var db = await OpenDemoAsync(scope.ServiceProvider);
        var service = scope.ServiceProvider.GetRequiredService<MediaService>();
        // 同一媒体可加入多个收藏夹。未选中的收藏夹即使更新，也不能影响排序。
        await db.Database.ExecuteSqlRawAsync("""
            UPDATE Medias SET Rating = 4;
            UPDATE MediaFavorite SET CreatedTime = CASE FavoriteId
                WHEN 1 THEN '2023-01-01 00:00:00'
                WHEN 2 THEN '2024-01-01 00:00:00'
                ELSE '2025-01-01 00:00:00' END;
            """);
        var parameters = new MediaQueryParameters
        {
            FavoriteNames = sort == MediaSortOption.RatingDesc ? null : ["默认收藏夹", "正在游玩"],
            SortOption = sort, PageSize = 4
        };
        var links = await db.MediaFavorites.AsNoTracking().Include(f => f.Favorite).ToListAsync();
        var latest = links.Where(f => parameters.FavoriteNames?.Contains(f.Favorite.Name) ?? true)
            .GroupBy(f => f.MediaBaseId).ToDictionary(g => g.Key, g => g.Max(f => f.CreatedTime));
        var all = await db.Medias.AsNoTracking().Include(m => m.Favorites).Include(m => m.Tags)
            .ToDictionaryAsync(m => m.Id);
        var expected = sort switch
        {
            MediaSortOption.FavoriteTimeAsc => latest.Keys.OrderBy(id => latest[id]).ThenBy(id => id),
            MediaSortOption.FavoriteTimeDesc => latest.Keys.OrderByDescending(id => latest[id]).ThenBy(id => id),
            _ => all.Keys.Order()
        };

        var expectedIds = expected.ToArray();
        Assert.NotEmpty(expectedIds);
        parameters.PageNumber = 1;
        foreach (var ids in expectedIds.Chunk(parameters.PageSize))
        {
            var page = service.GetPagedMediaList(parameters);
            Assert.Equal(expectedIds.Length, page.TotalItemCount);
            Assert.Equal(ids, page.Select(m => m.Id));
            foreach (var media in page)
            {
                var original = all[media.Id];
                Assert.Equal(original.Favorites.Select(f => f.Id).Order(), media.Favorites.Select(f => f.Id).Order());
                Assert.Equal(original.Tags.Select(t => t.Id).Order(), media.Tags.Select(t => t.Id).Order());
            }
            parameters.PageNumber++;
        }
    }
}
