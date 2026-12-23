using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Game;
using NineKgTools.Core.Models.Media.Picture;
using NineKgTools.Core.Models.Media.Text;
using NineKgTools.Core.Models.Media.Video;
using NineKgTools.Core.Models.Tags;
using NineKgTools.Core.Models.Tasks;
using NineKgTools.Core.Models.Tasks.Diagnostics;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Cache;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Http;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Tasks;
using NineKgTools.Core.Services.Tasks.Diagnostics;
using NineKgTools.Core.Services.Tasks.IdentificationTasks;
using NineKgTools.Core.Services.Websites;
using NineKgTools.Core.Services.Websites.Bangumi;

namespace NineKgTools.Tests.IntegrationTests.Library;

public sealed class BangumiWebsiteTests : LibraryFixture
{
    private const string Animation = """
        {"id":42,"type":2,"name":"Orbit","name_cn":"轨道","date":"2023-02-01","summary":"A story",
         "tags":[{"name":"Adventure"}],"rating":{"score":8.4},"images":{"common":"https://images.invalid/orbit.jpg"},
         "infobox":[{"key":"话数","value":"12"},{"key":"别名","value":[{"v":"Sky"},{"v":"Space"}]},
                    {"key":"官方网站","value":"https://orbit.invalid/"}]}
        """;
    private const string Game = """
        {"id":43,"type":4,"name":"Orbit","name_cn":"轨道","tags":[],"rating":{"score":9.2},
         "infobox":[{"key":"平台","value":"PC"},{"key":"游戏类型","value":"RPG"}]}
        """;
    private const string Manga = """
        {"id":44,"type":1,"name":"Orbit","name_cn":"轨道","tags":[{"name":"漫画"}],"rating":{"score":7},
         "infobox":[{"key":"页数","value":"184"}]}
        """;
    private const string Novel = """
        {"id":45,"type":1,"name":"Orbit","name_cn":"轨道","tags":[],"rating":{"score":7},
         "infobox":[{"key":"册数","value":3},{"key":"字数","value":"14200"}]}
        """;
    private const string Books = """
        {"results":3,"list":[{"id":45,"type":1,"name":"Orbit"},{"id":45,"type":1,"name":"Orbit"},
                             {"id":44,"type":1,"name":"Orbit II"}]}
        """;

    private readonly Dictionary<string, string> _json = new()
    {
        ["/v0/subjects/42"] = Animation, ["/v0/subjects/43"] = Game,
        ["/v0/subjects/44"] = Manga, ["/v0/subjects/45"] = Novel
    };

    private WebsiteResponses _responses = null!;
    private string _search = Books;
    private Config Config => Root.GetRequiredService<Config>();
    private IdentificationCacheService Cache => Root.GetRequiredService<IdentificationCacheService>();
    private ScopedOperation<T> Use<T>() where T : notnull => Root.GetRequiredService<ScopedOperation<T>>();

    protected override void ConfigureServices(IServiceCollection services, Config config)
    {
        config.Website.Bangumi.Enable = true;
        config.Website.Bangumi.ApiKey = "offline-token";
        config.TagMatching.EnableFuzzyMatching = false;
        _responses = new WebsiteResponses { Reply = (uri, _) => Task.FromResult(Reply(uri)) };
        services.RemoveAll<HttpService>();
        services.AddSingleton<HttpService>(_ => new OfflineWebsiteHttp(config, _responses));
        services.AddScoped<IWebsite, BangumiService>();
    }

    private string Reply(Uri uri)
    {
        var path = uri.AbsolutePath;
        if (_json.TryGetValue(path, out var response)) return response;
        if (path.StartsWith("/search/subject/", StringComparison.Ordinal)) return _search;
        if (path.StartsWith("/v0/persons/", StringComparison.Ordinal))
        {
            var id = int.Parse(path.Split('/').Last());
            return JsonSerializer.Serialize(new { id, name = $"Person {id}", summary = $"Bio {id}" });
        }
        return "[]";
    }

