using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Source;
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
    /// <param name="hasIdentity">存储不提供标识的，看哪一个的大小和修改时间都一样。</param>
    [Theory]
    [InlineData("a.mp3", "matched")]
    [InlineData("a.mp3", "unmatched")]
    [InlineData("a.mp3", "timeout")]
    [InlineData("a.mp3", "matched", true)]
    [InlineData("B.mp3", "matched")]
    [InlineData("B.mp3", "timeout")]
    [InlineData("B.mp3", "matched", true)]
    [InlineData("B", "matched", false, "书架")]
    [InlineData("a.mp3", "matched", false, "", false)]
    [InlineData("a.mp3", "matched", true, "", false)]
    [InlineData("B.mp3", "timeout", false, "", false)]
    [InlineData("B", "matched", false, "书架", false)]
    public async Task SourceRenamedWhileASingleScanAsksTheSite_IsIdentifiedByItsNewName(string to, string answer, bool isKnown = false, string shelf = "", bool hasIdentity = true)
    {
        if (!hasIdentity) Mount("none");
        Root.GetRequiredService<Config>().Tasks.RetryCount = 0;
        var runner = Root.GetRequiredService<UnifiedTaskService>();
        var (from, song) = shelf.Length > 0 ? ("A", "01.mp3") : ("A.mp3", ""); // 架子上放的是一张专辑，直接放着歌的就不是架子了
        Write(At(shelf, from, song).TrimEnd(Path.DirectorySeparatorChar), "作品");
        if (isKnown && !hasIdentity && !Path.Exists(At(to))) return; // 区分大小写的，没有标识，登记过的跟不过去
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
    /// 同上，是用户自己点的识别，不是扫描。照用户选的接着按新的名字识别，只留一条，不能在一个已经没有了的位置上登记。正在监视的文件夹里也一样，监视收到新的名字之后看得出已经登记过了。
    /// </summary>
    /// <param name="isQueued">站点答复之前，监视已经把新的名字排进了队列。用户选的只有这一个任务知道，不能让给那一个。</param>
    [Theory]
    [InlineData(false, "matched")]
    [InlineData(false, "unmatched")]
    [InlineData(true, "matched")]
    [InlineData(true, "unmatched")]
    [InlineData(true, "timeout")]
    [InlineData(true, "matched", true)]
    [InlineData(true, "unmatched", true)]
    public async Task SourceRenamedWhileTheUserIsIdentifyingIt_IsRegisteredByItsNewName(bool isWatched, string answer, bool isQueued = false)
    {
        Root.GetRequiredService<Config>().Tasks.RetryCount = 0;
        Write(At("A.mp3"), "作品");
        if (isWatched)
        {
            Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
            await Monitor.AlignAsync(Folder, again: false, default);
        }
        var site = HoldSite(_ => answer switch
        {
            "matched" => AudioWork("作品", "1"),
            "timeout" => throw new TimeoutException(),
            _ => null
        });
        var (runner, task) = (Root.GetRequiredService<UnifiedTaskService>(), await Use<FilesService>().RunAsync(s => s.IdentifySingleMedia(At("A.mp3"))));
        var identifying = runner.ExecuteTaskAsync(task, null);
        await site.UntilAskedAsync();
        MoveFolder(At("A.mp3"), At("B.mp3"));
        if (isQueued) await UntilAsync(() => QueuedNames().Contains("B.mp3"));
        site.Answer();
        await identifying;
        Assert.Equal((answer == "matched", At("B.mp3")), (runner.GetExecutionHistory().Single(item => item.TaskId == task) is var ended && ended.Success, ended.SourcePath));
        if (isWatched)
        {
            await Task.Delay(Settled);
            await ExecuteQueuedAsync();
        }
        Assert.Equal([answer == "matched" ? "B.mp3 = 作品" : "B.mp3 = "], await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 同上，改名的通知来得晚，按新的名字又问了一遍站点，还没有答复的时候才到。核对改名要等这个任务让出新的名字，这时还没有结论，不能当成要等别的记录跟过来，就把用户的结果丢了。
    /// </summary>
    /// <param name="isLate">问完了、正要保存的时候才到。</param>
    [Theory]
    [InlineData("matched", false)]
    [InlineData("unmatched", false)]
    [InlineData("matched", true)]
    [InlineData("unmatched", true)]
    public async Task NoticeThatArrivesWhileTheNewNameIsIdentified_DoesNotLoseTheResult(string answer, bool isLate)
    {
        Root.GetRequiredService<Config>().Tasks.RetryCount = 0;
        Write(At("A.mp3"), "作品");
        _storage.IsSilent = true;
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        var (runner, asked) = (Root.GetRequiredService<UnifiedTaskService>(), 0);
        Website.RespondAsync = async (_, _) =>
        {
            if (++asked == 1) MoveFolder(At("A.mp3"), At("B.mp3"));
            else if (asked == 2 && isLate) _beforeWriting = NoticeAsync;
            else if (asked == 2) await NoticeAsync();
            return answer == "matched" ? AudioWork("作品", "1") : null;
        };
        var task = await Use<FilesService>().RunAsync(s => s.IdentifySingleMedia(At("A.mp3")));
        await runner.ExecuteTaskAsync(task, null);
        var ended = runner.GetExecutionHistory().Single(item => item.TaskId == task);
        Assert.True(ended.Success == (answer == "matched"), ended.Message);
        Assert.Equal(At("B.mp3"), ended.SourcePath);
        Assert.Equal([answer == "matched" ? "B.mp3 = 作品" : "B.mp3 = "], await RowsAsync());
        await Monitor.StopAsync(Folder);

        async Task NoticeAsync()
        {
            _storage.Silent!.Rename("A.mp3", "B.mp3");
            await UntilAsync(async () => (await FindBeingRenamedAsync()).Contains(At("B.mp3")));
        }
    }

    /// <summary>
    /// 问完之后看过磁盘，它还在，正要写进库里的那一下才改了名。收到通知的时候库里还没有它，没有可以跟过去的。写进去之后要自己跟到新的名字上，不能留在原处、又按新的名字登记一条。
    /// </summary>
    /// <param name="answer">imported 是名字对得上、开了自动入库的。checked 同上，写之前还要从头核对一遍，这时改的名，没有入库，留成了候选。preview 是在对话框里识别的，没有匹配上，问站点的时候改的名。</param>
    /// <param name="to">改成了什么。只改了大小写的，按原来的写法也找得到。</param>
    /// <param name="isWatched">在监视的，写进去的时候新的名字已经排着队等识别了。没有监视的，之后又扫描一次。</param>
    /// <param name="identities">none 是存储不提供标识。</param>
    [Theory]
    [InlineData("matched", "B.mp3", true, "none")]
    [InlineData("matched", "B.mp3", false, "none")]
    [InlineData("matched", "B.mp3", true)]
    [InlineData("unmatched", "B.mp3", true)]
    [InlineData("imported", "B.mp3", true)]
    [InlineData("checked", "B.mp3", true)]
    [InlineData("preview", "B.mp3", true)]
    [InlineData("matched", "B.mp3", false)]
    [InlineData("unmatched", "B.mp3", false)]
    [InlineData("imported", "B.mp3", false)]
    [InlineData("checked", "B.mp3", false)]
    [InlineData("preview", "B.mp3", false)]
    [InlineData("matched", "a.mp3", true)]
    [InlineData("matched", "a.mp3", false)]
    public async Task WorkRenamedWhileItIsBeingWritten_IsRegisteredOnce(string answer, string to, bool isWatched, string identities = "")
    {
        if (identities.Length > 0) Mount(identities);
        Root.GetRequiredService<Config>().Tasks.RetryCount = 0;
        Write(At("A.mp3"), "作品");
        if (isWatched)
        {
            Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
            await Monitor.AlignAsync(Folder, again: false, default);
        }
        var checking = answer == "checked" ? _storage.PauseWhen("CheckFileAsync", At("A.mp3")) : null;
        Website.RespondAsync = async (_, _) =>
        {
            if (answer == "preview" && File.Exists(At("A.mp3"))) await RenameAsync();
            else if (checking == null) _beforeWriting ??= RenameAsync;
            return answer is "unmatched" or "preview" ? null : AudioWork("A", "1");
        };
        var (runner, options) = (Root.GetRequiredService<UnifiedTaskService>(), new IdentificationOptions { AutoAddToDatabase = answer is "imported" or "checked" });
        var task = answer == "preview" ? null : await Use<FilesService>().RunAsync(s => s.IdentifySingleMedia(At("A.mp3"), options));
        var identifying = task == null ? Use<FilesService>().RunAsync(s => s.IdentifyForPreviewAsync(At("A.mp3"), options)) : (Task)runner.ExecuteTaskAsync(task, null);
        if (checking != null)
        {
            await checking.Reached;
            await RenameAsync();
            checking.Continue();
        }
        await identifying;
        string[] expected = [answer is "unmatched" or "preview" ? to + " = " : to + " = A"];
        Assert.Equal(expected, await RowsAsync());
        Assert.Equal(answer == "imported", await Use<MediaDbContext>().RunAsync(db => db.Medias.AnyAsync()));
        if (task != null) Assert.Equal((answer is "matched" or "imported", At(to)), (runner.GetExecutionHistory().Single(item => item.TaskId == task) is var ended && ended.Success, ended.SourcePath));
        if (isWatched) await ExecuteQueuedAsync();
        else await ScanAllAsync();
        Assert.Equal(expected, await RowsAsync());
        await Monitor.StopAsync(Folder);

        async Task RenameAsync()
        {
            MoveFolder(At("A.mp3"), At(to));
            if (isWatched) await UntilAsync(() => QueuedNames().Contains(to));
        }
    }

    /// <summary>同上，记录正要跟过去的时候又改了一次名，跟到最后的名字上。</summary>
    [Fact]
    public async Task WorkRenamedAgainWhileItsRecordFollows_IsRegisteredOnce()
    {
        Write(At("A.mp3"), "作品");
        Website.RespondAsync = (_, _) =>
        {
            _beforeWriting = () =>
            {
                MoveFolder(At("A.mp3"), At("B.mp3"));
                return Task.CompletedTask;
            };
            return Task.FromResult<WorkMetadata?>(AudioWork("作品", "1"));
        };
        var following = _storage.PauseWhen("MoveAsync", At("B.mp3"));
        var identifying = Root.GetRequiredService<UnifiedTaskService>().ExecuteTaskAsync(await Use<FilesService>().RunAsync(s => s.IdentifySingleMedia(At("A.mp3"))), null);
        await following.Reached;
        MoveFolder(At("B.mp3"), At("C.mp3"));
        following.Continue();
        await identifying;
        Assert.Equal(["C.mp3 = 作品"], await RowsAsync());
    }

    /// <summary>
    /// 同上，用户改名之后又在新的名字上自己填好了资料，或者把它从待识别里移除了。先点的那一次按新的名字接着识别时，不能盖掉填好的，也不能又加回来。
    /// </summary>
    [Theory]
    [InlineData("filled in", false)]
    [InlineData("filled in", true)]
    [InlineData("removed", false)]
    public async Task WhatTheUserDidUnderTheNewNameMeanwhile_IsKept(string what, bool isWatched)
    {
        Root.GetRequiredService<Config>().Tasks.RetryCount = 0;
        Write(At("A.mp3"), "作品");
        var runner = Root.GetRequiredService<UnifiedTaskService>();
        if (what == "removed") await runner.ExecuteTaskAsync(await ScanOnceAsync(), null); // 没有匹配上，登记了
        if (isWatched)
        {
            Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
            await Monitor.AlignAsync(Folder, again: false, default);
        }
        var site = HoldSite(_ => AudioWork("站点上的", "1"));
        var identifying = runner.ExecuteTaskAsync(await Use<FilesService>().RunAsync(s => s.IdentifySingleMedia(At("A.mp3"))), null);
        await site.UntilAskedAsync();
        MoveFolder(At("A.mp3"), At("B.mp3"));
        if (isWatched) await Task.Delay(Settled);
        if (what == "filled in") await StageAsync(At("B.mp3"), "用户自己填的");
        else
        {
            await Monitor.AlignAsync(Folder, again: true, default); // 记录跟过来了
            Assert.Equal(["B.mp3 = "], await RowsAsync());
            await Use<SourceService>().RunAsync(async s =>
            {
                await s.RemoveUnidentifiedAsync(1);
                return true;
            });
        }
        site.Answer();
        await identifying;
        Assert.Equal(what == "removed" ? [] : ["B.mp3 = 用户自己填的"], await RowsAsync());
        Assert.False(runner.GetExecutionHistory().First().Success);
        await Monitor.StopAsync(Folder);
    }

    /// <summary>同上，登记过的，存储不提供标识，没有在监视的时候记录跟不过去。结果记在原来那一条上，不另外登记，也不能丢掉。</summary>
    [Theory]
    [InlineData("matched")]
    [InlineData("unmatched")]
    public async Task ResultForASourceThatCannotFollow_StaysOnItsRecord(string answer)
    {
        Mount("none");
        Root.GetRequiredService<Config>().Tasks.RetryCount = 0;
        Write(At("A.mp3"), "作品");
        if (File.Exists(At("a.mp3"))) return; // 只有大小写不一样的跟得过去，这里测的是别的名字
        var runner = Root.GetRequiredService<UnifiedTaskService>();
        await runner.ExecuteTaskAsync(await ScanOnceAsync(), null);
        var site = HoldSite(_ => answer == "matched" ? AudioWork("站点上的", "1") : null);
        var identifying = runner.ExecuteTaskAsync(await Use<FilesService>().RunAsync(s => s.IdentifySingleMedia(At("A.mp3"))), null);
        await site.UntilAskedAsync();
        MoveFolder(At("A.mp3"), At("B.mp3"));
        site.Answer();
        await identifying;
        Assert.Equal([answer == "matched" ? "A.mp3 = 站点上的" : "A.mp3 = "], await RowsAsync());
    }

    /// <summary>
    /// 同上，改走之后又从外面放进来一个只有大小写不一样的。不区分大小写的系统上，按原来的写法找到的是它，可它不是正在识别的那一个：接着识别改了名的，放进来的等下次扫描。
    /// </summary>
    /// <param name="hasIdentity">存储不提供标识的，看内容。</param>
    /// <param name="isKnown">以前识别过，没有匹配上，已经登记了。记录要跟到新的名字上，不能多出一条。</param>
    /// <param name="looksAlike">放进来的一样大，修改时间也一样，它的标识正好又读不到。能证明的还是改了名的那一个。存储不提供标识的，两个都像，要说没有登记，不能随便认一个。</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, false, true)]
    [InlineData(false, true, false, true)]
    [InlineData(true, false, false, true)]
    [InlineData(false, false, false, true)]
    [InlineData(true, true, true, true)]
    [InlineData(false, true, true, true)]
    public async Task AnotherOneThatTakesTheOldName_IsNotIdentifiedInstead(bool isMatched, bool hasIdentity = true, bool isKnown = false, bool looksAlike = false)
    {
        if (!hasIdentity) Mount("none");
        var isFound = hasIdentity || !looksAlike;
        Root.GetRequiredService<Config>().Tasks.RetryCount = 0;
        var runner = Root.GetRequiredService<UnifiedTaskService>();
        Write(At("A.mp3"), "作品");
        if (isKnown) await runner.ExecuteTaskAsync(await ScanOnceAsync(), null);
        Write(Folder + "-new.mp3", looksAlike ? "别的" : "另一部作品，长一些");
        File.SetLastWriteTimeUtc(Folder + "-new.mp3", File.GetLastWriteTimeUtc(At("A.mp3")).AddDays(looksAlike ? 0 : 1));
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
        if (looksAlike) _storage.Alter = (place, found) => !hasIdentity || string.Equals(place, At("a.mp3"), StringComparison.OrdinalIgnoreCase) ? found with { Identity = null } : found;
        site.Answer();
        await identifying;
        var ended = runner.GetExecutionHistory().Single(item => item.TaskId == task);
        Assert.Equal((isMatched && isFound, At(isFound ? "B.mp3" : "A.mp3")), (ended.Success, ended.SourcePath));
        if (hasIdentity) _storage.Alter = null;
        if (isFound)
        {
            Assert.Equal(["A.mp3", "B.mp3"], asked);
            var source = await Use<MediaDbContext>().RunAsync(db => db.MediaSources.AsNoTracking().SingleAsync());
            Assert.Equal((1, At("B.mp3"), hasIdentity ? original : null, isMatched ? null : SiteProblem.Timeout), (source.Id, source.FullPath, SeenFile.ReadIdentity(source.FileKey), source.SiteFailures?.Single().Problem));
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

    /// <summary>同上，看不出改成了什么名字：移到了别处，或者存储不提供标识，旁边又有一份一样的拷贝。要说没有登记，不能说成功了。还在里面的，再扫描一次就有了。</summary>
    /// <param name="lookAlike">
    /// 移走之后，又放进来一个大小和修改时间都一样的，不能认成是它。unclear 是标识正好读不到，another 是标识说得清是另一个，copy 是访达拷出来的一份，保留了创建时间。
    /// </param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(true, "unclear")]
    [InlineData(true, "another")]
    [InlineData(true, "copy")]
    public async Task RenamedSourceThatCannotBeFound_IsReportedAsNotRegistered(bool isMovedAway, string lookAlike = "")
    {
        if (lookAlike == "copy") _storage.Alter = (place, found) => found with { Identity = $"mac:1:{(string.Equals(place, At("a.mp3"), StringComparison.OrdinalIgnoreCase) && !File.Exists(Folder + "-elsewhere.mp3") ? 1 : 2)}:60000000:0" };
        if (!isMovedAway) Mount("none");
        var runner = Root.GetRequiredService<UnifiedTaskService>();
        Write(At("A.mp3"), "作品");
        if (lookAlike is "unclear" or "another" && !FileIdentity.IsProof(FileIdentity.Read(At("A.mp3")))) return; // 标识证明不了的只能看内容，分不出来
        Write(At("说明", "说明.txt"), "这里还有别的");
        var site = HoldSite(_ => AudioWork("作品", "1"));
        var task = await ScanOnceAsync(At("A.mp3"));
        var identifying = runner.ExecuteTaskAsync(task, null);
        await site.UntilAskedAsync();
        MoveFolder(At("A.mp3"), isMovedAway ? Folder + "-elsewhere.mp3" : At("B.mp3"));
        if (!isMovedAway) File.SetLastWriteTimeUtc(Write(At("C.mp3"), "作品"), File.GetLastWriteTimeUtc(At("B.mp3")));
        if (lookAlike.Length > 0) File.SetLastWriteTimeUtc(Write(At("a.mp3"), "别的"), File.GetLastWriteTimeUtc(Folder + "-elsewhere.mp3"));
        if (lookAlike == "unclear") _storage.Alter = (place, found) => string.Equals(place, At("a.mp3"), StringComparison.OrdinalIgnoreCase) ? found with { Identity = null } : found;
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

    /// <summary>
    /// 两部游戏用同一个引擎，最大的文件一模一样。存储不提供标识，或者标识证明不了的，看内容找改了名的那一个，不能找到另一部上去：里面别的文件对不上，它又早就登记过了。
    /// </summary>
    /// <param name="to">改成的名字，移到了别处的为空，这时要说没有登记。</param>
    /// <param name="isSame">另一部是一模一样的拷贝，只看得出已经登记过了。</param>
    [Theory]
    [InlineData("none", "B")]
    [InlineData("none", "")]
    [InlineData("reused name", "")]
    [InlineData("none", "", true)]
    public async Task GameRenamedNextToAnotherWithTheSameEngine_IsNotTakenForIt(string identity, string to, bool isSame = false)
    {
        Mount(identity);
        Root.GetRequiredService<Config>().Tasks.RetryCount = 0;
        var (runner, time) = (Root.GetRequiredService<UnifiedTaskService>(), DateTime.UtcNow.AddDays(-30));
        foreach (var name in new[] { "A", "C" })
        {
            File.SetLastWriteTimeUtc(Write(At(name, "engine.mp3"), new string('e', 5000)), time);
            File.SetLastWriteTimeUtc(Write(At(name, "game.mp3"), name == "A" || isSame ? "第一部" : "完全不同的另一部，长一些"), time);
        }
        await ImportAsync(At("C"), "作品 C");
        var site = HoldSite(_ => AudioWork("作品 A", "1"));
        var task = await ScanOnceAsync(At("A"));
        var identifying = runner.ExecuteTaskAsync(task, null);
        await site.UntilAskedAsync();
        MoveFolder(At("A"), to.Length > 0 ? At(to) : Folder + "-elsewhere");
        site.Answer();
        await identifying;
        Assert.Equal(to.Length > 0 ? [to + " = 作品 A", "C = 作品 C"] : ["C = 作品 C"], await RowsAsync());
        var ended = runner.GetExecutionHistory().Single(item => item.TaskId == task);
        Assert.Equal((to.Length > 0, to.Length == 0), (ended.Success, ended.Message?.Contains("没有登记") == true));
    }

    /// <summary>放着它的文件夹里有一个没有权限的，硬盘的根目录上就有（lost+found、System Volume Information）。不能因此就找不到改了名的。用 root 跑的时候没有读不了的，一样要找得到。</summary>
    [Fact]
    public async Task AlbumRenamedNextToAFolderWithoutPermission_IsFound()
    {
        if (OperatingSystem.IsWindows()) return;
        var runner = Root.GetRequiredService<UnifiedTaskService>();
        Write(At("A", "01.mp3"), "作品");
        File.SetUnixFileMode(Directory.CreateDirectory(At("lost+found")).FullName, UnixFileMode.None);
        try
        {
            var site = HoldSite(_ => AudioWork("作品", "1"));
            var identifying = runner.ExecuteTaskAsync(await ScanOnceAsync(At("A")), null);
            await site.UntilAskedAsync();
            MoveFolder(At("A"), At("B"));
            site.Answer();
            await identifying;
            Assert.Equal(["B = 作品"], await RowsAsync());
        }
        finally { File.SetUnixFileMode(At("lost+found"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    }

    private Func<Task>? _beforeWriting; // 下一次写进库里之前做什么，只做一次

    protected override void ConfigureServices(IServiceCollection services, Config config)
    {
        base.ConfigureServices(services, config);
        services.ConfigureDbContext<MediaDbContext>(options => options.AddInterceptors(new BeforeWriting(() => Interlocked.Exchange(ref _beforeWriting, null)?.Invoke() ?? Task.CompletedTask)));
    }

    private sealed class BeforeWriting(Func<Task> act) : DbTransactionInterceptor
    {
        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result, CancellationToken ct = default)
        {
            await act();
            return await base.TransactionStartingAsync(connection, eventData, result, ct);
        }
    }
}
