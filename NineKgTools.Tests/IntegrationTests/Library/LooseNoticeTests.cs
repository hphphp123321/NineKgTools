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
/// macOS 的通知不太准，这里在别的系统上照样模拟，见 <see cref="LooseWatcher"/>。绕到监视文件夹外面改名，收到的就只有一半。
/// .NET 把同一个路径的几次改名合并成一条，再把编号相邻的两条配成一次改名，剩下的按现在在不在报成新增或删除。
/// </summary>
public sealed class LooseNoticeTests : RenameFixture
{
    public LooseNoticeTests(ITestOutputHelper output) : base(patience: IsMac ? 5 : 1, settle: 0.4, output: output) => _storage.HasLooseNotices = true;

    private string Outside => Folder + "-outside";

    private async Task StartAsync(bool isNew = false)
    {
        if (IsMac) await Task.Delay(2000); // 刚建好的，开始监听之后也会补发通知，等它过去
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions(), isNew: isNew));
        await Monitor.AlignAsync(Folder, again: false, default);
    }

    /// <summary>同一个变化只有先来的那一边能收下，又变了的可以再收。收下了却没能提交的，下次通知还要再试。扫描先收下的，监视自己还没有看过。</summary>
    [Fact]
    public void Change_IsTakenByOneSideOnly()
    {
        static FileStabilityChecker.Taken Look(long size) => new(new(IsFolder: false, size, Count: 1, Modified: size, IsEmpty: false), "linux:1:2:3:0");
        var (place, path, first, second) = (new WatchedFolder(Folder, _storage), At("作品.mp3"), Look(1), Look(2));
        place.Remember(null, [], [At("早就在那里.mp3")], []);
        Assert.True(place.TryTake(path, first));
        Assert.False(place.TryTake(path, Look(1))); // 没有变过
        Assert.True(place.TryTake(path, second)); // 收到通知的
        Assert.False(place.TryTake(path, Look(2), last: first)); // 一直看着的晚了一步
        Assert.True(place.TryTake(path, Look(3), last: second)); // 又写了一些
        var fourth = Look(4);
        Assert.True(place.TryTake(path, fourth));
        place.Release(path, fourth);
        Assert.True(place.TryTake(path, Look(4)));

        Assert.True(place.IsSeen(path));
        Assert.Null(place.MarkScanned(path, 0));
        Assert.Null(place.MarkScanned(At("早就在那里.mp3"), 0)); // 刚加进监视列表的，里面的都还没有看过，但不是正在放进来的
        Assert.True(place.IsSeen(At("早就在那里.mp3")));
        var takes = place.Takes;
        Assert.Equal(takes + 1, place.MarkScanned(At("另一部.mp3"), 0));
        Assert.Equal(takes + 2, place.MarkScanned(At("另一部.mp3"), 0)); // 又扫描了一遍，监视自己还是没有看过
        Assert.False(place.IsSeen(At("另一部.mp3")));
        Assert.False(place.IsTakenAfter(At("另一部.mp3"), takes)); // 补扫已经在等的也接着等，扫描收下的不算
        Assert.True(place.TryTake(At("另一部.mp3"), Look(1)));
        Assert.True(place.IsSeen(At("另一部.mp3")));
        Assert.True(place.IsTakenAfter(At("另一部.mp3"), takes));
        Assert.Null(place.MarkScanned(At("另一部.mp3"), 0));
        place.Release(At("另一部.mp3"), Look(1));
        Assert.Null(place.MarkScanned(At("另一部.mp3"), 0)); // 收下的不是这一次看到的
        place.Release(At("另一部.mp3"), place.FindTaken(At("另一部.mp3")));
        Assert.True(place.IsSeen(At("另一部.mp3")));
        Assert.NotNull(place.MarkScanned(At("另一部.mp3"), 0)); // 没有提交，不算收下
    }

    /// <summary>
    /// 下载到一半扫描先收下了，监视还在等它写完，这时存储断开，又改了名。等的那一边回来的时候已经没有这个名字了，什么都没有看到，不能因此忘了它还没有看完：
    /// 记录跟到新的名字上之后要接着看，不然一直记着写到一半的样子。
    /// </summary>
    [Fact]
    public void FileThatIsGoneWhenItsTurnComes_IsStillLookedAtUnderItsNewName()
    {
        var (place, part) = (new WatchedFolder(Folder, _storage), At("电影.mkv.part"));
        place.Remember(null, [], [], []);
        Assert.NotNull(place.MarkScanned(part, 0));
        place.Remember(null, [], [], []); // 重新开始监听
        place.MarkSeen(part, isTaken: true);
        Assert.Equal(FileStabilityChecker.Taken.Unseen, place.TakeLost(part));

        place.Remember(null, [part], [part], []); // 又放进来的一个，看到了的才是另一个
        Assert.True(place.TryTake(part, new(new(IsFolder: false, 1, Count: 1, Modified: 1, IsEmpty: false), "linux:1:2:3:0")));
        Assert.NotEqual(FileStabilityChecker.Taken.Unseen, place.TakeLost(part));
    }

    /// <summary>通知说它来了，就是换上来了一个。通知不太准的系统上，一直在那里的也会再说一次，要没有了再来的才算。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RepeatedNotice_CountsOnlyIfNoticesAreAccurate(bool isLoose)
    {
        _storage.HasLooseNotices = isLoose;
        var (place, old, path) = (new WatchedFolder(Folder, _storage), At("早就在那里.mp3"), At("作品.mp3"));
        place.Remember(null, [old], [old], []);
        place.Notice(old, 1);
        Assert.Equal(isLoose ? 0 : 1, place.FindNotice(old));
        place.Notice(path, 2);
        place.Notice(path, 3);
        Assert.Equal(isLoose ? 2 : 3, place.FindNotice(path));
        place.Note(path, arrived: null);
        place.Notice(path, 4);
        Assert.Equal(4, place.FindNotice(path));
    }

    /// <summary>第一次开始监听时就在里面的，扫描收下之后不用再等它写完，不然一个很大的文件夹每次都要全部看一遍。它没有了、换成了刚放进来的，叫的还是原来的名字，就要等。</summary>
    [Theory]
    [InlineData("", false)]
    [InlineData("replaced", true)]
    [InlineData("covered", true)] // 下载完了，改成了它的名字
    [InlineData("renamed without a notice", true)] // 核对的时候发现，原来的那一个改名留着
    public void WorkThatWasThereFromTheStart_IsNotWaitedFor(string what, bool expected)
    {
        var path = At("作品.mp3");
        foreach (var isNew in new[] { false, true }) // 刚加进监视列表的，里面的都还没有看过
        {
            var place = new WatchedFolder(Folder, _storage);
            place.Remember(null, isNew ? [] : [path], [path], []);
            if (what == "replaced") place.Note(path, null);
            if (what == "covered") place.Note(At("作品.mp3.part"), path);
            if (what == "renamed without a notice") place.Vacate(path);
            Assert.Equal(expected, place.MarkScanned(path, 0) != null);
        }
    }

    /// <summary>扫描一遍，识别的任务都排着队。</summary>
    private async Task ScanAsync(bool autoAdd = false) => await Root.GetRequiredService<UnifiedTaskService>().ExecuteParentTaskAsync(
        await Use<FilesService>().RunAsync(s => s.IdentifyBatchMedia(Folder, new IdentificationOptions { AutoAddToDatabase = autoAdd }, startMonitoring: false)), null);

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
        UnnoticedRenames.Result Find(params string[] replaced) => new(new Dictionary<string, string>(), [], [], replaced, [], []);
        place.Remember(null, [At("作品.mp3")], [], []);
        watch.Begin(place, last: null);
        place.Recognise(Find(), watch);
        place.Note(gone == null ? null : At(gone), arrived == null ? null : At(arrived));
        place.Recognise(Find(At("作品.mp3")), watch);
        Assert.Equal(expected, place.Recognises(At("作品.mp3")));
    }

    /// <summary>同一个位置上照两种写法登记着两条，作废的那一条认不出来，不连累另一条。另一条之后也在没有通知的时候换掉了的，就也认不出来了。</summary>
    [Fact]
    public void RecordNextToTheDeadOne_IsRecognisedUntilItIsReplaced()
    {
        var (place, watch) = (new WatchedFolder(Folder, _storage), new Watch(Folder, default, new(), _storage));
        UnnoticedRenames.Result Find(params string[] replaced) => new(new Dictionary<string, string>(), [], [At("Song.mp3")], replaced, [], [At("SONG.mp3")]);
        watch.Begin(place, last: null);
        place.Recognise(Find(), watch);
        Assert.Equal((false, true, true), (place.Recognises(At("Song.mp3")), place.Recognises(At("SONG.mp3")), place.Recognises(At("别的.mp3"))));
        place.Recognise(Find() with { Recognised = [] }, watch); // 之后改过标签，也还是它
        Assert.Equal((false, true), (place.Recognises(At("Song.mp3")), place.Recognises(At("SONG.mp3"))));
        place.Recognise(Find(At("SONG.mp3")) with { Recognised = [] }, watch);
        Assert.False(place.Recognises(At("SONG.mp3")));
    }

    /// <summary>
    /// 开始监听的时候，系统会把刚建好的再通知一遍，之后接着写、改了属性的也会。它早就在那里，用户移除了它的记录，不管是在通知之前，还是在等写完的那几秒里，都不能又当成新放进来的加回来。
    /// 真的换成了另一个的，不管是盖住它，还是删掉再放进来，都要识别。
    /// </summary>
    /// <param name="notice">
    /// 怎样说的。created 是又新增了一次，renamed 是自己改成了自己，盖住同名的也这样说，要看过才知道是不是另一个。backlog 是刚开始监听、还没有列出里面有什么的时候说的，攒着等列完再处理。
    /// </param>
    /// <param name="isScanned">开始监听之后扫描过一遍，里面的都收下了。平时启动就是这样。</param>
    [Theory]
    [InlineData("created", true, false)]
    [InlineData("created", false, true)]
    [InlineData("renamed", true, true)]
    [InlineData("renamed", false, true)]
    [InlineData("renamed", true, false)]
    [InlineData("backlog", true, false)]
    public async Task RemovedSourceThatIsNoticedAgain_IsNotAddedBack(string notice, bool isRemovedFirst, bool isScanned)
    {
        _storage.IsLooseNoticeSimulated |= notice != "created";
        var path = Write(At("移除的作品.mp3"), "没有识别成");
        var source = await Use<SourceService>().RunAsync(async s => await s.AddMediaSourceAsync(new MediaSource(path) { FileKey = await _storage.SeeAsync(path, default) }));
        Task RemoveAsync() => Use<SourceService>().RunAsync(s => s.RemoveUnidentifiedAsync(source.Id));
        if (notice == "backlog")
        {
            await RemoveAsync();
            _storage.AlterEntries = (_, entries) =>
            {
                if (_storage.AlterEntries != null) _storage.Watcher!.RenameToItself("移除的作品.mp3");
                _storage.AlterEntries = null;
                return entries;
            };
        }
        await StartAsync();
        if (isScanned)
        {
            await ScanAsync();
            await ExecuteQueuedAsync();
        }
        if (notice != "backlog" && isRemovedFirst) await RemoveAsync();
        if (notice == "created") Touch(path);
        if (notice == "renamed") _storage.Watcher!.RenameToItself("移除的作品.mp3");
        await Task.Delay(IsMac ? 1500 : 500); // 通知到了，正在等写完
        if (!isRemovedFirst) await RemoveAsync();
        await Task.Delay(Settled * 2);
        await ExecuteQueuedAsync();
        Assert.Empty(await RowsAsync());
        if (isScanned) File.Delete(path);
        await Task.Delay(IsMac ? 1500 : 500);
        File.Move(Write(Outside + ".mp3", "没有识别成"), path, overwrite: true);
        await UntilAsync(() => QueuedNames().Contains("移除的作品.mp3"));
        await ExecuteQueuedAsync();
        Assert.Equal(["移除的作品.mp3 = "], await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 监视收下过第一个，用户移除了。存储断开的时候换成了第二个，扫描登记了，用户又移除了它。之后又通知了一遍，说的就是刚移除的那一个，不能因为和监视自己收下过的不是同一个就加回来。再换成第三个的才识别。
    /// </summary>
    [Fact]
    public async Task RemovedSourceThatTheMonitorHasNotTaken_IsNotAddedBack()
    {
        Write(At("说明.txt"), "x");
        await StartAsync();
        var path = At("作品.mp3");
        async Task RemoveAsync()
        {
            await ExecuteQueuedAsync();
            var source = await Use<MediaDbContext>().RunAsync(db => db.MediaSources.AsNoTracking().SingleAsync(s => s.FullPath == path));
            await Use<SourceService>().RunAsync(s => s.RemoveUnidentifiedAsync(source.Id));
        }
        Write(path, "第一个");
        await UntilAsync(() => QueuedNames().Contains("作品.mp3"));
        await RemoveAsync();
        _storage.Failing = at => at == Folder ? new IOException("网络断了一下") : null;
        await UntilAsync(() => Monitor.GetStatus(Folder)!.IsRecovering);
        File.Move(Write(Outside + ".mp3", "第二个，长一些"), path, overwrite: true);
        _storage.Failing = null;
        await UntilAsync(() => !Monitor.GetStatus(Folder)!.IsRecovering);
        await ScanAsync();
        await RemoveAsync();
        Touch(path);
        await Task.Delay(Settled * 2);
        await ExecuteQueuedAsync();
        Assert.DoesNotContain("作品.mp3 = ", await RowsAsync());
        File.Move(Write(Outside + ".mp3", "第三个，再长一些"), path, overwrite: true);
        await UntilAsync(() => QueuedNames().Contains("作品.mp3"));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 只改了大小写的是真的改名，不是自己改成了自己。不区分大小写的系统上，两种写法找到的是同一个，macOS 会说成两个新增。记录要跟过去，不能又登记一条。
    /// </summary>
    /// <param name="place">登记的是哪一个，改名之后的。架子自己没有登记过，里面的登记过。</param>
    /// <param name="hasIdentity">有的存储不提供标识。</param>
    [Theory]
    [InlineData("Song.mp3", "SONG.mp3", "SONG.mp3")]
    [InlineData("Song.mp3", "SONG.mp3", "SONG.mp3", false)]
    [InlineData("Shelf", "SHELF", "SHELF/Album")]
    public async Task WorkRenamedInCaseOnly_IsFollowed(string from, string to, string place, bool hasIdentity = true)
    {
        if (!hasIdentity) Mount("none");
        var (path, entry) = (At(place.Replace(to, from).Split('/')), from == "Shelf" ? "/01.mp3" : "");
        Write(path + entry, "歌");
        await ImportAsync(path, "作品");
        await ChooseAsync(1, Path.GetFullPath(path + entry));
        await StartAsync();
        MoveFolder(At(from), At(to));
        await UntilRowsAsync($"{place} = 作品");
        await Task.Delay(Settled * 2);
        Assert.Empty(QueuedNames());
        Assert.Equal([$"{place} = 作品"], await RowsAsync());
        Assert.Equal([$"作品 #1 {place}{entry}"], await LinksAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>只改了大小写，说成了新增，原来的写法有时候也说一遍，有时候不说。编号不变，位置和入口跟过去，不会再识别一遍。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RenameInCaseOnlyReportedAsArrivals_IsFollowed(bool isOldNameSaid)
    {
        _storage.IsSilent = true; // 由测试来说，在每个系统上都一样
        await ImportAsync(Write(At("Song.mp3"), "歌"), "作品");
        await StartAsync();
        MoveFolder(At("Song.mp3"), At("SONG.mp3"));
        if (isOldNameSaid) _storage.Silent!.Create("Song.mp3");
        _storage.Silent!.Create("SONG.mp3");
        await UntilRowsAsync("SONG.mp3 = 作品");
        await Task.Delay(Settled * 2);
        await ExecuteQueuedAsync();
        Assert.Equal(["SONG.mp3 = 作品"], await RowsAsync());
        Assert.Equal(["作品 #1 SONG.mp3"], await LinksAsync());
        Assert.Equal(0, Website.Calls);
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 只改了大小写的，要列一遍文件夹才知道，网络盘可能很久没有答复。系统的回调不能跟着等，不然后面的通知都堵住了。答复之后按先后处理，后来的一条也不丢。
    /// </summary>
    /// <param name="isStuck">一直没有答复，当作断开了，恢复之后整个再对一遍。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RenameInCaseOnlyOnASlowStorage_DoesNotHoldUpOtherNotices(bool isStuck)
    {
        _storage.IsSilent = true;
        await ImportAsync(Write(At("Song.mp3"), "歌"), "作品");
        await StartAsync();
        using var answer = new ManualResetEventSlim();
        var listing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (isStuck) _storage.Hang(Folder);
        else _storage.AlterEntries = (_, entries) =>
        {
            listing.TrySetResult();
            answer.Wait(TimeSpan.FromSeconds(20));
            return entries;
        };
        MoveFolder(At("Song.mp3"), At("SONG.mp3"));
        Write(At("另一首.mp3"), "另一首");
        var watcher = _storage.Silent!;
        await Task.Run(() => watcher.Create("SONG.mp3")).WaitAsync(TimeSpan.FromSeconds(5));
        if (!isStuck) await listing.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Run(() => watcher.Create("另一首.mp3")).WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(300);
        Assert.Equal(["Song.mp3 = 作品"], await RowsAsync());
        if (isStuck) await UntilAsync(() => Monitor.GetStatus(Folder)!.IsRecovering);
        _storage.AlterEntries = null;
        answer.Set();
        _storage.Recover();
        await UntilRowsAsync("SONG.mp3 = 作品");
        await UntilAsync(() => QueuedNames().Contains("另一首.mp3"));
        Assert.Equal(["作品 #1 SONG.mp3"], await LinksAsync());
        Assert.Equal(["另一首.mp3"], QueuedNames());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>同上，等答复的时候存储断开了，露出来的挂载点里也有一个这样写的。排着的通知说的是原来那个文件夹里的，不能拿来改写记录，接回来之后再对。</summary>
    [Fact]
    public async Task FolderReplacedWhileANoticeWaits_DoesNotChangeTheRecords()
    {
        _storage.IsSilent = true;
        await ImportAsync(Write(At("Song.mp3"), "歌"), "作品");
        await StartAsync();
        var before = await ReadSourcesAsync(1);
        using var answer = new ManualResetEventSlim();
        var listing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _storage.AlterEntries = (_, entries) =>
        {
            listing.TrySetResult();
            answer.Wait(TimeSpan.FromSeconds(20));
            return entries;
        };
        MoveFolder(At("Song.mp3"), At("SONG.mp3"));
        _storage.Silent!.Create("SONG.mp3");
        await listing.Task.WaitAsync(TimeSpan.FromSeconds(10));
        MoveFolder(Folder, Outside);
        Write(At("SONG.mp3"), "挂载点里的，不是同一首");
        _storage.AlterEntries = null;
        answer.Set();
        await UntilAsync(() => Monitor.GetStatus(Folder)!.IsRecovering);
        await UntilAsync(() => !Monitor.GetStatus(Folder)!.IsRecovering);
        await Task.Delay(Settled);
        Assert.Equal(before, await ReadSourcesAsync(1));
        MoveFolder(Folder, Folder + "-mount");
        MoveFolder(Outside, Folder);
        await UntilAsync(() => Monitor.GetStatus(Folder)!.IsRecovering);
        await UntilRowsAsync("SONG.mp3 = 作品");
        Assert.Equal([before[0] with { Path = "SONG.mp3", Entry = "SONG.mp3" }], await ReadSourcesAsync(1));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>刚收到改名的通知，还没有轮到，就停止监视、退出程序了。每个系统上都要先做完，等下次启动再对的话，升级之前入库的就认不出来了。</summary>
    /// <param name="isReusable">编号会给别的文件夹用的，一直开着监视的那一个，做完了才能关：做的时候还要看是不是它。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(false, true)]
    public async Task RenameNoticedRightBeforeStopping_IsFinished(bool isLoose, bool isReusable = false)
    {
        (_storage.IsSilent, _storage.HasLooseNotices) = (true, isLoose);
        if (isReusable) _storage.ReusedRoot = Folder;
        await ImportAsync(Write(At("旧名.mp3"), "歌"), "作品");
        await ForgetRecordAsync(1);
        await StartAsync();
        Move((At("旧名.mp3"), At("改名.mp3")), (At("改名.mp3"), At("又改名.mp3")));
        _storage.Silent!.Rename("旧名.mp3", "改名.mp3");
        _storage.Silent.Rename("改名.mp3", "又改名.mp3");
        await Monitor.StopAsync(Folder);
        Assert.Equal(["又改名.mp3 = 作品"], await RowsAsync());
        Assert.NotEqual(false, _storage.Held?.IsReleased);
    }

    /// <summary>
    /// 开始监听的那一下，刚列完里面有什么，早就在那里的架子只改了大小写，说成了两个新增。这时还不知道是哪个文件夹，知道之后再去看，不能当成刚放进来的作品。
    /// </summary>
    [Fact]
    public async Task ShelfRespelledWhileSubscribing_IsNotTakenForANewWork()
    {
        _storage.IsSilent = true;
        Write(At("Shelf", "2024", "某张专辑", "01.mp3"), "架子上的");
        var isChanged = false;
        _storage.AlterEntries = (_, entries) =>
        {
            if (isChanged) return entries;
            isChanged = true;
            var listed = entries.ToArray();
            MoveFolder(At("Shelf"), At("SHELF"));
            _storage.Silent!.Create("Shelf");
            _storage.Silent.Create("SHELF");
            return listed;
        };
        await StartAsync();
        await Task.Delay(Settled * 2);
        Assert.True(isChanged);
        Assert.Empty(QueuedNames());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// macOS 的通知按路径说，存储刚刚断开、还没有发现时，说的可能是露出来的挂载点里的。那里删掉一个和架子同名的，不能记到原来那个文件夹上，不然接回来之后，早就在那里的架子成了刚放进来的。
    /// </summary>
    [Fact]
    public async Task NoticeAboutAnotherFolder_DoesNotMakeTheShelfLookNew()
    {
        _storage.IsSilent = true;
        Write(At("按年份整理", "2024", "某张专辑", "01.mp3"), "架子上的");
        await StartAsync();
        MoveFolder(Folder, Outside);
        Directory.CreateDirectory(Folder);
        _storage.Silent!.Delete("按年份整理");
        await UntilAsync(() => Monitor.GetStatus(Folder)!.IsRecovering);
        await UntilAsync(() => !Monitor.GetStatus(Folder)!.IsRecovering);
        MoveFolder(Folder, Folder + "-mount");
        MoveFolder(Outside, Folder);
        await UntilAsync(() => Monitor.GetStatus(Folder)!.IsRecovering);
        await UntilAsync(() => !Monitor.GetStatus(Folder)!.IsRecovering);
        await Task.Delay(Settled);
        Assert.Empty(QueuedNames());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>日文的浊点可以和前面的字合成一个字符，也可以分开，macOS 上按哪一种都找得到。通知里说的和扫描时列出来的是同一个，只登记一条。</summary>
    [Theory]
    [InlineData("\u30ac\u30fc\u30eb\u30ba.mp3")]
    [InlineData("\u30ab\u3099\u30fc\u30eb\u30b9\u3099.mp3")]
    public async Task NameWithVoicedSoundMarks_IsRegisteredOnce(string name)
    {
        await StartAsync();
        Write(At(name), "歌");
        await UntilAsync(() => QueuedNames().Length > 0);
        await ExecuteQueuedAsync();
        await ScanAsync();
        await ExecuteQueuedAsync();
        Assert.Equal([$"{name} = "], await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>只改了大小写，马上又改了回来。记录还在原来的名字上，也没有多出来一条。</summary>
    /// <param name="isLoose">照 macOS 的样子通知，不然就是现在这个系统的。NTFS 上先说原来的名字没有了，再说改了名。</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WorkRenamedInCaseOnlyAndBack_StaysWhereItWas(bool isLoose)
    {
        if (!isLoose && IsMac) return;
        _storage.HasLooseNotices = isLoose;
        await ImportAsync(Write(At("Song.mp3"), "歌"), "作品");
        await StartAsync();
        _storage.Watcher?.Hold(); // 通知来的时候已经改回来了
        Move((At("Song.mp3"), At("SONG.mp3")), (At("SONG.mp3"), At("Song.mp3")));
        _storage.Watcher?.Continue();
        await Task.Delay(Settled * 2);
        Assert.Empty(QueuedNames());
        Assert.Equal(["Song.mp3 = 作品"], await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 改了大小写又改回来，系统的说法不止一种，由测试来说，在每个系统上都一样。登记过的还是它，不再识别。同样的说法，要是真的换成了另一个，识别一次。
    /// </summary>
    /// <param name="notices">两组新增；Windows 上测出来的那种，中间夹着没有了；改了两次名，NTFS 上每次都先说原来的没有了。</param>
    [Theory]
    [InlineData("arrivals", false)]
    [InlineData("arrivals", true)]
    [InlineData("mixed", false)]
    [InlineData("mixed", true)]
    [InlineData("renames", false)]
    [InlineData("renames", true)]
    [InlineData("renames, gone first", false)]
    [InlineData("renames, gone first", true)]
    public async Task NoticesOfARoundTrip_DoNotIdentifyTheSameWorkAgain(string notices, bool isReplaced)
    {
        (_storage.IsSilent, _storage.HasLooseNotices) = (true, !notices.StartsWith("renames"));
        await ImportAsync(Write(At("Song.mp3"), "歌"), "作品");
        await StartAsync();
        var before = await ReadSourcesAsync(1);
        if (isReplaced) File.Move(Write(Outside + ".mp3", "另一首，长一些"), At("Song.mp3"), overwrite: true);
        else Move((At("Song.mp3"), At("SONG.mp3")), (At("SONG.mp3"), At("Song.mp3")));
        var watcher = _storage.Silent!;
        if (notices.StartsWith("renames"))
        {
            watcher.Rename("Song.mp3", "SONG.mp3", notices.EndsWith("gone first"));
            watcher.Rename("SONG.mp3", "Song.mp3", notices.EndsWith("gone first"));
        }
        else
        {
            if (notices == "mixed") watcher.Delete("Song.mp3");
            watcher.Create("Song.mp3");
            if (notices == "mixed") watcher.Delete("SONG.mp3");
            else watcher.Create("SONG.mp3");
            watcher.Create("SONG.mp3");
            watcher.Create("Song.mp3");
        }
        if (isReplaced) await UntilAsync(() => QueuedNames().Length > 0);
        await Task.Delay(Settled * 2);
        Assert.Equal(isReplaced ? ["Song.mp3"] : [], QueuedNames());
        await ExecuteQueuedAsync();
        Assert.Equal(before, await ReadSourcesAsync(2));
        Assert.Equal(0, Website.Calls);
        await Monitor.StopAsync(Folder);
    }

    /// <summary>刚放进来、还没有登记的只改了大小写。只登记改了之后的那一个。</summary>
    /// <param name="when">
    /// 什么时候改的：正在等它写完，断开的时候放进来、补扫找到之后正在等它写完，写完了正要收下，已经在排队等着识别了，等的时候扫描登记过、用户又移除了。最后一种只有通知准的系统上才有，别的系统上扫描也要等一会儿。
    /// </param>
    /// <param name="isLoose">照 macOS 的样子通知，不然就是现在这个系统的。NTFS 上先说原来的名字没有了，再说改了名。</param>
    [Theory]
    [InlineData("waiting")]
    [InlineData("waiting", false)]
    [InlineData("found")]
    [InlineData("taken")]
    [InlineData("taken", false)]
    [InlineData("queued")]
    [InlineData("queued", false)]
    [InlineData("removed", false)]
    public async Task ArrivalRenamedInCaseOnly_IsRegisteredOnce(string when, bool isLoose = true)
    {
        if (!isLoose && IsMac) return;
        _storage.HasLooseNotices = isLoose;
        await StartAsync();
        var look = when is "taken" or "removed" ? _storage.PauseWhen("SeeAsync", At("Song.mp3")) : null; // 不然电脑慢的时候，扫描、移除完之前它就收下了
        if (when == "found")
        {
            _storage.Hang(Folder);
            await UntilAsync(() => Monitor.GetStatus(Folder)!.IsRecovering);
        }
        Write(At("Song.mp3"), "歌");
        if (when == "found")
        {
            _storage.Recover();
            await UntilAsync(() => !Monitor.GetStatus(Folder)!.IsRecovering);
        }
        if (look != null) await look.Reached;
        if (when == "queued") await UntilAsync(() => QueuedNames().Contains("Song.mp3"));
        if (when == "removed")
        {
            await ScanAsync();
            await ExecuteQueuedAsync();
            await Use<SourceService>().RunAsync(async s => { await s.RemoveUnidentifiedAsync((await s.GetUnidentifiedAsync()).Single().Id); return true; });
        }
        MoveFolder(At("Song.mp3"), At("SONG.mp3"));
        if (look != null) await Task.Delay(IsMac ? 1500 : 500); // 改名的通知到了
        look?.Continue();
        await UntilAsync(() => QueuedNames().Contains("SONG.mp3"));
        await Task.Delay(Settled);
        Assert.Equal(when == "queued", QueuedNames().Contains("Song.mp3"));
        await ExecuteQueuedAsync();
        Assert.Equal(["SONG.mp3 = "], await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>扫描列出来的已经是新的名字，改名的通知还没有到，或者没有说全。等记录跟过来，不能把新的名字当作另一个去识别。</summary>
    [Theory]
    [InlineData("旧的名字.mp3", "新的名字.mp3")]
    [InlineData("旧的名字.mp3", "新的名字.mp3", true)]
    [InlineData("Song.mp3", "SONG.mp3")]
    public async Task RenameNoticedAfterTheScanListedTheFolder_IsFollowed(string from, string to, bool isHalf = false)
    {
        await StageAsync(Write(At(from), "歌"), "作品");
        await StartAsync();
        _storage.Watcher?.Hold();
        if (isHalf) MoveFolder(At(from), Outside + ".mp3");
        MoveFolder(isHalf ? Outside + ".mp3" : At(from), At(to));
        // 例行扫描，开始之前不会把记录再对一遍
        var scan = new BatchSourceIdentificationTask(Root.GetRequiredService<IServiceScopeFactory>(), Folder, new IdentificationOptions(), maxDepth: 0) { SkipKnownUnmatched = true };
        var listing = scan.CreateChildTasksAsync();
        await Task.Delay(500);
        _storage.Watcher?.Continue();
        foreach (var task in await listing) await Root.GetRequiredService<UnifiedTaskService>().ExecuteTaskImmediatelyAsync(task);
        await UntilRowsAsync($"{to} = 作品");
        await Monitor.StopAsync(Folder);
    }

    /// <summary>刚放进来、还没有登记的删掉了，又放进来一个只有大小写不一样的。原来的写法也找得到，可是已经没有这一个了，只登记现在的。</summary>
    [Fact]
    public async Task ArrivalReplacedInAnotherCase_IsRegisteredOnce()
    {
        await StartAsync();
        Write(At("Song.mp3"), "歌");
        await Task.Delay(IsMac ? 1500 : 500); // 通知到了，正在等写完
        MoveFolder(At("Song.mp3"), Outside + ".mp3"); // 删到了回收站里
        Write(At("SONG.mp3"), "另一首");
        await UntilAsync(() => QueuedNames().Contains("SONG.mp3"));
        await Task.Delay(Settled);
        Assert.Equal(["SONG.mp3"], QueuedNames());
        await ExecuteQueuedAsync();
        Assert.Equal(["SONG.mp3 = "], await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>上次没能识别的那一个删掉了，又放进来一个只有大小写不一样的。再试的时候原来的写法也找得到，那是另一个，不能把它的结果记在原来的上面。</summary>
    [Fact]
    public async Task FailedSourceReplacedInAnotherCase_DoesNotTakeItsResult()
    {
        var path = Write(At("Song.mp3"), "歌");
        var seen = await _storage.SeeAsync(path, default);
        if (!FileIdentity.IsProof(SeenFile.ReadIdentity(seen))) return;
        var failed = await Use<SourceService>().RunAsync(s => s.AddMediaSourceAsync(new MediaSource(path) { FileKey = seen, SiteFailures = [SiteFailure.Storage] }));
        Write(At("另一首.mp3"), "另一首"); // 编号不会正好用回原来的
        File.Delete(path);
        File.Move(At("另一首.mp3"), At("SONG.mp3"));
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("作品", "1"));
        Assert.NotNull(await Use<FilesService>().RunAsync(s => s.IdentifyDiscoveredAsync(path, new IdentificationOptions(), 0, failed)));
        Assert.NotNull(await Use<FilesService>().RunAsync(s => s.IdentifyDiscoveredAsync(At("SONG.mp3"), new IdentificationOptions(), 0)));
        await ExecuteQueuedAsync();
        await UntilRowsAsync("SONG.mp3 = 作品", "Song.mp3 = ");
    }

    /// <summary>区分大小写的系统上，只有大小写不一样的是两个文件。放进来第二个，不是第一个改了名。</summary>
    [Fact]
    public async Task AnotherNameDifferingInCaseOnly_IsAnotherWork()
    {
        var path = Write(At("Song.mp3"), "歌");
        if (File.Exists(At("SONG.mp3"))) return;
        await ImportAsync(path, "作品");
        await StartAsync();
        Write(At("SONG.mp3"), "另一首");
        await UntilAsync(() => QueuedNames().Contains("SONG.mp3"));
        Assert.True(Monitor.FindWatched(Folder)!.IsSeen(path));
        await ExecuteQueuedAsync();
        Assert.Equal(["SONG.mp3 = ", "Song.mp3 = 作品"], await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 上次存储没有答复、没能识别的，又通知了一遍就再试一次。提交之前还要看一眼磁盘，用户正好在这时移除了它。说的还是原来那一个，不能又加回来。之后真的换成了另一个的要识别。
    /// </summary>
    [Fact]
    public async Task SourceRemovedWhileItIsLookedAtAgain_IsNotAddedBack()
    {
        _storage.IsLooseNoticeSimulated = true; // macOS 不一定会再说一次，由测试来说
        var path = Write(At("移除的作品.mp3"), "没有识别成");
        var source = await Use<SourceService>().RunAsync(s => s.AddMediaSourceAsync(new MediaSource(path) { SiteFailures = [SiteFailure.Storage] }));
        await StartAsync();
        var look = _storage.PauseWhen("SeeAsync", path);
        Touch(path);
        await look.Reached;
        await Use<SourceService>().RunAsync(s => s.RemoveUnidentifiedAsync(source.Id));
        look.Continue();
        await Task.Delay(Settled);
        await ExecuteQueuedAsync();
        Assert.Empty(await RowsAsync());
        File.Move(Write(Outside + ".mp3", "另一个"), path, overwrite: true);
        await UntilAsync(() => QueuedNames().Contains("移除的作品.mp3"));
        await ExecuteQueuedAsync();
        Assert.Equal(["移除的作品.mp3 = "], await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>开始监听的时候就在那里，扫描已经给它排了队，还没有轮到，系统又通知了一遍。不用再排一次：站点只查一遍，来源只有一条，候选也只有一个。</summary>
    /// <param name="isNew">刚加进监视列表，里面的都还没有看过。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkQueuedByTheScan_IsNotQueuedAgainWhenItIsNoticed(bool isNew)
    {
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("作品", "1"));
        var path = Write(At("作品.mp3"), "早就在那里");
        await StartAsync(isNew);
        await ScanAsync();
        Touch(path);
        await Task.Delay(Settled * 2);
        Assert.Empty(QueuedNames());
        await ExecuteQueuedAsync();
        Assert.Equal(1, Website.Calls);
        Assert.Equal(["作品.mp3 = 作品"], await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 刚放进来还没有写完，扫描先收下了，正在问站点。监视等它写完之后照样再识别一次，两个任务碰到一起：站点只问一遍，来源和作品只有一个，记下的是写完之后的。
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WorkBeingIdentifiedForTheScan_IsTakenByTheMonitorToo(bool autoAdd)
    {
        var site = HoldSite(_ => AudioWork("作品", "1"));
        await StartAsync();
        var path = Write(At("作品.mp3"), "写了一半");
        Task identifying;
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None)) // 一直开着写。机器很忙的时候扫描要好几秒，监视不能先当作写完了
        {
            await ScanAsync(autoAdd);
            identifying = ExecuteQueuedAsync();
            await site.UntilAskedAsync();
        }
        WriteMore(path, "，又接着写完了");
        await UntilAsync(() => Monitor.GetStatus(Folder)!.ProcessedCount == 1);
        Assert.Equal(["作品.mp3"], QueuedNames());
        var again = ExecuteQueuedAsync();
        await Task.Delay(500);
        Assert.False(again.IsCompleted);
        site.Answer();
        await Task.WhenAll(identifying, again);
        Assert.Equal(1, Website.Calls);
        Assert.Equal(["作品.mp3 = 作品"], await RowsAsync());
        var source = await Use<MediaDbContext>().RunAsync(db => db.MediaSources.AsNoTracking().Include(s => s.MediaBase).SingleAsync());
        Assert.True(SeenFile.HasSameContent(source.FileKey, path));
        Assert.Equal(autoAdd ? new FileInfo(path).Length : null, source.MediaBase?.Size);
        await Monitor.StopAsync(Folder);
    }

    /// <summary>开始监听的时候已经入库了，还在接着写。写完之后又通知了一遍，不用再识别，只把记下的换成写完之后的。盖上来的是另一个，识别一遍也不动它的记录。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ImportedWorkThatIsNoticedAgain_IsNotIdentifiedAgain(bool isSame)
    {
        _storage.IsLooseNoticeSimulated |= isSame; // macOS 不一定会再说一次，由测试来说
        var path = Write(At("入库的作品.mp3"), "写了一半");
        await ImportAsync(path, "作品");
        await StartAsync();
        if (isSame) WriteMore(path, "，又接着写完了");
        else File.Move(Write(Outside + ".mp3", "写了一半，又接着写完了"), path, overwrite: true);
        Task<string?> ReadAsync() => Use<MediaDbContext>().RunAsync(db => db.MediaSources.Where(s => s.FullPath == path).Select(s => s.FileKey).SingleAsync());
        if (isSame) await UntilAsync(async () => SeenFile.HasSameContent(await ReadAsync(), path));
        else
        {
            await UntilAsync(() => QueuedNames().Contains("入库的作品.mp3"));
            await ExecuteQueuedAsync();
        }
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
            await UntilAsync(async () =>
            {
                var isQueued = QueuedNames().Contains("作品 新名字");
                var isFollowed = (await RowsAsync()).SequenceEqual(["作品 新名字 = 作品"]);
                Assert.True(isFollowed || !isQueued); // 提交的时候记录已经跟过来了
                return isFollowed;
            });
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

    /// <summary>
    /// 专辑改了名，系统只说了一半，要安静几秒才核对，记录才跟过来。用户这时识别、添加里面登记过的那一首，也等核对完，用的就是原来那一条，不能又登记一条。
    /// </summary>
    [Theory]
    [InlineData("preview")]
    [InlineData("manual")]
    [InlineData("queue")]
    public async Task RegisteredSongPickedBeforeTheCheck_IsNotRegisteredAgain(string how)
    {
        Write(At("专辑", "01.mp3"), "专辑里的");
        Write(At("专辑", "02.mp3"), "单独登记过的");
        Write(At("别的.mp3"), "早就在那里的");
        await ImportAsync(At("专辑"), "专辑");
        await ImportAsync(At("专辑", "02.mp3"), "单曲");
        await StartAsync();
        MoveFolder(At("专辑"), Outside); // 绕到外面，收到的就只有一半
        MoveFolder(Outside, At("B"));
        await Task.Delay(IsMac ? 2000 : 700); // 通知已经收到了
        await Use<FilesService>().RunAsync(s => s.BeginManualAddAsync(At("别的.mp3")));
        Assert.False(Use<SourceService>().RunAsync(s => Monitor.WaitUntilCheckedAsync(At("B", "02.mp3"), s, default)).IsCompleted); // 没有提到过的没有等
        await Use<FilesService>().RunAsync(async s =>
        {
            if (how == "preview") Assert.Equal("单曲", (await s.IdentifyForPreviewAsync(At("B", "02.mp3"), new IdentificationOptions())).Media?.Title);
            else if (how == "manual") Assert.Equal(2, (await s.BeginManualAddAsync(At("B", "02.mp3"))).ExistingMediaId);
            else await s.IdentifySingleMedia(At("B", "02.mp3"));
            return true;
        });
        await ExecuteQueuedAsync();
        await UntilRowsAsync("B = 专辑", "B/02.mp3 = 单曲");
        await Monitor.StopAsync(Folder);
    }

    /// <summary>改了名马上加入队列，通知还在路上，零点几秒之后才到。先等它一下，不能在核对之前就把新的名字登记成另一条。</summary>
    [Fact]
    public async Task WorkQueuedBeforeTheNoticeArrives_IsNotRegisteredAgain()
    {
        if (!_storage.IsLooseNoticeSimulated) return; // 真的通知什么时候到，由系统决定
        await ImportAsync(Path.GetDirectoryName(Write(At("专辑", "01.mp3"), "专辑里的"))!, "专辑");
        await StartAsync();
        await Task.Delay(1500);
        _storage.Watcher!.Hold();
        MoveFolder(At("专辑"), At("B"));
        var identifying = Task.Run(async () =>
        {
            await Use<FilesService>().RunAsync(s => s.IdentifySingleMedia(At("B")));
            await ExecuteQueuedAsync(); // 加入队列之后马上就轮到
        });
        await Task.Delay(500);
        _storage.Watcher!.Continue();
        await identifying;
        await UntilRowsAsync("B = 专辑");
        await Monitor.StopAsync(Folder);
    }
}
