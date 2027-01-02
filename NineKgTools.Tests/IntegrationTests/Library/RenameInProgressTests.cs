using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Source;
using NineKgTools.Core.Services.Tasks;
using Xunit.Abstractions;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>
/// 专辑改了名，记录还没有跟过去。从收到通知起，到写进库里为止，里面单独登记过的都不能在新的位置上又登记一条：原来的记录就跟不过去了，收藏会留在一个已经没有了的位置上。
/// 通知由测试来说，在每个系统上都一样。
/// </summary>
public sealed class RenameInProgressTests(ITestOutputHelper output) : RenameFixture(patience: 30, settle: 0.4, check: 1, output)
{
    private const string Waiting = "要等原来的记录跟过来";
    private string Song => At("B", "02.mp3");

    /// <summary>专辑和里面单独登记过的一首。磁盘上已经改成了 B，里面又放进来一首新的，通知还没有说。</summary>
    private async Task<Registered[]> RenameAlbumAsync(bool isImported)
    {
        Write(At("专辑", "01.mp3"), "专辑里的");
        Write(At("专辑", "02.mp3"), "单独登记过的");
        await ImportAsync(At("专辑"), "专辑");
        if (isImported) await ImportAsync(At("专辑", "02.mp3"), "单曲");
        else await StageAsync(At("专辑", "02.mp3"), "单曲");
        await FavoriteAllAsync();
        _storage.IsSilent = true;
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        MoveFolder(At("专辑"), At("B"));
        Write(At("B", "03.mp3"), "新放进来的");
        return await ReadSourcesAsync(2);
    }

