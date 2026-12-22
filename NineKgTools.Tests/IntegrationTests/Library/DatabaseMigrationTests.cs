using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Hosting;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Tags;
using static NineKgTools.Core.DbContexts.MediaDbContextMigrator;

namespace NineKgTools.Tests.IntegrationTests.Library;

// 自动迁移开关是进程级环境变量，不能与其他使用真实启动入口的测试并行。
[CollectionDefinition(nameof(MigrationEnvironment), DisableParallelization = true)]
public sealed class MigrationEnvironment { }

[Collection(nameof(MigrationEnvironment))]
public sealed class DatabaseMigrationTests : IDisposable
{
    private const string AutoMigrate = "NINEKG_DB_AUTO_MIGRATE";
    private readonly string? _originalSetting = Environment.GetEnvironmentVariable(AutoMigrate);
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("ninekg-migration-");
    private string PathToDb => Path.Combine(_folder.FullName, "library.db");

    public DatabaseMigrationTests() => Environment.SetEnvironmentVariable(AutoMigrate, null);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(AutoMigrate, _originalSetting);
        _folder.Delete(recursive: true);
    }

    private MediaDbContext Context(string? file = null, SqliteOpenMode mode = SqliteOpenMode.ReadWriteCreate)
    {
        var connection = new SqliteConnectionStringBuilder { DataSource = file ?? PathToDb, Pooling = false, Mode = mode };
        return new MediaDbContext(new DbContextOptionsBuilder<MediaDbContext>().UseSqlite(connection.ToString()).Options);
    }

    private static Task<List<string>> Schema(MediaDbContext db) =>
        db.Database.SqlQueryRaw<string>("""
            SELECT sql AS Value FROM sqlite_schema
            WHERE name NOT GLOB 'sqlite_*' AND name <> '__EFMigrationsLock' ORDER BY type, name
            """).ToListAsync();

    private static Task<List<string>> FavoriteTimes(MediaDbContext db) =>
        db.Database.SqlQueryRaw<string>(
            "SELECT CreatedTime AS Value FROM MediaFavorite ORDER BY MediaBaseId, FavoriteId").ToListAsync();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FirstInstall_UsesSameSchemaAndHistoryAsEfMigrations(bool emptyFile)
    {
        if (emptyFile) File.WriteAllBytes(PathToDb, []);
        Environment.SetEnvironmentVariable(AutoMigrate, "false");
        await using var expected = Context(Path.Combine(_folder.FullName, "reference.db"));
        await expected.Database.MigrateAsync();
        await using var db = Context();
        Assert.Equal(MigrationOutcome.DatabaseCreated, await EnsureSchemaAsync(db));
        Assert.False(db.Database.HasPendingModelChanges());
        Assert.Equal(await Schema(expected), await Schema(db));
        Assert.Equal(expected.Database.GetMigrations(), await db.Database.GetAppliedMigrationsAsync());
        Assert.Equal(MigrationOutcome.AlreadyUpToDate, await EnsureSchemaAsync(db));
    }

    [Fact]
    public async Task UnknownTable_NeverReceivesMigrationHistory()
    {
        await using var db = Context();
        await db.Database.ExecuteSqlRawAsync("CREATE TABLE notes(id INTEGER PRIMARY KEY); INSERT INTO notes VALUES(42)");
        var before = File.ReadAllBytes(PathToDb);
        await Assert.ThrowsAsync<InvalidOperationException>(() => EnsureSchemaAsync(db));
        Assert.Equal(before, File.ReadAllBytes(PathToDb));
        Assert.Equal(42, await db.Database.SqlQueryRaw<int>("SELECT id AS Value FROM notes").SingleAsync());
    }

    [Fact]
    public async Task TablelessDatabase_WithApplicationId_IsNotAnEmptyLibrary()
    {
        await using var db = Context();
        await db.Database.ExecuteSqlRawAsync("PRAGMA application_id = 12345");
        var before = File.ReadAllBytes(PathToDb);
        await Assert.ThrowsAsync<InvalidOperationException>(() => EnsureSchemaAsync(db));
        Assert.Equal(before, File.ReadAllBytes(PathToDb));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpgradeDisabled_StopsHostBeforeRegistrationOrBusinessInitialization(bool history)
    {
        await using var db = new MediaDbContext(new DbContextOptionsBuilder<MediaDbContext>()
            .UseSqlite(new DatabaseConfig { Path = PathToDb }.GetConnectionString()).Options);
        var migrations = db.Database.GetMigrations().ToArray();
        if (history)
        {
            await using var setup = Context();
            await setup.GetService<IMigrator>().MigrateAsync(migrations[0]);
        }
        else await LibraryFixture.CopyLegacyDemoAsync(PathToDb);
        var before = File.ReadAllBytes(PathToDb);
        Environment.SetEnvironmentVariable(AutoMigrate, "false");
        var initialized = false;
        var services = new ServiceCollection().AddSingleton(db).AddScoped<TagService>(_ =>
        {
            initialized = true;
            throw new InvalidOperationException("业务初始化不应运行");
        });
        await using var provider = services.BuildServiceProvider();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => AppBootstrap.RunStartupAsync(provider));
        Assert.False(initialized);
        Assert.Contains(AutoMigrate, error.Message);
        Assert.Contains(migrations[1], error.Message);
        Assert.Contains("备份", error.Message);
        Assert.Equal(before, File.ReadAllBytes(PathToDb));
        Assert.Equal(PathToDb, Assert.Single(_folder.GetFiles()).FullName);
        Environment.SetEnvironmentVariable(AutoMigrate, "true");
        await using var retry = Context();
        Assert.Equal(MigrationOutcome.Migrated, await EnsureSchemaAsync(retry));
        Assert.Equal(MigrationOutcome.AlreadyUpToDate, await EnsureSchemaAsync(retry));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MissingHistory_WithFavoriteTimes_DoesNotRepeatBackfill(bool useMigrationDefault)
    {
        await LibraryFixture.CopyLegacyDemoAsync(PathToDb);
        await using var db = Context();
        await EnsureSchemaAsync(db);
        // 旧库只有收藏时间列，还没有文件身份列。不能直接丢弃最新版的历史来模拟旧结构。
        await db.GetService<IMigrator>().MigrateAsync("V0_2_2_AddMediaFavoriteCreatedTime");
        await db.Database.ExecuteSqlRawAsync("DROP TABLE __EFMigrationsHistory");
        if (!useMigrationDefault)
        {
            // 模拟由旧版 EnsureCreated 生成的非空列，无 SQL 默认值。
            await db.Database.ExecuteSqlRawAsync("""
                ALTER TABLE MediaFavorite DROP COLUMN CreatedTime;
                CREATE TABLE saved AS SELECT * FROM MediaFavorite;
                DELETE FROM MediaFavorite;
                ALTER TABLE MediaFavorite ADD CreatedTime TEXT NOT NULL;
                INSERT INTO MediaFavorite SELECT MediaBaseId, FavoriteId, '2003-02-01' FROM saved;
                DROP TABLE saved;
                """);
        }
        await db.Database.ExecuteSqlRawAsync("UPDATE MediaFavorite SET CreatedTime = '2003-02-01 12:00:00' || '.' || MediaBaseId");
        var before = await FavoriteTimes(db);
        Assert.Equal(18, before.Count);
        // 结构只能认出已含收藏时间的旧版。补登到该版本后，仍要执行其后的数据迁移。
        Assert.Equal(MigrationOutcome.Migrated, await EnsureSchemaAsync(db));
        Assert.Equal(MigrationOutcome.AlreadyUpToDate, await EnsureSchemaAsync(db));
        Assert.Equal(before, await FavoriteTimes(db));
        Assert.Equal(db.Database.GetMigrations(), await db.Database.GetAppliedMigrationsAsync());
    }

    [Theory]
    [InlineData("DROP INDEX IX_Medias_Title")]
    [InlineData("DROP INDEX IX_Medias_Title; CREATE INDEX IX_Medias_Title ON Medias(Title)")]
    [InlineData("ALTER TABLE Medias DROP COLUMN Summary")]
    [InlineData("ALTER TABLE MediaFavorite ADD CreatedTime INTEGER")]
    [InlineData("ALTER TABLE MediaFavorite ADD CreatedTime TEXT NOT NULL DEFAULT '2001-01-01'")]
    [InlineData("CREATE TABLE __EFMigrationsHistory(MigrationId TEXT)")]
    public async Task LegacyStructureMismatch_LeavesOldFileUntouched(string change)
    {
        await LibraryFixture.CopyLegacyDemoAsync(PathToDb);
        await using var db = Context();
        await db.Database.ExecuteSqlRawAsync(change);
        var before = File.ReadAllBytes(PathToDb);
        await Assert.ThrowsAsync<InvalidOperationException>(() => EnsureSchemaAsync(db));
        Assert.Equal(before, File.ReadAllBytes(PathToDb));
        Assert.Equal(18, await db.MediaFavorites.CountAsync());
    }

    [Theory]
    [InlineData("INSERT INTO __EFMigrationsHistory VALUES ('20991231235959_Future', '10.0.0')")]
    [InlineData("DELETE FROM __EFMigrationsHistory WHERE MigrationId LIKE '%InitialCreate'")]
    [InlineData("DELETE FROM __EFMigrationsHistory WHERE MigrationId LIKE '%CreatedTime'")]
    [InlineData("ALTER TABLE MediaFavorite DROP COLUMN CreatedTime")]
    [InlineData("DROP INDEX IX_MediaSources_FullPath")]
    public async Task HistoryMustBeKnownContiguousAndMatchStructure(string change)
    {
        await using var db = Context();
        await db.Database.MigrateAsync();
        await db.Database.ExecuteSqlRawAsync(change);
        var before = File.ReadAllBytes(PathToDb);
        await Assert.ThrowsAsync<InvalidOperationException>(() => EnsureSchemaAsync(db));
        Assert.Equal(before, File.ReadAllBytes(PathToDb));
    }

    // SQLite 不能将约束定义绑定为参数，测试用的建表语句在编译期拼好。
    private const string JoinTable = """
        CREATE TABLE MediaFavorite (
            MediaBaseId INTEGER NOT NULL,
            FavoriteId INTEGER NOT NULL,
            FOREIGN KEY (MediaBaseId) REFERENCES Medias(Id) ON DELETE CASCADE,
        """;

    [Theory]
    [InlineData(JoinTable + "PRIMARY KEY (FavoriteId, MediaBaseId), FOREIGN KEY (FavoriteId) REFERENCES Favorites(Id) ON DELETE CASCADE);")]
    [InlineData(JoinTable + "PRIMARY KEY (MediaBaseId, FavoriteId), FOREIGN KEY (FavoriteId) REFERENCES Favorites(Id) ON DELETE RESTRICT);")]
    [InlineData(JoinTable + "PRIMARY KEY (MediaBaseId, FavoriteId));")]
    public async Task OldJoinTable_MustKeepCompositeKeyAndCascadeRules(string createTable)
    {
        await LibraryFixture.CopyLegacyDemoAsync(PathToDb);
        await using var db = Context();
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE MediaFavorite RENAME TO previous;");
        await db.Database.ExecuteSqlRawAsync(createTable);
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO MediaFavorite SELECT * FROM previous;
            DROP TABLE previous;
            CREATE INDEX IX_MediaFavorite_FavoriteId ON MediaFavorite(FavoriteId);
            """);
        var before = File.ReadAllBytes(PathToDb);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => EnsureSchemaAsync(db));
        Assert.Contains("MediaFavorite", error.Message);
        Assert.Equal(before, File.ReadAllBytes(PathToDb));
    }

    [Fact]
    public async Task FailedIntegrityCheck_RollsBackBaselineAndDataMigration()
    {
        await LibraryFixture.CopyLegacyDemoAsync(PathToDb);
        await using var db = Context();
        await db.Database.ExecuteSqlRawAsync("""
            PRAGMA foreign_keys = OFF;
            INSERT INTO MediaFavorite (MediaBaseId, FavoriteId) VALUES (-10, -20);
            PRAGMA foreign_keys = ON;
            """);
        var before = File.ReadAllBytes(PathToDb);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => EnsureSchemaAsync(db));
        Assert.Contains("外键检查失败", error.Message);
        Assert.Equal(before, File.ReadAllBytes(PathToDb));
        Assert.Empty(await db.Database.GetAppliedMigrationsAsync());
        Assert.DoesNotContain(await Schema(db), s => s.Contains("CreatedTime") && s.Contains("CREATE TABLE \"MediaFavorite\""));
        await db.Database.ExecuteSqlRawAsync("DELETE FROM MediaFavorite WHERE MediaBaseId = -10");
        Assert.Equal(MigrationOutcome.Migrated, await EnsureSchemaAsync(db));
        Assert.Equal(18, (await FavoriteTimes(db)).Count);
    }

    private sealed class RejectBackfill : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default) =>
            command.CommandText.Contains("UPDATE MediaFavorite SET CreatedTime", StringComparison.Ordinal)
                ? throw new InvalidOperationException("模拟收藏时间回填中断")
                : ValueTask.FromResult(result);
    }

    [Fact]
    public async Task MigrationCommandFailure_RollsBackAndCanBeRetried()
    {
        await LibraryFixture.CopyLegacyDemoAsync(PathToDb);
        var before = File.ReadAllBytes(PathToDb);
        await using var failing = new MediaDbContext(new DbContextOptionsBuilder<MediaDbContext>()
            .UseSqlite($"Data Source={PathToDb};Pooling=False").AddInterceptors(new RejectBackfill()).Options);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => EnsureSchemaAsync(failing));
        Assert.Contains("模拟收藏时间回填中断", error.Message);
        Assert.Equal(before, File.ReadAllBytes(PathToDb));
        await using var db = Context();
        Assert.Empty(await db.Database.GetAppliedMigrationsAsync());
        Assert.Equal(MigrationOutcome.Migrated, await EnsureSchemaAsync(db));
    }

    [Fact]
    public async Task ReadOnlyDatabase_CannotBeMistakenForNewDatabase()
    {
        await LibraryFixture.CopyLegacyDemoAsync(PathToDb);
        var before = File.ReadAllBytes(PathToDb);
        await using var db = Context(mode: SqliteOpenMode.ReadOnly);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => EnsureSchemaAsync(db));
        Assert.IsType<SqliteException>(error.InnerException);
        Assert.Equal(before, File.ReadAllBytes(PathToDb));
    }

    [Fact]
    public async Task NonDatabaseFile_IsPreservedOnOpenFailure()
    {
        File.WriteAllText(PathToDb, "not a SQLite file");
        await using var db = Context();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => EnsureSchemaAsync(db));
        Assert.IsType<SqliteException>(error.InnerException);
        Assert.Equal("not a SQLite file", File.ReadAllText(PathToDb));
        Assert.Single(_folder.GetFiles());
    }

    [Fact]
    public async Task Upgrade_RefusesActiveWriterAndRetainsEfLock()
    {
        await using var db = Context();
        var first = db.Database.GetMigrations().First();
        await db.GetService<IMigrator>().MigrateAsync(first);
        await using var competing = Context();
        ((SqliteConnection)competing.Database.GetDbConnection()).DefaultTimeout = 1;
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => EnsureSchemaAsync(competing));
            Assert.Equal(5, Assert.IsType<SqliteException>(error.InnerException).SqliteErrorCode);
            Assert.Equal(System.Data.ConnectionState.Closed, competing.Database.GetDbConnection().State);
        }
        await db.Database.ExecuteSqlRawAsync("INSERT INTO __EFMigrationsLock VALUES (1, '2026-07-03')");
        var before = File.ReadAllBytes(PathToDb);
        var locked = await Assert.ThrowsAsync<InvalidOperationException>(() => EnsureSchemaAsync(competing));
        Assert.Contains("迁移锁", locked.Message);
        Assert.Equal(System.Data.ConnectionState.Closed, competing.Database.GetDbConnection().State);
        Assert.Equal(before, File.ReadAllBytes(PathToDb));
        Assert.Equal(first, Assert.Single(await db.Database.GetAppliedMigrationsAsync()));
    }

    [Fact]
    public async Task FormerEnsureCreatedDatabase_IsRecognizedWithoutRebuilding()
    {
        await using var db = Context();
        await db.Database.EnsureCreatedAsync();
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE MediaSources DROP COLUMN EntryFileKey;
            ALTER TABLE MediaSources DROP COLUMN FileKey;
            ALTER TABLE MediaSources DROP COLUMN SiteFailures;
            ALTER TABLE PendingIdentifications DROP COLUMN Match;
            ALTER TABLE Medias DROP COLUMN SiteValues;
            """);
        Task<List<int>> RootPages() => db.Database.SqlQueryRaw<int>("""
            SELECT rootpage AS Value FROM sqlite_schema
            WHERE type = 'table' AND name NOT GLOB '__EF*' ORDER BY name
            """).ToListAsync();
        var before = await RootPages();
        Assert.Equal(MigrationOutcome.Migrated, await EnsureSchemaAsync(db));
        Environment.SetEnvironmentVariable(AutoMigrate, "false");
        Assert.Equal(MigrationOutcome.AlreadyUpToDate, await EnsureSchemaAsync(db));
        Assert.Equal(before, await RootPages());
        Assert.Equal(db.Database.GetMigrations(), await db.Database.GetAppliedMigrationsAsync());
    }

    [Fact]
    public async Task SourceIdentityUpgrade_LeavesExistingBindingsUnverified()
    {
        await LibraryFixture.CopyLegacyDemoAsync(PathToDb);
        await using var db = Context();
        await EnsureSchemaAsync(db);
        await db.GetService<IMigrator>().MigrateAsync("V0_3_0_ListColumnsAsJson");
        Task<List<string>> Bindings() => db.Database.SqlQueryRaw<string>("""
            SELECT json_array(Id, FullPath, EntryFilePath, MediaBaseId) AS Value FROM MediaSources ORDER BY Id
            """).ToListAsync();
        var before = await Bindings();
        Assert.NotEmpty(before);
        Assert.Equal(MigrationOutcome.Migrated, await EnsureSchemaAsync(db));
        Assert.Equal(before, await Bindings());
        Assert.False(await db.MediaSources.AnyAsync(s => s.FileKey != null || s.EntryFileKey != null || s.SiteFailures != null));
        Assert.Equal(MigrationOutcome.AlreadyUpToDate, await EnsureSchemaAsync(db));
    }

    [Fact]
    public async Task CurrentSchemaWithoutHistory_IsNotMistakenForAnOldDatabase()
    {
        await using var db = Context();
        await db.Database.EnsureCreatedAsync();
        var before = await Schema(db);
        await Assert.ThrowsAsync<InvalidOperationException>(() => EnsureSchemaAsync(db));
        Assert.Equal(before, await Schema(db));
    }

    [Fact]
    public async Task ConfiguredPath_WithSemicolon_OpensOnlyThatFile()
    {
        var config = new DatabaseConfig { Path = PathToDb + ";other.db" };
        await using var db = new MediaDbContext(new DbContextOptionsBuilder<MediaDbContext>()
            .UseSqlite(config.GetConnectionString()).Options);
        Assert.Equal(MigrationOutcome.DatabaseCreated, await EnsureSchemaAsync(db));
        Assert.True(File.Exists(config.Path));
        Assert.False(File.Exists(PathToDb));
        SqliteConnection.ClearPool((SqliteConnection)db.Database.GetDbConnection());
    }
}