    private Task<IdentificationOutcome> Identify(string fileName, string? id = null,
        IdentificationStrategy strategy = IdentificationStrategy.Auto, CancellationToken ct = default) =>
        Use<FilesService>().RunAsync(s => s.IdentifyAsync(Source(fileName).FullPath, new IdentificationOptions
        {
            PreferredWebsite = "Bangumi", WebsiteSpecificId = id, Strategy = strategy
        }, cancellationToken: ct));

    private async Task<IdentificationOutcome.Matched> Match(string fileName, string id) =>
        Assert.IsType<IdentificationOutcome.Matched>(await Identify(fileName, id, IdentificationStrategy.Manual));

    [Fact]
    public async Task Animation_PreservesCommonFieldsAndEpisodeCount()
    {
        var match = await Match("Orbit.mp4", "42");
        var preview = Assert.IsType<VideoMedia>(match.Draft.Preview);
        Assert.Equal("Orbit", preview.Title);
        Assert.Equal("A story", preview.Summary);
        Assert.Equal(["轨道", "Sky", "Space"], preview.AliasTitles);
        Assert.Equal(new DateTime(2023, 2, 1), preview.ReleaseDate);
        Assert.Equal("https://images.invalid/orbit.jpg", preview.Poster?.Url?.AbsoluteUri);
        Assert.Equal(4.2f, preview.Rating);
        Assert.Equal(12, preview.Episodes);
        Assert.Equal("42", match.Metadata.ExternalId);
    }

    [Theory]
    [InlineData("43", "Orbit.exe", TopCategory.Game)]
    [InlineData("44", "Orbit.jpg", TopCategory.Picture)]
    [InlineData("45", "Orbit.epub", TopCategory.Text)]
    public async Task ScalarFields_MapStringsAndNumbersToSpecificDetails(string id, string name, TopCategory category)
    {
        var work = (await Match(name, id)).Metadata;
        Assert.Equal(category, work.Category);
        switch (category)
        {
            case TopCategory.Game:
                Assert.Equal(StaticCategories.RpgGame.Id, work.CategoryId);
                Assert.Equal(Platform.Windows, Assert.Single(Assert.IsType<WorkDetails.Game>(work.Details).Platforms));
                break;
            case TopCategory.Picture:
                Assert.Equal(184, Assert.IsType<WorkDetails.Picture>(work.Details).PageNum);
                break;
            case TopCategory.Text:
                var text = Assert.IsType<WorkDetails.Text>(work.Details);
                Assert.Equal((3, 14200), (text.BookNum, text.WordCount));
                break;
        }
    }

    [Fact]
    public async Task Animation_SamePersonMultipleJobsAndCharacters_LoadsOneProfile()
    {
        _json["/v0/subjects/42/persons"] = """
            [{"id":10,"relation":"导演"},{"id":10,"relation":"脚本"},{"id":10,"relation":"编剧"},
             {"id":11,"relation":"动画制作"},{"id":12,"relation":"企画"},{"id":99,"relation":"other"}]
            """;
        _json["/v0/subjects/42/characters"] = """
            [{"actors":[{"id":10,"name":"Stage name"}]},{"actors":[{"id":10,"name":"Stage name"}]}]
            """;
        var match = await Match("Orbit.mp4", "42");
        var video = Assert.IsType<WorkDetails.Video>(match.Metadata.Details);
        Assert.Equal(CreatorType.Director, Assert.Single(Assert.Single(video.Directors).Types));
        Assert.Equal(CreatorType.ScreenWriter, Assert.Single(Assert.Single(video.ScreenWriters).Types));
        var actor = Assert.Single(video.Actors);
        Assert.Equal("Stage name", actor.Name);
        Assert.Equal(CreatorType.VoiceActor, Assert.Single(actor.Types));
        Assert.Equal("Person 10", video.Directors[0].Name);
        Assert.Equal("Person 11", Assert.Single(video.Makers).Name);
        Assert.Equal("Person 12", match.Metadata.Circle?.Name);
        Assert.Single(_responses.Requests, uri => uri.AbsolutePath == "/v0/persons/10");
        Assert.DoesNotContain(_responses.Requests, uri => uri.AbsolutePath == "/v0/persons/99");
    }

