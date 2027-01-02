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
    /// <summary>登记两首，把架子改成另一种写法，第一首换成另一首，存储又不提供标识，只能看内容。</summary>
    /// <returns>第一首登记的样子。区分大小写的系统上不用测，返回空。</returns>
    private async Task<Registered[]?> ReplaceSongInRespelledShelfAsync(bool isStaged)
    {
        ClearWatchFolders();
        Mount("none");
        foreach (var name in new[] { "01", "02" })
        {
            var song = Write(At("Some shelf", name + ".mp3"), "原来的 " + name);
            if (isStaged) await StageAsync(song, name);
            else await ImportAsync(song, name);
        }
        if (!Path.Exists(At("SOME SHELF"))) return null;
        await FavoriteAllAsync();
        var before = await ReadSourcesAsync(1);
        Move((At("Some shelf"), At("临时")), (At("临时"), At("SOME SHELF")));
        File.Delete(At("SOME SHELF", "01.mp3"));
        Write(At("SOME SHELF", "01.mp3"), "换成了另一首，完全不一样，也长得多");
        return before;
    }

    /// <summary>
    /// 架子正监视着，里面有一首已经换成了另一首。配置文件里也改成了新的写法的，登记过的要跟着改；还是原来的写法的，用户给的会换成监视的写法。两种都只说明是同一个架子，换掉的那一首不能跟着改，也不能当成登记过的那一条。
    /// </summary>
    /// <param name="isConfigured">配置文件里也改成了新的写法。</param>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task SongReplacedInAWatchedShelf_IsRegisteredOnItsOwn(bool isStaged, bool isConfigured)
    {
        if (await ReplaceSongInRespelledShelfAsync(isStaged) is not { } before) return;
        var folder = At(isConfigured ? "SOME SHELF" : "Some shelf");
        Settings.Source.WatchFolders = [folder];
        await StartUpAsync();
        await Monitor.AlignAsync(folder, again: true, default);
        string[] rows = ["Some shelf/01.mp3 = 01", Path.GetFileName(folder) + "/02.mp3 = 02"];
        Assert.Equal(before, await ReadSourcesAsync(1));
        Assert.Equal(rows.Order(), await RowsAsync());
        await StageAsync(At("SOME SHELF", "01.mp3"), "新的");
        await Monitor.AlignAsync(folder, again: true, default);
        Assert.Equal(before, await ReadSourcesAsync(1));
        Assert.Equal(rows.Append("SOME SHELF/01.mp3 = 新的").Order(), await RowsAsync());
        await Monitor.StopAsync(folder);
    }

    /// <summary>
    /// 同上，换上来的那一首已经单独登记了，监视用的还是原来的写法。它再改名的时候，通知说的是监视的写法，登记在那种写法上的是原来的那一首：跟过去的要是它自己，原来的那一首不动。整张专辑换过的也一样。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SongRegisteredNextToTheOneItReplaced_FollowsItsOwnRename(bool isAlbum)
    {
        ClearWatchFolders();
        Mount("none");
        string In(string shelf, string name) => isAlbum ? At(shelf, name) : At(shelf, name + ".mp3");
        string Put(string path, string content) => isAlbum ? Path.GetDirectoryName(Write(Path.Combine(path, "01.mp3"), content))! : Write(path, content);
        await ImportAsync(Put(In("Some shelf", "一"), "原来的"), "旧的");
        if (!Path.Exists(At("SOME SHELF"))) return;
        Write(At("Some shelf", "说明.txt"), "x");
        var before = await ReadSourcesAsync(1);
        Move((At("Some shelf"), At("临时")), (At("临时"), At("SOME SHELF")));
        if (isAlbum) DeleteFolder(In("SOME SHELF", "一")); else File.Delete(In("SOME SHELF", "一"));
        Put(In("SOME SHELF", "一"), "换成了另一个，完全不一样，也长得多");
        Settings.Source.WatchFolders = [At("Some shelf")];
        await StartUpAsync();
        await Monitor.AlignAsync(At("Some shelf"), again: false, default);
        await StageAsync(In("SOME SHELF", "一"), "新的");
        await Task.Delay(IsMac ? 6000 : 4000); // 改名之前早就在那里了
        MoveFolder(In("Some shelf", "一"), In("Some shelf", "二"));
        string Name(string shelf, string name) => $"{shelf}/{name}{(isAlbum ? "" : ".mp3")}";
        await UntilRowsAsync(Name("Some shelf", "一") + " = 旧的", Name("Some shelf", "二") + " = 新的");
        Assert.Equal(before, await ReadSourcesAsync(1));
        await Monitor.StopAsync(At("Some shelf"));
    }

    /// <summary>区分大小写的文件夹里，旁边只有大小写不一样的一首没有登记过，内容一模一样。它改了名，登记过的这一首不跟着走。</summary>
    /// <param name="isLink">标识也一样：是同一个文件的两个名字（硬链接）。不是的话，存储不提供标识。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CopyNextToTheSong_DoesNotTakeTheRecordAlong(bool isLink)
    {
        var root = At("区分");
        if (!await DistinguishCaseAsync(root)) return;
        foreach (var name in new[] { "Song.mp3", "SONG.mp3" }) File.SetLastWriteTimeUtc(Write(Path.Combine(root, name), "一样的"), DateTime.UtcNow.Date.AddDays(-3));
        if (!isLink) Mount("none");
        else if (FileIdentity.Read(Path.Combine(root, "Song.mp3")) is { } identity) _storage.Alter = (path, found) => found.Identity != null && Path.GetFileName(path) is "SONG.mp3" or "X.mp3" ? found with { Identity = identity } : found;
        await ImportAsync(Path.Combine(root, "Song.mp3"), "单曲");
        Assert.True(await Monitor.StartAsync(root, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(root, again: false, default);
        await Task.Delay(IsMac ? 6000 : 4000); // 改名之前早就在那里了
        File.Move(Path.Combine(root, "SONG.mp3"), Path.Combine(root, "X.mp3"));
        await UntilAsync(() => QueuedNames().Contains("X.mp3")); // 当作新放进来的
        Assert.Equal(["区分/Song.mp3 = 单曲"], await RowsAsync());
        await Monitor.StopAsync(root);
    }

    /// <summary>登记几首，再把架子改成另一种写法，磁盘上和配置文件里都改，还没有启动。</summary>
    /// <returns>区分大小写的系统上不用测，是 false。</returns>
    private async Task<bool> RespellShelfAsync(params string[] names)
    {
        ClearWatchFolders();
        foreach (var name in names) await ImportAsync(Write(At("Some shelf", name + ".mp3"), name), name);
        if (!Path.Exists(At("SOME SHELF"))) return false;
        Move((At("Some shelf"), At("临时")), (At("临时"), At("SOME SHELF")));
        Settings.Source.WatchFolders = [At("SOME SHELF")];
        return true;
    }

    /// <summary>核对的时候有一首正好读不到，不知道换过没有。先留在原来的写法上，下次核对看出来还是它再跟着改。已经删掉的说明不了什么，照改，以后放回来还是它。</summary>
    [Fact]
    public async Task SongThatCannotBeRead_IsRespelledNextTime()
    {
        if (!await RespellShelfAsync("01", "02", "03")) return;
        File.Delete(At("SOME SHELF", "03.mp3"));
        _storage.Failing = path => path == At("SOME SHELF", "01.mp3") ? new IOException("网络断了一下") : null;
        await StartUpAsync();
        await Monitor.AlignAsync(At("SOME SHELF"), again: true, default);
        Assert.Equal(new[] { "SOME SHELF/02.mp3 = 02", "SOME SHELF/03.mp3 = 03", "Some shelf/01.mp3 = 01" }.Order(), await RowsAsync());
        _storage.Failing = null;
        await Monitor.AlignAsync(At("SOME SHELF"), again: true, default);
        Assert.Equal(["SOME SHELF/01.mp3 = 01", "SOME SHELF/02.mp3 = 02", "SOME SHELF/03.mp3 = 03"], await RowsAsync());
        await Monitor.StopAsync(At("SOME SHELF"));
    }

    /// <summary>正在看还是不是它的时候，用户改选了入口。看到的不算数，这一次不动它，下次核对再改，入口还是用户选的那一个。</summary>
    [Fact]
    public async Task EntryChosenWhileTheShelfIsCompared_IsKept()
    {
        if (!await RespellShelfAsync("01")) return;
        var chosen = Write(At("播放器.exe"), "选在外面的");
        var pause = _storage.PauseWhen("IsStillIn", At("SOME SHELF", "01.mp3"));
        var starting = StartUpAsync();
        await pause.Reached;
        await ChooseAsync(1, chosen);
        pause.Continue();
        await starting;
        await Monitor.AlignAsync(At("SOME SHELF"), again: false, default);
        Assert.Equal(("Some shelf/01.mp3", "播放器.exe"), (Assert.Single(await ReadSourcesAsync(1)) is var kept ? (kept.Path, kept.Entry) : default));
        await Monitor.AlignAsync(At("SOME SHELF"), again: true, default);
        Assert.Equal(("SOME SHELF/01.mp3", "播放器.exe"), (Assert.Single(await ReadSourcesAsync(1)) is var moved ? (moved.Path, moved.Entry) : default));
        await Monitor.StopAsync(At("SOME SHELF"));
    }

    /// <summary>核对的时候存储没有接上，露出来的是空的挂载点，里面的都像是删掉了。先都不改，接回来之后再一条一条地看，换成了另一首的不能跟着改。</summary>
    [Fact]
    public async Task ShelfRespelledWhileDisconnected_IsComparedOnceItIsBack()
    {
        if (await ReplaceSongInRespelledShelfAsync(isStaged: false) is not { } before) return;
        var (shelf, outside) = (At("SOME SHELF"), Folder + "-断开的");
        MoveFolder(shelf, outside);
        Directory.CreateDirectory(shelf);
        Settings.Source.WatchFolders = [shelf];
        await StartUpAsync();
        await Monitor.AlignAsync(shelf, again: true, default);
        Assert.Equal(["Some shelf/01.mp3 = 01", "Some shelf/02.mp3 = 02"], await RowsAsync());
        await Monitor.StopAsync(shelf);
        Directory.Delete(shelf);
        MoveFolder(outside, shelf);
        await StartUpAsync();
        await Monitor.AlignAsync(shelf, again: true, default);
        Assert.Equal(before, await ReadSourcesAsync(1));
        Assert.Equal(new[] { "SOME SHELF/02.mp3 = 02", "Some shelf/01.mp3 = 01" }.Order(), await RowsAsync());
        await Monitor.StopAsync(shelf);
    }

    /// <summary>用户给的和登记的只有大小写不一样，监视的写法又正好是登记的那一种，看是不是它的时候读不到。说明原因，不能直接当成登记过的那一条。</summary>
    [Fact]
    public async Task SongThatCannotBeCompared_IsNotTakenForTheRegisteredOne()
    {
        if (await ReplaceSongInRespelledShelfAsync(isStaged: true) is not { } before) return;
        Settings.Source.WatchFolders = [At("Some shelf")];
        await StartUpAsync();
        await Monitor.AlignAsync(At("Some shelf"), again: false, default);
        _storage.Failing = path => path == At("SOME SHELF", "01.mp3") ? new IOException("网络断了一下") : null;
        Assert.Contains("看不出是不是同一个", (await Assert.ThrowsAsync<MediaConflictException>(() => StageAsync(At("SOME SHELF", "01.mp3"), "新的"))).Message);
        Assert.Equal(before, await ReadSourcesAsync(1));
        _storage.Failing = null;
        await StageAsync(At("SOME SHELF", "01.mp3"), "新的");
        Assert.Equal(before, await ReadSourcesAsync(1));
        await StageAsync(At("SOME SHELF", "02.mp3"), "第二首"); // 还是它的，就是登记过的那一条
        Assert.Equal(new[] { "SOME SHELF/01.mp3 = 新的", "Some shelf/01.mp3 = 01", "Some shelf/02.mp3 = 第二首" }.Order(), await RowsAsync());
        await Monitor.StopAsync(At("Some shelf"));
    }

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

    /// <summary>同上，监视着的时候来源接着就改了名。入口就在它里面，也要跟着，不能等下次启动才对好。</summary>
    /// <param name="isShelf">改名的是放着它的文件夹。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EntryChosenWhileTheStorageFails_FollowsTheNextRename(bool isShelf)
    {
        ClearWatchFolders();
        var (shelf, chosen) = (At("架子"), At("架子", "SOME ALBUM"));
        Write(At("架子", "Some album", "01.mp3"), "一首歌");
        if (!Path.Exists(chosen)) return;
        await ImportAsync(At("架子", "Some album"), "专辑");
        var watched = isShelf ? Folder : shelf;
        Settings.Source.WatchFolders = [watched];
        await StartUpAsync();
        await Monitor.AlignAsync(watched, again: false, default);
        var hasFailed = false;
        _storage.Failing = path => path == chosen && !hasFailed && (hasFailed = true) ? new IOException("网络断了一下") : null;
        await ChooseAsync(1, Path.Combine(chosen, "01.mp3"));
        Assert.Equal("架子/SOME ALBUM/01.mp3", Assert.Single(await ReadSourcesAsync(1)).Entry);
        await Task.Delay(IsMac ? 6000 : 4000); // 改名之前早就在那里了
        if (isShelf) MoveFolder(shelf, At("X"));
        else MoveFolder(At("架子", "Some album"), At("架子", "X"));
        await UntilRowsAsync(isShelf ? "X/Some album = 专辑" : "架子/X = 专辑");
        await Monitor.StopAsync(watched);
        Assert.Equal((isShelf ? At("X", "Some album", "01.mp3") : At("架子", "X", "01.mp3"), null), await CheckEntryAsync(1));
    }

    /// <summary>来源改了名，程序还在看新的名字的时候（休眠的硬盘要十几秒），用户在打开着的页面上改选了入口。记录照样跟过去，入口是刚选的那一个。</summary>
    [Fact]
    public async Task EntryChosenWhileTheRenameIsChecked_IsKept()
    {
        ClearWatchFolders();
        foreach (var name in new[] { "01.mp3", "02.mp3" }) Write(At("专辑", name), "一首歌 " + name);
        var player = Write(At("播放器.txt"), "选在外面的");
        await ImportAsync(At("专辑"), "专辑");
        await ChooseAsync(1, At("专辑", "01.mp3"));
        Settings.Source.WatchFolders = [Folder];
        await StartUpAsync();
        await Monitor.AlignAsync(Folder, again: false, default);
        await Task.Delay(IsMac ? 6000 : 4000); // 改名之前早就在那里了
        var look = _storage.PauseWhen("MoveAsync", At("X"));
        MoveFolder(At("专辑"), At("X"));
        await look.Reached;
        await ChooseAsync(1, player);
        look.Continue();
        await UntilRowsAsync("X = 专辑");
        await Monitor.StopAsync(Folder);
        Assert.Equal("播放器.txt", Assert.Single(await ReadSourcesAsync(1)).Entry);
    }

    /// <summary>入口选在作品外面。用户把两样整理到同一个文件夹里，重新识别之后入口还是选的那一个。里面同名的不是它的，不能拿来顶替。</summary>
    /// <param name="how">alone 是播放器原来的文件夹里只有它，搬走之后空了。another 是专辑里自己的，选的那一个删掉了。locked 同上，换上来的一样大，修改时间也一样，内容这时读不了。copied 是拷了一份进去，选的那一个还在，也没有标识说得出那是另一份。away 同 copied，这时放着选的那一个的盘没有接上，露出来的是空的挂载点。</param>
    [Theory]
    [InlineData("moved")]
    [InlineData("alone")]
    [InlineData("another")]
    [InlineData("copied")]
    [InlineData("away")]
    [InlineData("away, not empty")]
    [InlineData("locked")]
    [InlineData("moved, no identity")]
    public async Task EntryMovedIntoTheAlbum_IsStillTheOneThatWasChosen(string how)
    {
        ClearWatchFolders();
        if (how is not ("moved" or "alone" or "another")) _storage.Alter = (path, found) => Path.GetFileName(path) == "run.txt" ? found with { Identity = null } : found;
        var chosen = Write(At("移动硬盘", "播放器", "run.txt"), "选在外面的");
        if (!FileIdentity.IsProof(FileIdentity.Read(chosen))) return; // 换了位置之后重新识别，要标识证明还是那张专辑
        Write(At("专辑", "01.mp3"), "一首歌");
        if (how != "alone") Write(At("移动硬盘", "播放器", "说明.txt"), "x");
        await IdentifyAlbumAsync(At("专辑"));
        await ChooseAsync(1, chosen);
        var place = Path.Combine(Directory.CreateDirectory(At("整理过的")).FullName, "X");
        MoveFolder(At("专辑"), place);
        var (together, isAway) = (Path.Combine(place, "run.txt"), how.StartsWith("away"));
        if (how is "moved" or "alone" or "moved, no identity") File.Move(chosen, together);
        if (how == "another")
        {
            File.Delete(chosen);
            Write(together, "专辑里自己的，不是选的那一个");
        }
        if (how == "copied" || isAway)
        {
            File.Copy(chosen, together);
            File.SetLastWriteTimeUtc(together, File.GetLastWriteTimeUtc(chosen));
        }
        if (how == "locked")
        {
            File.WriteAllText(together, "另一个文件"); // 和选的那一个一样大
            File.SetLastWriteTimeUtc(together, File.GetLastWriteTimeUtc(chosen));
            Assert.Equal(new FileInfo(chosen).Length, new FileInfo(together).Length);
            File.Delete(chosen);
        }
        if (isAway)
        {
            MoveFolder(At("移动硬盘"), Folder + "-断开的");
            Directory.CreateDirectory(At("移动硬盘"));
            if (how == "away, not empty") Write(At("移动硬盘", "播放器", "占位.txt"), "x");
        }
        using (how == "locked" ? new FileStream(together, FileMode.Open, FileAccess.Read, FileShare.None) : null) await IdentifyAlbumAsync(place);
        if (isAway)
        {
            DeleteFolder(At("移动硬盘"));
            MoveFolder(Folder + "-断开的", At("移动硬盘"));
        }
        Assert.Equal(["整理过的/X = 专辑"], await RowsAsync());
        var isMoved = how is "moved" or "alone";
        Assert.Equal(isMoved ? "整理过的/X/run.txt" : "移动硬盘/播放器/run.txt", Assert.Single(await ReadSourcesAsync(1)).Entry);
        var (path, problem) = await CheckEntryAsync(1);
        if (how is "another" or "locked" or "moved, no identity") Assert.Contains("请重新选择", problem);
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
        if (!Path.Exists(At("SOME ALBUM")) || how == "identified" && !FileIdentity.IsProof(FileIdentity.Read(At("Some album")))) return; // 重新识别的要标识证明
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

    /// <summary>
    /// 同一首歌照两种写法各排了一个识别任务。第一个做完，用户把它移除了，第二个旧任务不能又把它加回来，重新扫描才会。区分大小写的系统上那是旁边的另一首，照常登记。
    /// </summary>
    [Fact]
    public async Task SongRemovedInOneSpelling_IsNotAddedBackByTheOther()
    {
        ClearWatchFolders();
        Write(At("Some song.mp3"), "一首歌");
        var other = Flip(Folder);
        var isSame = Directory.Exists(other);
        Mount("none");
        if (!isSame) File.SetLastWriteTimeUtc(Write(Path.Combine(other, "Some song.mp3"), "一首歌"), File.GetLastWriteTimeUtc(At("Some song.mp3"))); // 旁边的另一首，内容一模一样
        var runner = Root.GetRequiredService<UnifiedTaskService>();
        var (mine, its) = (await ScanOnceAsync(), await ScanOnceAsync(Path.Combine(other, "Some song.mp3"), other)); // 都还没有登记
        await runner.ExecuteTaskAsync(mine, null);
        Assert.Equal(["Some song.mp3 = "], await RowsAsync());
        await Use<SourceService>().RunAsync(async s => { await s.RemoveUnidentifiedAsync(1); return true; });
        await runner.ExecuteTaskAsync(its, null);
        Assert.Equal(isSame ? [] : [Path.GetRelativePath(Folder, Path.Combine(other, "Some song.mp3")).Replace('\\', '/') + " = "], await RowsAsync());
        await ScanAllAsync();
        Assert.Contains("Some song.mp3 = ", await RowsAsync());
        Assert.Equal(isSame ? 1 : 2, (await RowsAsync()).Length);
    }

    /// <summary>同上，第二个任务轮到的时候存储断开了，露出来的是空的挂载点，看不出两种写法是不是同一个位置。也不能加回来，接回来之后扫描才会。</summary>
    [Fact]
    public async Task SongRemovedInOneSpelling_IsNotAddedBackWhileDisconnected()
    {
        ClearWatchFolders();
        Write(At("nas", "Shelf", "Some song.mp3"), "一首歌");
        if (!Directory.Exists(At("nas", "SHELF"))) return;
        var runner = Root.GetRequiredService<UnifiedTaskService>();
        var (mine, its) = (await ScanOnceAsync(At("nas", "Shelf", "Some song.mp3"), At("nas", "Shelf")), await ScanOnceAsync(At("nas", "SHELF", "Some song.mp3"), At("nas", "SHELF")));
        await runner.ExecuteTaskAsync(mine, null);
        Assert.Equal(["nas/Shelf/Some song.mp3 = "], await RowsAsync());
        await Use<SourceService>().RunAsync(async s => { await s.RemoveUnidentifiedAsync(1); return true; });
        MoveFolder(At("nas"), Folder + "-断开的");
        Directory.CreateDirectory(At("nas"));
        await runner.ExecuteTaskAsync(its, null);
        Assert.Empty(await RowsAsync());
        Directory.Delete(At("nas"));
        MoveFolder(Folder + "-断开的", At("nas"));
        await ScanAllAsync(At("nas", "Shelf"));
        Assert.Equal(["nas/Shelf/Some song.mp3 = "], await RowsAsync());
    }

    /// <summary>移除的是原来的那一首，它的位置上早就换成了只有大小写不一样的另一首，已经在排队。那一首照常登记。</summary>
    /// <param name="isOldRecord">移除的是升级之前入库的，没有记过是哪个文件，从大小看得出不是现在的这一首。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SongThatReplacedTheRemovedOne_IsStillRegistered(bool isOldRecord)
    {
        ClearWatchFolders();
        await ImportAsync(Write(At("Some song.mp3"), "一首歌"), "一首歌");
        if (isOldRecord) await ForgetRecordAsync(1);
        File.Delete(At("Some song.mp3"));
        var path = Write(At("SOME SONG.mp3"), "另一首歌，完全不一样，也长得多");
        var task = await ScanOnceAsync(path);
        await Use<MediaService>().RunAsync(async s => { await s.RemoveMediaAsync(1); return true; });
        await Root.GetRequiredService<UnifiedTaskService>().ExecuteTaskAsync(task, null);
        Assert.Equal(["SOME SONG.mp3 = "], await RowsAsync());
    }

    /// <summary>
    /// 打开窗口时，登记过的旧歌已经拿走，只有大小写不一样的新歌不是它，看好了。之后另一个窗口把旧歌从库里移除，又照旧歌的写法添加了现在的这一首。先打开的窗口保存时，看过的那一条已经是别的了，要重新看，不能再登记一条。
    /// </summary>
    /// <param name="how">后登记的那一次：staged 是等着确认，imported 是直接入库，task 是后台识别，正在问站点。</param>
    [Theory]
    [InlineData("staged")]
    [InlineData("imported")]
    [InlineData("task")]
    public async Task SpellingUsedAgainForTheNewSong_IsLookedAtAgain(string how)
    {
        ClearWatchFolders();
        await ImportAsync(Write(At("Some song.mp3"), "旧的一首"), "旧歌");
        File.Move(At("Some song.mp3"), Folder + "-拿走的.mp3");
        var path = Write(At("SOME SONG.mp3"), "新的一首，完全不一样，也长得多");
        var form = await Use<FilesService>().RunAsync(s => s.BeginManualAddAsync(path));
        var site = HoldSite(_ => AudioWork("后保存的", "1"));
        var task = how == "task" ? await Use<FilesService>().RunAsync(s => s.IdentifySingleMedia(path)) : null;
        var identifying = task == null ? Task.CompletedTask : Root.GetRequiredService<UnifiedTaskService>().ExecuteTaskAsync(task, null);
        if (task != null) await site.UntilAskedAsync();
        await Use<MediaService>().RunAsync(async s => { await s.RemoveMediaAsync(1); return true; });
        var isSame = File.Exists(At("Some song.mp3"));
        if (!isSame) Write(At("Some song.mp3"), "又一首");
        await StageAsync(At("Some song.mp3"), "先保存的");
        site.Answer();
        await identifying;
        if (task == null)
        {
            var saving = Use<FilesService>().RunAsync(async s =>
            {
                var draft = form.CreateDraft("后保存的", TopCategory.Audio);
                return how == "imported" ? await s.CommitAsync(draft) : await s.SavePendingAsync(draft);
            });
            if (isSame) Assert.Contains("只有大小写不一样", (await Assert.ThrowsAsync<MediaConflictException>(() => saving)).Message);
            else await saving;
        }
        Assert.Equal((isSame ? new[] { "Some song.mp3 = 先保存的" } : ["SOME SONG.mp3 = 后保存的", "Some song.mp3 = 先保存的"]).Order(), await RowsAsync());
    }

    /// <summary>
    /// 反过来，登记过的没有移除，打开窗口、正在问站点的时候把它放了回来，盖掉了那时看到的新歌。看过的是新歌，现在的要重新看，不能又登记一条。
    /// </summary>
    /// <param name="how">见 <see cref="SpellingUsedAgainForTheNewSong_IsLookedAtAgain"/>。</param>
    [Theory]
    [InlineData("staged")]
    [InlineData("imported")]
    [InlineData("task")]
    public async Task RegisteredSongPutBack_IsLookedAtAgain(string how)
    {
        ClearWatchFolders();
        await ImportAsync(Write(At("Some song.mp3"), "旧的一首"), "旧歌");
        File.Move(At("Some song.mp3"), Folder + "-拿走的.mp3");
        var path = Write(At("SOME SONG.mp3"), "新的一首，完全不一样，也长得多");
        if (!File.Exists(At("Some song.mp3"))) return;
        var form = await Use<FilesService>().RunAsync(s => s.BeginManualAddAsync(path));
        var site = HoldSite(_ => AudioWork("后保存的", "1"));
        var task = how == "task" ? await Use<FilesService>().RunAsync(s => s.IdentifySingleMedia(path)) : null;
        var identifying = task == null ? Task.CompletedTask : Root.GetRequiredService<UnifiedTaskService>().ExecuteTaskAsync(task, null);
        if (task != null) await site.UntilAskedAsync();
        File.Delete(path);
        File.Move(Folder + "-拿走的.mp3", At("Some song.mp3"));
        site.Answer();
        await identifying;
        if (task == null)
            await Assert.ThrowsAsync<MediaConflictException>(() => Use<FilesService>().RunAsync(async s =>
            {
                var draft = form.CreateDraft("后保存的", TopCategory.Audio);
                return how == "imported" ? await s.CommitAsync(draft) : await s.SavePendingAsync(draft);
            }));
        Assert.Equal(["Some song.mp3 = 旧歌"], await RowsAsync());
    }
}
