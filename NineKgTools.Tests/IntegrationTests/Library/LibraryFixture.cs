using Hangfire;
using Hangfire.MemoryStorage;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Hosting;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Favorites;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Audio;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Categories;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Favorites;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Logger;
using NineKgTools.Core.Services.Tasks.Interfaces;
using NineKgTools.Core.Services.Websites;

namespace NineKgTools.Tests.IntegrationTests.Library;

// 每个测试独占数据库、文件夹、缓存和站点。不加载用户 YAML，仅调度测试按需启动内存队列的工作线程。
public abstract class LibraryFixture : IAsyncLifetime
{
    // 仓库旧样本直接复制。若用新版生成器刷新了截图数据，仅将临时副本还原到首版结构。
    internal static async Task CopyLegacyDemoAsync(string target)
    {
        File.Copy(Path.Combine(AppContext.BaseDirectory, "seed", "demo.db"), target);
        var connection = new SqliteConnectionStringBuilder { DataSource = target, Pooling = false };
        await using var copy = new MediaDbContext(new DbContextOptionsBuilder<MediaDbContext>()
            .UseSqlite(connection.ToString()).Options);
        if (!(await copy.Database.GetAppliedMigrationsAsync()).Any()) return;
        await copy.GetService<IMigrator>().MigrateAsync(copy.Database.GetMigrations().First());
        await copy.Database.ExecuteSqlRawAsync("DROP TABLE __EFMigrationsHistory; DROP TABLE IF EXISTS __EFMigrationsLock");
    }

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("ninekg-test-");
    protected string Folder => Path.Combine(_root.FullName, "media");
    private string DatabasePath => Path.Combine(_root.FullName, "library.db");
    protected TestWebsite Website { get; } = new();
    protected MemoryStorage Storage { get; } = new();
    protected ServiceProvider Root { get; private set; } = null!;

    protected virtual void ConfigureServices(IServiceCollection services, Config config) { }

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Folder);
        var config = new Config
        {
            App = new() { Proxy = new() }, Database = new() { Path = DatabasePath }, Log = new(),
            Cache = new() { Path = Path.Combine(_root.FullName, "cache") },
            Ai = new() { OpenAi = new() }, Source = new() { WatchFolders = [Folder] },
            Files = new() { MinimumFileSize = 0 }, Tasks = new(), TagMatching = new(),
            Search = new(), Identification = new(),
            Website = new()
            {
                Priority = new() { Audio = [Website.Name], Unknown = [Website.Name] },
                DLsite = new(), Bangumi = new()
            }
        };
        var services = new ServiceCollection();
        services.AddLogging();
        AppBootstrap.ConfigureCoreServices(services, config, new LoggerService(config));
        services.RemoveAll<IWebsite>();
        services.AddSingleton<IWebsite>(Website);
        services.AddSingleton<IBackgroundJobClient>(new BackgroundJobClient(Storage));
        services.AddSingleton<IRecurringJobManager>(new RecurringJobManager(Storage));
        ConfigureServices(services, config);
        Root = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

        using var scope = Root.CreateScope();
        var sp = scope.ServiceProvider;
        await MediaDbContextMigrator.EnsureSchemaAsync(sp.GetRequiredService<MediaDbContext>());
        await sp.GetRequiredService<CategoryService>().InitializeCategoriesDb();
        await sp.GetRequiredService<FavoriteService>().InitializeFavoritesDb();
    }

    public async Task DisposeAsync()
    {
        if (Root != null) await Root.DisposeAsync();
        using var connection = new SqliteConnection($"Data Source={DatabasePath}");
        SqliteConnection.ClearPool(connection);
        _root.Delete(recursive: true);
    }

    protected MediaSource Source(string name)
    {
        var path = Path.Combine(Folder, name);
        if (!File.Exists(path)) File.WriteAllText(path, "test");
        return new MediaSource(path);
    }

    protected AudioMedia Audio(string name, string title, bool favorite = false) => new()
    {
        Source = Source(name), Category = StaticCategories.OtherAudio, Title = title,
        Favorites = favorite ? [StaticFavorites.DefaultFavorite] : []
    };

    protected async Task SaveAsync(MediaBase media)
    {
        using var scope = Root.CreateScope();
        await scope.ServiceProvider.GetRequiredService<FilesService>().AddMediaToDatabase(media);
    }

    protected class TestWebsite : IWebsite
    {
        private int _calls;
        public int Calls => _calls;
        public Func<MediaSource, CancellationToken, Task<MediaBase?>>? RespondAsync { get; set; }
        public string Name => "Test";
        public bool Enable { get; set; } = true;
        public List<TopCategory> TopCategories => [TopCategory.Audio];

        public MediaBase GetMediaInfo(MediaSource source)
        {
            Interlocked.Increment(ref _calls);
            return new AudioMedia
            {
                Source = source, Category = StaticCategories.OtherAudio, Title = "Online",
                VoiceActors = [new Creator { Name = "Actor", Types = [] }]
            };
        }

        public Task<MediaBase?> GetMediaInfoAsync(MediaSource source, IProgressReporter? reporter = null,
            CancellationToken ct = default)
        {
            if (RespondAsync == null) return Task.FromResult<MediaBase?>(GetMediaInfo(source));
            Interlocked.Increment(ref _calls);
            return RespondAsync(source, ct);
        }

        public Task<MediaBase?> GetMediaInfoAsync(string id, MediaSource? source, IProgressReporter? reporter = null,
            CancellationToken ct = default) => GetMediaInfoAsync(source!, reporter, ct);

        public Task<PriorityQueue<MediaSearchResult, double>> SearchMediaAsync(MediaSource source,
            CancellationToken ct = default) => throw new InvalidOperationException("测试站点不执行搜索");
    }
}
