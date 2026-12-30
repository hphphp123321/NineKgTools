using Microsoft.EntityFrameworkCore;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Source;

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

    // 除了放在旁边的说明
    private async Task<string[]> OthersAsync() => [.. (await RowsAsync()).Where(row => !row.StartsWith("说明"))];
}
