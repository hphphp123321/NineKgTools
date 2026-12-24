using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Source;
using NineKgTools.Core.Services.Tasks;
using NineKgTools.Core.Services.Tasks.IdentificationTasks;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>放进监视文件夹的，写完之后都要识别，不管写了多久、等的时候发生了什么。早就在那里的架子不算。</summary>
public sealed class ArrivalTests() : RenameFixture(patience: IsMac ? 3 : 1, settle: 0.4)
{
    private async Task StartAsync()
    {
        Write(At("说明.txt"), "x");
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
    }

    /// <summary>存储停顿了一下，监视重新开始，里面的都还在。</summary>
    private async Task PauseAsync(Action? meanwhile = null)
    {
        _storage.Hang(Folder);
        await UntilAsync(() => Monitor.GetStatus(Folder)!.IsRecovering);
        meanwhile?.Invoke();
        _storage.Recover();
        await UntilAsync(() => !Monitor.GetStatus(Folder)!.IsRecovering);
    }

    private Task<MediaSource> RegisterAsync(string path) => Use<SourceService>().RunAsync(s => s.AddMediaSourceAsync(new MediaSource(path)));

    private async Task AssertQueuedAsync(params string[] names)
    {
        await UntilAsync(() => names.All(QueuedNames().Contains));
        await Task.Delay(Settled);
        Assert.Equal(names, QueuedNames().Where(name => name != "说明.txt")); // 早就在那里的，补扫时也会收
        await Monitor.StopAsync(Folder);
    }

    /// <summary>没匹配上的来源改成了好认的名字，还没有来得及按新名字识别，监视就重新开始了。补扫只看登记过没有，不能指望它。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnmatchedSourceThatIsRenamed_IsIdentifiedByItsNewName(bool hasPause)
    {
        await RegisterAsync(Write(At("看不懂的名字.mp3"), "内容"));
        await StartAsync();
        File.Move(At("看不懂的名字.mp3"), At("作品的名字.mp3"));
        await UntilRowsAsync("作品的名字.mp3 = ");
        if (hasPause) await PauseAsync();
        await AssertQueuedAsync("作品的名字.mp3");
    }

