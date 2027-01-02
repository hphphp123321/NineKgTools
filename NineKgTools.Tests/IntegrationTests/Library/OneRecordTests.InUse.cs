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

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>
/// 标识证明不了的存储上，大小和时间都一样的要比内容的样本才分得清。别的程序正占着、读不了内容的时候说不清，和从来没有取过样本的不一样：
/// 不能当成就是它，也不说它换过，先不动，读得了之后再看。
/// </summary>
public sealed partial class OneRecordTests
{
    /// <summary>
    /// 用户核对过的是换上来的第二首，还没有入库又换成了第三首，正被占着，看不出是不是他点头的那一首。先不入库。
    /// 读得了之后，还是第三首的要再核对一次，他点头的那一首放回来了的直接入库。
    /// </summary>
    /// <param name="how">form 是手动添加的表单，看过说明再提交一次就是核对过了。</param>
    [Theory]
    [InlineData("list", false, false)]
    [InlineData("list", true, false)]
    [InlineData("list", false, true)]
    [InlineData("dialog", true, true)]
    [InlineData("form", false, false)]
    [InlineData("form", true, true)]
    public async Task AcceptedFileReplacedByOneThatIsInUse_IsNotImported(string how, bool isFolder, bool isReturned)
    {
        Mount("none");
        var path = isFolder ? At("专辑") : At("A.mp3");
        var song = Write(isFolder ? At("专辑", "01.mp3") : path, "作品");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var form = how == "form" ? await Use<FilesService>().RunAsync(s => s.BeginManualAddAsync(path)) : null;
        var draft = form == null ? await OpenAsync(how, path) : null;
        ReplaceWithLookAlike(song);
        Assert.Contains("不一样了，没有入库", await SubmitAgainAsync());
        var (accepted, modified) = (Folder + "-核对过的.mp3", File.GetLastWriteTimeUtc(song));
        File.Move(song, accepted);
        File.SetLastWriteTimeUtc(Write(song, "又换"), modified);
        if (form != null) await Task.Delay(1100); // 双击的第二下不算看过说明
        using (Hold(song))
            for (var tries = 0; tries < 2; tries++) Assert.Contains("暂时读不到", await SubmitAgainAsync());
        Assert.Equal(0, await CountMediasAsync());
        if (isReturned) File.Move(accepted, song, overwrite: true);
        else
        {
            Assert.Contains("你核对之后", await SubmitAgainAsync());
            Assert.Equal(0, await CountMediasAsync());
            if (form != null) await Task.Delay(1100);
        }
        Assert.Null(await SubmitAgainAsync());
        Assert.Equal(1, await CountMediasAsync());

        Task<string?> SubmitAgainAsync()
        {
            if (form != null) return CommitAsync(form.CreateDraft("A", TopCategory.Audio));
            draft!.IsFileAccepted = draft.ReplacedNotice != null;
            return CommitAsync(draft);
        }
    }

