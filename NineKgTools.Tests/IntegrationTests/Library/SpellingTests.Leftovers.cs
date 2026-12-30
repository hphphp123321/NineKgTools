using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Source;
using NineKgTools.Core.Services.Tasks;

namespace NineKgTools.Tests.IntegrationTests.Library;

// 监视的写法改过之后，已经换成了另一个的还留在以前的写法上，同一个位置上就有两种写法。别的照常核对、跟着改名，不受它影响。
public sealed partial class SpellingTests
{
    /// <summary>
    /// 只改了配置文件，磁盘上还是登记的写法，和没有改过一样，改过标签的也跟着改。磁盘上也改过的，里面叫原来的名字、大小只差一点的，是改过标签，也还是它。存储不提供标识，只能看内容。
    /// 入口选在作品外面、同一个架子里的，写法也一起改。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetaggedSongs_FollowTheShelf(bool isRenamedOnDisk)
    {
        ClearWatchFolders();
        Mount("none");
        var (song, album) = (new string('一', 100), At("Some shelf", "专辑"));
        foreach (var name in new[] { "01", "02" }) await ImportAsync(Write(At("Some shelf", name + ".mp3"), song + name), name);
        foreach (var name in new[] { "01", "02", "03" }) Write(Path.Combine(album, name + ".mp3"), song + name + name);
        await ImportAsync(album, "专辑");
        if (!Path.Exists(At("SOME SHELF"))) return;
        await ChooseAsync(1, Write(At("Some shelf", "说明.txt"), "入口选在外面"));
        Retag(At("Some shelf", "02.mp3"));
        foreach (var name in new[] { "01", "02", "03" }) Retag(Path.Combine(album, name + ".mp3"));
        if (isRenamedOnDisk) Move((At("Some shelf"), At("临时")), (At("临时"), At("SOME SHELF")));
        Settings.Source.WatchFolders = [At("SOME SHELF")];
        await StartUpAndScanAsync();
        Assert.Equal(["SOME SHELF/01.mp3 = 01", "SOME SHELF/02.mp3 = 02", "SOME SHELF/专辑 = 专辑"], (await RowsAsync()).Except(["SOME SHELF/说明.txt = "])); // 选的入口自己也会被扫描收下
        Assert.Equal("SOME SHELF/说明.txt", Assert.Single(await ReadSourcesAsync(1)).Entry);
        await Monitor.StopAsync(At("SOME SHELF"));
    }

    /// <summary>监视的写法和磁盘上的不一样，登记的是监视的写法。用户在选择框里点它，给出来的是磁盘上的写法，改过标签的也还是登记过的那一条。</summary>
    [Theory]
    [InlineData("")]
    [InlineData("none")]
    public async Task RetaggedSongPickedInTheSpellingOnTheDisk_IsStillTheSame(string identities)
    {
        ClearWatchFolders();
        Mount(identities);
        Write(At("Some shelf", "Song.mp3"), new string('一', 100));
        if (!Path.Exists(At("SOME SHELF"))) return;
        Settings.Source.WatchFolders = [At("SOME SHELF")];
        await ImportAsync(At("SOME SHELF", "Song.mp3"), "单曲");
        Retag(At("Some shelf", "Song.mp3"));
        await Use<FilesService>().RunAsync(s => s.IdentifySingleMedia(At("Some shelf", "Song.mp3")));
        await ExecuteQueuedAsync();
        Assert.Equal(["SOME SHELF/Song.mp3 = 单曲"], await RowsAsync());
    }

    /// <summary>
    /// 里面有两首换成了另一首。换上来的写法不一样的，原来的那一条也改成监视的写法，还是对不上现在的那一首，它单独登记。
    /// 写法一样的，只改了配置文件时和没有改过一样，跟着改。磁盘上也改过的，看得出不是它，留在以前的写法上，不然就指到新的上面了。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplacedSongs_AreToldApartByTheirNames(bool isRenamedOnDisk)
    {
        ClearWatchFolders();
        Mount("none");
        // FAT32 上刚删掉的短文件名马上再用，Windows 会还给它原来的写法，所以用长一点的
        foreach (var name in new[] { "Some song", "01", "02" }) await ImportAsync(Write(At("Some shelf", name + ".mp3"), "原来的 " + name), name);
        if (!Path.Exists(At("SOME SHELF"))) return;
        File.Delete(At("Some shelf", "Some song.mp3"));
        foreach (var name in new[] { "SOME SONG", "01" }) Write(At("Some shelf", name + ".mp3"), "换成了另一首，完全不一样，也长得多");
        if (isRenamedOnDisk) Move((At("Some shelf"), At("临时")), (At("临时"), At("SOME SHELF")));
        Settings.Source.WatchFolders = [At("SOME SHELF")];
        await StartUpAndScanAsync();
        string[] rows = ["SOME SHELF/02.mp3 = 02", "SOME SHELF/SOME SONG.mp3 = ", "SOME SHELF/Some song.mp3 = Some song"];
        Assert.Equal(rows.Concat(isRenamedOnDisk ? ["SOME SHELF/01.mp3 = ", "Some shelf/01.mp3 = 01"] : ["SOME SHELF/01.mp3 = 01"]).Order(), await RowsAsync());
        await Monitor.StopAsync(At("SOME SHELF"));
    }

    /// <summary>叫这个名字的文件夹换成了一个文件，不是登记的那一个，照常添加。</summary>
    [Fact]
    public async Task FolderReplacedByAFile_IsAnother()
    {
        ClearWatchFolders();
        Mount("none");
        Write(At("Some shelf", "Live.mp3", "01.mp3"), "里面的一首");
        await ImportAsync(At("Some shelf", "Live.mp3"), "文件夹");
        if (!Path.Exists(At("SOME SHELF"))) return;
        var before = await ReadSourcesAsync(1);
        Move((At("Some shelf"), At("临时")), (At("临时"), At("SOME SHELF")));
        DeleteFolder(At("SOME SHELF", "Live.mp3"));
        await StageAsync(Write(At("SOME SHELF", "Live.mp3"), "一首歌"), "文件");
        Assert.Equal(before, await ReadSourcesAsync(1));
        Assert.Equal(["SOME SHELF/Live.mp3 = 文件", "Some shelf/Live.mp3 = 文件夹"], await RowsAsync());
    }

