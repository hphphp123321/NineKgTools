using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Vectors;
using Serilog;

namespace NineKgTools.Desktop.Services;

/// <summary>
/// 不打开还有其他硬链接的数据库。
/// 用硬链接复制的数据目录（如 <c>cp -al</c>）有自己的单实例锁，里面的数据库却和原来的是同一个文件，
/// 而 SQLite 的 WAL 按路径各存一份。两份同时运行不会报错，但会损坏数据库、丢失数据。
/// 只在 macOS 和 Linux 上检查。Windows 上每个用户只能运行一份，不会同时打开两份副本。
/// </summary>
internal static class HardLinkedDatabase
{
    private const int Attempts = 3;

    /// <summary>
    /// 检查主库，必须在打开它之前调用。不能安全打开，或者核实不了时抛出异常，这时不能继续启动。
    /// </summary>
    /// <param name="config">相对路径按当前目录解析，和打开数据库时一致。</param>
    /// <param name="readStatus">只有测试会替换，用来模拟读取失败。</param>
    public static void ThrowIfLibraryIsUnsafe(Config config, Func<string, UnixFile.Status?>? readStatus = null)
    {
        if (OperatingSystem.IsWindows()) return;
        var reason = WhyNotToOpen(config.Database.GetConnectionString(), readStatus ?? UnixFile.ReadStatus);
        if (reason != null) throw new InvalidOperationException($"没有启动，因为数据库 {reason}");
    }

    /// <summary>
    /// 每次创建向量服务时检查向量库。它可能在运行中才启用或换位置，只在启动时看一次不够。
    /// 向量库可以重建，所以和它的其他错误一样处理：记下原因，不使用向量功能，不影响主程序。
    /// </summary>
    public static void GuardVectors(IServiceCollection services)
    {
        if (OperatingSystem.IsWindows()) return;
        var create = services.Last(service => service.ServiceType == typeof(VectorService)).ImplementationFactory!;
        string? refused = null;
        services.AddSingleton<VectorService>(provider =>
        {
            // 没有启用，或者连接串写错时，这里已经是 null。对象刚创建，还没有打开数据库。
            if (create(provider) is not VectorService vectors) return null!;
            // 返回 null 时，每次用到都会重新走到这里。同一个原因只查一次、只记一次。
            if (vectors.ConnectionString != refused)
            {
                var reason = WhyNotToOpen(vectors.ConnectionString, UnixFile.ReadStatus);
                if (reason == null) return vectors;
                Log.Error("不使用向量功能，因为向量库 {Reason}", reason);
                refused = vectors.ConnectionString;
            }
            vectors.Dispose();
            return null!;
        });
    }

    // 可以打开时返回 null。只有确认文件还不存在才算首次创建，其他原因读不到时不能当成没问题。
    private static string? WhyNotToOpen(string connectionString, Func<string, UnixFile.Status?> readStatus)
    {
        var options = new SqliteConnectionStringBuilder(connectionString);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                // 目录本来就有多个链接。位置写成目录这种错误，留给打开数据库时报告。
                if (SqliteFile.Resolve(options) is not { } path || Directory.Exists(path) ||
                    readStatus(path) is not { Links: > 1 }) return null;
                return $"{Path.GetFullPath(path)} 还有其他硬链接。另一个目录里的副本（例如用 cp -al 复制的数据目录）" +
                       "和它是同一个文件，两份同时使用会损坏数据库。请先退出所有实例并备份，再删除不需要的副本，" +
                       "或用普通复制重新做一份。";
            }
            catch (IOException) when (attempt < Attempts)
            {
                Thread.Sleep(200); // 网络盘或刚唤醒的硬盘可能暂时读不到
            }
            catch (IOException ex)
            {
                return $"{options.DataSource} 读取失败（{ex.Message}），不能确认它有没有其他硬链接。请检查文件权限和磁盘后重新启动。";
            }
        }
    }
}