    /// <summary>系统的监听数量用完了，一直没能监听，扫描照常。扫描之前把记录对了过来，也要按新名字再识别一次。</summary>
    [Fact]
    public async Task UnmatchedSourceRenamedBeforeStartup_IsIdentifiedEvenIfTheFolderCannotBeWatched()
    {
        var identify = new SingleSourceIdentificationTask(Root.GetRequiredService<IServiceScopeFactory>(), Write(At("看不懂的名字.mp3"), "内容"), new IdentificationOptions()) { IsDiscovery = true };
        await Root.GetRequiredService<UnifiedTaskService>().ExecuteTaskImmediatelyAsync(identify); // 识别过，记下了是哪个文件
        File.Move(At("看不懂的名字.mp3"), At("作品的名字.mp3"));
        _storage.Alter = (path, found) => path == Folder && new StackTrace().ToString().Contains("Subscribe")
            ? throw new IOException("The configured user limit (128) on the number of inotify instances has been reached") : found;
        await StartUpAsync();
        Assert.Contains("inotify", Monitor.GetStatus(Folder)!.Problem);
        var tasks = Root.GetRequiredService<TaskMetadataStore>();
        var scan = tasks.GetActiveTaskIds().Single(id => tasks.Find(id)?.Task is BatchSourceIdentificationTask);
        await Root.GetRequiredService<UnifiedTaskService>().ExecuteParentTaskAsync(scan, null);
        await UntilRowsAsync("作品的名字.mp3 = ");
        await UntilAsync(() => QueuedNames().Contains("作品的名字.mp3"));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>删掉旧版，拷同名的新版。拷到一半存储停顿了一下，用户又把旧版的记录移除了，新的拷完了还是要识别。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FileThatIsStillBeingCopied_IsIdentifiedOnceItIsComplete(bool hasPause)
    {
        var old = await RegisterAsync(Write(At("作品.mp3"), "旧版"));
        await StartAsync();
        File.Delete(At("作品.mp3"));
        await using (var copying = new FileStream(At("作品.mp3"), FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite))
        {
            async Task CopyAsync()
            {
                for (var i = 0; i < 8; i++)
                {
                    await copying.WriteAsync(new byte[1000]);
                    await copying.FlushAsync();
                    await Task.Delay(200);
                }
            }
            await CopyAsync();
            if (hasPause) await PauseAsync();
            await CopyAsync();
            await Use<SourceService>().RunAsync(s => s.RemoveUnidentifiedAsync(old.Id));
            await CopyAsync();
            Assert.DoesNotContain("作品.mp3", QueuedNames());
        }
        await AssertQueuedAsync("作品.mp3");
    }

    /// <summary>先建好文件夹、起好名字，过一会儿才把几张碟拖进去。</summary>
    [Fact]
    public async Task FolderFilledAWhileAfterItWasMade_IsIdentified()
    {
        await StartAsync();
        Directory.CreateDirectory(At("新建文件夹"));
        await Task.Delay(300);
        Directory.Move(At("新建文件夹"), At("两碟专辑"));
        await Task.Delay(Settled);
        Assert.Empty(QueuedNames());
        Write(At("两碟专辑", "Disc 1", "01.mp3"), "第一碟");
        Write(At("两碟专辑", "Disc 2", "01.mp3"), "第二碟");
        await AssertQueuedAsync("两碟专辑");
    }

    /// <summary>两碟的专辑收下之后马上改了名，识别任务还在排队，没有登记过，记录跟不过去。新的名字要再识别一次，它不是改了名的架子。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AlbumRenamedBeforeItIsRegistered_IsIdentifiedByItsNewName(bool isPutInDuringAPause)
    {
        await StartAsync();
        if (isPutInDuringAPause) await PauseAsync(() => Write(At("两碟专辑", "Disc 1", "01.mp3"), "第一碟"));
        else Write(At("两碟专辑", "Disc 1", "01.mp3"), "第一碟");
        await UntilAsync(() => QueuedNames().Contains("两碟专辑"));
        await Task.Delay(300);
        Directory.Move(At("两碟专辑"), At("两碟专辑 限定版"));
        await AssertQueuedAsync("两碟专辑", "两碟专辑 限定版");
    }

    /// <summary>早就在那里的架子，监视重新开始时、用户给它改名时都还是架子。删掉之后放进来同名的专辑，就是新的。</summary>
    [Fact]
    public async Task ShelfThatIsRenamedOrReplaced_IsOnlyTakenWhenItIsAnother()
    {
        foreach (var shelf in new[] { "按年份整理", "合集" }) Write(At(shelf, "2024", "某张专辑", "01.mp3"), "架子上的");
        await StartAsync();
        await PauseAsync();
        Directory.Move(At("按年份整理"), At("按年份"));
        DeleteFolder(At("合集"));
        await Task.Delay(IsMac ? 1500 : 200);
        Write(At("合集", "Disc 1", "01.mp3"), "新专辑");
        await AssertQueuedAsync("合集");
    }

    /// <summary>开始监听的那一下，刚列完里面有什么，一个架子就改了名，另一个删掉了。收到通知时还不知道是哪个文件夹，知道之后要补上。</summary>
    [Fact]
    public async Task ShelfThatChangesWhileSubscribing_IsKeptTrackOf()
    {
        foreach (var shelf in new[] { "按年份整理", "合集" }) Write(At(shelf, "2024", "某张专辑", "01.mp3"), "架子上的");
        var isChanged = false;
        _storage.Alter = (path, found) =>
        {
            if (path != Folder || isChanged) return found;
            isChanged = true;
            Directory.Move(At("按年份整理"), At("按年份"));
            DeleteFolder(At("合集"));
            Thread.Sleep(IsMac ? 3000 : 500); // 等系统的通知
            return found;
        };
        await StartAsync();
        await PauseAsync(() => Write(At("合集", "Disc 1", "01.mp3"), "新专辑"));
        await AssertQueuedAsync("合集");
    }

    /// <summary>大文件拷了很久。以前只等两分钟，拷完就没有人管了。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ArrivalThatTakesLong_IsWaitedFor(bool isFolder)
    {
        var checker = new FileStabilityChecker(new StorageProbe { SettleInterval = TimeSpan.FromMilliseconds(10) }); // 平时的两百分之一
        var path = At("放进来的");
        var file = isFolder ? Path.Combine(path, "Disc 1", "01.mp3") : path;
        if (isFolder) Directory.CreateDirectory(path);
        else Write(file, "开头");
        var waiting = checker.WaitAsync(path, () => false, default);
        Assert.Equal(Stability.AlreadyWaiting, await checker.WaitAsync(path, () => false, default));
        if (isFolder) await Task.Delay(500);
        for (var i = 0; i < 1000 && !waiting.IsCompleted; i++)
        {
            if (i == 0) Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.AppendAllText(file, "内容");
            await Task.Delay(1);
        }
        var length = new FileInfo(file).Length;
        Assert.Equal(Stability.Ready, await waiting.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(length > 1000, $"才写了 {length} 就当作写完了");

        Assert.Equal(Stability.Ready, await checker.WaitAsync(Directory.CreateDirectory(At("空的")).FullName, () => true, default).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(Stability.Gone, await checker.WaitAsync(At("不在的"), () => false, default));
    }

    /// <summary>去看的那一刻存储正好断开，确认是哪个文件夹时又接上了，监视都没有发现。看到的“不在了”不算数。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StorageThatIsGoneForAnInstant_DoesNotMeanTheFileIsGone(bool isRenamed)
    {
        if (isRenamed) await ImportAsync(Write(At("旧名字.mp3"), "内容"), "作品");
        await StartAsync();
        var (path, gate, looks, isAway) = (At("新名字.mp3"), new Lock(), 0, false);
        _storage.Failing = at =>
        {
            lock (gate)
                if (isAway && at == Folder)
                {
                    Directory.Move(Folder + "-away", Folder);
                    isAway = false;
                }
                else if (at == path && ++looks == (isRenamed ? 1 : 2)) // 等写完时，先确认它有答复，再去看
                {
                    Directory.Move(Folder, Folder + "-away");
                    isAway = true;
                }
            return null;
        };
        if (isRenamed) File.Move(At("旧名字.mp3"), path);
        else Write(path, "内容");
        await UntilAsync(() => looks >= (isRenamed ? 1 : 2));
        if (isRenamed)
        {
            await Task.Delay(1000);
            await Monitor.ReconcileAsync(Folder); // 平时半分钟之后自己会再看
            await UntilRowsAsync("新名字.mp3 = 作品");
        }
        await AssertQueuedAsync(isRenamed ? [] : ["新名字.mp3"]);
    }

    /// <summary>可能要等上几天，不能每两秒就把硬盘上的都列一遍。</summary>
    [Theory]
    [InlineData("file", 10, 0, 2)]
    [InlineData("file", 100, 0, 5)]
    [InlineData("file", 3600, 0, 10)]
    [InlineData("folder", 3600, 1, 30)]
    [InlineData("folder", 36000, 20, 200)] // 列一遍就要二十秒
    [InlineData("empty folder", 36000, 0, 1800)]
    [InlineData("unreadable", 36000, 15, 10)]
    public void LongWaits_AreLookedAtLessOften(string what, int waited, int took, int expected)
    {
        var contents = what == "unreadable" ? null : new FileStabilityChecker.Contents(what != "file", 0, 0, default, what == "empty folder" ? null : "01.mp3");
        Assert.Equal(TimeSpan.FromSeconds(expected), new FileStabilityChecker(new StorageProbe()).GetDelay(contents, TimeSpan.FromSeconds(waited), TimeSpan.FromSeconds(took)));
    }

    /// <summary>先占好全部的位置再往里写，大小从头到尾都不变。往 Samba 上拷时修改时间一直在变，Windows 上写完之前别的程序不能打开。</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ArrivalWhoseSizeDoesNotChange_IsWaitedFor(bool isFolder, bool isLocked)
    {
        var checker = new FileStabilityChecker(new StorageProbe { SettleInterval = TimeSpan.FromMilliseconds(20) });
        var path = At("放进来的");
        if (isFolder) File.SetLastWriteTimeUtc(Write(Path.Combine(path, "已经拷完的.mp3"), "拷完的"), new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var file = Write(isFolder ? Path.Combine(path, "Disc 1", "01.mp3") : path, new string('x', 1000));
        var writing = isLocked ? new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.None) : null;
        var waiting = checker.WaitAsync(path, () => false, default);
        for (var i = 0; i < 50; i++)
        {
            if (!isLocked) File.SetLastWriteTimeUtc(file, new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(i * 4));
            await Task.Delay(10);
        }
        Assert.False(waiting.IsCompleted);
        writing?.Dispose();
        Assert.Equal(Stability.Ready, await waiting.WaitAsync(TimeSpan.FromSeconds(10)));
    }
}