    [Fact]
    public async Task Search_MangaAndNovelShareBookType_ChecksDetailsBeforeChoosing()
    {
        var diagnostics = new IdentificationDiagnostics();
        using var scope = IdentificationDiagnosticsContext.BeginScope(diagnostics);
        var match = Assert.IsType<IdentificationOutcome.Matched>(await Identify("Orbit.jpg"));
        Assert.Equal("44", match.Metadata.ExternalId);
        Assert.IsType<WorkDetails.Picture>(match.Metadata.Details);
        Assert.Equal("44", diagnostics.FinalChoice?.ResultId);
        Assert.Equal("44", Assert.Single(diagnostics.FinalChoice!.TopCandidates, c => c.Chosen).Id);
        Assert.Single(_responses.Requests, uri => uri.AbsolutePath == "/v0/subjects/45");
        Assert.DoesNotContain(_responses.Requests, uri => uri.AbsolutePath == "/v0/subjects/45/persons");
        Assert.NotNull(Cache.Find(BangumiService.Site, "44"));
        Assert.Null(Cache.Find(BangumiService.Site, "45"));
    }

    private const string Train = """
        {"id":60,"type":2,"name":"雲の列車","name_cn":"云端列车","infobox":[{"key":"别名","value":"Kumo no Ressha"}]}
        """;

    [Theory]
    [InlineData(false, "雲の列車", new[] { "云端列车", "Kumo no Ressha" })]
    [InlineData(true, "云端列车", new[] { "雲の列車", "Kumo no Ressha" })]
    public async Task ChineseFileName_MatchesByTheChineseNameAndKeepsBothNames(bool preferChinese, string title, string[] aliases)
    {
        Config.Website.Bangumi.PreferChineseTitle = preferChinese;
        _json["/v0/subjects/60"] = Train;
        _search = """{"results":1,"list":[{"id":60,"type":2,"name":"雲の列車","name_cn":"云端列车"}]}""";
        var match = Assert.IsType<IdentificationOutcome.Matched>(await Identify("云端列车 - 01.mp4"));
        Assert.Equal(title, match.Draft.Preview.Title);
        Assert.Equal(aliases, match.Draft.Preview.AliasTitles);
        Assert.Equal(WorkMatchKind.SameTitle, match.Draft.Match!.Kind);
        Assert.Equal("雲の列車（云端列车）", Assert.Single(match.Draft.Match.Candidates).DisplayTitle);

        // 换了设置之后，不能再用按另一种名字缓存的资料。
        Config.Website.Bangumi.PreferChineseTitle = !preferChinese;
        Assert.Null(Cache.Find(BangumiService.Site, "60"));
        Assert.NotEqual(title, (await Match("云端列车 - 01.mp4", "60")).Metadata.Title);
    }

    private async Task<(TaskResult Result, string[] Links, WorkMatch? Pending)> ImportAsync(string file, IdentificationOptions? options = null)
    {
        var priority = Config.Website.Priority;
        priority.Video = priority.Picture = priority.Unknown = ["Bangumi"];
        var result = await Root.GetRequiredService<UnifiedTaskService>().ExecuteTaskImmediatelyAsync(
            new SingleSourceIdentificationTask(Root.GetRequiredService<IServiceScopeFactory>(), Source(file).FullPath,
                options ?? new IdentificationOptions { AutoAddToDatabase = true })
            { IsDiscovery = true });
        Assert.True(result.Success, result.ErrorMessage);
        var pending = await Use<PendingIdentificationService>().RunAsync(s => s.GetDraftsAsync());
        var links = await Use<MediaDbContext>().RunAsync(async db => (await db.Medias.ToListAsync()).Select(m => m.Links[0].ToString()).ToArray());
        return (result, links, pending.SingleOrDefault()?.Match);
    }

