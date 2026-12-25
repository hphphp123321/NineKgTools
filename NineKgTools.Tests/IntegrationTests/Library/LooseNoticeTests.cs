using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Source;
using NineKgTools.Core.Services.Tasks;
using NineKgTools.Core.Services.Tasks.IdentificationTasks;
using Xunit.Abstractions;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>
/// macOS 的通知不太准，这里在别的系统上照样模拟：绕到监视文件夹外面改名，收到的就只有一半。
/// .NET 把同一个路径的几次改名合并成一条，再把编号相邻的两条配成一次改名，剩下的按现在在不在报成新增或删除。
/// </summary>
public sealed class LooseNoticeTests : RenameFixture
{
    public LooseNoticeTests(ITestOutputHelper output) : base(patience: IsMac ? 5 : 1, settle: 0.4, output: output) => _storage.HasLooseNotices = true;

    private string Outside => Folder + "-outside";

    private async Task StartAsync()
    {
        if (IsMac) await Task.Delay(2000); // 刚建好的，开始监听之后也会补发通知，等它过去
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
    }

    /// <summary>
    /// 改标签的软件把原文件改名留作备份，再把写好的改成原来的名字，备份一直留着。这是监视看着换的，之后核对时发现原来的那个文件还在，也不能当成别的作品用了它的名字，给它改名照样跟过去。
    /// </summary>
    [Fact]
    public async Task FileTaggedByWayOfABackup_IsStillFollowedWhenItIsRenamed()
    {
        await ImportAsync(Write(At("作品.mp3"), "作品"), "作品");
        await StartAsync();
        Write(At("作品.mp3.new"), "改过标签的作品");
        File.Move(At("作品.mp3"), At("作品.mp3.bak"));
        File.Move(At("作品.mp3.new"), At("作品.mp3"));
        await Task.Delay(IsMac ? 9000 : 6000); // 安静三秒之后会核对一遍
        Assert.Equal(["作品.mp3 = 作品"], await RowsAsync());
        File.Move(At("作品.mp3"), At("改过的名字.mp3"));
        await UntilRowsAsync("改过的名字.mp3 = 作品");
        await Monitor.StopAsync(Folder);
    }

    /// <summary>核对时发现原来的文件还在、只是叫别的名字：监视看着换的还认得出来，几次改名合并成一条、只说这个名字又来了一次的也算。一条通知都没有的不算。</summary>
    [Theory]
    [InlineData("作品.mp3", "作品.mp3.bak", true)]
    [InlineData("作品.mp3", null, true)]
    [InlineData(null, "作品.mp3", true)]
    [InlineData(null, "别的.mp3", false)]
    [InlineData(null, null, false)]
    public void ReplacedFile_IsRecognisedIfItWasNoticed(string? gone, string? arrived, bool expected)
    {
        var (place, watch) = (new WatchedFolder(Folder, _storage), new Watch(Folder, default, new(), _storage));
        UnnoticedRenames.Result Find(params string[] replaced) => new(new Dictionary<string, string>(), [], [], replaced, []);
        place.Remember(null, [At("作品.mp3")], []);
        watch.Begin(place, last: null);
        place.Recognise(Find(), watch);
        place.Note(gone == null ? null : At(gone), arrived == null ? null : At(arrived));
        place.Recognise(Find(At("作品.mp3")), watch);
        Assert.Equal(expected, place.Recognises(At("作品.mp3")));
    }

