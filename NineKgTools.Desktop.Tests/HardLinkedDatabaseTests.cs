using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Hosting;
using NineKgTools.Core.Models.Search;
using NineKgTools.Core.Models.Tags;
using NineKgTools.Core.Models.Tasks;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Logger;
using NineKgTools.Core.Services.Progress;
using NineKgTools.Core.Services.Search;
using NineKgTools.Core.Services.Tags;
using NineKgTools.Core.Services.Tasks.Base;
using NineKgTools.Core.Services.Tasks.ScheduledTasks;
using NineKgTools.Core.Services.Vectors;
using NineKgTools.Desktop.Services;
using Xunit;

namespace NineKgTools.Desktop.Tests;

// 都用桌面端真实的服务容器。从启动入口验证的部分在 SingleInstanceTests。
public sealed class HardLinkedDatabaseTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ninekg 链接-").FullName;
    private readonly Config _config;

    // 主库在 real 里，link 指向 real/dir。测试目录下没有 library.db，看错路径会以为还没有建库。
    private string Library => Path.Combine(_root, "real", "library.db");
    private string Vectors => Path.Combine(_root, "vectors.db");
    private string Copy => Path.Combine(_root, "copy.db");

    public HardLinkedDatabaseTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "real", "dir"));
        _config = new Config
        {
            App = new() { Proxy = new() },
            Database = new() { Path = Library },
            Log = new(),
            Cache = new() { Path = Path.Combine(_root, "cache") },
            Ai = new()
            {
                UseAi = true,
                OpenAi = new(),
                Vector = new() { Enable = true, Db = new() { ConnectionString = $"Data Source={Vectors}" } }
            },
            Source = new() { WatchFolders = [] },
            Files = new(),
            Tasks = new(),
            TagMatching = new(),
            Search = new(),
            Identification = new(),
            Website = new() { Priority = new(), DLsite = new(), Bangumi = new() }
        };
    }

    public void Dispose()
    {
        ReleaseLibrary();
        Directory.Delete(_root, recursive: true);
    }

    // {0} 是测试目录。不管路径怎么写，检查的都是 SQLite 实际打开的文件。
    [Theory]
    [InlineData("{0}/real/library.db")]
    [InlineData("{0}/symlink.db")]
    [InlineData("{0}/missing/../real/library.db")] // 前一段不存在，SQLite 也能打开
    [InlineData("{0}/link/../library.db")] // 先换成链接的目标，再回到上一级
    [InlineData("file:{0}/link/%2E%2E/library%2Edb?cache=private")]
    public async Task Library_IsRefusedWhileAnotherLinkExists(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        AddLibrary();
        Link(Library, Copy);
        File.CreateSymbolicLink(Path.Combine(_root, "symlink.db"), Library);
        File.CreateSymbolicLink(Path.Combine(_root, "link"), "real/dir");
        _config.Database.Path = path.Replace("{0}", _root);
        var content = await File.ReadAllBytesAsync(Library);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => OpenLibraryAsync());
        Assert.Contains("还有其他硬链接", error.Message);
        // 还没有执行任何语句，所以内容没变，也没有留下 WAL。
        Assert.Equal(["library.db"], Directory.EnumerateFiles(Path.GetDirectoryName(Library)!).Select(Path.GetFileName));
        Assert.Equal(content, await File.ReadAllBytesAsync(Library));

        // 按提示删掉副本后就能打开。
        File.Delete(Copy);
        await OpenLibraryAsync();
    }

    // 程序运行时用 cp -al 复制，会连同这些文件一起硬链接。只把数据库换成普通复制的，两份仍会共用它们。
    [Theory]
    [InlineData("-wal")]
    [InlineData("-shm")]
    [InlineData("-journal")]
    public async Task Library_IsRefusedWhileItsSideFilesAreShared(string suffix)
    {
        if (OperatingSystem.IsWindows()) return;
        AddLibrary();
        File.WriteAllText(Library + suffix, "");
        Link(Library + suffix, Copy);
        var content = await File.ReadAllBytesAsync(Library);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => OpenLibraryAsync());
        Assert.Contains($"library.db{suffix} 还有其他硬链接", error.Message);
        Assert.Equal(content, await File.ReadAllBytesAsync(Library));
        Assert.True(File.Exists(Library + suffix));

        File.Delete(Copy);
        await OpenLibraryAsync();
    }

    // links 是依次读到的主库链接数，最后一个会一直重复。0 表示文件系统没有报告，-1 表示读取失败，-2 表示找不到文件。
    [Theory]
    [InlineData(null, 1)]
    [InlineData(null, -1, 1)]
    [InlineData(null, 0, 1)]
    [InlineData("library.db 还有其他硬链接", -1, 2)] // 暂时读不到，重试后看到了真实的链接数
    [InlineData("library.db 还有其他硬链接", 0, 2)]
    [InlineData("disk I/O error", -1)] // 一直读不到，说明系统给出的原因
    [InlineData("没有报告链接数", 0)]
    [InlineData("找不到文件", -2)] // 刚刚打开的文件不可能不存在
    public async Task Library_IsUsedOnlyAfterItsLinkCountIsConfirmed(string? refusal, params int[] links)
    {
        if (OperatingSystem.IsWindows()) return;
        var calls = 0;
        UnixFile.Status Read(string path) => Path.GetFileName(path) != "library.db"
            ? throw new FileNotFoundException() // 没有附属文件
            : links[Math.Min(calls++, links.Length - 1)] switch
            {
                -1 => throw new IOException("disk I/O error"),
                -2 => throw new FileNotFoundException("找不到文件"),
                var count => new(1, 1, (ulong)count)
            };
        if (refusal == null)
        {
            await OpenLibraryAsync(Read);
            return;
        }
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => OpenLibraryAsync(Read));
        Assert.Contains(refusal, error.Message);
        Assert.InRange(calls, 2, 5);
        Assert.Equal(0, new FileInfo(Library).Length); // 没有执行迁移
    }

    // 运行期间数据目录被硬链接复制时，不能启动的是那份副本，正在运行的这份照常工作。
    [Fact]
    public async Task Library_KeepsWorkingWhenItIsLinkedWhileInUse()
    {
        if (OperatingSystem.IsWindows()) return;
        await using var app = BuildApp();
        var library = app.GetRequiredService<ScopedOperation<MediaDbContext>>();
        await library.RunAsync(db => MediaDbContextMigrator.EnsureSchemaAsync(db));
        Link(Library, Copy);
        Assert.Equal(0, await library.RunAsync(db => db.Medias.CountAsync()));

        // 退出后再启动，就要先删掉副本。
        await Assert.ThrowsAsync<InvalidOperationException>(() => OpenLibraryAsync());
    }

    [Fact]
    public async Task Library_IsCreatedOnFirstRun()
    {
        await OpenLibraryAsync();
        Assert.NotEqual(0, new FileInfo(Library).Length);

        _config.Database.Path = "file:library?mode=memory"; // 没有文件可以检查
        await OpenLibraryAsync();
    }

    // 向量库有问题时只停用向量功能，和它出其他错误时一样。
    [Fact]
    public async Task Vectors_AreNotUsedWhileAnotherLinkExists()
    {
        if (OperatingSystem.IsWindows()) return;
        File.WriteAllText(Vectors, "");
        Link(Vectors, Copy);
        foreach (var source in new[] { Vectors, $"file:{Vectors}?cache=shared" })
        {
            _config.Ai.Vector.Db.ConnectionString = $"Data Source={source}";
            await using var app = BuildApp();
            Assert.False(CanUseVectors(app));
        }
        Assert.Equal(0, new FileInfo(Vectors).Length);

        // 启动时没有启用，运行中才启用，同样要检查。
        _config.Ai.UseAi = false;
        await using (var app = BuildApp())
        {
            Assert.False(CanUseVectors(app));
            _config.Ai.UseAi = true;
            Assert.False(CanUseVectors(app));
        }

        File.Delete(Copy);
        await using var restarted = BuildApp();
        Assert.True(CanUseVectors(restarted));
    }

    // 搜索会核对向量库有没有变化，也不能因此打开被拒绝的文件。
    [Fact]
    public async Task Vectors_RefusedForAnotherLinkAreNotOpenedBySearch()
    {
        if (OperatingSystem.IsWindows()) return;
        AddLibrary();
        await OpenLibraryAsync(); // 和启动时一样，先升级到现在的结构
        await using (var vectors = new SqliteConnection($"Data Source={Vectors};Pooling=False"))
        {
            vectors.Open();
            await using var command = vectors.CreateCommand();
            command.CommandText = "PRAGMA journal_mode=wal; CREATE TABLE t (x);";
            command.ExecuteNonQuery();
        }
        Link(Vectors, Copy);
        await using var app = BuildApp();
        var found = await app.GetRequiredService<GlobalSearchService>().SearchAsync(new() { Query = "a", EnableVectorSearch = true });
        Assert.Null(found.ErrorMessage);
        Assert.Equal(SearchMode.TextFallback, found.Mode);
        Assert.Equal(["copy.db", "vectors.db"], Directory.EnumerateFiles(_root, "*.db*").Select(Path.GetFileName).Order()); // 没有第二套 WAL
    }

    // 启动时和不用 AI 一样，不读取标签和媒体。定时同步只说明一次原因。
    [Fact]
    public async Task Vectors_RefusedForAnotherLinkCostNoQueries()
    {
        if (OperatingSystem.IsWindows()) return;
        AddLibrary(); // 有几百个标签和几十部作品
        File.WriteAllText(Vectors, "");
        Link(Vectors, Copy);
        _config.Ai.UseAi = false;
        await using (var first = BuildApp()) await AppBootstrap.RunStartupAsync(first); // 补齐首次启动才写入的数据

        var startups = new List<string[]>();
        foreach (var useAi in new[] { false, true })
        {
            _config.Ai.UseAi = useAi;
            var queries = new QueryRecorder();
            await using var app = BuildApp(services =>
                services.ConfigureDbContext<MediaDbContext>(options => options.AddInterceptors(queries)));
            await AppBootstrap.RunStartupAsync(app);
            startups.Add(queries.Take());
            if (!useAi) continue;

            foreach (var result in new[] { await SyncAsync<TagVectorSyncTask>(app), await SyncAsync<MediaVectorSyncTask>(app) })
            {
                Assert.False(result.Success);
                Assert.Contains("向量库不可用", result.ErrorMessage);
                Assert.Equal(0, result.FailedItems);
            }
            Assert.Empty(queries.Take());
        }
        Assert.NotEmpty(startups[0]);
        Assert.Equal(startups[0], startups[1]);
    }

    // 关闭数据库文件的任意一个句柄，都会释放 SQLite 在本进程里对它持有的锁，所以检查时不能自己打开文件。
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
        var held = $":{UnixFile.ReadStatus(Library).Inode} "; // 每一行里写作“设备号:inode ”
        _config.Ai.Vector.Db.ConnectionString = $"Data Source={Library}";

        await using var app = BuildApp();
        Assert.True(CanUseVectors(app));
        Assert.Contains(held, File.ReadAllText("/proc/locks"));
    }

    [Theory]
    [InlineData("Data Source=vectors.db;Default Timeout=abc")]
    [InlineData("Data Source=vectors.db;Default Timeout=99999999999")]
    [InlineData("Data Source=vectors.db;Pooling=maybe")]
    [InlineData("Unknown Keyword=1")]
    [InlineData("Data Source={0}/real/dir", true)] // 是目录，打不开
    [InlineData("Data Source={0}/vectors.db;Password=secret", true)] // 自带的 SQLite 不支持加密，打开时才报错
    public async Task Vectors_WithAnUnusableConnectionStringNeverStopTheApp(string connectionString, bool failsOnOpen = false)
    {
        AddLibrary();
        _config.Ai.Vector.Db.ConnectionString = connectionString.Replace("{0}", _root);
        foreach (var useAi in new[] { false, true })
        {
            _config.Ai.UseAi = useAi;
            await using var app = BuildApp();
            await AppBootstrap.RunStartupAsync(app);
            var tags = app.GetRequiredService<ScopedOperation<TagService>>();
            await tags.RunAsync(s => s.AddTopTagAsync(new TopTag { Name = $"编辑 {useAi}" }));
            // Windows 上没有这项检查，打不开的向量库要到使用时才报告。
            if (!OperatingSystem.IsWindows() || !failsOnOpen) Assert.False(CanUseVectors(app));
        }
    }

    private void AddLibrary() => File.Copy(Path.Combine(AppContext.BaseDirectory, "seed", "demo.db"), Library);

    private static void Link(string target, string link)
    {
        using var ln = Process.Start("ln", [target, link]);
        ln.WaitForExit();
        Assert.Equal(0, ln.ExitCode);
    }

    private async Task OpenLibraryAsync(Func<string, UnixFile.Status>? readStatus = null)
    {
        await using var app = BuildApp(services =>
        {
            if (readStatus != null) HardLinkedDatabase.GuardLibrary(services, readStatus);
        });
        await app.GetRequiredService<ScopedOperation<MediaDbContext>>().RunAsync(db => MediaDbContextMigrator.EnsureSchemaAsync(db));
        ReleaseLibrary();
    }

    // 连接池还占着文件时，Windows 上删不掉测试目录。
    private void ReleaseLibrary()
    {
        using var library = new SqliteConnection(_config.Database.GetConnectionString());
        SqliteConnection.ClearPool(library);
    }

    private static Task<TaskResult> SyncAsync<T>(ServiceProvider app) where T : ScheduledTaskBase =>
        app.GetRequiredService<ScopedOperation<T>>().RunAsync(task => task.ExecuteAsync(
            app.GetRequiredService<TaskProgressService>().CreateProgressReporter(task.TaskId, task.TaskName)));

    // 应用里都是由依赖注入取得向量服务，启用与否在注入时决定。
    private sealed class VectorUser(VectorService? vectors = null)
    {
        public bool HasVectors => vectors != null;
    }

    private static bool CanUseVectors(ServiceProvider app)
    {
        using var scope = app.CreateScope();
        return scope.ServiceProvider.GetRequiredService<VectorUser>().HasVectors;
    }

    private ServiceProvider BuildApp(Action<IServiceCollection>? configure = null)
    {
        var store = new ConfigStore(Path.Combine(_root, "Config"), _config);
        return Program.BuildServices(store, new LoggerService(_config), DesktopPreferences.Load(_root), services =>
        {
            services.AddScoped<VectorUser>();
            configure?.Invoke(services);
        });
    }

    private sealed class QueryRecorder : DbCommandInterceptor
    {
        private readonly ConcurrentQueue<string> _queries = new();

        public override DbCommand CommandInitialized(CommandEndEventData eventData, DbCommand result)
        {
            _queries.Enqueue(result.CommandText);
            return result;
        }

        public string[] Take()
        {
            var queries = _queries.ToArray();
            _queries.Clear();
            return queries;
        }
    }
}
