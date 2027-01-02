using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Models.Tasks;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Http;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Tasks;
using NineKgTools.Core.Services.Tasks.IdentificationTasks;
using NineKgTools.Core.Services.Tasks.Interfaces;
using NineKgTools.Core.Services.Websites;
using NineKgTools.Core.Services.Websites.Bangumi;
using NineKgTools.Core.Services.Websites.DLsite;
using NineKgTools.Core.Services.Websites.Steam;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>名称只是相近的结果先给用户确认，并且能换成别的候选。</summary>
public class WorkMatchTests : LibraryFixture
{
    private readonly Shop _shop = new();
    private readonly WebsiteResponses _steam = new() { Reply = (_, _) => throw new InvalidOperationException("没有准备回答") };
    private ScopedOperation<T> Use<T>() where T : notnull => Root.GetRequiredService<ScopedOperation<T>>();
    private ScopedOperation<MediaDbContext> Database => Use<MediaDbContext>();
    private ScopedOperation<FilesService> Files => Use<FilesService>();

    /// <summary>一个只有两部作品的站点，按名称和按编号都能查。</summary>
    private sealed class Shop : IWebsite
    {
        public static readonly WorkCandidate Sequel = new("Shop", "2", "月下旅馆 II", null, 0.93), Original = new("Shop", "1", "月下旅馆", null, 0.9);
        public WebsiteDefinition Definition { get; } = new("Shop", [TopCategory.Audio], SteamService.Site.IdRule, EnabledByDefault: true,
            ReadLink: WebsiteDefinition.LinkUnder("work", "shop.invalid"));
        public WorkMatchKind Kind { get; set; } = WorkMatchKind.SimilarTitle;
        public List<string> Requests { get; } = [];
        public Exception? Error { get; set; }

        public Task<WebsiteResult?> GetWorkAsync(WebsiteQuery query, IProgressReporter? reporter = null, CancellationToken ct = default)
        {
            Requests.Add(query.ExternalId ?? query.Name);
            var id = query.ExternalId ?? "2";
            var work = AudioWork(id == "2" ? "月下旅馆 II" : "月下旅馆", id) with { Website = "Shop", Links = [new($"https://shop.invalid/work/{id}")] };
            return Task.FromResult<WebsiteResult?>(new(work, new WorkMatch("Shop", id, Kind, 0.93, [Sequel, Original])));
        }

        public TopCategory? Asked { get; private set; }

        public Task<IReadOnlyList<WorkCandidate>> SearchAsync(WebsiteQuery query, CancellationToken ct = default)
        {
            Requests.Add(query.Name);
            Asked = query.Category;
            return Error != null ? throw Error : Task.FromResult<IReadOnlyList<WorkCandidate>>([Original, Sequel]);
        }
    }

    protected override void ConfigureServices(IServiceCollection services, Config config)
    {
        services.AddSingleton<IWebsite>(_shop);
        config.Website.Priority.Audio = ["Shop"];
        config.Website.Priority.Game = ["Steam"];
        config.TagMatching.EnableFuzzyMatching = false;
        services.RemoveAll<HttpService>();
        services.AddSingleton<HttpService>(_ => new OfflineWebsiteHttp(config, _steam));
        services.AddScoped<IWebsite, SteamService>();
        SteamService.Site.SetEnabled(config.Website, false);
    }

    private Task<TaskResult> RunAsync(string path) => Root.GetRequiredService<UnifiedTaskService>().ExecuteTaskImmediatelyAsync(
        new SingleSourceIdentificationTask(Root.GetRequiredService<IServiceScopeFactory>(), path,
            new IdentificationOptions { AutoAddToDatabase = true })
        { IsDiscovery = true });

    [Theory]
    [InlineData(WorkMatchKind.SimilarTitle, false)]
    [InlineData(WorkMatchKind.SameTitle, true)]
    [InlineData(WorkMatchKind.ById, true)]
    public async Task AutomaticImport_OnlyTakesWorksItIsSureAbout(WorkMatchKind kind, bool imported)
    {
        _shop.Kind = kind;
        var result = await RunAsync(Source(kind == WorkMatchKind.SameTitle ? "月下旅馆 II.mp3" : "月下旅馆.mp3").FullPath);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(imported ? "Imported" : "Pending", result.ResultData!["outcome"]);
        Assert.Equal(imported, await Database.RunAsync(db => db.Medias.AnyAsync()));
        var drafts = await Use<PendingIdentificationService>().RunAsync(s => s.GetDraftsAsync());
        if (imported)
        {
            Assert.Empty(drafts);
            return;
        }
        Assert.Contains("名称不完全一致", result.Message);
        // 确认时要能看到站点、匹配度和其他候选，所以要随结果一起保存。
        var match = Assert.Single(drafts).Match!;
        Assert.Equal(("Shop", "2", WorkMatchKind.SimilarTitle, 0.93), (match.Site, match.Id, match.Kind, match.Score));
        Assert.Equal([Shop.Sequel, Shop.Original], match.Candidates.ToArray());
    }