    /// <summary>站点上有两部作品的名称都对得上，旧版或第一季排在前面。</summary>
    [Theory]
    [InlineData("[某某字幕组] 銀の列車' - 01.mkv", "銀の列車", "銀の列車'", true)] // 续作只多一个撇号
    [InlineData("[某某字幕组] 銀の列車。 - 01.mkv", "銀の列車", "銀の列車。", true)]
    [InlineData("[某某字幕组] 云端列车 V2 - 01.mkv", "云端列车", "云端列车 V2", true)]
    [InlineData("[某某字幕组] 云端列车 - 01.mkv", "云端列车", "云端列车", false)] // 旧版和新版完全同名
    [InlineData("[某某字幕组] 銀の列車 - 01.mkv", "銀の列車'", "銀の列車。", false)] // 两部都只差标点
    public async Task TwoWorksThatBothMatch_AreOnlyImportedWhenOneIsSpelledTheSame(string file, string first, string second, bool certain)
    {
        foreach (var (id, name) in new[] { (101, first), (202, second) })
            _json[$"/v0/subjects/{id}"] = JsonSerializer.Serialize(new { id, type = 2, name });
        _search = JsonSerializer.Serialize(new { results = 2, list = new[] { new { id = 101, type = 2, name = first }, new { id = 202, type = 2, name = second } } });
        var (result, links, pending) = await ImportAsync(file);
        if (certain)
        {
            Assert.Equal(["https://bgm.tv/subject/202"], links);
            return;
        }
        Assert.Empty(links);
        Assert.Contains("名称一致，但站点上不止一部叫这个名字", result.Message);
        Assert.Equal((true, false), (pending!.HasNamesake, pending.IsCertain));
        Assert.Equal(["101", "202"], pending.Candidates.Select(c => c.Id));
        Assert.Contains("不止一部", pending.Describe());
    }

    [Theory]
    [InlineData("Orbit.jpg", 44, 45, "44")] // 同名的漫画和小说，搜索列表里都标成书籍，详情能分清
    [InlineData("Orbit.jpg", 45, 44, "44")]
    [InlineData("Orbit.zip", 42, 44, null)] // 看不出类型的压缩包，动画和漫画都有可能
    public async Task SameNameInAnotherMedium_OnlyMattersWhenTheFileCouldBeEither(string file, int first, int second, string? chosen)
    {
        _search = JsonSerializer.Serialize(new { results = 2, list = new[] { first, second }.Select(id => new { id, type = id == 42 ? 2 : 1, name = "Orbit" }) });
        var (_, links, pending) = await ImportAsync(file);
        if (chosen != null) Assert.Equal([$"https://bgm.tv/subject/{chosen}"], links);
        else Assert.True(pending!.HasNamesake);
        Assert.Equal(chosen == null, links.Length == 0);
    }

    /// <summary>开着自动入库走完整的识别流程，站点只收录了《云端列车》。</summary>
    [Theory]
    [InlineData("【前传】云端列车 - 01.mp4", "名称不完全一致")]
    [InlineData("[前传][云端列车][01][1080p].mkv", "名称不完全一致")]
    [InlineData("【某某字幕组 第二季】云端列车 - 01.mp4", "名称不完全一致")]
    [InlineData("云端列车.S00E01.1080p.mkv", "名称不完全一致")]
    [InlineData("【海边】云端列车 - 01.mp4", "“海边”")]
    [InlineData("[海边][云端列车][01][1080p].mkv", "“海边”")]
    [InlineData("【某某字幕组 海边】云端列车 - 01.mp4", "“某某字幕组 海边”")]
    [InlineData("[某某字幕组][云端列车][01][1080p].mkv", null)]
    [InlineData("【某某字幕组】云端列车 - 01.mp4", null)]
    [InlineData("[Night-Raws] 云端列车 - 01 (BD 1080p x264).mkv", null)]
    [InlineData("[前传][云端列车][01][1080p].mkv", null, "60")]
    public async Task VideoFromAReleaseGroup_IsOnlyImportedWhenEveryPrefixIsKnown(string file, string? reason, string? id = null)
    {
        _json["/v0/subjects/60"] = Train;
        _search = """{"results":1,"list":[{"id":60,"type":2,"name":"雲の列車","name_cn":"云端列车"}]}""";
        var (result, links, pending) = await ImportAsync(file, new IdentificationOptions
        {
            AutoAddToDatabase = true,
            PreferredWebsite = id == null ? null : "Bangumi",
            WebsiteSpecificId = id
        });
        if (reason == null)
        {
            Assert.Null(pending);
            Assert.Equal(["https://bgm.tv/subject/60"], links);
            return;
        }
        Assert.Empty(links);
        Assert.Contains(reason, result.Message);
        Assert.Equal((false, "60"), (pending!.IsCertain, pending.Id));
        Assert.Contains(reason, pending.Describe());
    }

