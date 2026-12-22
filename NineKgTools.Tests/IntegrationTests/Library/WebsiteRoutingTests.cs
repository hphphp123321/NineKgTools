using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Audio;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Models.Tasks.Diagnostics;
using NineKgTools.Core.Services.Cache;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Tasks.Diagnostics;
using NineKgTools.Core.Services.Tasks.IdentificationTasks;
using NineKgTools.Core.Services.Tasks.Interfaces;
using NineKgTools.Core.Services.Websites;
using NineKgTools.Core.Services.Websites.Bangumi;
using NineKgTools.Core.Services.Websites.DLsite;
using NineKgTools.Core.Services.Websites.Steam;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace NineKgTools.Tests.IntegrationTests.Library;

public class WebsiteRoutingTests : LibraryFixture
{
    private Config Config => Root.GetRequiredService<Config>();
    private IdentificationCacheService Cache => Root.GetRequiredService<IdentificationCacheService>();
    private WebsiteService Route(params IWebsite[] sites) => new(Config, sites, Cache);

    private sealed class Probe(string name, TopCategory category = TopCategory.Audio,
        bool enabled = true, WebsiteIdRule? rule = null) : IWebsite
    {
        public WebsiteDefinition Definition { get; } = new(name, [category], rule, enabled);
        public List<string> Calls { get; } = [];
        public Func<CancellationToken, Task<WorkMetadata?>> Respond { get; init; } =
            _ => Task.FromResult<WorkMetadata?>(null);

        public async Task<WebsiteResult?> GetWorkAsync(WebsiteQuery query, IProgressReporter? reporter = null,
            CancellationToken ct = default)
        {
            Calls.Add(query.ExternalId ?? "search");
            return await Respond(ct) is { } work ? new WebsiteResult(work, WorkMatch.ById(name, work.ExternalId)) : null;
        }
    }

    [Fact]
    public async Task AutomaticSelection_ExplicitSiteDoesNotQueryOtherSites()
    {
        var requested = new Probe("Fourth");
        var site = Route(Website, requested);
        var options = new IdentificationOptions { PreferredWebsite = "Fourth" };
        Assert.IsType<IdentificationOutcome.NoMatch>(await site.IdentifyAsync(Source("single.mp3"), options));
        Assert.Equal(["search"], requested.Calls);
        Assert.Equal(0, Website.Calls);
    }

    [Fact]
    public async Task InvalidId_DoesNotReachAutomaticOrDirectLookup()
    {
        var steam = new Probe("Steam", rule: SteamService.Site.IdRule);
        var site = Route(steam);
        var options = new IdentificationOptions { PreferredWebsite = steam.Definition.Name, WebsiteSpecificId = "broken" };
        Assert.IsType<IdentificationOutcome.Unavailable>(await site.IdentifyAsync(Source("bad.mp3"), options));
        options.Strategy = IdentificationStrategy.Manual;
        Assert.IsType<IdentificationOutcome.Unavailable>(await site.IdentifyAsync(Source("bad.mp3"), options));
        Assert.Empty(steam.Calls);
    }

    [Fact]
    public void ManualTask_RequiresAnIdForTheSelectedWebsiteBeforeQueueing()
    {
        var options = new IdentificationOptions
        {
            Strategy = IdentificationStrategy.Manual, PreferredWebsite = "Test",
            WebsiteIds = new() { ["Other"] = "123" }
        };
        var task = new SingleSourceIdentificationTask(Root.GetRequiredService<IServiceScopeFactory>(),
            Path.Combine(Folder, "manual.mp3"), options);
        Assert.False(task.ValidateParameters());
        options.WebsiteIds["test"] = "456";
        Assert.True(task.ValidateParameters());
    }

    [Fact]
    public async Task ManualLookup_NormalizesIdAndValidatesTimeoutBeforeDispatch()
    {
        var service = Route(Website);
        var options = IdentificationOptions.CreateManual("test", " 456 ");
        var result = await service.IdentifyAsync(Source("manual.mp3"), options);
        var match = Assert.IsType<IdentificationOutcome.Matched>(result);
        Assert.Equal("Online", match.Metadata.Title);
        Assert.Equal("456", match.Metadata.ExternalId);
        Assert.Same(match.Metadata, Cache.Find(Website.Definition, "456"));
        options.Timeout = TimeSpan.Zero;
        Assert.IsType<IdentificationOutcome.Unavailable>(await service.IdentifyAsync(Source("manual.mp3"), options));
        Assert.Equal(1, Website.Calls);
    }

