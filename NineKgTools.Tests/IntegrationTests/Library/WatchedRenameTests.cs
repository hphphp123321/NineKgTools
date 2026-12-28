using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Source;
using NineKgTools.Core.Services.Tasks;
using Xunit.Abstractions;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>监视文件夹里改名。系统的通知只有一次，处理却可能晚一点，这期间又有别的变化时，记录要跟到对的文件上，跟不准的留在原处。</summary>
public sealed class WatchedRenameTests(ITestOutputHelper output) : RenameFixture(patience: IsMac ? 3 : 1, output: output)
{
    [Theory]
    [InlineData(true)] // 手动添加的作品，没有作品页，补扫时认不出来
    [InlineData(false)] // 用户自己改选过的候选
    public async Task RenamedDuringAnOutage_KeepsItsRecordWhenTheStorageIsBack(bool imported)
    {
        var path = At("RJ123456");
        Write(Path.Combine(path, "01.mp3"), "01");
        await (imported ? ImportAsync(path, "用户自己填的") : StageAsync(path, "用户自己填的"));
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions { AutoAddToDatabase = true }));
        await Monitor.AlignAsync(Folder, again: false, default); // 开始监视时还要把登记过的对一遍，对到一半断开的话要等很久
        _storage.Hang(Folder);
        MoveFolder(path, At("社团 - 专辑 RJ123456"));
        await UntilAsync(() => Monitor.GetStatus(Folder)!.IsRecovering);
        _storage.Recover();
        await UntilRowsAsync("社团 - 专辑 RJ123456 = 用户自己填的");
        await UntilAsync(() => !Monitor.GetStatus(Folder)!.IsRecovering);
        await Task.Delay(1000);
        Assert.Empty(Root.GetRequiredService<TaskMetadataStore>().GetActiveTaskIds()); // 没有当成新的作品再识别一遍
        await Monitor.StopAsync(Folder);
    }

    /// <summary>通知说只改了大小写。不区分大小写的系统上，原来的写法也还找得到，存储不提供标识时，文件夹里只列得出一个就知道是同一个。</summary>
    [Fact]
    public async Task RenamedInCaseOnly_IsFollowedWithoutIdentity()
    {
        Mount("none");
        await ImportAsync(Write(At("Song.mp3"), "歌"), "作品");
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        MoveFolder(At("Song.mp3"), At("SONG.mp3"));
        await UntilRowsAsync("SONG.mp3 = 作品");
        await Monitor.StopAsync(Folder);
    }

    /// <summary>早就在那里的架子只改了大小写，里面的作品跟着，架子自己不能当成刚放进来的作品。</summary>
    /// <param name="isGoneFirst">NTFS 上先说原来的名字没有了，再说改了名。没有了的就是改名的这一个。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShelfRenamedInCaseOnly_IsNotTakenForANewWork(bool isGoneFirst)
    {
        _storage.IsSilent = true; // 由测试来说，在每个系统上都一样
        await ImportAsync(Path.GetDirectoryName(Write(At("Shelf", "Album", "01.mp3"), "歌"))!, "作品");
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        MoveFolder(At("Shelf"), At("SHELF"));
        _storage.Silent!.Rename("Shelf", "SHELF", isGoneFirst);
        await UntilRowsAsync("SHELF/Album = 作品");
        await Task.Delay(Settled);
        Assert.Empty(QueuedNames());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 没匹配上的来源改成了好认的名字，macOS 上只说了一半：一个没有了，一个出现了。记录要过几秒才核对出来跟过去，这时收到通知的那一边正在等它写完。
    /// 等完的时候看，登记过的就是它，内容也没有变，可是还没有按新的名字识别过，不能就这样算了。
    /// </summary>
    [Fact]
    public async Task UnmatchedWorkWithAGoodNewName_IsIdentifiedByIt()
    {
        (_storage.IsSilent, _storage.HasLooseNotices) = (true, true);
        Write(At("看不懂的名字.mp3"), "歌");
        await Root.GetRequiredService<UnifiedTaskService>().ExecuteTaskAsync(await ScanOnceAsync(), null);
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        MoveFolder(At("看不懂的名字.mp3"), At("作品的名字.mp3"));
        _storage.Silent!.Delete("看不懂的名字.mp3");
        _storage.Silent.Create("作品的名字.mp3");
        await UntilRowsAsync("作品的名字.mp3 = ");
        await UntilAsync(() => QueuedNames().Length > 0);
        await Task.Delay(1000);
        Assert.Equal(["作品的名字.mp3"], QueuedNames());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 刚改了名，还没有跟过去，又只改了大小写。没有记过是哪个文件的、换过内容的，要靠通知确定是它。NTFS 上先说没有了，说的就是接着改名的这一个，照样确定。
    /// </summary>
    /// <param name="kind">升级之前入库的，或者改过标签的。</param>
    [Theory]
    [InlineData("old record", false)]
    [InlineData("old record", true)]
    [InlineData("retagged", false)]
    [InlineData("retagged", true)]
    public async Task RenamedAgainInCaseOnly_IsStillFollowed(string kind, bool isGoneFirst)
    {
        _storage.IsSilent = true; // 由测试来说，在每个系统上都一样
        PretendTheyAreOld();
        await ImportAsync(Write(At("旧名.mp3"), "歌"), "作品");
        Write(At("别的.txt"), "x");
        if (kind == "old record") await ForgetRecordAsync(1);
        else Retag(At("旧名.mp3"));
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        Move((At("旧名.mp3"), At("Song.mp3")), (At("Song.mp3"), At("SONG.mp3")));
        _storage.Silent!.Rename("旧名.mp3", "Song.mp3");
        _storage.Silent.Rename("Song.mp3", "SONG.mp3", isGoneFirst);
        await UntilRowsAsync("SONG.mp3 = 作品");
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 改了名，又改了回来。记录跟到了中间的那个名字上，这时又按原来的名字识别了一次，改回来的通知要等它做完。这一次不能另外登记一条，不然记录就跟不回来了。
    /// </summary>
    [Fact]
    public async Task RenamedBackWhileTheSiteIsAsked_IsStillOneRecord()
    {
        _storage.IsSilent = true; // 通知什么时候到由测试决定
        await StageAsync(Write(At("作品.mp3"), "歌"), "作品");
        var before = await ReadSourcesAsync(1);
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        MoveFolder(At("作品.mp3"), At("改名.mp3"));
        _storage.Silent!.Rename("作品.mp3", "改名.mp3");
        await UntilRowsAsync("改名.mp3 = 作品");
        MoveFolder(At("改名.mp3"), At("作品.mp3"));
        var site = HoldSite(_ => AudioWork("又识别了一次", "1"));
        await Use<FilesService>().RunAsync(s => s.IdentifyDiscoveredAsync(At("作品.mp3"), new IdentificationOptions(), 0));
        var identifying = ExecuteQueuedAsync();
        await site.UntilAskedAsync();
        _storage.Silent.Rename("改名.mp3", "作品.mp3");
        await UntilAsync(async () => (await FindBeingRenamedAsync()).Contains(At("作品.mp3")));
        site.Answer();
        await identifying;
        await UntilRowsAsync("作品.mp3 = 作品");
        Assert.Equal(before, await ReadSourcesAsync(2));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 等着确认的，识别之后换成了另一个，监视看着换的。之后再给它改名，候选跟着走，可是它已经不是识别时的那一个了，入库时照样要请用户核对，不能因为改过名就看不出来。
    /// </summary>
    [Theory]
    [InlineData("作品.mp3", "改名.mp3")]
    [InlineData("专辑", "改名")]
    [InlineData("架子/作品.mp3", "改名的架子/作品.mp3")] // 改的是它上面的文件夹
    public async Task CandidateReplacedAndThenRenamed_IsStillCheckedWhenItIsApproved(string from, string to)
    {
        var path = At(from.Split('/'));
        var song = path.EndsWith(".mp3") ? path : Path.Combine(path, "01.mp3");
        await StageAsync(path.EndsWith(".mp3") ? Write(song, "识别时的那一个") : Path.GetDirectoryName(Write(song, "识别时的那一个"))!, "作品");
        Write(At("别的", "说明.txt"), "监视文件夹里还有别的");
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        File.Move(Write(Folder + "-另一个.mp3", "换上来的另一个，长得多"), song, overwrite: true);
        await Task.Delay(IsMac ? 5000 : 4000); // 改名之前早就在那里了
        MoveFolder(At(from.Split('/')[0]), At(to.Split('/')[0]));
        await UntilRowsAsync($"{to} = 作品");
        var draft = (await Use<PendingIdentificationService>().RunAsync(s => s.LoadDraftAsync(1)))!;
        var conflict = await Assert.ThrowsAsync<MediaConflictException>(() => Use<FilesService>().RunAsync(s => s.CommitAsync(draft)));
        Assert.True(conflict.IsFileReplaced, conflict.Message);
        Assert.Equal([$"{to} = 作品"], await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    [Theory]
    [InlineData(false)] // 批量改名的工具接连改的
    [InlineData(true)] // 存储断开了，恢复之后才核对
    public async Task FoldersThatChangeNamesInARow_KeepTheirOwnWorks(bool outage)
    {
        PretendTheyAreOld();
        foreach (var name in new[] { "A", "D", "E", "F" })
        {
            Write(At(name, "01.mp3"), $"{name} 里的");
            Directory.SetLastWriteTimeUtc(At(name), DateTime.UtcNow.AddHours(-1));
        }
        await ImportAsync(At("A"), "专辑 A");
        foreach (var name in new[] { "A", "E", "F" }) await ImportAsync(At(name, "01.mp3"), $"{name} 里的单曲");
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        if (outage) _storage.Hang(Folder);
        // A 改了两次，D 用了它中间的名字。E 和 F 互换了名字
        await RenameAsync(("A", "B"), ("B", "C"), ("D", "B"), ("E", "临时"), ("F", "E"), ("临时", "F"));
        if (outage)
        {
            await UntilAsync(() => Monitor.GetStatus(Folder)!.IsRecovering);
            _storage.Recover();
        }
        await UntilRowsAsync("C = 专辑 A", "C/01.mp3 = A 里的单曲", "E/01.mp3 = F 里的单曲", "F/01.mp3 = E 里的单曲");
        await Monitor.StopAsync(Folder);
    }

    /// <summary>两张专辑互换名字，里面有单独登记过的歌，另一张里也有同名的。歌要一直跟着自己的专辑，不能留在另一张里：它登记的位置上有东西，打开时看不出放错了。</summary>
    /// <param name="registered">登记了哪些。</param>
    /// <param name="isQuick">批量改名的工具接连改的，处理第一次的通知时三次都改完了。</param>
    [Theory]
    [InlineData("E F E/02.mp3", true)]
    [InlineData("E F E/02.mp3", false)]
    [InlineData("E E/02.mp3", true)]
    [InlineData("E/02.mp3 F/01.mp3", true)] // 专辑自己都没有登记过
    [InlineData("E/02.mp3 F/02.mp3", true)]
    public async Task SongsInsideAlbumsThatSwapNames_StayWithThem(string registered, bool isQuick)
    {
        PretendTheyAreOld();
        foreach (var name in new[] { "E", "F" })
        {
            foreach (var song in new[] { "01.mp3", "02.mp3" }) Write(At(name, song), $"{name} 里的 {song}" + new string(name[0], name == "E" ? 10 : 90));
            Directory.SetLastWriteTimeUtc(At(name), DateTime.UtcNow.AddHours(-1));
        }
        foreach (var path in registered.Split(' ')) await ImportAsync(At(path.Split('/')), "原来的 " + path);
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        foreach (var (from, to) in new[] { ("E", "临时"), ("F", "E"), ("临时", "F") })
        {
            await RenameAsync((from, to));
            if (!isQuick) await UntilAsync(async () => (await FindBeingRenamedAsync()).Count == 0);
        }
        await UntilRowsAsync([.. registered.Split(' ').Select(path => $"{(path[0] == 'E' ? 'F' : 'E')}{path[1..]} = 原来的 {path}")]);
        await Monitor.StopAsync(Folder);
    }

    [Fact]
    public async Task NewNameTakenByAnotherFolderWhileNotListening_DoesNotGetTheRecords()
    {
        // 改名之后存储断开，不再收得到通知。这期间改名的被拿走了，很久以前就有的另一个文件夹用了这个名字
        PretendTheyAreOld();
        foreach (var name in new[] { "A", "D" })
        {
            Write(At(name, "01.mp3"), $"{name} 里的");
            Directory.SetLastWriteTimeUtc(At(name), DateTime.UtcNow.AddHours(-1));
        }
        await ImportAsync(At("A"), "专辑 A");
        await ImportAsync(At("A", "01.mp3"), "A 里的单曲");
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        _storage.Hang(Folder);
        MoveFolder(At("A"), At("B"));
        await UntilAsync(() => Monitor.GetStatus(Folder)!.IsRecovering);
        await Task.Delay(500); // 监听器已经释放
        MoveFolder(At("B"), Folder + "-taken");
        MoveFolder(At("D"), At("B"));
        _storage.Recover();
        await UntilAsync(() => !Monitor.GetStatus(Folder)!.IsRecovering);
        await Task.Delay(500);
        Assert.Equal(["A = 专辑 A", "A/01.mp3 = A 里的单曲"], await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    [Fact]
    public async Task FileSavedByWayOfABackup_KeepsItsRecordInPlace()
    {
        // 不少软件这样保存：原文件改名留作备份，写好的临时文件再改成原来的名字
        var path = Write(At("作品.mp3"), "content");
        await ImportAsync(path, "作品");
        Assert.True(await Monitor.StartAsync(Folder, "watch", null));
        await Monitor.AlignAsync(Folder, again: false, default);
        Write(At("作品.mp3.new"), "content with new tags");
        _storage.Hang(Folder);
        File.Move(path, At("作品.mp3.old"));
        File.Move(At("作品.mp3.new"), path);
        await Task.Delay(300);
        _storage.Recover();
        await Task.Delay(1500);
        Assert.Equal(["作品.mp3 = 作品"], await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 没有在监视的时候，上面的架子只改了大小写，里面的一首又用改标签的软件改过：原文件留作备份，写好的放回原来的名字。变了写法的是架子，不是这一首，记录还在原来的名字上，不能跟到备份上。
    /// </summary>
    /// <param name="isUnclear">放回来的那一个，标识正好读不到。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SongSavedByWayOfABackupInsideARespelledShelf_KeepsItsRecordInPlace(bool isUnclear)
    {
        await ImportAsync(Write(At("Shelf", "Song.mp3"), "歌"), "作品");
        MoveFolder(At("Shelf"), At("SHELF"));
        Write(At("SHELF", "Song.new"), "歌，新的标签");
        File.Move(At("SHELF", "Song.mp3"), At("SHELF", "Song.bak.mp3"));
        File.Move(At("SHELF", "Song.new"), At("SHELF", "Song.mp3"));
        if (isUnclear) _storage.Alter = (place, found) => Path.GetFileName(place) == "Song.mp3" ? found with { Identity = null } : found;
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        Assert.Equal(["shelf/song.mp3 = 作品"], (await RowsAsync()).Select(row => row.ToLowerInvariant()));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 入库的改了名，原来的名字上马上又放进来一个，只有大小写不一样。改标签的软件放回来的写法不会变，所以它是另一个：记录跟着改了名的走，放进来的当作新的识别。
    /// </summary>
    /// <param name="isWatched">改名的时候正在监视。没有的话，重新开始时才核对。</param>
    /// <param name="looksAlike">放进来的一样大，修改时间也一样，它的标识正好又读不到。</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task AnotherOneUnderTheOldNameInAnotherCase_DoesNotKeepTheRecord(bool isWatched, bool looksAlike = false)
    {
        await ImportAsync(Write(At("Song.mp3"), "歌"), "作品");
        Write(At("说明.txt"), "x");
        Write(Folder + "-new.mp3", looksAlike ? "曲" : "另一首，长一些");
        if (looksAlike)
        {
            File.SetLastWriteTimeUtc(Folder + "-new.mp3", File.GetLastWriteTimeUtc(At("Song.mp3")));
            _storage.Alter = (place, found) => place == At("SONG.mp3") || place == At("Song.mp3") && File.Exists(At("改了名.mp3")) ? found with { Identity = null } : found;
        }
        async Task StartAsync()
        {
            Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
            await Monitor.AlignAsync(Folder, again: false, default);
        }
        if (isWatched) await StartAsync();
        MoveFolder(At("Song.mp3"), At("改了名.mp3"));
        MoveFolder(Folder + "-new.mp3", At("SONG.mp3"));
        if (!isWatched) await StartAsync();
        await UntilRowsAsync("改了名.mp3 = 作品");
        if (isWatched) await UntilAsync(() => QueuedNames().Contains("SONG.mp3"));
        await Task.Delay(Settled);
        Assert.DoesNotContain("改了名.mp3", QueuedNames());
        Assert.Equal(["改了名.mp3 = 作品"], await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    [Theory]
    [InlineData("silent")] // 没有答复
    [InlineData("mount point")] // 没有接上，挂载点是空的
    [InlineData("link")] // 没有接上，链接指向的位置不在了
    public async Task WorksOnAnotherStorageInside_FollowOnceItIsBack(string kind)
    {
        // 文件夹里单独接入了一块存储，改名时恰好没有接上。系统对它上面的文件回答的可能是“没有这个名字”，不是“读不到”。
        if (kind == "link" && OperatingSystem.IsWindows()) return; // 建目录链接要额外的权限
        var (before, remote, detached) = (At("影视"), Folder + "-remote", Folder + "-detached");
        var mount = Path.Combine(before, "网盘");
        Write(Path.Combine(before, "说明.txt"), "x");
        if (kind == "link") Directory.CreateSymbolicLink(mount, Directory.CreateDirectory(remote).FullName);
        await ImportAsync(Write(Path.Combine(mount, "作品.mp3"), "content"), "网盘上的");
        // 它是另一块存储：设备号不一样
        await Use<MediaDbContext>().RunAsync(async db =>
        {
            var source = await db.MediaSources.SingleAsync();
            source.FileKey = string.Join(':', source.FileKey!.Split(':').Select((part, i) => i == 1 ? "7f" : part));
            await db.SaveChangesAsync();
        });
        await ImportAsync(Write(Path.Combine(before, "换掉了.mp3"), "content"), "本地的");
        File.Delete(Path.Combine(before, "换掉了.mp3"));
        Write(Path.Combine(before, "换掉了.mp3"), "完全不同的另一个文件");
        if (kind == "link") MoveFolder(remote, detached);
        if (kind == "mount point") { MoveFolder(mount, detached); Directory.CreateDirectory(mount); }

        Assert.True(await Monitor.StartAsync(Folder, "watch", null));
        if (kind == "silent") _storage.Hang(At("影视 (2024)", "网盘"));
        MoveFolder(before, At("影视 (2024)"));
        await Task.Delay(2500);
        // 等着的时候又改了一次名
        MoveFolder(At("影视 (2024)"), At("影视 [2024]"));
        await Task.Delay(500);
        mount = At("影视 [2024]", "网盘");
        if (kind == "link") MoveFolder(detached, remote);
        if (kind == "mount point") { Directory.Delete(mount); MoveFolder(detached, mount); }
        _storage.Recover();
        Directory.SetLastWriteTimeUtc(Folder, DateTime.UtcNow.AddMinutes(20)); // 过了很久。第一次看就知道换掉了的，之后也不能跟过去
        await Monitor.ReconcileAsync(Folder);
        await UntilRowsAsync("影视 [2024]/网盘/作品.mp3 = 网盘上的", "影视/换掉了.mp3 = 本地的");
        await Monitor.StopAsync(Folder);
        if (kind == "link") Directory.Delete(remote, true);
    }

    [Fact]
    public async Task RenamesWaitingForEachOtherAtExit_AreAllFinished()
    {
        // 退出之后再也收不到这些通知。两个文件夹互换名字，退出时第一次改名正在核对，后面两次在等它
        foreach (var name in new[] { "E", "F" }) await ImportAsync(Write(At(name, "01.mp3"), $"{name} 里的"), $"{name} 里的单曲");
        Assert.True(await Monitor.StartAsync(Folder, "watch", null));
        var looking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _storage.Failing = path =>
        {
            if (Path.GetDirectoryName(path) == Folder && looking.TrySetResult()) Thread.Sleep(IsMac ? 2500 : 800);
            return null;
        };
        await RenameAsync(("E", "临时"), ("F", "E"), ("临时", "F"));
        await looking.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await Task.Delay(300);
        await Monitor.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(["E/01.mp3 = F 里的单曲", "F/01.mp3 = E 里的单曲"], await RowsAsync());
    }

    [Theory]
    [InlineData("replaced", true)] // 换过更好的版本，后来才改名
    [InlineData("fat", true)] // Windows 上的 FAT、exFAT：名字变长时文件编号就变了，改名也不更新上一级的修改时间
    [InlineData("fat", false)]
    [InlineData("fat, replaced", true)] // 换过更好的版本，文件编号和创建时间都变了
    [InlineData("fat, just copied", true)] // 改名之后才拷到这个名字上的，不能接管原来的记录
    [InlineData("fat, another at once", true)] // 改名之后删掉，马上又放了另一个上去，编号和创建时间都和原来的一样
    [InlineData("fat, another at once", false)]
    [InlineData("fat, put back", true)] // 同上，放上去的就是原来的那一份
    [InlineData("copy", true)] // macOS 拷文件时保留创建时间，那是另一份，不能接管原来的记录
    public async Task RenamedFile_IsRecognised(string kind, bool imported)
    {
        var (path, renamed) = (Write(At("作品.mp3"), "content"), At("一个长得多的新名字.mp3"));
        var index = "a";
        var created = new DateTime(2022, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        if (kind.StartsWith("fat")) _storage.Alter = (_, found) => found.Identity == null ? found : found with { Identity = $"win:1:{index}:{created.ToFileTimeUtc():x}" };
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (kind == "copy") _storage.Alter = (_, found) => found.Identity == null ? found : found with { Identity = $"mac:1:{index}:{now:x}:0" };
        await (imported ? ImportAsync(path, "作品") : StageAsync(path, "作品"));
        File.Move(path, renamed);
        if (kind == "replaced")
        {
            File.WriteAllText(renamed, "a better version");
            _storage.Alter = (_, found) => found.Identity is { } identity ? found with { Identity = Shift(identity, TimeSpan.FromHours(-1), index: "7f") } : found;
        }
        index = "b";
        var renaming = new Renaming(path, renamed);
        if (kind is "fat, another at once" or "fat, put back")
        {
            index = "a";
            if (kind == "fat, another at once") File.WriteAllText(renamed, "another");
            renaming.Note(renamed, null);
            renaming.Note(null, renamed);
        }
        else if (kind.StartsWith("fat, ")) created = kind == "fat, replaced" ? DateTime.UtcNow.AddMinutes(-5) : DateTime.UtcNow.AddSeconds(1);
        if (kind.StartsWith("fat")) Directory.SetLastWriteTimeUtc(Folder, DateTime.UtcNow.AddYears(-1));
        await Use<SourceService>().RunAsync(s => s.MoveAsync(path, renamed, default, renaming.LookNow()));
        Assert.Equal([(kind is "copy" or "fat, just copied" or "fat, another at once" ? "作品.mp3" : "一个长得多的新名字.mp3") + " = 作品"], await RowsAsync());
    }

    /// <summary>刚改了名，去核对时已经又改了一次，第二条通知还在路上。看到没有这个名字，不能就此认定已经没有了。每次差的时间不到一毫秒，所以多试几个。</summary>
    [Fact]
    public async Task RenamedAgainJustBeforeTheLook_IsStillFollowed()
    {
        if (IsMac) return; // 挨得这么近的，只会有一条通知
        const int count = 20;
        for (var i = 1; i <= count; i++) await ImportAsync(Write(At($"旧 {i}.mp3"), $"第 {i} 首"), $"第 {i} 首");
        Assert.True(await Monitor.StartAsync(Folder, "watch", null));
        await Monitor.AlignAsync(Folder, again: false, default);
        _storage.Failing = path =>
        {
            if (Path.GetFileName(path).StartsWith("新 ") && File.Exists(path)) File.Move(path, path.Replace("新 ", "最后 "));
            return null;
        };
        for (var i = 1; i <= count; i++) File.Move(At($"旧 {i}.mp3"), At($"新 {i}.mp3"));
        await UntilRowsAsync(Enumerable.Range(1, count).Select(i => $"最后 {i}.mp3 = 第 {i} 首").ToArray());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>改了名又删掉，马上放进来同名的。去核对时刚好没有，过一会儿又有了，不是存储读不到。当成读不到的话，之后和这个名字有关的改名都要跟着等半分钟。</summary>
    [Fact]
    public async Task NameThatComesBackDuringTheLook_IsLookedAtAgainAtOnce()
    {
        await ImportAsync(Path.GetDirectoryName(Write(At("作品", "01.mp3"), "内容"))!, "作品");
        Write(At("架子", "2024", "某张", "01.mp3"), "别的");
        Assert.True(await Monitor.StartAsync(Folder, "watch", null));
        await Monitor.AlignAsync(Folder, again: false, default);
        var (gate, deletedAt, isBack) = (new Lock(), default(DateTime?), false);
        _storage.Failing = path =>
        {
            if (path != At("新名字")) return null;
            lock (gate)
                if (deletedAt == null) // 第一次去看，刚好删掉
                {
                    DeleteFolder(path);
                    deletedAt = DateTime.UtcNow;
                }
                else if (!isBack && DateTime.UtcNow - deletedAt > TimeSpan.FromMilliseconds(200)) // 收到了删除的通知，又去看，看完才放进来
                {
                    isBack = true;
                    _ = Task.Delay(100).ContinueWith(_ => Write(At("新名字", "01.mp3"), "后来放进来的"));
                }
            return null;
        };
        MoveFolder(At("架子"), At("新名字"));
        await UntilAsync(() => File.Exists(At("新名字", "01.mp3")));
        await Task.Delay(IsMac ? 2000 : 500);
        await RenameAsync(("作品", "临时"));
        await UntilRowsAsync("临时 = 作品");
        await RenameAsync(("新名字", "作品"), ("临时", "新名字"));
        await UntilRowsAsync("新名字 = 作品");
        await Monitor.StopAsync(Folder);
    }
}
