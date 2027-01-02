using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Audio;
using NineKgTools.Core.Models.Media.Game;
using NineKgTools.Core.Models.Media.Picture;
using NineKgTools.Core.Models.Media.Video;
using NineKgTools.Core.Models.Tags;
using NineKgTools.Core.Models.Tasks.Diagnostics;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Cache;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Http;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Tasks.Diagnostics;
using NineKgTools.Core.Services.Websites;
using NineKgTools.Core.Services.Websites.DLsite;

namespace NineKgTools.Tests.IntegrationTests.Library;

public sealed class DLsiteWebsiteTests : LibraryFixture
{
    private const string Video = """
        <meta property="og:url" content="https://www.dlsite.com/maniax/work/=/product_id/RJ123456.html">
        <meta property="og:title" content="Orbit [Studio] | DLsite">
        <span class="maker_name">Studio</span>
        <table id="work_outline">
        <tr><th>作品形式</th><td><div>视频</div></td></tr>
        <tr><th>文件形式</th><td>MP4</td></tr>
        <tr><th>发售日</th><td>2023年01月02日</td></tr>
        <tr><th>声优</th><td><a>Voice</a></td></tr>
        <tr><th>剧情</th><td><a>Writer</a></td></tr>
        <tr><th>插画</th><td><a>Painter</a></td></tr>
        <tr><th>音乐</th><td><a>Composer</a></td></tr>
        </table>
        """;
    private const string ComicSearch = """
        <ul class="n_worklist" id="search_result_img_box"><li>
        <div class="multiline_truncate"><a href="https://www.dlsite.com/books/work/=/product_id/BJ566243.html">Orbit</a></div>
        <dd class="work_category_free_sample">漫画</dd></li></ul>
        """;