    [Theory]
    [InlineData("Other", "123")]
    [InlineData("Test", null)]
    [InlineData("Test", "456")]
    [InlineData("Test", "invalid")]
    public async Task ManualLookup_RejectsMismatchedIdentityBeforeCaching(string website, string? id)
    {
        var probe = new Probe("Test", rule: SteamService.Site.IdRule)
        {
            Respond = _ => Task.FromResult<WorkMetadata?>(AudioWork("Wrong", id) with { Website = website })
        };
        var result = await Route(probe).IdentifyAsync(Source("manual.mp3"), IdentificationOptions.CreateManual("Test", "00123"));
        Assert.IsType<IdentificationOutcome.SitesFailed>(result);
        Assert.Equal(["123"], probe.Calls);
        Assert.Null(Cache.Find(probe.Definition, "123"));
        Assert.Null(Cache.Find(probe.Definition, "456"));
        Assert.Null(Cache.Find(probe.Definition with { Name = "Other" }, "123"));
    }

    [Fact]
    public async Task Search_CanonicalizesExtensionIdsAndReadsLatestPriority()
    {
        var probe = new Probe("Fourth", rule: SteamService.Site.IdRule)
        {
            Respond = _ => Task.FromResult<WorkMetadata?>(AudioWork("Found", "00123") with { Website = "Fourth" })
        };
        var service = Route(Website, probe);
        Config.Website.Priority.Audio = ["Fourth", "Test"];
        var result = await service.IdentifyAsync(Source("search.mp3"));
        var match = Assert.IsType<IdentificationOutcome.Matched>(result);
        Assert.Equal("123", match.Metadata.ExternalId);
        Assert.Same(match.Metadata, Cache.Find(probe.Definition, "000123"));
        Assert.Equal(["search"], probe.Calls);
        Assert.Equal(0, Website.Calls);
    }

    [Fact]
    public async Task ExtensionSwitch_FromYamlControlsRegistrationAndLookup()
    {
        var probe = new Probe("Fourth");
        var service = Route(probe);
        Config.Website = new DeserializerBuilder().Build().Deserialize<WebsiteConfig>("extensions: { fourth: false }");
        Assert.Empty(service.EnabledCatalog.Sites);
        var options = IdentificationOptions.CreateManual("Fourth", "123");
        Assert.IsType<IdentificationOutcome.Unavailable>(await service.IdentifyAsync(Source("off.mp3"), options));
        Assert.Empty(probe.Calls);
        service.Catalog.Find("FOURTH")!.SetEnabled(Config.Website, true);
        Assert.Single(Config.Website.Extensions!);
        Assert.Equal("Fourth", Assert.Single(service.EnabledCatalog.Names));
        await service.IdentifyAsync(Source("on.mp3"), options);
        Assert.Equal(["123"], probe.Calls);
    }

    [Fact]
    public async Task Hybrid_CaseInsensitivePriorityAndMapping_TryEachSiteOnce()
    {
        var requested = new Probe("Fourth");
        var other = new Probe("Other");
        var site = Route(Website, requested, other);
        var options = new IdentificationOptions
        {
            Strategy = IdentificationStrategy.Hybrid, PreferredWebsite = "fourth",
            WebsiteIds = new() { ["FOURTH"] = " 123 " },
            WebsitePriorityOverride = ["Fourth", "fourth", "test", "Other"]
        };
        var diagnostics = new IdentificationDiagnostics();
        using var scope = IdentificationDiagnosticsContext.BeginScope(diagnostics);
        var result = await site.IdentifyAsync(Source("hybrid.mp3"), options);
        Assert.Equal("Online", Assert.IsType<IdentificationOutcome.Matched>(result).Metadata.Title);
        Assert.Equal(["123", "search"], requested.Calls);
        Assert.Equal(1, Website.Calls);
        Assert.Empty(other.Calls);
        Assert.Equal(["Fourth", "Fourth", "Test"], diagnostics.WebsiteAttempts.Select(a => a.WebsiteName));
    }

