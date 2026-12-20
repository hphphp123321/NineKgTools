using System.Net;
using System.Net.Sockets;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Favorites;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Audio;
using NineKgTools.Core.Models.Media.Game;
using NineKgTools.Core.Models.Media.Picture;
using NineKgTools.Core.Models.Media.Text;
using NineKgTools.Core.Models.Media.Video;
using NineKgTools.Core.Services.Cache;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Tasks;
using NineKgTools.Core.Services.Tasks.IdentificationTasks;
using NineKgTools.Core.Services.Websites;

namespace NineKgTools.Tests.IntegrationTests.Library;

public class IdentificationTests : LibraryFixture
{
    private IdentificationOptions ById(IdentificationStrategy strategy = IdentificationStrategy.Auto) => new()
    {
        PreferredWebsite = Website.Definition.Name, WebsiteSpecificId = "123", Strategy = strategy
    };

    private async Task<MediaBase?> IdentifyAsync(string file, IdentificationOptions options)
    {
        using var scope = Root.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<FilesService>()
            .IdentifyForPreviewAsync(Source(file).FullPath, options)).Media;
    }

    [Fact]
    public async Task CacheHit_BindsCurrentSourceAndIsolatesEditsAcrossScopes()
    {
        var first = Assert.IsType<AudioMedia>(await IdentifyAsync("A.mp3", ById()));
        first.Title = "Local edit";
        first.VoiceActors![0].Name = "Edited";
        var path = Source("B.mp3").FullPath;
        File.AppendAllText(path, "more");
        var second = Assert.IsType<AudioMedia>(await IdentifyAsync("B.mp3", ById()));
        Assert.NotSame(first, second);
        Assert.Equal(path, second.Source!.FullPath);
        Assert.Equal(new FileInfo(path).Length, second.Size);
        Assert.Equal("Online", second.Title);
        Assert.Equal("Actor", second.VoiceActors![0].Name);
        second.VoiceActors.Clear();
        var third = Assert.IsType<AudioMedia>(await IdentifyAsync("C.mp3", ById(IdentificationStrategy.CacheOnly)));
        Assert.Single(third.VoiceActors!);
        Assert.Equal(1, Website.Calls);
        await IdentifyAsync("D.mp3", ById(IdentificationStrategy.ForceRefresh));
        Assert.Equal(2, Website.Calls);
        Root.GetRequiredService<IdentificationCacheService>().Clear();
        Assert.Null(await IdentifyAsync("E.mp3", ById(IdentificationStrategy.CacheOnly)));
        Assert.Equal(2, Website.Calls);
    }

    [Theory]
    [InlineData(TopCategory.Audio)]
    [InlineData(TopCategory.Video)]
    [InlineData(TopCategory.Text)]
    [InlineData(TopCategory.Picture)]
    [InlineData(TopCategory.Game)]
    public async Task CachedWork_ProjectsIndependentTypedPreviewsForEachSource(TopCategory type)
    {
        SeedCache(SampleWork(type, "123") with { Poster = new WorkImage("", null, [1, 2], null, 0, 0) });
        var options = ById(IdentificationStrategy.CacheOnly);
        var first = await IdentifyAsync("one.mp3", options);
        Assert.NotNull(first);
        first.Id = 55;
        first.Favorites = [StaticFavorites.DefaultFavorite];
        first.Poster!.Content![0] = 9;
        first.Poster.Media = first;
        var copy = await IdentifyAsync("two.mp3", options);
        Assert.NotNull(copy);
        Assert.Equal(0, copy.Id);
        Assert.Equal(Source("two.mp3").FullPath, copy.Source!.FullPath);
        Assert.Empty(copy.Favorites);
        Assert.Null(copy.Poster!.Media);
        Assert.Equal(1, copy.Poster.Content![0]);
        Assert.Equal(type, copy.Category.TopCategory);
        Assert.True(copy is VideoMedia { Episodes: 12 } or TextMedia { WordCount: 12345 }
            or PictureMedia { PageNum: 43 } or GameMedia { Platforms: [Platform.Linux] }
            or AudioMedia { VoiceActors: [{ Name: "Voice" }] });
        Assert.Equal(0, Website.Calls);
    }

    [Fact]
    public async Task CacheOnly_MissesNeverCallSiteOrWriteUnknownSource()
    {
        var options = ById(IdentificationStrategy.CacheOnly);
        Assert.Null(await IdentifyAsync("unseen.mp3", options));
        options.WebsiteSpecificId = null;
        Assert.Null(await IdentifyAsync("unseen.mp3", options));
        options.PreferredWebsite = null;
        Assert.Null(await IdentifyAsync("unseen.mp3", options));
        options.SkipCache = true;
        Assert.Null(await IdentifyAsync("unseen.mp3", options));

        using var scope = Root.CreateScope();
        var websites = scope.ServiceProvider.GetRequiredService<WebsiteService>();
        SeedCache(AudioWork("Hidden", "123"));
        options.PreferredWebsite = Website.Definition.Name;
        options.WebsiteSpecificId = "123";
        Assert.IsType<IdentificationOutcome.CacheMiss>(await websites.IdentifyAsync(Source("unseen.mp3"), options));
        Website.Definition.SetEnabled(Root.GetRequiredService<Config>().Website, false);
        Assert.Null(await IdentifyAsync("unseen.mp3", ById(IdentificationStrategy.CacheOnly)));
        Assert.Equal(0, Website.Calls);
        Assert.False(await scope.ServiceProvider.GetRequiredService<MediaDbContext>().MediaSources.AnyAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CacheOnly_ApprovalDoesNotDownloadMissingPoster(bool stageFirst)
    {
        // 只监听本机的临时端口。若保存误发请求，立即响应并报告调用次数。
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        using var stop = new CancellationTokenSource();
        var calls = 0;
        async Task CountDownloadsAsync()
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    using var client = await server.AcceptTcpClientAsync(stop.Token);
                    Interlocked.Increment(ref calls);
                    var stream = client.GetStream();
                    using var reader = new StreamReader(stream, leaveOpen: true);
                    while (await reader.ReadLineAsync(stop.Token) is { Length: > 0 }) { }
                    await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 3\r\nConnection: close\r\n\r\nabc"u8.ToArray(), stop.Token);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }

        var monitor = CountDownloadsAsync();
        try
        {
            var posterUrl = new Uri($"http://{server.LocalEndpoint}/poster.jpg");
            SeedCache(AudioWork("Song", "123") with
            {
                Poster = new WorkImage("", posterUrl, null, null, 0, 0)
            });
            using var scope = Root.CreateScope();
            var files = scope.ServiceProvider.GetRequiredService<FilesService>();
            var result = await files.IdentifyForPreviewAsync(Source("new.mp3").FullPath, ById(IdentificationStrategy.CacheOnly));
            var draft = Assert.IsType<MediaDraft>(result.Draft);
            if (stageFirst)
            {
                await files.SavePendingAsync(draft);
                draft = await scope.ServiceProvider.GetRequiredService<PendingIdentificationService>()
                    .LoadDraftAsync(draft.Source.Id);
                Assert.NotNull(draft);
            }
            await files.CommitAsync(draft);
            using var verify = Root.CreateScope();
            var db = verify.ServiceProvider.GetRequiredService<MediaDbContext>();
            Assert.Equal(posterUrl, (await db.Images.SingleAsync()).Url);
            Assert.Equal(0, Website.Calls);
        }
        finally
        {
            await stop.CancelAsync();
            await monitor;
        }
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Rescan_ExistingMediaNeverBecomesPending(bool autoAdd)
    {
        var original = Audio("A.mp3", "Song", favorite: true);
        await SaveAsync(original);
        var tasks = Root.GetRequiredService<UnifiedTaskService>();
        for (var i = 0; i < 2; i++)
        {
            var task = new SingleSourceIdentificationTask(Root.GetRequiredService<IServiceScopeFactory>(),
                original.Source!.FullPath, new IdentificationOptions { AutoAddToDatabase = autoAdd });
            var result = await tasks.ExecuteTaskImmediatelyAsync(task);
            Assert.True(result.Success, result.ErrorMessage);
        }

        using var scope = Root.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDbContext>();
        Assert.False(await db.PendingIdentifications.AnyAsync());
        Assert.True((await db.MediaSources.SingleAsync()).InDatabase);
        Assert.Equal(original.Id, (await db.MediaFavorites.SingleAsync()).MediaBaseId);
        Assert.Equal(0, Website.Calls);
    }

    [Theory]
    [InlineData(IdentificationStrategy.ForceRefresh, false)]
    [InlineData(IdentificationStrategy.Auto, true)]
    [InlineData(IdentificationStrategy.Manual, false)]
    public async Task ForcedRescan_KeepsImportedMediaWithoutContactingTheWebsite(IdentificationStrategy strategy, bool skipCache)
    {
        // 后台任务不会改写已入库的记录，所以也不该为它去查询站点。
        var original = Audio("A.mp3", "Song", favorite: true);
        await SaveAsync(original);
        var options = ById(strategy);
        options.SkipCache = skipCache;
        options.AutoAddToDatabase = true;
        var task = new SingleSourceIdentificationTask(Root.GetRequiredService<IServiceScopeFactory>(),
            original.Source!.FullPath, options);
        var result = await Root.GetRequiredService<UnifiedTaskService>().ExecuteTaskImmediatelyAsync(task);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal("Existing", result.ResultData!["outcome"]);
        Assert.Equal(original.Id, result.ResultData["mediaId"]);
        Assert.Equal(0, Website.Calls);
        using var scope = Root.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDbContext>();
        Assert.Equal("Song", (await db.Medias.SingleAsync()).Title);
        Assert.False(await db.PendingIdentifications.AnyAsync());
    }

    [Fact]
    public async Task RoutineScan_SkipsSourcesThatFoundNothingBefore_UntilTheUserAsksAgain()
    {
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(null);
        Source("mystery.mp3");
        var tasks = Root.GetRequiredService<UnifiedTaskService>();
        async Task<NineKgTools.Core.Models.Tasks.TaskResult> ScanAsync(bool routine, bool skipCache = false)
        {
            var scan = new BatchSourceIdentificationTask(Root.GetRequiredService<IServiceScopeFactory>(), Folder,
                new IdentificationOptions { SkipCache = skipCache }, maxDepth: 0,
                startMonitoringAfterCompletion: false) { SkipKnownUnmatched = routine };
            return await tasks.ExecuteTaskImmediatelyAsync(Assert.Single(await scan.CreateChildTasksAsync()));
        }

        // 第一次见到的文件照常查询，没有结果后记入待识别列表。
        var first = await ScanAsync(routine: true);
        Assert.False(first.Success);
        Assert.Equal(1, Website.Calls);

        // 之后每次启动的例行扫描不再为它联网。
        var routine = await ScanAsync(routine: true);
        Assert.True(routine.Success, routine.ErrorMessage);
        Assert.Equal("KnownUnmatched", routine.ResultData!["outcome"]);
        Assert.Equal(1, Website.Calls);

        // 用户主动扫描、或要求跳过缓存时仍然重试。
        Assert.False((await ScanAsync(routine: false)).Success);
        Assert.Equal(2, Website.Calls);
        Assert.False((await ScanAsync(routine: true, skipCache: true)).Success);
        Assert.Equal(3, Website.Calls);

        using var scope = Root.CreateScope();
        var source = await scope.ServiceProvider.GetRequiredService<MediaDbContext>().MediaSources.SingleAsync();
        Assert.False(source.Identified || source.InDatabase);
    }

    [Fact]
    public async Task LateDraftCannotDemoteAnAlreadyApprovedSource()
    {
        var late = Audio("A.mp3", "Older result");
        var approved = Audio("A.mp3", "Approved", favorite: true);
        using var scope = Root.CreateScope();
        var files = scope.ServiceProvider.GetRequiredService<FilesService>();
        await files.SavePendingAsync(new MediaDraft(late));
        await Assert.ThrowsAsync<MediaConflictException>(() => SaveAsync(approved));
        approved.Source = late.Source!.Copy();
        await SaveAsync(approved);
        await files.SavePendingAsync(new MediaDraft(late));
        var refreshed = (await files.IdentifyForPreviewAsync(approved.Source!.FullPath, null)).Media;
        Assert.Equal(approved.Id, refreshed!.Id);
        Assert.Equal("Approved", refreshed.Title);
        Assert.Equal(0, Website.Calls);
        using var verify = Root.CreateScope();
        var db = verify.ServiceProvider.GetRequiredService<MediaDbContext>();
        Assert.False(await db.PendingIdentifications.AnyAsync());
        Assert.True((await db.MediaSources.SingleAsync()).InDatabase);
    }

    [Fact]
    public async Task BackgroundTitleConflict_KeepsNewCandidatePending()
    {
        await SaveAsync(Audio("A.mp3", "Online", favorite: true));
        var task = new SingleSourceIdentificationTask(Root.GetRequiredService<IServiceScopeFactory>(),
            Source("B.mp3").FullPath, new IdentificationOptions { AutoAddToDatabase = true });
        var result = await Root.GetRequiredService<UnifiedTaskService>().ExecuteTaskImmediatelyAsync(task);
        Assert.False(result.Success);
        Assert.Contains("标题", result.ErrorMessage);
        Assert.False(result.Retryable);
        using var scope = Root.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDbContext>();
        Assert.Single(await db.Medias.ToListAsync());
        Assert.Single(await db.MediaFavorites.ToListAsync());
        var pending = await db.PendingIdentifications.Include(p => p.MediaSource).SingleAsync();
        Assert.EndsWith("B.mp3", pending.MediaSource!.FullPath);
        Assert.False(pending.MediaSource.InDatabase);

        var candidate = await scope.ServiceProvider.GetRequiredService<PendingIdentificationService>()
            .LoadDraftAsync(pending.MediaSourceId);
        Assert.NotNull(candidate);
        candidate.Preview.Title = "Online (B)";
        await scope.ServiceProvider.GetRequiredService<FilesService>().CommitAsync(candidate);
        using var verify = Root.CreateScope();
        var read = verify.ServiceProvider.GetRequiredService<MediaDbContext>();
        Assert.Equal(["Online", "Online (B)"], await read.Medias.OrderBy(m => m.Title).Select(m => m.Title).ToListAsync());
        Assert.False(await read.PendingIdentifications.AnyAsync());
    }
}
