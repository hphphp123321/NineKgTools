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
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media.Game;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Audio;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Models.Tasks;
using NineKgTools.Core.Services.Cache;
using NineKgTools.Core.Services.Categories;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Favorites;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Logger;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Tasks;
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
                Priority = new() { Audio = [Website.Definition.Name], Unknown = [Website.Definition.Name] },
                DLsite = new(), Bangumi = new()
            }
        };
        var services = new ServiceCollection();
        services.AddLogging();
        var store = new ConfigStore(Path.Combine(_root.FullName, "Config"), config);
        AppBootstrap.ConfigureCoreServices(services, store, new LoggerService(config));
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

    public virtual async Task DisposeAsync()
    {
        foreach (var site in _slow) site.Answer();
        if (Root != null) await Root.DisposeAsync();
        using var connection = new SqliteConnection($"Data Source={DatabasePath}");
        // Windows 上还开着的文件删不掉。测试结束时放开的后台更新，要过一会儿才关上数据库
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                SqliteConnection.ClearPool(connection);
                _root.Delete(recursive: true);
                break;
            }
            catch (IOException) when (attempt < 50) { await Task.Delay(100); }
        }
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
        await scope.ServiceProvider.GetRequiredService<FilesService>().CommitAsync(new MediaDraft(media));
    }

    protected static WorkMetadata CreateWork(Category category, WorkDetails details, string title, string? id) =>
        new("Test", id, title, details)
        {
            CategoryId = category.Id, CategoryName = category.Name, Category = category.TopCategory,
            Summary = "", Description = ""
        };

    protected static WorkMetadata AudioWork(string title, string? id = null) =>
        CreateWork(StaticCategories.OtherAudio, new WorkDetails.Audio([],
            [new WorkCreator("Actor", [], [], null, null, null)], [], [], []), title, id);

    protected static WorkMetadata SampleWork(TopCategory type, string id)
    {
        (Category Category, WorkDetails Details) sample = type switch
        {
            TopCategory.Audio => (StaticCategories.Asmr, new WorkDetails.Audio([],
                [new WorkCreator("Voice", [], ["Alias"], null, null, null)], [], [], [])),
            TopCategory.Game => (StaticCategories.RpgGame, new WorkDetails.Game([Platform.Linux], [], [], [], [], [])),
            TopCategory.Picture => (StaticCategories.Manga, new WorkDetails.Picture(43, [], [], [])),
            TopCategory.Text => (StaticCategories.Novel, new WorkDetails.Text(3, 12345,
                new WorkCreator("Writer", [], [], null, null, null), [])),
            TopCategory.Video => (StaticCategories.OtherVideo, new WorkDetails.Video(12,
                [new WorkCircle("Studio", [], null, null, null)], [], [], [], [], [])),
            _ => throw new ArgumentOutOfRangeException(nameof(type))
        };
        return CreateWork(sample.Category, sample.Details, "Website title", id);
    }

    private readonly List<SlowSite> _slow = [];

    /// <summary>站点从现在起先不答复，等测试放行，见 <see cref="SlowSite"/>。测试结束时还没有放行的一起放行。</summary>
    /// <param name="respond">放行之后答复什么。</param>
    private protected SlowSite HoldSite(Func<WebsiteQuery, WorkMetadata?> respond)
    {
        var tasks = Root.GetRequiredService<UnifiedTaskService>();
        var before = tasks.GetExecutionHistory().Select(ended => ended.TaskId).ToHashSet();
        var site = new SlowSite(TimeSpan.FromSeconds(45), () => tasks.GetExecutionHistory()
            .FirstOrDefault(ended => ended.TaskType == TaskType.SingleSourceIdentification && !before.Contains(ended.TaskId)) is { } ended ? $"{ended.TaskName}，{ended.Status}，{ended.Message}" : null);
        _slow.Add(site);
        Website.RespondAsync = async (query, ct) =>
        {
            await site.HoldAsync(ct);
            return respond(query);
        };
        return site;
    }

    protected void SeedCache(WorkMetadata work)
    {
        var cache = Root.GetRequiredService<IdentificationCacheService>();
        cache.Store(work, cache.Generation);
    }

    protected sealed class TestWebsite : IWebsite
    {
        private int _calls;
        public int Calls => _calls;
        public WebsiteDefinition Definition { get; } = new("Test", [TopCategory.Audio], EnabledByDefault: true);
        public Func<WebsiteQuery, CancellationToken, Task<WorkMetadata?>>? RespondAsync { get; set; }
        /// <summary>按名称找到时站点给出的匹配信息，默认当作可靠的。</summary>
        public WorkMatch? Match { get; set; }

        public async Task<WebsiteResult?> GetWorkAsync(WebsiteQuery query, IProgressReporter? reporter = null,
            CancellationToken ct = default)
        {
            Interlocked.Increment(ref _calls);
            var work = RespondAsync == null ? AudioWork("Online", query.ExternalId) : await RespondAsync(query, ct);
            return work == null ? null : new WebsiteResult(work, Match ?? WorkMatch.ById("Test", work.ExternalId));
        }
    }
}