    [Fact]
    public async Task SiteTimeout_ContinuesInOrderWithoutCachingTheLateResult()
    {
        var slow = new Probe("Slow")
        {
            Respond = async token =>
            {
                try { await Task.Delay(TimeSpan.FromSeconds(2), token); }
                catch (OperationCanceledException) { }
                return AudioWork("Late", "123") with { Website = "Slow" };
            }
        };
        var site = Route(slow, Website);
        var options = new IdentificationOptions
        {
            Timeout = TimeSpan.FromMilliseconds(75), WebsitePriorityOverride = ["Slow", "Test"],
            WebsiteIds = new() { ["Slow"] = "123" }
        };
        var diagnostics = new IdentificationDiagnostics();
        using var scope = IdentificationDiagnosticsContext.BeginScope(diagnostics);
        var result = await site.IdentifyAsync(Source("timeout.mp3"), options);
        Assert.Equal("Online", Assert.IsType<IdentificationOutcome.Matched>(result).Metadata.Title);
        Assert.Equal(["123"], slow.Calls);
        Assert.Null(Cache.Find(slow.Definition, "123"));
        Assert.Contains("Slow 没有及时响应", diagnostics.WebsiteAttempts.First().Reason);
        Assert.Equal("Test", diagnostics.FinalChoice?.WebsiteName);
    }

    [Fact]
    public void DuplicateRegistration_RejectsAmbiguousNamesRegardlessOfCase()
    {
        var error = Assert.Throws<InvalidOperationException>(() => Route(Website, new Probe("test")));
        Assert.Contains("test", error.Message);
    }

    [Fact]
    public void BuiltInSettings_YamlRetainsExistingKeysAndOnlyWritesExplicitExtensionSwitches()
    {
        var reader = new DeserializerBuilder().WithNamingConvention(UnderscoredNamingConvention.Instance).Build();
        var writer = new SerializerBuilder().WithNamingConvention(UnderscoredNamingConvention.Instance).Build();
        var legacy = reader.Deserialize<WebsiteConfig>("""
            priority:
              game: [Steam, DLsite, Bangumi]
              audio: [DLsite]
            dlsite:
              enable: true
              use_selenium_for_rating: true
            bangumi:
              enable: false
              api_key: sample
            steam:
              enable: true
              country_code: jp
              language: japanese
            """);
        var edit = legacy.Copy();
        Assert.DoesNotContain("extensions:", writer.Serialize(edit));
        DLsiteService.Site.SetEnabled(edit, false);
        BangumiService.Site.SetEnabled(edit, true);
        Assert.True(legacy.DLsite.Enable);
        Assert.False(legacy.Bangumi.Enable);
        var additional = new WebsiteDefinition("Fourth", [TopCategory.Game], SteamService.Site.IdRule);
        Assert.False(additional.IsEnabled(edit));
        additional.SetEnabled(edit, true);
        var reloaded = reader.Deserialize<WebsiteConfig>(writer.Serialize(edit));
        Assert.True(additional.IsEnabled(reloaded));
        additional.SetEnabled(edit, false);
        Assert.True(additional.IsEnabled(reloaded.Copy()));
        Assert.False(DLsiteService.Site.IsEnabled(reloaded));
        Assert.True(reloaded.DLsite.UseSeleniumForRating);
        Assert.True(BangumiService.Site.IsEnabled(reloaded));
        Assert.Equal("sample", reloaded.Bangumi.ApiKey);
        Assert.True(SteamService.Site.IsEnabled(reloaded));
        Assert.Equal(("jp", "japanese"), (reloaded.Steam.CountryCode, reloaded.Steam.Language));
        Assert.Equal(["Steam", "DLsite", "Bangumi"], reloaded.Priority.Game);
    }

