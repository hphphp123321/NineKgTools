using Microsoft.EntityFrameworkCore;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Source;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>
/// 已经写进库里了，才看出这个位置上换成了另一个。退得回去的退回待入库，库里原来的那一部跟过来的放回原来的位置。退不回去的说清楚，再点一次不能说成已经入了库。
/// </summary>
public sealed partial class OneRecordTests
{
    /// <summary>里面的每一首都换成另一首，名字、长度和时间都一样，内容不一样。</summary>
    /// <param name="rename">换成什么名字，默认不变。</param>
    /// <returns>原来的挪到了哪里。</returns>
    private static async Task<string> RefillWithLookAlikesAsync(string album, Func<string, string>? rename = null)
    {
        var away = album + "-原来的";
        Directory.CreateDirectory(away);
        foreach (var file in Directory.GetFiles(album)) File.Move(file, Path.Combine(away, Path.GetFileName(file)));
        await Task.Delay(20); // 创建时间没有那么细，再快的话标识说不清是不是同一个
        foreach (var file in Directory.GetFiles(away))
        {
            var name = Path.GetFileName(file);
            File.SetLastWriteTimeUtc(Write(Path.Combine(album, rename?.Invoke(name) ?? name), File.ReadAllText(file).Replace("第一张", "第二张")), File.GetLastWriteTimeUtc(file));
        }
        return away;
    }

    private static void PutBack(string album, string away)
    {
        foreach (var file in Directory.GetFiles(album)) File.Delete(file);
        foreach (var file in Directory.GetFiles(away)) File.Move(file, Path.Combine(album, Path.GetFileName(file)));
        Directory.Delete(away);
    }

    /// <summary>
    /// 入了库才看出换成了另一首，又没能退回去：数据库正好占着，或者别的窗口刚刚改过它。再点几次也不能说成已经入了库。数据库好了的退回待入库，别人改过的留着、改的内容都在。原来的那一首放回来了，就是入了库。
    /// </summary>
    /// <param name="why">returned 是数据库占着，没有再点之前原来的那一首就放回来了，renamed 是换了个名字放回来。corrected 还改正了标题，改正的没有存，不能说成存好了。</param>
    /// <param name="how">form 是手动添加的表单，每点一次都是一份新的草稿。</param>
    [Theory]
    [InlineData("list", "returned")]
    [InlineData("batch", "returned")]
    [InlineData("form", "returned")]
    [InlineData("list", "renamed")]
    [InlineData("form", "renamed")]
    [InlineData("form", "renamed, corrected")]
    [InlineData("list", "corrected")]
    [InlineData("batch", "corrected")]
    [InlineData("form", "corrected")]
    [InlineData("list", "locked")]
    [InlineData("batch", "locked")]
    [InlineData("form", "locked")]
    [InlineData("list", "edited")]
    [InlineData("batch", "edited")]
    [InlineData("form", "edited")]
    public async Task ImportThatCouldNotBeTakenBack_IsNotReportedAsDoneWhenItIsRepeated(string how, string why)
    {
        if (!CanProve) return;
        var (song, away) = (Write(At("A.mp3"), "作品"), "");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var form = how == "form" ? await Use<FilesService>().RunAsync(s => s.BeginManualAddAsync(song)) : null;
        var draft = form == null ? await OpenAsync(how, song) : null;
        _beforeWriting = () =>
        {
            away = ReplaceWithLookAlike(song);
            _beforeWriting = LoseAsync;
            return Task.CompletedTask;
        };
        Assert.Contains("已经入库了，可是", await SubmitAgainAsync());
        if (why is not ("locked" or "edited"))
        {
            File.Move(away, why.StartsWith("renamed") ? At("C.mp3") : song, overwrite: true);
            if (!why.EndsWith("corrected")) Assert.True(await Use<FilesService>().RunAsync(s => s.CommitAsync(draft ?? form!.CreateDraft("A", TopCategory.Audio))) > 0);
            else
            {
                if (draft != null) draft.Preview.Title = "改正了的标题";
                Assert.Contains("第一次提交的资料已经入库", draft != null ? await SubmitAgainAsync() : await CommitAsync(form!.CreateDraft("改正了的标题", TopCategory.Audio)));
            }
            Assert.Equal([why.StartsWith("renamed") ? "C.mp3 = A" : "A.mp3 = A"], await RowsAsync());
            Assert.Equal(1, await CountMediasAsync());
            return;
        }
        if (why == "locked") _beforeWriting = LoseAsync; // 第二次也没能退回去
        Assert.Contains("已经入库了，可是", await SubmitAgainAsync());
        Assert.Equal(1, await CountMediasAsync());
        if (why == "edited")
        {
            Assert.Contains("已经入库了，可是", await SubmitAgainAsync());
            Assert.Equal(["A.mp3 = 别人改的"], await RowsAsync());
            Assert.Equal(1, await CountMediasAsync());
            File.Move(away, song, overwrite: true);
            Assert.Null(await SubmitAgainAsync());
            Assert.Equal(["A.mp3 = 别人改的"], await RowsAsync());
            Assert.Equal(1, await CountMediasAsync());
            return;
        }
        Assert.Contains("没有入库", await SubmitAgainAsync());
        Assert.Equal(["A.mp3 = A"], await RowsAsync());
        Assert.Equal(0, await CountMediasAsync());
        if (form != null) await Task.Delay(1100); // 表单看过说明再提交一次，就是核对过了。双击的第二下不算
        else
        {
            Assert.Contains("没有入库", await SubmitAgainAsync());
            File.Move(away, song, overwrite: true);
        }
        Assert.Null(await SubmitAgainAsync());
        Assert.Equal(["A.mp3 = A"], await RowsAsync());
        Assert.Equal(1, await CountMediasAsync());

        Task<string?> SubmitAgainAsync() => CommitAsync(draft ?? form!.CreateDraft("A", TopCategory.Audio), how);

        // 正要退回去的时候数据库出错，或者别的窗口刚刚改过它
        async Task LoseAsync()
        {
            if (why != "edited") throw new InvalidOperationException("SQLite Error 5: 'database is locked'.");
            await Use<MediaDbContext>().RunAsync(db => db.Medias.ExecuteUpdateAsync(set => set.SetProperty(m => m.Title, "别人改的")));
        }
    }