    private static string Sample(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "dlsite", name + ".html"));
    private readonly WebsiteResponses _responses = new()
    {
        Reply = (uri, _) => Task.FromResult(Path.GetFileNameWithoutExtension(uri.AbsolutePath) switch
        {
            "RJ317313" => Sample("example-ASMR"),
            "RJ01081508" => Sample("game1-RJ01081508"),
            "RJ01215952" => Sample("game2-RJ01215952"),
            "BJ566243" => Sample("example-Comic"),
            "RJ123456" => Video,
            _ when uri.AbsolutePath.StartsWith("/books/fsr/") => ComicSearch,
            _ when uri.AbsolutePath.Contains("/fsr/") => "<html><body>No results</body></html>",
            _ => throw new InvalidOperationException("未预期的离线请求 " + uri)
        })
    };

    private IdentificationCacheService Cache => Root.GetRequiredService<IdentificationCacheService>();
    private ScopedOperation<T> Use<T>() where T : notnull => Root.GetRequiredService<ScopedOperation<T>>();

    protected override void ConfigureServices(IServiceCollection services, Config config)
    {
        config.Website.DLsite.Enable = true;
        config.Website.DLsite.UseSeleniumForRating = false;
        config.TagMatching.EnableFuzzyMatching = false;
        services.RemoveAll<HttpService>();
        services.AddSingleton<HttpService>(_ => new OfflineWebsiteHttp(config, _responses));
        services.AddScoped<IWebsite, DLsiteService>();
    }

    private Task<IdentificationOutcome> Identify(string file, string? id = null,
        IdentificationStrategy strategy = IdentificationStrategy.Auto, CancellationToken ct = default) =>
        Use<FilesService>().RunAsync(s => s.IdentifyAsync(Path.IsPathRooted(file) ? file : Source(file).FullPath,
            new IdentificationOptions { PreferredWebsite = "DLsite", WebsiteSpecificId = id, Strategy = strategy },
            cancellationToken: ct));

    private async Task<IdentificationOutcome.Matched> Match(string file, string id) =>
        Assert.IsType<IdentificationOutcome.Matched>(await Identify(file, id, IdentificationStrategy.Manual));

    [Fact]
    public async Task Archive_AudioReadsNewHeadingsAndDeduplicatesRepeatedDocument()
    {
        var work = (await Match("Orbit.mp3", "RJ317313")).Metadata;
        var audio = Assert.IsType<WorkDetails.Audio>(work.Details);
        Assert.Equal(StaticCategories.Asmr.Id, work.CategoryId);
        Assert.Equal(new DateTime(2021, 2, 12), work.ReleaseDate);
        Assert.Equal("Accept you", work.Circle?.Name);
        Assert.Equal("白川パコ", Assert.Single(audio.VoiceActors).Name);
        Assert.Equal("https", Assert.Single(work.Pictures).Url?.Scheme);
        Assert.NotNull(work.Poster);
    }

    [Fact]
    public async Task Archive_ComicUsesMakerAuthorsAndPublishedPageCount()
    {
        var work = (await Match("Orbit.jpg", "BJ566243")).Metadata;
        var comic = Assert.IsType<WorkDetails.Picture>(work.Details);
        Assert.Equal(204, comic.PageNum);
        Assert.Equal(["局长", "COMIC BAVEL编集部"], comic.Authors.Select(a => a.Name));
        Assert.Equal("文苑堂", work.Circle?.Name);
        Assert.Equal(new DateTime(2022, 6, 30), work.ReleaseDate);
    }

    [Fact]
    public async Task Archive_GameUsesGenreAndOnlySupportedPlatforms()
    {
        var work = (await Match("Orbit.exe", "RJ01081508")).Metadata;
        Assert.Equal(StaticCategories.SlgGame.Id, work.CategoryId);
        Assert.Equal("6月の君と僕", work.Title);
        Assert.Equal("こぐま企画", work.Circle?.Name);
        Assert.Equal(Platform.Windows, Assert.Single(Assert.IsType<WorkDetails.Game>(work.Details).Platforms));
    }

    [Fact]
    public async Task Archive_GameCreditsKeepAllRoles()
    {
        var work = (await Match("Orbit.exe", "RJ01215952")).Metadata;
        var game = Assert.IsType<WorkDetails.Game>(work.Details);
        Assert.Equal(StaticCategories.RpgGame.Id, work.CategoryId);
        Assert.Equal("SPLUSH WAVE", work.Circle?.Name);
        Assert.Equal("YUS", Assert.Single(game.Authors).Name);
        Assert.Equal(10, game.Illustrators.Length);
        Assert.Equal(15, game.VoiceActors.Length);
        Assert.Single(game.ScreenWriters);
        Assert.Single(game.Musicians);
    }

    [Theory]
    [InlineData("Orbit", WorkMatchKind.SameTitle)]
    [InlineData("Orbit [完全版]", WorkMatchKind.SimilarTitle)] // 末尾的括号是作品名的一部分，不是社团
    [InlineData("【20%OFF】Orbit", WorkMatchKind.SameTitle)]
    [InlineData("Orbit", WorkMatchKind.SimilarTitle, "Orbit II")] // 列表和作品页上的名称不同
    public async Task EditionInTheListedTitle_IsPartOfTheName(string title, WorkMatchKind kind, string? onPage = null)
    {
        onPage ??= title;
        var reply = _responses.Reply;
        _responses.Reply = (uri, ct) => uri.AbsolutePath.StartsWith("/maniax/fsr/") ? Task.FromResult($"""
            <ul class="n_worklist" id="search_result_img_box"><li>
            <div class="multiline_truncate"><a href="https://www.dlsite.com/maniax/work/=/product_id/RJ123456.html">{title}</a></div>
            <dd class="work_category_free_sample">视频</dd></li></ul>
            """)
            : uri.AbsolutePath.Contains("RJ123456") ? Task.FromResult(Video.Replace("Orbit [Studio]", $"{onPage} [Studio]")) : reply(uri, ct);
        var match = Assert.IsType<IdentificationOutcome.Matched>(await Identify("Orbit.mp4"));
        Assert.Equal(kind, match.Draft.Match!.Kind);
        Assert.Equal(onPage.Replace("【20%OFF】", ""), match.Metadata.Title);
        Assert.Equal(onPage != title, match.Draft.Match.IsListedDifferently);
        Assert.Equal("Studio", match.Metadata.Circle?.Name);
    }

    [Fact]
    public async Task Video_OldHeadingsAndSourceFallbackStillWork()
    {
        var match = await Match("Orbit.mp4", "RJ123456");
        var video = Assert.IsType<VideoMedia>(match.Draft.Preview);
        Assert.Equal("Orbit", video.Title);
        Assert.Equal("Studio", video.Circle?.Name);
        Assert.Equal(new DateTime(2023, 1, 2), video.ReleaseDate);
        Assert.Equal(1, video.Episodes);
        Assert.Equal("Voice", Assert.Single(video.Actors!).Name);
        Assert.Equal("Writer", Assert.Single(video.ScreenWriters!).Name);
        Assert.Equal("Painter", Assert.Single(video.Illustrators!).Name);
        Assert.Equal("Composer", Assert.Single(video.Musicians!).Name);
    }

    [Fact]
    public async Task FilenameCode_UsesCanonicalIdAndSeedsCacheWithoutTaskDiagnostics()
    {
        var match = Assert.IsType<IdentificationOutcome.Matched>(await Identify("Orbit [rj123456].mp4"));
        Assert.Equal("RJ123456", match.Metadata.ExternalId);
        Assert.Equal("/maniax/work/=/product_id/RJ123456.html", Assert.Single(_responses.Requests).AbsolutePath);
        Assert.NotNull(Cache.Find(DLsiteService.Site, "rj123456"));
    }

    [Fact]
    public async Task Search_EmptyFirstSectionStillFindsBooks()
    {
        var match = Assert.IsType<IdentificationOutcome.Matched>(await Identify("Orbit.jpg"));
        Assert.Equal("BJ566243", match.Metadata.ExternalId);
        Assert.IsType<WorkDetails.Picture>(match.Metadata.Details);
        Assert.Contains(_responses.Requests, uri => uri.AbsolutePath.StartsWith("/books/fsr/"));
    }

    [Fact]
    public async Task DifferentPageId_IsNotCachedUnderRequestedId()
    {
        _responses.Reply = (_, _) => Task.FromResult(Video);
        Assert.IsType<IdentificationOutcome.SitesFailed>(await Identify("Orbit.mp4", "RJ999999", IdentificationStrategy.Manual));
        Assert.Null(Cache.Find(DLsiteService.Site, "RJ999999"));
    }

    [Theory]
    [InlineData("RJ317313", "Orbit.mp3")]
    [InlineData("RJ01215952", "Orbit.exe")]
    [InlineData("BJ566243", "Orbit.jpg")]
    [InlineData("RJ123456", "Orbit.mp4")]
    public async Task CacheOnly_ApprovingIndependentPreviewPreservesCreditsAndSource(string id, string file)
    {
        var original = await Match(file, id.ToLowerInvariant());
        var company = original.Metadata.Circle!.Name;
        original.Draft.Preview.Circle!.Name = "Local edit";
        original.Draft.Preview.Pictures.Clear();
        var copy = "Copy" + Path.GetExtension(file);
        var cached = Assert.IsType<IdentificationOutcome.Matched>(
            await Identify(copy, id, IdentificationStrategy.CacheOnly));
        Assert.Same(original.Metadata, cached.Metadata);
        Assert.Equal(company, cached.Draft.Preview.Circle?.Name);
        Assert.Equal(original.Metadata.Pictures.Length, cached.Draft.Preview.Pictures.Count);
        Assert.Equal(4, cached.Draft.Preview.Size);
        var files = Use<FilesService>();
        await files.RunAsync(s => s.SavePendingAsync(cached.Draft));
        await Use<MediaDbContext>().RunAsync(async db =>
        {
            Assert.False(await db.Medias.AnyAsync());
            var row = await db.PendingIdentifications.SingleAsync();
            Assert.Equal(cached.Draft.Preview.GetType().Name, row.MediaTypeName);
            Assert.DoesNotContain("ExternalId", row.MediaBaseJson);
            Assert.DoesNotContain("EstimateCountFromSource", row.MediaBaseJson);
        });
        var inbox = Use<PendingIdentificationService>();
        var draft = Assert.Single(await inbox.RunAsync(s => s.GetDraftsAsync()));
        Assert.True(draft.CacheOnly);
        draft.Preview.Title = "Approved";
        var mediaId = await files.RunAsync(s => s.CommitAsync(draft));
        var saved = (await Use<MediaService>().LoadEditAsync(mediaId))!.Draft;
        Assert.Equal("Approved", saved.Title);
        Assert.Equal(company, saved.Circle?.Name);
        Assert.Equal(copy, saved.Source?.GetFileName());
        Assert.Empty(await inbox.RunAsync(s => s.GetDraftsAsync()));
        Assert.Single(_responses.Requests);
        switch (id)
        {
            case "RJ317313":
                var audio = Assert.IsType<AudioMedia>(saved);
                Assert.Equal("白川パコ", Assert.Single(audio.VoiceActors!).Name);
                break;
            case "RJ01215952":
                var game = Assert.IsType<GameMedia>(saved);
                Assert.Equal(Platform.Windows, Assert.Single(game.Platforms));
                Assert.Equal("YUS", Assert.Single(game.Authors!).Name);
                Assert.Equal(15, game.VoiceActors!.Count);
                Assert.Equal(10, game.Illustrators!.Count);
                Assert.Single(game.Musicians!);
                Assert.Single(game.ScreenWriters!);
                break;
            case "BJ566243":
                var comic = Assert.IsType<PictureMedia>(saved);
                Assert.Equal(204, comic.PageNum);
                Assert.Equal(2, comic.Authors!.Count);
                break;
            case "RJ123456":
                var video = Assert.IsType<VideoMedia>(saved);
                Assert.Equal(1, video.Episodes);
                Assert.Equal("Voice", Assert.Single(video.Actors!).Name);
                Assert.Equal("Writer", Assert.Single(video.ScreenWriters!).Name);
                break;
        }
    }

    [Theory]
    [InlineData(".mp4")]
    [InlineData(".jpg")]
    public async Task MissingCount_IsEstimatedForEachFolderAndNeverEntersCache(string extension)
    {
        var video = extension == ".mp4";
        if (!video)
            _responses.Reply = (_, _) => Task.FromResult(Video.Replace("视频", "漫画").Replace("MP4", "PDF"));
        string CreateFolder(string name, int count)
        {
            var folder = Directory.CreateDirectory(Path.Combine(Folder, name)).FullName;
            for (var i = 0; i < count; i++) File.WriteAllText(Path.Combine(folder, i + extension), "test");
            File.WriteAllText(Path.Combine(folder, "Readme.txt"), "extra");
            return folder;
        }
        int Count(MediaBase preview) => video ? Assert.IsType<VideoMedia>(preview).Episodes
            : Assert.IsType<PictureMedia>(preview).PageNum;

        var first = await Match(CreateFolder("First", 2), "RJ123456");
        var second = Assert.IsType<IdentificationOutcome.Matched>(
            await Identify(CreateFolder("Second", 3), "RJ123456", IdentificationStrategy.CacheOnly));
        Assert.Same(first.Metadata, second.Metadata);
        Assert.Equal(2, Count(first.Draft.Preview));
        Assert.Equal(3, Count(second.Draft.Preview));
        var details = Cache.Find(DLsiteService.Site, "RJ123456")!.Details;
        Assert.Equal(0, video ? Assert.IsType<WorkDetails.Video>(details).Episodes
            : Assert.IsType<WorkDetails.Picture>(details).PageNum);
        Assert.Single(_responses.Requests);
    }

    [Fact]
    public async Task Video_ExplicitCountMakersAndLocalTagsSurviveMapping()
    {
        await Use<MediaDbContext>().RunAsync(async db =>
        {
            db.Tags.Add(new Tag { Name = "Adventure", Description = "Story", TopTag = new TopTag { Name = "Genre" } });
            await db.SaveChangesAsync();
        });
        _responses.Reply = (_, _) => Task.FromResult(Video.Replace("</table>", """
            <tr><th> 话数 </th><td>12集</td></tr>
            <tr><th>动画制作</th><td><a>Maker</a> / <a>Maker</a></td></tr>
            <tr><th>导演</th><td><a>West &amp; Co.</a></td></tr>
            <tr><th>分类</th><td><a>Adventure</a> / <a>Adventure</a></td></tr>
            </table>
            <meta property="og:description" content="Sky &amp; stars「DLsite">
            <div itemprop="description"><b>Detail</b></div>
            <meta property="og:image" content="file:///tmp/cover">
            <div ref="product_slider_data"><div data-src="//images.invalid/s.jpg"></div>
            <div data-src="https://images.invalid/s.jpg"></div><div data-src="bad"></div></div>
            """));
        var match = await Match("Orbit.mp4", "RJ123456");
        var video = Assert.IsType<VideoMedia>(match.Draft.Preview);
        Assert.Equal(12, video.Episodes);
        Assert.Equal("Maker", Assert.Single(video.Makers!).Name);
        Assert.Equal("West & Co.", Assert.Single(video.Directors!).Name);
        Assert.Equal(new WorkTag("Adventure", "Story", "Genre"), Assert.Single(match.Metadata.Tags));
        Assert.Equal("Sky & stars", video.Summary);
        Assert.Equal("<b>Detail</b>", video.Description);
        Assert.Null(video.Poster);
        Assert.Equal("https://images.invalid/s.jpg", Assert.Single(video.Pictures).Url?.AbsoluteUri);
    }

    [Theory]
    [InlineData("RJ12345")]
    [InlineData("rj123456789")]
    [InlineData("BJ１２３４５６")]
    [InlineData("VJ123456７")]
    [InlineData("RG123456")]
    public void InvalidCode_DoesNotCreateAPartialProductUrl(string code)
    {
        Assert.Null(DLsiteUtils.TryGetDLsiteCodeByName($"[{code}] Orbit"));
        Assert.Null(DLsiteUtils.GetUrlByDLsiteCode(code));
    }

    [Fact]
    public async Task ProCode_LowercaseAndCanonicalOnly_UsesProAndPreservesLeadingZeros()
    {
        _responses.Reply = (_, _) => Task.FromResult("""
            <link rel="canonical" href="/pro/work/=/product_id/VJ014316.html">
            <h1 id="work_name">Orbit &amp; Sky</h1>
            <table id="work_outline"><tr><th>作品类型</th><td>角色扮演</td></tr></table>
            """);
        var match = await Match("Orbit.exe", " vj014316 ");
        Assert.Equal("VJ014316", match.Metadata.ExternalId);
        Assert.Equal("Orbit & Sky", match.Metadata.Title);
        Assert.Equal("https://www.dlsite.com/pro/work/=/product_id/VJ014316.html?locale=zh-CN",
            Assert.Single(_responses.Requests).AbsoluteUri);
        Assert.Equal(StaticCategories.RpgGame.Id, match.Metadata.CategoryId);
        Assert.Null(match.Metadata.ReleaseDate);
    }

    [Fact]
    public async Task Search_DeduplicatesProductsAndOnlyMarksVerifiedMatchingDetails()
    {
        const string results = """
            <ul id="search_result_img_box">
              <li><div class="multiline_truncate"><a href="/maniax/work/=/product_id/RJ123456.html">Orbit</a></div></li>
              <li><div class="multiline_truncate"><a href="/books/work/=/product_id/bj566243.html?from=sample">Orbit II</a></div>
                  <dd class="work_category_free_sample">漫画</dd></li>
              <li><div class="multiline_truncate"><a href="https://www.dlsite.com/books/work/=/product_id/BJ566243.html?locale=ja-JP">Orbit II</a></div></li>
              <li><div class="multiline_truncate"><a href="https://other.invalid/books/work/=/product_id/BJ999999.html">Orbit</a></div></li>
              <li><div class="multiline_truncate"><a href="/books/?product_id=BJ999999">Orbit</a></div></li>
            </ul>
            """;
        var reply = _responses.Reply;
        _responses.Reply = (uri, ct) => uri.AbsolutePath.Contains("/fsr/") ? Task.FromResult(results) : reply(uri, ct);
        var diagnostics = new IdentificationDiagnostics();
        using var scope = IdentificationDiagnosticsContext.BeginScope(diagnostics);
        var match = Assert.IsType<IdentificationOutcome.Matched>(await Identify("Orbit.jpg"));
        Assert.Equal("BJ566243", match.Metadata.ExternalId);
        Assert.Equal(2, diagnostics.FinalChoice!.TotalCandidatesScanned);
        var chosen = Assert.Single(diagnostics.FinalChoice.TopCandidates, entry => entry.Chosen);
        Assert.Equal("BJ566243", chosen.Id);
        Assert.Equal(chosen.Score, diagnostics.FinalChoice.ResultScore);
        Assert.Equal("BJ566243", diagnostics.FinalChoice.ResultId);
        Assert.All(_responses.Requests, uri => Assert.Equal("www.dlsite.com", uri.Host));
        Assert.Single(_responses.Requests, uri => uri.AbsolutePath.EndsWith("RJ123456.html"));
        Assert.Single(_responses.Requests, uri => uri.PathAndQuery.EndsWith("BJ566243.html?locale=zh-CN"));
        Assert.Null(Cache.Find(DLsiteService.Site, "RJ123456"));
        Assert.NotNull(Cache.Find(DLsiteService.Site, "BJ566243"));
    }

    [Fact]
    public async Task UserSearch_ListsEveryTypeWithItsLabelAndPutsTheGuessedOneFirst()
    {
        static string Row(string id, string title, string type) => $"""
            <li><div class="multiline_truncate"><a href="/maniax/work/=/product_id/{id}.html">{title}</a></div>
                <dd class="work_category_free_sample">{type}</dd></li>
            """;
        var reply = _responses.Reply;
        _responses.Reply = (uri, ct) => !uri.AbsolutePath.Contains("/fsr/") ? reply(uri, ct) : Task.FromResult($"""
            <ul id="search_result_img_box">
            {Row("RJ100001", "Orbit", "角色扮演")}{Row("RJ100002", "Orbit", "音声・ASMR")}{Row("RJ100003", "Orbit", "")}{Row("RJ100004", "Orbit II", "音声・ASMR")}
            </ul>
            """);
        // 带很多音频的游戏会被猜成音频。用户自己查找时照样能看到它。
        var works = (await Root.GetRequiredService<ScopedOperation<WebsiteService>>().RunAsync(s => s.SearchAsync("Orbit", TopCategory.Audio))).Works;
        Assert.Equal([("RJ100002", "音频"), ("RJ100003", null), ("RJ100001", "游戏"), ("RJ100004", "音频")], works.Select(w => (w.Id, w.Kind)));
        Assert.Equal("DLsite · 游戏", works[2].Describe());
        Assert.StartsWith("DLsite · 音频 · 匹配度 9", works[3].Describe());
    }

    [Fact]
    public async Task Search_RespectThresholdAndSkipOtherCategoriesBeforeDetailRequest()
    {
        Assert.IsType<IdentificationOutcome.NoMatch>(await Identify("Orbit.mp3"));
        Root.GetRequiredService<Config>().Identification.MinSimilarity = 2;
        Assert.IsType<IdentificationOutcome.NoMatch>(await Identify("Orbit.jpg"));
        Assert.All(_responses.Requests, uri => Assert.Contains("/fsr/", uri.AbsolutePath));
    }

    [Fact]
    public async Task Filename_DirectChoiceDoesNotUseSplitterOrOtherSections()
    {
        var diagnostics = new IdentificationDiagnostics();
        using var scope = IdentificationDiagnosticsContext.BeginScope(diagnostics);
        var match = Assert.IsType<IdentificationOutcome.Matched>(await Identify("Orbit [RJ123456].mp4"));
        Assert.Equal("RJ123456", match.Metadata.ExternalId);
        var chosen = Assert.Single(diagnostics.FinalChoice!.TopCandidates);
        Assert.True(chosen.Chosen);
        Assert.Equal(1, chosen.Score);
        Assert.Equal("RJ123456", chosen.Id);
        Assert.Single(_responses.Requests);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a work page")]
    [InlineData("""<meta property="og:title" content="Orbit">""")]
    [InlineData("""<link rel="canonical" href="/maniax/work/=/product_id/RJ123456.html">""")]
    [InlineData("""<link rel="canonical" href="/maniax/work/=/product_id/RJ123456.html"><h1 id="work_name">Orbit</h1>""")]
    public async Task UnverifiablePage_RecordsFailureAndLeavesCacheEmpty(string html)
    {
        _responses.Reply = (_, _) => Task.FromResult(html);
        var diagnostics = new IdentificationDiagnostics();
        using var scope = IdentificationDiagnosticsContext.BeginScope(diagnostics);
        var error = Assert.IsType<IdentificationOutcome.SitesFailed>(
            await Identify("Orbit.mp4", "RJ123456", IdentificationStrategy.Manual));
        Assert.Equal(new SiteFailure("DLsite", SiteProblem.Unreadable), Assert.Single(error.Failures));
        Assert.Equal(WebsiteAttemptStatus.Exception, Assert.Single(diagnostics.WebsiteAttempts).Status);
        Assert.Null(diagnostics.FinalChoice);
        Assert.Null(Cache.Find(DLsiteService.Site, "RJ123456"));
    }

    [Fact]
    public async Task CanonicalAndOpenGraphDisagree_RejectsThePage()
    {
        _responses.Reply = (_, _) => Task.FromResult(Video +
            """<link rel="canonical" href="/maniax/work/=/product_id/RJ654321.html">""");
        Assert.IsType<IdentificationOutcome.SitesFailed>(
            await Identify("Orbit.mp4", "RJ123456", IdentificationStrategy.Manual));
        Assert.Null(Cache.Find(DLsiteService.Site, "RJ123456"));
        Assert.Null(Cache.Find(DLsiteService.Site, "RJ654321"));
    }

    [Fact]
    public async Task UnsupportedCategory_DoesNotCreateABaseMediaOrCacheEntry()
    {
        _responses.Reply = (_, _) => Task.FromResult(Video.Replace("视频", "其他").Replace("MP4", "unknown"));
        Assert.IsType<IdentificationOutcome.NoMatch>(await Identify("Orbit.mp4", "RJ123456", IdentificationStrategy.Manual));
        Assert.Null(Cache.Find(DLsiteService.Site, "RJ123456"));
    }

    [Fact]
    public async Task CancelDuringSearch_StopsRemainingSectionsAndDoesNotCache()
    {
        using var cancel = new CancellationTokenSource();
        _responses.Reply = (_, ct) =>
        {
            cancel.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(ComicSearch);
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Identify("Orbit.jpg", ct: cancel.Token));
        Assert.Single(_responses.Requests);
        Assert.Null(Cache.Find(DLsiteService.Site, "BJ566243"));
    }

    [Fact]
    public async Task Provider_RejectsBadIdsAndResolvesDirectEmbeddedAndRankedLookups()
    {
        using var scope = Root.CreateScope();
        IWebsite site = Assert.Single(scope.ServiceProvider.GetServices<IWebsite>().OfType<DLsiteService>());
        Assert.Null(await site.GetWorkAsync(new("", TopCategory.Video, "xxxRJ123456")));
        Assert.Empty(_responses.Requests);
        var direct = await site.GetWorkAsync(new("", TopCategory.Video, "RJ123456"));
        Assert.Equal(0, Assert.IsType<WorkDetails.Video>(direct?.Work.Details).Episodes);
        var comic = await site.GetWorkAsync(new("Orbit.jpg", TopCategory.Picture));
        Assert.Equal("BJ566243", comic?.Work.ExternalId);
        var byCode = await site.GetWorkAsync(new("Orbit [rj123456].mp4", TopCategory.Video));
        Assert.Equal("RJ123456", byCode?.Work.ExternalId);
        // 文件名里写着编号，和直接指定编号一样可靠。
        Assert.Equal(WorkMatchKind.ById, byCode!.Match.Kind);
    }

    [Theory]
    [InlineData(System.Net.HttpStatusCode.NotFound, false)]
    [InlineData(System.Net.HttpStatusCode.ServiceUnavailable, true)]
    public async Task HttpErrors_OnlyMissingProductIsNoMatch(System.Net.HttpStatusCode status, bool retry)
    {
        _responses.Reply = (_, _) => throw new HttpRequestException("Offline response", null, status);
        var outcome = await Identify("Orbit.mp4", "RJ123456", IdentificationStrategy.Manual);
        if (retry)
            Assert.Equal(new SiteFailure("DLsite", SiteProblem.Rejected, (int)status),
                Assert.Single(Assert.IsType<IdentificationOutcome.SitesFailed>(outcome).Failures));
        else Assert.IsType<IdentificationOutcome.NoMatch>(outcome);
        Assert.Null(Cache.Find(DLsiteService.Site, "RJ123456"));
    }

    [Fact]
    public async Task Search_MalformedResponseIsAnErrorAndDoesNotFetchDetails()
    {
        _responses.Reply = (_, _) => Task.FromResult("invalid response");
        Assert.IsType<IdentificationOutcome.SitesFailed>(await Identify("Orbit.jpg"));
        Assert.Contains("/fsr/", Assert.Single(_responses.Requests).AbsolutePath);
    }

    [Fact]
    public async Task Hybrid_NoMatchAllowsNextSiteWithoutWritingDLsiteCache()
    {
        _responses.Reply = (uri, _) => Task.FromResult(uri.AbsolutePath.Contains("/fsr/")
            ? "<html><body>No results</body></html>"
            : Video.Replace("视频", "其他").Replace("MP4", "unknown"));
        var diagnostics = new IdentificationDiagnostics();
        using var scope = IdentificationDiagnosticsContext.BeginScope(diagnostics);
        var path = Source("Orbit.mp3").FullPath;
        var match = Assert.IsType<IdentificationOutcome.Matched>(await Use<FilesService>().RunAsync(
            service => service.IdentifyAsync(path, new IdentificationOptions
            {
                Strategy = IdentificationStrategy.Hybrid, PreferredWebsite = "DLsite",
                WebsiteSpecificId = "RJ123456", WebsitePriorityOverride = ["Test"]
            })));
        Assert.Equal("Test", match.Metadata.Website);
        Assert.Equal(1, Website.Calls);
        Assert.Equal(["DLsite", "DLsite", "Test"], diagnostics.WebsiteAttempts.Select(attempt => attempt.WebsiteName));
        Assert.Null(Cache.Find(DLsiteService.Site, "RJ123456"));
    }
}
