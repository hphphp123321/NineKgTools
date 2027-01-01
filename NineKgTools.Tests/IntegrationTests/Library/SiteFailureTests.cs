using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Models.Tasks;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Progress;
using NineKgTools.Core.Services.Source;
using NineKgTools.Core.Services.Tasks;
using NineKgTools.Core.Services.Tasks.IdentificationTasks;
using NineKgTools.Core.Services.Tasks.Interfaces;
using NineKgTools.Core.Services.Websites;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>站点没能答复时，来源要留在待识别列表，写明原因，并在下次扫描或启动时再试。</summary>
public class SiteFailureTests : LibraryFixture
{
    private readonly FakeSite _dlsite = new("DLsite"), _steam = new("Steam"), _bangumi = new("Bangumi");

    private ScopedOperation<T> Use<T>() where T : notnull => Root.GetRequiredService<ScopedOperation<T>>();
    private ScopedOperation<MediaDbContext> Database => Use<MediaDbContext>();
    private UnifiedTaskService Tasks => Root.GetRequiredService<UnifiedTaskService>();
    private TaskMetadataStore Metadata => Root.GetRequiredService<TaskMetadataStore>();
    private Task<MediaSource> OnlySourceAsync() => Database.RunAsync(db => db.MediaSources.AsNoTracking().SingleAsync());

    private sealed class FakeSite(string name) : IWebsite
    {
        public WebsiteDefinition Definition { get; } = new(name, [TopCategory.Audio], EnabledByDefault: true);
        public int Calls { get; private set; }
        public Func<WorkMetadata?> Answer { get; set; } = () => null;

        public async Task<WebsiteResult?> GetWorkAsync(WebsiteQuery query, IProgressReporter? reporter = null,
            CancellationToken ct = default)
        {
            Calls++;
            await Task.Yield();
            return Answer() is { } work ? new WebsiteResult(work, WorkMatch.ById(name, work.ExternalId)) : null;
        }
    }

    protected override void ConfigureServices(IServiceCollection services, Config config)
    {
        foreach (var site in new[] { _dlsite, _steam, _bangumi }) services.AddSingleton<IWebsite>(site);
        config.Website.Priority.Audio = ["DLsite", "Steam", "Bangumi"];
        config.Website.Priority.Unknown = [];
        // 不等退避时间，由测试自己执行下一次尝试。
        config.Tasks.RetryCount = 1;
    }

    private static WorkMetadata? Offline() => throw new HttpRequestException("Connection refused");

    private void Disconnect()
    {
        foreach (var site in new[] { _dlsite, _steam, _bangumi }) site.Answer = Offline;
    }

    private Task<TaskResult> RunAsync(string path, bool routine = false) => Tasks.ExecuteTaskImmediatelyAsync(
        new SingleSourceIdentificationTask(Root.GetRequiredService<IServiceScopeFactory>(), path, new IdentificationOptions())
        { IsDiscovery = true, SkipKnownUnmatched = routine });

    public static TheoryData<Exception, SiteProblem, string> Reasons => new()
    {
        { new HttpRequestException("Name or service not known"), SiteProblem.Unreachable, "连不上 DLsite，请检查网络或代理。" },
        { new TimeoutException(), SiteProblem.Timeout, "DLsite 没有及时响应，请检查网络或代理。" },
        { new TaskCanceledException(), SiteProblem.Timeout, "DLsite 没有及时响应，请检查网络或代理。" },
        { new HttpRequestException("", null, HttpStatusCode.Unauthorized), SiteProblem.Rejected, "DLsite 没有通过身份验证（401），请检查站点设置里的密钥。" },
        { new HttpRequestException("", null, HttpStatusCode.Forbidden), SiteProblem.Rejected, "DLsite 拒绝了请求（403），请检查代理和站点设置。" },
        { new HttpRequestException("", null, HttpStatusCode.TooManyRequests), SiteProblem.Rejected, "DLsite 限制了请求次数（429），请过一会儿再试。" },
        { new HttpRequestException("", null, HttpStatusCode.BadGateway), SiteProblem.Rejected, "DLsite 暂时出错（502），请过一会儿再试。" },
        { new JsonException("secret payload"), SiteProblem.Unreadable, "DLsite 返回的内容读不懂，可能被代理或登录页拦截。" },
        { new InvalidOperationException("secret detail"), SiteProblem.Internal, "处理 DLsite 的资料时出错，详情见日志。" }
    };