    /// <summary>真实的 Steam 识别流程，只有网络请求换成固定的回答。</summary>
    private async Task<TaskResult> RunOnSteamAsync(string name, IdentificationOptions? options = null)
    {
        SteamService.Site.SetEnabled(Root.GetRequiredService<Config>().Website, true);
        _steam.Reply = (url, _) => Task.FromResult(url.Host == "steamcommunity.com"
            ? """[{"appid":"900001","name":"月下旅馆"}]"""
            : """
              {"900001":{"success":true,"data":{"type":"game","steam_appid":900001,"name":"月下旅馆",
               "developers":["月光社","另一个工作室"],"publishers":["夜行发行"],"short_description":"简介","detailed_description":"描述"}}}
              """);
        var folder = Directory.CreateDirectory(Path.Combine(Folder, name));
        await File.WriteAllTextAsync(Path.Combine(folder.FullName, "Game.exe"), "test");
        return await Root.GetRequiredService<UnifiedTaskService>().ExecuteTaskImmediatelyAsync(
            new SingleSourceIdentificationTask(Root.GetRequiredService<IServiceScopeFactory>(), folder.FullName,
                options ?? new IdentificationOptions { AutoAddToDatabase = true })
            { IsDiscovery = true });
    }

    [Theory]
    [InlineData("【重制版】月下旅馆", "名称不完全一致")]
    [InlineData("【外传】月下旅馆", "名称不完全一致")]
    [InlineData("【月光社】【重制版】月下旅馆", "名称不完全一致")]
    [InlineData("【海滨】月下旅馆", "“海滨”")]
    [InlineData("【月光社】月下旅馆", null)]
    [InlineData("[夜行发行] 月下旅馆 v1.2", null)]
    [InlineData("[某某汉化组] 月下旅馆", null)]
    [InlineData("月下旅馆", null)]
    public async Task LeadingBracket_DecidesWhetherTheRealSiteResultIsImported(string name, string? reason)
    {
        var result = await RunOnSteamAsync(name);
        Assert.True(result.Success, result.ErrorMessage);
        var pending = await Use<PendingIdentificationService>().RunAsync(s => s.GetDraftsAsync());
        if (reason == null)
        {
            Assert.Equal("Imported", result.ResultData!["outcome"]);
            Assert.Equal("月下旅馆", await Database.RunAsync(db => db.Medias.Select(m => m.Title).SingleAsync()));
            Assert.Empty(pending);
            return;
        }
        Assert.Equal("Pending", result.ResultData!["outcome"]);
        Assert.Contains(reason, result.Message);
        Assert.False(await Database.RunAsync(db => db.Medias.AnyAsync()));
        var match = Assert.Single(pending).Match!;
        Assert.Equal((false, "900001"), (match.IsCertain, match.Id));
        Assert.Contains(reason, match.Describe());
    }

    [Fact]
    public async Task ExplicitNumber_IsImportedWhateverTheBracketsSay()
    {
        var options = new IdentificationOptions { AutoAddToDatabase = true, PreferredWebsite = "Steam", WebsiteSpecificId = "900001" };
        var result = await RunOnSteamAsync("【重制版】月下旅馆", options);
        Assert.Equal("Imported", result.ResultData!["outcome"]);
        Assert.Equal(1, await Database.RunAsync(db => db.Medias.CountAsync()));
    }

    [Fact]
    public async Task ChoosingAnotherCandidate_ReplacesThePendingResultInOneStep()
    {
        var path = Source("月下旅馆.mp3").FullPath;
        await RunAsync(path);
        var draft = Assert.Single(await Use<PendingIdentificationService>().RunAsync(s => s.GetDraftsAsync()));
        var other = draft.Match!.Candidates.Single(c => c.Id != draft.Match.Id);
        var preview = await Files.RunAsync(s => s.IdentifyForPreviewAsync(path,
            IdentificationOptions.CreateManual(other.Site, other.Id), expectedSource: draft.Source));
        Assert.Equal("月下旅馆", preview.Media!.Title);
        // 只看不确认时，原来的待入库结果还在。
        Assert.Equal("月下旅馆 II", Assert.Single(await Use<PendingIdentificationService>().RunAsync(s => s.GetDraftsAsync())).Preview.Title);

        await Files.RunAsync(s => s.CommitAsync(preview.Draft!));
        Assert.Equal("月下旅馆", await Database.RunAsync(db => db.Medias.Select(m => m.Title).SingleAsync()));
        Assert.False(await Database.RunAsync(db => db.PendingIdentifications.AnyAsync()));
    }

    [Fact]
    public async Task ResultsStoredWithoutMatchDetails_StillOpen()
    {
        await RunAsync(Source("月下旅馆.mp3").FullPath);
        foreach (var stored in new[] { null, "{}", "broken" })
        {
            await Database.RunAsync(db => db.Database.ExecuteSqlAsync($"UPDATE PendingIdentifications SET Match = {stored}"));
            var draft = Assert.Single(await Use<PendingIdentificationService>().RunAsync(s => s.GetDraftsAsync()));
            Assert.Null(draft.Match);
            Assert.Equal("月下旅馆 II", draft.Preview.Title);
        }
    }