    /// <summary>Samba 没有真正的创建时间，给出来的是修改时间，往文件夹里放过东西就会变。</summary>
    private void MountSamba() => _storage.Alter = (path, found) =>
    {
        if (found.Identity?.Split(':', 4) is not { } parts) return found;
        var modified = (Directory.Exists(path) ? Directory.GetLastWriteTimeUtc(path) : File.GetLastWriteTimeUtc(path)) - DateTime.UnixEpoch;
        parts[3] = $"{(long)modified.TotalSeconds:x}:{modified.Ticks % TimeSpan.TicksPerSecond * 100:x}";
        return found with { Identity = string.Join(':', parts) };
    };

    /// <summary>
    /// 架子在 Samba 上，说不出放着它们的还是不是登记时的那个文件夹。关掉程序之后架子改了写法，一首换成了另一首，留在以前的写法上，旁边的一首又改了名。
    /// 同一个文件夹登记着两种写法，不能把里面的都看成在两个位置上，改了名的照样跟过去。
    /// </summary>
    [Fact]
    public async Task SongRenamedNextToTheReplacedOne_StillFollows()
    {
        if (FileIdentity.Read(Folder)?.StartsWith("win:") != false) return; // NTFS 上认得出是哪个文件夹，不会留下来
        MountSamba();
        if (!await RespellShelfAsync("01", "02")) return;
        var before = await ReadSourcesAsync(1);
        File.Delete(At("SOME SHELF", "01.mp3"));
        Write(At("SOME SHELF", "01.mp3"), "换成了另一首，完全不一样，也长得多");
        File.Move(At("SOME SHELF", "02.mp3"), At("SOME SHELF", "New name.mp3"));
        await StartUpAndScanAsync();
        Assert.Equal(before, await ReadSourcesAsync(1));
        Assert.Equal(new[] { "SOME SHELF/01.mp3 = ", "SOME SHELF/New name.mp3 = 02", "Some shelf/01.mp3 = 01" }.Order(), await RowsAsync());
        await Monitor.StopAsync(At("SOME SHELF"));
    }

    /// <summary>换上来的那一首还没有登记就又改了名。留在以前写法上的是原来的那一首，不能跟着走。</summary>
    [Fact]
    public async Task SongThatReplacedIt_IsRenamedWithoutIt()
    {
        if (await ReplaceSongInRespelledShelfAsync(isStaged: false) is not { } before) return;
        Settings.Source.WatchFolders = [At("SOME SHELF")];
        await StartUpAsync();
        await Monitor.AlignAsync(At("SOME SHELF"), again: false, default);
        await Task.Delay(IsMac ? 6000 : 4000); // 改名之前早就在那里了
        File.Move(At("SOME SHELF", "01.mp3"), At("SOME SHELF", "03.mp3"));
        await UntilAsync(() => QueuedNames().Contains("03.mp3")); // 当作新放进来的
        Assert.Equal(before, await ReadSourcesAsync(1));
        Assert.Equal(new[] { "SOME SHELF/02.mp3 = 02", "Some shelf/01.mp3 = 01" }.Order(), await RowsAsync());
        await Monitor.StopAsync(At("SOME SHELF"));
    }

    /// <summary>换上来的那一首单独登记了，之后又写过一些，再改名。同样的名字上还有原来的那一条，留在以前的写法上，认不出来。不能连累这一首，它改名时照样相信通知。</summary>
    [Fact]
    public async Task SongRegisteredNextToTheLeftover_FollowsAfterItWasWrittenTo()
    {
        if (await ReplaceSongInRespelledShelfAsync(isStaged: false) is not { } before) return;
        Settings.Source.WatchFolders = [At("SOME SHELF")];
        await StartUpAsync();
        await Monitor.AlignAsync(At("SOME SHELF"), again: false, default);
        await ImportAsync(At("SOME SHELF", "01.mp3"), "新的");
        await Monitor.AlignAsync(At("SOME SHELF"), again: true, default);
        WriteMore(At("SOME SHELF", "01.mp3"), "又写了一点");
        await Task.Delay(IsMac ? 6000 : 4000); // 改名之前早就在那里了
        File.Move(At("SOME SHELF", "01.mp3"), At("SOME SHELF", "03.mp3"));
        await UntilRowsAsync("SOME SHELF/02.mp3 = 02", "SOME SHELF/03.mp3 = 新的", "Some shelf/01.mp3 = 01");
        Assert.Equal(before, await ReadSourcesAsync(1));
        await Monitor.StopAsync(At("SOME SHELF"));
    }

    /// <summary>
    /// 改名的那一首照另一种写法登记着，见 <see cref="SongRegisteredNextToTheOneItReplaced_FollowsItsOwnRename"/>。通知只有一次，核对的时候存储偶尔出错一下，不管是第几次看的时候，都要再看，不能当作不是它。
    /// </summary>
    /// <param name="failing">第几次看的时候出错。</param>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(0)]
    public async Task SongRegisteredNextToTheOneItReplaced_FollowsAfterAReadError(int failing)
    {
        if (await ReplaceSongInRespelledShelfAsync(isStaged: false) is not { } before) return;
        _storage.RetryAfter = TimeSpan.FromSeconds(1);
        Settings.Source.WatchFolders = [At("Some shelf")];
        await StartUpAsync();
        await Monitor.AlignAsync(At("Some shelf"), again: false, default);
        await StageAsync(At("SOME SHELF", "01.mp3"), "新的");
        await Task.Delay(IsMac ? 6000 : 4000); // 改名之前早就在那里了
        var (place, looks) = (At("Some shelf", "03.mp3"), 0);
        if (failing == 0) (place, failing) = (At("SOME SHELF", "01.mp3"), 1); // 出错的不是新的名字，是比较两种写法的时候
        _storage.Failing = path => path == place && Interlocked.Increment(ref looks) == failing ? new IOException("网络断了一下") : null;
        File.Move(At("Some shelf", "01.mp3"), At("Some shelf", "03.mp3"));
        await UntilRowsAsync("Some shelf/01.mp3 = 01", "Some shelf/02.mp3 = 02", "Some shelf/03.mp3 = 新的");
        Assert.Equal(before, await ReadSourcesAsync(1));
        await Monitor.StopAsync(At("Some shelf"));
    }