    [Theory]
    [MemberData(nameof(Reasons))]
    public void EveryKindOfFailure_IsExplainedWithoutTheRawError(Exception error, SiteProblem problem, string text)
    {
        var failure = SiteFailure.From("DLsite", error);
        Assert.Equal(problem, failure.Problem);
        Assert.Equal(text, SiteFailure.Describe([failure]));
    }

    [Fact]
    public void Description_GroupsSitesByReasonAndListsTheCommonOneFirst()
    {
        SiteFailure[] all =
        [
            new("Steam", SiteProblem.Rejected, 503), new("DLsite", SiteProblem.Unreachable),
            new("Bangumi", SiteProblem.Unreachable), new("DLsite", SiteProblem.Unreachable)
        ];
        Assert.Equal("连不上 DLsite、Bangumi，请检查网络或代理；Steam 暂时出错（503），请过一会儿再试。", SiteFailure.Describe(all));
        Assert.Equal("连不上 DLsite、Bangumi；Steam 暂时出错（503）", SiteFailure.Summarize(all));
    }

    /// <summary>有的是整个存储读不到，有的只是作品里面单独挂载的文件夹没有接上，分开说，后一种写出是哪一个。</summary>
    [Fact]
    public void StorageFailures_NameTheFoldersInsideTheWorks()
    {
        SiteFailure[] all = [SiteFailure.Storage, SiteFailure.Storage with { Site = "CD2" }, SiteFailure.Storage with { Site = "正文" }];
        Assert.Equal("作品里面的“CD2、正文”所在的存储没有接上；所在的存储读不到", SiteFailure.Summarize(all));
        Assert.Equal("所在的存储读不到，请检查 NAS 或硬盘有没有接上。", SiteFailure.Describe(all[..1]));
        Assert.Equal("作品里面的“CD2”所在的存储没有接上，请恢复连接后重试，不再用那一块的，先删掉这个空的文件夹或者断开的链接。", SiteFailure.Describe(all[1..2]));
    }

    [Fact]
    public async Task AllSitesOffline_SourceStaysWithEverySiteNamedAndIsClearedOnceItSucceeds()
    {
        Disconnect();
        var path = Source("offline.mp3").FullPath;
        var result = await RunAsync(path);
        Assert.False(result.Success);
        Assert.Equal("连不上 DLsite、Steam、Bangumi，请检查网络或代理。", result.ErrorMessage);
        Assert.Equal(["DLsite", "Steam", "Bangumi"], (await OnlySourceAsync()).SiteFailures!.Select(f => f.Site));
        var counts = await Use<PendingIdentificationService>().RunAsync(s => s.GetInboxCountsAsync());
        Assert.Equal(new InboxCounts(Unidentified: 1, Pending: 0, NeedsReview: 0, Failed: 1), counts);

        _dlsite.Answer = () => AudioWork("Album", "1") with { Website = "DLsite" };
        Assert.True((await RunAsync(path)).Success);
        var saved = await OnlySourceAsync();
        Assert.True(saved.InDatabase);
        Assert.Null(saved.SiteFailures);
    }

    [Fact]
    public async Task OneSiteOffline_IsNotReportedAsNoMatch()
    {
        _steam.Answer = Offline;
        var result = await RunAsync(Source("partly.mp3").FullPath);
        Assert.Equal("SitesFailed", result.ResultData!["outcome"]);
        Assert.Equal(1, _bangumi.Calls);
        Assert.Equal("Steam", Assert.Single((await OnlySourceAsync()).SiteFailures!).Site);
    }