    /// <summary>同上，换掉的是专辑里面的歌，文件夹还是那一个。原来的都放了回来，就是入了库，不用退回待入库再来一次，别的窗口改过的也留着。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AlbumThatCouldNotBeTakenBack_IsImportedOnceItsSongsAreBack(bool isEdited)
    {
        if (!CanProve) return;
        var (album, away) = (At("专辑"), "");
        foreach (var name in new[] { "01.mp3", "02.mp3", "03.mp3" }) Write(Path.Combine(album, name), $"{name}，第一张");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", album);
        _beforeWriting = async () =>
        {
            away = await RefillWithLookAlikesAsync(album);
            _beforeWriting = () => !isEdited ? throw new InvalidOperationException("SQLite Error 5: 'database is locked'.")
                : Use<MediaDbContext>().RunAsync(db => db.Medias.ExecuteUpdateAsync(set => set.SetProperty(m => m.Title, "别人改的")));
        };
        Assert.Contains("已经入库了，可是", await CommitAsync(draft));
        PutBack(album, away);
        Assert.Null(await CommitAsync(draft));
        Assert.Equal([isEdited ? "专辑 = 别人改的" : "专辑 = A"], await RowsAsync());
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>
    /// 正要入库的那一下换成了另一首，退回去之前它又改了名，监视已经把来源带到了它的名字上。退回来的候选说的还是原来那一首，不能记成它，以后也要核对过才能入库。
    /// </summary>
    /// <param name="how">task 是识别任务自动入库。</param>
    /// <param name="isLate">第一次没能退回去，再点一次之前才改的名。</param>
    [Theory]
    [InlineData("list", false)]
    [InlineData("batch", false)]
    [InlineData("task", false)]
    [InlineData("list", true)]
    [InlineData("batch", true)]
    public async Task ImportTakenBackAfterTheNewFileWasRenamed_StillHasToBeChecked(string how, bool isLate)
    {
        if (!CanProve) return;
        PretendTheyAreOld();
        var (song, other, away) = (Write(At("A.mp3"), "作品"), At("C.mp3"), "");
        Write(At("说明.txt"), "这里还有别的");
        if (how == "task") await ImportWhileAsync("task", song, ReplaceAsync);
        else
        {
            Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
            var draft = await OpenAsync("list", song);
            _beforeWriting = ReplaceAsync;
            if (isLate)
            {
                Assert.Contains("已经入库了，可是", await CommitAsync(draft, how));
                await RenameAndFollowAsync(song, other);
            }
            Assert.Contains("没有入库", await CommitAsync(draft, how));
        }
        Assert.Equal(["C.mp3 = A"], await RowsAsync());
        Assert.Equal(0, await CountMediasAsync());
        Assert.Contains("不一样了，没有入库", await CommitAsync(await LoadAsync(other), how));
        File.Move(away, other, overwrite: true);
        Assert.Null(await CommitAsync(await LoadAsync(other), how));

        Task ReplaceAsync()
        {
            away = ReplaceWithLookAlike(song);
            File.WriteAllText(song, "和这部作品没有关系的另一首，长得多");
            _beforeWriting = isLate ? () => throw new InvalidOperationException("SQLite Error 5: 'database is locked'.") : () => RenameAndFollowAsync(song, other);
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// 库里原来的那一部跟到新的位置上的那一下，这里换成了另一首，原来的位置上又登记了别的，或者用户刚好在别的窗口里给它选了播放器，放不回去。没有核对之前再点几次也不能说成入了库，库里的都不动。原来的那一首放回来了，就是跟过来了。
    /// </summary>
    [Theory]
    [InlineData("dialog", "taken")]
    [InlineData("batch", "taken")]
    [InlineData("dialog", "player")]
    [InlineData("batch", "player")]
    public async Task FormerWorkThatCannotGoBack_IsNotReportedAsMovedWhenItIsRepeated(string how, string why)
    {
        if (!CanProve) return;
        var (song, other, away, player) = (Write(At("A.mp3"), "作品"), At("B.mp3"), "", Write(At("播放器.exe"), "播放器"));
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("A", "1") with { Links = [new Uri("https://example.com/work/1")] });
        await IdentifyAsync(song, isImported: true);
        await FavoriteAllAsync();
        MoveFolder(song, other);
        var draft = await OpenAsync(how, other);
        _beforeWriting = () =>
        {
            away = ReplaceWithLookAlike(other);
            _beforeWriting = () => why == "player" ? ChooseAsync(1, player) : StageAsync(Write(song, "原来的名字上又放进来的"), "新填的");
            return Task.CompletedTask;
        };
        string[] rows = why == "player" ? ["B.mp3 = A"] : ["A.mp3 = 新填的", "B.mp3 = A"], links = [why == "player" ? "A #1 播放器.exe" : "A #1 B.mp3"];
        for (var tries = 0; tries < 3; tries++) Assert.Contains("没能放回去", await CommitAsync(draft, how));
        Assert.Equal(rows, await RowsAsync());
        Assert.Equal(links, await LinksAsync());
        Assert.Equal(1, await CountMediasAsync());
        File.Move(away, other, overwrite: true);
        Assert.Null(await CommitAsync(draft, how));
        Assert.Equal(rows, await RowsAsync());
        Assert.Equal(links, await LinksAsync());
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>
    /// 库里原来的那一张专辑跟到新的位置上的那一下，又换过了。原来的那一张又改了名的，记录和收藏接着跟过去，不用退回去。只换了里面的，文件夹还是那一个，也不能留在换上来的这一张上。
    /// </summary>
    /// <param name="what">renamed 是又改了名，原来的名字上放进来另一张。refilled 是文件夹没有动，里面换成了另一张，名字、长度和时间都一样。</param>
    [Theory]
    [InlineData("renamed", "dialog")]
    [InlineData("renamed", "batch")]
    [InlineData("refilled", "dialog")]
    [InlineData("refilled", "batch")]
    public async Task FormerAlbumThatIsReplacedWhileItFollows_KeepsItsWork(string what, string how)
    {
        if (!CanProve) return;
        foreach (var name in new[] { "01.mp3", "02.mp3", "03.mp3" }) Write(At("A", name), $"{name}，第一张");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("A", "1") with { Links = [new Uri("https://example.com/work/1")] });
        await IdentifyAsync(At("A"), isImported: true);
        await FavoriteAllAsync();
        await Use<MediaDbContext>().RunAsync(db => db.Medias.ExecuteUpdateAsync(set => set.SetProperty(m => m.Title, "我起的名字")));
        var (before, size, away) = ((await ReadSourcesAsync(1)).Single(), await ReadSizeAsync(), "");
        MoveFolder(At("A"), At("B"));
        Write(At("B", "cover.jpg"), "挪过去之后才放进来的封面，也算大小");
        var draft = await OpenAsync(how, At("B"));
        _beforeWriting = async () =>
        {
            if (what == "refilled") away = await RefillWithLookAlikesAsync(At("B"));
            else
            {
                MoveFolder(At("B"), At("C"));
                await Task.Delay(20);
                Write(At("B", "01.mp3"), "另一张，后来放进来的");
            }
        };
        var why = await CommitAsync(draft, how);
        Assert.Equal(1, await CountMediasAsync());
        if (what == "renamed")
        {
            Assert.Null(why);
            Assert.Equal(["C = 我起的名字"], await RowsAsync());
            Assert.Equal(["我起的名字 #1 "], await LinksAsync());
            Assert.NotEqual(size, await ReadSizeAsync());
            return;
        }
        Assert.Contains("没有入库", why);
        Assert.Equal(("A", null), (draft.Preview.Title, draft.MovedFrom));
        Assert.Equal(["A = 我起的名字", "B = A"], await RowsAsync());
        Assert.Equal((before, size), ((await ReadSourcesAsync(1)).Single(), await ReadSizeAsync()));
        PutBack(At("B"), away);
        Assert.Null(await CommitAsync(await LoadAsync(At("B")), how));
        Assert.Equal(["B = 我起的名字"], await RowsAsync());
        Assert.Equal(["我起的名字 #1 "], await LinksAsync());

        Task<long> ReadSizeAsync() => Use<MediaDbContext>().RunAsync(db => db.Medias.Select(m => m.Size).SingleAsync());
    }

    /// <summary>
    /// 库里原来的那一部跟到新的位置上的那一下，用户改回了原来的名字，新的位置上又放进来另一首。监视先一步把记录带了回去，新的位置上照样留成候选请用户核对，不能说成跟过来了。
    /// 换上来的那一首已经自己登记了的，不动它，也不能说成入了库。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FormerWorkThatTheWatcherTookBack_IsNotReportedAsMoved(bool isRegistered)
    {
        if (!CanProve || HasWindowsIdentities) return; // NTFS 上换上来的沿用原来的创建时间，和改标签的软件放回来的分不清，监视不会把记录带走
        PretendTheyAreOld();
        var (song, other) = (Write(At("A.mp3"), "作品"), At("B.mp3"));
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("A", "1") with { Links = [new Uri("https://example.com/work/1")] });
        await IdentifyAsync(song, isImported: true);
        await FavoriteAllAsync();
        var before = (await ReadSourcesAsync(1)).Single();
        MoveFolder(song, other);
        var draft = await OpenAsync("dialog", other);
        _beforeWriting = () =>
        {
            File.Move(ReplaceWithLookAlike(other), song);
            _beforeWriting = async () =>
            {
                await Use<SourceService>().RunAsync(s => s.MoveAsync(other, song, default));
                Assert.Equal(["A #1 A.mp3"], await LinksAsync());
                if (isRegistered) await StageAsync(other, "换上来的");
            };
            return Task.CompletedTask;
        };
        Assert.Contains("没有入库", await CommitAsync(draft));
        Assert.Null(_beforeWriting);
        Assert.NotNull(await CommitAsync(draft));
        Assert.Equal(before, (await ReadSourcesAsync(1)).Single());
        Assert.Equal(["A.mp3 = A", isRegistered ? "B.mp3 = 换上来的" : "B.mp3 = A"], await RowsAsync());
    }

    /// <summary>同上，换上来的那一首又改了名，监视把记录带到了它的名字上。库里的那一部照样放回原来的位置，候选留在换上来的那一首上，原来的名字上又登记了别的也不影响。</summary>
    [Fact]
    public async Task FormerWorkThatFollowedTheNewFile_GoesBack()
    {
        if (!CanProve) return;
        PretendTheyAreOld();
        var (song, other, third) = (Write(At("A.mp3"), "作品"), At("B.mp3"), At("C.mp3"));
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("A", "1") with { Links = [new Uri("https://example.com/work/1")] });
        await IdentifyAsync(song, isImported: true);
        await FavoriteAllAsync();
        var before = (await ReadSourcesAsync(1)).Single();
        MoveFolder(song, other);
        var draft = await OpenAsync("dialog", other);
        _beforeWriting = () =>
        {
            ReplaceWithLookAlike(other);
            _beforeWriting = async () =>
            {
                await RenameAndFollowAsync(other, third);
                Assert.Equal(["A #1 C.mp3"], await LinksAsync());
                await StageAsync(Write(other, "又放进来的"), "新填的");
            };
            return Task.CompletedTask;
        };
        Assert.Contains("没有入库", await CommitAsync(draft));
        Assert.Contains("没有入库", await CommitAsync(await LoadAsync(third)));
        Assert.Equal(before, (await ReadSourcesAsync(1)).Single());
        Assert.Equal(["A.mp3 = A", "B.mp3 = 新填的", "C.mp3 = A"], await RowsAsync());
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>候选的页面开着的时候，用户在别的窗口里给它选了播放器。入库的时候库里原来的那一部跟了过来，又放了回去，新的位置上重新登记的那一条还带着他刚选的。</summary>
    [Fact]
    public async Task PlayerChosenForTheNewPlace_IsKeptWhenTheFormerWorkGoesBack()
    {
        if (!CanProve) return;
        var (song, other, player) = (Write(At("A.mp3"), "作品"), At("B.mp3"), Write(Folder + "-播放器.exe", "播放器"));
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("A", "1") with { Links = [new Uri("https://example.com/work/1")] });
        await IdentifyAsync(song, isImported: true);
        MoveFolder(song, other);
        var draft = await OpenAsync("list", other);
        await ChooseAsync(draft.Source.Id, player);
        _beforeWriting = () => { ReplaceWithLookAlike(other); return Task.CompletedTask; };
        Assert.Contains("没有入库", await CommitAsync(draft));
        Assert.Equal((player, true), await Use<MediaDbContext>().RunAsync(async db => await db.MediaSources.AsNoTracking().SingleAsync(s => s.FullPath == other) is var row ? (row.EntryFilePath!, row.EntryFileKey != null) : default));
        Assert.Equal(["A #1 A.mp3"], await LinksAsync());
    }