    /// <summary>同一个位置上登记着两条，打开原来的那一条之前说明那里现在是哪一首，新登记的照常打开。</summary>
    [Theory]
    [InlineData("")]
    [InlineData("none")]
    public async Task OpeningTheReplacedSong_TellsWhichOneIsThere(string identities)
    {
        ClearWatchFolders();
        Mount(identities);
        await ImportAsync(Write(At("Some song.mp3"), "一首歌"), "旧的");
        if (!File.Exists(At("SOME SONG.mp3"))) return;
        File.Delete(At("Some song.mp3"));
        await ImportAsync(Write(At("SOME SONG.mp3"), "换成了另一首，完全不一样，也长得多"), "新的");
        Assert.Equal(["SOME SONG.mp3 = 新的", "Some song.mp3 = 旧的"], await RowsAsync());
        Assert.Equal(("新的", null), (await FindOccupantAsync(1), await FindOccupantAsync(2)));
        Assert.Contains("现在是“新的”的文件", (await CheckEntryAsync(1)).Problem);
        Assert.Null((await CheckEntryAsync(2)).Problem);
    }

    /// <summary>里面有一层也单独监视着，配置文件里的写法和外面的不一样。那一层里登记的由它自己去对，外面的核对时不管，不然会改成外面的写法。</summary>
    [Fact]
    public async Task LayerWatchedInTheOtherSpelling_KeepsItsOwn()
    {
        ClearWatchFolders();
        var (shelf, layer) = (At("SOME SHELF"), At("Some shelf", "Layer"));
        await ImportAsync(Write(Path.Combine(layer, "旧的名字.mp3"), "一首歌"), "单曲");
        if (!Path.Exists(shelf) || !FileIdentity.IsProof(FileIdentity.Read(layer))) return; // FAT 上改了名的认不出来
        _storage.IsSilent = true; // 只看核对的时候归哪一个管
        Settings.Source.WatchFolders = [shelf, layer];
        await StartUpAsync();
        foreach (var folder in Settings.Source.WatchFolders) await Monitor.AlignAsync(folder, again: true, default);
        File.Move(Path.Combine(layer, "旧的名字.mp3"), Path.Combine(layer, "新的名字.mp3"));
        await Monitor.AlignAsync(shelf, again: true, default);
        Assert.StartsWith("Some shelf/Layer/", Assert.Single(await RowsAsync()));
        await Monitor.AlignAsync(layer, again: true, default);
        Assert.Equal(["Some shelf/Layer/新的名字.mp3 = 单曲"], await RowsAsync());
        foreach (var folder in Settings.Source.WatchFolders) await Monitor.StopAsync(folder);
    }

    /// <summary>上次站点没有答复的是一张分成几碟的专辑，扫描的规则不收它，靠登记过的补上。启动的时候监视的写法改过了，也只重试一次：由扫描带上，不用再单独提交。</summary>
    [Fact]
    public async Task FailedAlbumInTheOtherSpelling_IsRetriedOnce()
    {
        ClearWatchFolders();
        Write(At("Some shelf", "专辑", "第一碟", "01.mp3"), "一首歌");
        if (!Path.Exists(At("SOME SHELF"))) return;
        await FailAsync(At("Some shelf", "专辑"));
        var asked = ListenToSite();
        Settings.Source.WatchFolders = [At("SOME SHELF")];
        await StartUpAsync();
        Assert.DoesNotContain("专辑", QueuedNames());
        await Monitor.AlignAsync(At("SOME SHELF"), again: false, default);
        await ScanAllAsync(At("SOME SHELF"));
        Assert.Equal(["专辑"], asked);
        Assert.Equal(["SOME SHELF/专辑 = "], await RowsAsync());
        await Monitor.StopAsync(At("SOME SHELF"));
    }

    /// <summary>以前的版本照另一种大小写扫描，会把同一个又登记一遍。照现在的样子把那一条补上。</summary>
    /// <param name="title">那一条也入库了的标题，没有识别成的为空。</param>
    private async Task RegisterAgainAsync(string path, string? title = null)
    {
        var again = (await _storage.DescribeAsync(path, default)).Value!;
        if (title == null)
        {
            await Use<MediaDbContext>().RunAsync(db =>
            {
                db.MediaSources.Add(again);
                return db.SaveChangesAsync();
            });
            return;
        }
        var other = Write(At("先放在别处.mp3"), "先登记成别的，再改过去");
        await ImportAsync(other, title);
        await Use<MediaDbContext>().RunAsync(db => db.MediaSources.Where(s => s.FullPath == other).ExecuteUpdateAsync(set => set.SetProperty(s => s.FullPath, again.FullPath).SetProperty(s => s.EntryFilePath, again.EntryFilePath)
            .SetProperty(s => s.IsFolder, again.IsFolder).SetProperty(s => s.FileKey, again.FileKey)));
        File.Delete(other);
    }