    [Fact]
    public async Task FolderName_IsUsedWhole()
    {
        var folder = Directory.CreateDirectory(Path.Combine(Folder, "Dr.Stone"));
        await File.WriteAllTextAsync(Path.Combine(folder.FullName, "01.mp3"), "test");
        await RunAsync(folder.FullName);
        await RunAsync(Source("雨夜书店.v2.mp3").FullPath);
        Assert.Equal(["Dr.Stone", "雨夜书店.v2"], _shop.Requests);
    }

    private Task<WorkSearch> SearchAsync(string text) =>
        Use<WebsiteService>().RunAsync(s => s.SearchAsync(text, TopCategory.Audio));

    [Fact]
    public async Task CustomName_ReplacesTheFileNameWhenSearching()
    {
        var path = Source("一个看不出作品的文件名.mp3").FullPath;
        var options = new IdentificationOptions { CustomIdentificationName = " 月下旅馆 v1.0 特别版 " };
        Assert.NotNull((await Files.RunAsync(s => s.IdentifyForPreviewAsync(path, options))).Draft);
        Assert.Equal(["月下旅馆 v1.0 特别版"], _shop.Requests);

        // 手动模式按编号查，名称用作入库标题。
        var manual = IdentificationOptions.CreateManual("Shop", "1");
        manual.CustomIdentificationName = "我取的名字";
        var draft = (await Files.RunAsync(s => s.IdentifyForPreviewAsync(path, manual))).Draft!;
        Assert.Equal(("我取的名字", "1"), (draft.Preview.Title, _shop.Requests[1]));
    }

    [Fact]
    public async Task Search_AsksEverySiteEvenWhenTheGuessedTypeIsWrong()
    {
        // 文件夹里有很多音频的游戏会被猜成音频。用户自己查找时不能因此漏掉别的站点。
        var found = await Use<WebsiteService>().RunAsync(s => s.SearchAsync("月下旅馆", TopCategory.Game));
        Assert.Equal(["1", "2"], found.Works.Select(w => w.Id).Order());
        Assert.Equal((TopCategory.Game, null), (_shop.Asked, found.EmptyNote));

        foreach (var site in await Use<WebsiteService>().RunAsync(s => Task.FromResult(s.Catalog.Sites.ToArray())))
            site.SetEnabled(Root.GetRequiredService<Config>().Website, false);
        Assert.Contains("没有启用任何站点", (await Use<WebsiteService>().RunAsync(s => s.SearchAsync("月下旅馆", TopCategory.Audio))).EmptyNote);
    }

    [Fact]
    public async Task Search_AcceptsNamesNumbersAndWorkPages()
    {
        Assert.Equal(["1", "2"], (await SearchAsync(" 月下旅馆 ")).Works.Select(w => w.Id).Order());
        Assert.Equal(["月下旅馆"], _shop.Requests);

        _shop.Requests.Clear();
        var page = Assert.Single((await SearchAsync("https://shop.invalid/work/2/some_title?from=list")).Works);
        Assert.Equal(("Shop", "2"), (page.Site, page.Id));
        Assert.Empty(_shop.Requests);
        Assert.Empty((await SearchAsync("https://elsewhere.invalid/work/2")).Works);

        // 纯数字可能是编号，也可能就是作品名，两种都给出来。
        Assert.Equal(["7", "2", "1"], (await SearchAsync("007")).Works.Select(w => w.Id));
    }

    [Fact]
    public async Task Search_ReportsSitesThatFailedInsteadOfAnEmptyResult()
    {
        _shop.Error = new HttpRequestException("offline");
        var search = await SearchAsync("月下旅馆");
        Assert.Empty(search.Works);
        Assert.Equal(new SiteFailure("Shop", SiteProblem.Unreachable), Assert.Single(search.Failures));
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Use<WebsiteService>().RunAsync(s => s.SearchAsync("月下旅馆", TopCategory.Audio, stop.Token)));
    }

    [Theory]
    [InlineData("https://bgm.tv/subject/22905", "Bangumi", "22905")]
    [InlineData("https://bangumi.tv/subject/22905/characters", "Bangumi", "22905")]
    [InlineData("https://bgm.tv/person/22905", "Bangumi", null)]
    [InlineData("https://store.steampowered.com/app/730/CounterStrike_2/", "Steam", "730")]
    [InlineData("https://store.steampowered.com/bundle/730", "Steam", null)]
    [InlineData("https://www.dlsite.com/maniax/work/=/product_id/RJ01081508.html/?locale=zh_CN", "DLsite", "RJ01081508")]
    [InlineData("https://www.dlsite.com/maniax/circle/profile/=/maker_id/RG12345.html", "DLsite", null)]
    [InlineData("https://dlsite.com.evil.invalid/work/RJ01081508.html", "DLsite", null)]
    public void WorkPages_AreReadPerSite(string link, string name, string? id)
    {
        var site = new[] { BangumiService.Site, SteamService.Site, DLsiteService.Site }.Single(s => s.Name == name);
        Assert.Equal(id, site.ReadId(new Uri(link)));
    }
}