    /// <summary>搜索列表可能还没有更新，读到作品页才知道真正的名字。</summary>
    [Theory]
    [InlineData("雲の列車 第二季", "云端列车 第二季", "", false)]
    [InlineData("雲の列車", "云端列车", "", true)]
    [InlineData("雲の列車", "", "云端列车", true)] // 只有别名对得上
    [InlineData("云端列车", "天空列车", "", true)] // 只有另一种语言的名字对得上
    [InlineData("雲の列車 第二季", "云端列车 第二季", "", true, "60")] // 用户指定了编号，不看名称
    public async Task NameOnTheWorkPage_DecidesWhetherTheListedNameWasRight(string original, string chinese, string alias, bool certain, string? id = null)
    {
        _json["/v0/subjects/60"] = JsonSerializer.Serialize(new { id = 60, type = 2, name = original, name_cn = chinese, infobox = new[] { new { key = "别名", value = alias } } });
        _search = """{"results":1,"list":[{"id":60,"type":2,"name":"雲の列車","name_cn":"云端列车"}]}""";
        var (result, links, pending) = await ImportAsync("云端列车 - 01.mp4", new IdentificationOptions
        {
            AutoAddToDatabase = true,
            PreferredWebsite = id == null ? null : "Bangumi",
            WebsiteSpecificId = id
        });
        Assert.Equal(certain ? ["https://bgm.tv/subject/60"] : [], links);
        if (certain) return;
        Assert.Contains("搜索结果里的名称一致，作品页上写的却是“雲の列車 第二季”", result.Message);
        Assert.Equal((false, true, "60"), (pending!.IsCertain, pending.IsListedDifferently, pending.Id));
        Assert.Contains("作品页上写的却是“雲の列車 第二季”", pending.Describe());
    }

    [Fact]
    public async Task PreferringChinese_FallsBackToTheOriginalNameWhenThereIsNone()
    {
        Config.Website.Bangumi.PreferChineseTitle = true;
        _json["/v0/subjects/42"] = Animation.Replace("轨道", " ");
        var match = await Match("Orbit.mp4", "42");
        Assert.Equal("Orbit", match.Metadata.Title);
        Assert.Equal(["Sky", "Space"], match.Metadata.AliasTitles.ToArray());
    }

    [Fact]
    public async Task IncorrectSubjectId_CannotProducePreviewOrCacheEntry()
    {
        _json["/v0/subjects/42"] = Manga;
        Assert.IsType<IdentificationOutcome.SitesFailed>(
            await Identify("Orbit.mp4", "42", IdentificationStrategy.Manual));
        Assert.Single(_responses.Requests);
        Assert.Null(Cache.Find(BangumiService.Site, "42"));
    }

