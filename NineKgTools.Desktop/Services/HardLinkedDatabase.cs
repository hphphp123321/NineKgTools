using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Services.Vectors;
using Serilog;

namespace NineKgTools.Desktop.Services;

/// <summary>
/// 不使用还有其他硬链接的数据库。
/// 用硬链接复制的数据目录（如 <c>cp -al</c>）有自己的单实例锁，里面的数据库却和原来的是同一个文件，
/// 而 SQLite 的 WAL 按路径各存一份。两份同时运行不会报错，但会损坏数据库、丢失数据。
/// 只在 macOS 和 Linux 上检查。Windows 上每个用户只能运行一份，不会同时打开两份副本。
/// </summary>
/// <remarks>
/// 检查放在打开以后、执行第一条语句之前。这时 SQLite 能报告实际打开的是哪个文件，
/// file: 形式、".." 和符号链接都不用自己解释。它也只读过文件头，还没有加锁或碰 WAL，关闭后不留痕迹。
/// </remarks>
internal static class HardLinkedDatabase
{
    private const int Attempts = 3;

    /// <summary>主库不能安全使用，或者核实不了时，第一次打开它会抛出异常，启动随之停止。</summary>
    /// <param name="services">已经注册了 <see cref="MediaDbContext"/>。</param>
    /// <param name="readStatus">只有测试会替换，用来模拟读取失败。</param>
    public static void GuardLibrary(IServiceCollection services, Func<string, UnixFile.Status>? readStatus = null)
    {
        if (OperatingSystem.IsWindows()) return;
        var guard = new LibraryGuard(readStatus ?? UnixFile.ReadStatus);
        services.ConfigureDbContext<MediaDbContext>(options => options.AddInterceptors(guard));
    }

    /// <summary>
    /// 每次创建向量服务时检查向量库。它可能在运行中才启用，只在启动时看一次不够。
    /// 向量库可以重建，所以和它的其他错误一样处理：记下原因，不使用向量功能，不影响主程序。
    /// </summary>
    public static void GuardVectors(IServiceCollection services)
    {
        if (OperatingSystem.IsWindows()) return;
        var create = services.Last(service => service.ServiceType == typeof(VectorService)).ImplementationFactory!;
        string? refused = null;
        services.AddSingleton<VectorService>(provider =>
        {
            // 没有启用，或者连接串写错时，这里已经是 null。
            if (create(provider) is not VectorService vectors) return null!;
            // 返回 null 时，之后用到还可能走到这里。同一个原因只查一次、只记一次。
            if (vectors.ConnectionString != refused)
            {
                if (WhyNotToUseVectors(vectors.ConnectionString) is not { } reason) return vectors;
                Log.Error("不使用向量功能，因为{Reason}", reason);
                refused = vectors.ConnectionString;
            }
            vectors.Dispose();
            return null!;
        });
    }

    private static string? WhyNotToUseVectors(string connectionString)
    {
        try
        {
            var options = new SqliteConnectionStringBuilder(connectionString) { Pooling = false };
            using var connection = new SqliteConnection(options.ToString());
            connection.Open();
            return WhyNotToUse(connection, UnixFile.ReadStatus);
        }
        catch (Exception ex)
        {
            // 连接串里可能有密码，不能写进日志，只指出是哪一项配置。
            return $"向量库打不开，请检查 ai.vector.db.connection_string。{ex.Message}";
        }
    }

    /// <summary>可以使用时返回 null。核实不了时不能当成没问题。</summary>
    private static string? WhyNotToUse(DbConnection opened, Func<string, UnixFile.Status> readStatus)
    {
        var database = opened.DataSource; // 打开以后是实际文件的绝对路径，内存库和临时库为空
        if (database == "") return null;
        // 程序运行时或异常退出后复制，会连同这几个文件一起链接。只把数据库换成独立的文件，两份仍会共用它们。
        string[] files = [database, database + "-wal", database + "-shm", database + "-journal"];
        return files.Select(file => WhyNotToUse(file, optional: file != database, readStatus)).FirstOrDefault(reason => reason != null);
    }

    private static string? WhyNotToUse(string file, bool optional, Func<string, UnixFile.Status> readStatus)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var links = readStatus(file).Links;
                if (links == 1) return null;
                if (links == 0) throw new IOException("文件系统没有报告链接数");
                return $"数据库文件 {file} 还有其他硬链接。另一个目录里的副本（例如用 cp -al 复制的数据目录）" +
                       "和它是同一个文件，两份同时使用会损坏数据库。请先退出所有实例并备份，再删掉整个副本，" +
                       "需要时用普通复制重新做一份。不要只替换其中一个文件，数据库和它的 -wal、-shm 是一套。";
            }
            catch (FileNotFoundException) when (optional)
            {
                return null;
            }
            catch (IOException) when (attempt < Attempts)
            {
                Thread.Sleep(200); // 网络盘或刚唤醒的硬盘可能暂时读不到
            }
            catch (IOException ex)
            {
                return $"数据库文件 {file} 读取失败（{ex.Message}），不能确认它有没有其他硬链接。请检查文件权限和磁盘后重新启动。";
            }
        }
    }

    private sealed class LibraryGuard(Func<string, UnixFile.Status> readStatus) : DbConnectionInterceptor
    {
        private volatile bool _passed;

        public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
        {
            // 只查第一次。运行期间数据目录被复制时，不能启动的是那份副本，正在运行的这份不受影响。
            if (_passed) return;
            if (WhyNotToUse(connection, readStatus) is { } reason)
                throw new InvalidOperationException($"没有启动，因为{reason}");
            _passed = true;
        }

        public override Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            ConnectionOpened(connection, eventData);
            return Task.CompletedTask;
        }
    }
}
