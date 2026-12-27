using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Source;
using NineKgTools.Core.Services.Tasks;
using NineKgTools.Core.Services.Tasks.IdentificationTasks;
using NineKgTools.Core.Services.Websites;

namespace NineKgTools.Tests.IntegrationTests.Library;

// 两种写法是同一个架子，说明不了里面的每一首都还是原来的，登记过的一条一条地看。是旁边的另一个架子的，那里的入口、没有识别成的和移除过的，都和这一个没有关系。
public sealed partial class SpellingTests
{
    /// <summary>从站点识别一张专辑，直接入库。移到了别处的，凭作品页认得出是同一部，记录跟过去。</summary>
    private async Task IdentifyAlbumAsync(string path)
    {
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("专辑", "1") with { Links = [new("https://works.example/item/1")] });
        var result = await Root.GetRequiredService<UnifiedTaskService>().ExecuteTaskImmediatelyAsync(
            new SingleSourceIdentificationTask(Root.GetRequiredService<IServiceScopeFactory>(), path, new IdentificationOptions { AutoAddToDatabase = true }));
        Assert.True(result.Success, result.ErrorMessage);
    }

    /// <summary>专辑换了位置，等记录跟过去。</summary>
    /// <param name="how">noticed 是监视着改的名。closed 是关掉程序之后改的，重新启动才核对。identified 是移到了别的文件夹里，没有监视，重新识别的时候才认出来。</param>
    /// <returns>现在的位置。</returns>
    private async Task<string> MoveAlbumAsync(string album, string how)
    {
        var root = Path.GetDirectoryName(album)!;
        var place = how == "identified" ? Path.Combine(Directory.CreateDirectory(Path.Combine(root, "别处")).FullName, "X") : Path.Combine(root, "X");
        if (how != "noticed") MoveFolder(album, place);
        if (how == "identified") await IdentifyAlbumAsync(place);
        else
        {
            Settings.Source.WatchFolders = [root];
            await StartUpAsync();
            await Monitor.AlignAsync(root, again: false, default);
            if (how == "noticed") MoveFolder(album, place);
        }
        await UntilRowsAsync(Path.GetRelativePath(Folder, place).Replace('\\', '/') + " = 专辑");
        if (how != "identified") await Monitor.StopAsync(root);
        return place;
    }

    /// <summary>
    /// 区分大小写的文件夹里有两张只有大小写不一样的专辑，只登记了一张，入口选的是旁边那一张里的。登记的这一张换了位置之后，入口还是选的那一个，不能换成自己里面同名的。入口就在里面的照样跟过去。
    /// </summary>
    /// <param name="how">见 <see cref="MoveAlbumAsync"/>。</param>
    /// <param name="entry">inside 是选的自己里面的，beside 是旁边那一张里的，gone 是旁边那一张后来也拿走了，磁盘上哪一张都不在原来的位置上了。</param>
    [Theory]
    [InlineData("noticed", "beside")]
    [InlineData("closed", "beside")]
    [InlineData("identified", "beside")]
    [InlineData("noticed", "gone")]
    [InlineData("closed", "gone")]
    [InlineData("identified", "gone")]
    [InlineData("noticed", "inside")]
    [InlineData("closed", "inside")]
    [InlineData("identified", "inside")]
    public async Task EntryInTheFolderNextToIt_StaysThere(string how, string entry)
    {
        ClearWatchFolders();
        var root = At("区分");
        if (!await DistinguishCaseAsync(root)) return;
        var (album, beside) = (Path.Combine(root, "Album"), Path.Combine(root, "ALBUM"));
        Write(Path.Combine(album, "01.mp3"), "登记的这一张");
        Write(Path.Combine(beside, "01.mp3"), "旁边那一张，不一样");
        await IdentifyAlbumAsync(album);
        var chosen = Path.Combine(entry == "inside" ? album : beside, "01.mp3");
        await ChooseAsync(1, chosen);
        Task<string?> ReadMarkAsync() => Use<MediaDbContext>().RunAsync(db => db.MediaSources.Select(s => s.EntryFileKey).SingleAsync());
        var mark = await ReadMarkAsync();
        if (entry == "gone") MoveFolder(beside, Folder + "-拿走的");
        var place = await MoveAlbumAsync(album, how);
        if (entry == "gone") MoveFolder(Folder + "-拿走的", beside);
        var expected = entry == "inside" ? Path.Combine(place, "01.mp3") : chosen;
        Assert.Equal(Path.GetRelativePath(Folder, expected).Replace('\\', '/'), Assert.Single(await ReadSourcesAsync(1)).Entry);
        Assert.Equal((expected, null), await CheckEntryAsync(1));
        Assert.Equal(mark, await ReadMarkAsync()); // 记着的还是选的那一个
    }

    /// <summary>同上，启动的时候两张都不在：放着它们的存储没有接上，露出来的是空的挂载点，挂载点自己分不分大小写可能和它不一样。这时看不出入口在不在来源里面，不能改。</summary>
    [Fact]
    public async Task EntryInTheFolderNextToIt_StaysWhileBothAreAway()
    {
        ClearWatchFolders();
        var (root, away) = (At("区分"), Folder + "-断开的");
        if (!await DistinguishCaseAsync(root)) return;
        var (album, chosen) = (Path.Combine(root, "Album"), Write(Path.Combine(root, "ALBUM", "01.mp3"), "旁边那一张，不一样"));
        Write(Path.Combine(album, "01.mp3"), "登记的这一张");
        await ImportAsync(album, "专辑");
        await ChooseAsync(1, chosen);
        foreach (var name in new[] { "Album", "ALBUM" }) MoveFolder(Path.Combine(root, name), Path.Combine(Directory.CreateDirectory(Path.Combine(away, "上面那一层 " + (name == "Album"))).FullName, name));
        Settings.Source.WatchFolders = [root];
        await StartUpAsync();
        await Monitor.AlignAsync(root, again: true, default);
        await Monitor.StopAsync(root);
        foreach (var name in new[] { "Album", "ALBUM" }) MoveFolder(Path.Combine(away, "上面那一层 " + (name == "Album"), name), Path.Combine(root, name));
        Assert.Equal("区分/ALBUM/01.mp3", Assert.Single(await ReadSourcesAsync(1)).Entry);
        Assert.Equal((chosen, null), await CheckEntryAsync(1));
    }

    /// <summary>选入口的时候存储正好出错一下，看不出是不是同一个文件夹里的。照选的存，不能猜。</summary>
    [Fact]
    public async Task EntryChosenWhileTheStorageFails_IsSavedAsItWasChosen()
    {
        Write(At("Some album", "01.mp3"), "一首歌");
        await ImportAsync(At("Some album"), "专辑");
        var hasFailed = false;
        _storage.Failing = path => path == At("SOME ALBUM") && !hasFailed && (hasFailed = true) ? new IOException("网络断了一下") : null;
        await ChooseAsync(1, At("SOME ALBUM", "01.mp3"));
        Assert.Equal("SOME ALBUM/01.mp3", Assert.Single(await ReadSourcesAsync(1)).Entry);
    }

    /// <summary>入口选在作品外面。用户把两样整理到同一个文件夹里，重新识别之后入口还是选的那一个。里面同名的不是它的，不能拿来顶替。</summary>
    /// <param name="how">alone 是播放器原来的文件夹里只有它，搬走之后空了。another 是专辑里自己的，选的那一个删掉了。copied 是拷了一份进去，选的那一个还在，也没有标识说得出那是另一份。away 同 copied，这时放着选的那一个的盘没有接上，露出来的是空的挂载点。</param>
    [Theory]
    [InlineData("moved")]
    [InlineData("alone")]
    [InlineData("another")]
    [InlineData("copied")]
    [InlineData("away")]
    public async Task EntryMovedIntoTheAlbum_IsStillTheOneThatWasChosen(string how)
    {
        ClearWatchFolders();
        if (how is "copied" or "away") _storage.Alter = (path, found) => Path.GetFileName(path) == "run.txt" ? found with { Identity = null } : found;
        Write(At("专辑", "01.mp3"), "一首歌");
        var chosen = Write(At("移动硬盘", "播放器", "run.txt"), "选在外面的");
        if (how != "alone") Write(At("移动硬盘", "播放器", "说明.txt"), "x");
        else if (!FileIdentity.IsProof(FileIdentity.Read(chosen))) return; // 空文件夹可能是没有接上的挂载点，要标识证明
        await IdentifyAlbumAsync(At("专辑"));
        await ChooseAsync(1, chosen);
        var place = Path.Combine(Directory.CreateDirectory(At("整理过的")).FullName, "X");
        MoveFolder(At("专辑"), place);
        var together = Path.Combine(place, "run.txt");
        if (how is "moved" or "alone") File.Move(chosen, together);
        if (how == "another")
        {
            File.Delete(chosen);
            Write(together, "专辑里自己的，不是选的那一个");
        }
        if (how is "copied" or "away")
        {
            File.Copy(chosen, together);
            File.SetLastWriteTimeUtc(together, File.GetLastWriteTimeUtc(chosen));
        }
        if (how == "away")
        {
            MoveFolder(At("移动硬盘"), Folder + "-断开的");
            Directory.CreateDirectory(At("移动硬盘"));
        }
        await IdentifyAlbumAsync(place);
        if (how == "away")
        {
            Directory.Delete(At("移动硬盘"));
            MoveFolder(Folder + "-断开的", At("移动硬盘"));
        }
        Assert.Equal(["整理过的/X = 专辑"], await RowsAsync());
        var isMoved = how is "moved" or "alone";
        Assert.Equal(isMoved ? "整理过的/X/run.txt" : "移动硬盘/播放器/run.txt", Assert.Single(await ReadSourcesAsync(1)).Entry);
        var (path, problem) = await CheckEntryAsync(1);
        if (how == "another") Assert.Contains("请重新选择", problem);
        else Assert.Equal((isMoved ? together : chosen, null), (path, problem));
    }

    /// <summary>以前选入口时照选择框给的写法存，和来源只有大小写不一样。是同一个文件夹的，来源换了位置之后入口也跟着。</summary>
    /// <param name="how">见 <see cref="MoveAlbumAsync"/>。</param>
    [Theory]
    [InlineData("noticed")]
    [InlineData("closed")]
    [InlineData("identified")]
    public async Task EntrySavedInTheOtherSpelling_FollowsTheSource(string how)
    {
        ClearWatchFolders();
        Write(At("Some album", "第一碟", "01.mp3"), "一首歌");
        if (!Path.Exists(At("SOME ALBUM"))) return;
        await IdentifyAlbumAsync(At("Some album"));
        await ChooseAsync(1, At("Some album", "第一碟", "01.mp3"));
        await Use<MediaDbContext>().RunAsync(db => db.MediaSources.ExecuteUpdateAsync(set => set.SetProperty(s => s.EntryFilePath, At("SOME ALBUM", "第一碟", "01.mp3"))));
        var expected = Path.Combine(await MoveAlbumAsync(At("Some album"), how), "第一碟", "01.mp3");
        Assert.Equal((expected, null), await CheckEntryAsync(1));
    }

    /// <summary>同上，开始监视的时候这个名字上是另一个文件夹，例如存储断开时露出来的挂载点里同名的，说明不了原来的分不分大小写。先不改，等它回来。</summary>
    /// <param name="hasMark">选的时候记下了是哪一个文件。升级之前选的没有，看来源的标识。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EntrySavedInTheOtherSpelling_StaysWhileAnotherFolderIsThere(bool hasMark)
    {
        ClearWatchFolders();
        if (hasMark) Mount("none");
        Write(At("架子", "Some album", "01.mp3"), "一首歌");
        if (!Path.Exists(At("架子", "SOME ALBUM")) || !hasMark && !FileIdentity.IsProof(FileIdentity.Read(At("架子")))) return;
        await ImportAsync(At("架子", "Some album"), "专辑");
        if (hasMark) await ChooseAsync(1, At("架子", "Some album", "01.mp3"));
        await Use<MediaDbContext>().RunAsync(db => db.MediaSources.ExecuteUpdateAsync(set => set.SetProperty(s => s.EntryFilePath, At("架子", "SOME ALBUM", "01.mp3"))));
        MoveFolder(At("架子"), Folder + "-断开的");
        Write(At("架子", "Some album", "01.mp3"), "挂载点里的");
        foreach (var expected in new[] { "架子/SOME ALBUM/01.mp3", "架子/Some album/01.mp3" })
        {
            Settings.Source.WatchFolders = [At("架子")];
            await StartUpAsync();
            await Monitor.AlignAsync(At("架子"), again: true, default);
            await Monitor.StopAsync(At("架子"));
            Assert.Equal(expected, Assert.Single(await ReadSourcesAsync(1)).Entry);
            if (!Directory.Exists(Folder + "-断开的")) break;
            DeleteFolder(At("架子"));
            MoveFolder(Folder + "-断开的", At("架子"));
        }
    }

    /// <summary>同上，选的那个文件后来更新过，换成了新的，和记下的对不上。标识证明来源还是那一个，照样对好。</summary>
    /// <param name="isSong">来源就是这一首，不是放着它的专辑。自己换过标识，放着它的文件夹没有换。</param>
    /// <param name="changed">重新挂载之后标识里什么会变，见 <see cref="RenameFixture.Mount"/>。Samba 上往里面放东西，创建时间就变，编号不会。</param>
    [Theory]
    [InlineData(false, "")]
    [InlineData(true, "")]
    [InlineData(false, "creation time")]
    public async Task EntrySavedInTheOtherSpelling_IsAlignedAfterItWasUpdated(bool isSong, string changed)
    {
        ClearWatchFolders();
        if (changed.Length > 0) Mount(changed);
        var song = Write(At("Some album", "01.mp3"), "一首歌");
        if (!Path.Exists(At("SOME ALBUM")) || !FileIdentity.IsProof(FileIdentity.Read(At("Some album")))) return;
        await ImportAsync(isSong ? song : At("Some album"), "专辑");
        var mark = (await _storage.ReadAsync(song, () => FileMark.Read(song, _storage.Inspect)!.TakePrint(song))).Value!.ToString();
        await Use<MediaDbContext>().RunAsync(db => db.MediaSources.ExecuteUpdateAsync(set => set.SetProperty(s => s.EntryFilePath, At("SOME ALBUM", "01.mp3")).SetProperty(s => s.EntryFileKey, mark)));
        File.Delete(song);
        Write(song, "更新过的，长了不少，也不是原来那个文件了");
        if (changed.Length > 0) Mount(changed, again: true);
        Settings.Source.WatchFolders = [Folder];
        await StartUpAsync();
        await Monitor.AlignAsync(Folder, again: true, default);
        await Monitor.StopAsync(Folder);
        Assert.Equal("Some album/01.mp3", (await ReadSourcesAsync(1))[0].Entry);
    }

    /// <summary>同上，关掉程序之后改名的是上面那一层，它也登记过。原来的位置整个没有了，从现在的位置看得出入口就是选的那一个。</summary>
    [Fact]
    public async Task EntrySavedInTheOtherSpelling_FollowsTheFolderAroundIt()
    {
        ClearWatchFolders();
        Write(At("一套", "Some album", "01.mp3"), "一首歌");
        if (!Path.Exists(At("一套", "SOME ALBUM")) || !FileIdentity.IsProof(FileIdentity.Read(At("一套")))) return; // FAT 上里面的认不出来，见 UnnoticedRenames
        await ImportAsync(At("一套", "Some album"), "专辑");
        await ImportAsync(At("一套"), "一套");
        await ChooseAsync(1, At("一套", "Some album", "01.mp3"));
        await Use<MediaDbContext>().RunAsync(db => db.MediaSources.Where(s => s.Id == 1).ExecuteUpdateAsync(set => set.SetProperty(s => s.EntryFilePath, At("一套", "SOME ALBUM", "01.mp3"))));
        MoveFolder(At("一套"), At("另一套"));
        Settings.Source.WatchFolders = [Folder];
        await StartUpAsync();
        await Monitor.AlignAsync(Folder, again: true, default);
        await Monitor.StopAsync(Folder);
        Assert.Equal(["另一套 = 一套", "另一套/Some album = 专辑"], await RowsAsync());
        Assert.Equal((At("另一套", "Some album", "01.mp3"), null), await CheckEntryAsync(1));
    }

    /// <summary>登记一首站点没有答复的，等着以后再试。</summary>
    private async Task FailAsync(string path)
    {
        Settings.Tasks.RetryCount = 0;
        Website.RespondAsync = (_, _) => throw new TimeoutException();
        await Use<FilesService>().RunAsync(s => s.IdentifySingleMedia(path));
        await ExecuteQueuedAsync();
        Assert.Equal(SiteProblem.Timeout, Assert.Single(await FailuresAsync(path)).Problem);
    }

    private Task<IReadOnlyList<SiteFailure>> FailuresAsync(string path) => Use<MediaDbContext>().RunAsync(async db =>
        (await db.MediaSources.AsNoTracking().SingleAsync(s => s.FullPath == path)).SiteFailures ?? []);

    /// <summary>记下站点收到了哪些名字，都没有匹配。</summary>
    private ConcurrentQueue<string> ListenToSite()
    {
        var asked = new ConcurrentQueue<string>();
        Website.RespondAsync = (query, _) =>
        {
            asked.Enqueue(query.FileName);
            return Task.FromResult<WorkMetadata?>(null);
        };
        return asked;
    }

    /// <summary>
    /// 区分大小写的文件夹里，旁边只有大小写不一样的架子上有一首上次站点没有答复。只扫描这一个的时候不去重试那一个里的，它的失败信息也不变。
    /// 反过来，监视着的是这一个，启动时那一个里的不归它的扫描管，要另外重试，不能漏掉。
    /// </summary>
    [Theory]
    [InlineData("scan")]
    [InlineData("start")]
    public async Task FailedSongInTheShelfNextToIt_IsNotItsOwn(string how)
    {
        ClearWatchFolders();
        var root = At("区分");
        if (!await DistinguishCaseAsync(root)) return;
        var (failed, shelf) = (Write(Path.Combine(root, "Shelf", "A.mp3"), "一"), Path.Combine(root, "shelf"));
        await FailAsync(failed);
        var before = await ReadSourcesAsync(1);
        Write(Path.Combine(shelf, "B.mp3"), "二");
        var asked = ListenToSite();
        if (how == "scan")
        {
            await ScanAllAsync(shelf);
            Assert.Equal(["B.mp3"], asked);
            Assert.Equal(before, await ReadSourcesAsync(1));
            Assert.Single(await FailuresAsync(failed));
            Assert.Empty(Settings.Source.WatchFolders);
            return;
        }
        Settings.Source.WatchFolders = [shelf];
        await StartUpAsync();
        Assert.Contains("A.mp3", QueuedNames());
        await ExecuteQueuedAsync();
        Assert.Empty(await FailuresAsync(failed));
        await Monitor.StopAsync(shelf);
    }

    /// <summary>旁边那个架子里面有一层也单独监视着，现在没有答复。这一个里面也有同名的一层，它归这一个管：没有监听时改了名的照样跟过去，没有识别成的照样重试。</summary>
    [Fact]
    public async Task LayerWatchedInTheShelfNextToIt_IsNotItsOwn()
    {
        ClearWatchFolders();
        var root = At("区分");
        if (!await DistinguishCaseAsync(root)) return;
        var shelf = Path.Combine(root, "shelf");
        string In(string name) => Path.Combine(shelf, "一层", name);
        await ImportAsync(Write(In("旧的名字.mp3"), "登记过的"), "单曲");
        await FailAsync(Write(In("A.mp3"), "没有识别成的"));
        var other = Directory.CreateDirectory(Path.Combine(root, "Shelf", "一层")).FullName;
        _storage.Hang(other);
        Settings.Source.WatchFolders = [other, shelf];
        var asked = ListenToSite();
        await StartUpAsync();
        await Monitor.AlignAsync(shelf, again: false, default);
        File.Move(In("旧的名字.mp3"), In("新的名字.mp3")); // 系统只通知第一层的
        await Monitor.AlignAsync(shelf, again: true, default);
        await ExecuteScansAsync();
        Assert.Contains("A.mp3", asked);
        Assert.Contains("区分/shelf/一层/新的名字.mp3 = 单曲", await RowsAsync());
        foreach (var folder in Settings.Source.WatchFolders) await Monitor.StopAsync(folder);
    }

    /// <summary>反过来，是同一个架子的另一种写法，扫描时照样重试。</summary>
    [Fact]
    public async Task FailedSongInTheOtherSpelling_IsRetried()
    {
        ClearWatchFolders();
        await FailAsync(Write(At("Some shelf", "A.mp3"), "一"));
        if (!Path.Exists(At("SOME SHELF"))) return;
        var asked = ListenToSite();
        await ScanAllAsync(At("SOME SHELF"));
        Assert.Equal(["A.mp3"], asked);
        Assert.Equal(["Some shelf/A.mp3 = "], await RowsAsync());
        Assert.Empty(await FailuresAsync(At("Some shelf", "A.mp3")));
    }
}
