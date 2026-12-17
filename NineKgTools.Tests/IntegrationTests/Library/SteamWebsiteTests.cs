using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media.Game;
using NineKgTools.Core.Models.Tags;
using NineKgTools.Core.Models.Tasks.Diagnostics;
using NineKgTools.Core.Services.Cache;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Http;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Tasks.Diagnostics;
using NineKgTools.Core.Services.Websites.Steam;
using NineKgTools.Core.Services.Websites;
using NineKgTools.Core.Services;

namespace NineKgTools.Tests.IntegrationTests.Library;

public sealed class SteamWebsiteTests : LibraryFixture
{
    private const string Search = """
        [{"appid":"730","name":"Orbit"},{"appid":"99","name":"Canyon"},{"appid":"730","name":"Orbit"}]
        """;

    private const string Game = """
        {"730":{"success":true,"data":{
          "type":"game","steam_appid":730,"name":"Orbit",
          "short_description":"<p>Sky &amp; stars</p>","detailed_description":"<b>Solar</b> system",
          "release_date":{"date":"2007 年 10 月 10 日"},
          "developers":["Studio A","Studio B"],"publishers":["Publisher A","Publisher B"],
          "metacritic":{"score":86},"platforms":{"windows":true,"mac":false,"linux":true},
          "genres":[{"description":"RPG"}],"categories":[{"description":"rpg"},{"description":"Singleplayer"}],
          "header_image":"https://assets.invalid/banner.jpg","website":"https://orbit.invalid/",
          "screenshots":[{"path_full":"https://assets.invalid/full.jpg","path_thumbnail":"https://assets.invalid/mini.jpg"},
                         {"path_thumbnail":"https://assets.invalid/second.jpg"}]
        }}}
        """;

