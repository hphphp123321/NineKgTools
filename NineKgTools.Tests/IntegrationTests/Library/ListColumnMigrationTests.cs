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
        var category = StaticCategories.OtherAudio;
        db.Categories.Add(category);
        db.Circles.Add(new Circle { Name = "社团" });
        db.Creators.Add(new Creator { Name = "创作者", Types = [CreatorType.VoiceActor] });
        foreach (var row in rows) db.Audios.Add(new AudioMedia { Title = row.Title, Category = category });
        await db.SaveChangesAsync();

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

    [Fact]
    public async Task ConvertedRows_AreLeftAloneWhenTheMigrationRunsAgain()
    {
        var migrations = await SeedLegacyAsync(("作品", "甲;乙", "https://example.com/", "k=v;x=y"));
        await using var db = Context();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync();
        var before = (await Raw(db, "AliasTitles", "Medias", "作品"), await Raw(db, "Links", "Medias", "作品"),
            await Raw(db, "Infos", "Medias", "作品"), await Raw(db, "AliasNames", "Circles", "社团"));
        Assert.Equal("""["甲","乙"]""", before.Item1);
        Assert.Equal("""{"k":"v","x":"y"}""", before.Item3);

        // 没有迁移历史的旧库会从已知版本补登后重跑后续迁移，数据迁移必须能重复执行。
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"DELETE FROM __EFMigrationsHistory WHERE MigrationId = {migrations[^1]}");
        await migrator.MigrateAsync();
        Assert.Equal(before, (await Raw(db, "AliasTitles", "Medias", "作品"), await Raw(db, "Links", "Medias", "作品"),
            await Raw(db, "Infos", "Medias", "作品"), await Raw(db, "AliasNames", "Circles", "社团")));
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
}
