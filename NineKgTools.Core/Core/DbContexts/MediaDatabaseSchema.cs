using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace NineKgTools.Core.DbContexts;

/// <summary>只读核对业务结构和 EF 历史。参照结构来自同一程序集的迁移，不再维护一份手写表清单。</summary>
internal static class MediaDatabaseSchema
{
    private const string Initial = "20260703150649_V0_2_2_InitialCreate";
    private const string FavoriteTime = "20260703150808_V0_2_2_AddMediaFavoriteCreatedTime";
    private const string HistoryTable = "__EFMigrationsHistory";
    private const string LockTable = "__EFMigrationsLock";

    internal sealed record SchemaVersion(string? LastMigration, bool NeedsBaseline = false);

    private sealed record Feature(string TableName, string Kind, string Name, string Definition);

    // 只缓存不可变的结构描述。临时 SQLite 连接和 DbContext 在构建完参照后立即释放。
    private static readonly Lazy<Dictionary<string, HashSet<Feature>>> References = new(BuildReferences);

    private static Dictionary<string, HashSet<Feature>> BuildReferences()
    {
        using var reference = new MediaDbContext(new DbContextOptionsBuilder<MediaDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        reference.Database.OpenConnection();
        var migrator = reference.GetService<IMigrator>();
        var versions = new Dictionary<string, HashSet<Feature>>();
        foreach (var migration in reference.Database.GetMigrations())
        {
            migrator.Migrate(migration);
            versions.Add(migration, ReadFeatures(reference).ToHashSet());
        }
        return versions;
    }

    public static async Task<bool> IsEmptyAsync(MediaDbContext db, CancellationToken ct)
    {
        if (await db.Database.SqlQueryRaw<int>(
                "SELECT 1 AS Value FROM main.sqlite_schema WHERE name NOT GLOB 'sqlite_*'").AnyAsync(ct))
            return false;
        var marked = await db.Database.SqlQueryRaw<int>("""
            SELECT 1 AS Value FROM pragma_application_id, pragma_user_version
            WHERE application_id <> 0 OR user_version <> 0
            """).AnyAsync(ct);
        if (marked) throw Invalid("数据库无业务表但带有其他应用或版本标记");
        return true;
    }

    public static async Task<SchemaVersion> InspectAsync(MediaDbContext db, string[] migrations, CancellationToken ct)
    {
        if (await IsEmptyAsync(db, ct)) return new SchemaVersion(null);
        var actual = (await ReadFeatures(db).ToListAsync(ct)).ToHashSet();

        var hasHistory = actual.Any(f => f.TableName == HistoryTable);
        var hasLockTable = actual.Any(f => f.TableName == LockTable);
        var reference = References.Value[migrations[^1]];

        // 不读取尚未验证过的元数据表，也不删除其他进程留下的迁移锁。
        if (hasLockTable)
        {
            VerifyTable(actual, reference, LockTable);
            if (await db.Database.SqlQueryRaw<int>("SELECT Id AS Value FROM __EFMigrationsLock").AnyAsync(ct))
                throw Invalid("检测到未释放的 EF 迁移锁，请先确认其他实例已停止");
        }

        string version;
        if (hasHistory)
        {
            VerifyTable(actual, reference, HistoryTable);
            var applied = (await db.Database.GetAppliedMigrationsAsync(ct)).ToArray();
            if (applied.Length == 0 || !applied.SequenceEqual(migrations.Take(applied.Length)))
                throw Invalid($"迁移历史不连续或包含未知版本 [{string.Join(", ", applied)}]，程序支持到 {migrations[^1]}");
            version = applied[^1];
        }
        else
        {
            // 只有已知的两个旧版允许补登。后续迁移即使只改数据，也不得凭结构跳过。
            version = actual.Any(f => f is { TableName: "MediaFavorite", Kind: "列", Name: "CreatedTime" })
                ? FavoriteTime : Initial;
        }

        var expected = References.Value[version].Where(f => f.TableName switch
        {
            HistoryTable => hasHistory,
            LockTable => hasLockTable,
            _ => true
        }).ToHashSet();
        if (!actual.SetEquals(expected))
        {
            var difference = expected.Except(actual).FirstOrDefault() ?? actual.Except(expected).First();
            throw Invalid($"数据库结构与 {version} 不符，请核对{difference.Kind} {difference.TableName}.{difference.Name}");
        }
        return new SchemaVersion(version, !hasHistory);
    }

    private static void VerifyTable(HashSet<Feature> actual, HashSet<Feature> reference, string name)
    {
        if (!reference.Where(f => f.TableName == name).ToHashSet().SetEquals(actual.Where(f => f.TableName == name)))
            throw Invalid($"迁移元数据表 {name} 结构异常");
    }

    private static InvalidOperationException Invalid(string reason) =>
        new($"{reason}。已停止启动，请核对数据库路径、备份和程序版本，勿使用重置开关修复。");

    // 比较 SQLite 解析后的结构，忽略建表 SQL 的换行、引号和列顺序。保留复合键顺序和索引排序规则。
    // 旧版 EnsureCreated 的收藏时间没有 SQL 默认值，迁移版使用最小时间。只放行这一处已知差异。
    private static IQueryable<Feature> ReadFeatures(MediaDbContext db) =>
        db.Database.SqlQueryRaw<Feature>("""
            WITH objects AS (
                SELECT name, type, sql FROM main.sqlite_schema WHERE name NOT GLOB 'sqlite_*'
            )
            SELECT name AS TableName, type AS Kind, name AS Name,
                   CASE WHEN type = 'table' THEN CAST(instr(upper(sql), 'AUTOINCREMENT') > 0 AS TEXT)
                        ELSE '' END AS Definition
            FROM objects WHERE type <> 'index'
            UNION ALL
            SELECT t.name, '列', c.name,
                   printf('%s/%d/%d/%d/%Q', upper(c.type), c."notnull", c.pk, c.hidden,
                       CASE WHEN t.name = 'MediaFavorite' AND c.name = 'CreatedTime'
                                  AND c.dflt_value = '''0001-01-01 00:00:00''' THEN NULL
                            ELSE c.dflt_value END)
            FROM objects t, pragma_table_xinfo(t.name) c WHERE t.type = 'table'
            UNION ALL
            SELECT t.name, '外键', f."from",
                   printf('%d/%d/%Q/%Q/%s/%s/%s', f.id, f.seq, f."table", f."to", f.on_update, f.on_delete, f.match)
            FROM objects t, pragma_foreign_key_list(t.name) f WHERE t.type = 'table'
            UNION ALL
            SELECT t.name, '索引', i.name,
                   printf('%d/%s/%d/%d/%Q/%d/%Q', i."unique", i.origin, i.partial, x.seqno, x.name, x."desc", x.coll)
            FROM objects t, pragma_index_list(t.name) i, pragma_index_xinfo(i.name) x
            WHERE t.type = 'table' AND x."key" = 1
            """);
}