    /// <summary>
    /// 开始监听的时候，系统会把刚建好的再通知一遍。它早就在那里，用户移除了它的记录，不管是在通知之前，还是在等写完的那几秒里，都不能又当成新放进来的加回来。
    /// 这里从监视文件夹外面移进来一份一样的盖住它，也只会收到新增的通知。
    /// </summary>
    /// <param name="isScanned">开始监听之后扫描过一遍，里面的都收下了。平时启动就是这样。</param>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task RemovedSourceThatIsNoticedAgain_IsNotAddedBack(bool isRemovedFirst, bool isScanned)
    {
        if (OperatingSystem.IsWindows()) return; // 盖住之前会先通知原来的不在了
        var path = Write(At("移除的作品.mp3"), "没有识别成");
        var source = await Use<SourceService>().RunAsync(s => s.AddMediaSourceAsync(new MediaSource(path)));
        await StartAsync();
        if (isScanned)
        {
            var (tasks, runner) = (Root.GetRequiredService<TaskMetadataStore>(), Root.GetRequiredService<UnifiedTaskService>());
            await runner.ExecuteParentTaskAsync(await Use<FilesService>().RunAsync(s => s.IdentifyBatchMedia(Folder, new IdentificationOptions(), startMonitoring: false)), null);
            foreach (var id in tasks.GetActiveTaskIds().Where(id => tasks.Find(id)?.Task is SingleSourceIdentificationTask).ToArray()) await runner.ExecuteTaskAsync(id, null);
        }
        if (isRemovedFirst) await Use<SourceService>().RunAsync(s => s.RemoveUnidentifiedAsync(source.Id));
        File.Move(Write(Outside + ".mp3", "没有识别成"), path, overwrite: true);
        await Task.Delay(IsMac ? 1500 : 500); // 通知到了，正在等写完
        if (!isRemovedFirst) await Use<SourceService>().RunAsync(s => s.RemoveUnidentifiedAsync(source.Id));
        await Task.Delay(Settled * 2);
        Assert.DoesNotContain("移除的作品.mp3", QueuedNames());
        File.Delete(path); // 真的删掉、又放进来一个新的，要识别
        await Task.Delay(IsMac ? 1500 : 500);
        Write(path, "新的一版");
        await UntilAsync(() => QueuedNames().Contains("移除的作品.mp3"));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>开始监听的时候已经入库了，还在接着写。写完之后又通知了一遍，不用再识别，只把记下的换成写完之后的。标识变了的是盖上来的另一个，不动它的记录。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ImportedWorkThatIsNoticedAgain_IsNotIdentifiedAgain(bool isSame)
    {
        if (OperatingSystem.IsWindows()) return;
        var path = Write(At("入库的作品.mp3"), "写了一半");
        await ImportAsync(path, "作品");
        await StartAsync();
        var identity = FileIdentity.Read(path);
        if (isSame) _storage.Alter = (place, found) => place == path ? found with { Identity = identity } : found;
        File.Move(Write(Outside + ".mp3", "写了一半，又接着写完了"), path, overwrite: true);
        Task<string?> ReadAsync() => Use<MediaDbContext>().RunAsync(db => db.MediaSources.Where(s => s.FullPath == path).Select(s => s.FileKey).SingleAsync());
        if (isSame) await UntilAsync(async () => SeenFile.HasSameContent(await ReadAsync(), path));
        else await Task.Delay(Settled * 2);
        Assert.Equal(isSame, SeenFile.HasSameContent(await ReadAsync(), path));
        Assert.DoesNotContain("入库的作品.mp3", QueuedNames());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 断开的时候把旧版改名留着，刚恢复监听的那一下又放进来分成两碟的新版，还是原来的名字。只收到了新增的通知，不是有架子改成了这个名字，新版要识别。
    /// </summary>
    [Fact]
    public async Task NewVersionPutInWhileSubscribingAgain_IsIdentified()
    {
        await ImportAsync(Path.GetDirectoryName(Write(At("专辑", "01.mp3"), "旧版"))!, "专辑");
        Write(At("说明.txt"), "x");
        await StartAsync();
        _storage.Hang(Folder);
        await UntilAsync(() => Monitor.GetStatus(Folder)!.IsRecovering);
        MoveFolder(At("专辑"), At("专辑 旧版"));
        var isPutIn = false;
        _storage.AlterEntries = (_, entries) =>
        {
            if (!isPutIn) // 已经开始监听，还没有列出来
            {
                isPutIn = true;
                Write(At("专辑", "Disc 1", "01.mp3"), "新版");
                Thread.Sleep(IsMac ? 2500 : 500);
            }
            return entries;
        };
        _storage.Recover();
        await UntilRowsAsync("专辑 旧版 = 专辑");
        await UntilAsync(() => QueuedNames().Contains("专辑"));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>安静下来之后专辑、里面单独登记的歌和候选都要各归各的，不用等下次扫描。再核对一次也不变，都打得开。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SwapThatIsOnlyHalfNoticed_IsFollowedOnceItIsQuiet(bool isQuick)
    {
        PretendTheyAreOld();
        foreach (var name in new[] { "E", "F" })
        {
            foreach (var number in new[] { 1, 2, 3 }) Write(At(name, $"0{number}.mp3"), new string(name[0], 1000 - 100 * number));
            await ImportAsync(At(name), $"专辑 {name}");
            await ImportAsync(At(name, "02.mp3"), $"{name} 里的单曲");
            await StageAsync(At(name, "03.mp3"), $"{name} 里的候选");
        }
        string[] rows = [.. from name in new[] { "E", "F" } from row in new[] { $"{name} = 专辑 {name}", $"{name}/02.mp3 = {name} 里的单曲", $"{name}/03.mp3 = {name} 里的候选" } select row];
        await StartAsync();

        async Task SwapAsync()
        {
            foreach (var (from, to) in new[] { (At("E"), Outside), (At("F"), At("E")), (Outside, At("F")) })
            {
                MoveFolder(from, to);
                if (!isQuick) await Task.Delay(1500);
            }
        }
        await SwapAsync();
        await UntilRowsAsync([.. rows.Select(row => row[0] == 'E' ? $"F{row[1..]}" : $"E{row[1..]}")]);
        await SwapAsync();
        await UntilRowsAsync(rows);
        await Monitor.AlignAsync(Folder, again: true, default);
        Assert.Equal(rows.Order(), await RowsAsync());
        for (var id = 1; id <= rows.Length; id++) Assert.Null(await FindOccupantAsync(id));
        Assert.Equal((At("E", "02.mp3"), null), await CheckEntryAsync(2));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>两个名字都还在，系统就只说新增了两个，没有哪个不在了。从外面盖过来，别的系统上收到的也是这样。</summary>
    [Fact]
    public async Task SwapReportedAsTwoArrivals_IsFollowed()
    {
        if (OperatingSystem.IsWindows()) return; // 盖过去时会说原来的不在了
        PretendTheyAreOld();
        foreach (var name in new[] { "E", "F" }) await ImportAsync(Write(At(name + ".mp3"), new string(name[0], 1000 + name[0])), "作品 " + name);
        await StartAsync();
        Directory.CreateDirectory(Outside);
        foreach (var name in new[] { "E", "F" })
        {
            using var link = Process.Start("ln", [At(name + ".mp3"), Path.Combine(Outside, name)]);
            await link.WaitForExitAsync();
            Assert.Equal(0, link.ExitCode);
        }
        File.Move(Path.Combine(Outside, "E"), At("F.mp3"), overwrite: true);
        File.Move(Path.Combine(Outside, "F"), At("E.mp3"), overwrite: true);
        await UntilRowsAsync("E.mp3 = 作品 F", "F.mp3 = 作品 E");
        await Monitor.StopAsync(Folder);
    }

    /// <summary>别的名字一直在变（正在下载、一批一批地改名），等不到安静的时候。新的名字先被当成新放进来的提交，就会登记成另一条，记录再也跟不过来了。</summary>
    [Fact]
    public async Task RenameReportedInHalvesWhileOtherNamesKeepChanging_IsFollowed()
    {
        PretendTheyAreOld();
        await ImportAsync(Write(At("作品", "01.mp3"), "作品里的")[..^"/01.mp3".Length], "作品");
        await StartAsync();
        using var done = new CancellationTokenSource();
        var changing = Task.Run(async () =>
        {
            for (var i = 0; !done.IsCancellationRequested; i++)
            {
                File.Delete(Write(At($"下载 {i}.part"), "x"));
                await Task.Delay(500);
            }
        });
        try
        {
            MoveFolder(At("作品"), Outside);
            MoveFolder(Outside, At("作品 新名字"));
            await UntilAsync(() => QueuedNames().Contains("作品 新名字"));
            Assert.Equal(["作品 新名字 = 作品"], await RowsAsync()); // 提交的时候记录已经跟过来了
            await Task.Delay(Settled);
            Assert.Equal(["作品 新名字 = 作品"], await RowsAsync());
        }
        finally
        {
            await done.CancelAsync();
            await changing;
        }
        await Monitor.StopAsync(Folder);
    }

    /// <summary>下载用的临时文件没有登记过，来来去去和记录没有关系，不能每次都把整个库读一遍。</summary>
    [Fact]
    public async Task NamesThatWereNeverRegistered_DoNotMeanLookingAtTheWholeLibrary()
    {
        for (var i = 0; i < 5; i++) await ImportAsync(Write(At("书架", $"{i}.mp3"), "歌 " + i), "歌 " + i);
        await StartAsync();
        await Task.Delay(IsMac ? 9000 : 4000); // 书架是刚建好的，补发的通知也会让它核对一次
        var reads = 0;
        _storage.Failing = path =>
        {
            if (path.StartsWith(At("书架") + Path.DirectorySeparatorChar)) Interlocked.Increment(ref reads);
            return null;
        };
        File.Delete(Write(At("下载.part"), "x"));
        await Task.Delay(6000);
        Assert.Equal(0, reads);
        await Monitor.StopAsync(Folder);
    }

    /// <summary>开始监听之前刚建好的也会补发一条通知。那时已经在里面的架子不是刚放进来的，之后放进来的两碟专辑才是，只识别一次。</summary>
    [Fact]
    public async Task NoticeForWhatWasAlreadyThere_DoesNotMakeAShelfLookNew()
    {
        var isFirst = true;
        _storage.AlterEntries = (_, entries) =>
        {
            if (!isFirst) return entries;
            isFirst = false;
            Write(At("按年份整理", "2024", "某张专辑", "01.mp3"), "已经订阅了，还没有列"); // 列出来有它，通知也有一条
            Thread.Sleep(300);
            return Directory.GetFileSystemEntries(Folder);
        };
        await StartAsync();
        Write(Path.Combine(Outside, "Disc 1", "01.mp3"), "第一碟");
        Write(Path.Combine(Outside, "Disc 2", "01.mp3"), "第二碟");
        Directory.Move(Outside, At("两碟专辑"));
        await UntilAsync(() => QueuedNames().Contains("两碟专辑"));
        await Task.Delay(Settled);
        Assert.Equal(["两碟专辑"], QueuedNames());
        await Monitor.StopAsync(Folder);
    }
}
