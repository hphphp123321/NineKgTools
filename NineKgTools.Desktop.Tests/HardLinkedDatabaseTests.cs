using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Logger;
using NineKgTools.Core.Services.Vectors;
using NineKgTools.Desktop.Services;
using Xunit;

namespace NineKgTools.Desktop.Tests;

// 从真实启动入口验证的部分在 SingleInstanceTests。
public sealed class HardLinkedDatabaseTests : IDisposable
{
    // 目录名带空格和汉字，file: 形式里转不转义都要认得。
    private readonly string _root = Directory.CreateTempSubdirectory("ninekg 链接-").FullName;
    private readonly Config _config;

    private string Library => Path.Combine(_root, "library.db");
    private string Vectors => Path.Combine(_root, "vectors.db");

    public HardLinkedDatabaseTests() => _config = new Config
    {
        App = new() { Proxy = new() },
        Database = new() { Path = Library },
        Log = new(),
        Cache = new() { Path = Path.Combine(_root, "cache") },
        Ai = new() { OpenAi = new(), Vector = new() { Db = new() { ConnectionString = $"Data Source={Vectors}" } } },
        Source = new() { WatchFolders = [] },
        Files = new(),
        Tasks = new(),
        TagMatching = new(),
        Search = new(),
        Identification = new(),
        Website = new() { Priority = new(), DLsite = new(), Bangumi = new() }
    };

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static void Link(string target, string link)
    {
        using var ln = Process.Start("ln", [target, link]);
        ln.WaitForExit();
        Assert.Equal(0, ln.ExitCode);
    }

    // 驱动和 SQLite 的规则不少，直接和它们真正打开的文件比对。{0} 是测试目录。
    [Theory]
    [InlineData("{0}/a.db")]
    [InlineData("{0}/a.db?mode=memory")] // 不是 file: 开头，问号也是文件名
    [InlineData("{0}/missing/../a.db")] // 前一段不存在，SQLite 也能打开
    [InlineData("{0}/link/../a.db")] // 先换成链接的目标，再回到上一级
    [InlineData("{0}//link/./a.db/")]
    [InlineData("file:{0}/missing/%2E%2E/link/../a.db")]
    [InlineData("file:{0}/a.db")]
    [InlineData("file://{0}/a.db?mode=rwc&cache=shared")]
    [InlineData("file://localhost{0}/a.db#?mode=memory")]
    [InlineData("file:{0}/a%20b%2edb")]
    [InlineData("file:{0}/%E5%BA%93.db?x")]
    [InlineData("file:{0}/x%2.db")] // 不完整的转义保持原样
    [InlineData("file:{0}/a.db%00ignored")]
    [InlineData("file:{0}/a.db?MODE=memory")]
    [InlineData("file:{0}/a.db?mode=memory&mode=rwc")]
    [InlineData("file:{0}/a.db?mode=rwc", SqliteOpenMode.Memory)] // 网址里的 mode 优先
    [InlineData("file:{0}/a.db?mode=memory")]
    [InlineData("file:{0}/a.db?cache=shared&mode=mem%6Fry")]
    [InlineData("file:{0}/a.db", SqliteOpenMode.Memory)]
    [InlineData("{0}/a.db", SqliteOpenMode.Memory)]
    [InlineData("file::memory:?cache=shared")]
    [InlineData("file:")]
    [InlineData(":memory:")]
    [InlineData("")]
    public void ResolvesTheFileSqliteReallyOpens(string source, SqliteOpenMode mode = SqliteOpenMode.ReadWriteCreate)
    {
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(Path.Combine(_root, "real", "dir"));
        File.CreateSymbolicLink(Path.Combine(_root, "link"), "real/dir");
        var options = new SqliteConnectionStringBuilder
        {
            DataSource = source.Replace("{0}", _root),
            Mode = mode,
            Pooling = false
        };
        using var connection = new SqliteConnection(options.ToString());
        connection.Open();

        // 打开以后，驱动报告的是实际文件的绝对路径，内存库和临时库为空。
        var resolved = SqliteFile.Resolve(options);
        if (connection.DataSource == "") Assert.Null(resolved);
        else Assert.Equal(UnixFile.ReadStatus(connection.DataSource), UnixFile.ReadStatus(resolved!));
    }

