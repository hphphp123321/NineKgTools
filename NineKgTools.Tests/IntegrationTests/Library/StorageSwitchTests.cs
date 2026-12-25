using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Favorites;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Source;
using NineKgTools.Core.Services.Tasks;
using NineKgTools.Core.Services.Tasks.IdentificationTasks;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>等文件写完的时候、扫描到一半的时候，监视着的恰好换成了另一个文件夹：存储刚刚接上，或者断开之后又接上。整理用的文件夹早就在那里，不能当成刚放进来的作品。</summary>
public sealed class StorageSwitchTests() : RenameFixture(patience: 30, settle: 0.4, check: 1)
{
    private string Detached => Folder + "-detached";
    private bool IsRecovering => Monitor.GetStatus(Folder)!.IsRecovering;

    /// <summary>存储接上了。挂载点里原来放着的被盖在下面，不会收到删除的通知。</summary>
    private void Attach()
    {
        if (Directory.Exists(Folder)) MoveFolder(Folder, $"{Folder}-leftovers{++_times}");
        MoveFolder(Detached, Folder);
    }

    private int _times;

    private async Task WatchedAgainAsync()
    {
        await UntilAsync(() => IsRecovering);
        await UntilAsync(() => !IsRecovering);
    }

    /// <summary>扫描到一半存储断开，监视已经改为看着露出来的挂载点，扫描才结束。它看到的是存储上的，不能记到挂载点上，不然接回来之后架子都成了刚放进来的。</summary>
    [Theory]
    [InlineData(true)] // 挂载点里还有别的东西
    [InlineData(false)]
    public async Task ScanThatEndsAfterTheStorageIsGone_DoesNotMakeTheShelvesLookNew(bool hasLeftovers)
    {
        Write(At("按年份整理", "2024", "某张专辑", "01.mp3"), "架子上的");
        foreach (var name in new[] { "专辑 1", "专辑 2", "专辑 3", "最后一张" }) Write(At(name, "01.mp3"), name);
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        var listing = _storage.PauseAt(At("最后一张"));
        var scan = await Use<FilesService>().RunAsync(s => s.IdentifyBatchMedia(Folder, new IdentificationOptions(), startMonitoring: false));
        var scanning = Root.GetRequiredService<UnifiedTaskService>().ExecuteParentTaskAsync(scan, null);
        await listing.Reached;
        await Task.Delay(1000); // 其余的都看完
        MoveFolder(Folder, Detached);
        if (hasLeftovers) Write(At("残留的单曲.mp3"), "残留的");
        else Directory.CreateDirectory(Folder);
        await WatchedAgainAsync();
        listing.Continue();
        await scanning;
        Assert.DoesNotContain(At("专辑 1"), Monitor.FindWatched(Folder)!.Seen);
        Attach();
        await WatchedAgainAsync();
        await Task.Delay(Settled); // 等文件写完
        Assert.DoesNotContain("按年份整理", QueuedNames());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>在挂载点里改的名，去核对时没有答复，接着存储接上了，里面有同名的架子和作品。通知说的不是它们：架子不是新放进来的，作品也不用等那次改名。</summary>
    [Fact]
    public async Task FolderRenamedInTheMountPoint_IsNotTakenForTheOneOnTheStorage()
    {
        Write(At("按年份整理", "2024", "某张专辑", "01.mp3"), "架子上的");
        Write(At("某部作品", "01.mp3"), "作品");
        string[] others = ["作品 1.mp3", "作品 2.mp3", "作品 3.mp3"]; // 只有两个同名的，看得出不是同一个文件夹
        foreach (var name in others) Write(At(name), "别的");
        MoveFolder(Folder, Detached);
        Write(At("残留的单曲.mp3"), "残留的");
        foreach (var name in new[] { "新建文件夹", "新建文件夹 (2)" }) Directory.CreateDirectory(At(name));
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        _storage.Hang(Folder);
        MoveFolder(At("新建文件夹"), At("按年份整理"));
        MoveFolder(At("新建文件夹 (2)"), At("某部作品"));
        await UntilAsync(() => Monitor.FindBeingRenamed().IsSupersetOf([At("按年份整理"), At("某部作品")]));
        Attach();
        await UntilAsync(() => Task.FromResult(IsRecovering), seconds: 60);
        _storage.Recover();
        await UntilAsync(() => QueuedNames().Contains(others[0]));
        await UntilAsync(() => !IsRecovering);
        Assert.Empty(Monitor.FindBeingRenamed());
        await Task.Delay(Settled);
        Assert.Equal([.. others, "某部作品"], QueuedNames().Order(StringComparer.Ordinal));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 露出来的挂载点里有和存储上的作品同名的，内容是别的。给它们改名，通知是真的，说的却不是记录里的那些，存储上的作品的收藏、入口和候选都不能跟着走。
    /// 接回来之后还在原处，在存储上真的改名时照样跟过去。
    /// </summary>
    [Theory]
    [InlineData("", false)]
    [InlineData("", true)] // 存储还没有接上时启动
    [InlineData("none", false)]
    [InlineData("none", true)]
    [InlineData("old record", true)] // 升级之前入库的，没有记过是哪个文件
    public async Task FolderRenamedInTheMountPoint_DoesNotTakeTheRecordsOfTheStorage(string kind, bool isStartedLater)
    {
        if (kind == "none") Mount("none");
        void Put(string name, string content) => File.SetLastWriteTimeUtc(Write(At(name.Split('/')), content), DateTime.UtcNow.AddDays(-content.Length));
        Put("A/01.mp3", "存储上的专辑里最大的一首");
        Put("A/02.mp3", "存储上单独登记的");
        Put("歌.mp3", "存储上等着确认的一首歌");
        Put("D/01.mp3", "存储上等着确认的一张专辑");
        Put("G/01.mp3", "存储上没有整张登记的专辑里的一首");
        await ImportAsync(At("A"), "专辑");
        await ImportAsync(At("A", "02.mp3"), "单曲");
        await StageAsync(At("歌.mp3"), "候选");
        await StageAsync(At("D"), "专辑的候选");
        await ImportAsync(At("G", "01.mp3"), "只登记了这一首");
        await ChooseAsync(1, At("A", "01.mp3"));
        await Use<MediaDbContext>().RunAsync(async db =>
        {
            if (kind == "old record") await db.MediaSources.ForEachAsync(source => source.FileKey = source.EntryFileKey = null);
            foreach (var media in await db.Medias.ToListAsync()) media.Favorites = [new Favorite { Name = "收藏 " + media.Title }];
            return await db.SaveChangesAsync();
        });
        Task<string[]> ReadAsync() => Use<MediaDbContext>().RunAsync(async db => (await db.MediaSources.AsNoTracking().Include(s => s.MediaBase!.Favorites).Where(s => s.Id <= 5).ToListAsync())
            .Select(s => $"{s.Id} {s.FullPath} {s.EntryFilePath} {s.FileKey} {s.MediaBase?.Favorites.Single().Name}").ToArray());
        var (before, rows) = (await ReadAsync(), await RowsAsync());

        async Task StartAsync()
        {
            Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
            await Monitor.AlignAsync(Folder, again: false, default);
        }
        if (!isStartedLater) await StartAsync();
        MoveFolder(Folder, Detached);
        var watching = isStartedLater ? Task.CompletedTask : WatchedAgainAsync(); // macOS 上马上就发现换了文件夹，晚一点才等就错过了
        Put("A/01.mp3", "挂载点里的");
        Put("A/02.mp3", "也是挂载点里的");
        Put("歌.mp3", "另一首");
        Put("D/01.mp3", "另一张");
        Put("G/01.mp3", "另一首歌");
        await Task.Delay(4000); // 改名之前早就在那里了
        await watching;
        if (isStartedLater) await StartAsync();
        MoveFolder(At("A"), At("B"));
        MoveFolder(At("D"), At("E"));
        MoveFolder(At("G"), At("H"));
        File.Move(At("歌.mp3"), At("另一首歌.mp3"));
        await UntilAsync(() => new[] { "B", "E", "H", "另一首歌.mp3" }.All(QueuedNames().Contains)); // 当作新放进来的
        Assert.Equal(before, await ReadAsync());

        Attach();
        await WatchedAgainAsync();
        await Task.Delay(1000);
        Assert.Equal(before, await ReadAsync());
        Assert.Equal(rows, await RowsAsync());
        Assert.Equal((At("A", "01.mp3"), null), await CheckEntryAsync(1));
        MoveFolder(At("A"), At("C"));
        MoveFolder(At("D"), At("F"));
        MoveFolder(At("G"), At("I"));
        File.Move(At("歌.mp3"), At("新歌.mp3"));
        await UntilRowsAsync("C = 专辑", "C/02.mp3 = 单曲", "F = 专辑的候选", "I/01.mp3 = 只登记了这一首", "新歌.mp3 = 候选");
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 刚改了名，正要去核对时存储断开了，看到的是露出来的挂载点。那里没有新的名字，不能当成改了名的已经不在了。
    /// 那里也有一个叫新名字的，不能当成换成了别的。接回来之后专辑和里面单独登记的歌都要跟过去。
    /// </summary>
    [Theory]
    [InlineData("none", false)]
    [InlineData("none", true)]
    [InlineData("number", false)] // 重新挂载之后标识变了一半，内容没有变
    [InlineData("number", true)]
    [InlineData("creation time", false)]
    [InlineData("creation time", true)]
    public async Task FolderRenamedRightBeforeTheStorageIsLost_KeepsItsRecords(string changed, bool isNameInTheMountPoint)
    {
        if (IsMac && changed == "number") return; // 编号变了的当作拷出来的另一份
        Mount(changed);
        Write(At("旧名字", "01.mp3"), "专辑里最大的一首");
        Write(At("旧名字", "02.mp3"), "单独登记的");
        Write(At("说明.txt"), "x");
        await ImportAsync(At("旧名字"), "专辑");
        await ImportAsync(At("旧名字", "02.mp3"), "单曲");
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default); // 开始时的核对也会去看新名字，要等到的是收到通知之后的那一次
        var looking = _storage.PauseAt(At("新名字"));
        MoveFolder(At("旧名字"), At("新名字"));
        await looking.Reached;
        MoveFolder(Folder, Detached);
        Write(At("残留的单曲.mp3"), "残留的");
        if (isNameInTheMountPoint) foreach (var name in new[] { "01.mp3", "02.mp3" }) Write(At("新名字", name), "挂载点里的 " + name);
        looking.Continue();
        await WatchedAgainAsync();
        await Task.Delay(1000);
        Mount(changed, again: true);
        Attach();
        await WatchedAgainAsync();
        await UntilRowsAsync("新名字 = 专辑", "新名字/02.mp3 = 单曲");

        // 又断开、恢复了一次，标识再变一次，也不会跑到别处
        MoveFolder(Folder, Detached);
        Write(At("新名字", "02.mp3"), "挂载点里同名的");
        await WatchedAgainAsync();
        Mount(changed);
        Attach();
        await WatchedAgainAsync();
        await Task.Delay(1000);
        Assert.Equal(["新名字 = 专辑", "新名字/02.mp3 = 单曲"], await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 作品改了名，它原来的名字又给了架子，后一次要等前一次先有结论，这时存储断开了。断开期间作品又改了一次名，标识认得出来。
    /// 两次改名都看完了才能核对记录，不然会跳过它们的名字，记录就一直指着架子。
    /// </summary>
    [Fact]
    public async Task WorkRenamedAgainWhileTheStorageIsAway_IsFollowedEvenIfItsNameWasReused()
    {
        Write(At("按年份整理", "2024", "某张专辑", "01.mp3"), "架子上的");
        Write(At("说明.txt"), "x");
        await ImportAsync(Path.GetDirectoryName(Write(At("作品", "01.mp3"), "作品"))!, "作品");
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        var looking = _storage.PauseAt(At("作品 改名"));
        await RenameAsync(("作品", "作品 改名"), ("按年份整理", "作品"));
        await looking.Reached;
        MoveFolder(Folder, Detached);
        Write(At("残留的单曲.mp3"), "残留的");
        looking.Continue();
        await WatchedAgainAsync();
        MoveFolder(Path.Combine(Detached, "作品 改名"), Path.Combine(Detached, "作品 又改名"));
        Attach();
        await WatchedAgainAsync();
        await UntilRowsAsync("作品 又改名 = 作品");
        await Task.Delay(Settled);
        Assert.DoesNotContain("作品", QueuedNames()); // 现在叫这个名字的是架子
        await Monitor.StopAsync(Folder);
    }

    /// <summary>没匹配上的来源改成了好认的名字，还没有来得及按新名字识别，存储就断开了。补扫只看登记过没有，不能指望它，接回来之后要接着等。</summary>
    [Fact]
    public async Task SourceRenamedRightBeforeTheStorageIsLost_IsIdentifiedOnceItIsBack()
    {
        await Use<SourceService>().RunAsync(s => s.AddMediaSourceAsync(new MediaSource(Write(At("看不懂的名字.mp3"), "内容"))));
        Write(At("说明.txt"), "x");
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        File.Move(At("看不懂的名字.mp3"), At("作品的名字.mp3"));
        await UntilRowsAsync("作品的名字.mp3 = ");
        MoveFolder(Folder, Detached);
        Write(At("残留的单曲.mp3"), "残留的");
        await WatchedAgainAsync();
        await Task.Delay(Settled);
        Assert.DoesNotContain("作品的名字.mp3", QueuedNames());
        Attach();
        await UntilAsync(() => QueuedNames().Contains("作品的名字.mp3"));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 开始监听的那一下，挂载点里刚好放进来一个和架子同名的、又有一个改成了作品的名字，存储接着就接上了。这一次没有监听成，
    /// 收到的通知说的是挂载点里的，不能算到存储上：架子不是刚放进来的，作品的记录也没有变。
    /// </summary>
    [Fact]
    public async Task NoticesFromAWatchThatNeverBegan_AreNotTakenForTheStorage()
    {
        Write(At("按年份整理", "2024", "某张专辑", "01.mp3"), "架子上的");
        await ImportAsync(Path.GetDirectoryName(Write(At("某部作品", "01.mp3"), "作品"))!, "作品");
        Write(At("别的作品.mp3"), "别的");
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        MoveFolder(Folder, Detached);
        Directory.CreateDirectory(At("新建文件夹"));
        var isAttached = false;
        _storage.Alter = (path, found) =>
        {
            if (path != Folder || isAttached) return found;
            isAttached = true;
            Write(At("按年份整理", "01.mp3"), "挂载点里同名的");
            MoveFolder(At("新建文件夹"), At("某部作品"));
            Thread.Sleep(IsMac ? 2500 : 500); // 等系统的通知
            Attach();
            return found;
        };
        await UntilAsync(() => isAttached);
        await UntilAsync(() => QueuedNames().Contains("别的作品.mp3"));
        await UntilAsync(() => !IsRecovering);
        // 之后放进来的分成两碟，里面没有直接放着歌，看上去和架子一样。它是新的，要识别，而且只识别一次
        Write(At("两碟专辑", "Disc 1", "01.mp3"), "第一碟");
        Write(At("两碟专辑", "Disc 2", "01.mp3"), "第二碟");
        await UntilAsync(() => QueuedNames().Contains("两碟专辑"));
        await Task.Delay(Settled);
        Assert.Equal(new[] { "两碟专辑", "别的作品.mp3" }.Order(), QueuedNames().Order());
        Assert.Equal(["某部作品 = 作品"], await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 存储上刚改了名，还没有核对完就断开了，要等它回来。正在开始监听露出来的挂载点时，那里同名的又改了一次名，存储接着就接上了，这一次没有监听成。
    /// 它收到的通知说的是挂载点里的，不能改写存储上正在等的那一次。不然恢复之后去找的是存储上没有的名字，收藏就一直留在原处。
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("none")]
    public async Task NoticesFromAWatchThatNeverBegan_DoNotChangeTheRenamesThatAreWaiting(string kind)
    {
        Mount(kind);
        foreach (var name in new[] { "01.mp3", "02.mp3", "03.mp3" }) Write(At("A", name), "存储上的 " + name);
        foreach (var name in new[] { "别的 1.mp3", "别的 2.mp3", "别的 3.mp3" }) Write(At(name), name); // 靠它们认得出接回来的是原来的存储
        await ImportAsync(At("A"), "专辑");
        await ImportAsync(At("A", "02.mp3"), "单曲");
        await StageAsync(At("A", "03.mp3"), "候选");
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        var looking = _storage.PauseAt(At("B"));
        MoveFolder(At("A"), At("B"));
        await looking.Reached;
        MoveFolder(Folder, Detached);
        foreach (var name in new[] { "01.mp3", "02.mp3", "03.mp3" }) Write(At("B", name), "挂载点里的 " + name);
        var (mounted, waiting) = (_storage.Alter!, default(string[]));
        _storage.Alter = (path, found) =>
        {
            if (path != Folder || waiting != null) return mounted(path, found);
            waiting = [];
            MoveFolder(At("B"), At("C"));
            Thread.Sleep(IsMac ? 2500 : 500); // 等系统的通知
            Attach();
            waiting = [.. Monitor.FindBeingRenamed()];
            return mounted(path, found);
        };
        looking.Continue();
        await UntilAsync(() => waiting is { Length: > 0 });
        Assert.Equal([At("B")], waiting);
        await UntilRowsAsync("B = 专辑", "B/02.mp3 = 单曲", "B/03.mp3 = 候选");
        await Task.Delay(Settled);
        Assert.Equal(new[] { "B = 专辑", "B/02.mp3 = 单曲", "B/03.mp3 = 候选" }.Order(), await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>开始监听的那一下，刚列完里面有什么，作品就改了名，又放进来了新的。存储好好的，这次监听成了，这时收到的通知都要处理，记录跟过去，新的也识别。</summary>
    [Fact]
    public async Task ChangesWhileSubscribing_AreHandledOnceTheWatchHasBegun()
    {
        Mount("none"); // 没有标识，补扫时认不出改了名的，只能靠通知
        await ImportAsync(Path.GetDirectoryName(Write(At("A", "01.mp3"), "专辑"))!, "专辑");
        Write(At("别的.mp3"), "别的");
        var (mounted, isChanged) = (_storage.Alter!, false);
        _storage.Alter = (path, found) =>
        {
            if (path != Folder || isChanged) return mounted(path, found);
            isChanged = true;
            MoveFolder(At("A"), At("B"));
            Write(At("新来的.mp3"), "新的");
            Thread.Sleep(IsMac ? 2500 : 500); // 等系统的通知
            return mounted(path, found);
        };
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        Assert.True(isChanged);
        await UntilRowsAsync("B = 专辑");
        await UntilAsync(() => QueuedNames().Contains("新来的.mp3"));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>开始监听的那一下，刚列完挂载点里面的，存储就接上了。列出来的和标识不是同一个文件夹的，要重新来过。</summary>
    [Fact]
    public async Task StorageAttachedWhileSubscribing_DoesNotMakeTheShelvesLookNew()
    {
        Write(At("按年份整理", "2024", "某张专辑", "01.mp3"), "架子上的");
        Write(At("别的作品.mp3"), "别的");
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        MoveFolder(Folder, Detached);
        Write(At("残留的单曲.mp3"), "残留的");
        var isAttached = false;
        _storage.Alter = (path, found) =>
        {
            if (path != Folder || isAttached) return found;
            isAttached = true;
            Attach();
            return found with { Identity = FileIdentity.Read(Folder) };
        };
        await UntilAsync(() => isAttached);
        await UntilAsync(() => QueuedNames().Contains("别的作品.mp3"));
        await UntilAsync(() => !IsRecovering);
        await Task.Delay(Settled);
        Assert.Equal(["别的作品.mp3"], QueuedNames());
        await Monitor.StopAsync(Folder);
    }

    [Fact]
    public async Task FolderCreatedInTheMountPoint_IsNotTakenForTheShelfOnTheStorage()
    {
        // 存储还没有接上，别的程序往挂载点里建了一个文件夹。等它写完的时候存储接上了，里面有一个同名的架子
        var shelf = At("按年份整理");
        Write(At("按年份整理", "2024", "某张专辑", "01.mp3"), "架子上的");
        Write(At("别的作品.mp3"), "别的");
        MoveFolder(Folder, Detached);
        Write(At("残留的单曲.mp3"), "残留的");
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        var checking = _storage.PauseAt(shelf);
        Directory.CreateDirectory(shelf);
        await checking.Reached;
        Attach();
        checking.Continue();
        await UntilAsync(() => QueuedNames().Contains("别的作品.mp3"));
        await Task.Delay(Settled);
        Assert.Equal(["别的作品.mp3"], QueuedNames());
    }

    /// <summary>启动时存储还没有接上，露着空的挂载点，文件系统又不提供标识。接上之后里面原来有什么没有看过，分不出来，架子都算早就在那里。</summary>
    [Fact]
    public async Task StorageAttachedAfterStartup_IsNotFullOfNewWorks()
    {
        Mount("none");
        Write(At("按年份整理", "2024", "某张专辑", "01.mp3"), "架子上的");
        Write(At("别的作品.mp3"), "别的");
        MoveFolder(Folder, Detached);
        Directory.CreateDirectory(Folder);
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        Attach();
        await UntilAsync(() => QueuedNames().Contains("别的作品.mp3"));
        await Task.Delay(Settled);
        Assert.Equal(["别的作品.mp3"], QueuedNames());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>断开之后露出来的是挂载点，监视改为看着它。接回来之后要和原来那块盘上的比，不能和挂载点的比：早就在那里的整理用的文件夹会全成了刚放进来的。</summary>
    [Theory]
    [InlineData("none", "empty")] // 文件系统不提供标识
    [InlineData("none", "mostly gone")] // 断开期间大部分都拿走了，和原来的对不太上
    [InlineData("none", "leftovers")] // 挂载点里也有一个同名的，看上去也像是那块盘
    [InlineData("number", "empty")] // 重新挂载之后编号会变
    [InlineData("", "empty")]
    public async Task MountPoint_DoesNotReplaceWhatWasSeenOnTheStorage(string changed, string what)
    {
        Write(At("按年份整理", "2024", "某张专辑", "01.mp3"), "架子上的");
        Write(At("别的作品.mp3"), "别的");
        string[] gone = what == "mostly gone" ? ["一", "二", "三", "四"] : [];
        foreach (var name in gone) Write(At(name, "01.mp3"), name);
        Mount(changed);
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);

        MoveFolder(Folder, Detached);
        Directory.CreateDirectory(Folder);
        if (what == "leftovers") Write(At("别的作品.mp3"), "残留的");
        await WatchedAgainAsync(); // 看着挂载点
        Write(Path.Combine(Detached, "两碟专辑", "Disc 1", "01.mp3"), "第一碟");
        Write(Path.Combine(Detached, "两碟专辑", "Disc 2", "01.mp3"), "第二碟");
        foreach (var name in gone) DeleteFolder(Path.Combine(Detached, name));
        Attach();
        if (changed == "number") Mount(changed, again: true);
        await UntilAsync(() => QueuedNames().Contains("两碟专辑"));
        await UntilAsync(() => !IsRecovering);
        await Task.Delay(Settled); // 等文件写完
        Assert.Equal(["两碟专辑"], QueuedNames().Where(name => name != "别的作品.mp3"));
    }

    [Theory]
    [InlineData("before", true)] // 存储接上了，监视还没有发现
    [InlineData("during", true)] // 正在重新监听
    [InlineData("after", true)] // 刚刚重新监听
    [InlineData("after", false)] // 断开的时候文件夹不见了，不是露出了挂载点
    public async Task ScanWhileTheStorageIsReattached_TakesOnlyWhatWasPutInMeanwhile(string moment, bool hasMountPoint)
    {
        var shelf = At("按年份整理");
        Write(At("按年份整理", "2024", "某张专辑", "01.mp3"), "架子上的");
        Write(At("别的作品.mp3"), "别的");
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));

        // 断开期间放进来一张分成两碟的专辑
        MoveFolder(Folder, Detached);
        if (hasMountPoint) Write(At("残留的单曲.mp3"), "残留的");
        await UntilAsync(() => IsRecovering);
        if (hasMountPoint) await UntilAsync(() => !IsRecovering);
        Write(Path.Combine(Detached, "两碟专辑", "Disc 1", "01.mp3"), "第一碟");
        Attach();

        // 扫描列到架子时停下，到了那个时候再继续
        var listing = _storage.PauseAt(shelf);
        var scan = await Use<FilesService>().RunAsync(s => s.IdentifyBatchMedia(Folder, new IdentificationOptions(), startMonitoring: false));
        var scanning = Root.GetRequiredService<UnifiedTaskService>().ExecuteParentTaskAsync(scan, null);
        await listing.Reached;
        var (switching, proceed) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new ManualResetEventSlim(moment != "during"));
        if (moment == "during")
        {
            _storage.Alter = (path, found) =>
            {
                if (path == Folder && switching.TrySetResult()) proceed.Wait();
                return found;
            };
            await switching.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        if (moment == "after")
        {
            await UntilAsync(() => IsRecovering);
            await UntilAsync(() => !IsRecovering);
        }
        listing.Continue();
        await scanning;
        proceed.Set();

        await UntilAsync(() => QueuedNames().Contains("两碟专辑"));
        await UntilAsync(() => !IsRecovering);
        await Task.Delay(Settled); // 重新监听之后还要等文件写完
        Assert.Equal(["两碟专辑"], QueuedNames().Where(name => name != "别的作品.mp3"));
    }
}