    [Theory]
    [InlineData("42", "Orbit.mp4")]
    [InlineData("43", "Orbit.exe")]
    [InlineData("44", "Orbit.jpg")]
    [InlineData("45", "Orbit.epub")]
    public async Task CacheOnly_PendingAndApprovalKeepCreditsAndSpecificFields(string id, string file)
    {
        _json[$"/v0/subjects/{id}/persons"] = id switch
        {
            "42" => """
                [{"id":10,"relation":"企画"},{"id":11,"relation":"制作"},{"id":12,"relation":"导演"},
                 {"id":12,"relation":"剧本"}]
                """,
            "43" => """
                [{"id":10,"relation":"开发"},{"id":11,"relation":"音乐"},{"id":12,"relation":"剧本"},
                 {"id":13,"relation":"原画"}]
                """,
            _ => """[{"id":10,"relation":"出版社"},{"id":11,"relation":"作者"},{"id":12,"relation":"插画"}]"""
        };
        _json[$"/v0/subjects/{id}/characters"] = """[{"actors":[{"id":14,"name":"Stage name"}]}]""";
        var manual = await Match(file, id);
        var count = _responses.Requests.Count;
        Assert.All(_responses.Authorization, header => Assert.Equal("Bearer offline-token", header));
        manual.Draft.Preview.Circle!.Name = "Local edit";
        var copy = "Copy" + Path.GetExtension(file);
        var cached = Assert.IsType<IdentificationOutcome.Matched>(
            await Identify(copy, "00" + id, IdentificationStrategy.CacheOnly));
        Assert.Same(manual.Metadata, cached.Metadata);
        Assert.Equal("Person 10", cached.Draft.Preview.Circle?.Name);
        var files = Use<FilesService>();
        await files.RunAsync(s => s.SavePendingAsync(cached.Draft));
        await Use<MediaDbContext>().RunAsync(async db =>
        {
            Assert.False(await db.Medias.AnyAsync());
            var row = await db.PendingIdentifications.SingleAsync();
            Assert.DoesNotContain("offline-token", row.MediaBaseJson);
            Assert.DoesNotContain("ExternalId", row.MediaBaseJson);
        });
        var inbox = Use<PendingIdentificationService>();
        var draft = Assert.Single(await inbox.RunAsync(s => s.GetDraftsAsync()));
        Assert.True(draft.CacheOnly);
        draft.Preview.Title = "Approved";
        var mediaId = await files.RunAsync(s => s.CommitAsync(draft));
        var saved = (await Use<MediaService>().LoadEditAsync(mediaId))!.Draft;
        Assert.Equal("Approved", saved.Title);
        Assert.Equal(copy, saved.Source?.GetFileName());
        Assert.Equal("Person 10", saved.Circle?.Name);
        Assert.Empty(await inbox.RunAsync(s => s.GetDraftsAsync()));
        Assert.Equal(count, _responses.Requests.Count);
        switch (id)
        {
            case "42":
                var video = Assert.IsType<VideoMedia>(saved);
                Assert.Equal(12, video.Episodes);
                Assert.Equal("Person 11", Assert.Single(video.Makers!).Name);
                Assert.Equal("Person 12", Assert.Single(video.Directors!).Name);
                Assert.Equal("Person 12", Assert.Single(video.ScreenWriters!).Name);
                Assert.Equal("Stage name", Assert.Single(video.Actors!).Name);
                break;
            case "43":
                var game = Assert.IsType<GameMedia>(saved);
                Assert.Equal(Platform.Windows, Assert.Single(game.Platforms));
                Assert.Equal("Person 11", Assert.Single(game.Musicians!).Name);
                Assert.Equal("Person 12", Assert.Single(game.ScreenWriters!).Name);
                Assert.Equal("Person 13", Assert.Single(game.Illustrators!).Name);
                Assert.Equal("Stage name", Assert.Single(game.VoiceActors!).Name);
                break;
            case "44":
                var picture = Assert.IsType<PictureMedia>(saved);
                Assert.Equal(184, picture.PageNum);
                Assert.Equal("Person 11", Assert.Single(picture.Authors!).Name);
                Assert.Equal("Person 12", Assert.Single(picture.Illustrators!).Name);
                break;
            case "45":
                var text = Assert.IsType<TextMedia>(saved);
                Assert.Equal((3, 14200), (text.BookNum, text.WordCount));
                Assert.Equal("Person 11", text.Author?.Name);
                Assert.Equal("Person 12", Assert.Single(text.Illustrators!).Name);
                break;
        }
    }

