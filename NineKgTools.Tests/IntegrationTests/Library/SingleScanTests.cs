using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Tasks;
using Xunit.Abstractions;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>只扫描一次，没有在监视，或者放在监视文件夹更里面。识别期间改了名的，系统不会通知，由识别它的这个任务自己管到底。</summary>
public sealed class SingleScanTests(ITestOutputHelper output) : RenameFixture(patience: 5, settle: 0.4, check: 1, output)
{
    /// <summary>
    /// 正在问站点的时候改了名，没有谁会来识别新的名字，结果不能丢掉、还说成功了：按新的名字再识别一次，只留一条，也不会因此开始监视。
    /// </summary>
    /// <param name="to">改成什么。区分大小写的系统上，只改大小写和别的改名一样。</param>
    /// <param name="answer">站点怎样答复：matched 匹配上了，unmatched 没有匹配上，timeout 没有答复。</param>
    /// <param name="isKnown">以前识别过，没有匹配上，已经登记了。</param>
    /// <param name="shelf">扫描的是监视文件夹里的这个架子。外面这一层正在监视，里面的改名不会有通知。</param>
    [Theory]
    [InlineData("a.mp3", "matched")]
    [InlineData("a.mp3", "unmatched")]
    [InlineData("a.mp3", "timeout")]
    [InlineData("a.mp3", "matched", true)]
    [InlineData("B.mp3", "matched")]
    [InlineData("B.mp3", "timeout")]
    [InlineData("B.mp3", "matched", true)]
    [InlineData("B", "matched", false, "书架")]
    public async Task SourceRenamedWhileASingleScanAsksTheSite_IsIdentifiedByItsNewName(string to, string answer, bool isKnown = false, string shelf = "")
    {
        Root.GetRequiredService<Config>().Tasks.RetryCount = 0;
        var runner = Root.GetRequiredService<UnifiedTaskService>();
        var (from, song) = shelf.Length > 0 ? ("A", "01.mp3") : ("A.mp3", ""); // 架子上放的是一张专辑，直接放着歌的就不是架子了
        Write(At(shelf, from, song).TrimEnd(Path.DirectorySeparatorChar), "作品");
        if (isKnown) await runner.ExecuteTaskAsync(await ScanOnceAsync(), null);
        if (shelf.Length > 0) Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        var (asked, site) = (new ConcurrentQueue<string>(), HoldSite(query => answer switch
        {
            "matched" => AudioWork("作品", "1"),
            "timeout" => throw new TimeoutException(),
            _ => null
        }));
        var respond = Website.RespondAsync!;
        Website.RespondAsync = (query, ct) =>
        {
            asked.Enqueue(query.FileName);
            return respond(query, ct);
        };
        var task = await ScanOnceAsync(folder: At(shelf));
        var identifying = runner.ExecuteTaskAsync(task, null);
        await site.UntilAskedAsync();
        MoveFolder(At(shelf, from), At(shelf, to));
        site.Answer();
        await identifying;
        var row = (shelf.Length > 0 ? shelf + "/" : "") + to;
        Assert.Equal([row + (answer == "matched" ? " = 作品" : " = ")], await RowsAsync());
        Assert.Equal([from, to], asked);
        var ended = runner.GetExecutionHistory().Single(item => item.TaskId == task);
        Assert.Equal((answer == "matched", At(shelf, to)), (ended.Success, ended.SourcePath));
        var source = await Use<MediaDbContext>().RunAsync(db => db.MediaSources.AsNoTracking().SingleAsync());
        Assert.Equal((1, answer == "timeout" ? SiteProblem.Timeout : null), (source.Id, source.SiteFailures?.Single().Problem));
        Assert.True(SeenFile.HasSameContent(source.FileKey, source.FullPath));
        if (shelf.Length == 0) Assert.Null(Monitor.GetStatus(Folder));
        else await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 同上，改走之后又从外面放进来一个只有大小写不一样的。不区分大小写的系统上，按原来的写法找到的是它，可它不是正在识别的那一个：接着识别改了名的，放进来的等下次扫描。
    /// </summary>
    /// <param name="hasIdentity">存储不提供标识的，找不到改成了什么名字，要说没有登记，不能认到放进来的那一个上。</param>
    /// <param name="isKnown">以前识别过，没有匹配上，已经登记了。记录要跟到新的名字上，不能多出一条。</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    public async Task AnotherOneThatTakesTheOldName_IsNotIdentifiedInstead(bool isMatched, bool hasIdentity = true, bool isKnown = false)
    {
        if (!hasIdentity) Mount("none");
        Root.GetRequiredService<Config>().Tasks.RetryCount = 0;
        var runner = Root.GetRequiredService<UnifiedTaskService>();
        Write(At("A.mp3"), "作品");
        if (isKnown) await runner.ExecuteTaskAsync(await ScanOnceAsync(), null);
        Write(Folder + "-new.mp3", "另一部作品，长一些");
        var (asked, site) = (new ConcurrentQueue<string>(), HoldSite(_ => isMatched ? AudioWork("作品", "1") : throw new TimeoutException()));
        var respond = Website.RespondAsync!;
        Website.RespondAsync = (query, ct) =>
        {
            asked.Enqueue(query.FileName);
            return respond(query, ct);
        };
        var task = await ScanOnceAsync();
        var original = FileIdentity.Read(At("A.mp3"));
        var identifying = runner.ExecuteTaskAsync(task, null);
        await site.UntilAskedAsync();
        MoveFolder(At("A.mp3"), At("B.mp3"));
        MoveFolder(Folder + "-new.mp3", At("a.mp3"));
        site.Answer();
        await identifying;
        var ended = runner.GetExecutionHistory().Single(item => item.TaskId == task);
        Assert.Equal((isMatched && hasIdentity, At(hasIdentity ? "B.mp3" : "A.mp3")), (ended.Success, ended.SourcePath));
        if (hasIdentity)
        {
            Assert.Equal(["A.mp3", "B.mp3"], asked);
            var source = await Use<MediaDbContext>().RunAsync(db => db.MediaSources.AsNoTracking().SingleAsync());
            Assert.Equal((1, At("B.mp3"), original, isMatched ? null : SiteProblem.Timeout), (source.Id, source.FullPath, SeenFile.ReadIdentity(source.FileKey), source.SiteFailures?.Single().Problem));
            Assert.True(SeenFile.HasSameContent(source.FileKey, source.FullPath));
        }
        else
        {
            Assert.Empty(await RowsAsync());
            Assert.Contains("没有登记。还在这个文件夹里的话，请再扫描一次", ended.Message);
        }
        Assert.Null(Monitor.GetStatus(Folder));
        await ScanOnceAsync(At("a.mp3"));
        await ExecuteQueuedAsync();
        Assert.Equal(["B.mp3", "a.mp3"], (await RowsAsync()).Select(row => row.Split(" = ")[0]).Order(StringComparer.Ordinal));
    }

    /// <summary>同上，改名之后用户又扫描了一遍，新的名字已经有任务了，由它识别，不多问一遍站点。</summary>
    [Theory]
    [InlineData("a.mp3")]
    [InlineData("B.mp3")]
    public async Task RenamedSourceThatAnotherScanFound_IsIdentifiedOnce(string to)
    {
        var runner = Root.GetRequiredService<UnifiedTaskService>();
        Write(At("A.mp3"), "作品");
        var site = HoldSite(_ => AudioWork("作品", "1"));
        var first = await ScanOnceAsync();
        var identifying = runner.ExecuteTaskAsync(first, null);
        await site.UntilAskedAsync();
        MoveFolder(At("A.mp3"), At(to));
        var second = await ScanOnceAsync();
        site.Answer();
        await identifying;
        Assert.Empty(await RowsAsync());
        var ended = runner.GetExecutionHistory().Single(item => item.TaskId == first);
        Assert.True(ended.Success);
        Assert.Contains($"改名为“{to}”，由另一个任务识别", ended.Message);
        await runner.ExecuteTaskAsync(second, null);
        Assert.Equal([$"{to} = 作品"], await RowsAsync());
        Assert.Equal(2, Website.Calls);
    }

    /// <summary>
    /// 问完的时候没有了，去找新名字的时候又有了：改标签的软件把原文件改名留作备份，再把写好的放回来，也可能是用户撤销了改名。再识别一次，不能当成有别的任务在管，结果丢了还说成功。
    /// </summary>
    /// <param name="isReplaced">放回来的是新写好的那一个。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SourceThatIsBackWhileItsNewNameIsLookedFor_IsIdentifiedAgain(bool isReplaced)
    {
        var runner = Root.GetRequiredService<UnifiedTaskService>();
        Write(At("A.mp3"), "作品");
        if (isReplaced) Write(Folder + "-new.mp3", "作品，改过标签");
        var site = HoldSite(_ => AudioWork("作品", "1"));
        var task = await ScanOnceAsync();
        var identifying = runner.ExecuteTaskAsync(task, null);
        await site.UntilAskedAsync();
        MoveFolder(At("A.mp3"), Folder + "-backup.mp3");
        var (isLooked, isBack) = (false, 0);
        _storage.Failing = path =>
        {
            if (path == At("A.mp3")) isLooked = true;
            else if (path == Folder && isLooked && Interlocked.Exchange(ref isBack, 1) == 0) MoveFolder(isReplaced ? Folder + "-new.mp3" : Folder + "-backup.mp3", At("A.mp3"));
            return null;
        };
        site.Answer();
        await identifying;
        Assert.Equal(1, isBack);
        Assert.Equal(["A.mp3 = 作品"], await RowsAsync());
        Assert.True(runner.GetExecutionHistory().Single(item => item.TaskId == task).Success);
        var source = await Use<MediaDbContext>().RunAsync(db => db.MediaSources.AsNoTracking().SingleAsync());
        Assert.True(SeenFile.HasSameContent(source.FileKey, source.FullPath));
    }

    /// <summary>改名的是上面的架子，不管外面这一层有没有在监视。原来的位置已经没有了，不能登记在那里还说成功。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShelfRenamedWhileASingleScanAsksTheSite_IsReportedAsNotRegistered(bool isWatched)
    {
        var runner = Root.GetRequiredService<UnifiedTaskService>();
        Write(At("书架", "A", "01.mp3"), "作品");
        Write(At("别的.txt"), "x");
        if (isWatched) Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        var site = HoldSite(_ => AudioWork("作品", "1"));
        var task = await ScanOnceAsync(folder: At("书架"));
        var identifying = runner.ExecuteTaskAsync(task, null);
        await site.UntilAskedAsync();
        MoveFolder(At("书架"), At("新书架"));
        if (isWatched) await Task.Delay(Settled);
        site.Answer();
        await identifying;
        Assert.Empty(await RowsAsync());
        var ended = runner.GetExecutionHistory().Single(item => item.TaskId == task);
        Assert.False(ended.Success);
        Assert.Contains("没有登记", ended.Message);
        await runner.ExecuteTaskAsync(await ScanOnceAsync(folder: At("新书架")), null);
        Assert.Equal(["新书架/A = 作品"], await RowsAsync());
        if (isWatched) await Monitor.StopAsync(Folder);
    }

    /// <summary>同上，看不出改成了什么名字：存储不提供标识，或者移到了别处。要说没有登记，不能说成功了。还在里面的，再扫描一次就有了。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RenamedSourceThatCannotBeFound_IsReportedAsNotRegistered(bool isMovedAway)
    {
        if (!isMovedAway) Mount("none");
        var runner = Root.GetRequiredService<UnifiedTaskService>();
        Write(At("A.mp3"), "作品");
        Write(At("说明", "说明.txt"), "这里还有别的");
        var site = HoldSite(_ => AudioWork("作品", "1"));
        var task = await ScanOnceAsync(At("A.mp3"));
        var identifying = runner.ExecuteTaskAsync(task, null);
        await site.UntilAskedAsync();
        MoveFolder(At("A.mp3"), isMovedAway ? Folder + "-elsewhere.mp3" : At("B.mp3"));
        site.Answer();
        await identifying;
        Assert.Empty(await RowsAsync());
        var ended = runner.GetExecutionHistory().Single(item => item.TaskId == task);
        Assert.False(ended.Success);
        Assert.Contains("没有登记。还在这个文件夹里的话，请再扫描一次", ended.Message);
        if (isMovedAway) return;
        await runner.ExecuteTaskAsync(await ScanOnceAsync(At("B.mp3")), null);
        Assert.Equal(["B.mp3 = 作品"], await RowsAsync());
    }
}
