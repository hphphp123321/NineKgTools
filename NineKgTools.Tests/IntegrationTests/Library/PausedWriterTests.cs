using Microsoft.EntityFrameworkCore;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Source;
using Xunit.Abstractions;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>监视收下之后，那个位置上又变了：接着写完了，或者换成了别的。</summary>
public sealed class PausedWriterTests(ITestOutputHelper output) : PausedWriterFixture(output)
{
    /// <summary>
    /// 写的一边停下来很久，流一直开着，之后又接着写完。Windows 上看得出还有程序开着写，写完才收。Linux 和 macOS 上看不出来，会先收下一半，
    /// 写完之后要再核对一次：没有匹配上的重新识别，已入库和等着确认的换成写完之后的大小和内容，不能一直记着一半的样子。
    /// 等着确认的，入库之后也是写完之后的大小，写完之前就打开了页面的也一样。存储不提供标识时证明不了还是它，留着原来的记录，由用户核对。
    /// </summary>
    [Theory]
    [InlineData("unidentified", "")]
    [InlineData("pending", "")]
    [InlineData("opened", "")]
    [InlineData("imported", "")]
    [InlineData("pending", "none")]
    [InlineData("imported", "none")]
    public async Task FileWhoseWriterStopsForAWhile_IsCheckedOnceMoreWhenItIsComplete(string state, string kind)
    {
        if (kind == "none") Mount("none");
        await StartAsync();
        var path = At("作品.mp3");
        string[] queued = [];
        MediaDraft? opened = null;
        await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite))
        {
            await file.WriteAsync(new byte[1000]);
            await file.FlushAsync();
            if (OperatingSystem.IsWindows())
            {
                await Task.Delay(Settled * 2);
                Assert.Empty(QueuedAt(path));
            }
            else
            {
                await UntilTakenAsync(path);
                if (state == "imported") await ImportAsync(path, "作品");
                else if (state is "pending" or "opened") await StageAsync(path, "候选");
                else await IdentifyAgainAsync(path, []);
                if (state == "opened") opened = await OpenAsync(path);
                queued = QueuedAt(path);
            }
            await file.WriteAsync(new byte[5000]);
        }
        if (OperatingSystem.IsWindows())
        {
            await UntilTakenAsync(path);
            await Monitor.StopAsync(Folder);
            return;
        }
        await IdentifyAgainAsync(path, queued);
        var source = await FindAsync(path);
        Assert.Equal(kind == "", SeenFile.HasSameContent(source.FileKey, path));
        Assert.Equal(state == "imported" ? kind == "" ? 6000 : 1000 : null, source.MediaBase?.Size);
        await Task.Delay(Settled);
        Assert.Equal(queued, QueuedAt(path)); // 之后没有再变，不用又来一次
        if (state is "pending" or "opened")
        {
            Assert.Equal(kind == "", await CommitAsync(opened ?? await OpenAsync(path)) == null);
            source = await FindAsync(path);
            Assert.Equal((kind == "" ? 6000 : null, kind == ""), (source.MediaBase?.Size, SeenFile.HasSameContent(source.FileKey, path)));
        }
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 写完之后再核对的已经在排队了，轮到之前换成了另一首；或者正在核对，刚看完是哪个文件就换掉了。记下的还是原来那一个，不能换成后来的，也不能把两个文件的标识和大小拼在一起。
    /// 等着确认的入库时照样请用户核对，候选还在，已入库的大小不变。
    /// </summary>
    /// <param name="look">核对时第几次去看是哪个文件，刚看完就换掉。0 是轮到之前就换掉了。</param>
    [Theory]
    [InlineData("pending", "none", 0)]
    [InlineData("imported", "none", 0)]
    [InlineData("pending", "", 0)]
    [InlineData("pending", "", 1)]
    [InlineData("imported", "", 1)]
    [InlineData("imported", "", 2)]
    [InlineData("imported", "", 3)]
    public async Task FileReplacedBeforeItIsCheckedAgain_KeepsTheOriginalRecord(string state, string kind, int look)
    {
        Mount(kind);
        await StartAsync();
        var path = Write(At("作品.mp3"), "写了一半");
        await UntilTakenAsync(path);
        if (state == "imported") await ImportAsync(path, "作品");
        else await StageAsync(path, "候选");
        var queued = QueuedAt(path);
        File.AppendAllText(path, "，又接着写完了");
        var task = await UntilQueuedAgainAsync(path, queued);
        var before = await FindAsync(path); // macOS 上接着写的时候又通知了一遍，记下的可能已经是写完之后的
        if (look == 0)
        {
            Cover(path, "短");
            await Task.Delay(IsMac ? 2000 : 500); // 等通知处理完
        }
        var (mounted, looks) = (_storage.Alter!, 0);
        _storage.Alter = (place, found) =>
        {
            if (place == path && ++looks == look) Cover(path, "另一首，比写完之后的那一首还要长得多");
            return mounted(place, found);
        };
        await IdentifyAsync(task);
        Assert.True(looks >= look);
        _storage.Alter = mounted;
        var source = await FindAsync(path);
        Assert.Equal((before.FileKey, before.MediaBase?.Size), (source.FileKey, source.MediaBase?.Size));
        if (state == "pending")
        {
            Assert.Contains("不一样", await CommitAsync(path));
            Assert.Equal("候选", (await OpenAsync(path)).Preview.Title);
        }
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 下载工具先写成 .part，写完了再改成真正的名字；或者在旁边放一个记着进度的文件，写完了自己删掉。停了一会儿就收下、入库了的，写完之后大小和内容都要换成全部的。
    /// </summary>
    [Theory]
    [InlineData("renamed")] // 登记的就是正在下载的那个文件，改了名还在接着写
    [InlineData("renamed late")] // 写完之后再核对的已经提交了，还没有轮到，按原来的名字就找不到了
    [InlineData("renamed after a scan")] // 是扫描先收下的
    [InlineData("renamed inside")]
    [InlineData("progress file")]
    public async Task DownloadTakenHalfway_IsRememberedAsAWhole(string kind)
    {
        await StartAsync();
        var isFile = kind is "renamed" or "renamed late" or "renamed after a scan";
        var (work, whole) = isFile ? (At("电影.mkv"), At("电影.mkv")) : (At("游戏"), At("游戏", "数据.pak"));
        var part = Write(kind == "progress file" ? whole : whole + ".part", new string('一', 1000));
        if (kind == "progress file") Write(whole + ".aria2", "进度");
        var taken = isFile ? part : work;
        if (kind == "renamed after a scan") await ScanWhileWritingAsync(part, autoAdd: false);
        else await UntilTakenAsync(taken);
        await ImportAsync(taken, "作品");
        var queued = QueuedAt(work);
        File.AppendAllText(part, new string('二', 2000));
        if (kind == "renamed late") await UntilQueuedAgainAsync(part, QueuedAt(part));
        if (part != whole) File.Move(part, whole);
        else File.Delete(whole + ".aria2");
        if (isFile) await UntilRowsAsync("电影.mkv = 作品");
        if (kind == "renamed") File.AppendAllText(whole, "，最后一点");
        if (kind == "renamed late") await UntilAsync(async () => SeenFile.HasSameFiles((await FindAsync(work)).FileKey, _storage.DescribeWithIdentity(work).Content!)); // 记录先跟过来，再按新的名字换类别
        else await IdentifyAgainAsync(work, queued);
        var source = await FindAsync(work);
        Assert.True(SeenFile.HasSameFiles(source.FileKey, _storage.DescribeWithIdentity(work).Content!));
        Assert.Equal(new FileInfo(whole).Length, source.MediaBase!.Size);
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 下载工具在另一台电脑上，或者存储正好停顿了一下，写完之后改成真正的名字时没有通知。核对时记录跟了过去，大小和内容也要换成全部的，之后又接着写的还要再看。
    /// </summary>
    /// <param name="isScanned">是扫描先收下的。</param>
    [Theory]
    [InlineData("imported", false)]
    [InlineData("pending", false)]
    [InlineData("imported", true)]
    public async Task DownloadRenamedWithoutANotice_IsRememberedAsAWhole(string state, bool isScanned)
    {
        await StartAsync();
        var (part, whole) = (At("电影.mkv.part"), At("电影.mkv"));
        Write(part, new string('一', 1000));
        if (isScanned) await ScanWhileWritingAsync(part, autoAdd: false);
        else await UntilTakenAsync(part);
        if (state == "imported") await ImportAsync(part, "电影");
        else await StageAsync(part, "电影");
        await DisconnectAsync();
        File.AppendAllText(part, new string('二', 2000));
        File.Move(part, whole);
        _storage.Failing = null;
        Task<bool> IsWholeAsync() => Use<MediaDbContext>().RunAsync(async db => (await db.MediaSources.AsNoTracking().Include(s => s.MediaBase).SingleAsync()) is { FullPath: var path } source &&
            path == whole && SeenFile.HasSameContent(source.FileKey, whole) && (source.MediaBase == null || source.MediaBase.Size == new FileInfo(whole).Length));
        await UntilAsync(IsWholeAsync);
        var queued = QueuedAt(whole);
        File.AppendAllText(whole, "，最后一点");
        await IdentifyAgainAsync(whole, queued);
        Assert.True(await IsWholeAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>专辑只拷进来半首歌的时候就收下了，没有匹配上。拷完之后再识别一次，匹配上了自动入库，库里的大小是整张专辑的。</summary>
    [Fact]
    public async Task AlbumTakenHalfway_IsImportedAsAWhole()
    {
        Write(At("说明.txt"), "x");
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions { AutoAddToDatabase = true }));
        await Monitor.AlignAsync(Folder, again: false, default);
        Write(At("专辑", "01.mp3"), new string('一', 100));
        await UntilTakenAsync(At("专辑"));
        await IdentifyAgainAsync(At("专辑"), []);
        var queued = QueuedAt(At("专辑"));
        File.AppendAllText(At("专辑", "01.mp3"), new string('一', 2900));
        Write(At("专辑", "02.mp3"), new string('二', 2000));
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("专辑", "1"));
        await IdentifyAgainAsync(At("专辑"), queued);
        var (source, now) = (await FindAsync(At("专辑")), _storage.DescribeWithIdentity(At("专辑")).Content!);
        Assert.Equal((now.Size, true), (source.MediaBase?.Size, SeenFile.HasSameFiles(source.FileKey, now)));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>收下一半之后存储断开了一会儿，露出来的挂载点里有一个同名的。那不是它，等接回来、写完了，照样要再核对一次。</summary>
    [Fact]
    public async Task FileTakenHalfway_IsCheckedAgainEvenIfTheStorageWasAwayForAWhile()
    {
        await StartAsync();
        var path = Write(At("作品.mp3"), "写了一半");
        await UntilTakenAsync(path);
        await ImportAsync(path, "作品");
        var queued = QueuedAt(path);
        MoveFolder(Folder, Folder + "-detached");
        Write(At("残留的.txt"), "残留的");
        Write(path, "挂载点里同名的");
        await Task.Delay(TimeSpan.FromSeconds(9)); // 要安静一分钟才算写完，这里是六秒
        Assert.Equal(queued, QueuedAt(path));
        MoveFolder(Folder, Folder + "-mount");
        MoveFolder(Folder + "-detached", Folder);
        await UntilAsync(() => Monitor.FindWatched(Folder)?.Seen is { } seen && seen.Contains(path) && !seen.Contains(At("残留的.txt")));
        File.AppendAllText(path, "，又接着写完了");
        await IdentifyAgainAsync(path, queued);
        Assert.True(SeenFile.HasSameContent((await FindAsync(path)).FileKey, path));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>专辑拷到一半停下来，第二首只有一半。拷完之后，记下的换成全部的。中间扫描了一遍，也还要接着看。</summary>
    [Theory]
    [InlineData("pending", false)]
    [InlineData("imported", false)]
    [InlineData("imported", true)]
    public async Task AlbumWithASongWrittenHalfway_IsRememberedAsAWhole(string state, bool isScanned)
    {
        await StartAsync();
        Write(At("专辑", "01.mp3"), new string('一', 100));
        Write(At("专辑", "02.mp3"), new string('二', 50));
        await UntilTakenAsync(At("专辑"));
        if (state == "imported") await ImportAsync(At("专辑"), "专辑");
        else await StageAsync(At("专辑"), "候选");
        if (isScanned) await ScanAsync();
        var queued = QueuedAt(At("专辑"));
        File.AppendAllText(At("专辑", "02.mp3"), new string('二', 70)); // 比第一首还大了
        Write(At("专辑", "03.mp3"), new string('三', 80));
        await IdentifyAgainAsync(At("专辑"), queued);
        var source = await FindAsync(At("专辑"));
        var now = _storage.DescribeWithIdentity(At("专辑")).Content!;
        Assert.True(SeenFile.HasSameFiles(source.FileKey, now));
        if (state == "imported") Assert.Equal(now.Size, source.MediaBase!.Size);
        else Assert.Null(await CommitAsync(At("专辑")));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 收下之后没有多久，专辑里唯一的一首换成了别的，更短，或者更长。文件夹还是那一个，也没有它的通知，但这不是接着写完，入库时照样请用户核对。
    /// 排队再核对的时候还好好的，轮到之前才换掉的也一样。
    /// </summary>
    [Theory]
    [InlineData("", "短", false)]
    [InlineData("none", "短", false)]
    [InlineData("", "完全不相干的另一首，比原来的长得多", false)]
    [InlineData("", "完全不相干的另一首，比原来的长得多", true)]
    public async Task SongReplacedSoonAfterTheAlbumWasTaken_StillNeedsToBeReviewed(string kind, string other, bool isQueued)
    {
        if (kind == "none") Mount("none");
        await StartAsync();
        Write(At("专辑", "01.mp3"), "专辑里的歌");
        await UntilTakenAsync(At("专辑"));
        await StageAsync(At("专辑"), "候选");
        var (queued, before) = (QueuedAt(At("专辑")), (await FindAsync(At("专辑"))).FileKey);
        if (isQueued) File.AppendAllText(At("专辑", "01.mp3"), "，写完了");
        else Cover(At("专辑", "01.mp3"), other);
        var task = await UntilQueuedAgainAsync(At("专辑"), queued);
        if (isQueued) Cover(At("专辑", "01.mp3"), other);
        await IdentifyAsync(task);
        Assert.Equal(before, (await FindAsync(At("专辑"))).FileKey);
        Assert.Contains("01.mp3", await CommitAsync(At("专辑")));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 收下之后没有多久，启动程序和另一部的互换了，最大的数据文件没有换。再核对一次时不能把换过的入口记下来，打开时要说明它是哪一部的。
    /// 排队再核对的时候还好好的，轮到之前才互换的也一样。
    /// </summary>
    /// <param name="hasTools">还带着很多更大的程序，启动程序不在记下的那些代表文件里。</param>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LauncherSwappedSoonAfterTheGameWasTaken_IsStillNoticed(bool hasTools, bool isQueued)
    {
        void WriteGame(string name)
        {
            Write(At(name, "数据.pak"), new string('数', 1000) + name);
            for (var i = 0; hasTools && i < 12; i++) Write(At(name, $"工具 {i}.exe"), new string('工', 100 + i) + name);
            Write(At(name, "start.exe"), name + "的启动程序");
        }
        WriteGame("另一部");
        await ImportAsync(At("另一部"), "另一部");
        await ChooseAsync(1, At("另一部", "start.exe"));
        await StartAsync();
        WriteGame("作品");
        await UntilTakenAsync(At("作品"));
        await ImportAsync(At("作品"), "作品");
        await ChooseAsync(2, At("作品", "start.exe"));
        var (queued, before) = (QueuedAt(At("作品")), (await FindAsync(At("作品"))).EntryFileKey);
        if (isQueued) File.AppendAllText(At("作品", "数据.pak"), "，写完了");
        else Swap(At("作品", "start.exe"), At("另一部", "start.exe"));
        var task = await UntilQueuedAgainAsync(At("作品"), queued);
        if (isQueued) Swap(At("作品", "start.exe"), At("另一部", "start.exe"));
        await IdentifyAsync(task);
        Assert.Equal(before, (await FindAsync(At("作品"))).EntryFileKey);
        Assert.Contains("另一部", (await CheckEntryAsync(2)).Problem);
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 启动程序接着写完了，监视正在读它的时候，用户在另一个窗口改选了别的。记下的位置和内容要是同一个文件的，都是用户改选的那一个。
    /// 没有改选的，换成写完之后的。
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LauncherChosenWhileTheGameIsBeingCheckedAgain_IsKept(bool isChosen)
    {
        await StartAsync();
        Write(At("作品", "数据.pak"), new string('数', 1000));
        Write(At("作品", "start.exe"), "启动程序的一半");
        Write(At("作品", "另一个.exe"), "另一个启动程序");
        await UntilTakenAsync(At("作品"));
        await ImportAsync(At("作品"), "作品");
        await ChooseAsync(1, At("作品", "start.exe"));
        var queued = QueuedAt(At("作品"));
        File.AppendAllText(At("作品", "start.exe"), "，和后来写完的另一半");
        var task = await UntilQueuedAgainAsync(At("作品"), queued);
        if (isChosen)
        {
            var (reached, isChosenNow) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new ManualResetEventSlim());
            _storage.Alter = (place, found) =>
            {
                if (place == At("作品", "start.exe") && reached.TrySetResult()) isChosenNow.Wait(TimeSpan.FromSeconds(30));
                return found;
            };
            var checking = IdentifyAsync(task);
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await ChooseAsync(1, At("作品", "另一个.exe"));
            isChosenNow.Set();
            await checking;
        }
        else await IdentifyAsync(task);
        var (source, chosen) = (await FindAsync(At("作品")), At("作品", isChosen ? "另一个.exe" : "start.exe"));
        Assert.Equal(chosen, source.EntryFilePath);
        Assert.True(FileMark.Parse(source.EntryFileKey)!.HasSameContent(FileMark.Read(chosen, _storage.Inspect)!.TakePrint(chosen)));
        Assert.True(SeenFile.HasSameFiles(source.FileKey, _storage.DescribeWithIdentity(At("作品")).Content!)); // 别的照样换成写完之后的
        Assert.Equal((chosen, null), await CheckEntryAsync(1));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 登记过的位置上放进来了另一个同名的，写到一半停下来，之后又接着写完。它不是登记的那一个，不能把记录换掉。
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("none")]
    public async Task AnotherFileWrittenWithAPauseWhereOneWasRegistered_DoesNotTakeItsRecord(string kind)
    {
        if (OperatingSystem.IsWindows()) return; // 写完才收，不会先收下一半
        Mount(kind);
        var path = Write(At("作品.mp3"), "登记的那一个");
        await ImportAsync(path, "作品");
        var before = (await FindAsync(path)).FileKey;
        await StartAsync();
        File.Delete(path);
        await Task.Delay(IsMac ? 1500 : 300);
        await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite))
        {
            await file.WriteAsync(new byte[1000]);
            await file.FlushAsync();
            await IdentifyAgainAsync(path, []);
            await file.WriteAsync(new byte[5000]);
        }
        await IdentifyAgainAsync(path, []);
        Assert.Equal(before, (await FindAsync(path)).FileKey);
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// macOS 上文件接着写的时候，系统会再说一次新增。标识没有变，就是收下的那一个又写了些，记下的大小和内容要换成写完之后的。
    /// 标识变了的是盖上来的另一个，不能替用户认下来。
    /// 核对过之后，迟到的通知又说一次，没有再变过的不用又来一遍。
    /// </summary>
    [Theory]
    [InlineData("unidentified", true)]
    [InlineData("imported", true)]
    [InlineData("pending", true)]
    [InlineData("imported", false)]
    [InlineData("pending", false)]
    public async Task FileNoticedAgain_IsRememberedAsItIsNowOnlyIfItIsTheSameOne(string state, bool isSame)
    {
        _storage.HasLooseNotices = true;
        await StartAsync();
        var path = Write(At("作品.mp3"), "写了一半");
        await UntilTakenAsync(path);
        if (state == "imported") await ImportAsync(path, "作品");
        else if (state == "pending") await StageAsync(path, "候选");
        else await IdentifyAgainAsync(path, []);
        var (before, queued) = ((await FindAsync(path)).FileKey, QueuedAt(path));
        if (isSame) WriteMore(path, "，又接着写完了");
        else Cover(path, "写了一半，又接着写完了");
        await IdentifyAgainAsync(path, queued);
        var source = await FindAsync(path);
        Assert.Equal(isSame, SeenFile.HasSameContent(source.FileKey, path));
        Assert.Equal(isSame, before != source.FileKey);
        if (state == "imported") Assert.Equal(isSame, source.MediaBase!.Size == new FileInfo(path).Length);
        Touch(path);
        await Task.Delay(Settled * 2);
        Assert.Equal(queued, QueuedAt(path));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 系统说它自己改成了自己，其实还是收下的那一个。没有变过的不用再识别；又接着写了的只再识别一次，记下的换成写完之后的；之后再说一遍，也不用又来一次。
    /// </summary>
    [Fact]
    public async Task WorkSaidToBeRenamedToItself_IsIdentifiedOncePerChange()
    {
        _storage.HasLooseNotices = _storage.IsLooseNoticeSimulated = true;
        await StartAsync();
        var path = Write(At("作品.mp3"), "写了一半");
        await UntilTakenAsync(path);
        await ImportAsync(path, "作品");
        var queued = QueuedAt(path);
        async Task SayAsync()
        {
            _storage.Watcher!.RenameToItself("作品.mp3");
            await Task.Delay(Settled * 2);
        }
        await SayAsync();
        Assert.Equal(queued, QueuedAt(path));
        WriteMore(path, "，又接着写完了");
        await SayAsync();
        await IdentifyAgainAsync(path, queued);
        var source = await FindAsync(path);
        Assert.True(SeenFile.HasSameContent(source.FileKey, path));
        Assert.Equal(new FileInfo(path).Length, source.MediaBase!.Size);
        await SayAsync();
        Assert.Equal(queued, QueuedAt(path));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 存储断开了，露出来的挂载点里有一个同名的，系统把它又通知了一遍。它本来就不是登记的那一个，不能当成换上来的去识别，把登记的改写成它的。接回来之后，真的换上来的另一个才算。
    /// </summary>
    [Fact]
    public async Task FileInTheMountPointThatIsNoticedAgain_IsNotTakenForTheRegisteredOne()
    {
        _storage.HasLooseNotices = true;
        var path = Write(At("作品.mp3"), "存储上的");
        await Use<SourceService>().RunAsync(async s => await s.AddMediaSourceAsync(new MediaSource(path) { FileKey = await _storage.SeeAsync(path, default) }));
        await StartAsync();
        var before = (await FindAsync(path)).FileKey;
        async Task SwitchAsync(string to, string from)
        {
            MoveFolder(Folder, to);
            MoveFolder(from, Folder);
            await UntilAsync(() => Monitor.GetStatus(Folder)!.IsRecovering);
            await UntilAsync(() => !Monitor.GetStatus(Folder)!.IsRecovering);
        }
        Write(Path.Combine(Folder + "-mount", "作品.mp3"), "挂载点里同名的");
        await SwitchAsync(Folder + "-detached", Folder + "-mount");
        Touch(path);
        await Task.Delay(Settled * 2);
        Assert.Empty(QueuedAt(path));
        await SwitchAsync(Folder + "-mount", Folder + "-detached");
        Assert.Equal(before, (await FindAsync(path)).FileKey);
        Cover(path, "换上来的另一个");
        await IdentifyAgainAsync(path, []);
        Assert.True(SeenFile.HasSameContent((await FindAsync(path)).FileKey, path));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 一首接一首地拷，停了一会儿就收下了，识别的任务还在排队。这期间拷完了一首，又开始了下一首，登记的时候正好只有半首，收下的时候还没有它。都拷完之后，记下的要换成整张专辑的。
    /// </summary>
    /// <param name="isScanned">是扫描先收下的。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AlbumThatGoesOnWhileItIsQueued_IsRememberedAsAWhole(bool isScanned)
    {
        await StartAsync();
        var path = At("专辑");
        Write(At("专辑", "01.mp3"), new string('一', 1000));
        Write(At("专辑", "02.mp3"), new string('二', 100));
        if (isScanned) await ScanWhileWritingAsync(At("专辑", "02.mp3"), autoAdd: false);
        else await UntilTakenAsync(path);
        WriteMore(At("专辑", "02.mp3"), new string('二', 700));
        Write(At("专辑", "03.mp3"), new string('三', 200));
        await ImportAsync(path, "专辑"); // 这时候才登记
        var queued = QueuedAt(path);
        WriteMore(At("专辑", "03.mp3"), new string('三', 600));
        await IdentifyAgainAsync(path, queued);
        var (source, now) = (await FindAsync(path), _storage.DescribeWithIdentity(path).Content!);
        Assert.Equal((now.Size, true), (source.MediaBase?.Size, SeenFile.HasSameFiles(source.FileKey, now)));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>用户移除之后换成了另一个，看得出不是移除的那一个，照样识别。收到通知的和一直看着的两边都会看到，只提交一次。</summary>
    /// <param name="isNoticeLate">
    /// 收到通知的那一边慢一步，一直看着的那一边先提交。系统只说来了一个，没有说原来的没有了：Windows 会说，说了之后一直看着的那一边就不看了，所以由测试来说。
    /// </param>
    [Theory]
    [InlineData(false)] // 照系统说的
    [InlineData(true)]
    public async Task ReplacementOfARemovedSource_IsIdentifiedOnce(bool isNoticeLate)
    {
        _storage.IsSilent = isNoticeLate;
        await StartAsync();
        var path = Write(At("作品.mp3"), "第一个");
        _storage.Silent?.Create("作品.mp3");
        await UntilTakenAsync(path);
        await IdentifyAgainAsync(path, []);
        await RemoveAsync(path);
        var look = isNoticeLate ? _storage.PauseWhen("SeeAsync", path) : null;
        try
        {
            Cover(path, "换上来的第二个，长一些");
            _storage.Silent?.Create("作品.mp3");
            if (look != null) await look.Reached; // 停在提交之前
            await UntilTakenAsync(path);
        }
        finally { look?.Continue(); }
        await Task.Delay(Settled);
        await IdentifyAsync(Assert.Single(QueuedAt(path)));
        Assert.True(SeenFile.HasSameContent((await FindAsync(path)).FileKey, path));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>登记过的移出去又移了回来，还是那一个。监视正在等它写完，用户移除了它，不能又加回来。</summary>
    [Fact]
    public async Task WorkRemovedRightAfterItWasMovedBack_IsNotAddedBack()
    {
        await StartAsync();
        var (path, outside) = (Write(At("作品.mp3"), "一首歌"), Folder + "-外面的.mp3");
        await UntilTakenAsync(path);
        await ExecuteAsync(path);
        MoveFolder(path, outside);
        await UntilAsync(() => Monitor.FindWatched(Folder)!.FindNotice(path) == 0);
        MoveFolder(outside, path);
        await UntilAsync(() => Monitor.FindWatched(Folder)!.FindNotice(path) > 0);
        await RemoveAsync(path);
        await Task.Delay(Settled);
        Assert.Empty(QueuedAt(path));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 又写了一些，安静下来之后一直看着的那一边正要再提交一次，这时同名的换成了另一个，收到通知的那一边先提交了。只识别一遍，之后真的又接着写的，照样再识别一次。
    /// </summary>
    [Fact]
    public async Task ChangeFoundFromBothSides_IsIdentifiedOnce()
    {
        await StartAsync();
        var path = Write(At("作品.mp3"), "写了一半");
        await UntilTakenAsync(path);
        await IdentifyAgainAsync(path, []);
        var look = _storage.PauseWhen("SeeAsync", path);
        WriteMore(path, "，又写了一些");
        await look.Reached;
        Cover(path, "换成了另一首，比刚才的都长一些");
        var again = await UntilQueuedAgainAsync(path, []);
        look.Continue();
        await Task.Delay(Settled);
        Assert.Equal([again], QueuedAt(path));
        WriteMore(path, "，又接着写");
        await UntilQueuedAgainAsync(path, [again]);
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 收下之后，里面一样长的两首删掉了一首，或者换成了另一首。剩下的那一首不能替它抵账，已入库的大小、记下的内容都留着原来的，由用户核对。原来的文件真的又接着写了的，换成写完之后的。
    /// </summary>
    [Theory]
    [InlineData("imported", "deleted")]
    [InlineData("imported", "replaced")]
    [InlineData("imported", "written on")]
    [InlineData("pending", "deleted")]
    public async Task AlbumWithSongsOfTheSameLength_IsOnlyUpdatedWhenOneIsWrittenOn(string state, string what)
    {
        await StartAsync();
        var (path, song) = (At("专辑"), At("专辑", "02.mp3"));
        foreach (var (name, size) in new[] { ("01.mp3", 1000), ("02.mp3", 500), ("03.mp3", 500) })
            File.SetLastWriteTimeUtc(Write(At("专辑", name), new string('x', size)), DateTime.UtcNow.AddMinutes(-size - name[1]));
        await UntilTakenAsync(path);
        if (state == "imported") await ImportAsync(path, "专辑");
        else await StageAsync(path, "候选");
        var (before, queued) = ((await FindAsync(path)).FileKey, QueuedAt(path));
        if (what == "deleted") File.Delete(song);
        else if (what == "replaced") File.Move(Write(Folder + "-另一首", new string('y', 500)), song, overwrite: true);
        else WriteMore(song, new string('x', 300));
        await IdentifyAgainAsync(path, queued);
        var source = await FindAsync(path);
        Assert.Equal(what == "written on", before != source.FileKey);
        if (state == "imported") Assert.Equal(what == "written on" ? 2300 : 2000, source.MediaBase!.Size);
        await Monitor.StopAsync(Folder);
    }

    /// <summary>收下之后换成了另一个同名的。收到通知的那一边会识别它，原来那一个不用再看着，不能又提交一次。</summary>
    [Fact]
    public async Task FileReplacedAfterItWasTaken_IsIdentifiedOnceMore()
    {
        await StartAsync();
        Write(At("作品.mp3"), "旧版");
        await UntilTakenAsync(At("作品.mp3"));
        File.Delete(At("作品.mp3"));
        await Task.Delay(IsMac ? 1500 : 300);
        Write(At("作品.mp3"), "换上来的新版");
        await Task.Delay(TimeSpan.FromSeconds(IsMac ? 16 : 12)); // 收下之后又变过的，七八秒之后会再识别一次
        Assert.Equal(2, QueuedAt(At("作品.mp3")).Length);
        await Monitor.StopAsync(Folder);
    }
}