    /// <summary>记录都跟过来了，编号、收藏和候选都还在，没有另外登记。</summary>
    private async Task AssertFollowedAsync(Registered[] before, params string[] others)
    {
        Assert.Null(Monitor.GetStatus(At("B")));
        await UntilAsync(async () => (await FindBeingRenamedAsync()).Count == 0);
        Assert.Equal(before.Select(source => source with { Path = source.Path.Replace("专辑", "B"), Entry = source.Entry?.Replace("专辑", "B") }), await ReadSourcesAsync(2));
        Assert.Equal(new[] { "B = 专辑", "B/02.mp3 = 单曲" }.Concat(others).Order(), await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>用户这时去识别、添加里面登记过的那一首，或者只扫描一次新的专辑文件夹，都不能登记它，也不能因为站点没有匹配、没有答复就留一条待识别的。确实新放进来的照常登记。</summary>
    /// <param name="how">manual 是这时才打开手动添加，draft 是收到通知之前就打开了，queued 是那时已经排着队。scan 是扫描 B 自己。后面是站点的结果，没有写的是没有匹配。</param>
    /// <param name="isLoose">通知不太准的系统。改名说全了，知道是谁变成了谁，不用等整个核对完，不相干的照样可以加。</param>
    [Theory]
    [InlineData("preview", true)]
    [InlineData("preview", false)]
    [InlineData("queue", true)]
    [InlineData("manual", true)]
    [InlineData("manual", false)]
    [InlineData("draft", true)]
    [InlineData("draft", false)]
    [InlineData("draft imported", true)]
    [InlineData("queued", true)]
    [InlineData("queued", false)]
    [InlineData("queued, matched", true)]
    [InlineData("queued, no answer", true)]
    [InlineData("scan", true)]
    [InlineData("scan", false)]
    [InlineData("scan, matched", true)]
    [InlineData("scan, no answer", true)]
    [InlineData("preview", true, true)]
    [InlineData("manual", true, true)]
    public async Task RegisteredSong_IsNotTakenBeforeItIsLookedAt(string how, bool isImported, bool isLoose = false)
    {
        _storage.HasLooseNotices |= isLoose;
        var before = await RenameAlbumAsync(isImported);
        var asked = new ConcurrentBag<string>();
        Website.RespondAsync = (query, _) =>
        {
            asked.Add(query.FileName);
            return how.EndsWith("no answer") ? throw new HttpRequestException("站点没有答复") : Task.FromResult(how.EndsWith("matched") ? AudioWork("站点上的作品", "1") : null);
        };
        var target = how.StartsWith("draft") ? await Use<FilesService>().RunAsync(s => s.BeginManualAddAsync(Song)) : null;
        if (how.StartsWith("queued")) await Use<FilesService>().RunAsync(s => s.IdentifySingleMedia(Song));
        var (hold, trying) = (new TaskCompletionSource(), Task.CompletedTask);
        var holding = Root.GetRequiredService<SourceDiscovery>().RunAsync(At("B"), async () => // 别的任务正在处理 B，改名要等它
        {
            await hold.Task;
            return true;
        }, default);
        try
        {
            _storage.Silent!.Rename("专辑", "B");
            await UntilAsync(async () => (await FindBeingRenamedAsync()).Contains(At("B")));
            trying = TryAsync(how, target);
            if (!how.StartsWith("queued")) await trying;
            else Assert.NotSame(trying, await Task.WhenAny(trying, Task.Delay(1500))); // 用户自己点的，等核对完
            Assert.Equal(before, await ReadSourcesAsync(2));
            if (how.StartsWith("scan")) Assert.Equal(["01", "03"], asked.Select(name => Path.GetFileNameWithoutExtension(name)).Distinct().Order()); // 不用白问一次站点
            await StageAsync(At("B", "03.mp3"), "新的");
        }
        finally { hold.SetResult(); }
        await holding;
        await trying;
        if (how.StartsWith("queued")) Assert.Equal(isImported, Root.GetRequiredService<UnifiedTaskService>().GetExecutionHistory().First().Success); // 就是原来的那一条。已经有了候选的留给用户核对，不替换
        await AssertFollowedAsync(before, how.StartsWith("scan") ? ["B/01.mp3 = " + (how.EndsWith("matched") ? "站点上的作品" : ""), "B/03.mp3 = 新的"] : ["B/03.mp3 = 新的"]);
    }

    /// <summary>同上，已经核对完了，正在写进库里。保存的时候记录可能还没有跟过来，要等一等；也可能刚好跟过来了，用的就是原来那一条。</summary>
    [Theory]
    [InlineData("preview")]
    [InlineData("queue")]
    [InlineData("manual")]
    [InlineData("draft")]
    [InlineData("draft imported")]
    [InlineData("queued")]
    public async Task RegisteredSong_IsNotTakenBeforeItIsWritten(string how)
    {
        var before = await RenameAlbumAsync(isImported: true);
        var target = how.StartsWith("draft") ? await Use<FilesService>().RunAsync(s => s.BeginManualAddAsync(Song)) : null;
        if (how == "queued") await Use<FilesService>().RunAsync(s => s.IdentifySingleMedia(Song));
        Task trying;
        await using (await OccupyDatabaseAsync())
        {
            _storage.Silent!.Rename("专辑", "B");
            await UntilAsync(async () => (await FindBeingRenamedAsync()).Contains(At("B")));
            await Task.Delay(1500);
            Assert.Equal(before, await ReadSourcesAsync(2));
            trying = Task.Run(() => TryAsync(how, target, isWritten: true)); // SQLite 等的时候会占着线程
            if (target == null && how != "queued") await trying.WaitAsync(TimeSpan.FromSeconds(10)); // 不用等着写
            else await Task.Delay(1000);
        }
        await trying;
        await AssertFollowedAsync(before);
    }

    /// <summary>
    /// 里面的单曲先改了大小写，系统不通知里面的，专辑又改了名。用户点的是磁盘上列出来的写法，和登记的不一样，也要等记录跟过来，不能又登记一条。专辑的名字也可以给成另一种写法。
    /// </summary>
    [Theory]
    [InlineData("B", "song.mp3")]
    [InlineData("b", "Song.mp3")]
    public async Task RegisteredSongRespelledInsideTheAlbum_IsNotTaken(string folder, string song)
    {
        Write(At("专辑", "01.mp3"), "专辑里的");
        Write(At("专辑", "Song.mp3"), "单独登记过的");
        if (!File.Exists(At("专辑", "SONG.mp3"))) return;
        await ImportAsync(At("专辑"), "专辑");
        await ImportAsync(At("专辑", "Song.mp3"), "单曲");
        _storage.IsSilent = true;
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        Move((At("专辑", "Song.mp3"), At("专辑", "临时.mp3")), (At("专辑", "临时.mp3"), At("专辑", song)));
        MoveFolder(At("专辑"), At("B"));
        await using (await OccupyDatabaseAsync())
        {
            _storage.Silent!.Rename("专辑", "B");
            await UntilAsync(async () => (await FindBeingRenamedAsync()).Contains(At("B")));
            Assert.Contains(Waiting, (await Use<FilesService>().RunAsync(s => s.IdentifyForPreviewAsync(At(folder, song), new IdentificationOptions()))).FailureMessage);
            Assert.Contains(Waiting, (await Assert.ThrowsAsync<MediaConflictException>(() => Use<FilesService>().RunAsync(s => s.BeginManualAddAsync(At(folder, song))))).Message);
        }
        await UntilAsync(async () => (await FindBeingRenamedAsync()).Count == 0);
        Assert.Equal(2, (await RowsAsync()).Length);
        await ScanAllAsync();
        Assert.Equal(2, (await RowsAsync()).Length);
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 记录还没有跟过去，原来的名字上又放进来一张新专辑，用户登记了它，或者里面的一首，和改了名的那一张里的同名。说的是新的那一张，不能跟着改到旧专辑上。
    /// 旧专辑里登记过的都照常跟过去，改过标签的、升级之前就登记了的也一样。
    /// </summary>
    /// <param name="isBusy">核对完了没能写进库里，等着再试。不然是还没有轮到第一次核对。</param>
    /// <param name="isOld">旧专辑里的都是升级之前登记的，没有记过是哪个文件。不然是登记之后改过标签。</param>
    /// <param name="added">登记的是哪一个。</param>
    /// <param name="identity">见 <see cref="RenameFixture.Mount"/>。</param>
    [Theory]
    [InlineData(true, false, "专辑/01.mp3")]
    [InlineData(false, false, "专辑/01.mp3")]
    [InlineData(true, true, "专辑/01.mp3")]
    [InlineData(false, true, "专辑/01.mp3")]
    [InlineData(false, false, "专辑/01.mp3", "none")]
    [InlineData(true, false, "专辑")]
    [InlineData(false, false, "专辑")]
    [InlineData(false, false, "专辑", "none")]
    public async Task WorkRegisteredUnderTheFormerNameMeanwhile_StaysThere(bool isBusy, bool isOld, string added, string identity = "")
    {
        Mount(identity);
        string[] songs = ["02.mp3", "03.mp3", "04.mp3"];
        foreach (var song in songs) await ImportAsync(Write(At("专辑", song), "旧专辑里的 " + song), "单曲 " + song);
        Write(At("专辑", "01.mp3"), "旧专辑里的第一首");
        var time = DateTime.UtcNow.AddDays(-9);
        void PutSame() => File.SetLastWriteTimeUtc(Write(At("专辑", "片头.mp3"), new string('o', 5000)), time); // 最大的那个两张里一模一样
        PutSame();
        if (isOld) for (var id = 1; id <= songs.Length; id++) await ForgetRecordAsync(id);
        _storage.IsSilent = true;
        _storage.RetryAfter = TimeSpan.FromSeconds(3);
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        if (!isOld)
        {
            foreach (var song in songs) Retag(At("专辑", song));
            await Task.Delay(6000); // 改名之前早就改好了。差得太近的分不清先后，核对晚一点还要多留一些
        }
        MoveFolder(At("专辑"), At("B"));
        var hold = new TaskCompletionSource();
        var holding = Task.CompletedTask;
        if (isBusy)
        {
            _busyLimit = 1;
            await using (await OccupyDatabaseAsync())
            {
                _storage.Silent!.Rename("专辑", "B");
                await Task.Delay(2500);
            }
            _busyLimit = 30;
        }
        else
        {
            holding = Root.GetRequiredService<SourceDiscovery>().RunAsync(At("B"), async () =>
            {
                await hold.Task;
                return true;
            }, default);
            _storage.Silent!.Rename("专辑", "B");
        }
        await UntilAsync(async () => (await FindBeingRenamedAsync()).Contains(At("B")));
        Write(At("专辑", "01.mp3"), "新专辑里的第一首，完全不同");
        PutSame();
        _storage.Silent!.Create("专辑");
        await ImportAsync(At(added.Split('/')), "新的");
        hold.SetResult();
        await holding;
        await UntilAsync(async () => (await FindBeingRenamedAsync()).Count == 0);
        Assert.Equal(songs.Select(song => $"B/{song} = 单曲 {song}").Append(added + " = 新的").Order(), await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 同上，登记之后它自己又变了：也改了名、删掉了、改过标签、里面的改了名，或者核对的时候那里正好读不到。登记的还是后来放进来的那一个，改了名的跟着它自己走。
    /// </summary>
    [Theory]
    [InlineData("renamed")]
    [InlineData("renamed", "专辑")]
    [InlineData("deleted")]
    [InlineData("retagged")]
    [InlineData("renamed inside")]
    [InlineData("unreadable")]
    public async Task NewcomerThatChangedSince_DoesNotFollowTheFormerOne(string then, string added = "专辑/01.mp3")
    {
        await ImportAsync(Write(At("专辑", "02.mp3"), "旧专辑里单独登记过的"), "旧单曲");
        Write(At("专辑", "01.mp3"), "旧专辑里的第一首");
        _storage.IsSilent = true;
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        MoveFolder(At("专辑"), At("B"));
        var hold = new TaskCompletionSource();
        var holding = Root.GetRequiredService<SourceDiscovery>().RunAsync(At("B"), async () =>
        {
            await hold.Task;
            return true;
        }, default);
        _storage.Silent!.Rename("专辑", "B");
        await UntilAsync(async () => (await FindBeingRenamedAsync()).Contains(At("B")));
        Write(At("专辑", "01.mp3"), "新专辑里的第一首，完全不同");
        _storage.Silent!.Create("专辑");
        await ImportAsync(At(added.Split('/')), "新的");
        if (then == "renamed")
        {
            MoveFolder(At("专辑"), At("C"));
            _storage.Silent!.Rename("专辑", "C");
            added = added.Replace("专辑", "C");
        }
        else if (then == "deleted")
        {
            DeleteFolder(At("专辑"));
            _storage.Silent!.Delete("专辑");
        }
        else if (then == "retagged") Retag(At("专辑", "01.mp3"));
        else if (then == "renamed inside") MoveFolder(At("专辑", "01.mp3"), At("专辑", "01 换了名字.mp3"));
        else _storage.Alter = (path, found) => path == At("专辑", "01.mp3") ? new(PathState.Unknown, false, null) : found;
        hold.SetResult();
        await holding;
        await UntilAsync(async () => (await FindBeingRenamedAsync()).Count == 0);
        Assert.Equal(new[] { "B/02.mp3 = 旧单曲", added + " = 新的" }.Order(), await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>改名之后在原来的位置上留了一个链接，用户这时又打开过原来的位置。能证明它就是改名的那一个，记录照样跟过去。</summary>
    [Fact]
    public async Task SourceLookedAtThroughALinkLeftBehind_StillFollows()
    {
        await ImportAsync(Path.GetDirectoryName(Write(At("专辑", "01.mp3"), "专辑里的"))!, "专辑");
        _storage.IsSilent = true;
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        MoveFolder(At("专辑"), At("B"));
        try { Directory.CreateSymbolicLink(At("专辑"), At("B")); }
        catch (IOException) when (OperatingSystem.IsWindows()) { return; } // 没有建链接的权限
        var hold = new TaskCompletionSource();
        var holding = Root.GetRequiredService<SourceDiscovery>().RunAsync(At("B"), async () =>
        {
            await hold.Task;
            return true;
        }, default);
        _storage.Silent!.Rename("专辑", "B");
        await UntilAsync(async () => (await FindBeingRenamedAsync()).Contains(At("B")));
        Assert.Equal(1, (await Use<FilesService>().RunAsync(s => s.BeginManualAddAsync(At("专辑")))).ExistingMediaId);
        hold.SetResult();
        await holding;
        await UntilRowsAsync("B = 专辑");
        await Monitor.StopAsync(Folder);
    }

    /// <summary>同上，旧的没有登记过，核对的时候正好断了一下，过一会儿才再看。这期间放进来的那一个登记之后也改了名。</summary>
    [Theory]
    [InlineData("专辑")]
    [InlineData("专辑/01.mp3")]
    [InlineData("歌.mp3")]
    public async Task NewcomerRenamedBeforeTheSecondLook_KeepsItsOwnRecord(string added)
    {
        var (name, isFile) = (added.Split('/')[0], added == "歌.mp3");
        string Put(string content) => Write(isFile ? At(name) : At(name, "01.mp3"), content);
        Put("旧的第一首");
        Write(At("别的.txt"), "x");
        _storage.IsSilent = true;
        _storage.RetryAfter = TimeSpan.FromSeconds(4);
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        _storage.Failing = path => path == At("B") ? new IOException("网络断了一下") : null;
        MoveFolder(At(name), At("B"));
        _storage.Silent!.Rename(name, "B");
        await Task.Delay(500);
        _storage.Failing = null;
        Assert.Contains(At("B"), await FindBeingRenamedAsync());
        Put("新的第一首，完全不同");
        _storage.Silent!.Create(name);
        await ImportAsync(At(added.Split('/')), "新的");
        var renamed = isFile ? "C.mp3" : "C";
        MoveFolder(At(name), At(renamed));
        _storage.Silent!.Rename(name, renamed);
        await UntilAsync(async () => (await FindBeingRenamedAsync()).Count == 0);
        Assert.Contains(added.Replace(name, renamed) + " = 新的", await RowsAsync());
        Assert.DoesNotContain(await RowsAsync(), row => row.StartsWith('B') && row.EndsWith("新的"));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 区分大小写的系统上，改名还没有结论，旁边有一个只有大小写和新的名字不一样的，或者专辑里有一首只有大小写和登记过的不一样。那是另一个，扫描不能漏掉，用户也可以马上添加。
    /// </summary>
    [Theory]
    [InlineData("scan")]
    [InlineData("manual")]
    public async Task NeighbourThatDiffersOnlyInCase_IsNotHeldBack(string how)
    {
        await ImportAsync(Write(At("旧名字", "Song.mp3"), "登记过的"), "单曲");
        Write(At("旧名字", "song.mp3"), "专辑里的另一首");
        Write(At("album", "01.mp3"), "旁边的另一张");
        if (File.Exists(At("ALBUM", "01.mp3"))) return;
        _storage.IsSilent = true;
        _storage.RetryAfter = TimeSpan.FromSeconds(5);
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        MoveFolder(At("旧名字"), At("ALBUM"));
        _storage.Failing = path => path == At("ALBUM") ? new IOException("网络断了一下") : null;
        _storage.Silent!.Rename("旧名字", "ALBUM");
        await Task.Delay(500);
        _storage.Failing = null;
        Assert.Contains(At("ALBUM"), await FindBeingRenamedAsync());
        string[] others = how == "scan" ? ["ALBUM/song.mp3 = ", "album/01.mp3 = "] : ["ALBUM/song.mp3 = 另一首", "album/01.mp3 = 另一张"];
        if (how == "scan")
        {
            await ScanAllAsync(At("ALBUM"));
            await ScanAllAsync(At("album"));
        }
        else
        {
            Assert.Contains(Waiting, (await Assert.ThrowsAsync<MediaConflictException>(() => Use<FilesService>().RunAsync(s => s.BeginManualAddAsync(At("ALBUM", "Song.mp3"))))).Message);
            await StageAsync(At("ALBUM", "song.mp3"), "另一首");
            await StageAsync(At("album", "01.mp3"), "另一张");
        }
        Assert.Equal(others.Append("旧名字/Song.mp3 = 单曲").Order(StringComparer.Ordinal), (await RowsAsync()).Order(StringComparer.Ordinal));
        await UntilAsync(async () => (await FindBeingRenamedAsync()).Count == 0);
        Assert.Equal(others.Append("ALBUM/Song.mp3 = 单曲").Order(StringComparer.Ordinal), (await RowsAsync()).Order(StringComparer.Ordinal));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>改名之后又移走了，已经有了结论，只是等着再看一次的那一边还没有醒。这个名字上再放进来的是新的，不用等。</summary>
    [Fact]
    public async Task ConcludedRename_DoesNotKeepNewSongsOut()
    {
        await ImportAsync(Write(At("专辑", "02.mp3"), "单独登记过的"), "单曲");
        Write(At("别的.txt"), "x");
        _storage.IsSilent = true;
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        _storage.Failing = path => path == At("B") ? new IOException("网络断了一下") : null;
        MoveFolder(At("专辑"), At("B"));
        _storage.Silent!.Rename("专辑", "B");
        await UntilAsync(async () => (await FindBeingRenamedAsync()).Contains(At("B", "02.mp3")));
        await Task.Delay(500);
        MoveFolder(At("B"), Folder + "-移走了");
        _storage.Silent!.Delete("B");
        _storage.Failing = null;
        await Monitor.ReconcileAsync(Folder);
        await UntilAsync(async () => (await FindBeingRenamedAsync()).Count == 0);
        await StageAsync(Write(At("B", "02.mp3"), "新放进来的另一首"), "新的");
        Assert.Equal(["B/02.mp3 = 新的", "专辑/02.mp3 = 单曲"], await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 没有登记过的改了名，扫描先列到了新的名字，通知才来，第一次又没能核对成。没有结论的时候识别都跳过了，有了结论之后要重新来过，不能因为收下之后没有变过就不管了。
    /// </summary>
    [Fact]
    public async Task WorkSkippedWhileItsRenameWaits_IsIdentifiedAfterwards()
    {
        Write(At("A", "01.mp3"), "没有登记过的");
        await ImportAsync(Write(At("别的.mp3"), "别的"), "别的");
        _storage.IsSilent = true;
        _storage.RetryAfter = TimeSpan.FromSeconds(IsMac ? 12 : 6);
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        MoveFolder(At("A"), At("B"));
        await Root.GetRequiredService<UnifiedTaskService>().ExecuteParentTaskAsync(
            await Use<FilesService>().RunAsync(s => s.IdentifyBatchMedia(Folder, new IdentificationOptions(), startMonitoring: false)), null);
        _storage.Failing = path => path == At("B") ? new IOException("网络断了一下") : null;
        _storage.Silent!.Rename("A", "B");
        await Task.Delay(300);
        _storage.Failing = null;
        await UntilAsync(() => QueuedNames().Contains("B")); // 监视等它写完了，提交的
        await ExecuteQueuedAsync();
        Assert.Equal(["别的.mp3 = 别的"], await RowsAsync());
        await UntilAsync(async () => (await FindBeingRenamedAsync()).Count == 0);
        await UntilAsync(() => QueuedNames().Contains("B"));
        await ExecuteQueuedAsync();
        Assert.Equal(["B = ", "别的.mp3 = 别的"], await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>没有登记过的改了名，没有什么要写进库里的。别的操作占着库的时候不用等它，马上就有结论，接着识别。</summary>
    [Fact]
    public async Task RenameWithNothingRegistered_DoesNotWaitForTheDatabase()
    {
        Write(At("A", "01.mp3"), "没有登记过的");
        _storage.IsSilent = true;
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        MoveFolder(At("A"), At("B"));
        await using (await OccupyDatabaseAsync())
        {
            _storage.Silent!.Rename("A", "B");
            await UntilAsync(() => Task.FromResult(QueuedNames().Contains("B")), 15); // 写锁还一直占着
        }
        await Monitor.StopAsync(Folder);
    }

    /// <summary>存储卡住时，等着的改名可能攒了几千个。登记新的来源要在写事务里核对，只查和这个位置有关的，不能每次改名都查一遍库。</summary>
    [Fact]
    public async Task OnlyTheRenameThatConcernsThePlace_IsLookedUp()
    {
        var renamings = Enumerable.Range(0, 3000).Select(i => new Renaming(At($"专辑 {i}"), At($"改了名的 {i}"))).ToArray();
        Root.GetRequiredService<SourceDiscovery>().FindRenamings = () => renamings;
        await Use<MediaDbContext>().RunAsync(async db =>
        {
            db.MediaSources.Add(new MediaSource { FullPath = At("专辑 7", "01.mp3") });
            return await db.SaveChangesAsync();
        });
        _commands = 0;
        var waiting = await Use<SourceService>().RunAsync(s => s.FindBeingRenamedAsync([At("别的.mp3"), At("改了名的 7", "01.mp3"), At("改了名的 7", "02.mp3"), At("改了名的 70", "01.mp3"), At("改了名的 8")], default));
        Assert.Equal([At("改了名的 7", "01.mp3"), At("改了名的 8")], waiting.Order());
        Assert.InRange(_commands, 1, 3);
    }

    /// <summary>核对完了要写的时候，别的操作一直占着库，等不到。过一会儿再写，不能就当作新放进来的，记录留在原处。</summary>
    [Fact]
    public async Task RenameThatCannotBeWritten_IsTriedAgain()
    {
        var before = await RenameAlbumAsync(isImported: true);
        _storage.RetryAfter = TimeSpan.FromSeconds(1);
        _busyLimit = 1;
        await using (await OccupyDatabaseAsync())
        {
            _storage.Silent!.Rename("专辑", "B");
            await Task.Delay(4000);
            Assert.Equal(new[] { At("B"), Song }, (await FindBeingRenamedAsync()).Order());
            Assert.Equal(before, await ReadSourcesAsync(2));
        }
        await AssertFollowedAsync(before);
        Assert.Empty(QueuedNames());
    }

    /// <summary>同上，是程序没有运行的时候改的名，没有通知，开始监视时整个对一遍。那时库正被占着，不能就这样算了，接着扫描会把新的名字登记成另一条。</summary>
    [Fact]
    public async Task UnnoticedRenameThatCannotBeWritten_IsTriedAgain()
    {
        await ImportAsync(Path.GetDirectoryName(Write(At("专辑", "01.mp3"), "专辑里的"))!, "专辑");
        MoveFolder(At("专辑"), At("B"));
        _busyLimit = 1;
        Task starting;
        await using (await OccupyDatabaseAsync())
        {
            starting = Task.Run(() => Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
            await Task.Delay(3000);
        }
        await starting;
        await UntilRowsAsync("B = 专辑");
        await ScanAllAsync();
        Assert.Equal(["B = 专辑"], await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>新的名字已经有了，原来的名字却读不到，不知道它是不是真的改走了。恢复之后再看，不能就此认定没有改名。</summary>
    [Fact]
    public async Task RenameWhoseOldNameCannotBeRead_IsLookedAtLater()
    {
        Write(At("B", "01.mp3"), "专辑里的");
        var look = new Renaming(At(new string('x', 300)), At("B")).LookNow(); // 这么长的名字，系统说的不是没有，是出错
        Assert.Null(await Use<SourceService>().RunAsync(s => s.MoveAsync(look.Renaming.OldPath, look.Renaming.NewPath, default, look)));
        Assert.Equal([At("B")], look.Unread);
    }

    private volatile int _busyLimit = 30; // 库被占着时等几秒

    protected override void ConfigureServices(IServiceCollection services, Config config)
    {
        base.ConfigureServices(services, config);
        services.ConfigureDbContext<MediaDbContext>(options => options.AddInterceptors(new BusyLimit(() => _busyLimit), new CommandCounter(() => Interlocked.Increment(ref _commands))));
    }

    private int _commands; // 查过几次库

    private sealed class CommandCounter(Action count) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            count();
            return base.ReaderExecutingAsync(command, eventData, result, ct);
        }
    }

    private sealed class BusyLimit(Func<int> read) : DbConnectionInterceptor
    {
        public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData) => ((SqliteConnection)connection).DefaultTimeout = read();
        public override Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken ct = default)
        {
            ConnectionOpened(connection, eventData);
            return Task.CompletedTask;
        }
    }

    /// <summary>别的操作正在写，占着库，释放之后才轮到后面的。</summary>
    private async Task<SqliteConnection> OccupyDatabaseAsync()
    {
        var other = new SqliteConnection(new SqliteConnectionStringBuilder(Root.GetRequiredService<Config>().Database.GetConnectionString()) { Pooling = false }.ToString());
        await other.OpenAsync();
        await using var begin = other.CreateCommand();
        begin.CommandText = "BEGIN IMMEDIATE";
        await begin.ExecuteNonQueryAsync();
        return other;
    }

    /// <param name="isWritten">轮到保存的时候，记录可能已经写进去了。</param>
    private async Task TryAsync(string how, ManualAddTarget? target, bool isWritten = false)
    {
        switch (how.Split(',')[0])
        {
            case "preview":
                Assert.Contains(Waiting, (await Use<FilesService>().RunAsync(s => s.IdentifyForPreviewAsync(Song, new IdentificationOptions()))).FailureMessage);
                break;
            case "queue":
                Assert.Contains(Waiting, (await Assert.ThrowsAsync<MediaConflictException>(() => Use<FilesService>().RunAsync(s => s.IdentifySingleMedia(Song)))).Message);
                break;
            case "manual":
                Assert.Contains(Waiting, (await Assert.ThrowsAsync<MediaConflictException>(() => StageAsync(Song, "又一首"))).Message);
                Assert.Contains(Waiting, (await Assert.ThrowsAsync<MediaConflictException>(() => ImportAsync(Song, "又一首"))).Message);
                break;
            case "draft":
                await AssertRefusedAsync(s => s.SavePendingAsync(target!.CreateDraft("又一首", TopCategory.Audio)));
                break;
            case "draft imported":
                await AssertRefusedAsync(s => s.CommitAsync(target!.CreateDraft("又一首", TopCategory.Audio)));
                break;
            case "queued":
                await ExecuteQueuedAsync();
                break;
            case "scan":
                await ScanAllAsync(At("B"));
                break;
        }

        async Task AssertRefusedAsync(Func<FilesService, Task<int>> save)
        {
            var error = await Record.ExceptionAsync(() => Use<FilesService>().RunAsync(save));
            if (isWritten && error is null) return;
            var refused = Assert.IsType<MediaConflictException>(error);
            if (!isWritten) Assert.Contains(Waiting, refused.Message);
        }
    }
}