    [Fact]
    public void Library_MayBeOpenedWhenItIsTheOnlyLink()
    {
        if (OperatingSystem.IsWindows()) return;
        HardLinkedDatabase.ThrowIfLibraryIsUnsafe(_config); // 首次启动，还没有数据库

        File.WriteAllText(Library, "");
        File.Copy(Library, Path.Combine(_root, "copy.db"));
        HardLinkedDatabase.ThrowIfLibraryIsUnsafe(_config);

        // 符号链接不是第二份文件，SQLite 会按真实路径存放 WAL。
        File.CreateSymbolicLink(Path.Combine(_root, "symlink.db"), Library);
        _config.Database.Path = Path.Combine(_root, "symlink.db");
        HardLinkedDatabase.ThrowIfLibraryIsUnsafe(_config);

        _config.Database.Path = "file:library?mode=memory";
        HardLinkedDatabase.ThrowIfLibraryIsUnsafe(_config);
    }

    [Fact]
    public void Library_IsRefusedUntilTheOtherLinkIsGone()
    {
        if (OperatingSystem.IsWindows()) return;
        File.WriteAllText(Library, "");
        Link(Library, Path.Combine(_root, "copy.db"));
        File.CreateSymbolicLink(Path.Combine(_root, "symlink.db"), Library);
        foreach (var path in new[]
                 {
                     Library, Path.Combine(_root, "symlink.db"), $"{_root}/missing/../library.db", $"file:{Library}?mode=rw"
                 })
        {
            _config.Database.Path = path;
            var error = Assert.Throws<InvalidOperationException>(() => HardLinkedDatabase.ThrowIfLibraryIsUnsafe(_config));
            Assert.Contains("还有其他硬链接", error.Message);
        }

        // 按提示删掉副本后就能启动。
        File.Delete(Path.Combine(_root, "copy.db"));
        HardLinkedDatabase.ThrowIfLibraryIsUnsafe(_config);
    }

    [Fact]
    public void Library_ThatCannotBeVerifiedIsNotMistakenForAFirstRun()
    {
        if (OperatingSystem.IsWindows()) return;
        // 指向自己的链接：文件在那里，但系统读不到。
        File.CreateSymbolicLink(Library, Library);
        var error = Assert.Throws<InvalidOperationException>(() => HardLinkedDatabase.ThrowIfLibraryIsUnsafe(_config));
        Assert.Contains("不能确认它有没有其他硬链接", error.Message);

        // 无法还原的文件名，不知道会打开哪个文件。
        _config.Database.Path = $"file:{_root}/%FF.db";
        error = Assert.Throws<InvalidOperationException>(() => HardLinkedDatabase.ThrowIfLibraryIsUnsafe(_config));
        Assert.Contains("不能确认它有没有其他硬链接", error.Message);
    }

    [Theory]
    [InlineData(1, "还有其他硬链接")] // 暂时读不到，重试后看到了真实的链接数
    [InlineData(100, "disk I/O error")] // 一直读不到，说明系统给出的原因
    public void Library_ReadErrorsAreRetriedButNeverIgnored(int failures, string expected)
    {
        if (OperatingSystem.IsWindows()) return;
        var calls = 0;
        UnixFile.Status? Read(string path) =>
            ++calls <= failures ? throw new IOException("disk I/O error") : new UnixFile.Status(1, 1, Links: 2);
        var error = Assert.Throws<InvalidOperationException>(() => HardLinkedDatabase.ThrowIfLibraryIsUnsafe(_config, Read));
        Assert.Contains(expected, error.Message);
        Assert.InRange(calls, 2, 5);
    }