    /// <summary>同 <see cref="FormerWorkWhoseNewPlaceIsTakenWhileItFollows_StaysWhereItWas"/>，用户点的、扫描发现的识别自动入库的时候。用户点的留成候选请他核对，后台自己发现的不留说旧文件的候选。</summary>
    /// <param name="had">新的位置上原来登记过：选过播放器的，来源和他选的都要留着。</param>
    [Theory]
    [InlineData(false, "")]
    [InlineData(true, "")]
    [InlineData(false, "player")]
    [InlineData(true, "player")]
    public async Task FormerWorkWhoseNewPlaceIsTakenDuringATask_StaysWhereItWas(bool isScan, string had)
    {
        if (!CanProve) return;
        var (song, other, player) = (Write(Path.Combine(Folder + "-原来的文件夹", "A.mp3"), "作品"), At("B.mp3"), Write(Folder + "-播放器.exe", "播放器"));
        Write(Path.Combine(Folder + "-原来的文件夹", "说明.txt"), "这里还有别的");
        var found = Answer("matched")! with { Links = [new Uri("https://example.com/work/1")] };
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(found);
        await IdentifyAsync(song, isImported: true);
        await FavoriteAllAsync();
        var before = (await ReadSourcesAsync(1)).Single();
        MoveFolder(song, other);
        if (had == "player")
        {
            Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(null);
            await Use<FilesService>().RunAsync(s => s.IdentifyForPreviewAsync(other, options: null));
            await ChooseAsync((await ReadRowAsync(other)).Id, player);
        }
        Website.RespondAsync = (_, _) =>
        {
            _beforeWriting = () =>
            {
                ReplaceWithLookAlike(other);
                Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(null); // 换上来的这一首没有匹配上
                return Task.CompletedTask;
            };
            return Task.FromResult<WorkMetadata?>(found);
        };
        var task = await SubmitAsync(other, isScan, isImported: true);
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Null(_beforeWriting);
        Assert.Equal(before, (await ReadSourcesAsync(1)).Single());
        Assert.Equal(isScan && had == "" ? "B.mp3 = " : "B.mp3 = A", (await RowsAsync()).Single(row => !row.Contains("..")));
        Assert.Equal(1, await CountMediasAsync());
        Assert.DoesNotContain("已入库", ReadMessage(task));
        Assert.DoesNotContain("跟随到新路径", ReadMessage(task));
        if (had == "player") Assert.Equal(player, (await Use<MediaDbContext>().RunAsync(db => db.MediaSources.AsNoTracking().SingleAsync(s => s.FullPath == other))).EntryFilePath);
    }
}
