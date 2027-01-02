using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Source;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>
/// 入库的时候看出这个位置上换过一次的，候选自己记着，见 <see cref="SeenFile.Distrust"/>。以后要整个都和识别时一样才不用再问，换一个窗口、刷新页面、存储断开过、改了名都一样。没有变过的不多问，改了名的照样跟得过去。
/// </summary>
public sealed partial class OneRecordTests
{
    /// <summary>
    /// 入库的时候看出换过、拦了下来的，不能只有那一个窗口知道。之后只有最长的那一首放了回来，别的又换成了第三张的，这样一张谁也没有核对过：别的窗口里早就打开着的、刷新之后重新打开的都要核对，同一批里别的照常入库。
    /// 整张都放了回来的不用再问，重新核对过的也可以入库。
    /// </summary>
    /// <param name="refused">
    /// 怎么拦下来的。clicked 是点了一次入库，accepted 是用户核对了换上来的那一张、写之前又换过，written 是正要写的那一下才换的，写进去又退了回来。
    /// file 是那里换成了一个文件，unread 是看出换过、接着又列不出里面有什么，都不能请他核对现在的这一个。
    /// </param>
    /// <param name="by">
    /// 之后用哪一份入库。before 是别的窗口在这之前就打开了的，chosen 是拦下来之后在那个窗口里又改选了作品，after 是拦下来之后打开的，renamed 是又改了名，same 是同一个窗口。
    /// scanned 是拦下来的那一份在对话框里刚识别出来，之后用的是后台这期间登记的候选。
    /// </param>
    [Theory]
    [InlineData("accepted", "before")]
    [InlineData("accepted", "after")]
    [InlineData("accepted", "same")]
    [InlineData("clicked", "before")]
    [InlineData("clicked", "after")]
    [InlineData("clicked", "same")]
    [InlineData("clicked", "scanned")]
    [InlineData("accepted", "scanned")]
    [InlineData("accepted", "chosen")]
    [InlineData("accepted", "renamed")]
    [InlineData("written", "after")]
    [InlineData("written", "same")]
    [InlineData("written", "renamed")]
    [InlineData("file", "before")]
    [InlineData("file", "after")]
    [InlineData("file", "same")]
    [InlineData("unread", "before")]
    [InlineData("unread", "after")]
    [InlineData("unread", "same")]
    public async Task AlbumSeenToBeReplacedOnce_HasToBeWholeAgainInEveryWindow(string refused, string by)
    {
        if (!CanProve) return;
        var (album, away) = (At("专辑"), "");
        WriteAlbum(album);
        Website.RespondAsync = (query, _) => Task.FromResult<WorkMetadata?>(AudioWork("A", query.ExternalId ?? "1"));
        var draft = await OpenAsync(by == "scanned" ? "dialog" : "list", album);
        if (by == "scanned") await IdentifyAsync(album, isScan: true);
        var other = await LoadAsync(album);
        await StageAsync(Write(At("后面.mp3"), "同一批里的另一首"), "另一首");
        if (refused == "written") _beforeWriting = async () => away = await RefillWithLookAlikesAsync(album);
        else away = await RefillWithLookAlikesAsync(album);
        if (refused == "file")
        {
            Directory.Move(album, album + "-换上来的");
            Write(album, "不是文件夹");
        }
        if (refused == "unread") _storage.AlterListing = ListNothing;
        Assert.Contains(refused switch { "file" => "现在是文件，没有入库", "unread" => "暂时读不到", _ => "没有入库。请核对" }, await CommitAsync(draft));
        _storage.AlterListing = null;
        if (refused == "file")
        {
            File.Delete(album);
            Directory.Move(album + "-换上来的", album);
        }
        File.Move(Path.Combine(away, Longest), Path.Combine(album, Longest), overwrite: true);
        if (refused == "accepted")
        {
            draft.IsFileAccepted = true;
            Assert.Contains("你核对之后", await CommitAsync(draft));
            draft.IsFileAccepted = false;
        }
        ReplaceAccepted(album);
        if (by == "renamed") await RenameAndFollowAsync(album, album = At("改了名字的专辑"));
        if (by == "chosen")
        {
            var review = new DraftReview(other, Use<FilesService>(), Use<MediaService>(), Use<SourceService>());
            await review.ChooseAsync(new WorkCandidate("Test", "2", "A", null, 90));
            Assert.NotSame(other, review.Draft);
            other = review.Draft;
        }
        else if (by != "before") other = by == "same" ? draft : await LoadAsync(album);

        var items = (await Root.GetRequiredService<PendingBatchService>().ApproveAsync([other, await LoadAsync(At("后面.mp3"))])).Items;
        Assert.Equal([false, true], items.Select(item => item.Success));
        Assert.Contains("没有入库。请核对还是不是这部作品", items[0].Message);
        Assert.Equal(1, await CountMediasAsync());
        Assert.Contains($"{Path.GetFileName(album)} = A", await RowsAsync());
        if (by is "before" or "chosen") other.IsFileAccepted = true; // 核对过现在这一张的
        else foreach (var name in Others) File.Move(Path.Combine(away, name), Path.Combine(album, name), overwrite: true);
        Assert.Null(await CommitAsync(by is "before" or "chosen" ? other : await LoadAsync(album)));
        Assert.Equal(2, await CountMediasAsync());
        Assert.False(SeenFile.HasToBeWhole(await Use<MediaDbContext>().RunAsync(db => db.MediaSources.Where(s => s.FullPath == album).Select(s => s.FileKey).SingleAsync()))); // 核对清楚了，不用再记着
    }

    /// <summary>拦下来之后整张都放了回来，再点入库，正要写的那一下最长的那一首之外的又换过了。写进去之后也要逐首比，不能看一眼最长的那一首还在就算数。改了名字、一首都没有少的不用再问。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AlbumPutBackWhole_IsComparedSongBySongAfterItIsWritten(bool isReplaced)
    {
        if (!CanProve) return;
        var album = At("专辑");
        WriteAlbum(album);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", album);
        var away = await RefillWithLookAlikesAsync(album);
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        PutBack(album, away);
        foreach (var name in Others.Append(Longest)) File.Move(Path.Combine(album, name), Path.Combine(album, "改过的 " + name));
        if (isReplaced) _beforeWriting = () => { ReplaceAccepted(album, [.. Others.Select(name => "改过的 " + name)]); return Task.CompletedTask; };
        var result = await CommitAsync(await LoadAsync(album));
        if (isReplaced) Assert.Contains("没有入库。请核对还是不是这部作品", result);
        else Assert.Null(result);
        Assert.Equal(isReplaced ? 0 : 1, await CountMediasAsync());
    }