    /// <summary>登记着两条，说的都是它，没有换过，收藏过的那一条照常打开，不能说成是另一条的文件。</summary>
    /// <param name="how">
    /// old 是升级之前入库的，没有记过是哪个文件，album 是整张专辑也这样，grown 是之后又放进去过一首，inside 是单独入库的一首、又登记的是放着它的专辑，song 同 inside，专辑原来也登记过。
    /// retagged 是两次登记之间改过标签，copied 是专辑拷过一份换了回来，其中一首改过标签。
    /// </param>
    [Theory]
    [InlineData("old")]
    [InlineData("album")]
    [InlineData("grown")]
    [InlineData("inside")]
    [InlineData("song")]
    [InlineData("retagged")]
    [InlineData("copied")]
    public async Task WorkRegisteredTwice_CanStillBeOpened(string how)
    {
        ClearWatchFolders();
        var (isAlbum, isInside, song) = (how is "album" or "grown" or "copied", how is "inside" or "song", new string('一', 100));
        string In(string shelf) => isAlbum ? At(shelf, "Album") : isInside ? At(shelf, "Album", "01.mp3") : At(shelf, "Song.mp3");
        if (isAlbum || isInside) foreach (var name in new[] { "01.mp3", "02.mp3", "03.mp3" }) Write(At("Some shelf", "Album", name), song + name);
        else Write(In("Some shelf"), song);
        if (!Path.Exists(At("SOME SHELF"))) return;
        await ImportAsync(In("Some shelf"), "收藏的");
        if (how == "song") await ImportAsync(At("Some shelf", "Album"), "专辑");
        if (how == "retagged") Retag(In("Some shelf"));
        else if (how == "copied")
        {
            MoveFolder(In("Some shelf"), Folder + "-拿走的");
            Directory.CreateDirectory(In("Some shelf"));
            foreach (var from in Directory.GetFiles(Folder + "-拿走的"))
            {
                var to = Path.Combine(In("Some shelf"), Path.GetFileName(from));
                File.Copy(from, to);
                File.SetLastWriteTimeUtc(to, File.GetLastWriteTimeUtc(from));
            }
            Retag(Path.Combine(In("Some shelf"), "03.mp3"));
        }
        else foreach (var id in how == "song" ? new[] { 1, 2 } : [1]) await ForgetRecordAsync(id);
        if (how == "grown")
        {
            await Task.Delay(3000); // FAT 上的时间只精确到两秒
            Write(Path.Combine(In("Some shelf"), "04.mp3"), song + "04.mp3");
        }
        await RegisterAgainAsync(isInside ? At("SOME SHELF", "Album") : In("SOME SHELF"), "又登记的");
        Assert.Null(await FindOccupantAsync(1));
        Assert.Null((await CheckEntryAsync(1)).Problem);
    }

    /// <summary>换上来的游戏用的是同一个引擎，大部分一模一样。标识说了是另一个文件夹，打开原来的那一部之前，照样说明那里现在是哪一部的。</summary>
    [Fact]
    public async Task GameReplacedByOneWithTheSameEngine_TellsWhichOneIsThere()
    {
        ClearWatchFolders();
        var time = DateTime.UtcNow.Date.AddDays(-30);
        string Put(string folder, string data)
        {
            foreach (var (name, content) in new[] { ("engine.dll", new string('e', 8000)), ("game.exe", data) }) File.SetLastWriteTimeUtc(Write(Path.Combine(folder, name), content), time);
            return folder;
        }
        await ImportAsync(Put(At("Some game"), new string('旧', 500)), "旧的");
        if (!Path.Exists(At("SOME GAME")) || !FileIdentity.IsProof(FileIdentity.Read(At("Some game")))) return;
        MoveFolder(At("Some game"), Folder + "-拿走的");
        await ImportAsync(Put(At("SOME GAME"), new string('新', 600)), "新的");
        Assert.Equal(("新的", null), (await FindOccupantAsync(1), await FindOccupantAsync(2)));
    }

    /// <summary>核对的时候有一首偶尔读错了，它又改过标签。过一会儿再看就看出来还是它，不能留在以前的写法上，不然接着扫描又会登记一条。</summary>
    /// <param name="failures">读错几次。</param>
    /// <param name="others">架子里接着的一块盘上还有这么多首，一直读不到。不能因为它们就不再看这一首。</param>
    /// <param name="isRetaggedLater">是之后才改的标签，再启动的时候以前的写法上只剩它一条，连架子是不是同一个都看不出来了。</param>
    [Theory]
    [InlineData(1, 0, false)]
    [InlineData(3, 0, false)]
    [InlineData(1, 40, false)]
    [InlineData(1, 0, true)]
    public async Task SongThatCannotBeReadOnce_IsRespelledAnyway(int failures, int others, bool isRetaggedLater)
    {
        ClearWatchFolders();
        Mount("none");
        foreach (var name in new[] { "01", "02" }) await ImportAsync(Write(At("Some shelf", name + ".mp3"), new string('一', 100) + name), name);
        if (!Path.Exists(At("SOME SHELF"))) return;
        for (var i = 0; i < others; i++) await RegisterAgainAsync(Write(At("Some shelf", "另一块盘", $"{i:00}.mp3"), $"第 {i} 首"));
        if (!isRetaggedLater) Retag(At("Some shelf", "02.mp3"));
        Move((At("Some shelf"), At("临时")), (At("临时"), At("SOME SHELF")));
        Settings.Source.WatchFolders = [At("SOME SHELF")];
        var (looks, locked) = (0, At("SOME SHELF", "另一块盘") + Path.DirectorySeparatorChar);
        _storage.Failing = path => path == At("SOME SHELF", "02.mp3") && Interlocked.Increment(ref looks) <= failures || path.StartsWith(locked) ? new IOException("网络断了一下") : null; // 先看的就是还是不是它
        await StartUpAndScanAsync();
        await Monitor.StopAsync(At("SOME SHELF"));
        Assert.True(looks > failures);
        if (isRetaggedLater)
        {
            Retag(At("SOME SHELF", "02.mp3"));
            await StartUpAndScanAsync();
            await Monitor.StopAsync(At("SOME SHELF"));
        }
        Assert.Equal(["SOME SHELF/01.mp3 = 01", "SOME SHELF/02.mp3 = 02"], (await RowsAsync()).Where(row => !row.Contains("另一块盘")));
    }

