using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Serilog;

namespace NineKgTools.Core.DbContexts;

/// <summary>启动成功的前提是业务表与最新迁移一致。任何预检或迁移失败都必须阻止业务初始化。</summary>
public static class MediaDbContextMigrator
{
    public enum MigrationOutcome
    {
        DatabaseReset,
        DatabaseCreated,
        Baselined,
        Migrated,
        AlreadyUpToDate
    }

    public static async Task<MigrationOutcome> EnsureSchemaAsync(MediaDbContext db, CancellationToken ct = default)
    {
        var reset = string.Equals(Environment.GetEnvironmentVariable("NINEKG_RESET_DB"), "true",
            StringComparison.OrdinalIgnoreCase);
        var autoMigrate = !string.Equals(Environment.GetEnvironmentVariable("NINEKG_DB_AUTO_MIGRATE"), "false",
            StringComparison.OrdinalIgnoreCase);
        var migrations = db.Database.GetMigrations().ToArray();
        if (migrations.Length == 0)
            throw new InvalidOperationException("程序中未找到媒体库迁移，已停止启动。");

        try
        {
            if (reset)
            {
                // 即使显式请求开发重置，也不能误删指向其他应用的数据库。
                await MediaDatabaseSchema.InspectAsync(db, migrations, ct);
                Log.Warning("NINEKG_RESET_DB=true，删除并重建媒体库，所有原有数据将被清空");
                await db.Database.EnsureDeletedAsync(ct);
            }

            // 直接打开连接，保留无法访问、无权限或文件损坏等原始错误。
            await db.Database.OpenConnectionAsync(ct);
            try
            {
                var outcome = await UpgradeAsync(db, migrations, autoMigrate, ct);
                Log.Information("媒体库迁移检查完成，版本 {Version}，结果 {Outcome}", migrations[^1], outcome);
                return reset ? MigrationOutcome.DatabaseReset : outcome;
            }
            finally
            {
                await db.Database.CloseConnectionAsync();
            }
        }
        catch (Exception ex)
        {
            // 启动中止时池化连接仍可能持有 WAL 文件。让 SQLite 自行收尾，不能手动删除日志文件。
            var connection = (SqliteConnection)db.Database.GetDbConnection();
            SqliteConnection.ClearPool(connection);
            if (ex is not SqliteException) throw;
            throw new InvalidOperationException(
                $"无法打开或升级媒体库 {connection.DataSource}。请检查文件权限、其他写入进程和备份。{ex.Message}", ex);
        }
    }

    private static async Task<MigrationOutcome> UpgradeAsync(
        MediaDbContext db, string[] migrations, bool autoMigrate, CancellationToken ct)
    {
        // 仅对空库启用 EF SQLite 首次建库使用的 WAL。日志模式需在事务外设置。
        if (await MediaDatabaseSchema.IsEmptyAsync(db, ct))
            await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode = WAL", ct);

        // SQLite 默认 BEGIN IMMEDIATE。先排除其他写入者，随后在同一事务内预检、补登、迁移、复核。
        // 在已打开的连接上先取得写锁，再交给 EF。直接调用 EF BeginTransactionAsync
        // 在 SQLITE_BUSY 时会留下额外的打开计数，使外层 CloseConnectionAsync 无法关闭文件。
        await using var transaction = await db.Database.GetDbConnection().BeginTransactionAsync(ct);
        await using var enlisted = await db.Database.UseTransactionAsync(transaction, ct);
        var current = await MediaDatabaseSchema.InspectAsync(db, migrations, ct);
        var isNew = current.LastMigration == null;
        var pending = migrations.Skip(Array.IndexOf(migrations, current.LastMigration) + 1).ToArray();
        if (!isNew && pending.Length > 0 && !autoMigrate)
            throw new InvalidOperationException(
                $"媒体库版本 {current.LastMigration}，待执行迁移 [{string.Join(", ", pending)}]。" +
                "NINEKG_DB_AUTO_MIGRATE=false，已停止启动。请停止其他实例、备份数据库并使用匹配的版本，" +
                "或在升级时设置 NINEKG_DB_AUTO_MIGRATE=true 后重启。");

        if (current.NeedsBaseline)
        {
            var history = db.GetService<IHistoryRepository>();
            await db.Database.ExecuteSqlRawAsync(history.GetCreateScript(), ct);
            foreach (var id in migrations.Take(migrations.Length - pending.Length))
            {
                var row = new HistoryRow(id, ProductInfo.GetVersion());
                await db.Database.ExecuteSqlRawAsync(history.GetInsertScript(row), ct);
            }
        }

        if (pending.Length > 0)
        {
            Log.Information("应用媒体库迁移 {Pending}", string.Join(", ", pending));
            await db.Database.MigrateAsync(ct);
        }

        if (pending.Length > 0 || current.NeedsBaseline)
        {
            var updated = await MediaDatabaseSchema.InspectAsync(db, migrations, ct);
            if (updated.NeedsBaseline || updated.LastMigration != migrations[^1])
                throw new InvalidOperationException("迁移后数据库版本不符合预期，已停止启动。");
            await VerifyIntegrityAsync(db, ct);
        }

        await transaction.CommitAsync(ct);
        if (isNew) return MigrationOutcome.DatabaseCreated;
        if (pending.Length > 0) return MigrationOutcome.Migrated;
        return current.NeedsBaseline ? MigrationOutcome.Baselined : MigrationOutcome.AlreadyUpToDate;
    }

    private static async Task VerifyIntegrityAsync(MediaDbContext db, CancellationToken ct)
    {
        var integrity = await db.Database.SqlQueryRaw<string>("PRAGMA integrity_check").ToListAsync(ct);
        if (integrity is not ["ok"])
            throw new InvalidOperationException($"媒体库完整性检查失败，迁移无法提交。{integrity.FirstOrDefault()}");

        var broken = await db.Database.SqlQueryRaw<string>(
            """SELECT "table" AS Value FROM pragma_foreign_key_check LIMIT 1""").ToListAsync(ct);
        if (broken.Count != 0)
            throw new InvalidOperationException($"媒体库外键检查失败，迁移无法提交。请核对 {broken[0]} 表和备份。");
    }
}