    private sealed class Responses : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];
        public Func<Uri, CancellationToken, Task<string>> Reply { get; set; } = (url, _) =>
            Task.FromResult(url.Host == "steamcommunity.com" ? Search : Game);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Requests.Add(uri);
            return new HttpResponseMessage { Content = new StringContent(await Reply(uri, ct)) };
        }
    }

    private sealed class OfflineHttp(Config config, Responses responses) : HttpService(config), IDisposable
    {
        private readonly HttpClient _client = new(responses);
        public override HttpClient GetDefaultHttpClient() => _client;
        public void Dispose() => _client.Dispose();
    }

    private readonly Responses _responses = new();
    private Config Config => Root.GetRequiredService<Config>();
    private IdentificationCacheService Cache => Root.GetRequiredService<IdentificationCacheService>();

    protected override void ConfigureServices(IServiceCollection services, Config config)
    {
        config.Website.Priority.Game = ["Steam"];
        config.TagMatching.EnableFuzzyMatching = false;
        services.RemoveAll<HttpService>();
        services.AddSingleton<HttpService>(_ => new OfflineHttp(config, _responses));
        services.AddScoped<IWebsite, SteamService>();
    }

    private ScopedOperation<T> Use<T>() where T : notnull => Root.GetRequiredService<ScopedOperation<T>>();

    private Task<IdentificationOutcome> Identify(string name, IdentificationOptions options) =>
        Use<FilesService>().RunAsync(s => s.IdentifyAsync(Source(name).FullPath, options));

    private static IdentificationOptions ById(IdentificationStrategy strategy = IdentificationStrategy.Auto) =>
        new() { PreferredWebsite = "Steam", WebsiteSpecificId = "730", Strategy = strategy };

    [Fact]
    public async Task Search_WithoutTaskDiagnostics_ReturnsAppIdAndSeedsIndependentIdPreview()
    {
        var result = Assert.IsType<IdentificationOutcome.Matched>(
            await Identify("Orbit.exe", new() { PreferredWebsite = "Steam" }));
        Assert.Equal("730", result.Metadata.ExternalId);
        Assert.Equal("Orbit", result.Metadata.Title);
        Assert.IsType<WorkDetails.Game>(result.Metadata.Details);
        result.Draft.Preview.Title = "User edit";
        result.Draft.Preview.Pictures.Clear();
        var cached = Assert.IsType<IdentificationOutcome.Matched>(
            await Identify("Other.exe", ById(IdentificationStrategy.CacheOnly)));
        Assert.Same(result.Metadata, cached.Metadata);
        Assert.Equal("Orbit", cached.Draft.Preview.Title);
        Assert.Equal(2, cached.Draft.Preview.Pictures.Count);
        Assert.Equal("Other.exe", cached.Draft.Source.GetFileName());
        Assert.Contains(_responses.Requests, r => r.AbsolutePath.StartsWith("/actions/SearchApps/", StringComparison.Ordinal));
        Assert.Single(_responses.Requests, r => r.AbsolutePath == "/api/appdetails");
    }

    [Fact]
    public async Task LocaleChangeDuringRequest_DoesNotPolluteNewVariant()
    {
        _responses.Reply = (_, _) =>
        {
            Config.Website.Steam.CountryCode = "jp";
            Config.Website.Steam.Language = "japanese";
            return Task.FromResult(Game);
        };
        var result = Assert.IsType<IdentificationOutcome.Matched>(await Identify("Orbit.exe", ById()));
        Assert.Contains("cc=us&l=schinese", Assert.Single(_responses.Requests).Query);
        Assert.Null(await Cache.GetAsync("Steam", "730"));
        Config.Website.Steam.CountryCode = "us";
        Config.Website.Steam.Language = "schinese";
        Assert.Equal(result.Metadata.Title, (await Cache.GetAsync("Steam", "730"))?.Title);
    }

    [Fact]
    public async Task MismatchedAppId_IsUnavailableAndNeverCached()
    {
        _responses.Reply = (_, _) => Task.FromResult(Game.Replace("steam_appid\":730", "steam_appid\":99"));
        Assert.IsType<IdentificationOutcome.Unavailable>(await Identify("Orbit.exe", ById(IdentificationStrategy.Manual)));
        Assert.Null(await Cache.GetAsync("Steam", "730"));
        Assert.Null(await Cache.GetAsync("Steam", "99"));
    }

    [Fact]
    public async Task DirectLookup_PreservesGameFields()
    {
        var diagnostics = new IdentificationDiagnostics();
        using var scope = IdentificationDiagnosticsContext.BeginScope(diagnostics);
        var result = Assert.IsType<IdentificationOutcome.Matched>(await Identify("Orbit.exe", ById()));
        Assert.Equal("730", diagnostics.FinalChoice?.ResultId);
        Assert.Equal(WebsiteAttemptSource.ById, diagnostics.FinalChoice?.Source);
        var preview = Assert.IsType<GameMedia>(result.Draft.Preview);
        Assert.Equal(StaticCategories.RpgGame.Id, preview.Category.Id);
        Assert.Equal(4, preview.Size);
        Assert.NotNull(preview.StoreDate);
        Assert.Equal("Sky & stars", preview.Summary);
        Assert.Equal("Solar system", preview.Description);
        Assert.Equal(new DateTime(2007, 10, 10), preview.ReleaseDate);
        Assert.Equal("Studio A", preview.Circle?.Name);
        Assert.Equal(4.3f, preview.Rating);
        Assert.Equal([Platform.Windows, Platform.Linux], preview.Platforms);
        Assert.Equal("Studio A, Studio B", preview.Infos["Developers"]);
        Assert.Equal("Publisher A, Publisher B", preview.Infos["Publishers"]);
        Assert.Equal("730", preview.Infos["SteamAppId"]);
        Assert.Equal("86", preview.Infos["Metacritic"]);
        Assert.Equal("https://assets.invalid/banner.jpg", preview.Poster?.Url?.AbsoluteUri);
        Assert.Equal(["/full.jpg", "/second.jpg"], preview.Pictures.Select(p => p.Url!.AbsolutePath));
        Assert.Equal(["store.steampowered.com", "orbit.invalid"], preview.Links.Select(x => x.Host));
        Assert.Single(_responses.Requests);
    }

    [Fact]
    public async Task ClearDuringRequest_DoesNotRefillTheNewGeneration()
    {
        _responses.Reply = (_, _) =>
        {
            Cache.Clear();
            return Task.FromResult(Game);
        };
        Assert.IsType<IdentificationOutcome.Matched>(await Identify("Orbit.exe", ById()));
        Assert.IsType<IdentificationOutcome.CacheMiss>(await Identify("Copy.exe", ById(IdentificationStrategy.CacheOnly)));
        Assert.Single(_responses.Requests);
    }

    [Fact]
    public async Task ForceRefresh_UpdatesOnlyMatchingLocaleAndKeepsExistingPreviewsIndependent()
    {
        var original = Assert.IsType<IdentificationOutcome.Matched>(await Identify("Orbit.exe", ById()));
        Config.Website.Steam.Language = "english";
        _responses.Reply = (_, _) => Task.FromResult(Game.Replace("Orbit", "English edition"));
        Assert.IsType<IdentificationOutcome.Matched>(await Identify("English.exe", ById()));
        Config.Website.Steam.Language = "schinese";
        _responses.Reply = (_, _) => Task.FromResult(Game.Replace("Orbit", "Revised edition"));
        var fresh = Assert.IsType<IdentificationOutcome.Matched>(
            await Identify("Orbit.exe", ById(IdentificationStrategy.ForceRefresh)));
        Assert.Equal("Revised edition", fresh.Metadata.Title);
        Assert.Equal("Revised edition", (await Cache.GetAsync("Steam", "730"))?.Title);
        Assert.Equal("Orbit", original.Draft.Preview.Title);
        Config.Website.Steam.Language = "english";
        Assert.Equal("English edition", (await Cache.GetAsync("Steam", "730"))?.Title);
        Assert.Equal(3, _responses.Requests.Count);
    }

    [Fact]
    public async Task Hybrid_FailedSearchPreservesAttemptAndContinuesToNextProvider()
    {
        _responses.Reply = (_, _) => Task.FromResult("broken");
        var diagnostics = new IdentificationDiagnostics();
        using var scope = IdentificationDiagnosticsContext.BeginScope(diagnostics);
        var options = new IdentificationOptions
        {
            Strategy = IdentificationStrategy.Hybrid, PreferredWebsite = "Steam",
            WebsitePriorityOverride = ["Steam", "Test"]
        };
        var fallback = Assert.IsType<IdentificationOutcome.Matched>(await Identify("Orbit.mp3", options));
        Assert.Equal("Test", fallback.Metadata.Website);
        Assert.Equal([WebsiteAttemptStatus.Exception, WebsiteAttemptStatus.Success],
            diagnostics.WebsiteAttempts.Select(a => a.Status));
        Assert.Equal("Test", diagnostics.FinalChoice?.WebsiteName);
        Assert.Equal(1, Website.Calls);
        Assert.Single(_responses.Requests);
    }

    [Fact]
    public async Task Search_DiagnosticsPreserveChosenCandidateScoreAndCacheHit()
    {
        var diagnostics = new IdentificationDiagnostics();
        using var scope = IdentificationDiagnosticsContext.BeginScope(diagnostics);
        var result = Assert.IsType<IdentificationOutcome.Matched>(
            await Identify("Orbit.exe", new IdentificationOptions { WebsitePriorityOverride = ["Steam"] }));
        Assert.NotNull(diagnostics.Keywords);
        var attempt = Assert.Single(diagnostics.WebsiteAttempts);
        Assert.Equal(WebsiteAttemptSource.Search, attempt.Source);
        Assert.Equal(WebsiteAttemptStatus.Success, attempt.Status);
        var chosen = Assert.Single(attempt.TopCandidates, c => c.Chosen);
        Assert.Equal("730", chosen.Id);
        Assert.Equal(chosen.Score, attempt.ResultScore);
        Assert.Equal(chosen.Id, result.Metadata.ExternalId);
        Assert.Equal("Orbit", attempt.ResultTitle);
        Assert.Null(diagnostics.CurrentAttempt);

        var byId = ById();
        byId.WebsiteSpecificId = " 00730 ";
        var cached = Assert.IsType<IdentificationOutcome.Matched>(await Identify("Copy.exe", byId));
        Assert.Same(result.Metadata, cached.Metadata);
        Assert.Equal(WebsiteAttemptStatus.CacheHit, diagnostics.WebsiteAttempts.Last().Status);
        Assert.Single(_responses.Requests, r => r.AbsolutePath == "/api/appdetails");
    }

    [Fact]
    public async Task CacheOnly_PendingAndApprovalKeepGameDataAndDoNotDownloadImages()
    {
        await Use<MediaDbContext>().RunAsync(async db =>
        {
            db.Tags.Add(new Tag { Name = "RPG", Description = "Role playing", TopTag = new TopTag { Name = "Genre" } });
            await db.SaveChangesAsync();
        });
        var options = ById(IdentificationStrategy.Manual);
        options.CustomIdentificationName = "Mine";
        var manual = Assert.IsType<IdentificationOutcome.Matched>(await Identify("Local.exe", options));
        Assert.Equal("Mine", manual.Draft.Preview.Title);
        Assert.Equal("Orbit", manual.Metadata.Title);
        Assert.Equal(new WorkTag("RPG", "Role playing", "Genre"), Assert.Single(manual.Metadata.Tags));
        Assert.Single(manual.Draft.Preview.Tags).Name = "Edited tag";
        manual.Draft.Preview.Circle!.Name = "Edited studio";
        manual.Draft.Preview.Infos.Clear();
        var cached = Assert.IsType<IdentificationOutcome.Matched>(
            await Identify("Copy.exe", ById(IdentificationStrategy.CacheOnly)));
        Assert.Equal("Orbit", cached.Draft.Preview.Title);
        Assert.Equal("RPG", Assert.Single(cached.Draft.Preview.Tags).Name);
        Assert.Equal("Studio A", cached.Draft.Preview.Circle?.Name);

        var files = Use<FilesService>();
        await files.RunAsync(s => s.SavePendingAsync(cached.Draft));
        await Use<MediaDbContext>().RunAsync(async db =>
        {
            Assert.False(await db.Medias.AnyAsync());
            var row = await db.PendingIdentifications.SingleAsync();
            Assert.Equal(nameof(GameMedia), row.MediaTypeName);
            Assert.DoesNotContain("ExternalId", row.MediaBaseJson);
            Assert.DoesNotContain("Locale", row.MediaBaseJson);
        });
        var inbox = Use<PendingIdentificationService>();
        var draft = Assert.Single(await inbox.RunAsync(s => s.GetDraftsAsync()));
        Assert.True(draft.CacheOnly);
        Assert.Equal(2, draft.Preview.Pictures.Count);
        draft.Preview.Title = "Approved";
        var mediaId = await files.RunAsync(s => s.CommitAsync(draft));
        var saved = Assert.IsType<GameMedia>((await Use<MediaService>().LoadEditAsync(mediaId))!.Draft);
        Assert.Equal("Approved", saved.Title);
        Assert.Equal("730", saved.Infos["SteamAppId"]);
        Assert.Equal("Studio A", saved.Circle?.Name);
        Assert.Equal("RPG", Assert.Single(saved.Tags).Name);
        Assert.Equal([Platform.Windows, Platform.Linux], saved.Platforms);
        Assert.Equal("Copy.exe", saved.Source?.GetFileName());
        Assert.Empty(await inbox.RunAsync(s => s.GetDraftsAsync()));
        Assert.Single(_responses.Requests);
    }

    [Theory]
    [InlineData("  JP ", " JAPANESE ", "cc=jp&l=japanese", "2007年10月10日")]
    [InlineData("gb", "english", "cc=gb&l=english", "10 Oct, 2007")]
    [InlineData(" ", "", "cc=us&l=schinese", "2007 年 10 月 10 日")]
    public async Task Locale_UsesSameNormalizedValuesForRequestsAndKeys(
        string country, string language, string query, string date)
    {
        Config.Website.Steam.CountryCode = country;
        Config.Website.Steam.Language = language;
        _responses.Reply = (_, _) => Task.FromResult(Game.Replace("2007 年 10 月 10 日", date)
            .Replace("steam_appid\":730", "steam_appid\":730,\"required_age\":\"0\""));
        var result = Assert.IsType<IdentificationOutcome.Matched>(await Identify("Orbit.exe", ById()));
        Assert.Contains(query, Assert.Single(_responses.Requests).Query);
        Assert.Equal(new DateTime(2007, 10, 10), result.Metadata.ReleaseDate);
        Assert.NotNull(await Cache.GetAsync("Steam", "730"));
        Config.Website.Steam.CountryCode = "de";
        Assert.Null(await Cache.GetAsync("Steam", "730"));
    }

    [Theory]
    [InlineData("""{"730":{"success":false}}""")]
    [InlineData("""{"730":{"success":true,"data":{"steam_appid":730,"type":"dlc","name":"Pack"}}}""")]
    public async Task NonGameOrExplicitNegative_IsNoMatch(string response)
    {
        _responses.Reply = (_, _) => Task.FromResult(response);
        Assert.IsType<IdentificationOutcome.NoMatch>(await Identify("Orbit.exe", ById(IdentificationStrategy.Manual)));
        Assert.Single(_responses.Requests);
        Assert.Null(await Cache.GetAsync("Steam", "730"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("""{"730":{}}""")]
    [InlineData("""{"730":{"success":true}}""")]
    [InlineData("""{"730":{"success":true,"data":{"steam_appid":730,"type":"game","name":" "}}}""")]
    public async Task MalformedDetails_ReportFailureWithoutSaving(string response)
    {
        var diagnostics = new IdentificationDiagnostics();
        using var scope = IdentificationDiagnosticsContext.BeginScope(diagnostics);
        _responses.Reply = (_, _) => Task.FromResult(response);
        var error = Assert.IsType<IdentificationOutcome.Unavailable>(
            await Identify("Orbit.exe", ById(IdentificationStrategy.Manual)));
        Assert.True(error.CanRetry);
        Assert.Equal(WebsiteAttemptStatus.Exception, Assert.Single(diagnostics.WebsiteAttempts).Status);
        Assert.Null(await Cache.GetAsync("Steam", "730"));
        Assert.Null(diagnostics.FinalChoice);
    }

    [Fact]
    public async Task Search_DistinguishesEmptyListFromInvalidResponseAndRespectsThreshold()
    {
        var options = new IdentificationOptions { PreferredWebsite = "Steam" };
        _responses.Reply = (_, _) => Task.FromResult("[]");
        Assert.IsType<IdentificationOutcome.NoMatch>(await Identify("Orbit.exe", options));
        _responses.Reply = (_, _) => Task.FromResult("broken");
        Assert.IsType<IdentificationOutcome.Unavailable>(await Identify("Orbit.exe", options));
        Config.Identification.MinSimilarity = 2;
        _responses.Reply = (_, _) => Task.FromResult(Search);
        Assert.IsType<IdentificationOutcome.NoMatch>(await Identify("Orbit.exe", options));
        Assert.DoesNotContain(_responses.Requests, r => r.AbsolutePath == "/api/appdetails");
    }

    [Fact]
    public async Task CancelDuringLookup_PropagatesToHttpAndNeverCachesOrFallsBack()
    {
        using var cancel = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var interrupted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _responses.Reply = async (_, token) =>
        {
            entered.TrySetResult();
            using var registration = token.Register(() => interrupted.TrySetResult());
            await Task.Delay(TimeSpan.FromSeconds(10), token);
            return Game;
        };
        var diagnostics = new IdentificationDiagnostics();
        using var observation = IdentificationDiagnosticsContext.BeginScope(diagnostics);
        var path = Source("Orbit.mp3").FullPath;
        var options = ById(IdentificationStrategy.Hybrid);
        options.WebsitePriorityOverride = ["Test"];
        var pending = Use<FilesService>().RunAsync(s => s.IdentifyAsync(path, options, cancellationToken: cancel.Token));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.True(interrupted.Task.IsCompleted);
        Assert.Contains("取消", Assert.Single(diagnostics.WebsiteAttempts).Reason);
        Assert.Null(await Cache.GetAsync("Steam", "730"));
        Assert.Equal(0, Website.Calls);
    }

    [Fact]
    public async Task LegacyProviderApi_NoSourceDoesNotCreateTemporaryFile()
    {
        using var scope = Root.CreateScope();
        var steam = Assert.Single(scope.ServiceProvider.GetServices<IWebsite>().OfType<SteamService>());
        var direct = Assert.IsType<GameMedia>(await steam.GetMediaInfoAsync("730", null));
        Assert.Null(direct.Source);
        Assert.Equal(0, direct.Size);
        var source = Source("Orbit.exe");
        var preview = Assert.IsType<GameMedia>(await steam.GetMediaInfoAsync(source));
        Assert.Equal(source.FullPath, preview.Source?.FullPath);
        Assert.Equal(4, preview.Size);
        Assert.NotSame(source, preview.Source);
        var candidates = await steam.SearchMediaAsync(source);
        Assert.Equal("730", candidates.Dequeue().Id);
    }
}