    /// <summary>专辑自己还留在以前的写法上，里面单独入库的一首照监视的写法登记着，是升级之前入库的，没有记过是哪个文件。专辑改了名，这一首也跟着：那里登记着的专辑就是放着它的这一张，不是别人的。</summary>
    /// <param name="shelf">专辑登记的架子叫什么。</param>
    /// <param name="album">专辑自己叫什么。改名之后哪种写法都没有了，看不出是不是同一个位置，只能从专辑的凭据看。</param>
    [Theory]
    [InlineData("Some shelf", "Album")]
    [InlineData("SOME SHELF", "ALBUM")]
    public async Task OldSongInTheAlbumLeftBehind_FollowsTheAlbum(string shelf, string album)
    {
        ClearWatchFolders();
        foreach (var name in new[] { "01", "02" }) Write(At("SOME SHELF", "Album", name + ".mp3"), "一首歌 " + name);
        if (!Path.Exists(At("Some shelf"))) return;
        await ImportAsync(At("SOME SHELF", "Album"), "专辑");
        await ImportAsync(At("SOME SHELF", "Album", "01.mp3"), "单曲");
        await ForgetRecordAsync(2);
        Settings.Source.WatchFolders = [At("SOME SHELF")];
        await StartUpAsync();
        await Monitor.AlignAsync(At("SOME SHELF"), again: false, default);
        await Use<MediaDbContext>().RunAsync(db => db.MediaSources.Where(s => s.Id == 1).ExecuteUpdateAsync(set => set.SetProperty(s => s.FullPath, At(shelf, album))));
        await Task.Delay(IsMac ? 6000 : 4000); // 改名之前早就在那里了
        MoveFolder(At("SOME SHELF", "Album"), At("SOME SHELF", "X"));
        await UntilRowsAsync("SOME SHELF/X = 专辑", "SOME SHELF/X/01.mp3 = 单曲");
        await Monitor.StopAsync(At("SOME SHELF"));
    }

    /// <summary>登记的名字和磁盘上的只有大小写不一样，还没有核对过，它又改了名。通知说的是磁盘上的写法，标识证明就是它，记录跟过去。</summary>
    [Fact]
    public async Task SongRegisteredInAnotherSpellingOfItsName_FollowsItsRename()
    {
        await ImportAsync(Write(At("Some song.mp3"), "一首歌"), "单曲");
        if (!File.Exists(At("SOME SONG.mp3")) || !FileIdentity.IsProof(FileIdentity.Read(At("Some song.mp3")))) return;
        Move((At("Some song.mp3"), At("临时.mp3")), (At("临时.mp3"), At("SOME SONG.mp3")));
        await RenameAndFollowAsync(At("SOME SONG.mp3"), At("New name.mp3"));
        Assert.Equal(["New name.mp3 = 单曲"], await RowsAsync());
    }

    /// <summary>同 <see cref="SongRegisteredNextToTheLeftover_FollowsAfterItWasWrittenTo"/>，不一样的是歌自己的名字：换上来的那一首只有大小写和原来的不一样，两条都照监视的写法登记着。</summary>
    [Fact]
    public async Task SongRegisteredNextToTheDeadOne_FollowsAfterItWasWrittenTo()
    {
        ClearWatchFolders();
        Mount("none");
        await ImportAsync(Write(At("Some song.mp3"), "旧的一首"), "旧的");
        if (!File.Exists(At("SOME SONG.mp3"))) return;
        File.Delete(At("Some song.mp3"));
        await ImportAsync(Write(At("SOME SONG.mp3"), "新的一首，完全不一样，也长得多"), "新的");
        Settings.Source.WatchFolders = [Folder];
        await StartUpAsync();
        await Monitor.AlignAsync(Folder, again: true, default);
        WriteMore(At("SOME SONG.mp3"), "又写了一点");
        await Task.Delay(IsMac ? 6000 : 4000); // 改名之前早就在那里了
        File.Move(At("SOME SONG.mp3"), At("New name.mp3"));
        await UntilRowsAsync("New name.mp3 = 新的", "Some song.mp3 = 旧的");
        await Monitor.StopAsync(Folder);
    }

    /// <summary>同 <see cref="SongRegisteredNextToTheOneItReplaced_FollowsItsOwnRename"/>，改名的是放着它们的文件夹，里面的歌各自登记过。换上来的那一首跟着走，原来的留在原处，没有换过的照常跟着走。</summary>
    [Fact]
    public async Task SongRegisteredNextToTheOneItReplaced_FollowsTheFolder()
    {
        ClearWatchFolders();
        Mount("none"); // 有标识的，同一个文件夹里叫这个名字的换过也还是它，不会登记成两条
        foreach (var name in new[] { "01", "02" }) await ImportAsync(Write(At("Some shelf", "专辑", name + ".mp3"), "原来的 " + name), name);
        if (!Path.Exists(At("SOME SHELF"))) return;
        Move((At("Some shelf"), At("临时")), (At("临时"), At("SOME SHELF")));
        File.Delete(At("SOME SHELF", "专辑", "01.mp3"));
        Write(At("SOME SHELF", "专辑", "01.mp3"), "换成了另一首，完全不一样，也长得多");
        Settings.Source.WatchFolders = [At("Some shelf")];
        await StartUpAsync();
        await Monitor.AlignAsync(At("Some shelf"), again: false, default);
        await ImportAsync(At("SOME SHELF", "专辑", "01.mp3"), "新的");
        Assert.Equal(new[] { "SOME SHELF/专辑/01.mp3 = 新的", "Some shelf/专辑/01.mp3 = 01", "Some shelf/专辑/02.mp3 = 02" }.Order(), await RowsAsync());
        await Task.Delay(IsMac ? 6000 : 4000); // 改名之前早就在那里了
        MoveFolder(At("Some shelf", "专辑"), At("Some shelf", "X"));
        await UntilRowsAsync("Some shelf/专辑/01.mp3 = 01", "Some shelf/X/01.mp3 = 新的", "Some shelf/X/02.mp3 = 02");
        await Monitor.StopAsync(At("Some shelf"));
    }