    [Fact]
    public async Task MixedInfoboxValues_CombineDuplicateKeysAndKeepUnmappedFields()
    {
        _json["/v0/subjects/43"] = """
            {"id":43,"type":4,"name":"Orbit","name_cn":"轨道","date":"2023","images":{"common":"n/a","large":"https://images.invalid/large"},
             "infobox":[{"key":"平台","value":[{"v":"PC"},"Linux","windows",{}]},{"key":"平台","value":"macOS"},
                        {"key":"别名","value":"Sky"},{"key":"别名","value":[{"v":"轨道"},"Orbit","space"]},
                        {"key":"链接","value":[{"v":"file:///tmp/other"},"https://orbit.invalid/"]},
                        {"key":"发行商","value":{"v":" Studio "}},{"key":"无","value":null}]}
            """;
        var work = (await Match("Orbit.exe", "43")).Metadata;
        Assert.Equal<Platform>([Platform.Windows, Platform.Linux, Platform.Mac], Assert.IsType<WorkDetails.Game>(work.Details).Platforms);
        Assert.Equal<string>(["轨道", "Sky", "space"], work.AliasTitles);
        Assert.Null(work.ReleaseDate);
        Assert.Equal("https://images.invalid/large", work.Poster?.Url?.AbsoluteUri);
        Assert.Equal(["https://bgm.tv/subject/43", "https://orbit.invalid/"], work.Links.Select(uri => uri.AbsoluteUri));
        Assert.Equal("Studio", work.Infos["发行商"]);
        Assert.False(work.Infos.ContainsKey("平台"));
        Assert.False(work.Infos.ContainsKey("无"));
    }

    [Fact]
    public async Task BookDetails_OptionalFieldsAndIncompleteCountsUseSafeDefaults()
    {
        _json["/v0/subjects/44"] = """{"id":44,"type":1,"name":"Orbit","meta_tags":["漫画"]}""";
        _json["/v0/subjects/45"] = """
            {"id":45,"type":1,"name":"Orbit","volumes":5,"infobox":[{"key":"册数","value":"连载中"}]}
            """;
        Assert.IsType<WorkDetails.Picture>((await Match("Orbit.jpg", "44")).Metadata.Details);
        var work = (await Match("Orbit.epub", "45")).Metadata;
        Assert.Equal(5, Assert.IsType<WorkDetails.Text>(work.Details).BookNum);
        Assert.Equal("连载中", work.Infos["册数"]);
        Assert.Null(work.Poster);
        Assert.Empty(work.AliasTitles);
        Assert.DoesNotContain(_responses.Requests, r => r.AbsolutePath.EndsWith("/characters"));
    }

    [Fact]
    public async Task TagsAndStaff_UseLocalTagAndSubjectRelationDespiteUnknownCareer()
    {
        await Use<MediaDbContext>().RunAsync(async db =>
        {
            db.Tags.Add(new Tag { Name = "Adventure", Description = "Story", TopTag = new TopTag { Name = "Genre" } });
            await db.SaveChangesAsync();
        });
        _json["/v0/subjects/42/persons"] = """[{"id":10,"relation":"音乐","career":["other","writer"]}]""";
        _json["/v0/persons/10"] = """{"id":10,"name":"Composer","career":["future"],"relation":"作者"}""";
        var work = (await Match("Orbit.mp4", "42")).Metadata;
        Assert.Equal(new WorkTag("Adventure", "Story", "Genre"), Assert.Single(work.Tags));
        Assert.Equal("Composer", Assert.Single(Assert.IsType<WorkDetails.Video>(work.Details).Musicians).Name);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(6)]
    public async Task UnsupportedSubjectType_NeverLoadsPeopleOrCaches(int type)
    {
        _json["/v0/subjects/42"] = JsonSerializer.Serialize(new { id = 42, type, name = "Orbit" });
        Assert.IsType<IdentificationOutcome.NoMatch>(await Identify("Orbit.mp4", "42", IdentificationStrategy.Manual));
        Assert.Single(_responses.Requests);
        Assert.Null(Cache.Find(BangumiService.Site, "42"));
    }

