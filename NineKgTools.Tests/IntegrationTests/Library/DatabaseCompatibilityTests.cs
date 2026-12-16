using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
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