    /// <summary>
    /// 换上来的那一首单独登记了，写法和原来的只有大小写不一样，之后又正好改成了原来那一首的名字。那个名字已经登记着原来的那一首，所以两条都没有动。
    /// 它再改名的时候，通知说的就是原来那一首登记的写法。跟着走的是能证明是它的那一条，原来的留在原处，收藏不能跑到它上面去。
    /// </summary>
    /// <param name="isAlbum">是整张专辑，原来的那一张里还有一首单独登记过。</param>
    [Theory]
    [InlineData(false, false, "")]
    [InlineData(false, false, "none")]
    [InlineData(false, true, "")]
    [InlineData(false, true, "none")]
    [InlineData(true, false, "")]
    [InlineData(true, false, "none")]
    public async Task SongThatTookTheNameOfTheDeadOne_FollowsItsNextRename(bool isAlbum, bool isStaged, string identities)
    {
        ClearWatchFolders();
        Mount(identities);
        string In(string name) => At(isAlbum ? name : name + ".mp3");
        string Put(string name, string content) => isAlbum ? Path.GetDirectoryName(Write(At(name, "01.mp3"), content))! : Write(In(name), content);
        Task RegisterAsync(string path, string title) => isStaged ? StageAsync(path, title) : ImportAsync(path, title);
        await RegisterAsync(Put("Some song", "原来的一首"), "旧的");
        if (!Path.Exists(In("SOME SONG"))) return;
        if (isAlbum) await RegisterAsync(At("Some song", "01.mp3"), "旧的一首");
        if (isAlbum) DeleteFolder(In("Some song"));
        else File.Delete(In("Some song"));
        await RegisterAsync(Put("SOME SONG", "换上来的另一首，完全不一样，也长得多"), "新的");
        Settings.Source.WatchFolders = [Folder];
        await StartUpAsync();
        await Monitor.AlignAsync(Folder, again: true, default);
        await Task.Delay(IsMac ? 6000 : 4000); // 改名之前早就在那里了
        MoveFolder(In("SOME SONG"), In("Some song"));
        if (!SourcePresence.IsExact(In("Some song"))) return; // FAT 上直接只改大小写，还是原来的写法
        await Task.Delay(IsMac ? 9000 : 6000); // 安静三秒之后会核对一遍
        string Name(string path) => isAlbum ? path : path + ".mp3";
        string[] old = isAlbum ? ["Some song = 旧的", "Some song/01.mp3 = 旧的一首"] : ["Some song.mp3 = 旧的"];
        Assert.Equal(old.Append(Name("SOME SONG") + " = 新的").Order(), await RowsAsync());
        MoveFolder(In("Some song"), In("X"));
        await UntilRowsAsync([.. old, Name("X") + " = 新的"]);
        await Monitor.StopAsync(Folder);
    }