    [Theory]
    [InlineData("/v0/subjects/42", """{"id":42,"type":2,"name":" "}""")]
    [InlineData("/v0/subjects/42", "broken")]
    [InlineData("/v0/subjects/42/persons", "{}")]
    [InlineData("/v0/persons/10", """{"id":11,"name":"Another person"}""")]
    public async Task InvalidSubjectOrProfile_ReportsFailureWithoutCaching(string path, string response)
    {
        _json["/v0/subjects/42/persons"] = """[{"id":10,"relation":"导演"}]""";
        _json[path] = response;
        var diagnostics = new IdentificationDiagnostics();
        using var scope = IdentificationDiagnosticsContext.BeginScope(diagnostics);
        var result = Assert.IsType<IdentificationOutcome.SitesFailed>(
            await Identify("Orbit.mp4", "42", IdentificationStrategy.Manual));
        Assert.Equal(new SiteFailure("Bangumi", SiteProblem.Unreadable), Assert.Single(result.Failures));
        Assert.Equal(WebsiteAttemptStatus.Exception, Assert.Single(diagnostics.WebsiteAttempts).Status);
        Assert.Null(diagnostics.FinalChoice);
        Assert.Null(Cache.Find(BangumiService.Site, "42"));
    }

    [Fact]
    public async Task UserSearch_TellsAdaptationsApartAndPutsTheGuessedTypeFirst()
    {
        _search = """
            {"results":5,"list":[{"id":44,"type":1,"name":"Orbit"},{"id":46,"type":3,"name":"Orbit"},{"id":43,"type":4,"name":"Orbit"},
                                 {"id":42,"type":2,"name":"Orbit","name_cn":"轨道"},{"id":47,"type":6,"name":"Orbit"}]}
            """;
        var works = (await Use<WebsiteService>().RunAsync(s => s.SearchAsync("Orbit", TopCategory.Video))).Works;
        // 音乐和三次元条目不能入库，不列出来。
        Assert.Equal([("42", "动画"), ("44", "书籍"), ("43", "游戏")], works.Select(w => (w.Id, w.Kind)));
        Assert.Equal(("Orbit（轨道）", "Bangumi · 动画"), (works[0].DisplayTitle, works[0].Describe()));
    }

    [Fact]
    public async Task Search_DistinguishesEmptyListFromInvalidResponseAndRespectsThreshold()
    {
        _search = """{"results":0}""";
        Assert.IsType<IdentificationOutcome.NoMatch>(await Identify("Orbit.epub"));
        _search = """{"results":1}""";
        Assert.IsType<IdentificationOutcome.SitesFailed>(await Identify("Orbit.epub"));
        _search = Books;
        Config.Identification.MinSimilarity = 2;
        Assert.IsType<IdentificationOutcome.NoMatch>(await Identify("Orbit.epub"));
        Assert.All(_responses.Requests, request => Assert.StartsWith("/search/subject/", request.AbsolutePath));
    }

    [Fact]
    public async Task CancelDuringProfileLookup_StopsBeforeRemainingRequestsAndCacheWrite()
    {
        _json["/v0/subjects/42/persons"] = """[{"id":10,"relation":"导演"},{"id":11,"relation":"脚本"}]""";
        using var cancel = new CancellationTokenSource();
        _responses.Reply = (uri, ct) =>
        {
            if (uri.AbsolutePath == "/v0/persons/10") cancel.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(Reply(uri));
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Identify("Orbit.mp4", "42", IdentificationStrategy.Manual, cancel.Token));
        Assert.Equal("/v0/persons/10", _responses.Requests.Last().AbsolutePath);
        Assert.Null(Cache.Find(BangumiService.Site, "42"));
    }

    [Fact]
    public async Task Provider_DirectAndRankedLookupsWithoutTokenOmitAuthorization()
    {
        Config.Website.Bangumi.ApiKey = "";
        using var scope = Root.CreateScope();
        var services = scope.ServiceProvider;
        IWebsite site = Assert.Single(services.GetServices<IWebsite>().OfType<BangumiService>());
        var direct = await site.GetWorkAsync(new("", TopCategory.Unknown, "42"));
        Assert.IsType<WorkDetails.Video>(direct?.Work.Details);
        var book = await site.GetWorkAsync(new("Orbit.epub", TopCategory.Text));
        Assert.Equal("45", book?.Work.ExternalId);
        var api = new BangumiApi(services.GetRequiredService<HttpService>(), "");
        await api.SearchAsync("a/b?#", CancellationToken.None);
        Assert.Equal("/search/subject/a%2Fb%3F%23", _responses.Requests.Last().AbsolutePath);
        Assert.All(_responses.Authorization, Assert.Null);
    }
}