    [Fact]
    public async Task RoutineScan_RetriesOutagesButNotSourcesThatHadNoMatch()
    {
        Disconnect();
        var path = Source("routine.mp3").FullPath;
        await RunAsync(path, routine: true);
        await RunAsync(path, routine: true);
        Assert.Equal(2, _dlsite.Calls);

        foreach (var site in new[] { _dlsite, _steam, _bangumi }) site.Answer = () => null;
        Assert.Equal("NoMatch", (await RunAsync(path, routine: true)).ResultData!["outcome"]);
        Assert.Null((await OnlySourceAsync()).SiteFailures);
        Assert.Equal("KnownUnmatched", (await RunAsync(path, routine: true)).ResultData!["outcome"]);
        Assert.Equal(3, _dlsite.Calls);
    }

    [Fact]
    public async Task RemovedWhileWaitingForTheRetry_IsNotAddedBack()
    {
        Disconnect();
        var path = Source("removed.mp3").FullPath;
        await Use<FilesService>().RunAsync(s => s.IdentifyDiscoveredAsync(path, new IdentificationOptions(), Root.GetRequiredService<SourceDiscovery>().Now));
        var id = Assert.Single(Metadata.GetActiveTaskIds());
        await Tasks.ExecuteTaskAsync(id, null);
        Assert.Equal(1, Metadata.GetRetryCount(id));
        await Use<SourceService>().RunAsync(async s => await s.RemoveUnidentifiedAsync((await OnlySourceAsync()).Id));

        await Tasks.ExecuteTaskAsync(id, null);
        Assert.Empty(Metadata.GetActiveTaskIds());
        Assert.Equal(1, _dlsite.Calls);
        Assert.False(await Database.RunAsync(db => db.MediaSources.AnyAsync()));
    }

    private async Task<string> QueueAsync(string path) => (await Use<FilesService>().RunAsync(s =>
        s.IdentifyDiscoveredAsync(path, new IdentificationOptions { AutoAddToDatabase = true }, Root.GetRequiredService<SourceDiscovery>().Now)))!;

    private void Reconnect() => _dlsite.Answer = () => AudioWork("Album", "1") with { Website = "DLsite" };

    private async Task AssertNothingWasAddedAsync() => await Database.RunAsync(async db =>
    {
        Assert.False(await db.MediaSources.AnyAsync());
        Assert.False(await db.PendingIdentifications.AnyAsync());
        Assert.False(await db.Medias.AnyAsync());
        return true;
    });

