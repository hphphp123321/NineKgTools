using Microsoft.Data.Sqlite;
using NineKgTools.Core.Services.Configs;

namespace NineKgTools.Desktop.Services;

/// <summary>
/// 数据库文件有多个硬链接时拒绝启动。
/// 用硬链接复制的数据目录（如 <c>cp -al</c>）有自己的单实例锁，里面的数据库却和原来的是同一个文件，
/// 而 SQLite 的 WAL 按路径各存一份。两份同时运行不会报错，但会损坏数据库、丢失数据。
/// </summary>
internal static class HardLinkedDatabase
{
    /// <summary>必须在打开任何数据库连接之前调用。相对路径按当前目录解析，和打开数据库时一致。</summary>
    public static void ThrowIfAny(Config config)
    {
        // Windows 上每个用户只能运行一份，不会同时打开两份副本。
        if (OperatingSystem.IsWindows()) return;

        var linked = DatabaseFiles(config).Select(Path.GetFullPath).Where(HasOtherLinks).ToList();
        if (linked.Count == 0) return;
        throw new InvalidOperationException(
            $"数据库 {string.Join("、", linked)} 还有其他硬链接。另一个目录里的副本（例如用 cp -al 复制的数据目录）" +
            "和它是同一个文件，两份同时使用会损坏数据库，因此没有启动。请先退出所有实例并备份，" +
            "再删除不需要的副本，或把其中一份换成普通复制出来的独立文件。");
    }

    private static bool HasOtherLinks(string path)
    {
        // 数据库还不存在时打不开，这是首次启动。没有权限等问题留给打开数据库时报告。
        using var file = UnixFile.Open(path);
        return !file.IsInvalid && UnixFile.GetStatus(file) is { Links: > 1 };
    }

    private static IEnumerable<string> DatabaseFiles(Config config)
    {
        if (!string.IsNullOrEmpty(config.Database.Path)) yield return config.Database.Path;
        // 向量功能可以在运行中开启，所以不管现在有没有启用都检查。
        if (VectorFile(config.Ai.Vector?.Db?.ConnectionString) is { } vectors) yield return vectors;
    }

    // 和 VectorService 的规则一致：内存库和 file: 形式没有可以检查的路径。写错的连接串由它报告，不影响启动。
    private static string? VectorFile(string? connectionString)
    {
        try
        {
            var options = new SqliteConnectionStringBuilder(connectionString);
            return options.Mode == SqliteOpenMode.Memory || options.DataSource is "" or ":memory:" ||
                   options.DataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
                ? null
                : options.DataSource;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}