    // 关闭数据库文件的任意一个句柄，都会释放 SQLite 在本进程里对它持有的锁，所以检查时不能打开文件。
    // 向量库和主库配成同一个文件时，检查向量库的时候主库正在使用。
    [Fact]
    public async Task Vectors_CheckKeepsTheLocksOfALibraryInTheSameFile()
    {
        if (!OperatingSystem.IsLinux()) return; // 只有 Linux 能直接看到进程持有的锁
        await using var connection = new SqliteConnection($"Data Source={Library};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=wal; CREATE TABLE t (x);";
        command.ExecuteNonQuery();
        var held = $":{UnixFile.ReadStatus(Library)!.Value.Inode} "; // 每一行里写作“设备号:inode ”
        _config.Ai.Vector.Db.ConnectionString = $"Data Source={Library}";

        await using var app = BuildApp(useAi: true);
        Assert.True(CanUseVectors(app));
        Assert.Contains(held, File.ReadAllText("/proc/locks"));
    }

    // 向量库有问题时只停用向量功能，和它出其他错误时一样。
    [Fact]
    public async Task Vectors_AreNotOpenedWhileAnotherLinkExists()
    {
        if (OperatingSystem.IsWindows()) return;
        File.WriteAllText(Vectors, "");
        Link(Vectors, Path.Combine(_root, "copy.db"));
        foreach (var source in new[] { Vectors, $"file:{Vectors}?cache=shared" })
        {
            _config.Ai.Vector.Db.ConnectionString = $"Data Source={source}";
            await using var app = BuildApp(useAi: true);
            Assert.False(CanUseVectors(app));
            // 运行中换到没有问题的文件，不用重启就能使用。
            _config.Ai.Vector.Db.ConnectionString = $"Data Source={Path.Combine(_root, "other.db")}";
            Assert.True(CanUseVectors(app));
        }

        // 启动时没有启用，运行中才启用，同样要检查。
        _config.Ai.Vector.Db.ConnectionString = $"Data Source={Vectors}";
        await using (var app = BuildApp(useAi: false))
        {
            Assert.False(CanUseVectors(app));
            _config.Ai.UseAi = true;
            Assert.False(CanUseVectors(app));
        }

        File.Delete(Path.Combine(_root, "copy.db"));
        await using var restarted = BuildApp(useAi: true);
        Assert.True(CanUseVectors(restarted));
    }

    [Theory]
    [InlineData("Data Source=vectors.db;Default Timeout=abc")]
    [InlineData("Data Source=vectors.db;Default Timeout=99999999999")]
    [InlineData("Data Source=vectors.db;Pooling=maybe")]
    [InlineData("Unknown Keyword=1")]
    public async Task Vectors_WithAMistypedConnectionStringNeverStopTheApp(string connectionString)
    {
        _config.Ai.Vector.Db.ConnectionString = connectionString;
        HardLinkedDatabase.ThrowIfLibraryIsUnsafe(_config);
        foreach (var useAi in new[] { false, true })
        {
            await using var app = BuildApp(useAi);
            Assert.False(CanUseVectors(app));
        }
    }

    // 应用里都是由依赖注入取得向量服务，启用与否在每次注入时决定。
    private sealed class VectorUser(VectorService? vectors = null)
    {
        public bool HasVectors => vectors != null;
    }

    private static bool CanUseVectors(ServiceProvider app)
    {
        using var scope = app.CreateScope();
        return scope.ServiceProvider.GetRequiredService<VectorUser>().HasVectors;
    }

    private ServiceProvider BuildApp(bool useAi)
    {
        _config.Ai.UseAi = useAi;
        _config.Ai.Vector.Enable = true;
        var store = new ConfigStore(Path.Combine(_root, "Config"), _config);
        return Program.BuildServices(store, new LoggerService(_config), DesktopPreferences.Load(_root),
            services => services.AddScoped<VectorUser>());
    }
}