    [Fact]
    public async Task FirstFailure_IsRetriedAndImportedOnceTheSiteAnswers()
    {
        Disconnect();
        var path = Source("again.mp3").FullPath;
        var id = await QueueAsync(path);
        await Tasks.ExecuteTaskAsync(id, null);
        Assert.Equal((1, 1), (Metadata.GetRetryCount(id), (await OnlySourceAsync()).Id));

        Reconnect();
        await Tasks.ExecuteTaskAsync(id, null);
        Assert.Empty(Metadata.GetActiveTaskIds());
        Assert.True((await OnlySourceAsync()).InDatabase);
        Assert.Equal(2, _dlsite.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RemovedWhileTheSiteWasAnswering_IsNeitherRetriedNorAddedBack(bool found)
    {
        // 上次没识别成的来源又被扫描到。请求发出去之后，用户把它从列表移除，文件留在磁盘上。
        Disconnect();
        var path = Source("removed.mp3").FullPath;
        await RunAsync(path);
        var calls = _dlsite.Calls;
        var id = await QueueAsync(path);
        _dlsite.Answer = () =>
        {
            Use<SourceService>().RunAsync(async s => await s.RemoveUnidentifiedAsync((await OnlySourceAsync()).Id)).GetAwaiter().GetResult();
            return found ? AudioWork("Album", "1") with { Website = "DLsite" } : Offline();
        };
        await Tasks.ExecuteTaskAsync(id, null);
        Assert.Empty(Metadata.GetActiveTaskIds());
        await AssertNothingWasAddedAsync();

        // 站点恢复之后，旧任务也不会再动它。
        Reconnect();
        await Tasks.ExecuteTaskAsync(id, null);
        Assert.Equal(calls + 1, _dlsite.Calls);
        await AssertNothingWasAddedAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemovedAfterAFailedSave_IsNotImportedByTheRetry(bool registeredAgain)
    {
        // 找到了作品，保存时出错，任务等着重试。这期间用户移除了来源，重试不能当成新文件再入库。
        Disconnect();
        var path = Source("unsaved.mp3").FullPath;
        await RunAsync(path);
        var calls = _dlsite.Calls;
        Reconnect();
        await Database.RunAsync(db => db.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER busy BEFORE INSERT ON Medias BEGIN SELECT RAISE(ABORT, 'busy'); END"));
        var id = await QueueAsync(path);
        await Tasks.ExecuteTaskAsync(id, null);
        Assert.Equal(1, Metadata.GetRetryCount(id));
        await Database.RunAsync(db => db.Database.ExecuteSqlRawAsync("DROP TRIGGER busy"));
        await Use<SourceService>().RunAsync(async s => await s.RemoveUnidentifiedAsync((await OnlySourceAsync()).Id));
        // 同一个路径后来又登记成新的来源时，也不归旧任务管。
        if (registeredAgain) await Use<SourceService>().RunAsync(s => s.AddMediaSourceAsync(new MediaSource(path)));

        await Tasks.ExecuteTaskAsync(id, null);
        Assert.Empty(Metadata.GetActiveTaskIds());
        Assert.Equal(calls + 1, _dlsite.Calls);
        if (!registeredAgain) await AssertNothingWasAddedAsync();
        else Assert.Equal(SourceState.Unidentified, (await OnlySourceAsync()).Classify(false, false));
    }

    [Theory]
    [InlineData(false)] // 没有匹配到，从待识别列表里移除
    [InlineData(true)] // 已经入库，把作品移除
    public async Task RemovedWhileAnotherTaskWasQueued_IsNotAddedBackByIt(bool imported)
    {
        // 新文件刚放进去，监视和用户各提交了一个任务。这时它还没有登记过，两个任务记下的都是“没有来源”。
        var path = Source("新作品.mp3").FullPath;
        var (first, second) = (await QueueAsync(path), await QueueAsync(path));
        if (imported) Reconnect();
        await Tasks.ExecuteTaskAsync(first, null);
        if (imported) await Use<MediaService>().RunAsync(async s => await s.RemoveMediaAsync((await Database.RunAsync(db => db.Medias.SingleAsync())).Id));
        else await Use<SourceService>().RunAsync(async s => await s.RemoveUnidentifiedAsync((await OnlySourceAsync()).Id));

        Reconnect();
        await Tasks.ExecuteTaskAsync(second, null);
        Assert.Empty(Metadata.GetActiveTaskIds());
        await AssertNothingWasAddedAsync();

        // 移除之后重新提交的照常识别
        await Tasks.ExecuteTaskAsync(await QueueAsync(path), null);
        Assert.True((await OnlySourceAsync()).InDatabase);
    }

    [Theory]
    [InlineData("imported")] // 已经入库，把作品移除
    [InlineData("unidentified")] // 从待识别列表里移除
    [InlineData("pending")] // 丢弃待入库的候选
    public async Task DismissedWhileTheScanWasQueued_IsNotBroughtBackByIt(string kind)
    {
        // 重新扫描时排着很多任务，还没轮到的那一个，用户先处理掉了。过几分钟它不能又回来。
        var path = Source("作品.mp3").FullPath;
        if (kind != "unidentified") Reconnect();
        await Tasks.ExecuteTaskImmediatelyAsync(new SingleSourceIdentificationTask(Root.GetRequiredService<IServiceScopeFactory>(), path,
            new IdentificationOptions { AutoAddToDatabase = kind == "imported" }));
        var scan = await Use<FilesService>().RunAsync(s => s.IdentifyBatchMedia(Folder, startMonitoring: false));
        await Tasks.ExecuteParentTaskAsync(scan, null);
        var id = Assert.Single(Metadata.GetActiveTaskIds(), task => task != scan);
        if (kind == "imported") await Use<MediaService>().RunAsync(async s => await s.RemoveMediaAsync((await Database.RunAsync(db => db.Medias.SingleAsync())).Id));
        else if (kind == "unidentified") await Use<SourceService>().RunAsync(async s => await s.RemoveUnidentifiedAsync((await OnlySourceAsync()).Id));
        else await Use<PendingIdentificationService>().RunAsync(async s => await s.DiscardAsync((await s.LoadInboxAsync()).Drafts.Single()));

        Reconnect();
        await Tasks.ExecuteTaskAsync(id, null);
        var inbox = await Use<PendingIdentificationService>().RunAsync(s => s.LoadInboxAsync());
        Assert.Equal((0, kind == "pending" ? 1 : 0), (inbox.Drafts.Count, inbox.Unidentified.Count));
        Assert.False(await Database.RunAsync(db => db.Medias.AnyAsync()));
    }

    [Fact]
    public async Task RemovedWhileAnotherTaskWasAskingTheSite_IsNotAddedBackByIt()
    {
        // 同一个新文件上有两个任务。监视提交的先得出结果，用户把它移除了，这时用户自己提交的那个还在等站点答复。
        var path = Source("新作品.mp3").FullPath;
        var first = await Use<FilesService>().RunAsync(s => s.IdentifySingleMedia(path));
        Reconnect();
        _dlsite.Answer = () =>
        {
            _dlsite.Answer = () => null;
            Tasks.ExecuteTaskAsync(QueueAsync(path).Result, null).Wait();
            Use<SourceService>().RunAsync(async s => await s.RemoveUnidentifiedAsync((await OnlySourceAsync()).Id)).Wait();
            return AudioWork("新作品", "1") with { Website = "DLsite" };
        };
        await Tasks.ExecuteTaskAsync(first, null);
        await AssertNothingWasAddedAsync();
    }

    [Fact]
    public async Task IdentifyingAPendingSourceAgain_ReportsTheOutageAndKeepsTheCandidate()
    {
        // 待入库里已经有候选，用户再次把它加入识别队列，这时站点连不上。来源还在，不能说它已经移除。
        Disconnect();
        var source = Source("again.mp3");
        await Use<FilesService>().RunAsync(async s =>
            await s.SavePendingAsync((await s.BeginManualAddAsync(source.FullPath)).CreateDraft("Mine", TopCategory.Audio)));
        var id = await Use<FilesService>().RunAsync(s => s.IdentifySingleMedia(source.FullPath, new IdentificationOptions()));
        await Tasks.ExecuteTaskAsync(id, null);
        Assert.Equal(1, Metadata.GetRetryCount(id)); // 照常等着再试
        var result = await Tasks.ExecuteTaskImmediatelyAsync(
            new SingleSourceIdentificationTask(Root.GetRequiredService<IServiceScopeFactory>(), source.FullPath, new IdentificationOptions()));
        Assert.Equal((false, true), (result.Success, result.Retryable));
        Assert.Contains("连不上 DLsite", result.ErrorMessage);
        Assert.Equal("Mine", Assert.Single((await Use<PendingIdentificationService>().RunAsync(s => s.LoadInboxAsync())).Drafts).Preview.Title);
        Assert.Null((await OnlySourceAsync()).SiteFailures);
    }

    [Theory]
    [InlineData("replaced", true)]
    [InlineData("replaced", false)]
    [InlineData("discarded", true)]
    [InlineData("added", true)]
    [InlineData("nothing", false)]
    public async Task CandidateChangedBeforeTheRetry_IsLeftAlone(string change, bool autoAdd)
    {
        await CheckOldTaskAsync(change, autoAdd, failsFirst: true);
    }

    [Theory]
    [InlineData("replaced", true)]
    [InlineData("discarded", false)]
    [InlineData("nothing", true)]
    public async Task CandidateChangedWhileTheTaskWasQueued_IsLeftAlone(string change, bool autoAdd)
    {
        await CheckOldTaskAsync(change, autoAdd, failsFirst: false);
    }

    /// <summary>用户让已有的来源重新识别，任务还没有得出结果时，他又自己改了识别结果。</summary>
    private async Task CheckOldTaskAsync(string change, bool autoAdd, bool failsFirst)
    {
        Disconnect();
        var path = Source("again.mp3").FullPath;
        var files = Use<FilesService>();
        var inbox = Use<PendingIdentificationService>();
        async Task StageAsync(string title) => await files.RunAsync(async s =>
            await s.SavePendingAsync((await s.BeginManualAddAsync(path)).CreateDraft(title, TopCategory.Audio)));
        async Task<string[]> CandidatesAsync() => (await inbox.RunAsync(s => s.LoadInboxAsync())).Drafts.Select(d => d.Preview.Title).ToArray();
        if (change != "added") await StageAsync("A");

        var id = await files.RunAsync(s => s.IdentifySingleMedia(path, new IdentificationOptions { AutoAddToDatabase = autoAdd }));
        if (failsFirst)
        {
            await Tasks.ExecuteTaskAsync(id, null);
            Assert.Equal(1, Metadata.GetRetryCount(id)); // 站点没有答复，等着再试
        }
        if (change is "replaced" or "added") await StageAsync("B");
        else if (change == "discarded")
        {
            var draft = Assert.Single((await inbox.RunAsync(s => s.LoadInboxAsync())).Drafts);
            await inbox.RunAsync(s => s.DiscardAsync(draft));
        }
        var before = await Database.RunAsync(db => db.PendingIdentifications.AsNoTracking().Select(p => new { p.Id, p.IdentifiedAt, p.MediaBaseJson }).ToArrayAsync());

        _dlsite.Answer = () => AudioWork("C", "1") with { Website = "DLsite" };
        await Tasks.ExecuteTaskAsync(id, null);
        Assert.Empty(Metadata.GetActiveTaskIds());
        var titles = await Database.RunAsync(db => db.Medias.Select(m => m.Title).ToArrayAsync());
        if (change == "nothing")
        {
            Assert.Equal(autoAdd ? ["C"] : [], titles);
            Assert.Equal(autoAdd ? [] : ["C"], await CandidatesAsync());
            return;
        }
        Assert.Empty(titles);
        Assert.Equal(before, await Database.RunAsync(db => db.PendingIdentifications.AsNoTracking().Select(p => new { p.Id, p.IdentifiedAt, p.MediaBaseJson }).ToArrayAsync()));
        Assert.Equal(change == "discarded" ? [] : ["B"], await CandidatesAsync());
        Assert.Contains("识别结果已经换过", Root.GetRequiredService<TaskProgressService>().GetProgress(id)!.ErrorMessage);
    }

    [Theory]
    [InlineData("removed")]
    [InlineData("imported")]
    [InlineData("staged")]
    public async Task ChangedDuringTheLookup_LateFailureLeavesTheNewStateAlone(string change)
    {
        var source = Source("late.mp3");
        await Use<SourceService>().RunAsync(s => s.AddMediaSourceAsync(source));
        Disconnect();
        _dlsite.Answer = () =>
        {
            var work = Use<FilesService>().RunAsync(async s =>
            {
                if (change == "removed") { await Use<SourceService>().RunAsync(x => x.RemoveUnidentifiedAsync(source.Id)); return; }
                var draft = (await s.BeginManualAddAsync(source.FullPath)).CreateDraft("Mine", TopCategory.Audio);
                if (change == "imported") await s.CommitAsync(draft);
                else await s.SavePendingAsync(draft);
            });
            work.GetAwaiter().GetResult();
            return Offline();
        };
        Assert.False((await RunAsync(source.FullPath)).Success);

        var current = await Database.RunAsync(db => db.MediaSources.AsNoTracking().ToListAsync());
        if (change == "removed")
        {
            Assert.Empty(current);
            return;
        }
        Assert.Null(Assert.Single(current).SiteFailures);
        Assert.Equal(change == "imported", current[0].InDatabase);
        Assert.Empty((await Use<PendingIdentificationService>().RunAsync(s => s.LoadInboxAsync())).Issues);
    }

    [Fact]
    public async Task Preview_RecordsTheOutageExceptForAnIdTheUserTyped()
    {
        Disconnect();
        var path = Source("preview.mp3").FullPath;
        var typed = await Use<FilesService>().RunAsync(s =>
            s.IdentifyForPreviewAsync(path, IdentificationOptions.CreateManual("Steam", "7")));
        Assert.Equal("连不上 Steam，请检查网络或代理。", typed.FailureMessage);
        Assert.False(await Database.RunAsync(db => db.MediaSources.AnyAsync()));

        var searched = await Use<FilesService>().RunAsync(s => s.IdentifyForPreviewAsync(path, new IdentificationOptions()));
        Assert.Equal("连不上 DLsite、Steam、Bangumi，请检查网络或代理。", searched.FailureMessage);
        Assert.Equal(3, (await OnlySourceAsync()).SiteFailures!.Count);
    }

    [Fact]
    public async Task Startup_RetriesFailedFoldersTheScanDoesNotPickUp()
    {
        // 媒体文件都在下一层的文件夹，扫描不会收。用户单独识别过、因为站点连不上而失败的，启动时要自己再试。
        Disconnect();
        async Task<string> AlbumAsync(string name, string inside)
        {
            var file = Path.Combine(Folder, name, inside);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllTextAsync(file, "test");
            await RunAsync(Path.Combine(Folder, name));
            return Path.Combine(Folder, name);
        }
        await AlbumAsync("扫描会收的", "01.mp3");
        await AlbumAsync("分了两张碟的", Path.Combine("Disc 1", "01.mp3"));
        await Use<FilesService>().RunAsync(s => s.StartProcessConfiguredFolders());
        T[] Queued<T>() => Metadata.GetActiveTaskIds().Select(id => Metadata.Find(id)!.Task).OfType<T>().ToArray();
        await Tasks.ExecuteParentTaskAsync(Assert.Single(Queued<BatchSourceIdentificationTask>()).TaskId, null);
        Assert.Equal(["识别: 分了两张碟的", "识别: 扫描会收的"], Queued<SingleSourceIdentificationTask>().Select(t => t.TaskName).Order(StringComparer.Ordinal)); // 各一次
    }

    [Fact]
    public async Task Startup_RetriesFailedSourcesOutsideTheWatchedFolders()
    {
        Disconnect();
        var elsewhere = Directory.CreateTempSubdirectory("ninekg-elsewhere-");
        try
        {
            var single = Path.Combine(elsewhere.FullName, "single.mp3");
            await File.WriteAllTextAsync(single, "test");
            var gone = Path.Combine(elsewhere.FullName, "gone.mp3");
            await File.WriteAllTextAsync(gone, "test");
            foreach (var path in new[] { Source("watched.mp3").FullPath, single, gone }) await RunAsync(path);
            File.Delete(gone);
            foreach (var site in new[] { _dlsite, _steam, _bangumi }) site.Answer = () => null;
            await RunAsync(Source("unmatched.mp3").FullPath);

            await Use<FilesService>().RunAsync(s => s.StartProcessConfiguredFolders());
            // 监视文件夹里的由扫描任务负责，不重复排队；已经不在磁盘上的不试。
            var queued = Metadata.GetActiveTaskIds().Select(id => Metadata.Find(id)!.Task).ToArray();
            var retry = Assert.Single(queued.OfType<SingleSourceIdentificationTask>());
            Assert.Contains("single.mp3", retry.TaskName);
            Assert.Single(queued.OfType<BatchSourceIdentificationTask>());

            await Tasks.ExecuteTaskAsync(retry.TaskId, null);
            Assert.Null((await Database.RunAsync(db => db.MediaSources.SingleAsync(s => s.FullPath == single))).SiteFailures);
        }
        finally
        {
            elsewhere.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task UnreadableReason_StillCountsAsAnOutage()
    {
        Disconnect();
        await RunAsync(Source("odd.mp3").FullPath);
        var future = """[{"Site":"DLsite","Problem":"Future"}]""";
        await Database.RunAsync(db => db.Database.ExecuteSqlAsync($"UPDATE MediaSources SET SiteFailures = {future}"));
        var source = await OnlySourceAsync();
        Assert.Empty(source.SiteFailures!);
        Assert.Equal("站点没有给出结果。", SiteFailure.Describe(source.SiteFailures!));
    }
}
