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
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Progress;
using NineKgTools.Core.Services.Source;
using NineKgTools.Core.Services.Tasks;
using NineKgTools.Core.Services.Tasks.IdentificationTasks;
using NineKgTools.Core.Services.Tasks.MonitorTasks;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>存储断开一阵再恢复：漏掉的都要补上，不能认错，存储没有问题时也不能说成断开。</summary>
public sealed class OutageTests : LibraryFixture, IDisposable
{
    private readonly HungStorage _storage = new() { Limit = TimeSpan.FromSeconds(1), PatientLimit = TimeSpan.FromSeconds(1) };
    private string Nas => Folder + "-nas";
    private Config Config => Root.GetRequiredService<Config>();
    private UnifiedTaskService Tasks => Root.GetRequiredService<UnifiedTaskService>();
    private MonitorService Monitor => Root.GetRequiredService<MonitorService>();
    private TaskMetadataStore Metadata => Root.GetRequiredService<TaskMetadataStore>();
    private ScopedOperation<T> Use<T>() where T : notnull => Root.GetRequiredService<ScopedOperation<T>>();
    private Task StartUpAsync() => Use<FilesService>().RunAsync(s => s.StartProcessConfiguredFolders());
    private T[] Queued<T>() where T : class => Metadata.GetActiveTaskIds().Select(id => Metadata.Find(id)!.Task).OfType<T>().ToArray();
    private string[] QueuedNames() => Queued<SingleSourceIdentificationTask>().Select(t => t.TaskName).Order().ToArray();
    private Task<List<MediaSource>> SourcesAsync() => Use<MediaDbContext>().RunAsync(db => db.MediaSources.AsNoTracking().ToListAsync());

    protected override void ConfigureServices(IServiceCollection services, Config config)
    {
        services.RemoveAll<StorageProbe>();
        services.AddSingleton<StorageProbe>(_storage);
        config.Source.WatchFolders = [Directory.CreateDirectory(Nas).FullName];
        config.Tasks.RetryCount = 1;
        File.WriteAllText(Path.Combine(Nas, "别的作品.mp3"), "test");
    }

    public void Dispose() => _storage.Recover();