    /// <summary>同上，有十几首的专辑。十首以外的没有一个个记下来，换掉的是其中最短的一首，长度和时间都一样，也看得出来。</summary>
    [Theory]
    [InlineData(11, false)]
    [InlineData(13, true)]
    public async Task ShortSongReplacedAfterTheAlbumWasPutBack_HasToBeChecked(int count, bool isWriting)
    {
        if (!CanProve) return;
        var album = At("专辑");
        for (var i = 1; i <= count; i++) Write(Path.Combine(album, $"{i:00}.mp3"), $"第一张，{i:00}，{new string('长', 40 - i)}");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", album);
        var (away, shortest) = (await RefillWithLookAlikesAsync(album), Path.Combine(album, $"{count:00}.mp3"));
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        PutBack(album, away);
        if (isWriting) _beforeWriting = () => { away = ReplaceWithLookAlike(shortest); return Task.CompletedTask; };
        else away = ReplaceWithLookAlike(shortest);
        Assert.Contains("没有入库。请核对还是不是这部作品", await CommitAsync(await LoadAsync(album), "batch"));
        Assert.Equal(0, await CountMediasAsync());
        File.Move(away, shortest, overwrite: true);
        Assert.Null(await CommitAsync(await LoadAsync(album), "batch"));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>
    /// 最后核对过、正要写的那一下，别的窗口里看出换过、拦了下来，接着只有最长的那一首放了回来。这一边是照那之前看到的核对的，不能接着写，写进去了的也要退回来。还没有登记过的、那边写不进库里的只在内存里记着，也一样。
    /// 整张都放了回来的，再点一次就入库。
    /// </summary>
    /// <param name="how">两个窗口都是这样打开的，见 <see cref="OpenAsync(string, string)"/>。</param>
    /// <param name="isLocked">那边拦下来的时候别的程序正占着库，没能记到候选上。</param>
    /// <param name="isCommitting">写事务里已经核对过、正要提交的时候。</param>
    /// <param name="storage">见 <see cref="RenameFixture.Mount"/>。没有标识的每次都要比样本，不会看一眼就算。</param>
    [Theory]
    [InlineData("list", false, false)]
    [InlineData("list", true, false)]
    [InlineData("list", true, true)]
    [InlineData("form", false, false)]
    [InlineData("form", true, true)]
    [InlineData("dialog", false, false)]
    [InlineData("dialog", true, true)]
    [InlineData("list", true, true, "none")]
    [InlineData("form", true, true, "none")]
    public async Task AlbumSeenToBeReplacedElsewhereRightBeforeWriting_IsNotImported(string how, bool isLocked, bool isCommitting, string storage = "")
    {
        if (storage == "none") Mount(storage);
        else if (!CanProve) return;
        var (album, away) = (At("专辑"), "");
        WriteAlbum(album);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync(how, album);
        var other = how == "list" ? await LoadAsync(album) : await OpenAsync(how, album);
        if (isCommitting) _beforeCommitting = () => Task.Run(RefuseElsewhereAsync).GetAwaiter().GetResult();
        else _beforeWriting = RefuseElsewhereAsync;
        Assert.Contains("没有入库", await CommitAsync(draft));
        Assert.NotEqual("", away);
        Assert.Contains("请核对还是不是这部作品", await CommitAsync(draft));
        Assert.Equal(0, await CountMediasAsync());
        Assert.Equal(how == "list" || isCommitting ? ["专辑 = A"] : [], await RowsAsync());
        foreach (var name in Others) File.Move(Path.Combine(away, name), Path.Combine(album, name), overwrite: true);
        Assert.Null(await CommitAsync(draft));
        Assert.Equal(1, await CountMediasAsync());

        async Task RefuseElsewhereAsync()
        {
            away = await RefillWithLookAlikesAsync(album);
            if (isLocked) _beforeWriting = () => throw DatabaseIsLocked();
            Assert.Contains("不一样了，没有入库", await CommitAsync(other));
            _beforeWriting = null;
            File.Move(Path.Combine(away, Longest), Path.Combine(album, Longest), overwrite: true);
            ReplaceOthers(album);
        }
    }

    /// <summary>同上，要入库的是库里原来的那一张挪了过来，带着收藏。混着别的歌的不能跟过来，记录放回原来的位置，候选还在。整张都放了回来的照样跟过来。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FollowedAlbumSeenToBeReplacedElsewhere_OnlyFollowsWhenItIsWhole(bool isWhole)
    {
        if (!CanProve) return;
        var (former, album) = (At("原来"), At("专辑"));
        WriteAlbum(former);
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(Linked("A"));
        await IdentifyAsync(former, isImported: true);
        MoveFolder(former, album);
        var draft = await OpenAsync("list", album);
        var other = await LoadAsync(album);
        _beforeCommitting = () => Task.Run(async () =>
        {
            var away = await RefillWithLookAlikesAsync(album);
            _beforeWriting = () => throw DatabaseIsLocked();
            Assert.Contains("不一样了，没有入库", await CommitAsync(other));
            _beforeWriting = null;
            if (isWhole) PutBack(album, away);
            else
            {
                File.Move(Path.Combine(away, Longest), Path.Combine(album, Longest), overwrite: true);
                ReplaceAccepted(album);
            }
        }).GetAwaiter().GetResult();
        var result = await CommitAsync(draft);
        if (isWhole) Assert.Null(result);
        else Assert.Contains("没有入库", result);
        Assert.Equal(isWhole ? ["专辑 = A"] : ["专辑 = A", "原来 = A"], await RowsAsync());
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>别的几首换成第三张的，长短、时间都一样。存储不提供标识的，那样本来就分不清，换成长短不一样的。</summary>
    private void ReplaceOthers(string album)
    {
        if (CanProve && _storage.Alter == null) ReplaceAccepted(album);
        else foreach (var name in Others) Write(Path.Combine(album, name), "没有标识的，长短不一样才看得出来");
    }

    /// <summary>
    /// 刚刚写进库里存储就断开了，看了几次都读不到。再接上的时候那里换成了另一张，别的窗口里拦了下来，接着只有最长的那一首放了回来。这一边再去看还是不是它，也要整个都比，不能当作没有换过留在库里。
    /// 整张都放了回来的就是入了库。
    /// </summary>
    /// <param name="renamedAt">不为 0 时，看到第几次的时候那边拦下来，文件夹接着又改了名：前五次是刚写完的时候，之后是在找它现在在哪里。</param>
    /// <param name="isWatched">监视收到了改名的通知，这一边再去看的时候，记录已经在新的名字上了。</param>
    [Theory]
    [InlineData("list", false)]
    [InlineData("dialog", false)]
    [InlineData("form", false)]
    [InlineData("form", true)]
    [InlineData("list", false, 3)]
    [InlineData("form", false, 3)]
    [InlineData("form", true, 3)]
    [InlineData("list", false, 6)]
    [InlineData("form", false, 6)]
    [InlineData("list", false, 3, true)]
    [InlineData("form", false, 3, true)]
    [InlineData("form", true, 3, true)]
    [InlineData("list", false, 3, true, "none")]
    [InlineData("list", true, 3, true, "none")]
    public async Task AlbumRefusedElsewhereOnceItsStorageIsBack_IsOnlyKeptWhenItIsWhole(string how, bool isWhole, int renamedAt = 0, bool isWatched = false, string storage = "")
    {
        if (storage != "") Mount(storage); // 没有标识的，改了名就只能照原来的名字找
        else if (!CanProve) return;
        var (album, away, looks) = (At("专辑"), "", 0);
        WriteAlbum(album);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var other = await OpenAsync("dialog", album);
        var draft = await OpenAsync(how, album);
        _beforeCommitting = () => _storage.Failing = path =>
        {
            if (path != album || ++looks < (renamedAt > 0 ? renamedAt : 6)) return path == album ? new IOException("网络名不再可用。") : null;
            _storage.Failing = null;
            Task.Run(RefuseElsewhereAsync).GetAwaiter().GetResult();
            return null;
        };
        var result = await CommitAsync(draft);
        Assert.NotEqual("", away);
        Assert.Equal(isWhole ? 1 : 0, await CountMediasAsync());
        if (isWhole)
        {
            Assert.Null(result);
            return;
        }
        Assert.Contains("没有入库", result);
        if (renamedAt > 0) return;
        Assert.Equal(["专辑 = A"], await RowsAsync());
        foreach (var name in Others) File.Move(Path.Combine(away, name), Path.Combine(album, name), overwrite: true);
        Assert.Null(await CommitAsync(draft));
        Assert.Equal(1, await CountMediasAsync());

        async Task RefuseElsewhereAsync()
        {
            away = await RefillWithLookAlikesAsync(album);
            Assert.Contains("不一样了，没有入库", await CommitAsync(other));
            if (isWhole) PutBack(album, away);
            else
            {
                File.Move(Path.Combine(away, Longest), Path.Combine(album, Longest), overwrite: true);
                ReplaceOthers(album);
            }
            if (isWatched) await RenameAndFollowAsync(album, At("改了名字的专辑"));
            else if (renamedAt > 0) MoveFolder(album, At("改了名字的专辑"));
        }
    }

    /// <summary>
    /// 用户点的识别，读好文件、正在问站点的时候，别的窗口里那份以前的候选入库被拦了下来：这个位置上换过。接着整张都放了回来，这一次的结果照样存下，换过一次的事也还记着。
    /// </summary>
    [Fact]
    public async Task AlbumReplacedWhileItIsIdentifiedAgain_StillHasToBeWhole()
    {
        if (!CanProve) return;
        var album = At("专辑");
        WriteAlbum(album);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", album);
        Website.RespondAsync = async (_, _) =>
        {
            var away = await RefillWithLookAlikesAsync(album);
            Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
            PutBack(album, away);
            return Answer("matched", "又识别了一次");
        };
        await IdentifyAsync(album);
        Assert.Equal(["专辑 = 又识别了一次"], await RowsAsync());
        ReplaceAccepted(album);
        Assert.Contains("没有入库。请核对还是不是这部作品", await CommitAsync(await LoadAsync(album)));
        Assert.Equal(0, await CountMediasAsync());
    }

    /// <summary>
    /// 第一次入库的，正要写的那一下文件夹里换成了另一张，文件夹又改了名。跟到新的名字上之后也要看里面还是不是那一张，不能因为文件夹还是那一个就留在库里。没有换过、只改了名的照样跟过去。
    /// </summary>
    [Theory]
    [InlineData(true, "list")]
    [InlineData(true, "form")]
    [InlineData(false, "list")]
    [InlineData(false, "form")]
    public async Task AlbumRefilledAndRenamedWhileItIsWritten_IsNotImported(bool isReplaced, string how)
    {
        if (!CanProve) return;
        var (album, renamed) = (At("专辑"), At("改了名字的专辑"));
        WriteAlbum(album);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync(how, album);
        _beforeWriting = async () =>
        {
            if (isReplaced) await RefillWithLookAlikesAsync(album);
            MoveFolder(album, renamed);
        };
        var result = await CommitAsync(draft);
        Assert.Equal(isReplaced ? 0 : 1, await CountMediasAsync());
        if (isReplaced) Assert.Contains("没有入库", result);
        else
        {
            Assert.Null(result);
            Assert.Equal(["改了名字的专辑 = A"], await RowsAsync());
        }
    }

    /// <summary>同上，后台识别的一首，没有取过内容的样本。标识说不清的存储上，拦下来之后又换成了大小、时间和识别时一样的第三首，说明不了是原来的放了回来：别的窗口里打开着的、刷新之后也要核对。</summary>
    [Theory]
    [InlineData("before")]
    [InlineData("after")]
    [InlineData("same")]
    public async Task SongSeenToBeReplacedOnce_HasToBeCheckedInEveryWindow(string by)
    {
        Mount("reused place");
        var song = Write(At("A.mp3"), "作品");
        Write(At("说明.txt"), "这里还有别的");
        var modified = File.GetLastWriteTimeUtc(song);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        await IdentifyAsync(song, isScan: true);
        var (draft, other) = (await LoadAsync(song), await LoadAsync(song));
        Assert.Null(SeenFile.ReadSample(draft.Source.FileKey));
        Write(song, "换上来的另一首，长得多");
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        File.SetLastWriteTimeUtc(Write(song, "别的"), modified);
        if (by != "before") other = by == "same" ? draft : await LoadAsync(song);
        Assert.Contains("没有入库", await CommitAsync(other, "batch"));
        Assert.Equal(0, await CountMediasAsync());
        other.IsFileAccepted = true;
        Assert.Null(await CommitAsync(other));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>拦下来过一次，整张放了回来，再入库的时候存储断开、退了回来。换过一次的事不能就此忘了：之后又只剩最长的那一首、别的换成了第三张的，还要请他核对。</summary>
    [Theory]
    [InlineData("after")]
    [InlineData("same")]
    public async Task DoubtedAlbumTakenBackBecauseItsStorageWasLost_StillHasToBeWhole(string by)
    {
        if (!CanProve) return;
        var (album, draft) = await RefuseOnceAsync();
        if (by == "after") draft = await LoadAsync(album);
        _beforeCommitting = () => _storage.Hang(album);
        Assert.Contains("内容读不到了", await CommitAsync(draft));
        _storage.Recover();
        ReplaceAccepted(album);
        Assert.Contains("没有入库。请核对", await CommitAsync(by == "after" ? await LoadAsync(album) : draft, "batch"));
        Assert.Equal(0, await CountMediasAsync());
    }

    /// <summary>同上，都在一次点击里：正要写的那一下别的几首换过，存储又断了一小会儿。退回来之后自己又试了一次，这一次也不能只看最长的那一首。</summary>
    [Fact]
    public async Task DoubtedAlbumTriedAgainOnItsOwn_StillHasToBeWhole()
    {
        if (!CanProve) return;
        var (album, _) = await RefuseOnceAsync();
        _beforeWriting = () =>
        {
            ReplaceAccepted(album);
            _storage.Failing = at => at == album ? new IOException("网络名不再可用。") : null;
            _beforeWriting = () => { _storage.Failing = null; return Task.CompletedTask; }; // 核实的几次都读不到，正要撤回的时候接上了
            return Task.CompletedTask;
        };
        Assert.Contains("没有入库。请核对", await CommitAsync(await LoadAsync(album), "batch"));
        Assert.Equal(0, await CountMediasAsync());
    }

    /// <summary>同上，正要写的那一下别的几首换过，文件夹又改了名，存储没有断开。跟到新的名字上之前也要整个都比。</summary>
    [Fact]
    public async Task DoubtedAlbumPartlyReplacedAndRenamedWhileItIsWritten_IsNotImported()
    {
        if (!CanProve) return;
        var (album, _) = await RefuseOnceAsync();
        _beforeWriting = () =>
        {
            ReplaceAccepted(album);
            MoveFolder(album, At("改了名字的专辑"));
            return Task.CompletedTask;
        };
        Assert.Contains("没有入库", await CommitAsync(await LoadAsync(album), "batch"));
        Assert.Equal(0, await CountMediasAsync());
    }

    /// <summary>
    /// 第一次入库，正要写的那一下换成了另一张，存储又断了一小会儿：几次都读不到，退了回来，这时又接上了，看得出换成了另一张。这也是看出换过一次：之后只有最长的那一首放了回来，还要核对。
    /// </summary>
    [Theory]
    [InlineData("after")]
    [InlineData("same")]
    public async Task AlbumSeenToBeReplacedOnlyAfterItWasTakenBack_HasToBeWholeToo(string by)
    {
        if (!CanProve) return;
        var (album, away) = (At("专辑"), "");
        WriteAlbum(album);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", album);
        _beforeWriting = async () =>
        {
            away = await RefillWithLookAlikesAsync(album);
            _storage.Failing = at => at == album ? new IOException("网络名不再可用。") : null;
            _beforeWriting = () => { _storage.Failing = null; return Task.CompletedTask; };
        };
        Assert.Contains("换成了另一个，没有入库", await CommitAsync(draft));
        File.Move(Path.Combine(away, Longest), Path.Combine(album, Longest), overwrite: true);
        ReplaceAccepted(album);
        Assert.Contains("没有入库。请核对", await CommitAsync(by == "same" ? draft : await LoadAsync(album), "batch"));
        Assert.Equal(0, await CountMediasAsync());
    }

    /// <summary>单独的一首，拦下来过一次，原来的又放了回来。之后在原处改写成了别的：写之前改的要核对，正要写的那一下才改的、改了名的也一样。</summary>
    [Theory]
    [InlineData("before")]
    [InlineData("writing")]
    [InlineData("writing, renamed")]
    public async Task DoubtedSongRewrittenInPlace_HasToBeCheckedWheneverItHappens(string when)
    {
        if (!CanProve) return;
        var song = Write(At("A.mp3"), "作品");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", song);
        var away = ReplaceWithLookAlike(song);
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        File.Move(away, song, overwrite: true);
        if (when == "before") Rewrite();
        else _beforeWriting = () =>
        {
            Rewrite();
            if (when == "writing, renamed") File.Move(song, At("B.mp3"));
            return Task.CompletedTask;
        };
        Assert.Contains("没有入库", await CommitAsync(await LoadAsync(song), "batch"));
        Assert.Equal(0, await CountMediasAsync());

        void Rewrite() => File.WriteAllText(song, "在原处改写成了别的，和这部作品没有关系");
    }

    /// <summary>
    /// 库里原来的那一部挪到了这里，带着收藏。新的位置上拦下来过一次，整张又放了回来，记录正要跟过来的时候存储断开，放回了原来的位置。接上之后只剩最长的那一首，别的是第三张的：收藏不能不问就跟过去。
    /// </summary>
    /// <param name="isLost">没有断开过的也一样。</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FormerWork_DoesNotFollowToADoubtedAlbumThatIsNotWhole(bool isLost)
    {
        if (!CanProve) return;
        var (home, moved) = (At("A"), At("B"));
        WriteAlbum(home);
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(Linked("A"));
        await IdentifyAsync(home, isImported: true);
        await FavoriteAllAsync();
        MoveFolder(home, moved);
        var draft = await OpenAsync("list", moved);
        var away = await RefillWithLookAlikesAsync(moved);
        Assert.Contains("没有入库", await CommitAsync(draft));
        PutBack(moved, away);
        if (isLost)
        {
            _beforeCommitting = () => _storage.Hang(moved);
            Assert.Contains("没有入库", await CommitAsync(await LoadAsync(moved)));
            _storage.Recover();
            Assert.Equal(["A = A", "B = A"], await WorksAsync());
        }
        ReplaceAccepted(moved);
        Assert.Contains("没有入库", await CommitAsync(await LoadAsync(moved), "batch"));
        Assert.Equal(["A = A", "B = A"], await WorksAsync());
        foreach (var name in Others) File.Move(AcceptedAt(name), Path.Combine(moved, name), overwrite: true);
        Assert.Null(await CommitAsync(await LoadAsync(moved), "batch"));
        Assert.Equal(["B = A"], await WorksAsync());
        Assert.Equal([(1, 1)], await FavoritesAsync());
    }

    /// <summary>手动添加的表单，拦下来的时候不能请他核对现在的这一个：那里换成了一个文件，或者又列不出里面有什么。每提交一次都是新的一份草稿，换过一次的事不能丢。</summary>
    [Theory]
    [InlineData("file")]
    [InlineData("unread")]
    public async Task FormRefusedWithoutAQuestion_StillHasToBeWhole(string refused)
    {
        if (!CanProve) return;
        var album = At("专辑");
        WriteAlbum(album);
        Write(At("说明.txt"), "这里还有别的");
        var form = await Use<FilesService>().RunAsync(s => s.BeginManualAddAsync(album));
        var away = await RefillWithLookAlikesAsync(album);
        if (refused == "file")
        {
            Directory.Move(album, album + "-换上来的");
            Write(album, "不是文件夹");
        }
        else _storage.AlterListing = ListNothing;
        Assert.Contains(refused == "file" ? "现在是文件，没有入库" : "暂时读不到", await CommitAsync(form.CreateDraft("我填的", TopCategory.Audio)));
        _storage.AlterListing = null;
        if (refused == "file")
        {
            File.Delete(album);
            Directory.Move(album + "-换上来的", album);
        }
        File.Move(Path.Combine(away, Longest), Path.Combine(album, Longest), overwrite: true);
        ReplaceAccepted(album);
        Assert.Contains("现在的和填写时不完全一样，没有入库", await CommitAsync(form.CreateDraft("我填的", TopCategory.Audio)));
        Assert.Equal(0, await CountMediasAsync());
    }

    /// <summary>还没有登记过的专辑，在两个窗口里都打开了，没有候选可以记。一个窗口里拦了下来，另一个窗口也要照着核对。之后才重新打开的，说的是那时的样子，不受影响。</summary>
    [Theory]
    [InlineData("form", false)]
    [InlineData("dialog", false)]
    [InlineData("dialog, chosen", false)]
    [InlineData("form", true)]
    [InlineData("dialog", true)]
    public async Task AlbumRefusedBeforeItWasRegistered_IsKnownToTheOtherWindow(string how, bool isOpenedLater)
    {
        if (!CanProve) return;
        var (album, isChosen) = (At("专辑"), how.EndsWith("chosen"));
        if (isChosen) how = "dialog";
        WriteAlbum(album);
        Website.RespondAsync = (query, _) => Task.FromResult<WorkMetadata?>(AudioWork("A", query.ExternalId ?? "1"));
        var (draft, other) = (await OpenAsync(how, album), await OpenAsync(how, album));
        var away = await RefillWithLookAlikesAsync(album);
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        if (isOpenedLater)
        {
            PutBack(album, away);
            other = await OpenAsync(how, album);
            Retag(Path.Combine(album, Others[0])); // 平常改过一首的标签，不用问
        }
        else
        {
            File.Move(Path.Combine(away, Longest), Path.Combine(album, Longest), overwrite: true);
            ReplaceAccepted(album);
        }
        if (isChosen)
        {
            var review = new DraftReview(other, Use<FilesService>(), Use<MediaService>(), Use<SourceService>());
            await review.ChooseAsync(new WorkCandidate("Test", "2", "A", null, 90));
            Assert.NotSame(other, review.Draft);
            other = review.Draft;
        }
        var result = await CommitAsync(other);
        if (isOpenedLater) Assert.Null(result);
        else Assert.Contains("没有入库", result);
        Assert.Equal(isOpenedLater ? 1 : 0, await CountMediasAsync());
    }

    /// <summary>
    /// 拦下来的那一份和存着的候选说的是同一张，记下的却差一点：窗口是没有拷完的时候打开的，监视之后换成了写完的；或者中间改过一首的标签，在对话框里又识别了一次。两边都要记住换过。
    /// </summary>
    /// <param name="what">early 是拦下来的那个窗口打开得早，late 是反过来，之后用打开得早的那个窗口入库。tagged 是改过标签。</param>
    /// <param name="isFile">那里成了一个文件，说不出换成了哪一张。</param>
    [Theory]
    [InlineData("early", false)]
    [InlineData("late", false)]
    [InlineData("tagged", false)]
    [InlineData("early", true)]
    [InlineData("late", true)]
    [InlineData("tagged", true)]
    public async Task AlbumThatChangedALittleBeforeItWasRefused_HasToBeWholeInEveryWindow(string what, bool isFile)
    {
        if (!CanProve) return;
        var album = At("专辑");
        WriteAlbum(album);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", album);
        if (what == "tagged")
        {
            Retag(Path.Combine(album, Others[0]));
            draft = await OpenAsync("dialog", album);
        }
        else
        {
            WriteMore(Path.Combine(album, Longest), "，第一张，后面的一半");
            Assert.True(await Use<SourceService>().RunAsync(s => s.RefreshSeenAsync(album, default)));
        }
        var early = draft;
        if (what == "late") draft = await LoadAsync(album);
        var away = await RefillWithLookAlikesAsync(album);
        if (isFile)
        {
            Directory.Move(album, album + "-换上来的");
            Write(album, "不是文件夹");
        }
        Assert.Contains(isFile ? "现在是文件，没有入库" : "不一样了，没有入库", await CommitAsync(draft));
        if (isFile)
        {
            File.Delete(album);
            Directory.Move(album + "-换上来的", album);
        }
        File.Move(Path.Combine(away, Longest), Path.Combine(album, Longest), overwrite: true);
        ReplaceAccepted(album);
        Assert.Contains("没有入库", await CommitAsync(what == "late" ? early : await LoadAsync(album), "batch"));
        Assert.Equal(0, await CountMediasAsync());
    }

    /// <summary>
    /// 用户又点了一次识别，排队或者问站点的时候整张换掉了，没有识别成，原来的候选还留着。这也是看出换过：之后只有最长的那一首放了回来、别的又换成了第三张的，用原来的候选入库要核对。整张都放了回来的不用。
    /// </summary>
    /// <param name="what">numbered 是填了编号的，不能用在换上来的这一张上，说明了原因。unmatched 是没有填，识别的是换上来的这一张，没有匹配上。asking 是问站点的时候才换的，连文件夹也不是原来的那一个，也没有匹配上。</param>
    /// <param name="isOpen">之后用的是别的窗口里早就打开着的，还是重新打开的。</param>
    [Theory]
    [InlineData("numbered", true)]
    [InlineData("numbered", false)]
    [InlineData("unmatched", true)]
    [InlineData("unmatched", false)]
    [InlineData("asking", true)]
    [InlineData("asking", false)]
    public async Task AlbumReplacedWhileItWasQueued_HasToBeWholeAgain(string what, bool isOpen)
    {
        if (!CanProve) return;
        var album = At("专辑");
        WriteAlbum(album);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        await IdentifyAsync(album);
        var other = await LoadAsync(album);
        var task = await SubmitAsync(album, options: what == "numbered" ? PickNumber() : null);
        var away = what == "asking" ? null : await RefillWithLookAlikesAsync(album);
        Website.RespondAsync = (_, _) =>
        {
            if (away == null)
            {
                Directory.Move(album, away = AcceptedAt("原来的"));
                foreach (var name in Others.Append(Longest)) Write(Path.Combine(album, name), $"第二张，{name}");
            }
            return Task.FromResult(Answer(what == "numbered" ? "matched" : "unmatched"));
        };
        await Runner.ExecuteTaskAsync(task, null);
        if (what == "numbered") Assert.Contains("换过内容", ReadMessage(task));
        Assert.Equal(["专辑 = A"], await RowsAsync());
        File.Move(Path.Combine(away!, Longest), Path.Combine(album, Longest), overwrite: true);
        ReplaceAccepted(album);
        Assert.Contains("没有入库。请核对", await CommitAsync(isOpen ? other : await LoadAsync(album), "batch"));
        Assert.Equal(0, await CountMediasAsync());
        foreach (var name in Others) File.Move(Path.Combine(away, name), Path.Combine(album, name), overwrite: true);
        Assert.Null(await CommitAsync(await LoadAsync(album), "batch"));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>
    /// 看出换过之后整张又放了回来的，再点一次就入库，不管来源上这期间又记成了什么：换过一次的事要跟到用来核对的那一份上，不能每次都说刚刚变化过。
    /// </summary>
    /// <param name="what">
    /// unmatched 是没有匹配上、只登记着的，打开表单、对话框之后又放进来一张封面，监视把来源上记着的换成了现在的。locked 是候选早就打开在列表窗口里，也是这样，别的窗口里拦下来的时候库正被占着。
    /// unknown 是较早留下的候选，没有记过是哪些文件，看出换过的是对话框里重新识别的那一份。
    /// </param>
    [Theory]
    [InlineData("unmatched", "form")]
    [InlineData("unmatched", "dialog")]
    [InlineData("locked", "list")]
    [InlineData("unknown", "list")]
    [InlineData("unknown", "list", "none")]
    public async Task AlbumPutBackWhole_IsImportedWhateverWasRecordedMeanwhile(string what, string how, string storage = "")
    {
        if (storage != "") Mount(storage);
        else if (!CanProve) return;
        var album = At("专辑");
        WriteAlbum(album);
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(what == "unmatched" ? null : Answer("matched"));
        await IdentifyAsync(album);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        if (what == "unknown") await Use<MediaDbContext>().RunAsync(db => db.MediaSources.ExecuteUpdateAsync(set => set.SetProperty(s => s.FileKey, (string?)null)));
        var draft = how == "list" ? await LoadAsync(album) : await OpenAsync(how, album);
        var other = what == "locked" ? await LoadAsync(album) : what == "unknown" ? await OpenAsync("dialog", album) : draft;
        if (what != "unknown")
        {
            Write(Path.Combine(album, "封面.jpg"), "封面");
            await Use<SourceService>().RunAsync(s => s.RefreshSeenAsync(album, default));
        }
        var away = await RefillWithLookAlikesAsync(album);
        if (storage != "") foreach (var song in Directory.GetFiles(album)) File.AppendAllText(song, "，长一些"); // 没有标识的，一样长的分不清
        if (what == "locked") _beforeWriting = () => throw DatabaseIsLocked();
        Assert.Contains("不一样了，没有入库", await CommitAsync(other));
        _beforeWriting = null;
        PutBack(album, away);
        Assert.Null(await CommitAsync(draft));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>
    /// 写进去之后看了四次都读不到，第五次刚好读到了，别的窗口里这时拦了下来，整张又放了回来，存储接着又断开。看够了次数就退回待入库，不能一直看下去。
    /// </summary>
    [Theory]
    [InlineData("list")]
    [InlineData("form")]
    public async Task AlbumRefusedElsewhereAtTheLastLook_IsStillTakenBack(string how)
    {
        if (!CanProve) return;
        var (album, looks) = (At("专辑"), 0);
        WriteAlbum(album);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var other = await OpenAsync("dialog", album);
        var draft = await OpenAsync(how, album);
        _beforeCommitting = () => _storage.Failing = path =>
        {
            if (path != album || ++looks < 5) return path == album ? new IOException("网络名不再可用。") : null;
            _storage.Failing = null;
            Task.Run(async () =>
            {
                var away = await RefillWithLookAlikesAsync(album);
                Assert.Contains("不一样了，没有入库", await CommitAsync(other));
                PutBack(album, away);
            }).GetAwaiter().GetResult();
            _storage.Failing = at => at == album ? new IOException("网络名不再可用。") : null;
            return null;
        };
        Assert.Contains("没有入库", await CommitAsync(draft).WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal(0, await CountMediasAsync());
        _storage.Failing = null;
        Assert.Null(await CommitAsync(draft));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>
    /// 单独一首的也一样：正要提交的那一下别的窗口里看出换过，原来的放了回来，又在原处改写成了别的。文件还是那一个，内容不是了，不能留在库里。
    /// </summary>
    /// <param name="when">unread 是写进去之后存储又断开了一会儿，看不清。later 是断开之后又接上、正在找它现在在哪里的时候，那边才看出来。</param>
    [Theory]
    [InlineData("list", "")]
    [InlineData("form", "")]
    [InlineData("list", "unread")]
    [InlineData("form", "unread")]
    [InlineData("list", "later")]
    [InlineData("form", "later")]
    public async Task SongRewrittenOnceItWasRefusedElsewhere_IsNotKept(string how, string when)
    {
        if (!CanProve) return;
        var (song, looks) = (Write(At("A.mp3"), "作品"), 0);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var other = await OpenAsync("dialog", song);
        var draft = await OpenAsync(how, song);
        _beforeCommitting = () =>
        {
            if (when != "later") RefuseElsewhere();
            if (when != "") _storage.Failing = path =>
            {
                if (path == song && ++looks <= 5) return new IOException("网络名不再可用。");
                if (path == song && looks == 6 && when == "later") RefuseElsewhere();
                return null;
            };
        };
        Assert.Contains("没有入库", await CommitAsync(draft));
        Assert.Equal(0, await CountMediasAsync());
        Assert.Equal(["A.mp3 = A"], await RowsAsync());

        void RefuseElsewhere() => Task.Run(async () =>
        {
            looks++; // 那边自己看的不算
            var away = ReplaceWithLookAlike(song);
            _beforeWriting = () => throw DatabaseIsLocked();
            Assert.Contains("不一样了，没有入库", await CommitAsync(other));
            _beforeWriting = null;
            File.Move(away, song, overwrite: true);
            File.WriteAllText(song, "在原处改写成了别的");
        }).GetAwaiter().GetResult();
    }

    /// <summary>
    /// 网络盘上的专辑，识别之后放过最长的那一首，它和文件夹报出来的创建时间都变了。正要提交的那一下换成了另一张、别的窗口里看了出来，最长的放了回来，别的换成了长短、时间都一样的第三张。
    /// 别的几首靠识别时记下的标识才分得清，入库的时候重新记的那一份里没有。退回来的候选上也要有。
    /// </summary>
    /// <param name="isElsewhere">是别的窗口里看出来的。不是的话，写进去之后自己看了出来，退回来之后最长的才放回来。</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PlayedAlbumReplacedWhileItIsWrittenOnANetworkDrive_IsNotKept(bool isElsewhere)
    {
        if (!CanProve) return;
        var album = At("专辑");
        var longest = Path.Combine(album, Longest);
        WriteAlbum(album);
        _storage.IsOnNetwork = true;
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", album);
        var (other, away) = (await LoadAsync(album), "");
        Play(longest, longest, album);
        _beforeCommitting = () => Task.Run(async () =>
        {
            away = await RefillWithLookAlikesAsync(album);
            if (!isElsewhere) return;
            _beforeWriting = () => throw DatabaseIsLocked();
            Assert.Contains("没有入库", await CommitAsync(other));
            _beforeWriting = null;
            PutLongestBack();
        }).GetAwaiter().GetResult();
        Assert.Contains("没有入库", await CommitAsync(draft));
        Assert.Equal(0, await CountMediasAsync());
        if (!isElsewhere) PutLongestBack();
        Assert.Contains("没有入库", await CommitAsync(await LoadAsync(album), "batch"));
        Assert.Equal(0, await CountMediasAsync());

        void PutLongestBack()
        {
            File.Move(Path.Combine(away, Longest), longest, overwrite: true);
            ReplaceAccepted(album);
        }
    }

    /// <summary>
    /// Samba 上的专辑，识别之后放过最长的那一首，它和文件夹报出来的创建时间都变了。最后一次核对的时候要把里面的标识重新读一遍，这时却没能列全：不能照一个都没有的记下来入库，
    /// 那样换掉了别的几首就看不出来了，列得全了再入库。
    /// </summary>
    /// <param name="isStable">NTFS 的编号证明得了还是它，创建时间变了也不用重新读，列不出来也照常入库。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlayedAlbumThatCannotBeListedAtTheLastLook_IsImportedOnceItCan(bool isStable)
    {
        var (album, isPlayed, lists, numbers) = (At("专辑"), false, 0, new ConcurrentDictionary<string, int>());
        var longest = Path.Combine(album, Longest);
        WriteAlbum(album);
        _storage.IsOnNetwork = true;
        // 从识别起就是这样报的，不管这台机器上是什么存储
        _storage.Alter = (path, found) =>
        {
            if (found.State != PathState.Present) return found;
            var (number, second) = (numbers.GetOrAdd(path, _ => numbers.Count + 1), isPlayed && (path == album || path == longest) ? 9 : 5);
            return found with { Identity = isStable ? $"win:1:{((long)number << 32) + 0x10000:x}:1dc0a7b2000000{second}" : $"linux:50:{number:x}:6000000{second}:0" };
        };
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", album);
        isPlayed = true;
        _storage.AlterListing = source =>
        {
            lists++;
            return ListNothing(source);
        };
        var result = await CommitAsync(draft);
        if (isStable) Assert.Equal((null, 0), (result, lists));
        else
        {
            Assert.NotNull(result);
            Assert.Equal((1, 0), (lists, await CountMediasAsync()));
            _storage.AlterListing = null;
            Assert.Null(await CommitAsync(draft));
        }
        Assert.Equal(1, await CountMediasAsync());
        _storage.AlterListing = null;
        var seen = (await ReadRowAsync(album)).FileKey;
        Assert.All(_storage.DescribeWithIdentity(album).Content!.MainFiles, file => Assert.Contains(isStable ? file.Identity!.Split(':')[2] : file.Identity!, seen));
    }

    /// <summary>
    /// 别的窗口里已经看出换过了，还在读那里现在是什么，没有来得及说。这时最长的那一首放了回来，这一边刚好入库：也要整个都比，不能等那边读完了才算。
    /// </summary>
    [Theory]
    [InlineData("list")]
    [InlineData("form")]
    public async Task AlbumBeingRefusedElsewhere_IsNotImportedMeanwhile(string how)
    {
        if (!CanProve) return;
        var (album, looks, result) = (At("专辑"), 0, (string?)"还没有点");
        WriteAlbum(album);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var other = await OpenAsync("dialog", album);
        var draft = await OpenAsync(how, album);
        var away = await RefillWithLookAlikesAsync(album);
        _storage.Alter = (path, found) =>
        {
            if (path != album || ++looks != 2) return found; // 第一次是核对，第二次是看清楚现在是什么
            File.Move(Path.Combine(away, Longest), Path.Combine(album, Longest), overwrite: true);
            ReplaceAccepted(album);
            result = Task.Run(() => CommitAsync(draft)).GetAwaiter().GetResult();
            return found;
        };
        Assert.Contains("没有入库", await CommitAsync(other));
        _storage.Alter = null;
        Assert.Contains("没有入库", result);
        Assert.Equal(0, await CountMediasAsync());
    }

    /// <summary>
    /// 正要提交的那一下别的窗口里看出换过、拦了下来，接着只有最长的那一首放了回来，文件夹又改了名。跟到新的名字上也要整个都比，那边是照原来的名字记的。整张都放了回来的照样跟过去。
    /// </summary>
    [Theory]
    [InlineData("list", false)]
    [InlineData("form", false)]
    [InlineData("list", true)]
    [InlineData("form", true)]
    public async Task AlbumRefusedElsewhereThenRenamedWhileItIsWritten_IsOnlyKeptWhenItIsWhole(string how, bool isWhole)
    {
        if (!CanProve) return;
        var (album, renamed) = (At("专辑"), At("改了名字的专辑"));
        WriteAlbum(album);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var other = await OpenAsync("dialog", album);
        var draft = await OpenAsync(how, album);
        _beforeCommitting = () => Task.Run(async () =>
        {
            var away = await RefillWithLookAlikesAsync(album);
            _beforeWriting = () => throw DatabaseIsLocked();
            Assert.Contains("不一样了，没有入库", await CommitAsync(other));
            _beforeWriting = null;
            if (isWhole) PutBack(album, away);
            else
            {
                File.Move(Path.Combine(away, Longest), Path.Combine(album, Longest), overwrite: true);
                ReplaceAccepted(album);
            }
            MoveFolder(album, renamed);
        }).GetAwaiter().GetResult();
        var result = await CommitAsync(draft);
        Assert.Equal(isWhole ? 1 : 0, await CountMediasAsync());
        if (isWhole) Assert.Null(result);
        else Assert.Contains("没有入库", result);
        if (isWhole) Assert.Equal(["改了名字的专辑 = A"], await RowsAsync());
    }

    /// <summary>
    /// 窗口里打开着的是换上来的那一张，别的窗口里拦下的是原来的那一张，说的不是它。之后又放进来一首，监视换成了新的，照常入库，不能每次点都说刚刚变化过。
    /// 接着别的几首又换掉了的，写进库里之前就要看出来。
    /// </summary>
    [Theory]
    [InlineData("", false)]
    [InlineData("batch", false)]
    [InlineData("", true)]
    public async Task AlbumGrownOnceAnotherOneWasRefused_IsImported(string how, bool isReplaced)
    {
        if (!CanProve) return;
        var album = At("专辑");
        WriteAlbum(album);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var former = await OpenAsync("dialog", album);
        await RefillWithLookAlikesAsync(album);
        var draft = await OpenAsync("list", album);
        Assert.Contains("不一样了，没有入库", await CommitAsync(former));
        Write(Path.Combine(album, "04.mp3"), "后来又放进来的一首");
        Assert.True(await Use<SourceService>().RunAsync(s => s.RefreshSeenAsync(album, default)));
        if (isReplaced) ReplaceAccepted(album);
        var result = await CommitAsync(draft, how);
        if (isReplaced) Assert.Contains("这个位置换过内容，现在的和识别时不完全一样，没有入库", result);
        else Assert.Null(result);
        Assert.Equal(isReplaced ? 0 : 1, await CountMediasAsync());
    }

    /// <summary>
    /// 网络盘上的一张，早就打开着的窗口里拦下过原来的那一张，后台识别的是换上来的这一张，说的不是它。之后放过里面最长的那一首、重新挂载过，标识变了，内容一点没有变：
    /// 照常入库，不能因为标识和拦下的时候记着的对不上，就每次都说刚刚变化过。
    /// </summary>
    /// <param name="changed">标识怎么变的，played 是放过一次。</param>
    [Theory]
    [InlineData("", "played")]
    [InlineData("batch", "played")]
    [InlineData("", "number")]
    [InlineData("", "creation time")]
    [InlineData("", "both")]
    public async Task AlbumWhoseIdentitiesChangedAfterAnotherOneWasRefused_IsImported(string origin, string changed)
    {
        if (!CanProve || changed != "played" && (IsMac || OperatingSystem.IsWindows())) return; // 那两种系统上编号变了就是另一个文件
        var album = At("专辑");
        for (var i = 1; i <= 12; i++) Write(Path.Combine(album, $"{i:00}.mp3"), $"第一张，{i:00}，{new string('长', 40 - i)}");
        Write(At("说明.txt"), "这里还有别的");
        _storage.IsOnNetwork = true;
        Website.RespondAsync = (query, _) => Task.FromResult(query.FileName.Contains("说明") ? null : Answer("matched"));
        var former = await OpenAsync("dialog", album);
        var away = await RefillWithLookAlikesAsync(album);
        Assert.Contains("不一样了，没有入库", await CommitAsync(former));
        PutBack(album, away);
        Write(Path.Combine(album, "03.mp3"), "换成了另一个版本");
        // 过了十分钟，用户点过识别的那个文件夹里，后台识别的又不取样本了
        ((ConcurrentDictionary<string, long>)typeof(SourceDiscovery).GetField("_requests", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Root.GetRequiredService<SourceDiscovery>())!).Clear();
        await IdentifyAsync(album, isScan: true);
        Assert.Contains("没有入库", await CommitAsync(former));
        var longest = Path.Combine(album, "01.mp3");
        if (changed == "played") Play(longest, longest, album);
        else if (changed == "both") _storage.Alter = (_, found) => found.Identity is { } identity ? found with { Identity = Shift(identity, TimeSpan.FromMinutes(-5), "f" + identity.Split(':')[2]) } : found;
        else ForgetIdentities(changed);
        Assert.Null(await CommitAsync(await LoadAsync(album), origin));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>
    /// 没有匹配上的来源，表单里拦下来过一次，之后改了名、记录跟了过去。它没有候选，重新打开的表单说的是现在的这一份，给其中一首改了标签也不用再核对。
    /// </summary>
    /// <param name="how">scan 是没有在监视的时候改的，shelf 改的是放着它的架子。</param>
    [Theory]
    [InlineData("scan")]
    [InlineData("watched")]
    [InlineData("shelf")]
    public async Task SourceWithoutACandidateRefusedAndRenamed_IsNotDoubted(string how)
    {
        if (!CanProve) return;
        var (album, renamed) = how == "shelf" ? (At("架子", "专辑"), At("改了名字的架子", "专辑")) : (At("专辑"), At("改了名字的专辑"));
        WriteAlbum(album);
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("unmatched"));
        await IdentifyAsync(album);
        var form = await OpenAsync("form", album);
        var away = await RefillWithLookAlikesAsync(album);
        Assert.Contains("不一样了，没有入库", await CommitAsync(form));
        PutBack(album, away);
        if (how == "watched") await RenameAndFollowAsync(album, renamed);
        else if (how == "shelf") await RenameAndFollowAsync(Path.GetDirectoryName(album)!, Path.GetDirectoryName(renamed)!);
        else
        {
            MoveFolder(album, renamed);
            await ScanAllAsync();
        }
        Assert.Contains(await WorksAsync(), row => row.StartsWith(Path.GetRelativePath(Folder, renamed).Replace('\\', '/')));
        var later = await OpenAsync("form", renamed);
        Retag(Path.Combine(renamed, Others[0]));
        Assert.Null(await CommitAsync(later));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>
    /// 网络盘重新挂载之后标识变了，入库的那一下又断开了，核实不了，退了回来。候选记的是最后一次核对时的标识，不是识别时的：
    /// 之后给其中一首改了标签，程序没有开着的时候文件夹又改了名，候选照样跟得过去，不能留在已经没有了的名字上。
    /// </summary>
    /// <param name="changed">重新挂载之后变了的是什么。</param>
    [Theory]
    [InlineData("number", true)]
    [InlineData("creation time", true)]
    [InlineData("both", true)]
    [InlineData("both", false)]
    public async Task CandidateReturnedOnceItsDriveWasRemounted_FollowsALaterRename(string changed, bool isTagged)
    {
        if (!CanProve || IsMac || OperatingSystem.IsWindows()) return; // 那两种系统上编号变了就是另一个文件
        var (album, renamed) = (At("专辑"), At("改了名字的专辑"));
        WriteAlbum(album);
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (query, _) => Task.FromResult(query.FileName.Contains("说明") ? null : Answer("matched"));
        await IdentifyAsync(album, isScan: true);
        await EditAsync("A", "我改过的");
        var draft = await LoadAsync(album);
        if (changed != "both") ForgetIdentities(changed);
        else _storage.Alter = (_, found) => found.Identity is { } identity ? found with { Identity = Shift(identity, TimeSpan.FromMinutes(-5), "f" + identity.Split(':')[2]) } : found;
        _beforeCommitting = () => _storage.Failing = path => path == album ? new IOException("网络名不再可用。") : null;
        Assert.Contains("没有入库", await CommitAsync(draft));
        _storage.Failing = null;
        if (isTagged) Retag(Path.Combine(album, Others[^1]));
        MoveFolder(album, renamed);
        await ScanAllAsync();
        Assert.Equal(["改了名字的专辑 = 我改过的"], await WorksAsync());
        Assert.Null(await CommitAsync(await LoadAsync(renamed)));
    }

    /// <summary>
    /// 写进去之后存储断开了，正要退回来别的程序又占着库，没能退成。接上之后别的窗口里看出换过、拦了下来，只有最长的那一首放了回来。再点一次接着退，不能因为最长的那一首还在就说已经入了库。
    /// 这期间监视又把它对到了新的名字上的也一样，拦下的时候记的是原来的名字。
    /// </summary>
    /// <param name="isMeanwhile">再点一次、正在比的时候，别的窗口里才拦下来。</param>
    [Theory]
    [InlineData("list")]
    [InlineData("form")]
    [InlineData("list", true)]
    [InlineData("form", true)]
    [InlineData("list", true, "none")]
    [InlineData("form", true, "reused place")]
    [InlineData("list", false, "", true)]
    [InlineData("form", false, "", true)]
    public async Task AlbumRefusedElsewhereBeforeItCouldBeTakenBack_IsTakenBackOnTheNextTry(string how, bool isRenamed = false, string storage = "", bool isMeanwhile = false)
    {
        if (storage != "") Mount(storage);
        else if (!CanProve) return;
        var (album, renamed) = (At("专辑"), At("改了名字的专辑"));
        WriteAlbum(album);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var other = await OpenAsync("dialog", album);
        var draft = await OpenAsync(how, album);
        _beforeCommitting = () =>
        {
            _storage.Failing = path => path == album ? new IOException("网络名不再可用。") : null;
            _beforeWriting = () => throw DatabaseIsLocked();
        };
        Assert.Contains("没能退回待入库", await CommitAsync(draft));
        Assert.Equal(1, await CountMediasAsync());
        _storage.Failing = !isMeanwhile ? null : path =>
        {
            if (path != album) return null;
            _storage.Failing = null;
            Task.Run(RefuseElsewhereAsync).GetAwaiter().GetResult();
            return null;
        };
        if (!isMeanwhile) await RefuseElsewhereAsync();
        if (isRenamed) await RenameAndFollowAsync(album, renamed);
        Assert.Contains("没有入库", await CommitAsync(draft));
        Assert.Equal(0, await CountMediasAsync());
        Assert.Equal([$"{(isRenamed ? "改了名字的专辑" : "专辑")} = A"], await RowsAsync());

        async Task RefuseElsewhereAsync()
        {
            var away = await RefillWithLookAlikesAsync(album);
            if (storage != "") foreach (var song in Directory.GetFiles(album)) File.AppendAllText(song, "，长一些"); // 没有靠得住的标识，一样长的分不清
            Assert.Contains("不一样了，没有入库", await CommitAsync(other));
            File.Move(Path.Combine(away, Longest), Path.Combine(album, Longest), overwrite: true);
            ReplaceOthers(album);
        }
    }

    /// <summary>文件夹改了名，在新的名字上打开的对话框里看出换过、拦了下来，之后又改回原来的名字，只有最长的那一首放了回来。标识证明得了是同一个文件夹，早就打开着的窗口也要整个都比，不管那时叫什么。</summary>
    [Theory]
    [InlineData("list", false)]
    [InlineData("form", false)]
    [InlineData("list", true)]
    [InlineData("form", true)]
    public async Task AlbumRefusedUnderAnotherName_HasToBeWholeUnderItsOwn(string how, bool isWhole)
    {
        if (!CanProve) return;
        var (album, renamed) = (At("专辑"), At("改了名字的专辑"));
        WriteAlbum(album);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync(how, album);
        MoveFolder(album, renamed);
        var other = await OpenAsync("dialog", renamed);
        var away = await RefillWithLookAlikesAsync(renamed);
        Assert.Contains("不一样了，没有入库", await CommitAsync(other));
        PutBack(renamed, away);
        MoveFolder(renamed, album);
        if (!isWhole) ReplaceAccepted(album);
        var result = await CommitAsync(draft);
        if (isWhole) Assert.Null(result);
        else Assert.Contains("没有入库", result);
        Assert.Equal(isWhole ? 1 : 0, await CountMediasAsync());
    }

    /// <summary>别的程序正占着库，看出换过一次没能记到候选上，只在内存里照当时的名字记着。之后改了名、记录跟了过去，再打开入库也要整个都比。</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(true, false, "none")]
    [InlineData(true, true, "none")]
    public async Task AlbumRefusedWhileTheLibraryWasLocked_HasToBeWholeUnderItsNewName(bool isWatched, bool isWhole, string storage = "")
    {
        if (storage != "") Mount(storage);
        else if (!CanProve) return;
        var (album, renamed) = (At("专辑"), At("改了名字的专辑"));
        WriteAlbum(album);
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (query, _) => Task.FromResult(query.FileName.Contains("说明") ? null : Answer("matched"));
        var draft = await OpenAsync("list", album);
        var away = await RefillWithLookAlikesAsync(album);
        _beforeWriting = () => throw DatabaseIsLocked();
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        _beforeWriting = null;
        PutBack(album, away);
        if (isWatched) await RenameAndFollowAsync(album, renamed);
        else
        {
            MoveFolder(album, renamed);
            await ScanAllAsync();
        }
        Assert.Contains("改了名字的专辑 = A", await RowsAsync());
        if (!isWhole) ReplaceOthers(renamed);
        var result = await CommitAsync(await LoadAsync(renamed), "batch");
        if (isWhole) Assert.Null(result);
        else Assert.Contains("没有入库。请核对还是不是这部作品", result);
        Assert.Equal(isWhole ? 1 : 0, await CountMediasAsync());
    }

    /// <summary>
    /// 刚刚写进库里存储就断开了，核实不了，正要退回来。这时又接上了，那里换成了另一张，别的窗口里拦了下来，那时候选还不在，没有地方可以记。接着只有最长的那一首放了回来，存储又断开了：退回来的候选上也要记下，重新启动之后内存里的就没有了。再接上的时候要核对。
    /// </summary>
    /// <param name="hasCandidate">对话框里重新识别的，之前就有用户点过识别的候选，退回来的是那一个。</param>
    [Theory]
    [InlineData("list", false)]
    [InlineData("dialog", false)]
    [InlineData("dialog", true)]
    [InlineData("form", false)]
    public async Task AlbumRefusedElsewhereWhileItIsTakenBack_HasToBeWhole(string how, bool hasCandidate)
    {
        if (!CanProve) return;
        var (album, away) = (At("专辑"), "");
        WriteAlbum(album);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        if (hasCandidate) await IdentifyAsync(album);
        var other = await OpenAsync("dialog", album);
        var draft = await OpenAsync(how, album);
        _beforeCommitting = () =>
        {
            _storage.Failing = path => path == album ? new IOException("网络名不再可用。") : null;
            _beforeWriting = async () =>
            {
                _storage.Failing = null;
                away = await RefillWithLookAlikesAsync(album);
                Assert.Contains("不一样了，没有入库", await CommitAsync(other));
                File.Move(Path.Combine(away, Longest), Path.Combine(album, Longest), overwrite: true);
                ReplaceAccepted(album);
                _storage.Failing = path => path == album ? new IOException("网络名不再可用。") : null;
            };
        };
        Assert.Contains("没有入库", await CommitAsync(draft));
        _storage.Failing = null;
        Assert.NotEqual("", away);
        Assert.Equal(0, await CountMediasAsync());
        Assert.True(SeenFile.HasToBeWhole((await ReadRowAsync(album)).FileKey));
        Assert.Contains("没有入库", await CommitAsync(await LoadAsync(album), "batch"));
        Assert.Equal(0, await CountMediasAsync());
        foreach (var name in Others) File.Move(Path.Combine(away, name), Path.Combine(album, name), overwrite: true);
        Assert.Null(await CommitAsync(await LoadAsync(album), "batch"));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>
    /// 同一个位置上，两个窗口里说的不是同一张，先后都拦了下来。后一次不能把前一次忘了：前一个窗口里说的那一张，之后只有最长的那一首还在，照样要核对。
    /// </summary>
    [Fact]
    public async Task AlbumsRefusedOneAfterAnother_AreBothRemembered()
    {
        if (!CanProve) return;
        var album = At("专辑");
        WriteAlbum(album);
        Website.RespondAsync = (query, _) => Task.FromResult<WorkMetadata?>(AudioWork("A", query.ExternalId ?? "1"));
        var (draft, other) = (await OpenAsync("list", album), await LoadAsync(album));
        Refill("第二张，长一些", Others.Append(Longest));
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        var review = new DraftReview(draft, Use<FilesService>(), Use<MediaService>(), Use<SourceService>());
        await review.ChooseAsync(new WorkCandidate("Test", "2", "A", null, 90)); // 看过说明之后改选的，说的是换上来的这一张
        Refill("第三张", Others);
        Assert.Contains("你核对之后", await CommitAsync(review.Draft));
        Assert.Contains("不一样了，没有入库", await CommitAsync(other)); // 另一个窗口里说的还是第一张
        Refill("第四张，又长一些", Others);
        Assert.Contains("没有入库。请核对", await CommitAsync(review.Draft, "batch"));
        Assert.Equal(0, await CountMediasAsync());

        void Refill(string content, IEnumerable<string> names)
        {
            foreach (var name in names)
            {
                File.Delete(Path.Combine(album, name));
                Write(Path.Combine(album, name), $"{name}，{content}");
            }
        }
    }

    /// <summary>
    /// 用户点了识别，这里暂时放进来另一张，后台给它识别出了候选，之后原来的放了回来。看得出候选说的不是现在这一张，留着后台的那一个。之后那一张只有最长的那一首又放了进来，用它入库也要核对。
    /// </summary>
    /// <param name="when">什么时候放进来的。queued 是排队的时候，asking 是问站点的时候，writing 是正要保存结果的时候。</param>
    [Theory]
    [InlineData("queued")]
    [InlineData("asking")]
    [InlineData("writing")]
    public async Task CandidateOfAnAlbumThatWasThereForAWhile_HasToBeWhole(string when)
    {
        if (!CanProve) return;
        var album = At("专辑");
        WriteAlbum(album);
        Website.RespondAsync = async (_, _) =>
        {
            if (when == "asking") await ElsewhereAsync();
            else if (when == "writing") _beforeWriting = ElsewhereAsync;
            return Answer("matched");
        };
        var task = await SubmitAsync(album);
        if (when == "queued") await ElsewhereAsync();
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal(["专辑 = 新放进来的"], await RowsAsync());
        Assert.Contains(when == "queued" ? "识别结果已经换过" : "文件变过", ReadMessage(task));
        File.Move(AcceptedAt(Longest), Path.Combine(album, Longest), overwrite: true);
        ReplaceAccepted(album);
        Assert.Contains("没有入库。请核对", await CommitAsync(await LoadAsync(album), "batch"));
        Assert.Equal(0, await CountMediasAsync());

        async Task ElsewhereAsync()
        {
            var (away, respond) = (await RefillWithLookAlikesAsync(album), Website.RespondAsync);
            Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "新放进来的"));
            await IdentifyAsync(album, isScan: true);
            Website.RespondAsync = respond;
            File.Move(Path.Combine(album, Longest), AcceptedAt(Longest));
            Write(Path.Combine(album, Longest), "占着位置的"); // 放回来的时候换掉
            PutBack(album, away);
        }
    }

    /// <summary>
    /// 拦下来的那一份和存着的候选说的不是同一张：最长的那一首一样，别的都不一样，或者没有一首一样。那时在这里的两张都不是，候选也算换过一次，之后只有最长的那一首放了回来的还要核对。说的就是那时在这里的那一张的不算，照常入库。
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task CandidateThatWasNotThereWhenAnotherOneWasRefused_HasToBeWhole(bool isThere, bool isAllNew)
    {
        if (!CanProve) return;
        var album = At("专辑");
        WriteAlbum(album);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        await IdentifyAsync(album);
        string[] others = isAllNew ? [.. Others, Longest] : Others;
        foreach (var name in others) File.Move(Path.Combine(album, name), AcceptedAt("第一张 " + name));
        foreach (var name in others) Write(Path.Combine(album, name), $"{name}，另外几首，长得多，长得多，长得多，长得多，长得多，长得多");
        var draft = await OpenAsync("dialog", album);
        var away = await RefillWithLookAlikesAsync(album);
        if (isThere) await IdentifyAsync(album); // 候选说的就是换上来的这一张
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        if (!isThere)
        {
            File.Move(isAllNew ? AcceptedAt("第一张 " + Longest) : Path.Combine(away, Longest), Path.Combine(album, Longest), overwrite: true);
            ReplaceAccepted(album);
        }
        else Retag(Path.Combine(album, Others[0]));
        var result = await CommitAsync(await LoadAsync(album), "batch");
        if (isThere) Assert.Null(result);
        else Assert.Contains("没有入库", result);
        Assert.Equal(isThere ? 1 : 0, await CountMediasAsync());
    }

    /// <summary>看出换过、正要记到候选上的时候，文件夹刚好改了名，候选跟到了新的名字上。换过一次的事还是要记到它上面。</summary>
    [Fact]
    public async Task AlbumRenamedWhileTheRefusalIsRecorded_StillHasToBeWhole()
    {
        if (!CanProve) return;
        var (album, renamed) = (At("专辑"), At("改了名字的专辑"));
        WriteAlbum(album);
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", album);
        var away = await RefillWithLookAlikesAsync(album);
        _beforeWriting = () => RenameAndFollowAsync(album, renamed);
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        Assert.Null(_beforeWriting);
        File.Move(Path.Combine(away, Longest), Path.Combine(renamed, Longest), overwrite: true);
        ReplaceAccepted(renamed);
        Assert.Contains("没有入库", await CommitAsync(await LoadAsync(renamed), "batch"));
        Assert.Equal(["改了名字的专辑 = A"], await RowsAsync());
        Assert.Equal(0, await CountMediasAsync());
    }

    /// <summary>拦下来的时候别的程序正占着库，没能记到候选上。原因还是要告诉用户，不能只说处理失败；早就打开着的窗口照样要核对，原来的那个窗口也是。</summary>
    [Theory]
    [InlineData("dialog")]
    [InlineData("list")]
    public async Task RefusalThatCannotBeRecorded_StillTellsTheUserWhy(string how)
    {
        if (!CanProve) return;
        var album = At("专辑");
        WriteAlbum(album);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync(how, album);
        var other = how == "list" ? await LoadAsync(album) : await OpenAsync(how, album);
        var away = await RefillWithLookAlikesAsync(album);
        _beforeWriting = () => throw DatabaseIsLocked();
        Assert.Contains("不一样了，没有入库。请核对还是不是这部作品", await CommitAsync(draft, "batch"));
        File.Move(Path.Combine(away, Longest), Path.Combine(album, Longest), overwrite: true);
        ReplaceAccepted(album);
        Assert.Contains("没有入库。请核对", await CommitAsync(other, "batch"));
        Assert.Contains("没有入库。请核对", await CommitAsync(draft, "batch"));
        Assert.Equal(0, await CountMediasAsync());
    }

    /// <summary>
    /// 用户自己改过的候选，在对话框里另外识别了一次来入库，写进去之后存储没有答复，退了回来，原来的候选照原样放回去。没有看出换过，接上之后一点没有变的不用再问。
    /// </summary>
    [Theory]
    [InlineData("none")]
    [InlineData("reused place")]
    [InlineData("")]
    public async Task UsersOwnCandidate_IsNotDoubtedJustBecauseTheStorageWasLost(string identities)
    {
        if (identities.Length > 0) Mount(identities);
        var song = Write(At("A.mp3"), "作品");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        await IdentifyAsync(song, isScan: true);
        await EditAsync("A", "我改过的");
        var draft = await OpenAsync("dialog", song);
        _beforeCommitting = () => _storage.Hang(song);
        Assert.Contains("没有入库", await CommitAsync(draft));
        _storage.Recover();
        Assert.Equal(["A.mp3 = 我改过的"], await RowsAsync());
        Assert.Null(await CommitAsync(await LoadAsync(song)));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>网络盘上拦下来过一次，整张又放了回来。之后播放过一次、重新挂载过、改了一首的名字，都不算变过，十首以外的也一样。</summary>
    [Theory]
    [InlineData("play 01")]
    [InlineData("play 12")]
    [InlineData("number")]
    [InlineData("creation time")]
    [InlineData("rename")]
    public async Task DoubtedAlbumOnANetworkDrive_IsNotAskedForNothing(string what)
    {
        if (!CanProve || what is "number" or "creation time" && !OperatingSystem.IsLinux()) return; // 别的系统上，编号变了的是另一个文件
        _storage.IsOnNetwork = true;
        var album = At("专辑");
        for (var i = 1; i <= 12; i++) Write(Path.Combine(album, $"{i:00}.mp3"), $"第一张，{i:00}，{new string('长', 40 - i)}");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", album);
        var away = await RefillWithLookAlikesAsync(album);
        Assert.Contains("没有入库", await CommitAsync(draft));
        PutBack(album, away);
        if (what.StartsWith("play")) Play(Path.Combine(album, $"{what[^2..]}.mp3"), Path.Combine(album, $"{what[^2..]}.mp3"));
        else if (what == "rename") File.Move(Path.Combine(album, "12.mp3"), Path.Combine(album, "改过名.mp3"));
        else ForgetIdentities(what);
        Assert.Null(await CommitAsync(await LoadAsync(album), "batch"));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>
    /// 文件夹在本机的磁盘上，里面的歌是链接，指向网络盘。拦下来过一次，整张又放了回来，之后网络盘重新接上，那边的编号变了。十首以内的不会当成换过，十首以外的也一样。
    /// </summary>
    [Theory]
    [InlineData(10)]
    [InlineData(12)]
    public async Task DoubtedAlbumOfLinksToARemountedDrive_IsNotAskedForNothing(int count)
    {
        if (!OperatingSystem.IsLinux() || !CanProve) return;
        var (isRemounted, album) = (false, At("专辑"));
        _storage.Alter = (path, found) => Path.GetDirectoryName(path) == album && found.Identity?.Split(':', 4) is [var system, _, var index, var created]
            ? found with { Identity = $"{system}:2f:{(isRemounted ? "f" : "")}{index}:{created}" } : found;
        for (var i = 1; i <= count; i++) Write(Path.Combine(album, $"{i:00}.mp3"), $"第一张，{i:00}，{new string('长', 40 - i)}");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", album);
        var away = await RefillWithLookAlikesAsync(album);
        Assert.Contains("没有入库", await CommitAsync(draft));
        PutBack(album, away);
        isRemounted = true;
        Assert.Null(await CommitAsync(await LoadAsync(album), "batch"));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>
    /// 整个放了回来的、核对过的，再放进来一张封面、一份歌词不算变过。小说、压缩包旁边放了封面，按里面有什么算就成了图片，还是照原来的那一类比。
    /// 放进来的是视频、歌、程序的，用户没有见过，这一份就不是他核对的那一份了。
    /// </summary>
    /// <param name="how">accepted 是核对过现在这一份的，back 是原来的整个放了回来。</param>
    [Theory]
    [InlineData("accepted", ".mp3", "cover.jpg")]
    [InlineData("accepted", ".mp3", "lyrics.txt")]
    [InlineData("accepted", ".epub", "cover.jpg")]
    [InlineData("accepted", ".zip", "cover.jpg")]
    [InlineData("back", ".mp3", "cover.jpg")]
    [InlineData("back", ".epub", "cover.jpg")]
    [InlineData("back", ".zip", "cover.jpg")]
    [InlineData("accepted", ".mp3", "现场.mp4", true)]
    [InlineData("accepted", ".mp3", "现场.mp4", true, true)]
    [InlineData("back", ".mp3", "现场.mp4", true)]
    [InlineData("back", ".mp3", "现场.mp4", true, true)]
    [InlineData("accepted", ".mp3", "setup.exe", true)]
    [InlineData("accepted", ".jpg", "现场.mp4", true, true)]
    [InlineData("accepted", ".epub", "朗读.mp3", true)]
    [InlineData("accepted", ".mp4", "特典.mp3", true)]
    [InlineData("accepted", ".zip", "现场.mp4", true)]
    [InlineData("accepted", ".mp3", "特典.zip", true)]
    [InlineData("accepted", ".mp3", "小说.epub", true)]
    public async Task FileAddedToAWorkThatHasToBeWhole_IsAChangeUnlessItIsACover(string how, string extension, string added, bool isChange = false, bool isWriting = false)
    {
        if (!CanProve) return;
        var folder = At("作品");
        foreach (var i in new[] { 1, 2, 3 }) Write(Path.Combine(folder, $"{i:00}{extension}"), $"第一张，{new string('长', 40 - i)}");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("form", folder);
        var away = await RefillWithLookAlikesAsync(folder);
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        if (how == "back") PutBack(folder, away);
        else draft.IsFileAccepted = true;
        if (isWriting) _beforeWriting = () => { Add(); return Task.CompletedTask; };
        else Add();
        var result = await CommitAsync(draft);
        if (isChange)
        {
            Assert.Contains("请", result);
            Assert.Equal(0, await CountMediasAsync());
            draft.IsFileAccepted = true; // 看过现在这一份的
            result = await CommitAsync(draft);
        }
        Assert.Null(result);
        Assert.Equal(1, await CountMediasAsync());

        void Add() => Write(Path.Combine(folder, added), "后来放进来的，比每一首都长" + new string('长', 80));
    }

    /// <summary>同上，里面的文件多，剩下的没有一个个记的。压缩包旁边放了封面，游戏玩过一次多了一张缩略图，也不算变过。几张图片旁边放了一页说明的也一样。</summary>
    /// <param name="count">分成几卷，或者有几张图。</param>
    /// <param name="storage">见 <see cref="RenameFixture.Mount"/>。没有标识的只记大小和时间。</param>
    [Theory]
    [InlineData("accepted", ".rar", 12, "none")]
    [InlineData("back", ".rar", 70, "")]
    [InlineData("accepted", ".png", 12, "none")]
    [InlineData("accepted", ".png", 70, "none")]
    [InlineData("back", ".png", 70, "")]
    [InlineData("accepted", ".png", 1009, "")] // 玩过两次就超过一千个了
    [InlineData("accepted", ".jpg", 3, "")]
    public async Task FileAddedToAWorkOfManyFiles_IsNotAChange(string how, string extension, int count, string storage)
    {
        if (storage != "") Mount(storage);
        else if (!CanProve) return;
        var folder = At("作品");
        for (var i = 1; i <= count; i++) Write(Path.Combine(folder, $"{i:0000}{extension}"), $"第一张，{new string('长', 2000 - i)}");
        if (extension == ".png") foreach (var name in new[] { "Game.exe", "main.pak" }) Write(Path.Combine(folder, name), $"第一张，{name}{new string('长', 9000 - name.Length)}");
        var draft = await OpenAsync("form", folder);
        var away = await RefillWithLookAlikesAsync(folder);
        foreach (var file in Directory.GetFiles(folder)) File.AppendAllText(file, "长一些");
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        if (how == "back") PutBack(folder, away);
        for (var i = 1; i <= 3; i++) // 每次核对都打开玩一下，又多一张
        {
            Write(Path.Combine(folder, extension switch { ".rar" => $"封面{i}.jpg", ".jpg" => $"说明{i}.txt", _ => $"save/{i}.png" }), "放在旁边的");
            draft.IsFileAccepted = how == "accepted";
            if (i < 3 && how == "accepted") _beforeWriting = () => throw new MediaConflictException("别的原因没有入库");
            if (await CommitAsync(draft) is not { } why) break;
            Assert.Equal("别的原因没有入库", why);
        }
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>
    /// 拦下来过一次、整张又放了回来的候选，用户改过资料。程序没有开着的时候文件夹改了名，候选要跟过去，入库的时候再问，不能留在已经没有了的名字上，旁边又另外登记一条。
    /// </summary>
    /// <param name="what">改名之前又做过什么。tagged 是给其中一首改了标签，played 是游戏玩过一次，设置变了。</param>
    [Theory]
    [InlineData("")]
    [InlineData("tagged")]
    [InlineData("played")]
    public async Task DoubtedCandidate_FollowsARenameThatNobodyNoticed(string what)
    {
        if (!CanProve) return;
        var (work, renamed) = (At("作品"), At("改了名字"));
        if (what != "played") WriteAlbum(work);
        else
        {
            Write(Path.Combine(work, "data.xp3"), "第一张" + new string('长', 2000));
            Write(Path.Combine(work, "Game.exe"), "第一张，启动程序");
            Write(Path.Combine(work, "config.ini"), "第一张，音量=5");
        }
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (query, _) => Task.FromResult(query.FileName.Contains("说明") ? null : Answer("matched"));
        await StageAsync(work, "我改过的");
        var away = await RefillWithLookAlikesAsync(work);
        Assert.Contains("不一样了，没有入库", await CommitAsync(await LoadAsync(work)));
        PutBack(work, away);
        if (what == "tagged") Retag(Path.Combine(work, Others[0]));
        if (what == "played") Write(Path.Combine(work, "config.ini"), "第一张，音量=8，全屏");
        MoveFolder(work, renamed);
        await ScanAllAsync();
        Assert.Equal(["改了名字 = 我改过的"], await WorksAsync());
        var result = await CommitAsync(await LoadAsync(renamed), "batch");
        if (what == "") Assert.Null(result);
        else Assert.Contains("现在的和识别时不完全一样，没有入库", result);
    }

    /// <summary>同上，在移动硬盘（FAT、exFAT）上，后台识别的，没有取过样本。原来的放了回来，一点没有变，只改了个名：入库之前还要核对，改名照样跟过去。</summary>
    [Theory]
    [InlineData(false, "reused name")]
    [InlineData(true, "reused name")]
    [InlineData(true, "renumbered folders")]
    public async Task DoubtedCandidateOnAPortableDrive_FollowsARenameThatNobodyNoticed(bool isFolder, string identities)
    {
        Mount(identities);
        var (path, renamed) = isFolder ? (At("专辑"), At("改了名字")) : (At("A.mp3"), At("B.mp3")); // 真的在 FAT32 上跑时，新名字占的目录项一样多，编号才不变
        var song = Write(isFolder ? Path.Combine(path, "01.mp3") : path, "作品，第一张");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (query, _) => Task.FromResult(query.FileName.Contains("说明") ? null : Answer("matched"));
        await IdentifyAsync(path, isScan: true);
        await EditAsync("A", "我改过的");
        var modified = File.GetLastWriteTimeUtc(song);
        File.WriteAllText(song, "换上来的另一首，长得多");
        Assert.Contains("不一样了，没有入库", await CommitAsync(await LoadAsync(path)));
        File.WriteAllText(song, "作品，第一张");
        File.SetLastWriteTimeUtc(song, modified);
        MoveFolder(path, renamed);
        await ScanAllAsync();
        Assert.Equal([$"{Path.GetFileName(renamed)} = 我改过的"], await WorksAsync());
        Assert.Contains("没有入库", await CommitAsync(await LoadAsync(renamed)));
    }

    /// <summary>
    /// 同上，改名之后编号也变了：FAT32 上编号是目录项的位置，长一点的名字要多占几个。这时只剩创建时间、大小和修改时间对得上，碰巧都一样的另一首也是这样，不能凭这些就把用户改过的资料换到它上面。
    /// 改过的候选留在原来的名字上，一点没有丢，新的名字另外登记。名字改了回来就又接上了，入库之前还是要核对。编号没有变的照样跟过去。
    /// </summary>
    /// <param name="identities">没有给的用磁盘自己的，storage-check 会在 NTFS、FAT32 和 exFAT 上各跑一遍，跟不跟看实际给的编号。</param>
    [Theory]
    [InlineData("")]
    [InlineData("renumbered files")]
    public async Task DoubtedSongRenamedToALongerName_FollowsOnlyWhenItsNumberStayed(string identities)
    {
        if (identities.Length > 0) Mount(identities);
        var (song, renamed) = (Write(At("A.mp3"), "作品，第一张"), At("改了名字.mp3"));
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (query, _) => Task.FromResult(query.FileName.Contains("说明") ? null : Answer("matched"));
        await IdentifyAsync(song, isScan: true);
        await EditAsync("A", "我改过的");
        var away = ReplaceWithLookAlike(song);
        File.WriteAllText(song, "换上来的另一首，长得多");
        Assert.Contains("不一样了，没有入库", await CommitAsync(await LoadAsync(song)));
        File.Move(away, song, overwrite: true);
        MoveFolder(song, renamed);
        var (before, after) = (SeenFile.ReadIdentity((await ReadRowAsync(song)).FileKey), _storage.Inspect(renamed).Identity);
        output.WriteLine($"改名前后的标识：{before} → {after}");
        await ScanAllAsync();
        var hasFollowed = FileIdentity.IsSame(before, after);
        Assert.Equal(hasFollowed ? ["改了名字.mp3 = 我改过的"] : ["A.mp3 = 我改过的", "改了名字.mp3 = A"], await WorksAsync());
        if (identities.Length > 0) Assert.False(hasFollowed);
        if (!hasFollowed) MoveFolder(renamed, song);
        var result = await CommitAsync(await LoadAsync(hasFollowed ? renamed : song));
        if (identities.Length == 0 && CanProve) Assert.Null(result); // 标识证明得了就是它，整个又放了回来
        else Assert.Contains("没有入库", result);
    }

    /// <summary>同上，监视收到了改名的通知；改名的是放着它的架子；网络盘重新挂载之后才改的名。</summary>
    [Theory]
    [InlineData("noticed", "none")]
    [InlineData("noticed", "reused name")]
    [InlineData("noticed shelf", "none")]
    [InlineData("noticed shelf", "renumbered folders")]
    [InlineData("remounted", "number")]
    [InlineData("remounted", "creation time")]
    public async Task DoubtedCandidate_FollowsEveryOtherWayOfRenaming(string how, string identities)
    {
        if (!CanProve || how == "remounted" && !OperatingSystem.IsLinux()) return; // 别的系统上，编号变了的是另一个文件
        Mount(identities);
        var (path, renamed) = how == "noticed shelf" ? (At("架子", "专辑"), At("新架子", "专辑")) : (At("专辑"), At("改了名字"));
        var song = Write(Path.Combine(path, "01.mp3"), "作品，第一张");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (query, _) => Task.FromResult(query.FileName.Contains("说明") ? null : Answer("matched"));
        await Runner.ExecuteTaskAsync(await ScanOnceAsync(path, Path.GetDirectoryName(path)), null);
        await EditAsync("A", "我改过的");
        var away = ReplaceWithLookAlike(song);
        File.WriteAllText(song, "换上来的另一首，长得多");
        Assert.Contains("不一样了，没有入库", await CommitAsync(await LoadAsync(path)));
        File.Move(away, song, overwrite: true);
        var (from, to) = how == "noticed shelf" ? (Path.GetDirectoryName(path)!, Path.GetDirectoryName(renamed)!) : (path, renamed);
        if (how != "remounted") await RenameAndFollowAsync(from, to);
        else
        {
            Mount(identities, again: true);
            MoveFolder(from, to);
            await Monitor.AlignAsync(Folder, again: true, default);
        }
        Assert.Equal([$"{Path.GetRelativePath(Folder, renamed).Replace('\\', '/')} = 我改过的"], (await RowsAsync()).Where(row => row.Contains("我改过的")));
    }

    /// <summary>监视正要把候选对到新的名字上，另一个窗口里刚好拦下来、把换过一次的事记到了它上面。改名的通知只有这一次，不能因此留在原来的名字上，记下的也不能丢。</summary>
    [Theory]
    [InlineData("none")]
    [InlineData("")]
    public async Task RefusalRecordedWhileARenameIsFollowed_LosesNeither(string identities)
    {
        if (identities.Length > 0) Mount(identities);
        else if (!CanProve) return;
        var (song, renamed) = (Write(At("A.mp3"), "作品"), At("改了名字.mp3"));
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", song);
        _beforeWriting = () => Use<PendingIdentificationService>().RunAsync(async s => { await s.DistrustAsync(draft.Source, found: null); return true; });
        await RenameAndFollowAsync(song, renamed);
        Assert.Equal(["改了名字.mp3 = A"], await RowsAsync());
        Assert.True(SeenFile.HasToBeWhole(await Use<MediaDbContext>().RunAsync(db => db.MediaSources.Where(s => s.FullPath == renamed).Select(s => s.FileKey).SingleAsync())));
    }

    /// <summary>专辑等着入库，换成了另一张、点入库拦了下来，整张又放了回来。</summary>
    /// <returns>放回来之后的专辑，和拦下来的那一份。</returns>
    private async Task<(string Album, MediaDraft Draft)> RefuseOnceAsync()
    {
        var album = At("专辑");
        WriteAlbum(album);
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", album);
        var away = await RefillWithLookAlikesAsync(album);
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        PutBack(album, away);
        return (album, draft);
    }
}
