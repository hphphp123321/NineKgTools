using Microsoft.Data.Sqlite;
using YamlDotNet.Serialization;

namespace NineKgTools.Core.Services.Configs;

public class DatabaseConfig
{
    [YamlMember(Alias = "path", Description = "数据库文件保存路径")]
    public string Path { get; set; } = "Database/database.db";

    /// <summary>
    /// 获取默认数据库的连接字符串
    /// </summary>
    public string GetConnectionString() => new SqliteConnectionStringBuilder { DataSource = Path }.ToString();

    public DatabaseConfig Copy()
    {
        return new DatabaseConfig
        {
            Path = Path
        };
    }
}
