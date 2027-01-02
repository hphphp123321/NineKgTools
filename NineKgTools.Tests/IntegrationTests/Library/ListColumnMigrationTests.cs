using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Audio;

namespace NineKgTools.Tests.IntegrationTests.Library;

public sealed class ListColumnMigrationTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("ninekg-lists-");

    public void Dispose() => _folder.Delete(recursive: true);

    private MediaDbContext Context() => new(new DbContextOptionsBuilder<MediaDbContext>()
        .UseSqlite(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_folder.FullName, "library.db"), Pooling = false
        }.ToString()).Options);

    // 表名和列名是测试里写死的常量，查找的名称以参数传入。
#pragma warning disable EF1002
    private static Task<string> Raw(MediaDbContext db, string column, string table, string name) =>
        db.Database.SqlQueryRaw<string>(
            $"SELECT \"{column}\" AS Value FROM \"{table}\" WHERE {(table == "Medias" ? "Title" : "Name")} = {{0}}", name)
            .SingleAsync();
#pragma warning restore EF1002

    // 用上一版结构写入旧格式文本，再执行本次数据迁移。
    private async Task<string[]> SeedLegacyAsync(params (string Title, string Aliases, string Links, string Infos)[] rows)
    {
        await using var db = Context();
        var migrations = db.Database.GetMigrations().ToArray();
        await db.GetService<IMigrator>().MigrateAsync(migrations[1]);
        // 样本用现在的模型写入。旧结构里还没有的列先补上，写完再去掉。
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE Medias ADD COLUMN SiteValues TEXT");
        var category = StaticCategories.OtherAudio;
        db.Categories.Add(category);
        db.Circles.Add(new Circle { Name = "社团" });
        db.Creators.Add(new Creator { Name = "创作者", Types = [CreatorType.VoiceActor] });
        foreach (var row in rows) db.Audios.Add(new AudioMedia { Title = row.Title, Category = category });
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE Medias DROP COLUMN SiteValues");

        foreach (var row in rows)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE Medias SET AliasTitles = {row.Aliases}, Links = {row.Links}, Infos = {row.Infos}
                WHERE Title = {row.Title}
                """);
        }
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE Circles SET AliasNames = {"サークルA;Circle \"B\""}");
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE Creators SET AliasNames = {"别名;C:\\voice"}");
        return migrations;
    }

    [Fact]
    public async Task LegacyText_IsSplitIntoJsonWithoutLosingSpecialCharacters()
    {
        await SeedLegacyAsync(
            ("普通", "别名一;He said \"hi\";C:\\games\\x;制表\t符;;尾部;",
                "https://example.com/a?x=1;https://www.dlsite.com/maniax/work/=/product_id/RJ01081508.html",
                "发行=2024=first;备注=第一行\n第二行;无等号;=空键"),
            ("空值", "", "", ""),
            ("坏链接", "A", "https://example.com/item;jsessionid=abc?a=1;b=2;https://example.org/plain", "k=v"),
            ("控制字符", "a\u0001b;c", "https://example.com/", "k=a\u0001b"));

        await using (var upgrade = Context()) await upgrade.GetService<IMigrator>().MigrateAsync();

        await using var db = Context();
        var media = await db.Medias.AsNoTracking().ToDictionaryAsync(m => m.Title);
        Assert.Equal(["别名一", "He said \"hi\"", "C:\\games\\x", "制表\t符", "尾部"], media["普通"].AliasTitles);
        Assert.Equal(["https://example.com/a?x=1", "https://www.dlsite.com/maniax/work/=/product_id/RJ01081508.html"],
            media["普通"].Links.Select(l => l.AbsoluteUri));
        Assert.Equal(new Dictionary<string, string>
        {
            ["发行"] = "2024=first", ["备注"] = "第一行\n第二行", [""] = "空键"
        }, media["普通"].Infos);

        Assert.Empty(media["空值"].AliasTitles);
        Assert.Empty(media["空值"].Links);
        Assert.Empty(media["空值"].Infos);
        Assert.Equal("[]", await Raw(db, "Links", "Medias", "空值"));
        Assert.Equal("{}", await Raw(db, "Infos", "Medias", "空值"));

        // 旧格式已经拆坏的链接只留下仍然有效的部分，不再让整行读取失败。
        Assert.Equal(["https://example.com/item", "https://example.org/plain"],
            media["坏链接"].Links.Select(l => l.AbsoluteUri));

        // 无法逐项拆分的旧值整体保留。
        Assert.Equal(["a\u0001b;c"], media["控制字符"].AliasTitles);
        Assert.Equal("k=a\u0001b", Assert.Single(media["控制字符"].Infos).Value);

        Assert.Equal(["サークルA", "Circle \"B\""], (await db.Circles.AsNoTracking().SingleAsync()).AliasNames);
        Assert.Equal(["别名", "C:\\voice"], (await db.Creators.AsNoTracking().SingleAsync()).AliasNames);
    }

    private static async Task<(string, string, string, string, string)> RawRowsAsync(MediaDbContext db) =>
        (await Raw(db, "AliasTitles", "Medias", "作品"), await Raw(db, "Links", "Medias", "作品"),
            await Raw(db, "Infos", "Medias", "作品"), await Raw(db, "AliasNames", "Circles", "社团"),
            await Raw(db, "AliasNames", "Creators", "创作者"));

    // 是否已经转换由迁移历史决定，不看内容。之后每次启动都不再转换；
    // 没有迁移历史的旧库先补登到已知版本，同样只转换这一次。
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LaterStarts_DoNotConvertAgain(bool hasHistory)
    {
        await SeedLegacyAsync(("作品", "甲;乙;[2024]", "https://example.com/", "k=v;x=y"));
        if (!hasHistory)
        {
            // 早期版本用 EnsureCreated 建库，没有迁移历史表。
            await using var legacy = Context();
            await legacy.Database.ExecuteSqlRawAsync(
                "DROP TABLE __EFMigrationsHistory; DROP TABLE IF EXISTS __EFMigrationsLock");
        }

        await using (var first = Context())
            Assert.Equal(MediaDbContextMigrator.MigrationOutcome.Migrated,
                await MediaDbContextMigrator.EnsureSchemaAsync(first));
        await using var db = Context();
        var converted = await RawRowsAsync(db);
        Assert.Equal("""["甲","乙","[2024]"]""", converted.Item1);
        Assert.Equal("""{"k":"v","x":"y"}""", converted.Item3);

        for (var start = 0; start < 2; start++)
        {
            await using (var again = Context())
                Assert.Equal(MediaDbContextMigrator.MigrationOutcome.AlreadyUpToDate,
                    await MediaDbContextMigrator.EnsureSchemaAsync(again));
            Assert.Equal(converted, await RawRowsAsync(db));
        }
    }

    [Fact]
    public async Task Downgrade_RestoresTheDelimitedText()
    {
        var migrations = await SeedLegacyAsync(("作品", "甲;乙", "https://example.com/a;https://example.org/b", "k=v;x=y=z"));
        await using var db = Context();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync();
        await migrator.MigrateAsync(migrations[1]);
        Assert.Equal("甲;乙", await Raw(db, "AliasTitles", "Medias", "作品"));
        Assert.Equal("https://example.com/a;https://example.org/b", await Raw(db, "Links", "Medias", "作品"));
        Assert.Equal("k=v;x=y=z", await Raw(db, "Infos", "Medias", "作品"));
        Assert.Equal("サークルA;Circle \"B\"", await Raw(db, "AliasNames", "Circles", "社团"));
    }

    // 旧库里字面写成这样的别名碰巧也是合法的 JSON。它仍然是一个别名，不能被当成已经转换的数据。
    [Theory]
    [InlineData("[2024]")]
    [InlineData("[]")]
    [InlineData("[\"A\",\"B\"]")]
    [InlineData("{\"k\":\"v\"}")]
    [InlineData("\"quoted\"")]
    public async Task LegacyAliasThatLooksLikeJson_StaysOneLiteralAlias(string alias)
    {
        var migrations = await SeedLegacyAsync(("作品", alias, "", ""));
        await using (var seed = Context())
        {
            await seed.Database.ExecuteSqlInterpolatedAsync($"UPDATE Circles SET AliasNames = {alias}");
            await seed.Database.ExecuteSqlInterpolatedAsync($"UPDATE Creators SET AliasNames = {alias}");
        }

        await using var db = Context();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync();
        await AssertLiteralAsync();

        // 降级还原成原来的文本，再升级仍是同一个别名。
        await migrator.MigrateAsync(migrations[1]);
        Assert.Equal(alias, await Raw(db, "AliasTitles", "Medias", "作品"));
        Assert.Equal(alias, await Raw(db, "AliasNames", "Circles", "社团"));
        await migrator.MigrateAsync();
        await AssertLiteralAsync();

        async Task AssertLiteralAsync()
        {
            Assert.Equal(alias, Assert.Single((await db.Medias.AsNoTracking().SingleAsync()).AliasTitles));
            Assert.Equal(alias, Assert.Single((await db.Circles.AsNoTracking().SingleAsync()).AliasNames));
            Assert.Equal(alias, Assert.Single((await db.Creators.AsNoTracking().SingleAsync()).AliasNames));
        }
    }
}