    /// <summary>换上来的正被占着、取不到样本的，这时请用户核对也没有用：他点头之后又换掉了就看不出来。等读得了再问。标识证明得了的不用读内容，照常请他核对。</summary>
    [Theory]
    [InlineData("none", "list")]
    [InlineData("none", "form")]
    [InlineData("", "list")]
    public async Task ReplacementThatIsInUse_IsOnlyShownForCheckingOnceItCanBeRecognised(string identities, string how)
    {
        if (identities.Length > 0) Mount(identities);
        else if (!CanProve) return;
        var song = Write(At("A.mp3"), "作品");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync(how, song);
        ReplaceWithLookAlike(song);
        File.WriteAllText(song, "换上来的另一首，长得多");
        using (Hold(song))
        {
            Assert.Contains(identities == "none" ? "暂时读不到" : "不一样了，没有入库", await CommitAsync(draft));
            Assert.Equal(identities == "none", draft.ReplacedNotice == null);
        }
        if (identities == "none") Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        Assert.Equal(0, await CountMediasAsync());
        draft.IsFileAccepted = true;
        Assert.Null(await CommitAsync(draft));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>
    /// 最后一次核对完了、正要写进库里的那一下换成了另一首，别的程序又一直占着它，看不出还是不是核对过的那一首。不能留在库里，退回成候选。
    /// 读得了之后，换上来的要先核对，原来的那一首直接入库。
    /// </summary>
    /// <param name="how">task 是识别任务自动入库，别的见 <see cref="OpenAsync"/>。</param>
    /// <param name="isReplaced">没有换过的也一样，只是别的程序正好占着。</param>
    /// <param name="hasCopy">旁边早就有拷出来的一份，内容和时间都一样。说明不了原来的名字上这一个是改了名过去的，记录不能跟到它上面。</param>
    [Theory]
    [InlineData("list", false, true)]
    [InlineData("batch", true, true)]
    [InlineData("dialog", false, true)]
    [InlineData("task", false, true)]
    [InlineData("list", true, false)]
    [InlineData("form", false, false)]
    [InlineData("list", false, false, true)]
    [InlineData("dialog", false, false, true)]
    public async Task ImportThatCannotBeCheckedAfterwards_GoesBackToPending(string how, bool isFolder, bool isReplaced, bool hasCopy = false)
    {
        Mount("none");
        var path = isFolder ? At("专辑") : At("A.mp3");
        var (song, away, busy) = (Write(isFolder ? At("专辑", "01.mp3") : path, "作品"), "", default(FileStream));
        if (hasCopy) File.SetLastWriteTimeUtc(Write(At("A 副本.mp3"), "作品"), File.GetLastWriteTimeUtc(song));
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        if (how == "task") await ImportWhileAsync(how, path, TakeAsync);
        else
        {
            var draft = await OpenAsync(how, path);
            _beforeWriting = TakeAsync;
            Assert.Contains("内容读不到了", await CommitAsync(draft, how));
            Assert.Null(draft.ReplacedNotice); // 说不清换没换过，不能请他点头
            Assert.Contains("暂时读不到", await CommitAsync(draft, how));
        }
        Assert.Equal(0, await CountMediasAsync());
        Assert.Equal([$"{Path.GetFileName(path)} = A"], await RowsAsync());
        busy!.Dispose();
        if (isReplaced)
        {
            Assert.Contains("不一样了，没有入库", await CommitAsync(await LoadAsync(path)));
            File.Move(away, song, overwrite: true);
        }
        Assert.Null(await CommitAsync(await LoadAsync(path)));
        Assert.Equal(1, await CountMediasAsync());

        Task TakeAsync()
        {
            if (isReplaced) away = ReplaceWithLookAlike(song);
            busy = Hold(song);
            return Task.CompletedTask;
        }
    }

    /// <summary>同上，别的程序只是看了一眼，马上就让开了：没有换过的照常入库，不用再点一次。</summary>
    [Fact]
    public async Task ImportThatCanBeCheckedAMomentLater_Stays()
    {
        Mount("none");
        var (song, mount, looks) = (Write(At("A.mp3"), "作品"), _storage.Alter!, 0);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", song);
        _beforeWriting = () =>
        {
            var busy = Hold(song);
            _storage.Alter = (path, found) =>
            {
                if (path == song && ++looks == 5) busy.Dispose(); // 又看了两三遍才让开
                return mount(path, found);
            };
            return Task.CompletedTask;
        };
        Assert.Null(await CommitAsync(draft));
        Assert.True(looks >= 5);
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>
    /// 用户填了编号，排队的时候换成了另一首，轮到的时候正被占着，看不出换过。识别出来的先留成候选，记着的还是点的时候取的样本：读得了之后入库，看得出来不是他点的那一首。没有换过的直接入库。
    /// </summary>
    /// <param name="isImported">用户开着自动入库。</param>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false)]
    [InlineData(false, false, true)]
    public async Task QueuedRequestWhoseFileIsInUseWhenItIsItsTurn_IsCheckedBeforeItIsImported(bool isFolder, bool isReplaced, bool isImported = false)
    {
        Mount("none");
        var path = isFolder ? At("专辑") : At("A.mp3");
        var song = Write(isFolder ? At("专辑", "01.mp3") : path, "作品");
        Write(At("说明.txt"), "这里还有别的");
        var options = PickNumber();
        options.AutoAddToDatabase = isImported;
        var task = await SubmitAsync(path, options: options);
        var away = isReplaced ? ReplaceWithLookAlike(song) : "";
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        using (Hold(song)) await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal([$"{Path.GetFileName(path)} = A"], await RowsAsync());
        Assert.Equal(0, await CountMediasAsync());
        if (isReplaced)
        {
            Assert.Contains("不一样了，没有入库", await CommitAsync(await LoadAsync(path)));
            File.Move(away, song, overwrite: true);
        }
        Assert.Null(await CommitAsync(await LoadAsync(path)));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>候选的样本是识别的时候取的。之后换成了另一首，正被占着，用户又点了一次识别，这次取不到样本，不能把原来取的丢了。</summary>
    /// <param name="what">song 是单独的一首，album 是专辑，里面取过样本的是最长的那一首。added 是专辑里又放进来短的一首，renamed 是最长的那一首换了个名字，twins 是有两首一样长，都换了名字。</param>
    [Theory]
    [InlineData("song")]
    [InlineData("album")]
    [InlineData("album, added")]
    [InlineData("album, renamed")]
    [InlineData("album, twins")]
    public async Task CandidateIdentifiedAgainWhileItIsInUse_KeepsItsSample(string what)
    {
        Mount("none");
        var path = what == "song" ? At("A.mp3") : At("专辑");
        var (song, twin) = (Write(what == "song" ? path : At("专辑", "01.mp3"), "作品，最长的"), At("专辑", "02.mp3"));
        if (what == "album, twins") File.SetLastWriteTimeUtc(Write(twin, "也是，最长的"), File.GetLastWriteTimeUtc(song));
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        await IdentifyAsync(path);
        var (away, modified) = (Folder + "-原来的.mp3", File.GetLastWriteTimeUtc(song));
        File.Move(song, away);
        var other = what is "album, renamed" or "album, twins" ? At("专辑", "新 01.mp3") : song;
        File.SetLastWriteTimeUtc(Write(other, "别的，最长的"), modified);
        if (what == "album, twins") File.Move(twin, At("专辑", "新 02.mp3"));
        if (what == "album, added") Write(twin, "短的");
        using (Hold(other)) await IdentifyAsync(path);
        Assert.Contains("没有入库", await CommitAsync(await LoadAsync(path)));
        Assert.Equal(0, await CountMediasAsync());
        File.Move(away, other, overwrite: true);
        Assert.Null(await CommitAsync(await LoadAsync(path)));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>
    /// 库里的那一部取过样本，改了名，在新的位置上识别的时候正被占着，这次取不到。跟过去之后还记着原来取的：正要写进去的那一下换成了一样长的另一首，看得出来，记录放回原来的位置。
    /// </summary>
    /// <param name="isReplaced">没有换掉的跟过去，样本也还在，以后还要靠它认。</param>
    [Theory]
    [InlineData("list", false, true)]
    [InlineData("dialog", true, true)]
    [InlineData("list", true, false)]
    [InlineData("batch", false, false)]
    public async Task FormerWorkIdentifiedAgainWhileItIsInUse_KeepsItsSample(string how, bool isFolder, bool isReplaced)
    {
        if (!CanProve) return;
        _storage.IsOnNetwork = true;
        PretendTheyAreOld();
        var (from, to, away) = (isFolder ? At("A") : At("A.mp3"), isFolder ? At("B") : At("B.mp3"), "");
        var (song, before, after) = (isFolder ? At("B", "01.mp3") : to, Path.GetFileName(from), Path.GetFileName(to));
        Write(isFolder ? At("A", "01.mp3") : from, "作品");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("A", "1") with { Links = [new Uri("https://example.com/work/1")] });
        await IdentifyAsync(from, isImported: true);
        await FavoriteAllAsync();
        MoveFolder(from, to);
        MediaDraft draft;
        using (Hold(song)) draft = await OpenAsync(how, to);
        if (isReplaced)
        {
            _beforeWriting = () => { away = ReplaceWithLookAlike(song); return Task.CompletedTask; };
            Assert.Contains("没有入库", await CommitAsync(draft, how));
            Assert.Equal([$"{before} = A", $"{after} = A"], await RowsAsync());
            Assert.Equal(before, (await ReadSourcesAsync(1)).Single().Path);
            File.Move(away, song, overwrite: true);
            draft = await LoadAsync(to);
        }
        Assert.Null(await CommitAsync(draft, how));
        Assert.Equal([$"{after} = A"], await RowsAsync());
        Assert.NotEqual("", SeenFile.ReadSample((await ReadRowAsync(to)).FileKey) ?? "");
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>
    /// 用户点的识别还没有写进去，文件夹里换成了另一张专辑，名字、长度和时间都一样，后台给它识别出了候选，又正被占着，说不清是哪一张。它的候选不能换成用户点的那一张的。
    /// </summary>
    [Theory]
    [InlineData("asking")]
    [InlineData("writing")]
    public async Task AlbumThatIsInUseWhenTheResultIsWritten_KeepsItsOwnCandidate(string when)
    {
        Mount("none");
        var (album, busy, before) = (At("专辑"), new List<FileStream>(), default((int, string, string?, int?, DateTime?, string?)));
        foreach (var name in new[] { "01.mp3", "02.mp3" }) Write(Path.Combine(album, name), $"{name}，第一张");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = async (_, _) =>
        {
            if (when == "asking") await ReplaceAsync();
            else _beforeWriting = ReplaceAsync;
            return AudioWork("用户选的", "1");
        };
        var task = await SubmitAsync(album);
        await Runner.ExecuteTaskAsync(task, null);
        busy.ForEach(file => file.Dispose());
        Assert.Equal(["专辑 = 第二张"], await RowsAsync());
        Assert.Equal(before, await ReadRowAsync(album));
        Assert.False(IsSuccessful(task));

        async Task ReplaceAsync()
        {
            await RefillWithLookAlikesAsync(album);
            var respond = Website.RespondAsync;
            Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("第二张", "2"));
            await IdentifyAsync(album, isScan: true);
            Website.RespondAsync = respond;
            before = await ReadRowAsync(album);
            busy.AddRange(Directory.GetFiles(album).Select(Hold));
        }
    }

    /// <summary>同上，没有换过，网络盘上里面的标识证明就是用户点的那一张。读不了内容也不要紧，用户点的结果换掉后台识别的。</summary>
    [Fact]
    public async Task AlbumThatIsInUseButProvenByItsIdentity_TakesTheUsersResult()
    {
        if (!CanProve) return;
        _storage.IsOnNetwork = true;
        PretendTheyAreOld();
        var (album, busy) = (At("专辑"), new List<FileStream>());
        foreach (var name in new[] { "01.mp3", "02.mp3" }) Write(Path.Combine(album, name), $"{name}，第一张");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = async (_, _) =>
        {
            Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("自动猜的", "2"));
            Write(Path.Combine(album, "03.mp3"), "刚刚又放进来一首"); // 两边看到的不一样了，要到磁盘上核对
            await IdentifyAsync(album, isScan: true);
            busy.AddRange(Directory.GetFiles(album).Select(Hold));
            return AudioWork("用户选的", "1");
        };
        var task = await SubmitAsync(album);
        await Runner.ExecuteTaskAsync(task, null);
        busy.ForEach(file => file.Dispose());
        Assert.Equal(["专辑 = 用户选的"], await RowsAsync());
        Assert.True(IsSuccessful(task));
    }

    /// <summary>
    /// exFAT 上，库里的那一首删掉之后，空出来的编号给了新放进来的另一首，创建时间也沿用了，长度和修改时间又碰巧一样，而且正被占着。没有在运行的时候放进来的，之后核对的时候说不清是不是它改了名，收藏不能跟过去。
    /// 就是那一首改了名的，读得了之后照常跟过去。
    /// </summary>
    /// <param name="isFolder">改名的是一张专辑，里面只有它。</param>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task FileInUseWithTheNumberOfAnImportedOne_IsNotTakenForItWhileItCannotBeRead(bool isFolder, bool isSame)
    {
        _storage.Alter = (path, found) => found with { Identity = found.Identity == null ? null : $"win:1:{(Path.GetExtension(path) == ".mp3" ? 2 : path == Folder ? 3 : 4)}:1dc0a7b20000000" };
        var (path, moved) = isFolder ? (At("A"), At("B")) : (At("A.mp3"), At("B.mp3"));
        var (song, other) = isFolder ? (At("A", "01.mp3"), At("B", "01.mp3")) : (path, moved);
        Write(song, "作品");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        await IdentifyAsync(path, isImported: true);
        await FavoriteAllAsync();
        var (before, modified) = (await ReadSourcesAsync(1), File.GetLastWriteTimeUtc(song));
        if (isFolder) DeleteFolder(path);
        else File.Delete(song);
        File.SetLastWriteTimeUtc(Write(other, isSame ? "作品" : "别的"), modified);
        using (Hold(other)) await FollowAsync();
        Assert.Equal(before, await ReadSourcesAsync(1));
        await FollowAsync();
        if (isSame) Assert.Equal([$"{Path.GetFileName(moved)} = A"], await RowsAsync());
        else Assert.Equal(before, await ReadSourcesAsync(1));

        Task FollowAsync() => Use<UnnoticedRenames>().RunAsync(s => s.FollowAsync(Folder, _ => false, default));
    }

    /// <summary>
    /// 同上，库里的是一张只有一首歌的专辑，播放器选在外面。歌和文件夹都删掉了，空出来的编号给了单独放着的另一首，识别出来的是同一部作品。原来的记录、收藏和播放器都不动，新的留着。
    /// 反过来，库里的是单独的一首，另一首放在文件夹里的也一样。就是那一首搬了出来、放了进去的，照样跟过去。正被占着的先不入库。
    /// </summary>
    /// <param name="what">song 是专辑变成了单独的一首，album 是单独的一首放进了专辑。</param>
    [Theory]
    [InlineData("song", "list", false, false)]
    [InlineData("song", "dialog", false, false)]
    [InlineData("song", "list", true, false)]
    [InlineData("song", "list", false, true)]
    [InlineData("song", "list", true, true)]
    [InlineData("album", "list", false, true)]
    [InlineData("album", "list", true, true)]
    public async Task AnotherFileThatGotTheNumberOfTheOnlySong_DoesNotTakeItsRecord(string what, string how, bool isSame, bool isInUse)
    {
        _storage.Alter = (path, found) => found with { Identity = found.Identity == null ? null : $"win:1:{(Path.GetExtension(path) switch { ".mp3" => 2, ".exe" => 5, _ => path == Folder ? 3 : 4 })}:1dc0a7b20000000" };
        var isAlbum = what == "album";
        var (from, to, player) = (isAlbum ? At("A.mp3") : At("专辑"), isAlbum ? At("专辑") : At("A.mp3"), Write(At("播放器.exe"), "播放器"));
        var (song, other) = (isAlbum ? from : At("专辑", "A.mp3"), isAlbum ? At("专辑", "A.mp3") : to);
        Write(song, "作品");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("A", "1") with { Links = [new Uri("https://example.com/work/1")] });
        await IdentifyAsync(from, isImported: true);
        await FavoriteAllAsync();
        await ChooseAsync(1, player);
        var (before, modified) = (await ReadSourcesAsync(1), File.GetLastWriteTimeUtc(song));
        if (isAlbum) File.Delete(song);
        else DeleteFolder(from);
        File.SetLastWriteTimeUtc(Write(other, isSame ? "作品" : "别的"), modified);
        var draft = await OpenAsync(how, to);
        if (isInUse)
        {
            using (Hold(other)) Assert.Contains("暂时读不到", await CommitAsync(draft));
            Assert.Equal(before, await ReadSourcesAsync(1));
        }
        var why = await CommitAsync(draft);
        Assert.Equal(1, await CountMediasAsync());
        if (isSame)
        {
            Assert.Null(why);
            Assert.Equal([$"{Path.GetFileName(to)} = A"], await RowsAsync());
            Assert.Equal(["A #1 播放器.exe"], await LinksAsync());
            return;
        }
        Assert.NotNull(why);
        Assert.Equal(before, await ReadSourcesAsync(1));
        string[] rows = how == "list" ? [$"{Path.GetFileName(from)} = A", $"{Path.GetFileName(to)} = A"] : [$"{Path.GetFileName(from)} = A"];
        Assert.Equal(rows.Order(), (await RowsAsync()).Order());
    }

    /// <summary>
    /// 程序没有开着、存储断开的时候改了名，核对的时候新的名字上正被占着，看不出是不是它。先不跟过去，也不能在那里另外登记，不然原来的记录就再也跟不过去了，收藏一直指着不存在的位置。
    /// 让开之后自己接着核对，不用重新启动。没有监视的文件夹没有谁会来接着核对，用户再扫描一遍的时候跟过去。
    /// </summary>
    /// <param name="storage">reused name 是 exFAT、Windows 上看到的 Samba，renumbered folders 是改一次名文件夹编号就变的 FAT32，number 是重新挂载之后编号全变了的网络盘，见 <see cref="Mount"/>。</param>
    /// <param name="isManual">资料是用户自己填的，没有作品页，靠它认不出是同一部。</param>
    /// <param name="when">start 是程序启动的时候，unwatchable 也是，但是系统的监听数量用完了，一直没能监听。outage 是断开之后又接上的时候，scan 是没有监视的文件夹，用户自己扫描的时候。</param>
    [Theory]
    [InlineData("reused name", false, true, "start")]
    [InlineData("reused name", true, true, "start")]
    [InlineData("renumbered folders", true, true, "start")]
    [InlineData("number", false, false, "start")]
    [InlineData("number", false, true, "outage")]
    [InlineData("reused name", false, true, "unwatchable")]
    [InlineData("reused name", false, true, "scan")]
    [InlineData("renumbered folders", true, false, "scan")]
    public async Task WorkRenamedUnnoticedThatIsInUseWhenItIsChecked_FollowsOnceItCanBeRead(string storage, bool isFolder, bool isManual, string when)
    {
        if (!CanProve || IsMac || storage == "number" && OperatingSystem.IsWindows()) return; // Windows 上编号会变的只有 FAT，重新编过号的单个文件本来就认不出来
        _storage.IsOnNetwork = true;
        _storage.RetryAfter = TimeSpan.FromSeconds(1);
        Mount(storage);
        var (path, moved, title) = (isFolder ? At("A") : At("A.mp3"), isFolder ? At("B") : At("B.mp3"), isManual ? "我填的" : "A");
        Write(isFolder ? At("A", "01.mp3") : path, "作品");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (query, _) => Task.FromResult<WorkMetadata?>(query.FileName.Contains("说明") ? null : AudioWork("A", "1") with { Links = [new Uri("https://example.com/work/1")] });
        if (isManual) await ImportAsync(path, title);
        else await IdentifyAsync(path, isImported: true);
        await FavoriteAllAsync();
        if (when == "outage")
        {
            await WatchAsync();
            _storage.Hang(Folder);
            await UntilAsync(() => Monitor.GetStatus(Folder)!.IsRecovering);
        }
        MoveFolder(path, moved);
        if (storage == "number") Mount(storage, again: true);
        using (Hold(isFolder ? At("B", "01.mp3") : moved))
        {
            if (when == "unwatchable") _storage.Subscribing = () => throw new IOException("监听的数量用完了");
            if (when is "start" or "unwatchable") await StartUpAndScanAsync();
            else if (when == "scan") await ScanAllAsync();
            else
            {
                _storage.Recover();
                await UntilAsync(() => !Monitor.GetStatus(Folder)!.IsRecovering);
                await Task.Delay(Settled * 2);
                await ExecuteQueuedAsync();
            }
            Assert.Equal([$"{Path.GetFileName(path)} = {title}"], await OthersAsync()); // 还在原处，没有另外登记
        }
        if (when == "scan") await ScanAllAsync();
        else await UntilAsync(async () => !(await OthersAsync()).Contains($"{Path.GetFileName(path)} = {title}"));
        await ExecuteQueuedAsync();
        Assert.Equal([$"{Path.GetFileName(moved)} = {title}"], await OthersAsync());
        Assert.Equal([$"{title} #1 {(isFolder ? "" : "B.mp3")}"], await LinksAsync());
        Assert.Equal(1, await Use<MediaDbContext>().RunAsync(db => db.Medias.CountAsync(m => m.Favorites.Any())));
    }

    /// <summary>同上，没有监视的文件夹里，扫描的时候没有登记它，用户看着没有结果，自己又去识别。还读不了的说明原因，读得了的原来的记录跟过来，都不能另外登记。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FileLeftOutByAScan_IsNotRegisteredByTheUserEither(bool isInUse)
    {
        if (!CanProve || IsMac) return;
        Mount("reused name");
        Write(At("A.mp3"), "作品");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (query, _) => Task.FromResult<WorkMetadata?>(query.FileName.Contains("说明") ? null : AudioWork("自动猜的", "2"));
        await ImportAsync(At("A.mp3"), "我填的");
        MoveFolder(At("A.mp3"), At("B.mp3"));
        using (Hold(At("B.mp3"))) await ScanAllAsync();
        using (isInUse ? Hold(At("B.mp3")) : null)
        {
            var count = CountChecks();
            var found = await Use<FilesService>().RunAsync(s => s.IdentifyForPreviewAsync(At("B.mp3"), null));
            if (isInUse) Assert.Contains("要等原来的记录跟过来", found.FailureMessage);
            Assert.Equal(0, count()); // 只看它，不用都对一遍
            Assert.Equal([isInUse ? "A.mp3 = 我填的" : "B.mp3 = 我填的"], await OthersAsync());
        }
        await ScanAllAsync();
        Assert.Equal(["B.mp3 = 我填的"], await OthersAsync());
    }

    /// <summary>同上，那时只扫描了它所在的架子。让开了才看出是另一张，之后扫描外面的整个文件夹、开始监视它，都要重新看，照常识别，不能一直当作在等原来的记录。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FileLeftOutByAScanOfItsShelf_IsLookedAtAgainWithTheFolderAroundIt(bool isScan)
    {
        if (!CanProve || IsMac) return;
        _storage.Alter = (place, found) => found.Identity != null && Path.GetDirectoryName(place) != Folder ? found with { Identity = $"win:1:{(found.IsFolder ? 5 : 6)}:1dc0a7b20000000" } : found; // exFAT 上空出来的编号，创建时间也沿用了
        var (path, moved) = (At("架子", "A"), At("架子", "B"));
        Write(At("架子", "A", "01.mp3"), "作品");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (query, _) => Task.FromResult<WorkMetadata?>(query.FileName.Contains("说明") ? null : AudioWork("另一张", "2"));
        await ImportAsync(path, "我填的");
        MoveFolder(path, moved);
        ReplaceWithLookAlike(At("架子", "B", "01.mp3"));
        using (Hold(At("架子", "B", "01.mp3"))) await ScanAllAsync(At("架子"));
        Assert.Equal(["架子/A = 我填的"], await OthersAsync());
        Assert.Equal([moved], await FindBeingRenamedAsync());
        if (isScan) await ScanAllAsync();
        else await WatchAsync();
        Assert.Empty(await FindBeingRenamedAsync());
        Assert.Equal("另一张", (await OpenAsync("dialog", moved)).Preview.Title);
    }

    /// <summary>同上，用户照新的名字识别过一次，没有匹配上，那里只留着一个名字。这样的一定会让开，照样要等，不能当作那里已经登记了别的。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AlbumRenamedToANameWithoutAResult_IsStillWaitedFor(bool isScan)
    {
        if (!CanProve || IsMac) return;
        _storage.RetryAfter = TimeSpan.FromSeconds(1);
        Mount("renumbered folders");
        Write(At("A", "01.mp3"), "作品");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(null);
        await ImportAsync(At("A"), "我填的");
        await FavoriteAllAsync();
        MoveFolder(At("A"), At("B"));
        await IdentifyAsync(At("B"));
        Assert.Equal(["A = 我填的", "B = "], await OthersAsync());
        Website.RespondAsync = (query, _) => Task.FromResult<WorkMetadata?>(query.FileName.Contains("说明") ? null : AudioWork("自动猜的", "2"));
        using (Hold(At("B", "01.mp3")))
        {
            if (isScan) await ScanAllAsync();
            else await StartUpAndScanAsync();
            Assert.Equal(["A = 我填的", "B = "], await OthersAsync());
        }
        if (isScan) await ScanAllAsync();
        else await UntilAsync(async () => (await OthersAsync()).Length == 1);
        Assert.Equal(["B = 我填的"], await OthersAsync());
        Assert.Equal(1, await Use<MediaDbContext>().RunAsync(db => db.Medias.CountAsync(m => m.Favorites.Any())));
    }

    /// <summary>
    /// 同上，让开了才看出不是它：那里是碰巧一样长、用了同一个编号的另一首。原来的记录不动，这一首照常识别。等着的时候用户自己也不能在那里登记，会说明原因。
    /// 等着的时候原来的名字上又放进来了另一张的，跟过去之后也要识别。用户移除了原来的记录的，不用再等。
    /// </summary>
    /// <param name="what">another 是另一首，returned 是原来的名字上又放进来了一张，removed 是等着的时候用户移除了原来的记录。</param>
    [Theory]
    [InlineData("another")]
    [InlineData("returned")]
    [InlineData("removed")]
    public async Task FileThatIsInUseWhenItIsChecked_IsIdentifiedOnceItIsKnownToBeAnother(string what)
    {
        if (!CanProve || IsMac) return;
        _storage.RetryAfter = TimeSpan.FromSeconds(1);
        if (what == "returned") Mount("reused name");
        else _storage.Alter = (place, found) => found.Identity != null && place.EndsWith(".mp3") ? found with { Identity = "win:1:5:1dc0a7b20000000" } : found; // exFAT 上空出来的编号，创建时间也沿用了
        var (path, moved) = what == "returned" ? (At("A"), At("B")) : (At("A.mp3"), At("B.mp3"));
        var (before, after) = (Path.GetFileName(path), Path.GetFileName(moved));
        Write(what == "returned" ? At("A", "01.mp3") : path, "作品");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (query, _) => Task.FromResult<WorkMetadata?>(query.FileName.Contains("说明") ? null : AudioWork(query.FileName.Contains('A') ? "后来放进来的" : "另一首", "2"));
        await ImportAsync(path, "我填的");
        MoveFolder(path, moved);
        if (what == "another") ReplaceWithLookAlike(moved);
        using (Hold(what == "returned" ? At("B", "01.mp3") : moved))
        {
            await StartUpAndScanAsync();
            Assert.Equal([$"{before} = 我填的"], await OthersAsync());
            if (what == "another") Assert.Contains("要等原来的记录跟过来", (await Use<FilesService>().RunAsync(s => s.IdentifyForPreviewAsync(moved, null))).FailureMessage);
            if (what == "returned") Write(At("A", "01.mp3"), "后来放进来的，长得多");
            if (what == "removed") await RemoveAsync(path);
            await Task.Delay(Settled * 2);
            await ExecuteQueuedAsync();
        }
        string[] expected = what switch { "another" => [$"{before} = 我填的", $"{after} = 另一首"], "returned" => [$"{before} = 后来放进来的", $"{after} = 我填的"], _ => [$"{after} = 另一首"] };
        for (var until = DateTime.UtcNow.AddSeconds(30); DateTime.UtcNow < until && !(await OthersAsync()).SequenceEqual(expected); await Task.Delay(500)) await ExecuteQueuedAsync();
        Assert.Equal(expected, await OthersAsync());
    }

    /// <summary>同上，等着的时候又改了名，这次收到了通知。要等的是最后的名字，那里也不能另外登记。</summary>
    [Fact]
    public async Task FileRenamedAgainWhileItIsWaitedFor_IsFollowedToItsLastName()
    {
        if (!CanProve || IsMac) return;
        _storage.RetryAfter = TimeSpan.FromSeconds(1);
        Mount("reused name");
        Write(At("A.mp3"), "作品");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (query, _) => Task.FromResult<WorkMetadata?>(query.FileName.Contains("说明") ? null : AudioWork("另外登记的", "2"));
        await ImportAsync(At("A.mp3"), "我填的");
        MoveFolder(At("A.mp3"), At("B.mp3"));
        using (Hold(At("B.mp3"))) await StartUpAndScanAsync();
        MoveFolder(At("B.mp3"), At("C.mp3")); // Windows 上占着的改不了名
        using (Hold(At("C.mp3")))
        {
            await Task.Delay(Settled * 2);
            await ExecuteQueuedAsync();
            Assert.Equal(["A.mp3 = 我填的"], await OthersAsync());
        }
        await UntilAsync(async () => (await OthersAsync()).Contains("C.mp3 = 我填的"));
        await Task.Delay(Settled);
        await ExecuteQueuedAsync();
        Assert.Equal(["C.mp3 = 我填的"], await OthersAsync());
    }

    /// <summary>新的名字上原来登记着用户填好的另一首，那一首已经删掉了。它的记录不走，读得了也跟不过去，不用等：在那里识别、入库照常，不能一直说在等原来的记录。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FileThatIsInUseWhenItIsChecked_IsOnlyWaitedForWhenItCanFollow(bool isTaken)
    {
        if (!CanProve || IsMac) return;
        MountWithoutProof();
        Write(At("A.mp3"), "作品");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(null);
        await ImportAsync(At("A.mp3"), "我填的");
        if (isTaken)
        {
            await StageAsync(Write(At("B.mp3"), "另一首，长得多"), "又填的");
            File.Delete(At("B.mp3"));
        }
        MoveFolder(At("A.mp3"), At("B.mp3"));
        using (Hold(At("B.mp3")))
        {
            await WatchAsync();
            Assert.Equal(isTaken ? [] : [At("B.mp3")], await FindBeingRenamedAsync());
        }
    }

    /// <summary>从现在起，把登记过的都对了几遍，还有看不出来的。</summary>
    private Func<int> CountChecks()
    {
        var count = 0;
        _log!.Written = entry => { if (entry.MessageTemplate.Text.StartsWith("多半改过名")) Interlocked.Increment(ref count); };
        return () => count;
    }

    /// <summary>
    /// 专辑和里面单独登记过的两首都要跟着改名，核对的时候只有其中一首正被占着。三条一起等，让开之后一起跟过去：分开了的话，专辑已经在新的名字上，剩下的那一条以后就不知道该到哪里去找。里面的不能当作新放进来的另外登记。
    /// 等的时候文件夹又改了名、程序重新启动过、存储断开过，都要跟得到最后。
    /// </summary>
    /// <param name="busy">正被占着的是哪一首，01 是最长的，看专辑还是不是它要读它。</param>
    /// <param name="meanwhile">
    /// 等的时候发生了什么。renamed 是监视着的时候又改了一次名，closed 是程序关掉之后改的，back 是关掉之后改回了原来的名字，detached 是存储断开了一会儿，露出来的挂载点是空的。
    /// scan 是没有监视，用户扫描了几遍。replaced 是那一首改名之前就换成了另一首，让开了才看得出来，它的记录留在原处。still in use 是一直占着，这时只看它，不用把登记过的几千条一遍遍地都对一次。
    /// </param>
    [Theory]
    [InlineData("reused name", "02", "still in use")]
    [InlineData("reused name", "01", "still in use")]
    [InlineData("number", "02", "")]
    [InlineData("reused name", "01", "")]
    [InlineData("reused name", "02", "renamed")]
    [InlineData("reused name", "01", "renamed")]
    [InlineData("reused name", "02", "closed")]
    [InlineData("reused name", "01", "closed")]
    [InlineData("reused name", "01", "back")]
    [InlineData("reused name", "02", "detached")]
    [InlineData("reused name", "02", "scan")]
    [InlineData("number", "02", "scan")]
    [InlineData("reused name", "02", "replaced")]
    public async Task RenamedAlbumOrItsSongIsInUse_BothFollowTogether(string storage, string busy, string meanwhile)
    {
        if (!CanProve || IsMac || (storage == "number" || meanwhile == "detached") && OperatingSystem.IsWindows()) return; // Windows 上里面有文件占着的文件夹挪不走
        _storage.IsOnNetwork = true;
        _storage.RetryAfter = TimeSpan.FromSeconds(1);
        Mount(storage);
        var (album, song, last) = (At("A"), Write(At("A", "02.mp3"), "短的"), meanwhile is "renamed" or "closed" ? "C" : meanwhile == "back" ? "A" : "B");
        Write(At("A", "01.mp3"), "最长的一首");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(null);
        await ImportAsync(album, "专辑");
        await ImportAsync(song, "里面的一首");
        await ImportAsync(Write(At("A", "03.mp3"), "别的一首"), "里面的另一首");
        if (meanwhile == "replaced")
        {
            var (identity, mount) = (_storage.Inspect(song).Identity, _storage.Alter!);
            _storage.Alter = (path, found) => mount(path, found) is { Identity: not null } it && path.EndsWith("02.mp3") ? it with { Identity = identity } : mount(path, found); // 用了同一个编号
            ReplaceWithLookAlike(song);
        }
        MoveFolder(album, At("B"));
        if (storage == "number") Mount(storage, again: true);
        string[] before = ["A = 专辑", "A/02.mp3 = 里面的一首", "A/03.mp3 = 里面的另一首"];
        string[] after = meanwhile == "replaced" ? ["A/02.mp3 = 里面的一首", "B = 专辑", "B/03.mp3 = 里面的另一首"] : [.. before.Select(row => last + row[1..])];
        using (Hold(At("B", $"{busy}.mp3")))
        {
            if (meanwhile == "scan") await ScanAllAsync();
            else await StartUpAndScanAsync();
            Assert.Equal(before, await OthersAsync());
            Assert.Equal([At("B"), At("B", "02.mp3"), At("B", "03.mp3")], (await FindBeingRenamedAsync()).Order());
            if (meanwhile == "still in use")
            {
                var count = CountChecks();
                await Task.Delay(_storage.RetryAfter * 4);
                Assert.Equal(0, count());
            }
            if (meanwhile is "closed" or "back") Assert.True(await Monitor.StopAsync(Folder));
            if (meanwhile == "detached")
            {
                Directory.Move(Folder, Folder + "-断开的");
                await UntilAsync(() => Monitor.GetStatus(Folder)!.IsRecovering);
                await Task.Delay(_storage.RetryAfter * 4);
                Assert.Contains(At("B"), await FindBeingRenamedAsync()); // 找不到了，不能当作有了结论
                Directory.CreateDirectory(Folder);
                await UntilAsync(() => !Monitor.GetStatus(Folder)!.IsRecovering);
                Directory.Delete(Folder);
                Directory.Move(Folder + "-断开的", Folder);
                await UntilAsync(() => Monitor.GetStatus(Folder)!.IsRecovering);
                await UntilAsync(() => !Monitor.GetStatus(Folder)!.IsRecovering);
                Assert.Equal(before, await OthersAsync());
            }
        }
        if (last != "B") MoveFolder(At("B"), At(last));
        if (meanwhile is "closed" or "back") await WatchAsync();
        if (meanwhile == "scan") await ScanAllAsync();
        await UntilAsync(async () => (await FindBeingRenamedAsync()).Count == 0);
        await Task.Delay(Settled);
        await ExecuteQueuedAsync();
        Assert.Equal(after, await OthersAsync());
    }

    /// <summary>同上，等着的时候专辑看着像文件不见了，用户把它从库里移除了。里面单独登记的那一首有自己的收藏，读得了之后照样要跟过去。</summary>
    /// <param name="isChecked">移除之后、让开之前又对过一遍。</param>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task SongWhoseAlbumIsRemovedWhileTheyAreWaitedFor_StillFollows(bool isScan, bool isChecked)
    {
        if (!CanProve || IsMac) return;
        MountWithoutProof();
        _storage.RetryAfter = TimeSpan.FromSeconds(1);
        Write(At("A", "01.mp3"), "最长的一首");
        var song = Write(At("A", "02.mp3"), "短的");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(null);
        await ImportAsync(At("A"), "专辑");
        await ImportAsync(song, "里面的一首");
        MoveFolder(At("A"), At("B"));
        using (Hold(At("B", "02.mp3")))
        {
            if (isScan) await ScanAllAsync();
            else await StartUpAndScanAsync();
            await RemoveAsync(At("A"));
            if (isChecked) await ScanAllAsync();
            Assert.Equal(isChecked ? ["A/02.mp3 = 里面的一首", "B = "] : ["A/02.mp3 = 里面的一首"], await OthersAsync());
        }
        if (isScan) await ScanAllAsync();
        else await UntilAsync(async () => (await FindBeingRenamedAsync()).Count == 0);
        await Task.Delay(Settled);
        await ExecuteQueuedAsync();
        Assert.Equal(["B = ", "B/02.mp3 = 里面的一首"], await OthersAsync());
    }

    /// <summary>
    /// 同上，专辑里最长的那一首换过了，看得出不是原来那一张，它的记录留在原处。里面单独登记过的还认得出来，要跟过去，核对的时候有一首正被占着。等它的时候专辑的新名字也不能先登记：两条记着的是同一个文件夹，分不清是谁改了名，里面的就再也找不到了。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SongsOfAnAlbumThatWasReplaced_FollowOnceTheyCanBeRead(bool isScan)
    {
        if (!CanProve || IsMac) return;
        MountWithoutProof();
        _storage.RetryAfter = TimeSpan.FromSeconds(1);
        var (longest, song) = (Write(At("A", "01.mp3"), "最长的一首，比别的加起来还长"), Write(At("A", "02.mp3"), "短的"));
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (query, _) => Task.FromResult<WorkMetadata?>(query.FileName.Contains("说明") ? null : AudioWork("换上来的一张", "2"));
        await ImportAsync(At("A"), "专辑");
        await ImportAsync(song, "里面的一首");
        await ImportAsync(Write(At("A", "03.mp3"), "也短"), "里面的另一首");
        File.Delete(longest);
        Write(longest, "换上来的另一版，比别的加起来还长，也比原来的长");
        MoveFolder(At("A"), At("B"));
        using (Hold(At("B", "02.mp3")))
        {
            if (isScan) await ScanAllAsync();
            else await StartUpAndScanAsync();
            Assert.Equal(["A = 专辑", "A/02.mp3 = 里面的一首", "A/03.mp3 = 里面的另一首"], await OthersAsync());
        }
        if (isScan) await ScanAllAsync();
        else await UntilAsync(async () => (await FindBeingRenamedAsync()).Count == 0);
        string[] expected = ["A = 专辑", "B = 换上来的一张", "B/02.mp3 = 里面的一首", "B/03.mp3 = 里面的另一首"];
        for (var until = DateTime.UtcNow.AddSeconds(15); DateTime.UtcNow < until && !(await OthersAsync()).SequenceEqual(expected); await Task.Delay(300)) await ExecuteQueuedAsync();
        Assert.Equal(expected, await OthersAsync());
    }

    /// <summary>
    /// 没有监视的时候改了名、正等着核对的那一首，又和另一首互换了名字，这次收到了通知，换过去之后又被占着。另一首的改名也还没有结论，核对时不看它用着的名字。这时扫描又对了一遍：没有看过的不能当作有了结论，不然那个名字就登记成了另一条，原来的记录再也跟不过去。
    /// </summary>
    [Fact]
    public async Task SongThatIsWaitedForSwappedWithAnother_IsStillWaitedFor()
    {
        if (!CanProve || IsMac) return;
        MountWithoutProof();
        _storage.RetryAfter = TimeSpan.FromSeconds(1);
        var (one, other) = (Write(At("A.mp3"), "第一首"), Write(At("M.mp3"), "第二首"));
        File.SetLastWriteTimeUtc(other, File.GetLastWriteTimeUtc(one));
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(null);
        await ImportAsync(one, "第一首");
        await ImportAsync(other, "第二首");
        MoveFolder(one, At("B.mp3"));
        using (Hold(At("B.mp3"))) await WatchAsync();
        Assert.Equal([At("B.mp3")], await FindBeingRenamedAsync());
        await RenameAsync(("B.mp3", "B.mp3.临时"), ("M.mp3", "B.mp3"), ("B.mp3.临时", "M.mp3"));
        using (Hold(other))
        {
            await Task.Delay(Settled);
            await ScanAllAsync();
            Assert.Contains(other, await FindBeingRenamedAsync());
        }
        await UntilAsync(async () => (await FindBeingRenamedAsync()).Count == 0);
        await Task.Delay(Settled);
        await ExecuteQueuedAsync();
        Assert.Equal(["B.mp3 = 第二首", "M.mp3 = 第一首"], await OthersAsync());
    }

    /// <summary>
    /// 监视着的时候经过一个临时的名字互换了两首一样长的歌，记录还没有跟过去，存储就断开了一下。接上的时候其中一首正被占着，要等它让开才知道是不是它。后面两次改名也要接着等，不能先去看：那时临时的名字上还没有记录，当作没有登记过的话，记录就一直停在那里了。
    /// </summary>
    [Theory]
    [InlineData("N.mp3")]
    [InlineData("M.mp3")]
    public async Task SongsSwappedThroughAnotherName_AreBothFollowedOnceTheyCanBeRead(string busy)
    {
        if (!CanProve || IsMac) return; // macOS 上不靠通知的先后
        MountWithoutProof();
        _storage.RetryAfter = TimeSpan.FromSeconds(1);
        var (one, other, temporary) = (Write(At("N.mp3"), "第一首"), Write(At("M.mp3"), "第二首"), At("N.mp3.临时"));
        File.SetLastWriteTimeUtc(other, File.GetLastWriteTimeUtc(one));
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(null);
        await ImportAsync(one, "第一首");
        await ImportAsync(other, "第二首");
        await WatchAsync();
        _storage.Hang(Folder);
        await RenameAsync(("N.mp3", "N.mp3.临时"), ("M.mp3", "N.mp3"), ("N.mp3.临时", "M.mp3"));
        await UntilAsync(() => Monitor.GetStatus(Folder)!.IsRecovering);
        using (Hold(At(busy)))
        {
            _storage.Recover();
            await UntilAsync(() => !Monitor.GetStatus(Folder)!.IsRecovering);
            await Task.Delay(Settled);
        }
        await UntilAsync(async () => (await FindBeingRenamedAsync()).Count == 0);
        await Task.Delay(Settled);
        await ExecuteQueuedAsync();
        Assert.Equal(["M.mp3 = 第一首", "N.mp3 = 第二首"], await OthersAsync());
    }

    /// <summary>两首歌没有通知就互换了名字，核对的时候一首正被占着。两条记录都要等它，让开之后一起对过去，不能指着对方的文件。</summary>
    [Fact]
    public async Task SongsSwappedUnnoticedWhileOneIsInUse_AreBothFollowed()
    {
        if (!CanProve) return;
        MountWithoutProof();
        _storage.RetryAfter = TimeSpan.FromSeconds(1);
        var (one, other) = (Write(At("A.mp3"), "第一首"), Write(At("B.mp3"), "第二首，长一点"));
        Write(At("说明.txt"), "这里还有别的");
        await ImportAsync(one, "第一首");
        await ImportAsync(other, "第二首");
        Swap(one, other);
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(null);
        using (Hold(one)) await StartUpAndScanAsync();
        await UntilAsync(async () => (await LinksAsync()).SequenceEqual(["第一首 #1 B.mp3", "第二首 #2 A.mp3"]));
    }

    /// <summary>重新挂载之后只剩创建时间对得上，歌改了名，旁边还有保留了创建时间的一份拷贝。改了名的那一个正被占着也算一处，分不清是哪一个，不能把收藏给了拷贝。</summary>
    [Fact]
    public async Task SongThatIsInUse_StillMakesItsCopyAmbiguous()
    {
        if (!OperatingSystem.IsLinux() || !CanProve) return;
        _storage.IsOnNetwork = true;
        var (song, moved, copy, isAgain) = (At("A.mp3"), At("B.mp3"), At("A 副本.mp3"), false);
        _storage.Alter = (_, found) => found.Identity?.Split(':', 4) is [var system, var device, var index, _] ? found with { Identity = $"{system}:{device}:{(isAgain ? "f" : "")}{index}:60000000:0" } : found;
        Write(song, "作品");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        await IdentifyAsync(song, isImported: true);
        MoveFolder(song, moved);
        File.SetLastWriteTimeUtc(Write(copy, "作品"), File.GetLastWriteTimeUtc(moved));
        isAgain = true;
        using (Hold(moved)) await Use<UnnoticedRenames>().RunAsync(s => s.FollowAsync(Folder, _ => false, default));
        Assert.Equal(["A #1 A.mp3"], await LinksAsync());
    }

    /// <summary>
    /// 问站点的时候、存候选的那一下改了名，别的程序又一直占着（下载工具改好名还在校验），没有标识，看不出是不是它。原来的名字上已经没有了，后来才有的又只有这一个，结果跟过去，不然就留在了不存在的位置上。
    /// 记着的还是点的时候取的样本：其实是碰巧一样长的另一首，入库的时候看得出来。
    /// </summary>
    /// <param name="what">
    /// replaced 是跟到了碰巧一样长的另一首上。beside 是旁边还有早就在的一份拷贝，读得了，也不能当成是它。
    /// 下面几种不跟，留在原处：copy 是旁边早就有的一份拷贝，不是它改的名；other 是同时放进来的不相干的一首，长度就不一样；imported 是已经入了库的，说不清是它就不能跟，更不能跟到旁边的那份拷贝上。
    /// </param>
    [Theory]
    [InlineData("asking", false, "")]
    [InlineData("asking", true, "")]
    [InlineData("queued", false, "")]
    [InlineData("writing", false, "")]
    [InlineData("asking", false, "replaced")]
    [InlineData("asking", false, "copy")]
    [InlineData("asking", false, "other")]
    [InlineData("queued", false, "beside")]
    [InlineData("asking", false, "beside")]
    [InlineData("writing", false, "imported")]
    [InlineData("writing", false, "imported, beside")]
    public async Task RequestedFileRenamedAndInUse_IsStillFollowed(string when, bool isFolder, string what)
    {
        Mount("none");
        var (path, moved, busy) = (isFolder ? At("专辑") : At("A.mp3"), isFolder ? At("新名字") : At("B.mp3"), default(FileStream));
        var song = Write(isFolder ? At("专辑", "01.mp3") : path, "作品");
        if (what == "copy") File.SetLastWriteTimeUtc(Write(moved, "作品"), File.GetLastWriteTimeUtc(song));
        if (what.EndsWith("beside")) File.SetLastWriteTimeUtc(Write(At("A 副本.mp3"), "作品"), File.GetLastWriteTimeUtc(song));
        Write(At("说明.txt"), "这里还有别的");
        var task = await SubmitAsync(path, options: PickNumber(isImported: what.StartsWith("imported")));
        if (when == "queued") await RenameAsync();
        Website.RespondAsync = async (_, _) =>
        {
            if (when == "asking") await RenameAsync();
            else if (when == "writing") _beforeWriting = RenameAsync;
            return AudioWork("用户选的", "1");
        };
        await Runner.ExecuteTaskAsync(task, null);
        busy!.Dispose();
        var isFollowed = what is "" or "replaced" or "beside";
        Assert.Equal([$"{Path.GetFileName(isFollowed ? moved : path)} = 用户选的"], await OthersAsync());
        if (!isFollowed) return;
        var why = await CommitAsync(await LoadAsync(moved));
        if (what == "replaced") Assert.Contains("不一样了，没有入库", why);
        else Assert.Null(why);

        Task RenameAsync()
        {
            if (busy != null) return Task.CompletedTask;
            if (what is "copy" or "other") File.Delete(path);
            else MoveFolder(path, moved);
            if (what == "other") Write(moved, "不相干的一首");
            if (what == "replaced") ReplaceWithLookAlike(moved);
            busy = Hold(isFolder ? Path.Combine(moved, "01.mp3") : moved);
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// 整张专辑、或者只有里面最长的那一首在另一块盘上，换成了大小和时间都一样的另一首，正被占着。读不了内容，标识却证明是另一个，不能当成还是它：不入库，正要写进去的那一下换的也退回来。
    /// </summary>
    /// <param name="what">folder 是整张专辑在另一块盘上，folder, same time 是换上来的那一首创建时间也碰巧一样。song 是专辑在这一块上，只有那一首是链接，换成了真正的文件。</param>
    [Theory]
    [InlineData("folder, same time", 1, false)]
    [InlineData("song", 1, false)]
    [InlineData("song", 1, true)]
    [InlineData("folder", 1, false)]
    [InlineData("folder", 3, false)]
    [InlineData("folder", 1, true)]
    public async Task LinkedSongReplacedByOneThatIsInUse_IsNotImported(string what, int count, bool isWriting)
    {
        if (!OperatingSystem.IsLinux() || !CanProve) return;
        var (path, song, isLocal, busy) = (At("专辑"), At("专辑", "01.mp3"), false, default(FileStream));
        _storage.Alter = (place, found) => (what == "song" ? place == song && !isLocal : place != Folder) ? Elsewhere(found, what == "folder, same time" ? "60000000:0" : null) : found;
        Write(song, "作品");
        for (var i = 2; i <= count; i++) Write(At("专辑", $"0{i}.mp3"), "2"); // 加起来也没有最长的那一首长
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        await IdentifyAsync(path);
        if (isWriting) _beforeWriting = ReplaceAsync;
        else await ReplaceAsync();
        Assert.Contains("没有入库", await CommitAsync(await LoadAsync(path)));
        busy!.Dispose();
        Assert.Equal(0, await CountMediasAsync());

        Task ReplaceAsync()
        {
            ReplaceWithLookAlike(song);
            (isLocal, busy) = (true, Hold(song));
            return Task.CompletedTask;
        }
    }

    // 在另一块盘上
    private static FoundFile Elsewhere(FoundFile found, string? createdAt = null) => found.Identity?.Split(':', 4) is [var system, _, var index, var created] ? found with { Identity = $"{system}:811:{index}:{createdAt ?? created}" } : found;

    /// <summary>同上，库里的专辑没有通知就改了名，里面又换成了另一张，正被占着。收藏不能跟到另一张上。</summary>
    [Theory]
    [InlineData("song", 1)]
    [InlineData("folder", 1)]
    [InlineData("folder", 3)]
    public async Task LinkedAlbumRefilledWithSongsThatAreInUse_IsNotFollowed(string what, int count)
    {
        if (!OperatingSystem.IsLinux() || !CanProve) return;
        var isLocal = false;
        _storage.Alter = (place, found) => (what == "song" ? Path.GetFileName(place) == "01.mp3" && !isLocal : place != Folder) ? Elsewhere(found) : found;
        for (var i = 1; i <= count; i++) Write(At("A", $"0{i}.mp3"), i == 1 ? "第一张里最长的一首，比别的加起来还长" : "第一张");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        await IdentifyAsync(At("A"), isImported: true);
        var before = await ReadSourcesAsync(1);
        MoveFolder(At("A"), At("B"));
        await RefillWithLookAlikesAsync(At("B"));
        isLocal = true;
        var busy = Directory.GetFiles(At("B")).Select(Hold).ToArray();
        await Use<UnnoticedRenames>().RunAsync(s => s.FollowAsync(Folder, _ => false, default));
        foreach (var file in busy) file.Dispose();
        Assert.Equal(before, await ReadSourcesAsync(1));
    }

    /// <summary>候选的专辑里又放进来更长的一首，取过样本的那一首换成了另一首，正被占着。监视更新记着的内容时说不清还是不是原来那些，不能换成现在的，不然以后入库就看不出来了。</summary>
    [Theory]
    [InlineData("none")]
    [InlineData("network")]
    public async Task GrownAlbumWhoseSampledSongIsInUse_KeepsWhatWasRecorded(string storage)
    {
        if (!CanProve) return;
        _storage.IsOnNetwork = storage == "network";
        if (storage == "none") Mount(storage);
        var (album, song) = (At("专辑"), Write(At("专辑", "01.mp3"), "作品"));
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        await IdentifyAsync(album);
        var before = (await ReadRowAsync(album)).FileKey;
        ReplaceWithLookAlike(song);
        Write(At("专辑", "02.mp3"), "后来放进来的一首，长得多");
        using (Hold(song)) Assert.Equal(storage == "network", await Use<SourceService>().RunAsync(s => s.RefreshSeenAsync(album, default))); // 说不清的过一会儿再看
        Assert.Equal(before, (await ReadRowAsync(album)).FileKey);
        Assert.Contains("不一样了，没有入库", await CommitAsync(await LoadAsync(album)));
    }

    /// <summary>
    /// 网络盘上，用户给一张专辑填了编号。排队的时候里面换成了大小和时间都一样的另一首，或者专辑改了名、原来的名字给了另一张，轮到的时候正被占着。标识证明是另一个，编号不能用在它上面。改了名的结果跟过去。
    /// </summary>
    [Theory]
    [InlineData("replaced", false)]
    [InlineData("replaced", true)]
    [InlineData("renamed", false)]
    public async Task QueuedAlbumReplacedByOneThatIsInUse_DoesNotGetTheNumber(string what, bool isImported)
    {
        if (!CanProve) return;
        _storage.IsOnNetwork = true;
        if (what == "renamed") PretendTheyAreOld();
        var (album, song) = (At("专辑"), Write(At("专辑", "01.mp3"), "作品"));
        Write(At("说明.txt"), "这里还有别的");
        if (what == "renamed") await IdentifyAsync(album); // 登记过，还没有匹配上
        var task = await SubmitAsync(album, options: PickNumber(isImported: isImported));
        if (what == "replaced") ReplaceWithLookAlike(song);
        else
        {
            await RenameAndFollowAsync(album, At("新名字"));
            await Task.Delay(20);
            File.SetLastWriteTimeUtc(Write(song, "别的"), File.GetLastWriteTimeUtc(At("新名字", "01.mp3")));
        }
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "用户选的"));
        using (Hold(song)) await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal(0, await CountMediasAsync());
        Assert.Equal(what == "renamed" ? ["新名字 = 用户选的"] : Array.Empty<string>(), await RowsAsync());
        if (what == "replaced") Assert.Contains("换过内容", ReadMessage(task));
    }

    /// <summary>排队的时候换成了另一首，后台已经给它识别出了候选，也取了样本，和点的时候取的不一样。轮到的时候它正被占着，看记下的就知道不是用户点的那一首，它的候选不能换掉。</summary>
    [Theory]
    [InlineData("none", false)]
    [InlineData("none", true)]
    [InlineData("reused place", false)]
    [InlineData("network", true)]
    public async Task CandidateOfTheFileThatReplacedTheQueuedOne_StaysWhileItIsInUse(string storage, bool isFolder)
    {
        if (!CanProve) return;
        _storage.IsOnNetwork = storage == "network";
        if (storage != "network") Mount(storage);
        var path = isFolder ? At("专辑") : At("A.mp3");
        var song = Write(isFolder ? At("专辑", "01.mp3") : path, "作品");
        Write(At("说明.txt"), "这里还有别的");
        var task = await SubmitAsync(path, options: PickNumber());
        ReplaceWithLookAlike(song);
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("新放进来的", "2"));
        await IdentifyAsync(path, isScan: true);
        var before = await ReadRowAsync(path);
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("用户选的", "1"));
        using (Hold(song)) await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal([$"{Path.GetFileName(path)} = 新放进来的"], await RowsAsync());
        Assert.Equal(before, await ReadRowAsync(path));
    }

    /// <summary>
    /// 同上，问站点的时候换成了长度不一样的另一个，后台给它识别出了候选，存的时候存储又断开了，磁盘上看不了。后台记下的已经说明不是同一个，它的候选不能换掉。
    /// </summary>
    /// <param name="storage">network 是标识靠得住的网络盘，none 是没有标识的。</param>
    [Theory]
    [InlineData("network", false)]
    [InlineData("network", true)]
    [InlineData("none", false)]
    [InlineData("none", true)]
    public async Task CandidateOfTheFileThatReplacedTheAskedOne_SurvivesAnOutage(string storage, bool isFolder)
    {
        if (!CanProve) return;
        _storage.IsOnNetwork = storage == "network";
        if (storage != "network") Mount(storage);
        var (path, before) = (isFolder ? At("专辑") : At("A.mp3"), default(object));
        Write(isFolder ? At("专辑", "01.mp3") : path, "用户点的那一首，长得多");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = async (_, _) =>
        {
            if (before != null) return AudioWork("新放进来的", "2");
            before = "";
            MoveFolder(path, Folder + (isFolder ? "-别处" : "-别处.mp3"));
            Write(isFolder ? At("专辑", "序曲.mp3") : path, "换上来的");
            await IdentifyAsync(path, isScan: true);
            before = await ReadRowAsync(path);
            _storage.Hang(Folder);
            return AudioWork("用户选的", "1");
        };
        var task = await SubmitAsync(path, options: PickNumber());
        await Runner.ExecuteTaskAsync(task, null);
        _storage.Recover();
        Assert.Equal([$"{Path.GetFileName(path)} = 新放进来的"], await RowsAsync());
        Assert.Equal(before, await ReadRowAsync(path));
        Assert.False(IsSuccessful(task));
    }

    /// <summary>同上，后台看过换上来的那一首，取了样本，没有匹配上，所以没有候选可比。现在它正被占着，记下的样本不一样，用户选的编号还是不能存到它上面。</summary>
    /// <param name="when">queued 是排队的时候换的，asking 是问站点的时候。</param>
    [Theory]
    [InlineData("queued")]
    [InlineData("asking")]
    public async Task SongThatReplacedTheAskedOneWithoutAMatch_DoesNotGetTheNumber(string when)
    {
        Mount("none");
        var (song, busy) = (Write(At("A.mp3"), "作品"), default(FileStream));
        Write(At("说明.txt"), "这里还有别的");
        var task = await SubmitAsync(song, options: PickNumber());
        if (when == "queued") await ReplaceAsync();
        Website.RespondAsync = async (_, _) =>
        {
            if (when == "asking") await ReplaceAsync();
            return AudioWork("用户选的", "1");
        };
        await Runner.ExecuteTaskAsync(task, null);
        busy!.Dispose();
        Assert.Equal(["A.mp3 = "], await OthersAsync());
        Assert.False(IsSuccessful(task));

        async Task ReplaceAsync()
        {
            if (busy != null) return;
            ReplaceWithLookAlike(song);
            var respond = Website.RespondAsync;
            Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(null);
            await IdentifyAsync(song, isScan: true);
            Website.RespondAsync = respond;
            Assert.NotEmpty(SeenFile.ReadSample((await ReadRowAsync(song)).FileKey)!);
            busy = Hold(song);
        }
    }

    /// <summary>同上，用户没有填编号，识别的就是换上来的这一首。记着的样本要是后台看过它的时候取的，不能是点的时候那一首的：之后什么都没有再变，入库时却会说换过了。</summary>
    [Fact]
    public async Task SongThatReplacedTheAskedOne_IsRememberedWithItsOwnSample()
    {
        Mount("none");
        var song = Write(At("A.mp3"), "作品");
        Write(At("说明.txt"), "这里还有别的");
        var task = await SubmitAsync(song);
        ReplaceWithLookAlike(song);
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(null);
        await IdentifyAsync(song, isScan: true);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "换上来的"));
        using (Hold(song)) await Runner.ExecuteTaskAsync(task, null);
        Assert.True(IsSuccessful(task), ReadMessage(task));
        Assert.Equal(["A.mp3 = 换上来的"], await OthersAsync());
        Assert.Null(await CommitAsync(await LoadAsync(song)));
    }

    /// <summary>什么都没有换过，只是用户点的识别还在问站点的时候别的程序占着，后台又正好看到了它。用户选的站点和编号只有这一次知道，不能因为读不了内容就丢了：结果照样存，记着的还是点的时候取的样本。</summary>
    [Theory]
    [InlineData("none", false)]
    [InlineData("none", true)]
    [InlineData("reused name", true)]
    public async Task FileThatIsOnlyInUse_KeepsTheResultOfTheUser(string storage, bool isFolder)
    {
        Mount(storage);
        var (path, song) = (isFolder ? At("专辑") : At("A.mp3"), Write(isFolder ? At("专辑", "01.mp3") : At("A.mp3"), "作品"));
        if (isFolder) Write(At("专辑", "02.mp3"), "短的");
        Write(At("说明.txt"), "这里还有别的");
        var busy = default(FileStream);
        Website.RespondAsync = async (_, _) =>
        {
            var respond = Website.RespondAsync;
            busy = Hold(song);
            Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "自动猜的"));
            await IdentifyAsync(path, isScan: true);
            Website.RespondAsync = respond;
            return AudioWork("用户选的", "1");
        };
        var task = await SubmitAsync(path, options: PickNumber());
        await Runner.ExecuteTaskAsync(task, null);
        busy!.Dispose();
        Assert.True(IsSuccessful(task), ReadMessage(task));
        Assert.Equal([$"{Path.GetFileName(path)} = 用户选的"], await RowsAsync());
        ReplaceWithLookAlike(song);
        Assert.Contains("不一样了，没有入库", await CommitAsync(await LoadAsync(path)));
    }

    /// <summary>同上，这里原来登记着的是换掉之前的那一首，用户看着换上来的这一首点的识别。轮到的时候它正被占着，记录上的样本和它不一样，说的是点之前的事，不能当成点了之后又换过。</summary>
    [Fact]
    public async Task FileThatReplacedTheRegisteredOne_KeepsTheResultOfTheUserWhileItIsInUse()
    {
        Mount("none");
        var song = Write(At("A.mp3"), "作品");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "原来的"));
        await IdentifyAsync(song);
        Assert.Equal(["A.mp3 = 原来的"], await OthersAsync());
        ReplaceWithLookAlike(song);
        var task = await SubmitAsync(song, options: PickNumber());
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("用户选的", "1"));
        using (Hold(song)) await Runner.ExecuteTaskAsync(task, null);
        Assert.True(IsSuccessful(task), ReadMessage(task));
        Assert.Equal(["A.mp3 = 用户选的"], await OthersAsync());
        Assert.Null(await CommitAsync(await LoadAsync(song)));
    }

    /// <summary>同上，从点之前一直占到识别完，一直没有取到样本，期间又扫描过，没有匹配上。大小和时间都没有变，那里也没有候选可以丢，用户的结果照样存，不能说文件变过。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FileThatIsInUseAllTheTime_KeepsTheResultOfTheUser(bool isFolder)
    {
        Mount("none");
        var (path, song) = (isFolder ? At("专辑") : At("A.mp3"), Write(isFolder ? At("专辑", "01.mp3") : At("A.mp3"), "作品"));
        Write(At("说明.txt"), "这里还有别的");
        using (Hold(song))
        {
            var task = await SubmitAsync(path, options: PickNumber());
            Website.RespondAsync = async (_, _) =>
            {
                var respond = Website.RespondAsync;
                Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(null);
                await IdentifyAsync(path, isScan: true);
                Website.RespondAsync = respond;
                return AudioWork("用户选的", "1");
            };
            await Runner.ExecuteTaskAsync(task, null);
            Assert.True(IsSuccessful(task), ReadMessage(task));
        }
        Assert.Equal([$"{Path.GetFileName(path)} = 用户选的"], await OthersAsync());
        Assert.Null(await CommitAsync(await LoadAsync(path)));
    }

    /// <summary>同上，点的时候、轮到的时候都读不了、没有取到样本的，之后换成了另一首，后台给它识别出了候选，存的时候又正被占着：看不出是不是用户点的那一首，以后也比不出来，它的候选不能换掉。</summary>
    [Fact]
    public async Task ResultWithoutASample_DoesNotReplaceTheCandidateOfAFileThatIsInUse()
    {
        Mount("none");
        var song = Write(At("A.mp3"), "作品");
        var busy = Hold(song);
        Write(At("说明.txt"), "这里还有别的");
        var task = await SubmitAsync(song, options: PickNumber());
        Website.RespondAsync = async (_, _) =>
        {
            var respond = Website.RespondAsync;
            busy.Dispose();
            ReplaceWithLookAlike(song);
            Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("新放进来的", "2"));
            await IdentifyAsync(song, isScan: true);
            Website.RespondAsync = respond;
            busy = Hold(song);
            return AudioWork("用户选的", "1");
        };
        await Runner.ExecuteTaskAsync(task, null);
        busy.Dispose();
        Assert.Equal(["A.mp3 = 新放进来的"], await RowsAsync());
        Assert.False(IsSuccessful(task));
    }

    /// <summary>
    /// 用户点的时候还在往里拷，轮到的时候又写长了，拷的那个程序正占着。读不了内容，看不出是接着写完了还是换成了另一个，不能说它换过。结果先存着，入库之前请用户核对一次。
    /// 标识能证明还是它的（network）直接入库。库里记着的都要是现在的大小和时间，不是点的时候拷了一半的：重新挂载之后还要靠它们认。
    /// </summary>
    [Theory]
    [InlineData("network", false, true)]
    [InlineData("network", true, true)]
    [InlineData("none", false, true)]
    [InlineData("none", true, true)]
    [InlineData("reused name", false, true)]
    [InlineData("none", false, false)]
    public async Task FileThatIsStillBeingCopiedWhenItIsItsTurn_IsNotSaidToBeReplaced(string storage, bool isFolder, bool isInUse)
    {
        if (storage == "network" && !CanProve) return;
        _storage.IsOnNetwork = storage == "network";
        if (storage != "network") Mount(storage);
        var path = isFolder ? At("专辑") : At("A.mp3");
        var song = Write(isFolder ? At("专辑", "01.mp3") : path, "作品，前面的一半");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var task = await SubmitAsync(path, options: PickNumber());
        WriteMore(song, "，后面的一半");
        using (isInUse ? Hold(song) : null) await Runner.ExecuteTaskAsync(task, null);
        Assert.True(IsSuccessful(task), ReadMessage(task));
        var draft = await LoadAsync(path);
        if (isInUse && storage != "network")
        {
            Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
            draft.IsFileAccepted = true;
        }
        Assert.Null(await CommitAsync(draft));
        var media = await Use<MediaDbContext>().RunAsync(db => db.Medias.AsNoTracking().Include(m => m.Source).SingleAsync());
        Assert.Equal((new FileInfo(song).Length, FileStamp.Read(song)), (media.Size, SeenFile.ReadLargest(media.Source!.FileKey)?.File.Stamp));
    }

    /// <summary>
    /// 用户没有填编号，排队的时候专辑里面变了，轮到的时候新的那一首正被占着。识别的是现在的这些，记着的也要是它们，不能照点的时候的：之后什么都没有再变，入库时却会说识别之后有文件不见了，显示的大小也不对。
    /// </summary>
    /// <param name="what">refilled 是换成了更好的一版，copied 是点的时候只拷进来了封面，后来歌才都放进来。</param>
    [Theory]
    [InlineData("none", "refilled")]
    [InlineData("reused name", "refilled")]
    [InlineData("none", "copied")]
    [InlineData("reused name", "copied")]
    public async Task AlbumChangedWhileItWasQueued_IsRememberedAsItWasIdentified(string storage, string what)
    {
        Mount(storage);
        var album = At("专辑");
        Write(At("专辑", what == "refilled" ? "01.mp3" : "封面.jpg"), "旧的一版");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var task = await SubmitAsync(album);
        if (what == "refilled") File.Delete(At("专辑", "01.mp3"));
        else Write(At("专辑", "02.flac"), "另一首，也不短");
        var song = Write(At("专辑", "01.flac"), "新的一版，无损的，长得多");
        using (Hold(song)) await Runner.ExecuteTaskAsync(task, null);
        Assert.True(IsSuccessful(task), ReadMessage(task));
        Assert.Null(await CommitAsync(await LoadAsync(album)));
        Assert.Equal(Directory.GetFiles(album).Sum(file => new FileInfo(file).Length), await Use<MediaDbContext>().RunAsync(db => db.Medias.Select(m => m.Size).SingleAsync()));
    }

    /// <summary>同上，轮到的时候变短了。接着写只会变长，这是换成了另一个，读不了内容也知道，用户填的编号不能用在它上面。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShorterFileThatIsInUseWhenItIsItsTurn_IsNotTheQueuedOne(bool isFolder)
    {
        Mount("none");
        var path = isFolder ? At("专辑") : At("A.mp3");
        var song = Write(isFolder ? At("专辑", "01.mp3") : path, "作品，长的一首");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var task = await SubmitAsync(path, options: PickNumber());
        File.Delete(song);
        Write(song, "短的");
        using (Hold(song)) await Runner.ExecuteTaskAsync(task, null);
        Assert.Contains("换过内容", ReadMessage(task));
        Assert.Empty(await RowsAsync());
    }

    /// <summary>
    /// 写进去之后占了一会儿，存封面（要联网，常常要好几秒）、正要退回去的时候就让开了，什么都没有换过。专辑和单独的一首都照常入库，不能说换成了另一个，也不用用户再点一次。
    /// </summary>
    /// <param name="how">task 是用户点的识别，直接入库，没有谁再点一次。别的见 <see cref="OpenAsync(string, string)"/>。</param>
    /// <param name="when">storing 是存封面的时候让开的，returning 是退回去的那一下。</param>
    [Theory]
    [InlineData("task", false, "storing")]
    [InlineData("task", true, "storing")]
    [InlineData("list", true, "storing")]
    [InlineData("dialog", true, "storing")]
    [InlineData("batch", true, "storing")]
    [InlineData("list", true, "returning")]
    [InlineData("list", false, "returning")]
    [InlineData("form", false, "returning")]
    public async Task WorkThatIsOnlyInUseForAMoment_IsImported(string how, bool isFolder, string when)
    {
        Mount("none");
        var (path, busy) = (isFolder ? At("专辑") : At("A.mp3"), default(FileStream));
        var song = Write(isFolder ? At("专辑", "01.mp3") : path, "作品");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("A", "1") with { Poster = when == "storing" ? new WorkImage("", null, [1, 2, 3], null, 0, 0) : null });
        if (how == "task")
        {
            var respond = Website.RespondAsync;
            Website.RespondAsync = (query, ct) => { _beforeWriting = TakeAsync; return respond(query, ct); };
            await IdentifyAsync(path, isImported: true);
        }
        else
        {
            var draft = await OpenAsync(how, path);
            _beforeWriting = TakeAsync;
            Assert.Null(await CommitAsync(draft, how));
        }
        busy!.Dispose();
        Assert.Equal([$"{Path.GetFileName(path)} = A"], await RowsAsync());
        Assert.Equal(1, await CountMediasAsync());

        Task TakeAsync()
        {
            busy = Hold(song);
            _beforeWriting = () => { busy.Dispose(); return Task.CompletedTask; };
            return Task.CompletedTask;
        }
    }

    /// <summary>同上，自己再入一次的时候又占了一会儿。不一直试下去，说明读不了内容，不说换成了另一个，用户再点一次就好。</summary>
    [Fact]
    public async Task WorkThatIsInUseAgainAndAgain_IsImportedOnceItIsLeftAlone()
    {
        Mount("none");
        var (song, busy, times) = (Write(At("A.mp3"), "作品"), default(FileStream), 0);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", song);
        _beforeWriting = TakeAsync;
        Assert.Contains("内容读不到了", await CommitAsync(draft));
        Assert.Equal((4, null), (times, draft.ReplacedNotice)); // 写进去、退回来，各两次
        _beforeWriting = null;
        Assert.Null(await CommitAsync(draft));
        Assert.Equal(1, await CountMediasAsync());

        Task TakeAsync()
        {
            if (++times % 2 == 1) busy = Hold(song);
            else busy!.Dispose();
            _beforeWriting = TakeAsync;
            return Task.CompletedTask;
        }
    }

    /// <summary>正要写进去的那一下换成了大小不一样的另一首，又正被占着。这时请用户核对，他看着的是哪一个以后认不出来，所以等读得了再问。只问一次，他点头之后就入库。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplacementThatWasInUse_IsOnlyAskedAboutOnce(bool isScan)
    {
        Mount("none");
        var (song, busy) = (Write(At("A.mp3"), "作品"), default(FileStream));
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        await IdentifyAsync(song, isScan);
        var draft = await LoadAsync(song);
        _beforeWriting = () =>
        {
            ReplaceWithLookAlike(song);
            File.WriteAllText(song, "更好的一份，长得多");
            busy = Hold(song);
            return Task.CompletedTask;
        };
        Assert.Contains("内容读不到了", await CommitAsync(draft));
        Assert.Null(draft.ReplacedNotice);
        busy!.Dispose();
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        draft.IsFileAccepted = true;
        Assert.Null(await CommitAsync(draft));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>网络盘上的标识证明得了是哪一个。换上来的读不了内容（没有权限，别的电脑正占着），也照常请用户核对，他点头之后靠标识就认得出来。</summary>
    [Theory]
    [InlineData("list")]
    [InlineData("form")]
    public async Task ReplacementThatIsInUseOnANetworkDrive_CanBeCheckedWithoutReadingIt(string how)
    {
        if (!CanProve) return;
        _storage.IsOnNetwork = true;
        var song = Write(At("A.mp3"), "作品");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync(how, song);
        ReplaceWithLookAlike(song);
        File.WriteAllText(song, "换上来的另一首，长得多");
        using (Hold(song))
        {
            Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
            draft.IsFileAccepted = true;
            Assert.Null(await CommitAsync(draft));
        }
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>取样本的时候只写到了开头，现在开头却是空的，没有一段可以比。读得到，就不是“暂时读不到”：和那时不一样了，请用户核对。</summary>
    [Fact]
    public async Task ReadableFileWhoseSampleHasNothingInCommon_CanBeChecked()
    {
        Mount("none");
        var song = Write(At("A.mp3"), "");
        byte[] then = new byte[20000], now = new byte[20000];
        Array.Fill(then, (byte)1, 0, 5000);
        Array.Fill(now, (byte)2, 5000, 15000);
        File.WriteAllBytes(song, then);
        var modified = File.GetLastWriteTimeUtc(song);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", song);
        File.WriteAllBytes(song, now);
        File.SetLastWriteTimeUtc(song, modified);
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
    }

    /// <summary>别的程序占着，没能入库，说的要是真正的原因，不能说它换过、改过名：没能退回去的，用户点的识别自动入库的，都一样。</summary>
    [Theory]
    [InlineData("list")]
    [InlineData("task")]
    public async Task FileThatIsOnlyInUse_IsNotSaidToBeReplaced(string how)
    {
        Mount("none");
        var (song, busy, why) = (Write(At("A.mp3"), "作品"), default(FileStream), default(string));
        Website.RespondAsync = (_, _) =>
        {
            if (how == "task") _beforeWriting = () => { busy = Hold(song); return Task.CompletedTask; };
            return Task.FromResult(Answer("matched"));
        };
        if (how == "task")
        {
            var task = await SubmitAsync(song, isImported: true);
            await Runner.ExecuteTaskAsync(task, null);
            why = ReadMessage(task);
        }
        else
        {
            var draft = await OpenAsync(how, song);
            _beforeWriting = () =>
            {
                busy = Hold(song);
                _beforeWriting = () => throw DatabaseIsLocked();
                return Task.CompletedTask;
            };
            why = await CommitAsync(draft);
            Assert.Contains("请打开这部作品核对文件", why);
        }
        busy!.Dispose();
        Assert.Contains("读不了", why);
        Assert.DoesNotContain("换成了另一个", why);
        Assert.DoesNotContain("改过名或者换过", why);
    }

    /// <summary>程序启动：开始监视、核对名字，再把启动时的扫描和它排的都执行完。</summary>
    private async Task StartUpAndScanAsync()
    {
        await StartUpAsync();
        var tasks = Root.GetRequiredService<TaskMetadataStore>();
        BatchSourceIdentificationTask[] FindScans() => [.. tasks.GetActiveTaskIds().Select(id => tasks.Find(id)?.Task).OfType<BatchSourceIdentificationTask>()];
        await UntilAsync(() => FindScans().Length > 0);
        foreach (var scan in FindScans()) await Runner.ExecuteParentTaskAsync(scan.TaskId, null);
        await Task.Delay(Settled);
        await ExecuteQueuedAsync();
    }

    /// <summary>Windows 上看到的 Samba：编号和创建时间都跟着文件走，可是证明不了是同一个。</summary>
    private void MountWithoutProof()
    {
        var numbers = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
        _storage.Alter = (_, found) =>
        {
            if (found.Identity is not { } identity) return found;
            var number = numbers.GetOrAdd(identity.StartsWith("win:") ? identity.Split(':')[2] : identity, _ => numbers.Count + 5); // NTFS 上互换名字时，创建时间留在原来的名字上，编号才跟着文件走
            return found with { Identity = $"win:1:{number:x}:1dc0a7b2{number:x7}" };
        };
    }

    // 除了放在旁边的说明
    private async Task<string[]> OthersAsync() => [.. (await RowsAsync()).Where(row => !row.StartsWith("说明"))];
}