    private static async Task UntilAsync(Func<bool> condition)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!condition()) await Task.Delay(50, stop.Token);
    }

    private async Task<string> AddAsync(string name, string file)
    {
        var path = Path.Combine(Nas, name, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "test");
        return Path.Combine(Nas, name);
    }

    private SingleSourceIdentificationTask Identify(string path) =>
        new(Root.GetRequiredService<IServiceScopeFactory>(), path, new IdentificationOptions()) { IsDiscovery = true };

    [Fact]
    public async Task FolderRegisteredDuringTheOutage_IsIdentifiedAsWhatItIs()
    {
        // 读不到磁盘时分类只能记成未知。恢复后不更正的话，会到所有站点上去找，把专辑认成同名的动画。
        var album = await AddAsync("专辑", "01.mp3");
        var asked = new List<TopCategory>();
        Website.RespondAsync = (query, _) =>
        {
            asked.Add(query.Category);
            return Task.FromResult<WorkMetadata?>(null);
        };
        var task = Identify(album);
        await Tasks.SubmitTaskAsync(task);
        _storage.Hang(Nas);
        await Tasks.ExecuteTaskAsync(task.TaskId, null).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(TopCategory.Unknown, Assert.Single(await SourcesAsync()).PossibleTopCategory);
        _storage.Recover();
        await Tasks.ExecuteTaskAsync(task.TaskId, null);
        Assert.Equal([TopCategory.Audio], asked);
        var saved = Assert.Single(await SourcesAsync());
        Assert.Equal((TopCategory.Audio, true, null), (saved.PossibleTopCategory, saved.IsFolder, saved.SiteFailures)); // 列表里也跟着更正
    }

    [Theory]
    [InlineData(true)] // 列到一半断开，马上再看也读不到
    [InlineData(false)] // 存储没有问题，只是里面有个位置读不出来
    public async Task FolderThatCouldNotBeListedCompletely_IsNotTakenForAnEmptyOne(bool disconnected)
    {
        var album = await AddAsync("专辑", "01.mp3");
        var listings = 0;
        _storage.AlterListing = source =>
        {
            listings++;
            source.Content = new SourceContent(0, source.Content!.Files) { IsPartial = true };
            if (disconnected) _storage.Alter = (_, found) => found with { State = PathState.Unknown, Identity = null };
            return source;
        };
        Website.RespondAsync = (query, _) => Task.FromResult<WorkMetadata?>(query.Category == TopCategory.Audio ? AudioWork(query.Name) : null);
        var task = Identify(album);
        await Tasks.SubmitTaskAsync(task);
        await Tasks.ExecuteTaskAsync(task.TaskId, null);
        Assert.Equal((disconnected ? 1 : 0, disconnected ? 1 : 2), (Metadata.GetRetryCount(task.TaskId), listings));
        if (disconnected)
        {
            (_storage.Alter, _storage.AlterListing) = (null, null);
            await Tasks.ExecuteTaskAsync(task.TaskId, null);
        }
        Assert.Equal((1, disconnected ? 4 : 0), (Website.Calls, await Use<MediaDbContext>().RunAsync(db => db.Medias.Select(m => m.Size).SingleAsync())));
    }

    [Theory]
    [InlineData(false)] // 对照：开机时已经接好
    [InlineData(true)] // 开机时晚一点才接上
    public async Task ScanAfterALateStart_IsTheSameAsTheOneAtStartup(bool late)
    {
        // 上次站点连不上的要再试，群晖的缩略图文件夹和只装着子文件夹的不收
        var failed = new MediaSource(await AddAsync("上次连不上站点", "01.mp3")) { SiteFailures = [new SiteFailure("Test", SiteProblem.Unreachable)] };
        var nested = new MediaSource(await AddAsync("分成两碟", Path.Combine("Disc 1", "01.mp3"))) { SiteFailures = [new SiteFailure("Test", SiteProblem.Timeout)] };
        var unmatched = new MediaSource(await AddAsync("没有匹配", "01.mp3"));
        foreach (var source in new[] { failed, nested, unmatched }) await Use<SourceService>().RunAsync(s => s.AddMediaSourceAsync(source));
        await AddAsync("按年份整理", Path.Combine("2024", "某张专辑", "01.mp3"));
        await AddAsync("@eaDir", Path.Combine("别的作品.mp3", "SYNOAUDIO_01APIC_03.jpg"));

        if (late) Directory.Move(Nas, Nas + "-detached");
        await StartUpAsync();
        await Tasks.ExecuteTaskAsync(Assert.Single(Queued<FolderMonitorTask>()).TaskId, null);
        Assert.Equal(late ? 0 : 1, Queued<BatchSourceIdentificationTask>().Length);
        if (late) Directory.Move(Nas + "-detached", Nas);
        await UntilAsync(() => Queued<BatchSourceIdentificationTask>().Length == 1);
        await Tasks.ExecuteParentTaskAsync(Queued<BatchSourceIdentificationTask>()[0].TaskId, null);
        await UntilAsync(() => Monitor.GetStatus(Nas) is { IsRecovering: false } && Queued<SingleSourceIdentificationTask>().Length >= 4);
        await Task.Delay(1000);
        await Monitor.StopAsync(Nas);
        Assert.Equal(["识别: 上次连不上站点", "识别: 分成两碟", "识别: 别的作品.mp3", "识别: 没有匹配"], QueuedNames());
        foreach (var task in Queued<SingleSourceIdentificationTask>()) await Tasks.ExecuteTaskAsync(task.TaskId, null);
        Assert.Equal(3, Website.Calls); // 例行扫描不再查已经知道没有匹配的
    }

    [Theory]
    [InlineData(true)] // 正在等它答复的那一个
    [InlineData(false)] // 排在后面的一个
    public async Task FolderRemovedWhileStartupIsWaiting_IsLeftAlone(bool silent)
    {
        var other = Directory.CreateDirectory(Path.Combine(Folder, "另一个监视文件夹")).FullName;
        await File.WriteAllTextAsync(Path.Combine(other, "作品.mp3"), "test");
        Config.Source.WatchFolders = [Nas, other];
        var removed = silent ? Nas : other;
        _storage.Hang(Nas);
        var starting = StartUpAsync();
        await UntilAsync(() => Queued<FolderMonitorTask>().Length == 1);
        var monitoring = Tasks.ExecuteTaskAsync(Queued<FolderMonitorTask>()[0].TaskId, null);
        await UntilAsync(() => _storage.Waiting > 0);
        await Monitor.StopAsync(removed); // 界面上的移除就是这两步
        Config.Source.WatchFolders.Remove(removed);
        await Task.WhenAll(starting, monitoring).WaitAsync(TimeSpan.FromSeconds(30));
        foreach (var task in Queued<FolderMonitorTask>()) await Tasks.ExecuteTaskAsync(task.TaskId, null);
        Assert.Equal([silent ? other : Nas], Monitor.GetStatuses().Select(s => s.FolderPath));
        Assert.Equal(silent ? 1 : 0, Queued<BatchSourceIdentificationTask>().Length);
        foreach (var status in Monitor.GetStatuses()) await Monitor.StopAsync(status.FolderPath);
    }

    [Fact]
    public async Task EmptyWorkFolder_IsNotReportedAsAnOutage()
    {
        // 内容搬走了，或者下载工具刚建好。以前说成存储断开，留在待识别，每次启动再报一遍。
        var empty = Directory.CreateDirectory(Path.Combine(Nas, "RJ01234567 空的")).FullName;
        var id = await Use<FilesService>().RunAsync(s => s.IdentifyBatchMedia(Nas, startMonitoringAfterCompletion: false));
        await Tasks.ExecuteParentTaskAsync(id, null);
        var task = Queued<SingleSourceIdentificationTask>().Single(t => t.TaskName.Contains("空的"));
        await Tasks.ExecuteTaskAsync(task.TaskId, null);
        Assert.Equal((0, "没有识别：文件夹里是空的。"), (Metadata.GetRetryCount(task.TaskId), Root.GetRequiredService<TaskProgressService>().GetProgress(task.TaskId)!.ErrorMessage));
        Assert.DoesNotContain(await SourcesAsync(), s => s.FullPath == empty);
    }

    [Theory]
    [InlineData(true)] // 用户把它移走了，收件文件夹平时就是空的
    [InlineData(false)] // 整个网络盘卸载了，挂载点是空的
    public async Task LastFileOfAWatchedFolder_IsOnlyGoneWhenTheFolderIsStillTheSame(bool moved)
    {
        var path = Path.Combine(Nas, "别的作品.mp3");
        Assert.True(await Monitor.StartAsync(Nas, "watch", null));
        await Use<FilesService>().RunAsync(s => s.IdentifyDiscoveredAsync(path, null));
        if (moved) File.Move(path, Path.Combine(Folder, "整理好的.mp3"));
        else
        {
            Directory.Move(Nas, Nas + "-detached");
            Directory.CreateDirectory(Nas);
        }
        var task = Assert.Single(Queued<SingleSourceIdentificationTask>());
        await Tasks.ExecuteTaskAsync(task.TaskId, null);
        Assert.Equal(moved ? 0 : 1, Metadata.GetRetryCount(task.TaskId));
        if (!moved) await Tasks.ExecuteTaskAsync(task.TaskId, null);
        Assert.Equal(moved ? 0 : 1, (await SourcesAsync()).Count);
        await Monitor.StopAsync(Nas);
    }

    [Fact]
    public async Task ManyWorksBeingCopiedWhenTheStorageHangs_DoNotOccupyTheThreadPool()
    {
        for (var i = 0; i < 60; i++) await AddAsync($"作品{i:00}", "01.mp3");
        Assert.True(await Monitor.StartAsync(Nas, "watch", null));
        await Monitor.ReconcileAsync(Nas); // 每个都在等写入完成
        await Task.Delay(1000);
        _storage.Hang(Nas);
        await UntilAsync(() => _storage.Waiting > 0);
        await Task.Delay(1000);
        Assert.InRange(_storage.Waiting, 1, 12);
        await Monitor.StopAsync(Nas).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task StuckCallsLeftByAForcedRemount_DoNotHideTheRecoveryForLong()
    {
        var storage = new HungStorage { Limit = TimeSpan.FromMilliseconds(50), RetryAfter = TimeSpan.FromMilliseconds(200), MaxRetryAfter = TimeSpan.FromMilliseconds(400) };
        storage.Hang(Nas);
        try
        {
            for (var i = 0; i < 80; i++) // 断开得足够久，一直加倍的话要等好几秒
            {
                Assert.False((await storage.ReadAsync(Nas, () => 1)).Answered);
                await Task.Delay(50);
            }
            storage.Remount();
            await Task.Delay(500);
            Assert.True((await storage.ReadAsync(Nas, () => 1)).Answered);
        }
        finally { storage.Recover(); }
    }
}
