using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Configs;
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

    /// <summary>标识证明得了是哪个文件夹。FAT 和 exFAT 不行，那里通知来得晚、里面又另存过的，留在原处。</summary>
    private bool CanProve => FileIdentity.IsProof(FileIdentity.Read(Folder));

    /// <summary>通知由测试来说，在每个系统上都一样。一秒看一次有没有没有通知的变化。</summary>
    private void BeSilent()
    {
        (_storage.IsSilent, _storage.CheckInterval) = (true, TimeSpan.FromSeconds(1));
        PretendTheyAreOld();
    }

    /// <summary>等到看得出现在的这些都还叫原来的名字：过了一秒之后又看过一遍，见 <see cref="Watch.QuietAt"/>。系统的索引刚存好的时候可能也会碰它一下。</summary>
    private async Task UntilQuietAsync()
    {
        await Task.Delay(1500);
        var checks = _storage.Checks;
        await UntilAsync(() => _storage.Checks >= checks + 2); // 第二遍开始了，前一遍就看完了
    }

    /// <summary>登记一张专辑、里面单独登记的一首歌，和旁边的另一首，开始监视。</summary>
    /// <param name="saved">里面那一首什么时候另存过标签：登记专辑之前（专辑记着的已经是它现在的样子），开始监视之前，或者之后。专辑的修改时间早一些，不是刚刚才存的。</param>
    private async Task PrepareAlbumAsync(string saved)
    {
        BeSilent();
        Write(At("专辑", "01.mp3"), "专辑里最大的一首");
        await ImportAsync(Write(At("专辑", "02.mp3"), "单曲"), "单曲");
        if (saved == "before the album") Save();
        await ImportAsync(At("专辑"), "专辑");
        await ImportAsync(Write(At("作品.mp3"), "作品"), "作品");
        if (saved == "before") Save();
        await StartAsync();
        if (saved == "after") Save();
        await UntilQuietAsync();

        void Save()
        {
            File.Move(At("专辑", "02.mp3"), At("专辑", "02.mp3.bak")); // 原来的留作备份，编号不会马上给新的用
            Write(At("专辑", "02.mp3"), "单曲，改过标签");
            Directory.SetLastWriteTimeUtc(At("专辑"), DateTime.UtcNow.AddHours(-1));
        }
    }

    /// <summary>
    /// 接连改了两个名字，第二次的通知晚了几秒才到，照例再核对的那一遍先看到了。里面单独登记的那一首另存过标签，照标识认不出来，也要和专辑一起跟过去，和通知先到的一样，之后通知到了也不变。正在核对的时候到的也是。
    /// 再扫描一遍，都还是原来的那一条，没有多出来，也打得开。
    /// </summary>
    [Theory]
    [InlineData("before the album", "check first")]
    [InlineData("before", "check first")]
    [InlineData("before", "during the check")]
    [InlineData("before", "notice first")]
    [InlineData("after", "check first")]
    [InlineData("after", "during the check")]
    [InlineData("after", "notice first")]
    public async Task RenameNoticedAfterTheCheck_TakesWhatWasSavedAgain(string saved, string order)
    {
        if (!CanProve) return;
        await PrepareAlbumAsync(saved);
        MoveFolder(At("作品.mp3"), At("改过的名字.mp3"));
        MoveFolder(At("专辑"), At("专辑 改名"));
        _storage.Silent!.Rename("作品.mp3", "改过的名字.mp3");
        if (order != "notice first") await UntilRowsAsync("专辑 = 专辑", "专辑/02.mp3 = 单曲", "改过的名字.mp3 = 作品");
        if (order == "during the check") // 专辑正要跟过去的时候，通知到了
            _beforeWriting = () =>
            {
                _storage.Silent.Rename("专辑", "专辑 改名");
                return Task.CompletedTask;
            };
        else
        {
            if (order == "check first") await UntilRowsAsync("专辑 改名 = 专辑", "专辑 改名/02.mp3 = 单曲", "改过的名字.mp3 = 作品");
            _storage.Silent.Rename("专辑", "专辑 改名");
        }
        await UntilRowsAsync("专辑 改名 = 专辑", "专辑 改名/02.mp3 = 单曲", "改过的名字.mp3 = 作品");
        await Task.Delay(500); // 通知说的那次改名处理完了
        await Monitor.AlignAsync(Folder, again: true, default);
        await ScanAllAsync();
        Assert.Equal(["专辑 改名 = 专辑", "专辑 改名/02.mp3 = 单曲", "改过的名字.mp3 = 作品"], await RowsAsync());
        foreach (var (id, path) in new[] { (1, At("专辑 改名", "02.mp3")), (2, null), (3, At("改过的名字.mp3")) }) // 专辑没有选过入口，打开的是文件夹
            Assert.Equal((path, null), await CheckEntryAsync(id));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>同上，两张专辑互换了名字，里面单独登记的都另存过标签，曲目的名字一样、不一样的都是：各自跟着自己的那一张，不能留在、跑到另一张里。</summary>
    [Theory]
    [InlineData("02.mp3")]
    [InlineData("03.mp3")]
    public async Task SwapNoticedAfterTheCheck_KeepsWhatWasSavedAgainWithItsAlbum(string other)
    {
        if (!CanProve) return;
        BeSilent();
        Write(At("说明.txt"), "这里还有别的");
        foreach (var (name, track) in new[] { ("甲", "02.mp3"), ("乙", other) })
        {
            Write(At(name, "01.mp3"), $"{name}里最大的一首，很长很长");
            await ImportAsync(Write(At(name, track), $"{name}的单曲"), $"{name}的单曲");
            await ImportAsync(At(name), name);
        }
        await StartAsync();
        foreach (var (name, track) in new[] { ("甲", "02.mp3"), ("乙", other) })
        {
            File.Move(At(name, track), $"{Outside}-{name}.mp3");
            Write(At(name, track), $"{name}的单曲，改过标签");
            Directory.SetLastWriteTimeUtc(At(name), DateTime.UtcNow.AddHours(-1));
        }
        await UntilQuietAsync();
        var steps = new[] { ("甲", "临时"), ("乙", "甲"), ("临时", "乙") };
        foreach (var (from, to) in steps) MoveFolder(At(from), At(to));
        await Monitor.AlignAsync(Folder, again: true, default);
        var expected = new[] { "乙 = 甲", "乙/02.mp3 = 甲的单曲", "甲 = 乙", $"甲/{other} = 乙的单曲" };
        Assert.Equal(expected.Order(StringComparer.Ordinal), (await RowsAsync()).Order(StringComparer.Ordinal));
        foreach (var (from, to) in steps) _storage.Silent!.Rename(from, to);
        await Task.Delay(1500);
        await Monitor.AlignAsync(Folder, again: true, default);
        Assert.Equal(expected.Order(StringComparer.Ordinal), (await RowsAsync()).Order(StringComparer.Ordinal));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 同上，那里的是改名之后才换上的另一首，叫一样的名字：不能跟过去。修改时间很早的、之后又改过文件夹的权限、把文件夹的时间改了回去的也是，旁边的过一会儿又改过别的也一样。
    /// </summary>
    /// <param name="how">written 是新写的，moved in 是从别处挪进来的旧文件，linked 是链接到别处的旧文件。</param>
    [Theory]
    [InlineData("before", "written")]
    [InlineData("before", "moved in")]
    [InlineData("before", "linked")]
    [InlineData("after", "written")]
    [InlineData("after", "moved in")]
    public async Task SongPutInAfterALateRename_DoesNotTakeTheRecord(string saved, string how)
    {
        if (!CanProve || how == "linked" && OperatingSystem.IsWindows()) return; // Windows 上没有开发者模式的不能建链接
        var other = Write(Outside + "-另一首.mp3", "完全不同的另一首");
        File.SetLastWriteTimeUtc(other, DateTime.UtcNow.AddDays(-1));
        await PrepareAlbumAsync(saved);
        MoveFolder(At("作品.mp3"), At("改过的名字.mp3"));
        MoveFolder(At("专辑"), At("专辑 改名"));
        File.Move(At("专辑 改名", "02.mp3"), Outside + "-换下来的.mp3");
        if (how == "moved in") File.Move(other, At("专辑 改名", "02.mp3"));
        else if (how == "linked") File.CreateSymbolicLink(At("专辑 改名", "02.mp3"), other);
        else Write(At("专辑 改名", "02.mp3"), "完全不同的另一首");
        Directory.SetLastWriteTimeUtc(At("专辑 改名"), DateTime.UtcNow.AddHours(-1));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(At("专辑 改名"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        _storage.Silent!.Rename("作品.mp3", "改过的名字.mp3");
        await UntilRowsAsync("专辑 改名 = 专辑", "专辑/02.mp3 = 单曲", "改过的名字.mp3 = 作品");
        Directory.SetLastWriteTimeUtc(Folder, DateTime.UtcNow.AddSeconds(8)); // 旁边的又改过别的
        _storage.Silent.Rename("专辑", "专辑 改名");
        await Task.Delay(2000);
        await Monitor.AlignAsync(Folder, again: true, default);
        Assert.Equal(["专辑 改名 = 专辑", "专辑/02.mp3 = 单曲", "改过的名字.mp3 = 作品"], await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>同上，改名之前，那里早就换成了另外收藏着的一首，是从外面挪进来的：标识说得清它是谁的，原来的那一条不能跟到它上面。</summary>
    /// <param name="isKept">原来的那一个还留在专辑里，叫别的名字。</param>
    /// <param name="where">换上来的登记在哪里：旁边，不在监视的文件夹里，或者是另一张专辑里的一首，登记的是那张专辑。</param>
    [Theory]
    [InlineData("check first", true, "beside")]
    [InlineData("check first", false, "beside")]
    [InlineData("check first", false, "elsewhere")]
    [InlineData("check first", false, "in an album")]
    [InlineData("notice first", true, "beside")]
    public async Task AnotherFavouritePutInItsPlace_IsNotTakenByALateRename(string order, bool isKept, string where)
    {
        if (!CanProve) return;
        await PrepareAlbumAsync("before");
        if (!isKept) File.Move(At("专辑", "02.mp3.bak"), Outside + "-原来的.mp3");
        var other = Write(where == "beside" ? At("别的.mp3") : where == "elsewhere" ? Outside + "-别的.mp3" : At("另一张", "05.mp3"), "另外收藏的一首");
        if (where == "in an album") Write(At("另一张", "01.mp3"), "另一张里最大的一首，长得多");
        await ImportAsync(where == "in an album" ? At("另一张") : other, "别的");
        File.Move(At("专辑", "02.mp3"), Outside + "-换下来的.mp3");
        File.Move(other, At("专辑", "02.mp3"));
        Directory.SetLastWriteTimeUtc(At("专辑"), DateTime.UtcNow.AddHours(-1));
        if (where == "beside") _storage.Silent!.Delete("别的.mp3");
        await UntilQuietAsync();
        MoveFolder(At("专辑"), At("专辑 改名"));
        if (order == "check first") await UntilAsync(async () => (await RowsAsync()).Contains("专辑 改名 = 专辑"));
        _storage.Silent!.Rename("专辑", "专辑 改名");
        await Task.Delay(2000);
        await Monitor.AlignAsync(Folder, again: true, default);
        Assert.Contains("专辑 改名 = 专辑", await RowsAsync());
        Assert.DoesNotContain("专辑 改名/02.mp3 = 单曲", await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>同上，改名之前，整张专辑早就换成了另一张，文件夹还是那一个：专辑看出是另一张，留在原处，里面单独登记的也留下，不能自己跟到另一张的歌上。</summary>
    [Fact]
    public async Task AlbumReplacedBeforeALateRename_LeavesItsSongBehindToo()
    {
        if (!CanProve) return;
        await PrepareAlbumAsync("before");
        foreach (var song in new[] { "01.mp3", "02.mp3", "02.mp3.bak" }) File.Move(At("专辑", song), $"{Outside}-{song}");
        Write(At("专辑", "01.mp3"), "另一张专辑里最大的一首，长得多");
        Write(At("专辑", "02.mp3"), "另一张专辑里的一首");
        Directory.SetLastWriteTimeUtc(At("专辑"), DateTime.UtcNow.AddHours(-1));
        await UntilQuietAsync();
        MoveFolder(At("专辑"), At("专辑 改名"));
        await Monitor.AlignAsync(Folder, again: true, default);
        Assert.Equal(["专辑 = 专辑", "专辑/02.mp3 = 单曲", "作品.mp3 = 作品"], await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 专辑放在架子里，里面单独登记的那一首另存过标签。架子改了名、通知来得晚的，都跟着架子走。架子里面的专辑改了名，系统不会通知，不知道是什么时候改的，那一首可能是之后才放进来的，只有专辑跟过去。
    /// </summary>
    [Theory]
    [InlineData("shelf")]
    [InlineData("shelf, only the song registered")]
    [InlineData("album")]
    [InlineData("album, song replaced")]
    public async Task AlbumOnAShelf_TakesItsSongOnlyWithTheShelf(string what)
    {
        if (!CanProve) return;
        BeSilent();
        Write(At("架子", "专辑", "01.mp3"), "专辑里最大的一首");
        await ImportAsync(Write(At("架子", "专辑", "02.mp3"), "单曲"), "单曲");
        if (!what.EndsWith("registered")) await ImportAsync(At("架子", "专辑"), "专辑");
        void Save(string folder, string text)
        {
            File.Move(Path.Combine(folder, "02.mp3"), $"{Outside}-{text}.mp3");
            Write(Path.Combine(folder, "02.mp3"), text);
            Directory.SetLastWriteTimeUtc(folder, DateTime.UtcNow.AddHours(-1)); // 不是刚刚才存的
        }
        Save(At("架子", "专辑"), "单曲，改过标签");
        await StartAsync();
        await UntilQuietAsync();
        if (what.StartsWith("shelf")) MoveFolder(At("架子"), At("架子 改名"));
        else MoveFolder(At("架子", "专辑"), At("架子", "专辑 改名"));
        if (what.EndsWith("replaced")) Save(At("架子", "专辑 改名"), "完全不同的另一首");
        await UntilQuietAsync();
        string[] Rows(string album, string song) => [.. what.EndsWith("registered") ? Array.Empty<string>() : [$"{album} = 专辑"], $"{song}/02.mp3 = 单曲"];
        var album = what.StartsWith("shelf") ? "架子 改名/专辑" : "架子/专辑 改名";
        await Monitor.AlignAsync(Folder, again: true, default);
        Assert.Equal(Rows(album, "架子/专辑"), await RowsAsync()); // 专辑认得出来，先走了。另存过标签的那一首要等通知
        if (what.StartsWith("shelf"))
        {
            _storage.Silent!.Rename("架子", "架子 改名");
            await Task.Delay(1500);
            await Monitor.AlignAsync(Folder, again: true, default);
            Assert.Equal(Rows(album, album), await RowsAsync());
        }
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 两碟装在一个盒子里，都登记过，里面单独登记的也都另存过标签。两碟互换了名字，系统不通知里面的，程序没有开着时放在外面的也一样：单曲留在原处就指着另一碟的那一首了，都跟着自己的那一碟走。
    /// 盒子也改了名的，先找到盒子，再到它里面找，通知来得晚也一样。
    /// </summary>
    [Theory]
    [InlineData("discs")]
    [InlineData("discs, then the box")]
    [InlineData("the box, then discs")]
    [InlineData("discs while closed")]
    [InlineData("albums while closed")]
    public async Task SwappedDiscs_KeepTheirOwnSongs(string what)
    {
        if (!CanProve) return;
        BeSilent();
        var box = what.StartsWith("albums") ? Folder : At("盒");
        Write(Path.Combine(box, "说明.mp3"), "盒子里最大的一首，长得多");
        foreach (var disc in new[] { "甲", "乙" })
        {
            Write(Path.Combine(box, disc, "01.mp3"), $"{disc}里最大的一首");
            await ImportAsync(Write(Path.Combine(box, disc, "02.mp3"), disc), $"{disc}的单曲");
            await ImportAsync(Path.Combine(box, disc), disc);
            File.Move(Path.Combine(box, disc, "02.mp3"), $"{Outside}-{disc}.mp3");
            Write(Path.Combine(box, disc, "02.mp3"), $"{disc}，改过标签");
        }
        if (box != Folder) await ImportAsync(box, "盒");
        var isClosed = what.EndsWith("closed");
        if (!isClosed)
        {
            await StartAsync();
            await UntilQuietAsync();
        }
        await Task.Delay(1500); // 存完过了一会儿才换的
        if (what.StartsWith("the box")) MoveFolder(box, box += " 改名");
        foreach (var (from, to) in new[] { ("甲", "临时"), ("乙", "甲"), ("临时", "乙") }) MoveFolder(Path.Combine(box, from), Path.Combine(box, to));
        if (what.EndsWith("the box")) MoveFolder(box, box += " 改名");
        if (isClosed) await StartAsync();
        await Monitor.AlignAsync(Folder, again: true, default);
        string Row(string place, string title) => $"{Path.GetRelativePath(Folder, Path.Combine(box, place)).Replace(Path.DirectorySeparatorChar, '/')} = {title}";
        var expected = new[] { Row("乙", "甲"), Row("乙/02.mp3", "甲的单曲"), Row("甲", "乙"), Row("甲/02.mp3", "乙的单曲") }.Concat(box == Folder ? [] : [Row("", "盒")]).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(expected, (await RowsAsync()).Order(StringComparer.Ordinal));
        if (box.EndsWith("改名")) _storage.Silent!.Rename("盒", "盒 改名"); // 通知这时才到
        await Task.Delay(1500);
        await Monitor.AlignAsync(Folder, again: true, default);
        Assert.Equal(expected, (await RowsAsync()).Order(StringComparer.Ordinal));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 通知来得晚，到的时候还没有核对过，里面的歌、改了名的那一首已经换成了另一首，过了一会儿旁边又放进来别的：上一级文件夹是刚刚才变的，说明不了那一首是改名之前就在的，不能跟过去。
    /// 早就另存过标签、改名之后没有动过的照常一起走。
    /// </summary>
    /// <param name="beside">旁边又放进来的：unrelated 是原来的名字上的另一个文件夹，file 是一首别的歌。</param>
    [Theory]
    [InlineData("album", "unrelated", true)]
    [InlineData("album", "file", true)]
    [InlineData("album", "file", false)]
    [InlineData("song", "file", true)]
    [InlineData("song", "file", false)]
    public async Task SongReplacedBeforeALateNotice_IsNotTakenByIt(string what, string beside, bool isReplaced)
    {
        if (!CanProve || what == "song" && isReplaced && OperatingSystem.IsWindows()) return; // NTFS 上刚空出来的名字马上再用，新文件沿用原来的创建时间
        BeSilent();
        (_storage.CheckInterval, _storage.Alter) = (TimeSpan.FromMinutes(5), null); // 要看真的是什么时候建的
        var (from, to) = what == "album" ? ("专辑", "专辑 改名") : ("单曲.mp3", "改了名.mp3");
        string Song(string name) => what == "album" ? At(name, "02.mp3") : At(name);
        if (what == "album") Write(At("专辑", "01.mp3"), "专辑里最大的一首");
        await ImportAsync(Write(Song(from), "单曲"), "单曲");
        if (what == "album") await ImportAsync(At(from), "专辑");
        await StartAsync();
        if (!isReplaced)
        {
            Retag(Song(from));
            await Task.Delay(4000); // 先后差不到三秒的分不清
        }
        MoveFolder(At(from), At(to));
        await Task.Delay(100);
        if (isReplaced)
        {
            File.Move(Song(to), Outside + "-换下来的.mp3");
            Write(Song(to), "完全不同的另一首");
        }
        await Task.Delay(4000);
        if (beside == "file") Write(At("后来的.mp3"), "旁边又放进来一首");
        else Write(Song(from), "又是完全不同的第三首，长一些");
        _storage.Silent!.Rename(from, to);
        var place = Path.GetRelativePath(Folder, Song(isReplaced ? from : to)).Replace(Path.DirectorySeparatorChar, '/');
        string[] expected = what == "album" ? [$"{to} = 专辑", $"{place} = 单曲"] : [$"{place} = 单曲"];
        bool HasArrived(string[] rows) => expected.All(rows.Contains);
        if (!isReplaced || what == "album") await UntilAsync(async () => HasArrived(await RowsAsync()));
        await Task.Delay(1500);
        Assert.True(HasArrived(await RowsAsync()), string.Join("，", await RowsAsync()));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 程序开着的时候专辑改了名，改完名里面那一首马上换成了另一首。记录留在原处，之后不管核对多少遍，都不能再跟到后来换上的那一首上，打开的时候说明专辑现在在哪里。
    /// 新的名字上登记着早就删掉了的旧版，专辑自己一直跟不过去，等用户移除了旧版才跟过去的也一样。
    /// </summary>
    /// <param name="notice">换的时候通知还没有到、刚刚到，或者一直没有通知。</param>
    /// <param name="taken">旧版什么时候移除的：处理完通知、还没有核对过，或者核对过几遍之后。没有旧版时为空。</param>
    [Theory]
    [InlineData("late", true)]
    [InlineData("late", false)]
    [InlineData("first", true)]
    [InlineData("first", false)]
    [InlineData("never", true)]
    [InlineData("never", false)]
    [InlineData("late", true, "before the check")]
    [InlineData("late", true, "after the checks")]
    public async Task SongReplacedAfterTheRename_IsNeverFollowed(string notice, bool isAlbumRegistered, string taken = "")
    {
        if (!CanProve) return;
        BeSilent();
        var isNameTaken = taken != "";
        if (isNameTaken)
        {
            Write(At("专辑 改名", "01.mp3"), "旧版");
            await ImportAsync(At("专辑 改名"), "旧版");
            DeleteFolder(At("专辑 改名"));
        }
        Write(At("专辑", "01.mp3"), "专辑里最大的一首");
        await ImportAsync(Write(At("专辑", "02.mp3"), "单曲"), "单曲");
        if (isAlbumRegistered) await ImportAsync(At("专辑"), "专辑");
        await StartAsync();
        await UntilQuietAsync();
        MoveFolder(At("专辑"), At("专辑 改名"));
        if (notice == "first") _storage.Silent!.Rename("专辑", "专辑 改名");
        File.Move(At("专辑 改名", "02.mp3"), $"{Outside}-换下来的.mp3");
        Write(At("专辑 改名", "02.mp3"), "完全不同的另一首");
        if (notice == "late") _storage.Silent!.Rename("专辑", "专辑 改名");
        if (taken == "before the check")
        {
            await Task.Delay(500); // 通知还没有处理完的，结果也一样
            await RemoveOldAsync();
        }
        for (var i = 0; i < 3; i++)
        {
            await UntilQuietAsync();
            await Monitor.AlignAsync(Folder, again: true, default);
            var rows = await RowsAsync();
            Assert.Contains("专辑/02.mp3 = 单曲", rows);
            if (isAlbumRegistered) Assert.Contains(taken == "after the checks" ? "专辑 = 专辑" : "专辑 改名 = 专辑", rows);
        }
        Assert.Equal((null, new Occupant("", Place: At("专辑 改名"), IsAstray: true, IsGone: true).Describe()), await CheckEntryAsync(isNameTaken ? 2 : 1));
        if (taken == "after the checks")
        {
            await RemoveOldAsync();
            await Monitor.AlignAsync(Folder, again: true, default);
            Assert.Equal(["专辑 改名 = 专辑", "专辑/02.mp3 = 单曲"], await RowsAsync());
        }
        await Monitor.StopAsync(Folder);

        Task RemoveOldAsync() => Use<MediaDbContext>().RunAsync(db => db.MediaSources.Where(s => s.Id == 1).ExecuteDeleteAsync());
    }

    /// <summary>
    /// 程序开着的时候专辑改了名，里面那一首早就另存过标签。通知来得晚，里面已经又写进了别的：文件夹是改名之后变的，它自己没有，照样一起走。
    /// 改名不记在变更时间里的存储上（macOS 上的 exFAT），只看文件夹的，没有再写进别的就一起走。
    /// </summary>
    [Theory]
    [InlineData(".DS_Store", false)]
    [InlineData("cover.jpg", false)]
    [InlineData("", true)]
    public async Task FolderWrittenToBeforeALateNotice_TakesTheSongAlong(string added, bool leavesNoTrace)
    {
        if (!CanProve) return;
        BeSilent();
        _storage.LeavesNoTrace = leavesNoTrace;
        Write(At("专辑", "01.mp3"), "专辑里最大的一首");
        await ImportAsync(Write(At("专辑", "02.mp3"), "单曲"), "单曲");
        await ImportAsync(At("专辑"), "专辑");
        await StartAsync();
        Retag(At("专辑", "02.mp3"));
        await Task.Delay(4000); // 先后差不到三秒的分不清
        await UntilQuietAsync();
        _storage.CheckInterval = TimeSpan.FromMinutes(5);
        MoveFolder(At("专辑"), At("专辑 改名"));
        if (added != "")
        {
            await Task.Delay(4000);
            Write(At("专辑 改名", added), "后来写进去的");
        }
        _storage.Silent!.Rename("专辑", "专辑 改名");
        await UntilRowsAsync("专辑 改名 = 专辑", "专辑 改名/02.mp3 = 单曲");
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 只收藏了专辑里的一首，整张没有登记过。程序没有开着的时候专辑改了名，放着专辑的歌手文件夹改了名，或者专辑挪到了旁边的架子里：那一首没有动过的，开始监视的时候就跟过去，旧的名字又给了别的文件夹、旁边有一个链接指着它也一样。
    /// 另存过标签的证明不了，留在原处，打开时说明原来的文件夹现在叫什么。照说明把名字改回来、重新选择一次入口，以后再改名就一起走，系统不通知的歌手文件夹里面也一样。
    /// </summary>
    /// <param name="where">album 是专辑自己改了名（旁边还留着改标签之前的备份的，不能当作它改了名），artist 是上面的歌手文件夹，inside 是歌手文件夹里面的专辑，moved 是专辑从歌手文件夹挪到了旁边的架子里。</param>
    [Theory]
    [InlineData("album", false)]
    [InlineData("album, name taken", false)]
    [InlineData("album, linked", false)]
    [InlineData("artist", false)]
    [InlineData("inside", false)]
    [InlineData("moved", false)]
    [InlineData("album", true)]
    [InlineData("album, backup kept", true)]
    [InlineData("album, linked", true)]
    [InlineData("artist", true)]
    [InlineData("inside", true)]
    [InlineData("moved", true)]
    public async Task FolderOfWhichOnlyASongIsRegistered_IsFoundAgain(string where, bool isRetagged)
    {
        if (!CanProve) return;
        BeSilent();
        var album = where.StartsWith("album") ? "专辑" : Path.Combine("歌手", "专辑");
        var (from, to) = where.StartsWith("album") ? ("专辑", "专辑 改名") : where == "artist" ? ("歌手", "歌手 改名") : (album, where == "moved" ? Path.Combine("架子", "专辑") : album + " 改名");
        Write(At("架子", "别的专辑", "01.mp3"), "别的专辑里的");
        Write(At(album, "01.mp3"), "专辑里最大的一首");
        await ImportAsync(Write(At(album, "02.mp3"), "单曲"), "单曲");
        if (where.EndsWith("kept")) // 改标签的软件把原来的留作备份
        {
            File.Move(At(album, "02.mp3"), At(album, "02.bak.mp3"));
            Write(At(album, "02.mp3"), "单曲，新标签");
        }
        else if (isRetagged) Retag(At(album, "02.mp3"));
        MoveFolder(At(from), At(to));
        if (where.EndsWith("taken")) Write(At(album, "02.mp3"), "又放进来的另一首");
        if (where.EndsWith("linked")) Directory.CreateSymbolicLink(At("A 指着它的链接"), At(to));
        await StartAsync();
        await Monitor.AlignAsync(Folder, again: true, default);
        string Row(string place) => $"{Path.Combine(place, "02.mp3").Replace(Path.DirectorySeparatorChar, '/')} = 单曲";
        var moved = to + album[from.Length..];
        Assert.Contains(Row(isRetagged ? album : moved), await RowsAsync());
        if (isRetagged)
        {
            Assert.Equal((null, new Occupant("", Place: At(moved), IsAstray: true, IsGone: true).Describe()), await CheckEntryAsync(1));
            MoveFolder(At(to), At(from));
            await ChooseAsync(1, At(album, "02.mp3"));
            MoveFolder(At(from), At(to));
            await Monitor.AlignAsync(Folder, again: true, default);
            Assert.Contains(Row(moved), await RowsAsync());
        }
        Assert.Equal((At(moved, "02.mp3"), null), await CheckEntryAsync(1));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>歌手的文件夹没有登记过，里面的专辑都登记过。程序没有开着的时候它改了名，旧的名字又给了别的，或者里面的专辑也改过名：开始监视的时候都跟过去。</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task AlbumsInARenamedArtistFolder_AreFoundAgain(bool isNameTaken, bool isAlbumRenamed)
    {
        if (!CanProve) return;
        BeSilent();
        foreach (var album in new[] { "甲", "乙" })
        {
            Write(At("歌手", album, "01.mp3"), album);
            await ImportAsync(At("歌手", album), album);
        }
        MoveFolder(At("歌手"), At("歌手 改名"));
        if (isNameTaken) Write(At("歌手", "甲", "01.mp3"), "又放进来的另一张");
        if (isAlbumRenamed) MoveFolder(At("歌手 改名", "甲"), At("歌手 改名", "甲 改名"));
        await StartAsync();
        await Monitor.AlignAsync(Folder, again: true, default);
        await UntilRowsAsync("歌手 改名/乙 = 乙", isAlbumRenamed ? "歌手 改名/甲 改名 = 甲" : "歌手 改名/甲 = 甲");
        await Monitor.StopAsync(Folder);
    }

    /// <summary>专辑和里面的一首都登记过，程序没有开着的时候从歌手的文件夹挪到了旁边的架子里，歌手的文件夹空了：一起跟过去。空文件夹平时当作存储没有接上，在别处找得到的不算。</summary>
    [Fact]
    public async Task AlbumMovedToAnotherShelf_TakesItsSongAlong()
    {
        if (!CanProve) return;
        BeSilent();
        Write(At("架子", "别的专辑", "01.mp3"), "别的专辑里的");
        Write(At("歌手", "专辑", "01.mp3"), "专辑里最大的一首");
        await ImportAsync(Write(At("歌手", "专辑", "02.mp3"), "单曲"), "单曲");
        await ImportAsync(At("歌手", "专辑"), "专辑");
        MoveFolder(At("歌手", "专辑"), At("架子", "专辑"));
        await StartAsync();
        await Monitor.AlignAsync(Folder, again: true, default);
        Assert.Equal(["架子/专辑 = 专辑", "架子/专辑/02.mp3 = 单曲"], await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>专辑挪进了架子里面，它的记录跟过去了，里面单独登记的一首没有：打开那一首时，说得出专辑现在在哪里。没有另存过标签的，照说明再核对一遍就跟过去。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SongLeftBehindByAMovedAlbum_IsToldWhereTheAlbumIs(bool isRetagged)
    {
        if (!CanProve) return;
        Write(At("专辑", "01.mp3"), "专辑里最大的一首");
        await ImportAsync(Write(At("专辑", "02.mp3"), "单曲"), "单曲");
        await ImportAsync(At("专辑"), "专辑");
        if (isRetagged) Retag(At("专辑", "02.mp3"));
        Write(At("架子", "别的专辑", "01.mp3"), "别的专辑里的");
        MoveFolder(At("专辑"), At("架子", "专辑"));
        await Use<MediaDbContext>().RunAsync(async db =>
        {
            (await db.MediaSources.SingleAsync(s => s.Id == 2)).FullPath = At("架子", "专辑");
            return await db.SaveChangesAsync();
        });
        var place = At("架子", "专辑", "02.mp3");
        Assert.Equal((null, (isRetagged ? new Occupant("", Place: At("架子", "专辑"), IsAstray: true, IsGone: true) : new("", Place: place, IsMoved: true)).Describe()), await CheckEntryAsync(1));
        await Monitor.AlignAsync(Folder, again: true, default);
        if (!isRetagged) Assert.Equal((place, null), await CheckEntryAsync(1));
    }

    /// <summary>专辑和里面的曲目都改了名，只收藏过其中一首，没有动过：标识证明得了，跟到它现在的名字上。原来的名字又给了别的专辑、里面有同名的一首也一样，不是改标签的时候留的备份。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SongRenamedTogetherWithItsAlbum_IsFoundAgain(bool isNameTaken)
    {
        if (!CanProve) return;
        BeSilent();
        Write(At("专辑", "01.mp3"), "专辑里最大的一首");
        await ImportAsync(Write(At("专辑", "02.mp3"), "单曲"), "单曲");
        MoveFolder(At("专辑"), At("专辑 改名"));
        foreach (var track in new[] { "01", "02" }) File.Move(At("专辑 改名", $"{track}.mp3"), At("专辑 改名", $"{track} 曲名.mp3"));
        var place = At("专辑 改名", "02 曲名.mp3");
        if (isNameTaken) Write(At("专辑", "02.mp3"), "又放进来的另一首");
        Assert.Equal((null, new Occupant("", Place: place, IsMoved: true).Describe()), await CheckEntryAsync(1));
        await StartAsync();
        await Monitor.AlignAsync(Folder, again: true, default);
        Assert.Contains("专辑 改名/02 曲名.mp3 = 单曲", await RowsAsync());
        Assert.Equal((place, null), await CheckEntryAsync(1));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>监视文件夹里面还有一个单独监视的，专辑从旁边挪到了它里面，里面单独收藏的一首不会跟过去：不能叫用户重新扫描，那样也没有用。</summary>
    [Fact]
    public async Task SongMovedIntoAnotherWatchedFolder_IsNotToldToScanAgain()
    {
        if (!CanProve) return;
        BeSilent();
        Root.GetRequiredService<Config>().Source.WatchFolders = [Folder, At("架子")];
        Write(At("架子", "别的专辑", "01.mp3"), "别的专辑里的");
        Write(At("歌手", "另一张", "01.mp3"), "另一张里的");
        Write(At("歌手", "专辑", "01.mp3"), "专辑里最大的一首");
        await ImportAsync(Write(At("歌手", "专辑", "02.mp3"), "单曲"), "单曲");
        MoveFolder(At("歌手", "专辑"), At("架子", "专辑"));
        var (path, problem) = await CheckEntryAsync(1);
        Assert.Null(path);
        Assert.DoesNotContain("重新扫描", problem);
    }

    /// <summary>
    /// 监视文件夹里有很多歌手，又有很多登记过的找不到了：单独挂载的 NAS 没有接上，或者专辑删掉了。核对的时候每一个只看几次，不能每一个都把所有的歌手找一遍，几百个就要几十秒。
    /// </summary>
    [Theory]
    [InlineData("offline")]
    [InlineData("deleted")]
    public async Task ManyThatCannotBeFound_AreCheckedInOnePass(string what)
    {
        const int Count = 60;
        string Lost(int i) => what == "offline" ? At("NAS", $"歌手 {i:00}", $"专辑 {i:00}") : At($"歌手 {i:00}", $"专辑 {i:00}");
        for (var i = 0; i < Count; i++) Write(At($"歌手 {i:00}", "别的专辑", "01.mp3"), $"{i}");
        await Use<MediaDbContext>().RunAsync(async db =>
        {
            for (var i = 0; i < Count; i++)
            {
                var song = Write(Path.Combine(Lost(i), "01.mp3"), $"专辑 {i}");
                db.MediaSources.Add(new MediaSource(song) { FileKey = await _storage.SeeAsync(song, default) });
            }
            return await db.SaveChangesAsync();
        });
        if (what == "deleted") for (var i = 0; i < Count; i++) DeleteFolder(Lost(i));
        else
        {
            MoveFolder(At("NAS"), $"{Outside}-NAS");
            Directory.CreateDirectory(At("NAS"));
        }
        var looked = 0;
        _storage.Alter = (_, found) =>
        {
            Interlocked.Increment(ref looked);
            return found;
        };
        await Monitor.AlignAsync(Folder, again: true, default);
        Assert.InRange(looked, 1, Count * 20);
    }

    /// <summary>网络盘上的单曲，标识证明不了是哪一个，登记时取过内容的样本。换上了另一首、用户重新选择一次入口之后，记着的是现在这一首的样本，以后大小和时间碰巧一样的又一首也分得清。</summary>
    [Fact]
    public async Task SongChosenAgainOnANetworkDrive_KeepsASample()
    {
        _storage.IsOnNetwork = true;
        await ImportAsync(Write(At("单曲.mp3"), new string('甲', 5000)), "单曲");
        var before = SeenFile.ReadSample((await ReadKeyAsync(1))!);
        File.Delete(At("单曲.mp3"));
        Write(At("单曲.mp3"), new string('乙', 4000));
        await ChooseAsync(1, At("单曲.mp3"));
        var after = SeenFile.ReadSample((await ReadKeyAsync(1))!);
        Assert.NotNull(before);
        Assert.NotNull(after);
        Assert.NotEqual(before, after);
        Task<string?> ReadKeyAsync(int id) => Use<MediaDbContext>().RunAsync(db => db.MediaSources.Where(s => s.Id == id).Select(s => s.FileKey).SingleAsync());
    }

    /// <summary>歌手文件夹里的专辑，程序开着的时候改了名，系统不通知。里面单独收藏的一首没有动过，还没有再核对之前打开它：说得出现在在哪里，核对过之后就打得开。</summary>
    [Fact]
    public async Task SongOpenedBeforeAnUnnoticedRenameIsChecked_IsToldWhereItIs()
    {
        if (!CanProve) return;
        BeSilent();
        Write(At("歌手", "专辑", "01.mp3"), "专辑里最大的一首");
        await ImportAsync(Write(At("歌手", "专辑", "02.mp3"), "单曲"), "单曲");
        await StartAsync();
        _storage.CheckInterval = TimeSpan.FromMinutes(5);
        MoveFolder(At("歌手", "专辑"), At("歌手", "专辑 改名"));
        var place = At("歌手", "专辑 改名", "02.mp3");
        Assert.Equal((null, new Occupant("", Place: place, IsMoved: true).Describe()), await CheckEntryAsync(1));
        await Monitor.AlignAsync(Folder, again: true, default);
        Assert.Equal((place, null), await CheckEntryAsync(1));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 程序没有开着的时候几张专辑换过名字，里面单独登记的都另存过标签。轮着换的、歌在里面一层的、另一张里没有同名的、另一张只单独登记过里面一首的，都跟着自己的那一张。
    /// 换了之后又换成了另一首的，只是一个挨一个往前改名、没有换回来的，证明不了，留在原处，打开的时候说清楚。换了之后只改过权限（文件一遍、文件夹一遍，或者只改了文件夹）、改过时间的，
    /// 文件夹上次变的时候就不是换名字的时候了，有一张后来又单独改过名的、旁边又放进来过别的专辑的也对不上，都一样留在原处。系统又往里放了自己的文件的不算动过，整个库又改过一遍权限的看不出什么时候换的名字。
    /// </summary>
    [Theory]
    [InlineData("three", true)]
    [InlineData("nested", true)]
    [InlineData("no such song", true)]
    [InlineData("only its song", true)]
    [InlineData("system file in the other", true)]
    [InlineData("system files written again", true)]
    [InlineData("replaced later", false)]
    [InlineData("nested, replaced later", false)]
    [InlineData("touched, replaced later", false)]
    [InlineData("added to the other, replaced later", false)]
    [InlineData("all changed, replaced later", false)]
    [InlineData("the other renamed again, replaced later", false)]
    [InlineData("the other renamed again, time set back, replaced later", false)]
    [InlineData("it renamed again, replaced later", false)]
    [InlineData("removed from it, the other renamed again, replaced later", false)]
    [InlineData("all changed, the other renamed again, replaced later", false)]
    [InlineData("files, then folders changed, replaced later", false)]
    [InlineData("folders changed, replaced later", false)]
    [InlineData("another album added", false)]
    [InlineData("shifted", false)]
    public async Task AlbumsSwappedWhileClosed_TakeTheirSongsOnlyWhenItIsProven(string what, bool isFollowed)
    {
        if (!CanProve) return;
        BeSilent();
        var disc = what.StartsWith("nested") ? "CD1" : "";
        string Song(string album) => At(album, disc, "02.mp3");
        foreach (var name in what is "three" or "shifted" ? new[] { "甲", "乙", "丙" } : ["甲", "乙"])
        {
            Write(At(name, disc, "01.mp3"), $"{name}里最大的一首，长得多");
            if (what.StartsWith("removed")) Write(At(name, "03.mp3"), "之后会删掉的");
            if (what.StartsWith("system files")) Write(At(name, ".DS_Store"), "访达");
            var isOther = name == "乙" && what is "no such song" or "only its song" && name != "甲";
            if (!isOther) await ImportAsync(Write(Song(name), name), $"{name}的单曲");
            else if (what == "only its song") await ImportAsync(Write(At(name, "03.mp3"), "没有改过"), $"{name}的单曲");
            if (what != "only its song" || !isOther) await ImportAsync(At(name), name);
            if (!isOther)
            {
                File.Move(Song(name), $"{Outside}-{name}.mp3");
                Write(Song(name), $"{name}，改过标签");
            }
        }
        await Task.Delay(1500);
        foreach (var (from, to) in what switch
        {
            "three" => new[] { ("甲", "临时"), ("丙", "甲"), ("乙", "丙"), ("临时", "乙") },
            "shifted" => [("甲", "丁"), ("丙", "甲")],
            _ => [("甲", "临时"), ("乙", "甲"), ("临时", "乙")]
        }) MoveFolder(At(from), At(to));
        if (what.EndsWith("replaced later"))
        {
            File.Move(Song("乙"), $"{Outside}-又换下来的.mp3");
            Write(Song("乙"), "完全不同的另一首");
        }
        if (what.StartsWith("added")) // 看不出什么时候换的名字了
        {
            await Task.Delay(100);
            Write(At("甲", "03.mp3"), "后来放进另一张里的");
        }
        if (what.StartsWith("removed"))
        {
            await Task.Delay(1500);
            File.Delete(At("乙", "03.mp3"));
        }
        if (what == "system file in the other") Write(At("甲", ".DS_Store"), "访达打开看过");
        if (what.StartsWith("system files"))
        {
            await Task.Delay(1500);
            foreach (var name in new[] { "甲", "乙" }) WriteMore(At(name, ".DS_Store"), "又打开看过");
        }
        if (what.StartsWith("all changed, the other")) await Task.Delay(1500);
        if (what.StartsWith("all changed")) // 一个个改过去，换过歌的那一张先改到。有的先改文件夹，有的都放在最后
            foreach (var path in what.Contains("the other") ? new[] { "乙", "甲" }.SelectMany(name => Directory.GetFiles(At(name))).Concat([At("乙"), At("甲")]).ToArray()
                : [.. new[] { "乙", "甲" }.SelectMany(name => Directory.GetFiles(At(name)).Prepend(At(name)))])
            {
                await Task.Delay(50);
                Touch(path);
            }
        if (what.Contains("folders changed"))
            foreach (var kind in what.StartsWith("files") ? new[] { "files", "folders" } : ["folders"])
            {
                await Task.Delay(1500); // 库很大，改一遍要好一会儿
                foreach (var name in new[] { "乙", "甲" })
                    foreach (var path in kind == "files" ? Directory.GetFiles(At(name)) : [At(name)]) Touch(path);
            }
        if (what.StartsWith("another"))
        {
            await Task.Delay(1500);
            Write(At("别的专辑", "01.mp3"), "后来放进来的");
        }
        if (what.Contains("time set back"))
        {
            await Task.Delay(1500);
            Directory.SetLastWriteTimeUtc(At("乙"), DateTime.UtcNow.AddHours(-1));
        }
        if (what.Contains("renamed again"))
        {
            await Task.Delay(1500);
            var again = what.StartsWith("it ") ? "乙" : "甲";
            foreach (var (from, to) in new[] { (again, "临时"), ("临时", again) }) MoveFolder(At(from), At(to));
        }
        if (what.StartsWith("touched")) // rsync、解压的软件会把文件夹的时间改回去，往往过了好一会儿
        {
            await Task.Delay(1500);
            Directory.SetLastWriteTimeUtc(At("乙"), DateTime.UtcNow.AddHours(-1));
        }
        await StartAsync();
        await Monitor.AlignAsync(Folder, again: true, default);
        string Row(string album, string title) => $"{Path.GetRelativePath(Folder, Song(album)).Replace(Path.DirectorySeparatorChar, '/')} = {title}的单曲";
        string[] expected = what switch
        {
            "three" => ["乙 = 甲", Row("乙", "甲"), "丙 = 乙", Row("丙", "乙"), "甲 = 丙", Row("甲", "丙")],
            "no such song" => ["乙 = 甲", Row("乙", "甲"), "甲 = 乙"],
            "only its song" => ["乙 = 甲", Row("乙", "甲"), "甲/03.mp3 = 乙的单曲"],
            "shifted" => ["丁 = 甲", Row("甲", "甲"), "乙 = 乙", Row("乙", "乙"), "甲 = 丙", Row("丙", "丙")],
            _ when isFollowed => ["乙 = 甲", Row("乙", "甲"), "甲 = 乙", Row("甲", "乙")],
            _ => ["乙 = 甲", Row("甲", "甲"), "甲 = 乙", Row("乙", "乙")]
        };
        Assert.Equal(expected.Order(StringComparer.Ordinal), (await RowsAsync()).Order(StringComparer.Ordinal));
        Assert.Equal(isFollowed ? (Song("乙"), null) : (null, new Occupant("甲", Place: At(what == "shifted" ? "丁" : "乙", disc), IsAstray: true).Describe()), await CheckEntryAsync(1));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>程序没有开着的时候专辑改了名，没有和谁互换。里面一碟单独收藏的那一首后来换成了另一首，那一碟自己又改了名、再改回来：改名的是那一碟，不能当作专辑换过名字的时候它就在那里。</summary>
    [Fact]
    public async Task SongReplacedBeforeItsDiscWasRenamedBack_IsNotFollowed()
    {
        if (!CanProve) return;
        BeSilent();
        Write(At("专辑", "CD1", "01.mp3"), "专辑里最大的一首");
        await ImportAsync(Write(At("专辑", "CD1", "02.mp3"), "单曲"), "单曲");
        await ImportAsync(At("专辑"), "专辑");
        MoveFolder(At("专辑"), At("专辑 改名"));
        File.Move(At("专辑 改名", "CD1", "02.mp3"), $"{Outside}-换下来的.mp3");
        Write(At("专辑 改名", "CD1", "02.mp3"), "完全不同的另一首");
        await Task.Delay(1500);
        foreach (var (from, to) in new[] { ("CD1", "临时"), ("临时", "CD1") }) MoveFolder(At("专辑 改名", from), At("专辑 改名", to));
        await StartAsync();
        await Monitor.AlignAsync(Folder, again: true, default);
        Assert.Equal(["专辑 改名 = 专辑", "专辑/CD1/02.mp3 = 单曲"], await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 两张专辑的名字弄反了，又从备份里照原来的样子盖了回去：解压的是新写的文件，最后才把文件夹的时间改回去；也有的直接写在原来的文件里（cp -a），文件还是另一张的编号。
    /// 收藏原来指着的位置上就是对的那一首，大小和时间都没有变，不能跟到另一张里去，照常打得开。
    /// </summary>
    /// <param name="how">unpacked 是新写的，in place 是写在原来的文件里。</param>
    /// <param name="box">两张放在哪个登记过的盒子里。</param>
    /// <param name="track">第二张里单独收藏的是哪一首。</param>
    [Theory]
    [InlineData("unpacked", false)]
    [InlineData("unpacked", true)]
    [InlineData("unpacked", false, "盒")]
    [InlineData("in place", false)]
    [InlineData("in place", true)]
    [InlineData("in place", false, "", "02.mp3")]
    public async Task AlbumsPutBackFromABackup_KeepTheirSongs(string how, bool isRegistered, string box = "", string track = "03.mp3")
    {
        if (!CanProve) return;
        BeSilent();
        string Song(string album, string name) => At(box, album, name);
        string Text(string album, string name) => $"{album} {name}{(album == "甲" ? "，长一些" : "")}";
        DateTime Time(string album) => new(2026, 1, 1, 0, 0, album == "甲" ? 2 : 30, DateTimeKind.Utc);
        string[] tracks = ["01.mp3", "02.mp3", "03.mp3"];
        foreach (var album in new[] { "甲", "乙" })
        {
            foreach (var name in tracks) File.SetLastWriteTimeUtc(Write(Song(album, name), Text(album, name)), Time(album));
            await ImportAsync(Song(album, album == "甲" ? "02.mp3" : track), $"{album}的单曲");
            if (isRegistered) await ImportAsync(At(box, album), album);
        }
        if (box != "") await ImportAsync(At(box), box);
        var before = await RowsAsync();
        foreach (var (from, to) in new[] { ("甲", "临时"), ("乙", "甲"), ("临时", "乙") }) MoveFolder(At(box, from), At(box, to));
        await Task.Delay(1500);
        foreach (var album in new[] { "甲", "乙" })
            foreach (var name in tracks)
            {
                if (how == "unpacked") File.Move(Song(album, name), $"{Outside}-盖掉的 {album} {name}"); // 编号不会马上给新的用
                File.WriteAllText(Song(album, name), Text(album, name));
                File.SetLastWriteTimeUtc(Song(album, name), Time(album));
            }
        await Task.Delay(1500); // 压缩包里还有别的
        foreach (var album in new[] { "甲", "乙" }) Directory.SetLastWriteTimeUtc(At(box, album), Time(album));
        await StartAsync();
        await Monitor.AlignAsync(Folder, again: true, default);
        Assert.Equal(before, await RowsAsync());
        Assert.Equal((Song("甲", "02.mp3"), null), await CheckEntryAsync(1));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 两张专辑互换了名字，其中一张里的单曲另存过标签，换名字之前或者之后。另一张里单独收藏的没有动过，标识证明得了，都跟到现在的位置上，整张没有登记过的也一样。
    /// 换了名字之后才存的证明不了，留在原处，正好占着另一首该去的位置：那一首打开的时候说得出是被谁占着，照两边的说明把名字改回来，就都打得开。
    /// </summary>
    /// <param name="artist">两张放在哪个歌手的文件夹里，直接放在监视文件夹里的为空。</param>
    [Theory]
    [InlineData("before", "", true)]
    [InlineData("before", "", false)]
    [InlineData("before", "歌手", false)]
    [InlineData("after", "", true)]
    [InlineData("after", "歌手", false)]
    public async Task UntouchedSongsOfSwappedAlbums_AreFoundOrExplained(string saved, string artist, bool isRegistered)
    {
        if (!CanProve) return;
        BeSilent();
        string Song(string album, string track) => At(artist, album, track);
        void Swap()
        {
            foreach (var (from, to) in new[] { ("甲", "临时"), ("乙", "甲"), ("临时", "乙") }) MoveFolder(At(artist, from), At(artist, to));
        }
        foreach (var name in new[] { "甲", "乙" })
            foreach (var track in new[] { "01.mp3", "02.mp3", "03.mp3" }) Write(Song(name, track), track == "01.mp3" ? $"{name}里最大的一首，长得多" : $"{name} {track}");
        await ImportAsync(Song("甲", "02.mp3"), "甲的单曲");
        await ImportAsync(Song("乙", "02.mp3"), "乙的单曲");
        await ImportAsync(Song("乙", "03.mp3"), "乙的第三首");
        if (isRegistered) foreach (var name in new[] { "甲", "乙" }) await ImportAsync(At(artist, name), name);
        if (saved == "before") Retag(Song("甲", "02.mp3"));
        await Task.Delay(1500);
        Swap();
        if (saved == "after") Retag(Song("乙", "02.mp3"));
        await StartAsync();
        await Monitor.AlignAsync(Folder, again: true, default);
        Assert.Equal((Song("甲", "03.mp3"), null), await CheckEntryAsync(3));
        if (saved == "after")
        {
            Assert.Equal((null, new Occupant("", Place: Song("甲", "02.mp3"), IsMoved: true, Blocker: "甲的单曲").Describe()), await CheckEntryAsync(2));
            Assert.Equal((null, new Occupant("乙的单曲").Describe()), await CheckEntryAsync(1));
            Swap();
            await Monitor.AlignAsync(Folder, again: true, default);
            Assert.Equal((Song("乙", "03.mp3"), null), await CheckEntryAsync(3));
        }
        Assert.Equal((Song(saved == "after" ? "甲" : "乙", "02.mp3"), null), await CheckEntryAsync(1));
        Assert.Equal((Song(saved == "after" ? "乙" : "甲", "02.mp3"), null), await CheckEntryAsync(2));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 专辑改了名，里面单独登记的那一首换成了另一首，原来的名字又给了一个新放进来的文件夹，里面也有一首同名的：谁也没有和谁互换，不能跟到专辑现在的那一首上。
    /// 留在原处，再扫描一遍也不变，打开的时候说清楚它原来在哪个文件夹里。照说明把名字改回来就打得开了，之后再改名也一起走。
    /// </summary>
    /// <param name="when">closed 是程序没有开着的时候，late 是开着、改名的通知来得晚。</param>
    /// <param name="disc">歌在专辑里面的哪一层。</param>
    /// <param name="isRegistered">专辑自己也登记过。只收藏了一首的没有。</param>
    [Theory]
    [InlineData("closed", "")]
    [InlineData("closed", "CD1")]
    [InlineData("closed", "", false)]
    [InlineData("closed", "CD1", false)]
    [InlineData("late", "")]
    [InlineData("late", "CD1")]
    public async Task OldNameGivenToAnUnrelatedFolder_KeepsTheSongWhereItWas(string when, string disc, bool isRegistered = true)
    {
        if (!CanProve) return;
        BeSilent();
        string Song(string album) => At(album, disc, "02.mp3");
        string Row(string album) => $"{Path.GetRelativePath(Folder, Song(album)).Replace(Path.DirectorySeparatorChar, '/')} = 单曲";
        Write(At("专辑", disc, "01.mp3"), "专辑里最大的一首");
        await ImportAsync(Write(Song("专辑"), "单曲"), "单曲");
        if (isRegistered) await ImportAsync(At("专辑"), "专辑");
        string[] Rows(string album, params string[] others) => [.. isRegistered ? [$"{album} = 专辑"] : Array.Empty<string>(), "作品.mp3 = 作品", .. others];
        await ImportAsync(Write(At("作品.mp3"), "作品"), "作品");
        if (when == "late")
        {
            await StartAsync();
            await UntilQuietAsync();
        }
        var before = await ReadSourcesAsync(1);
        MoveFolder(At("专辑"), At("专辑 改名"));
        File.Move(Song("专辑 改名"), Outside + "-换下来的.mp3");
        Write(Song("专辑 改名"), "完全不同的另一首");
        Write(Song("专辑"), "又是完全不同的第三首，长一些");
        Write(At("专辑", "04.mp3"), "旁边的另一首"); // 第一层就有歌，看得出是一部作品
        if (when == "closed")
        {
            await Task.Delay(1500); // 换的时候比开始监视早，不是刚刚才换的
            await StartAsync();
        }
        await UntilRowsAsync(Rows("专辑 改名", Row("专辑")));
        if (when == "late") _storage.Silent!.Rename("专辑", "专辑 改名");
        await Task.Delay(1500);
        await Monitor.AlignAsync(Folder, again: true, default);
        if (isRegistered) // 没有登记过的，扫描会把改了名的那一张也登记成新的
        {
            await ScanAllAsync();
            await UntilRowsAsync(Rows("专辑 改名", Row("专辑"), "专辑 = "));
        }
        Assert.Equal(before, await ReadSourcesAsync(1));
        Assert.Equal((null, new Occupant("专辑", Place: At("专辑 改名", disc), IsAstray: true).Describe()), await CheckEntryAsync(1));

        foreach (var (from, to) in new[] { ("专辑", "新放进来的"), ("专辑 改名", "专辑") })
        {
            MoveFolder(At(from), At(to));
            _storage.Silent!.Rename(from, to);
            await Task.Delay(1500);
        }
        await UntilAsync(async () => Rows("专辑", Row("专辑")).All((await RowsAsync()).Contains));
        Assert.Equal((Song("专辑"), null), await CheckEntryAsync(1));
        MoveFolder(At("专辑"), At("最后的名字"));
        _storage.Silent!.Rename("专辑", "最后的名字");
        await UntilAsync(async () => Rows("最后的名字", Row("最后的名字")).All((await RowsAsync()).Contains));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 旧版的专辑改名留着，原来的位置换上了新版，只收藏过里面的一首，那一首以前另存过标签。打开的时候先请用户核对；确实要用新版里的这一首，重新选择一次入口就行，之后打开、改名都跟着它。
    /// 整张专辑里的两碟互换了名字、只收藏过其中一首的，也说得出原来的那一碟现在叫什么。
    /// </summary>
    [Theory]
    [InlineData("new version", false)]
    [InlineData("discs", true)]
    [InlineData("discs", false)]
    public async Task SongOfAnotherFolderInItsPlace_IsUsedOnceTheUserChoosesIt(string what, bool isRegistered)
    {
        if (!CanProve) return;
        BeSilent();
        var (top, disc) = what == "discs" ? ("专辑", Path.Combine("专辑", "CD1")) : ("专辑", "专辑");
        Write(At(disc, "01.mp3"), "里面最大的一首，长得多");
        await ImportAsync(Write(At(disc, "02.mp3"), "单曲"), "单曲");
        if (what == "discs") Write(At("专辑", "CD2", "02.mp3"), "另一碟的第二首");
        if (isRegistered) await ImportAsync(At(top), "专辑");
        Retag(At(disc, "02.mp3"));
        var place = what == "discs" ? Path.Combine("专辑", "CD2") : "专辑 旧版";
        if (what == "discs") foreach (var (from, to) in new[] { ("CD1", "临时"), ("CD2", "CD1"), ("临时", "CD2") }) MoveFolder(At("专辑", from), At("专辑", to));
        else
        {
            MoveFolder(At("专辑"), At(place));
            Write(At("专辑", "02.mp3"), "新版里的这一首，音质更好");
        }
        await StartAsync();
        Assert.Equal((null, new Occupant("", Place: At(place), IsAstray: true).Describe()), await CheckEntryAsync(1));
        await ChooseAsync(1, At(disc, "02.mp3"));
        Assert.Equal((At(disc, "02.mp3"), null), await CheckEntryAsync(1));
        Assert.Null(await FindOccupantAsync(1));
        MoveFolder(At(top), At("改了名"));
        _storage.Silent!.Rename(top, "改了名");
        var now = Path.GetRelativePath(Folder, At(disc.Replace(top, "改了名"), "02.mp3")).Replace(Path.DirectorySeparatorChar, '/');
        await UntilAsync(async () => (await RowsAsync()).Contains($"{now} = 单曲"));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>程序没有开着的时候专辑改了名，里面单独登记的那一首也换成了另一首：开始监视的时候专辑跟过去，那一首不知道是什么时候换的，留在原处，打开的时候说得出专辑现在叫什么。</summary>
    [Theory]
    [InlineData("")]
    [InlineData("CD1")]
    public async Task SongReplacedWhileNothingWasWatched_IsLeftBehind(string disc)
    {
        if (!CanProve) return;
        BeSilent();
        Write(At("专辑", "01.mp3"), "专辑里最大的一首");
        await ImportAsync(Write(At("专辑", disc, "02.mp3"), "单曲"), "单曲");
        await ImportAsync(At("专辑"), "专辑");
        MoveFolder(At("专辑"), At("专辑 改名"));
        File.Move(At("专辑 改名", disc, "02.mp3"), Outside + "-换下来的.mp3");
        Write(At("专辑 改名", disc, "02.mp3"), "完全不同的另一首");
        await Task.Delay(1500); // 换的时候比开始监视早，不是刚刚才换的
        await StartAsync();
        await UntilQuietAsync();
        await Monitor.AlignAsync(Folder, again: true, default);
        Assert.Equal(["专辑 改名 = 专辑", $"专辑/{(disc == "" ? "" : disc + "/")}02.mp3 = 单曲"], await RowsAsync());
        Assert.Equal((null, new Occupant("", Place: At("专辑 改名", disc), IsAstray: true, IsGone: true).Describe()), await CheckEntryAsync(1));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>两碟装在一个盒子里，都登记过。其中一碟早就整个换成了另一张，文件夹也是另一个，盒子后来才改名：换掉了的那一碟留在原处，别的跟着盒子走。</summary>
    [Fact]
    public async Task DiscReplacedBeforeItsBoxWasRenamed_IsLeftBehind()
    {
        if (!CanProve) return;
        BeSilent();
        Write(At("盒", "01.mp3"), "盒子里最大的一首，长得多");
        foreach (var disc in new[] { "甲", "乙" })
        {
            Write(At("盒", disc, "01.mp3"), $"{disc}里的一首");
            await ImportAsync(At("盒", disc), disc);
        }
        await ImportAsync(At("盒"), "盒");
        await StartAsync();
        MoveFolder(At("盒", "甲"), Outside + "-原来的");
        Write(At("盒", "甲", "01.mp3"), "完全不同的另一张");
        await UntilQuietAsync();
        MoveFolder(At("盒"), At("盒 改名"));
        await Monitor.AlignAsync(Folder, again: true, default);
        Assert.Equal(["盒 改名 = 盒", "盒 改名/乙 = 乙", "盒/甲 = 甲"], await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 没有登记过的文件夹整个删掉了，里面单独登记的一首挪到了别的专辑里，叫原来的名字，看上去像是文件夹改成了那个名字。另一首另存过标签、也删掉了：那张专辑里早就有的同名的一首不是它。
    /// </summary>
    [Fact]
    public async Task SongWhoseNeighbourWasMovedToAnotherAlbum_IsNotLookedForThere()
    {
        if (!CanProve) return;
        BeSilent();
        foreach (var path in new[] { At("单曲", "01.mp3"), At("单曲", "02.mp3"), At("专辑", "01.mp3") }) await ImportAsync(Write(path, Path.GetRelativePath(Folder, path)), Path.GetRelativePath(Folder, path).Replace(Path.DirectorySeparatorChar, ' '));
        Write(At("专辑", "02.mp3"), "专辑里没有登记过的一首");
        File.Move(At("单曲", "02.mp3"), Outside + "-原来的.mp3");
        Write(At("单曲", "02.mp3"), "单曲 02，改过标签");
        await StartAsync();
        await UntilQuietAsync();
        File.Move(At("专辑", "01.mp3"), Outside + "-专辑的.mp3");
        File.Move(At("单曲", "01.mp3"), At("专辑", "01.mp3"));
        Directory.Move(At("单曲"), Outside + "-单曲");
        await Monitor.AlignAsync(Folder, again: true, default);
        await Task.Delay(1500);
        await Monitor.AlignAsync(Folder, again: true, default);
        Assert.Contains("单曲/02.mp3 = 单曲 02.mp3", await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 同上，核对的时候先发现了专辑改过名，偏偏里面读不了（别的程序占着），过一会儿才读得了。等的时候单独登记的那一首换成了另一首：那时文件夹早就改过名了，不能当作改名之前就在那里的。
    /// </summary>
    [Fact]
    public async Task SongPutInWhileItsAlbumCouldNotBeRead_DoesNotTakeTheRecord()
    {
        if (!CanProve) return;
        await PrepareAlbumAsync("before");
        MoveFolder(At("专辑"), At("专辑 改名"));
        _storage.Alter = Alter(_storage.Alter!, path => path == At("专辑 改名", "01.mp3"));
        await Monitor.AlignAsync(Folder, again: true, default);
        Assert.Contains("专辑 = 专辑", await RowsAsync());
        File.Move(At("专辑 改名", "02.mp3"), Outside + "-换下来的.mp3");
        Write(At("专辑 改名", "02.mp3"), "完全不同的另一首");
        var checks = _storage.Checks;
        await UntilAsync(() => _storage.Checks >= checks + 16); // 重新监听之后歇六遍才再列一次，第一层的名字都对得上了
        _storage.Alter = _unaltered;
        await Monitor.AlignAsync(Folder, again: true, default);
        Assert.Equal(["专辑 改名 = 专辑", "专辑/02.mp3 = 单曲", "作品.mp3 = 作品"], await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    private Func<string, FoundFile, FoundFile>? _unaltered;

    // 这几个位置现在读不到
    private Func<string, FoundFile, FoundFile> Alter(Func<string, FoundFile, FoundFile> last, Func<string, bool> isHidden)
    {
        _unaltered = last;
        return (path, found) => isHidden(path) ? new(PathState.Unknown, IsFolder: false, Identity: null) : last(path, found);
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