    [Theory]
    [InlineData("DLsite", "rj123456", "RJ12345")]
    [InlineData("DLsite", "VJ12345678", "RJ123456789")]
    [InlineData("Bangumi", "22905", "0")]
    [InlineData("Steam", "730", "+730")]
    public void BuiltInRules_ApplyToSingleAndMappedIds(string name, string valid, string invalid)
    {
        var catalog = new WebsiteCatalog([SteamService.Site, BangumiService.Site, DLsiteService.Site]);
        var site = Assert.IsType<WebsiteDefinition>(catalog.Find(name.ToLowerInvariant()));
        Assert.Equal(site.IdExample, site.NormalizeId(site.IdExample));
        Assert.Null(catalog.Validate(IdentificationOptions.CreateManual(name, valid)));
        Assert.Contains(site.IdExample, catalog.Validate(IdentificationOptions.CreateManual(name, invalid)));
        var options = new IdentificationOptions
        {
            PreferredWebsite = name, Strategy = IdentificationStrategy.Manual,
            WebsiteIds = new() { [name.ToLowerInvariant()] = invalid }
        };
        Assert.Contains(site.IdExample, catalog.Validate(options));
        options.WebsiteIds[name.ToLowerInvariant()] = valid;
        Assert.Null(catalog.Validate(options));
        options.WebsiteIds[name] = valid;
        Assert.Contains("重复", catalog.Validate(options));
        Assert.NotNull(catalog.Validate(new IdentificationOptions
        {
            Strategy = IdentificationStrategy.Manual, WebsiteIds = new() { [name] = valid }
        }));
    }

    [Fact]
    public async Task DisabledOrUnsupportedSites_AreSkippedUntilFirstSuccess()
    {
        var disabled = new Probe("Disabled", enabled: false);
        var game = new Probe("Game", TopCategory.Game);
        var last = new Probe("Last");
        Config.Website.Priority.Audio = ["disabled", "Game", "Test", "Last"];
        var service = Route(last, Website, disabled, game);
        var diagnostics = new IdentificationDiagnostics();
        using var scope = IdentificationDiagnosticsContext.BeginScope(diagnostics);
        Assert.Equal("Online", Assert.IsType<IdentificationOutcome.Matched>(await service.IdentifyAsync(Source("audio.mp3"))).Metadata.Title);
        Assert.Equal(["Disabled", "Game", "Test"], diagnostics.WebsiteAttempts.Select(a => a.WebsiteName));
        Assert.Empty(disabled.Calls);
        Assert.Empty(game.Calls);
        Assert.Empty(last.Calls);
        Assert.Equal(1, Website.Calls);
        Assert.IsType<IdentificationOutcome.Unavailable>(await service.IdentifyAsync(Source("disabled.mp3"),
            new() { PreferredWebsite = disabled.Definition.Name }));
        Assert.Equal(1, Website.Calls);
    }

    [Fact]
    public async Task CallerCancellation_IsNotRecordedAsTimeoutOrRetriedElsewhere()
    {
        using var cancel = new CancellationTokenSource();
        var slow = new Probe("First")
        {
            Respond = _ =>
            {
                cancel.Cancel();
                return Task.FromResult<WorkMetadata?>(null);
            }
        };
        var diagnostics = new IdentificationDiagnostics();
        using var scope = IdentificationDiagnosticsContext.BeginScope(diagnostics);
        var options = new IdentificationOptions { WebsitePriorityOverride = ["First", "Test"] };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Route(slow, Website)
            .IdentifyAsync(Source("cancel.mp3"), options, cancellationToken: cancel.Token));
        Assert.Equal(0, Website.Calls);
        Assert.Contains("取消", Assert.Single(diagnostics.WebsiteAttempts).Reason);
    }

    [Fact]
    public async Task Quick_UsesConfiguredOrderAndTimeoutWithNoParallelRequests()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = new Probe("First")
        {
            Respond = async ct =>
            {
                entered.SetResult();
                await release.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                return null;
            }
        };
        var options = IdentificationOptions.CreateQuick();
        Assert.Equal(IdentificationStrategy.Quick, options.Strategy);
        Assert.Equal(TimeSpan.FromSeconds(10), options.Timeout);
        options.WebsitePriorityOverride = ["First", "Test"];
        var lookup = Route(slow, Website).IdentifyAsync(Source("quick.mp3"), options);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, Website.Calls);
        release.SetResult();
        Assert.Equal("Online", Assert.IsType<IdentificationOutcome.Matched>(await lookup).Metadata.Title);
        Assert.Equal(1, Website.Calls);
    }
}
