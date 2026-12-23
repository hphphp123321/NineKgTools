using Microsoft.Data.Sqlite;
using Serilog;

namespace NineKgTools.Core.Services.Search;

// PRAGMA data_version 只能在同一个连接上前后比较。专用只读连接不参与 EF 或向量库写入。
internal sealed class SqliteChangeMonitor : IDisposable
{
    private SqliteConnection? _connection;
    private string? _source;
    private long _version;
    private long _revision;

    // 调用方在同一把锁下读取并释放连接。无法核对版本时禁止复用快照。
    public long? Read(string connectionString)
    {
        try
        {
            if (_connection == null || _source != connectionString)
            {
                Dispose();
                var options = new SqliteConnectionStringBuilder(connectionString);
                if (options.Mode == SqliteOpenMode.Memory || options.DataSource is "" or ":memory:") return null;
                options.Mode = SqliteOpenMode.ReadOnly;
                options.Cache = SqliteCacheMode.Private;
                options.Pooling = false;
                options.DefaultTimeout = 1;
                _connection = new SqliteConnection(options.ToString());
                _connection.Open();
                _source = connectionString;
                _revision++;
            }

            if (!File.Exists(_connection.DataSource))
            {
                Dispose();
                return null;
            }
            using var command = _connection.CreateCommand();
            command.CommandText = "PRAGMA data_version";
            var current = (long)command.ExecuteScalar()!;
            if (current != _version)
            {
                _version = current;
                _revision++;
            }
            return _revision;
        }
        catch (Exception ex)
        {
            // 核对版本只为了复用缓存，任何原因失败都不能影响搜索。
            // 驱动打开失败时抛出的不一定是 SqliteException，例如连接串带了密码而 SQLite 不支持加密。
            Dispose();
            Log.Debug("无法核对 SQLite 提交版本，跳过搜索缓存。原因 {Reason}", ex.GetType().Name);
            return null;
        }
    }

    public void Dispose()
    {
        _connection?.Dispose();
        _connection = null;
    }
}