    /// <summary>同上，存储不提供标识，它又改过标签，证明不了是哪一条。哪一条都不跟，当作新放进来的，不能把原来那一首的收藏带走。</summary>
    [Fact]
    public async Task DeadRecord_StaysWhenTheSongThatTookItsNameCannotBeProven()
    {
        ClearWatchFolders();
        Mount("none");
        await ImportAsync(Write(At("Some song.mp3"), "原来的一首"), "旧的");
        if (!Path.Exists(At("SOME SONG.mp3"))) return;
        File.Delete(At("Some song.mp3"));
        await ImportAsync(Write(At("SOME SONG.mp3"), "换上来的另一首，完全不一样，也长得多"), "新的");
        Settings.Source.WatchFolders = [Folder];
        await StartUpAsync();
        await Monitor.AlignAsync(Folder, again: true, default);
        await Task.Delay(IsMac ? 6000 : 4000); // 改名之前早就在那里了
        File.Move(At("SOME SONG.mp3"), At("Some song.mp3"));
        if (!SourcePresence.IsExact(At("Some song.mp3"))) return; // FAT 上直接只改大小写，还是原来的写法
        WriteMore(At("Some song.mp3"), "又写了一点");
        await Task.Delay(IsMac ? 9000 : 6000); // 安静三秒之后会核对一遍
        File.Move(At("Some song.mp3"), At("X.mp3"));
        await UntilAsync(() => QueuedNames().Contains("X.mp3")); // 当作新放进来的
        Assert.Equal(["SOME SONG.mp3 = 新的", "Some song.mp3 = 旧的"], await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 收藏过的那一首换过内容之后，以前的版本照另一种大小写又登记了一遍，记下的正好是现在的样子。收藏过的登记在监视的写法上，通知说的就是它，改名之后跟过去的是这一条。
    /// </summary>
    /// <param name="change">retagged 是改过标签，improved 是用户换上了更好的版本，大了一倍。</param>
    /// <param name="twin">又登记的那一条的标题，没有识别成的为空。换上了更好的版本、那一条也入库了的不测：那时看不出是换了版本，还是换成了另一首。</param>
    [Theory]
    [InlineData("retagged", null)]
    [InlineData("retagged", "又登记的")]
    [InlineData("improved", null)]
    public async Task ChangedSongRegisteredTwice_KeepsItsOwnRecordAfterTheRename(string change, string? twin)
    {
        ClearWatchFolders();
        var song = Write(At("Some shelf", "Song.mp3"), new string('一', 100));
        if (!Path.Exists(At("SOME SHELF")) || !FileIdentity.IsProof(FileIdentity.Read(song))) return; // 不提供标识的，换过内容就说不清是不是它，留在原处
        await ImportAsync(song, "收藏的");
        if (change == "improved") File.WriteAllText(song, new string('一', 200));
        Retag(song);
        await RegisterAgainAsync(At("SOME SHELF", "Song.mp3"), twin);
        Settings.Source.WatchFolders = [At("Some shelf")];
        await StartUpAsync();
        await Monitor.AlignAsync(At("Some shelf"), again: false, default);
        await Task.Delay(IsMac ? 6000 : 4000); // 改名之前早就在那里了
        File.Move(song, At("Some shelf", "X.mp3"));
        await UntilAsync(async () => (await RowsAsync()).Contains("Some shelf/X.mp3 = 收藏的"));
        await Monitor.StopAsync(At("Some shelf"));
    }

    /// <summary>同上，反过来：收藏过的登记在另一种写法上，监视的写法上是又登记的那一条，没有识别成。两条说的都是它，跟过去的是收藏过的。</summary>
    /// <param name="isStaged">还没有入库，是等着确认的候选。</param>
    /// <param name="isSwapped">收藏过的就登记在监视的写法上。</param>
    [Theory]
    [InlineData("")]
    [InlineData("none")]
    [InlineData("", true)]
    [InlineData("none", true)]
    [InlineData("", true, true)]
    [InlineData("none", true, true)]
    public async Task FavouriteRegisteredInTheOtherSpelling_FollowsInsteadOfItsDuplicate(string identities, bool isStaged = false, bool isSwapped = false)
    {
        ClearWatchFolders();
        Mount(identities);
        var (song, other) = (Write(At("Some shelf", "Song.mp3"), new string('一', 100)), At("SOME SHELF", "Song.mp3"));
        if (!Path.Exists(other)) return;
        var (favourite, again) = isSwapped ? (song, other) : (other, song);
        if (isStaged) await StageAsync(favourite, "收藏的");
        else await ImportAsync(favourite, "收藏的");
        await RegisterAgainAsync(again);
        Settings.Source.WatchFolders = [At("Some shelf")];
        _storage.IsSilent = true; // 开始监视的时候都还没有对过，马上就改名
        await StartUpAsync();
        await RenameAndFollowAsync(song, At("Some shelf", "X.mp3"));
        await Monitor.StopAsync(At("Some shelf"));
        Assert.Contains("Some shelf/X.mp3 = 收藏的", await RowsAsync());
        Assert.Equal(At("Some shelf", "X.mp3"), (await Use<SourceService>().RunAsync(s => s.GetDetailsAsync(1)))!.FullPath);
    }

    /// <summary>同上，程序关着的时候改的名，没有通知。</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task FavouriteRegisteredTwice_FollowsTheRenameMadeWhileTheProgramWasClosed(bool isStaged, bool isSwapped)
    {
        ClearWatchFolders();
        var (song, other) = (Write(At("Some shelf", "Song.mp3"), new string('一', 100)), At("SOME SHELF", "Song.mp3"));
        if (!Path.Exists(other) || !FileIdentity.IsProof(FileIdentity.Read(song))) return;
        var (favourite, again) = isSwapped ? (song, other) : (other, song);
        if (isStaged) await StageAsync(favourite, "收藏的");
        else await ImportAsync(favourite, "收藏的");
        await RegisterAgainAsync(again);
        File.Move(song, At("Some shelf", "X.mp3"));
        Settings.Source.WatchFolders = [At("Some shelf")];
        await StartUpAsync();
        await Monitor.AlignAsync(At("Some shelf"), again: false, default);
        await Monitor.StopAsync(At("Some shelf"));
        Assert.Contains("Some shelf/X.mp3 = 收藏的", await RowsAsync());
        Assert.Equal(At("Some shelf", "X.mp3"), (await Use<SourceService>().RunAsync(s => s.GetDetailsAsync(1)))!.FullPath);
    }

    /// <summary>同上，两条都没有匹配上。跟过去的是监视的写法上的那一条，不能都留在原处，不然扫描又会登记一条。</summary>
    [Fact]
    public async Task UnmatchedRegisteredTwice_FollowsTheRenameMadeWhileTheProgramWasClosed()
    {
        ClearWatchFolders();
        var (song, other) = (Write(At("Some shelf", "Song.mp3"), new string('一', 100)), At("SOME SHELF", "Song.mp3"));
        if (!Path.Exists(other) || !FileIdentity.IsProof(FileIdentity.Read(song))) return;
        await RegisterAgainAsync(other);
        await RegisterAgainAsync(song);
        File.Move(song, At("Some shelf", "X.mp3"));
        Settings.Source.WatchFolders = [At("Some shelf")];
        await StartUpAsync();
        await Monitor.AlignAsync(At("Some shelf"), again: false, default);
        await Monitor.StopAsync(At("Some shelf"));
        Assert.Equal(At("Some shelf", "X.mp3"), await Use<SourceService>().RunAsync(s => s.FindPathAsync(2, default)));
        Assert.Equal(2, (await RowsAsync()).Length);
    }

    /// <summary>同上，改名的不是它自己，是放着它的文件夹。</summary>
    /// <param name="isShelf">写法不一样的是外面的架子。不是的话就是改名的这个文件夹。</param>
    [Theory]
    [InlineData("", false, true)]
    [InlineData("none", false, true)]
    [InlineData("", true, true)]
    [InlineData("none", true, true)]
    [InlineData("", false, false)]
    [InlineData("", true, false)]
    public async Task FavouriteInsideARenamedFolder_FollowsInsteadOfItsDuplicate(string identities, bool isStaged, bool isShelf)
    {
        ClearWatchFolders();
        Mount(identities);
        var song = Write(At("Some shelf", "Album", "Song.mp3"), new string('一', 100));
        var other = isShelf ? At("SOME SHELF", "Album", "Song.mp3") : At("Some shelf", "ALBUM", "Song.mp3");
        if (!Path.Exists(other)) return;
        if (isStaged) await StageAsync(other, "收藏的");
        else await ImportAsync(other, "收藏的");
        await RegisterAgainAsync(song);
        await RenameAndFollowAsync(At("Some shelf", "Album"), At("Some shelf", "X"));
        Assert.Contains("Some shelf/X/Song.mp3 = 收藏的", await RowsAsync());
    }

    /// <summary>同上，文件夹只改了大小写，新的写法里正好登记着没有匹配上的那一条，它让开。只有那一条的，它自己就在新的写法上，不动。</summary>
    /// <param name="isRenamedAgain">马上又改了一次，先跟到中间的那个名字上，等轮到第二次再接着改。</param>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task UnmatchedSongAlreadyInTheNewSpelling_GivesWayToTheFavourite(bool isTwice, bool isRenamedAgain)
    {
        ClearWatchFolders();
        var (song, other) = (Write(At("Some shelf", "Album", "Song.mp3"), new string('一', 100)), At("Some shelf", "ALBUM", "Song.mp3"));
        if (!Path.Exists(other) || !CanRespell()) return;
        if (isTwice) await ImportAsync(song, "收藏的");
        await RegisterAgainAsync(other);
        var renaming = new Renaming(At("Some shelf", "Album"), At("Some shelf", "ALBUM"));
        MoveFolder(renaming.OldPath, renaming.NewPath);
        if (isRenamedAgain)
        {
            MoveFolder(renaming.NewPath, At("Some shelf", "album"));
            renaming.Note(renaming.NewPath, At("Some shelf", "album"));
        }
        await Use<SourceService>().RunAsync(s => s.MoveAsync(renaming.OldPath, renaming.NewPath, default, renaming.LookNow()));
        Assert.Equal([isTwice ? "Some shelf/ALBUM/Song.mp3 = 收藏的" : "Some shelf/ALBUM/Song.mp3 = "], await RowsAsync());
    }

    /// <summary>专辑照两种写法登记过两条，都没有匹配上。扫描又识别它的时候改了名，问到的结果登记在新的名字上，不能因为另外那一条丢掉。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AlbumRegisteredTwice_RenamedWhileScanned_IsRegistered(bool isTwice)
    {
        ClearWatchFolders();
        Settings.Tasks.RetryCount = 0;
        Write(At("Some shelf", "A", "01.mp3"), "一首歌");
        if (!Path.Exists(At("SOME SHELF"))) return;
        await RegisterAgainAsync(At("Some shelf", "A"));
        if (isTwice) await RegisterAgainAsync(At("SOME SHELF", "A"));
        Website.RespondAsync = (_, _) =>
        {
            if (Path.Exists(At("Some shelf", "A"))) MoveFolder(At("Some shelf", "A"), At("Some shelf", "B"));
            return Task.FromResult<WorkMetadata?>(AudioWork("作品", "1"));
        };
        await Root.GetRequiredService<UnifiedTaskService>().ExecuteTaskAsync(await ScanOnceAsync(folder: At("Some shelf")), null);
        Assert.Contains("Some shelf/B = 作品", await RowsAsync());
    }

    /// <summary>同上，两条都没有识别成，正要改记录的时候，用户在另一个窗口里给另一种写法的那一条填好了资料。跟过去的是填好的，不是挑的时候看中的那一条。</summary>
    [Fact]
    public async Task CandidateSavedForTheOtherSpellingJustBeforeTheRecordFollows_Follows()
    {
        ClearWatchFolders();
        var (song, other) = (Write(At("Some shelf", "Song.mp3"), new string('一', 100)), At("SOME SHELF", "Song.mp3"));
        if (!Path.Exists(other)) return;
        await RegisterAgainAsync(other);
        var draft = await Use<FilesService>().RunAsync(async s => (await s.BeginManualAddAsync(other)).CreateDraft("刚填好的", TopCategory.Audio));
        await RegisterAgainAsync(song);
        _beforeWriting = () => Use<FilesService>().RunAsync(s => s.SavePendingAsync(draft));
        await RenameAndFollowAsync(song, At("Some shelf", "X.mp3"));
        Assert.Equal(["Some shelf/Song.mp3 = ", "Some shelf/X.mp3 = 刚填好的"], await RowsAsync());
    }

    /// <summary>区分大小写的文件夹里，换上了更好的版本之后又拷出来过一份，只有大小写不一样，入了库，后来删掉了。原来的这一首改名，跟过去的是它自己，不是删掉的那一份。</summary>
    [Fact]
    public async Task ImprovedSongWithADeletedCopyNextToIt_FollowsItsRename()
    {
        ClearWatchFolders();
        var root = At("区分");
        if (!await DistinguishCaseAsync(root) || !FileIdentity.IsProof(FileIdentity.Read(root))) return;
        var (song, copy) = (Write(Path.Combine(root, "Song.mp3"), "一首歌"), Path.Combine(root, "SONG.mp3"));
        Write(Path.Combine(root, "说明.txt"), "x");
        await ImportAsync(song, "收藏的");
        File.WriteAllText(song, "换上了更好的版本，大了很多");
        Retag(song);
        File.Copy(song, copy);
        File.SetLastWriteTimeUtc(copy, File.GetLastWriteTimeUtc(song));
        await ImportAsync(copy, "拷出来的");
        File.Delete(copy);
        Assert.True(await Monitor.StartAsync(root, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(root, again: false, default);
        await Task.Delay(IsMac ? 6000 : 4000); // 改名之前早就在那里了
        File.Move(song, Path.Combine(root, "X.mp3"));
        await UntilRowsAsync("区分/SONG.mp3 = 拷出来的", "区分/X.mp3 = 收藏的");
        await Monitor.StopAsync(root);
    }

    /// <summary>专辑里有一个没有权限的文件夹，看不出里面的全不全。它登记过两遍，通知说的那一条不用等看得出来，照样跟过去。</summary>
    [Fact]
    public async Task AlbumWithAnUnreadableFolderRegisteredTwice_FollowsWithoutWaiting()
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess) return; // 管理员什么都读得到
        ClearWatchFolders();
        Mount("none");
        Write(At("Some shelf", "专辑", "01.mp3"), "一首歌");
        Write(At("Some shelf", "专辑", "没有权限", "02.mp3"), "另一首歌");
        if (!Path.Exists(At("SOME SHELF"))) return;
        await ImportAsync(At("Some shelf", "专辑"), "专辑");
        await RegisterAgainAsync(At("SOME SHELF", "专辑"));
        Settings.Source.WatchFolders = [At("Some shelf")];
        await StartUpAsync();
        await Monitor.AlignAsync(At("Some shelf"), again: false, default);
        await Task.Delay(IsMac ? 6000 : 4000); // 改名之前早就在那里了
        File.SetUnixFileMode(At("Some shelf", "专辑", "没有权限"), UnixFileMode.None);
        MoveFolder(At("Some shelf", "专辑"), At("Some shelf", "X"));
        try
        {
            await UntilAsync(async () => (await RowsAsync()).Contains("Some shelf/X = 专辑"));
            Assert.Equal(["专辑 #1 "], await LinksAsync()); // 作品还在原来的那一条上，没有给另一种写法的
            Assert.Equal(1, await Use<MediaDbContext>().RunAsync(db => db.Medias.CountAsync()));
        }
        finally { File.SetUnixFileMode(At("Some shelf", "X", "没有权限"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
        await Monitor.StopAsync(At("Some shelf"));
    }
}
