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
/// 文件在识别之后换过，用户看着换上来的那一个点了“还是这部作品”。他点头的只是那一份，之后又变过的都要再核对一次，早一步晚一步变的、刷新了页面之后都一样。一点没有变的不用再问。
/// </summary>
public sealed partial class OneRecordTests
{
    private const string Longest = "01，最长的一首.mp3";
    private static readonly string[] Others = ["02.mp3", "03.mp3"];

    private static void WriteAlbum(string album) { foreach (var name in Others.Prepend(Longest)) Write(Path.Combine(album, name), $"{name}，第一张"); }

    private string AcceptedAt(string name) => $"{Folder}-核对过的 {name}";

    /// <summary>用户核对过的那几首挪走，换成名字、长度和时间都一样的另外几首。</summary>
    /// <param name="names">哪几首，不给时是最长的那一首之外的。</param>
    /// <param name="content">换成哪一张里的。</param>
    private void ReplaceAccepted(string album, string[]? names = null, string content = "第三张")
    {
        foreach (var name in names ?? Others)
        {
            var song = Path.Combine(album, name);
            File.Move(song, AcceptedAt(name));
            Thread.Sleep(20); // 创建时间没有那么细，再快的话标识说不清是不是同一个
            File.SetLastWriteTimeUtc(Write(song, File.ReadAllText(AcceptedAt(name)).Replace("第一张", content).Replace("第二张", content)), File.GetLastWriteTimeUtc(AcceptedAt(name)));
        }
    }

    /// <summary>Samba 没有真正的创建时间，播放一次，报出来的就变成了修改时间。</summary>
    private void Play(string song, params string[] places)
    {
        var modified = File.GetLastWriteTimeUtc(song) - DateTime.UnixEpoch;
        _storage.Alter = (path, found) => places.Contains(path) && found.Identity?.Split(':', 4) is [var system, var device, var index, _]
            ? found with { Identity = $"{system}:{device}:{index}:{(long)modified.TotalSeconds:x}:{modified.Ticks % TimeSpan.TicksPerSecond * 100:x}" } : found;
    }

    /// <summary>存储这时列不出里面有什么。</summary>
    private static MediaSource ListNothing(MediaSource source)
    {
        source.Content = new SourceContent(0, new Dictionary<TopCategory, int>()) { IsPartial = true };
        return source;
    }

    /// <summary>编号和各有几个收藏。</summary>
    private Task<(int Id, int Favorites)[]> FavoritesAsync() => Use<MediaDbContext>().RunAsync(async db => (await db.Medias.Include(m => m.Favorites).ToListAsync()).Select(m => (m.Id, m.Favorites.Count)).ToArray());

    /// <summary>
    /// 用户核对过换上来的第二首，还没有入库又换了一次，大小和时间正好和识别时的那一首一样。FAT 和 exFAT 上空出来的编号、创建时间会给新放进来的用，标识一样也说明不了是原来的放了回来。
    /// </summary>
    /// <param name="then">third 是第三首，后台识别的没有取过样本，分不清它是不是识别时的那一首。first 是原来的放了回来，用户点的识别取过样本，认得出来。second 是没有再换过。</param>
    [Theory]
    [InlineData("third", false)]
    [InlineData("third", true)]
    [InlineData("first", false)]
    [InlineData("first", true)]
    [InlineData("second", false)]
    [InlineData("second", true)]
    public async Task AcceptedFileReplacedByOneWithTheNumberOfTheFirst_HasToBeCheckedAgain(string then, bool isFolder)
    {
        Mount("reused place");
        var path = isFolder ? At("专辑") : At("A.mp3");
        var song = Write(isFolder ? At("专辑", "01.mp3") : path, "作品");
        Write(At("说明.txt"), "这里还有别的");
        var modified = File.GetLastWriteTimeUtc(song);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        await IdentifyAsync(path, isScan: then != "first");
        var draft = await LoadAsync(path);
        Assert.Equal(then == "first", SeenFile.ReadSample(draft.Source.FileKey) != null);
        Write(song, "换上来的另一首，长得多");
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        if (then != "second") File.SetLastWriteTimeUtc(Write(song, then == "first" ? "作品" : "别的"), modified);
        if (then == "third")
        {
            draft.IsFileAccepted = true;
            Assert.Contains("你核对之后", await CommitAsync(draft));
            Assert.Equal(0, await CountMediasAsync());
            Assert.Equal([$"{Path.GetFileName(path)} = A"], await RowsAsync());
        }
        draft.IsFileAccepted = true;
        Assert.Null(await CommitAsync(draft));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>用户核对过换上来的第二张，之后只有最长的那一首换回了识别时的那一张的。这样一张他没有见过，识别的时候也不是这样。整张都放了回来的才不用再问。</summary>
    /// <param name="what">before 是写之前换的，不用等写进去就看得出来，writing 是正要写的那一下。whole 是整张都放了回来，whole, changed 是整张放了回来、正要写的那一下别的几首又换过了。</param>
    [Theory]
    [InlineData("before")]
    [InlineData("writing")]
    [InlineData("whole")]
    [InlineData("whole, changed")]
    public async Task AlbumWithOnlyTheLongestSongOfTheFirst_HasToBeCheckedAgain(string what)
    {
        if (!CanProve) return;
        var album = At("专辑");
        WriteAlbum(album);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", album);
        var away = await RefillWithLookAlikesAsync(album);
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        if (what.StartsWith("whole")) PutBack(album, away);
        else if (what == "before") PutLongestBack();
        if (what is "writing" or "whole, changed") _beforeWriting = () =>
        {
            if (what == "writing") PutLongestBack();
            else ReplaceAccepted(album);
            return Task.CompletedTask;
        };
        draft.IsFileAccepted = true;
        var result = await CommitAsync(draft);
        if (what == "whole") Assert.Null(result);
        else Assert.Contains(what == "before" ? "你核对之后" : "没有入库", result);
        Assert.Equal(what == "whole" ? 1 : 0, await CountMediasAsync());

        void PutLongestBack() => File.Move(Path.Combine(away, Longest), Path.Combine(album, Longest), overwrite: true);
    }

    /// <summary>用户核对过换上来的这一首，又在原处改写成了别的，标识说还是那一个文件，内容已经不是他听过的那一首了。写进库里之前改的、正要写的那一下才改的，都要他再核对一次，刷新了页面、换成批量入库也一样。</summary>
    /// <param name="how">form 是手动添加的表单。</param>
    /// <param name="when">locked 是正要写的那一下改的，还没能退回去，再点一次才退回去的。</param>
    [Theory]
    [InlineData("list", "before")]
    [InlineData("list", "writing")]
    [InlineData("dialog", "writing")]
    [InlineData("form", "writing")]
    [InlineData("list", "writing", true)]
    [InlineData("list", "locked")]
    public async Task AcceptedFileRewrittenInPlace_HasToBeCheckedAgain(string how, string when, bool isOnNetwork = false)
    {
        if (!CanProve) return;
        _storage.IsOnNetwork = isOnNetwork;
        var song = Write(At("A.mp3"), "作品");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var form = how == "form" ? await Use<FilesService>().RunAsync(s => s.BeginManualAddAsync(song)) : null;
        var draft = form == null ? await OpenAsync(how, song) : null;
        ReplaceWithLookAlike(song);
        Assert.Contains("不一样了，没有入库", await SubmitAsync());
        var before = FileIdentity.Read(song);
        if (when == "before") Write(song, "在原处改写成了又一首");
        else _beforeWriting = () =>
        {
            Write(song, "在原处改写成了又一首");
            if (when == "locked") _beforeWriting = () => throw DatabaseIsLocked();
            return Task.CompletedTask;
        };
        if (when == "locked") Assert.Contains("已经入库了，可是", await SubmitAsync());
        Assert.Contains("没有入库", await SubmitAsync());
        Assert.Equal(before, FileIdentity.Read(song));
        Assert.Equal(["A.mp3 = A"], await RowsAsync());
        Assert.Contains("不一样了，没有入库", await CommitAsync(await LoadAsync(song)));
        Assert.Contains("不一样了，没有入库", await CommitAsync(await LoadAsync(song), "batch"));
        Assert.Equal(0, await CountMediasAsync());
        Assert.Null(await SubmitAsync());
        Assert.Equal(1, await CountMediasAsync());

        async Task<string?> SubmitAsync()
        {
            if (draft != null) draft.IsFileAccepted = true;
            else await Task.Delay(1100);
            return await CommitAsync(draft ?? form!.CreateDraft("A", TopCategory.Audio));
        }
    }

    /// <summary>正要写的那一下换成了另一首，退回去之前用户核对过的那一首又放了回来，自己再入一次。这一次正要写的时候在原处改写了，一样要他再核对。</summary>
    [Fact]
    public async Task AcceptedFileRewrittenWhileItIsWrittenAgain_HasToBeCheckedAgain()
    {
        if (!CanProve) return;
        var (song, steps) = (Write(At("A.mp3"), "作品"), 0);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", song);
        ReplaceWithLookAlike(song);
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        Then(() =>
        {
            File.Move(song, AcceptedAt("A.mp3"));
            Write(song, "又换上来的一首，长得多");
            Then(() =>
            {
                File.Move(AcceptedAt("A.mp3"), song, overwrite: true);
                Then(() => Write(song, "在原处改写成了又一首"));
            });
        });
        draft.IsFileAccepted = true;
        Assert.Contains("没有入库", await CommitAsync(draft));
        Assert.Equal((3, 0), (steps, await CountMediasAsync()));

        void Then(Action act) => _beforeWriting = () => { steps++; act(); return Task.CompletedTask; };
    }

    /// <summary>
    /// 用户核对过换上来的这一张专辑，正要写进库里的那一下，除了最长的那一首，别的又都换过了，名字、长度和时间都一样。和早一步换掉的一样不入库，说明刚出来就点的第二下、刷新了页面之后也一样，要他再核对一次。
    /// </summary>
    /// <param name="what">
    /// songs 是换了别的几首，longest 是只换了最长的那一首、别的加起来占了大半，locked 是还没能退回去，再点一次才退回去的。renamed 是整张改了名、原来的名字上又放进来另一张，没有动过里面的跟过去就行。
    /// returned 是看出来换过之后马上又放了回来，cover 是只放进来一张封面，都不用再核对。
    /// </param>
    /// <param name="identities">none 是存储不提供标识，换上来的那几首长一些才看得出来。network 是网络盘，标识自己可能会变，编号和创建时间都变了的才是另一个。same time 是本机的磁盘上，几首都是同时拷过来的，创建时间一点不差，编号不一样就是另一个。</param>
    [Theory]
    [InlineData("list", "songs")]
    [InlineData("dialog", "songs")]
    [InlineData("form", "songs")]
    [InlineData("list", "songs", "none")]
    [InlineData("list", "songs", "network")]
    [InlineData("list", "songs", "same time")]
    [InlineData("list", "songs, locked")]
    [InlineData("form", "songs, locked")]
    [InlineData("list", "songs, renamed")]
    [InlineData("list", "songs, longest")]
    [InlineData("list", "renamed")]
    [InlineData("dialog", "renamed")]
    [InlineData("list", "returned")]
    [InlineData("dialog", "returned")]
    [InlineData("list", "returned", "none")]
    [InlineData("list", "cover")]
    [InlineData("dialog", "cover")]
    [InlineData("list", "cover", "none")]
    public async Task AlbumWhoseOtherSongsAreReplacedWhileItIsWritten_HasToBeCheckedAgain(string how, string what, string identities = "")
    {
        if (identities == "none") Mount(identities);
        else if (!CanProve) return;
        _storage.IsOnNetwork = identities == "network";
        if (identities == "same time") UseOneCreationTime();
        var album = At("专辑");
        WriteAlbum(album);
        if (what.EndsWith("longest")) foreach (var name in new[] { "04.mp3", "05.mp3" }) Write(Path.Combine(album, name), $"{name}，第一张");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var form = how == "form" ? await Use<FilesService>().RunAsync(s => s.BeginManualAddAsync(album)) : null;
        var draft = form == null ? await OpenAsync(how, album) : null;
        await RefillWithLookAlikesAsync(album);
        Assert.Contains("不一样了，没有入库", await SubmitAsync(isAccepted: false));
        _beforeWriting = () =>
        {
            if (what == "cover") Write(Path.Combine(album, "封面.jpg"), "封面");
            else if (what != "renamed") ReplaceAccepted(album, what.EndsWith("longest") ? [Longest] : null, identities == "none" ? "第三张，长一些" : "第三张");
            if (what == "returned") _beforeWriting = () =>
            {
                foreach (var name in Others) File.Move(AcceptedAt(name), Path.Combine(album, name), overwrite: true);
                return Task.CompletedTask;
            };
            else if (what.EndsWith("locked")) _beforeWriting = () => throw DatabaseIsLocked();
            else if (what.EndsWith("renamed"))
            {
                MoveFolder(album, At("B"));
                Write(Path.Combine(album, Longest), "后来放进来的另一张");
            }
            return Task.CompletedTask;
        };
        if (!what.StartsWith("songs")) Assert.Null(await SubmitAsync(isAccepted: true));
        else
        {
            var result = await SubmitAsync(isAccepted: true);
            if (what.EndsWith("locked"))
            {
                Assert.Contains("已经入库了，可是", result);
                result = await SubmitAsync(isAccepted: false);
            }
            Assert.Contains("没有入库", result);
            Assert.Equal(0, await CountMediasAsync());
            Assert.Equal(["专辑 = A"], await RowsAsync());
            Assert.Contains("没有入库", await SubmitAsync(isAccepted: false));
            Assert.Contains("和你核对时不一样了，没有入库", await CommitAsync(await LoadAsync(album)));
            Assert.Equal(0, await CountMediasAsync());
            Assert.Null(await SubmitAsync(isAccepted: true));
        }
        Assert.Equal([what == "renamed" ? "B = A" : "专辑 = A"], await RowsAsync());
        Assert.Equal(1, await CountMediasAsync());

        // 表单每点一次都是新的一份草稿，说明出来一会儿之后再点才算核对过
        async Task<string?> SubmitAsync(bool isAccepted)
        {
            if (draft != null) draft.IsFileAccepted = isAccepted;
            else if (isAccepted) await Task.Delay(1100);
            try { return await CommitAsync(draft ?? form!.CreateDraft("A", TopCategory.Audio)); }
            catch (MediaConflictException ex) { return ex.Message; }
        }
    }

    /// <summary>用户核对过的那一张，正要写进库里的那一下整张换掉了，退回来了。之后只有最长的那一首放了回来，刷新页面再入库还是要他核对：别的几首他没有见过。</summary>
    [Theory]
    [InlineData("")]
    [InlineData("none")]
    public async Task AcceptedAlbumWithOnlyItsLongestSongBack_HasToBeCheckedAgainOnceItIsReloaded(string identities)
    {
        if (identities.Length > 0) Mount(identities);
        else if (!CanProve) return;
        var album = At("专辑");
        WriteAlbum(album);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", album);
        await RefillWithLookAlikesAsync(album);
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        _beforeWriting = () => { ReplaceAccepted(album, [Longest, .. Others], "第三张，长一些"); return Task.CompletedTask; };
        draft.IsFileAccepted = true;
        Assert.Contains("没有入库", await CommitAsync(draft));
        File.Move(AcceptedAt(Longest), Path.Combine(album, Longest), overwrite: true);
        Assert.Contains("和你核对时不一样了，没有入库", await CommitAsync(await LoadAsync(album)));
        foreach (var name in Others) File.Move(AcceptedAt(name), Path.Combine(album, name), overwrite: true);
        Assert.Null(await CommitAsync(await LoadAsync(album)));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>用户核对过换上来的那一个，正要写进库里的那一下读不了内容（别的程序占着），或者没能列全里面有什么，说不清还是不是它，先退回来。一点没有变的，读得了之后不用再核对，刷新了页面也一样。</summary>
    /// <param name="why">unlisted, moment 是只有一小会儿列不出来，等一下就好，直接入库。</param>
    [Theory]
    [InlineData("unlisted, moment", true, false)]
    [InlineData("in use", false, false)]
    [InlineData("in use", false, true)]
    [InlineData("in use", true, false)]
    [InlineData("in use", true, true)]
    [InlineData("unlisted", true, false)]
    [InlineData("unlisted", true, true)]
    public async Task AcceptedOneThatCannotBeReadWhileItIsWritten_IsImportedOnceItCan(string why, bool isFolder, bool isReloaded)
    {
        if (why == "in use") Mount("none");
        else if (!CanProve) return;
        var (path, busy) = (isFolder ? At("专辑") : At("A.mp3"), default(FileStream));
        var song = Write(isFolder ? At("专辑", "01.mp3") : path, "作品");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", path);
        ReplaceWithLookAlike(song);
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        _beforeWriting = () =>
        {
            if (why == "in use") busy = Hold(song);
            else _storage.AlterListing = ListNothing;
            if (why.EndsWith("moment")) _ = Task.Delay(300).ContinueWith(_ => _storage.AlterListing = null);
            return Task.CompletedTask;
        };
        draft.IsFileAccepted = true;
        if (why.EndsWith("moment"))
        {
            Assert.Null(await CommitAsync(draft));
            Assert.Equal(1, await CountMediasAsync());
            return;
        }
        Assert.Contains("内容读不到了", await CommitAsync(draft));
        Assert.Equal(0, await CountMediasAsync());
        busy?.Dispose();
        _storage.AlterListing = null;
        draft.IsFileAccepted = false;
        Assert.Null(await CommitAsync(isReloaded ? await LoadAsync(path) : draft));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>
    /// 网络盘重新接上之后文件的编号变了，内容没有变。用户点头之后正要写进库里的那一下别的程序占着它，读不了内容。和最后一次核对时的标识一样，直接入库。
    /// 那一下又重新接上过一次的，标识对不上、看不出来的说读不到，不说换成了另一个，读得了之后不用再核对。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AcceptedOneInUseAfterTheDriveWasRemounted_IsNotReportedAsReplaced(bool isFolder, bool isAgain = false)
    {
        if (!CanProve || IsMac || OperatingSystem.IsWindows()) return; // 那两种系统上编号变了就是另一个文件
        _storage.IsOnNetwork = true;
        var (path, busy) = (isFolder ? At("专辑") : At("A.mp3"), default(FileStream));
        var song = Write(isFolder ? At("专辑", "01.mp3") : path, "作品");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", path);
        ReplaceWithLookAlike(song);
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        ForgetIdentities("number");
        _beforeWriting = () =>
        {
            busy = Hold(song);
            if (isAgain) _storage.Alter = (_, found) => found.Identity is { } identity ? found with { Identity = Shift(identity, TimeSpan.Zero, "e" + identity.Split(':')[2]) } : found;
            return Task.CompletedTask;
        };
        draft.IsFileAccepted = true;
        var result = await CommitAsync(draft);
        busy!.Dispose();
        if (!isAgain) Assert.Null(result);
        else
        {
            Assert.Contains("内容读不到了", result);
            Assert.Null(await CommitAsync(draft));
        }
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>
    /// 入库的那一下换成了另一首，退回来的候选记着换过。用户照现在的这一首重新识别、填好了，标识证明得了就是它，正被别的程序占着、读不了内容也不影响：以前记着的已经不算数，不用去和它比内容。
    /// </summary>
    [Theory]
    [InlineData("dialog")]
    [InlineData("form")]
    public async Task ReplacedFileIdentifiedAgain_IsImportedWhileItIsInUse(string how)
    {
        if (!CanProve) return;
        var song = Write(At("A.mp3"), "作品");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        await IdentifyAsync(song);
        _beforeWriting = () => { ReplaceWithLookAlike(song); return Task.CompletedTask; };
        Assert.Contains("换成了另一个，没有入库", await CommitAsync(await LoadAsync(song)));
        using (Hold(song)) Assert.Null(await CommitAsync(await OpenAsync(how, song)));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>用户核对之后里面一点没有变，只是存储给的标识变了，不用再问一次。</summary>
    /// <param name="what">none 是说明的时候没有给标识，partly 是只有最长的那一首的没有读到，之后都有了。played 是网络盘上说明的时候正被别的程序占着，没能取到样本，之后又播放了一次。</param>
    [Theory]
    [InlineData("none")]
    [InlineData("partly")]
    [InlineData("played")]
    public async Task AcceptedOneWhoseIdentitiesChange_IsImportedWithoutAskingAgain(string what)
    {
        if (!CanProve || what == "played" && OperatingSystem.IsWindows()) return;
        var (album, longest) = (At("专辑"), At("专辑", Longest));
        WriteAlbum(album);
        _storage.IsOnNetwork = what == "played";
        if (what == "none") Mount("none");
        else if (what == "partly") _storage.Alter = (place, found) => place == longest ? found with { Identity = null } : found;
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", album);
        await RefillWithLookAlikesAsync(album);
        if (what == "played") Write(longest, "换上来的第二张里的，更长的一首"); // 长短不一样，不用读内容也看得出换过
        using (what == "played" ? Hold(longest) : null) Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        if (what == "played") Play(longest, longest, album);
        else _storage.Alter = null;
        draft.IsFileAccepted = true;
        Assert.Null(await CommitAsync(draft));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>网络盘上，用户看过说明之后放了最长的那一首听了听，它和文件夹报出来的创建时间都变了。点头之后正要写的那一下别的几首换过了，要照他核对时看到的比：库里记的已经跟着换成了现在的标识，别的几首各是哪个文件看不出来了。</summary>
    [Fact]
    public async Task OtherSongsReplacedAfterTheLongestWasPlayed_HaveToBeCheckedAgain()
    {
        if (!CanProve || OperatingSystem.IsWindows()) return;
        _storage.IsOnNetwork = true;
        var album = At("专辑");
        WriteAlbum(album);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", album);
        await RefillWithLookAlikesAsync(album);
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        Play(At("专辑", Longest), At("专辑", Longest), album);
        _beforeWriting = () => { ReplaceAccepted(album); return Task.CompletedTask; };
        draft.IsFileAccepted = true;
        Assert.Contains("没有入库", await CommitAsync(draft));
        Assert.Equal(0, await CountMediasAsync());
    }

    /// <summary>核对过又换过的专辑退回来之后改了名，候选跟着监视的通知过去，入库之前还是要核对。</summary>
    [Fact]
    public async Task AlbumThatHasToBeCheckedAgain_StillFollowsWhenItIsRenamed()
    {
        if (!CanProve) return;
        var album = At("专辑");
        WriteAlbum(album);
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", album);
        await RefillWithLookAlikesAsync(album);
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        _beforeWriting = () => { ReplaceAccepted(album); return Task.CompletedTask; };
        draft.IsFileAccepted = true;
        Assert.Contains("没有入库", await CommitAsync(draft));
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        MoveFolder(album, At("X"));
        await UntilRowsAsync("X = A");
        await Monitor.StopAsync(Folder);
        Assert.Contains("不一样了，没有入库", await CommitAsync(await LoadAsync(At("X"))));
    }

    /// <summary>用户核对的时候还没有拷完，正要写进库里的那一下又写进来一些，退回来了。监视之后看到写完了，也不能替他把记着的换成写完之后的，他看着的只是一半。</summary>
    [Fact]
    public async Task AcceptedFileThatWasStillBeingCopied_HasToBeCheckedAgainOnceItIsComplete()
    {
        if (!CanProve) return;
        var song = Write(At("A.mp3"), "作品");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", song);
        ReplaceWithLookAlike(song);
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        _beforeWriting = () => { WriteMore(song, "，接着往后写"); return Task.CompletedTask; };
        draft.IsFileAccepted = true;
        Assert.Contains("没有入库", await CommitAsync(draft));
        Assert.True(await Use<SourceService>().RunAsync(s => s.RefreshSeenAsync(song, default)));
        Assert.Contains("不一样了，没有入库", await CommitAsync(await LoadAsync(song)));
        Assert.Equal(0, await CountMediasAsync());
    }

    /// <summary>说明过专辑换掉了，用户看着换上来的这一张改选了另一部作品，也是核对过它。正要写进库里的那一下别的几首又换过了，一样不入库，刷新了页面也要他再核对一次。</summary>
    [Fact]
    public async Task AlbumReplacedAfterAnotherWorkWasChosenForIt_HasToBeCheckedAgain()
    {
        if (!CanProve) return;
        var album = At("专辑");
        WriteAlbum(album);
        Website.RespondAsync = (query, _) => Task.FromResult<WorkMetadata?>(query.ExternalId == "2" ? AudioWork("第二部", "2") : AudioWork("A", "1"));
        var review = await OpenDialogAsync(await OpenAsync("dialog", album));
        await RefillWithLookAlikesAsync(album);
        Assert.False(await SubmitDialogAsync(review));
        await review.ChooseAsync(new WorkCandidate(review.Selected!.Site, "2", "第二部", null, 0));
        Assert.Equal((null, "第二部"), (review.Error, review.Title));
        _beforeWriting = () => { ReplaceAccepted(album); return Task.CompletedTask; };
        Assert.False(await SubmitDialogAsync(review));
        Assert.Contains("没有入库", review.Error);
        Assert.Contains("不一样了，没有入库", await CommitAsync(await LoadAsync(album)));
        Assert.Equal(["专辑 = 第二部"], await RowsAsync());
        Assert.Equal(0, await CountMediasAsync());
        await Task.Delay(1100);
        Assert.True(await SubmitDialogAsync(review), review.Error);
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>
    /// 库里原来的那张专辑挪到了这里，里面的歌都换过了，用户核对之后说还是它。之后别的几首又换了，写之前换的、记录正要跟过来的那一下换的，都不跟过来，收藏还在原来的那一部上，这里的留成候选请他再核对。
    /// </summary>
    /// <param name="what">
    /// 识别时记下的和说明时看到的是同一张，记的文字却不一样，不能当成识别时的又放了回来：cover 是这期间放进来过一张封面，一共多大不一样了；scan 是网络盘上后台识别的，没有取样本；beside 是没有真正创建时间的 Samba 上，旁边放进来过别的，外面那个文件夹报出来的创建时间变了。为空时一字不差。
    /// </param>
    [Theory]
    [InlineData("", false)]
    [InlineData("", true)]
    [InlineData("cover", false)]
    [InlineData("cover", true)]
    [InlineData("scan", false)]
    [InlineData("scan", true)]
    [InlineData("beside", false)]
    [InlineData("beside", true)]
    public async Task FormerAlbumWhoseSongsAreReplacedOnceItWasAccepted_HasToBeCheckedAgain(string what, bool isWriting)
    {
        if (!CanProve) return;
        var (album, moved, isLater) = (At("A"), At("B"), false);
        _storage.IsOnNetwork = what is "scan" or "beside";
        if (what == "beside") _storage.Alter = (path, found) => path == Folder && isLater && found.Identity is { } identity ? found with { Identity = Shift(identity, TimeSpan.FromMinutes(-5)) } : found;
        WriteAlbum(album);
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(Linked("A"));
        await IdentifyAsync(album, isScan: what == "scan", isImported: true); // 旁边有用户刚点过的，后台也会取样本
        await FavoriteAllAsync();
        MoveFolder(album, moved);
        foreach (var name in Others.Prepend(Longest))
        {
            File.Move(Path.Combine(moved, name), $"{Folder}-原来的 {name}");
            Write(Path.Combine(moved, name), $"{name}，第二张，长一些");
        }
        if (what == "scan") await IdentifyAsync(moved, isScan: true);
        var draft = what == "scan" ? await LoadAsync(moved) : await OpenAsync("dialog", moved);
        isLater = true;
        if (what == "cover") Write(Path.Combine(moved, "封面.jpg"), "封面");
        Assert.Contains("库里的“A”移到了这里，但是", await CommitAsync(draft));
        if (isWriting) _beforeWriting = () => { ReplaceAccepted(moved); return Task.CompletedTask; };
        else ReplaceAccepted(moved);
        draft.IsFileAccepted = true;
        Assert.Contains("没有入库", await CommitAsync(draft));
        Assert.Contains("A = A", await RowsAsync());
        if (isWriting) Assert.Contains("没有入库", await CommitAsync(await LoadAsync(moved)));
        draft.IsFileAccepted = true;
        Assert.Null(await CommitAsync(draft));
        Assert.Equal(["B = A"], await RowsAsync());
        Assert.Equal([(1, 1)], await FavoritesAsync());
    }

    /// <summary>同上，记录正要跟过来的那一下没能列全里面有什么，先放回了原来的位置上。用户已经核对过，一点没有变的，读得了之后不用再问，刷新了页面也直接跟过来。</summary>
    [Fact]
    public async Task FormerAlbumThatCannotBeReadWhileItFollows_FollowsOnceItCan()
    {
        if (!CanProve) return;
        var (album, moved) = (At("A"), At("B"));
        WriteAlbum(album);
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(Linked("A"));
        await IdentifyAsync(album, isImported: true);
        await FavoriteAllAsync();
        MoveFolder(album, moved);
        await RefillWithLookAlikesAsync(moved);
        var draft = await OpenAsync("dialog", moved);
        Assert.Contains("库里的“A”移到了这里，但是", await CommitAsync(draft));
        _beforeWriting = () => { _storage.AlterListing = ListNothing; return Task.CompletedTask; };
        draft.IsFileAccepted = true;
        Assert.Contains("没有入库", await CommitAsync(draft));
        Assert.Equal(["A = A", "B = A"], await RowsAsync());
        _storage.AlterListing = null;
        Assert.Null(await CommitAsync(await LoadAsync(moved)));
        Assert.Equal(["B = A"], await RowsAsync());
        Assert.Equal([(1, 1)], await FavoritesAsync());
    }

    /// <summary>说明过这里的和识别时不一样了，用户点了头，识别时的那一张又放了回来，不用再问还是不是它。可是它和库里原来的那一部也不一样，这件事还没有说过，收藏不能不说一声就跟过去。</summary>
    [Fact]
    public async Task IdentifiedAlbumThatIsBack_IsNotTakenForTheFormerOneWithoutTelling()
    {
        if (!CanProve) return;
        var (album, moved) = (At("A"), At("B"));
        WriteAlbum(album);
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(Linked("A"));
        await IdentifyAsync(album, isImported: true);
        MoveFolder(album, moved);
        await RefillWithLookAlikesAsync(moved);
        var draft = await OpenAsync("dialog", moved);
        foreach (var name in Others.Prepend(Longest)) File.Move(Path.Combine(moved, name), AcceptedAt(name));
        Write(Path.Combine(moved, Longest), "完全不同的一首，长得多，长得多");
        Assert.Contains("识别时不一样了", await CommitAsync(draft));
        foreach (var name in Others.Prepend(Longest)) File.Move(AcceptedAt(name), Path.Combine(moved, name), overwrite: true);
        draft.IsFileAccepted = true;
        Assert.Contains("库里的“A”移到了这里，但是", await CommitAsync(draft));
        Assert.Equal(["A = A"], await RowsAsync());
    }

    /// <summary>
    /// 点头的时候在这里的是第三张，核对库里原来的位置时等了一会儿，识别时的那一张这时放了回来。一开始看到的和要入库的不是同一张，和库里原来那一部的关系要照最后的这一张看，不能照第三张作的决定跟过去。一直没有变的照常跟过来。
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IdentifiedAlbumThatIsBackWhileTheFormerPlaceIsChecked_IsNotTakenForTheFormerOne(bool isBack)
    {
        if (!CanProve) return;
        var (album, moved) = (At("A"), At("B"));
        WriteAlbum(album);
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(Linked("A"));
        await IdentifyAsync(album, isImported: true);
        await FavoriteAllAsync();
        MoveFolder(album, moved);
        await RefillWithLookAlikesAsync(moved);
        var draft = await OpenAsync("dialog", moved);
        foreach (var name in Others.Prepend(Longest)) File.Move(Path.Combine(moved, name), AcceptedAt(name));
        Write(Path.Combine(moved, Longest), "完全不同的一首，长得多，长得多");
        Assert.Contains("识别时不一样了", await CommitAsync(draft));
        draft.IsFileAccepted = true;
        var look = _storage.PauseAt(album);
        var committing = Task.Run(() => CommitAsync(draft));
        await look.Reached;
        if (isBack) foreach (var name in Others.Prepend(Longest)) File.Move(AcceptedAt(name), Path.Combine(moved, name), overwrite: true);
        look.Continue();
        var result = await committing;
        if (isBack)
        {
            Assert.Contains("库里的“A”移到了这里，但是", result);
            Assert.Equal(["A = A"], await RowsAsync());
            draft.IsFileAccepted = true;
            result = await CommitAsync(draft);
        }
        Assert.Null(result);
        Assert.Equal(["B = A"], await RowsAsync());
        Assert.Equal([(1, 1)], await FavoritesAsync());
    }

    /// <summary>
    /// 同上，编号就是位置的存储上，库里原来的是只有一首歌的专辑，播放器选在外面。那一首拿了出来，成了单个文件，和专辑没有办法再比，靠的是当时看出来它就是那一首。点头的时候在这里的确实是，核对原来的位置时又在原处改写成了识别时的那一首，编号没有变，却不是库里的那一首了。
    /// </summary>
    [Fact]
    public async Task OnlySongRewrittenWhileTheFormerPlaceIsChecked_DoesNotTakeTheRecord()
    {
        _storage.Alter = (path, found) => found with { Identity = found.Identity == null ? null : $"win:1:{(Path.GetExtension(path) switch { ".mp3" => 2, ".exe" => 5, _ => path == Folder ? 3 : 4 })}:1dc0a7b20000000" };
        var (album, song, player) = (At("A"), At("B.mp3"), Write(At("播放器.exe"), "播放器"));
        var inside = Write(Path.Combine(album, "01.mp3"), "库里原来的");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(Linked("A"));
        await IdentifyAsync(album, isImported: true);
        await FavoriteAllAsync();
        await ChooseAsync(1, player);
        var modified = File.GetLastWriteTimeUtc(inside);
        File.Move(inside, song);
        Directory.Delete(album);
        Write(song, "识别时的另一首，长一些");
        var identified = File.GetLastWriteTimeUtc(song);
        var draft = await OpenAsync("dialog", song);
        Rewrite("库里原来的", modified);
        Assert.Contains("识别时不一样了", await CommitAsync(draft));
        draft.IsFileAccepted = true;
        var look = _storage.PauseAt(album);
        var committing = Task.Run(() => CommitAsync(draft));
        await look.Reached;
        Rewrite("识别时的另一首，长一些", identified);
        look.Continue();
        Assert.Contains("没有入库", await committing);
        Assert.Equal(["A = A"], await RowsAsync());
        Rewrite("库里原来的", modified);
        draft.IsFileAccepted = true;
        Assert.Null(await CommitAsync(draft));
        Assert.Equal(["B.mp3 = A"], await RowsAsync());
        Assert.Equal([(1, 1)], await FavoritesAsync());

        void Rewrite(string content, DateTime time) => File.SetLastWriteTimeUtc(Write(song, content), time);
    }

    /// <summary>
    /// 库里原来的那张专辑挪了地方，里面换过几首，和原来的比大部分还在，不用问就能跟过来。这时剩下的也换掉了：和识别时比大部分还在，和库里原来的比一首都没有了。写之前换的、正要写的那一下才换的都要问，收藏不能不说一声就跟过去。
    /// </summary>
    /// <param name="isLongestFirst">识别之前换的是最长的那一首，后来换的是别的几首。不是的话反过来。</param>
    [Theory]
    [InlineData("before", false)]
    [InlineData("before", true)]
    [InlineData("writing", false)]
    [InlineData("writing", true)]
    public async Task FormerAlbumWithNothingOfItsOwnLeft_DoesNotFollowWithoutTelling(string when, bool isLongestFirst)
    {
        if (!CanProve) return;
        var (album, moved) = (At("A"), At("B"));
        foreach (var (name, size) in Others.Append(Longest).Zip([30, 30, 40])) Write(Path.Combine(album, name), $"{name}，第一张{new string('，', size)}");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(Linked("A"));
        await IdentifyAsync(album, isImported: true);
        await FavoriteAllAsync();
        MoveFolder(album, moved);
        var (first, then) = isLongestFirst ? ([Longest], Others) : (Others, new[] { Longest });
        ReplaceAccepted(moved, first, "第二张");
        await IdentifyAsync(moved);
        var draft = await LoadAsync(moved);
        if (when == "before") ReplaceAccepted(moved, then);
        else _beforeWriting = () => { ReplaceAccepted(moved, then); return Task.CompletedTask; };
        Assert.Contains("没有入库", await CommitAsync(draft));
        Assert.Contains("A = A", await WorksAsync());
        Assert.Equal([(1, 1)], await FavoritesAsync());
        Assert.Contains("库里的“A”移到了这里，但是", await CommitAsync(draft = await LoadAsync(moved)));
        draft.IsFileAccepted = true;
        Assert.Null(await CommitAsync(draft));
        Assert.Equal(["B = A"], await WorksAsync());
        Assert.Equal([(1, 1)], await FavoritesAsync());
    }

    /// <summary>
    /// 用户核对过的那一个，正要写进库里的那一下换成了另一个，存储又断开了。写进去之后再看的时候核实不了，不能当作已经入了库：退回来，接上之后换上来的要再核对，他核对过的放了回来、一直没有换过的直接入。
    /// </summary>
    /// <param name="how">怎样断开的：hang 是一直没有答复，hang inside 是列出里面有什么的时候没有答复，error 是报错，denied 是没有权限，unknown 是看不出那里有什么，gone 是只剩下空的挂载点。</param>
    [Theory]
    [InlineData("hang", false, true)]
    [InlineData("hang", true, true)]
    [InlineData("hang", true, false)]
    [InlineData("hang inside", true, true)]
    [InlineData("error", false, true)]
    [InlineData("error", true, false)]
    [InlineData("denied", true, true)]
    [InlineData("unknown", false, true)]
    [InlineData("gone", false, true)]
    [InlineData("gone", true, false)]
    public async Task AcceptedOneWhoseStorageIsLostWhileItIsWritten_GoesBackToPending(string how, bool isFolder, bool isReplaced)
    {
        if (!CanProve) return;
        var (path, away) = (isFolder ? At("专辑") : At("A.mp3"), Folder + "-断开的");
        var song = Write(isFolder ? At("专辑", "01.mp3") : path, "作品");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", path);
        ReplaceWithLookAlike(song);
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        using var answer = new ManualResetEventSlim();
        _beforeWriting = () =>
        {
            if (isReplaced) ReplaceAccepted(Path.GetDirectoryName(song)!, [Path.GetFileName(song)], "第三首");
            if (how == "hang") _storage.Hang(path);
            else if (how == "hang inside")
            {
                _storage.ListLimit = TimeSpan.FromSeconds(2);
                _storage.AlterListing = source => { answer.Wait(); return source; };
            }
            else if (how is "error" or "denied") _storage.Failing = at => at != path ? null : how == "error" ? new IOException("网络名不再可用。") : new UnauthorizedAccessException("没有权限。");
            else if (how == "unknown") _storage.Alter = (at, found) => at == path ? new FoundFile(PathState.Unknown, IsFolder: false, null) : found;
            else
            {
                MoveFolder(Folder, away);
                Directory.CreateDirectory(Folder);
            }
            return Task.CompletedTask;
        };
        draft.IsFileAccepted = true;
        Assert.Contains("没有入库", await CommitAsync(draft));
        Assert.Equal(0, await CountMediasAsync());
        _storage.Recover();
        answer.Set();
        SpinWait.SpinUntil(() => !_storage.IsStuck(path), TimeSpan.FromSeconds(10)); // 卡住的都返回了，存储才算恢复
        (_storage.Failing, _storage.Alter, _storage.AlterListing) = (null, null, null);
        if (how == "gone")
        {
            Directory.Delete(Folder);
            MoveFolder(away, Folder);
        }
        Assert.Equal([$"{Path.GetFileName(path)} = A"], await WorksAsync());
        if (isReplaced)
        {
            Assert.Contains("和你核对时不一样了，没有入库", await CommitAsync(await LoadAsync(path)));
            File.Move(AcceptedAt(Path.GetFileName(song)), song, overwrite: true);
        }
        Assert.Null(await CommitAsync(await LoadAsync(path)));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>用户核对过的那一个，正要写进库里的那一下在同一个文件夹里改了名，作品跟到新的名字上。挪走了的退回来，库里不留一条打不开的记录，放了回来的再点一次就入库。</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task AcceptedOneRenamedOrTakenAwayWhileItIsWritten_LeavesNoBrokenRecord(bool isRenamed, bool isFolder)
    {
        if (!CanProve) return;
        var (path, moved) = (At(isFolder ? "专辑" : "A.mp3"), isRenamed ? At(isFolder ? "新名字" : "B.mp3") : Folder + "-挪走的");
        var song = Write(isFolder ? At("专辑", "01.mp3") : path, "作品");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", path);
        ReplaceWithLookAlike(song);
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        draft.IsFileAccepted = true;
        _beforeWriting = () => { MoveFolder(path, moved); return Task.CompletedTask; };
        var result = await CommitAsync(draft);
        if (!isRenamed)
        {
            Assert.Contains("没有入库", result);
            Assert.Equal(0, await CountMediasAsync());
            MoveFolder(moved, path);
            moved = path;
            result = await CommitAsync(await LoadAsync(path));
        }
        Assert.Null(result);
        Assert.Equal([$"{Path.GetFileName(moved)} = A"], await RowsAsync());
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>用户核对过的那一个自己在另一块存储上（链接过去的、挂载在监视文件夹里的），放着它的文件夹好好的，写它的那一下它的存储没有答复。退回来的时候不能再去等它，不然整个文件夹都当作没有答复，旁边别的作品也跟着读不了。</summary>
    [Fact]
    public async Task AcceptedOneWhoseOwnStorageStopsAnswering_DoesNotHoldUpItsFolder()
    {
        if (!CanProve) return;
        var (album, other) = (At("专辑"), Write(At("别的.mp3"), "别的作品"));
        WriteAlbum(album);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", album);
        await RefillWithLookAlikesAsync(album);
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        _storage.ListLimit = TimeSpan.FromSeconds(10);
        using var answer = new ManualResetEventSlim();
        _beforeWriting = () =>
        {
            _storage.Alter = (at, found) =>
            {
                if (SourcePresence.IsInside(album, at)) answer.Wait(TimeSpan.FromMinutes(1));
                return found;
            };
            return Task.CompletedTask;
        };
        draft.IsFileAccepted = true;
        var result = await CommitAsync(draft);
        var isStuck = (_storage.IsStuck(album), _storage.IsStuck(other));
        answer.Set();
        Assert.Contains("没有入库", result);
        Assert.Equal((true, false), isStuck);
        Assert.Equal(0, await CountMediasAsync());
    }

    /// <summary>放着用户核对过的那一个的文件夹单独在一块存储上，退回来的候选和别的一起批量入库，写它的那一下那块存储一直没有答复。它留下，同一批的别的照常入库。</summary>
    [Fact]
    public async Task ReturnedCandidateWhoseStorageIsLostInABatch_DoesNotHoldUpTheOthers()
    {
        if (!CanProve) return;
        var (song, other) = (Write(At("另一块盘", "A.mp3"), "作品"), Write(At("别的.mp3"), "别的作品"));
        Website.RespondAsync = (query, _) => Task.FromResult<WorkMetadata?>(query.FileName.Contains("别的") ? AudioWork("别的", "2") : AudioWork("A", "1"));
        var draft = await OpenAsync("list", song);
        await IdentifyAsync(other);
        ReplaceWithLookAlike(song);
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        draft.IsFileAccepted = true;
        _beforeWriting = LoseItAsync;
        Assert.Contains("内容读不到了", await CommitAsync(draft));
        _storage.Recover();
        _beforeWriting = LoseItAsync;
        var results = (await Root.GetRequiredService<PendingBatchService>().ApproveAsync([await LoadAsync(song), await LoadAsync(other)])).Items;
        Assert.Equal([false, true], results.Select(item => item.Success));
        Assert.Contains("内容读不到了", results[0].Message);
        _storage.Recover();
        Assert.Equal(1, await CountMediasAsync());
        Assert.Null(await CommitAsync(await LoadAsync(song)));
        Assert.Equal(["别的.mp3 = 别的", "另一块盘/A.mp3 = A"], await RowsAsync());
        Assert.Equal(2, await CountMediasAsync());

        Task LoseItAsync()
        {
            _storage.Hang(Path.GetDirectoryName(song)!);
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// 库里原来的那一部挪到了这里，识别出来的就是它，不用核对。记录正要跟过来的那一下换过了，存储又断开了，核实不了。收藏不能就这样跟到没有看过的内容上：先放回原来的位置，接上之后换上来的要核对，原来的放了回来就跟过来。
    /// </summary>
    /// <param name="how">见 <see cref="AcceptedOneWhoseStorageIsLostWhileItIsWritten_GoesBackToPending"/>。</param>
    [Theory]
    [InlineData("hang", true)]
    [InlineData("error", true)]
    [InlineData("gone", true)]
    [InlineData("gone", false)]
    public async Task FormerWorkWhoseStorageIsLostWhileItFollows_IsPutBack(string how, bool isFolder)
    {
        if (!CanProve) return;
        var (home, moved, away) = (At(isFolder ? "A" : "A.mp3"), At(isFolder ? "B" : "B.mp3"), Folder + "-断开的");
        if (isFolder) WriteAlbum(home);
        else Write(home, "作品，第一张");
        string[] names = isFolder ? [Longest, .. Others] : ["B.mp3"], rows = [$"{Path.GetFileName(home)} = A", $"{Path.GetFileName(moved)} = A"];
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(Linked("A"));
        await IdentifyAsync(home, isImported: true);
        await FavoriteAllAsync();
        MoveFolder(home, moved);
        var draft = await OpenAsync("dialog", moved);
        _beforeWriting = () =>
        {
            ReplaceAccepted(isFolder ? moved : Folder, names, "第三张，长一些");
            if (how == "hang") _storage.Hang(moved);
            else if (how == "error") _storage.Failing = at => at == moved ? new IOException("网络名不再可用。") : null;
            else
            {
                MoveFolder(Folder, away);
                Directory.CreateDirectory(Folder);
            }
            return Task.CompletedTask;
        };
        Assert.Contains("没有入库", await CommitAsync(draft));
        Assert.Equal(rows, await WorksAsync());
        _storage.Recover();
        _storage.Failing = null;
        if (how == "gone")
        {
            Directory.Delete(Folder);
            MoveFolder(away, Folder);
        }
        Assert.Contains("没有入库", await CommitAsync(await LoadAsync(moved)));
        Assert.Equal(rows, await WorksAsync());
        foreach (var name in names) File.Move(AcceptedAt(name), isFolder ? Path.Combine(moved, name) : moved, overwrite: true);
        Assert.Null(await CommitAsync(await LoadAsync(moved)));
        Assert.Equal(rows[1..], await WorksAsync());
        Assert.Equal([(1, 1)], await FavoritesAsync());
    }

    /// <summary>同上，是后台识别、自动入库的。先放回原来的位置，新的位置上留一个候选。接上之后再识别一次，原来的放了回来的就跟过来，换上来的留着等用户核对。</summary>
    [Theory]
    [InlineData("hang", true)]
    [InlineData("gone", true)]
    [InlineData("gone", false)]
    public async Task FormerAlbumWhoseStorageIsLostWhileItIsImportedAutomatically_IsPutBack(string how, bool isBack)
    {
        if (!CanProve) return;
        var (home, moved, away) = (At("A"), At("B"), Folder + "-断开的");
        WriteAlbum(home);
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(Linked("A"));
        await IdentifyAsync(home, isImported: true);
        await FavoriteAllAsync();
        MoveFolder(home, moved);
        _beforeWriting = () =>
        {
            ReplaceAccepted(moved, [Longest, .. Others], "第三张，长一些");
            if (how == "hang") _storage.Hang(moved);
            else
            {
                MoveFolder(Folder, away);
                Directory.CreateDirectory(Folder);
            }
            return Task.CompletedTask;
        };
        await IdentifyAsync(moved, isImported: true);
        Assert.Equal(["A = A", "B = A"], await WorksAsync());
        _storage.Recover();
        if (how == "gone")
        {
            Directory.Delete(Folder);
            MoveFolder(away, Folder);
        }
        if (isBack) foreach (var name in Others.Prepend(Longest)) File.Move(AcceptedAt(name), Path.Combine(moved, name), overwrite: true);
        await IdentifyAsync(moved, isImported: true);
        Assert.Equal(isBack ? ["B = A"] : ["A = A", "B = A"], await WorksAsync());
        Assert.Equal([(1, 1)], await FavoritesAsync());
    }

    /// <summary>
    /// 同一种格式的只拿最长的十首代表这张专辑。用户核对过的要连其余的也没有变过才算：最短的那一首换成了另一首，长短不一样、都一样只有标识不同的，还有多了、少了一首的，都要再核对。只改了名、只放进来一张封面的不算变过。
    /// </summary>
    /// <param name="what">longer 是换成了长一些的，还是最短的那一首，alike 是长短和时间都一样。</param>
    [Theory]
    [InlineData(10, "longer", false)]
    [InlineData(11, "longer", false)]
    [InlineData(12, "longer", false)]
    [InlineData(12, "longer", true)]
    [InlineData(11, "alike", false)]
    [InlineData(12, "alike", true)]
    [InlineData(12, "added", false)]
    [InlineData(12, "deleted", true)]
    [InlineData(12, "renamed", false)]
    [InlineData(12, "cover", true)]
    [InlineData(12, "", false)]
    public async Task ShortSongOfALongAlbumReplacedOnceItWasAccepted_HasToBeCheckedAgain(int count, string what, bool isWriting)
    {
        if (!CanProve) return;
        var (album, last) = (At("专辑"), At("专辑", $"{count:00}.mp3"));
        for (var i = 1; i <= count; i++) Write(At("专辑", $"{i:00}.mp3"), $"第 {i:00} 首，第一张{new string('。', (count - i) * 10)}");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", album);
        await RefillWithLookAlikesAsync(album);
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        if (isWriting) _beforeWriting = () => { Change(); return Task.CompletedTask; };
        else Change();
        draft.IsFileAccepted = true;
        var result = await CommitAsync(draft);
        if (what is not ("renamed" or "cover" or ""))
        {
            Assert.Contains("没有入库", result);
            Assert.Equal(0, await CountMediasAsync());
            Assert.Equal(["专辑 = A"], await RowsAsync());
            draft.IsFileAccepted = true;
            result = await CommitAsync(draft);
        }
        Assert.Null(result);
        Assert.Equal(1, await CountMediasAsync());

        void Change()
        {
            if (what is "longer" or "alike") ReplaceAccepted(album, [Path.GetFileName(last)], what == "longer" ? "第三张，长一些" : "第三张");
            if (what == "added") Write(At("专辑", "新的.mp3"), "短");
            if (what == "deleted") File.Delete(last);
            if (what == "renamed") File.Move(last, At("专辑", "改过名.mp3"));
            if (what == "cover") Write(At("专辑", "封面.jpg"), "封面");
        }
    }

    /// <summary>
    /// 同上，用户核对的时候最短的那一首偏偏没有读到标识，别的都读到了。只有它的照大小和时间比，倒数第二首换成了长短、时间都一样的另一首，看得出来。
    /// </summary>
    [Theory]
    [InlineData("", false)]
    [InlineData("11.mp3", false)]
    [InlineData("11.mp3", true)]
    public async Task SongReplacedWhileAnotherHadNoIdentity_HasToBeCheckedAgain(string replaced, bool isWriting)
    {
        if (!CanProve) return;
        var album = At("专辑");
        for (var i = 1; i <= 12; i++) Write(At("专辑", $"{i:00}.mp3"), $"第 {i:00} 首，第一张{new string('。', (12 - i) * 10)}");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", album);
        await RefillWithLookAlikesAsync(album);
        _storage.Alter = (path, found) => Path.GetFileName(path) == "12.mp3" ? found with { Identity = null } : found;
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        _storage.Alter = null;
        if (isWriting) _beforeWriting = () => { Change(); return Task.CompletedTask; };
        else Change();
        draft.IsFileAccepted = true;
        var result = await CommitAsync(draft);
        if (replaced.Length > 0) Assert.Contains("没有入库", result);
        else Assert.Null(result);
        Assert.Equal(replaced.Length > 0 ? 0 : 1, await CountMediasAsync());
        Assert.Equal(["专辑 = A"], await RowsAsync());

        void Change() { if (replaced.Length > 0) ReplaceAccepted(album, [replaced]); }
    }

    /// <summary>
    /// 同上，最短的两首在原处改写过，长短正好对调，修改时间都没有变。合起来看还是那几种长短、那几个文件，一首一首地看都换过内容。只是名字对调了的，还是那两首。
    /// </summary>
    [Theory]
    [InlineData("rewritten", false)]
    [InlineData("rewritten", true)]
    [InlineData("renamed", false)]
    [InlineData("renamed", true)]
    public async Task TwoShortSongsThatTradedTheirLengths_HaveToBeCheckedAgain(string what, bool isWriting)
    {
        if (!CanProve) return;
        var album = At("专辑");
        for (var i = 1; i <= 12; i++) Write(At("专辑", $"{i:00}.mp3"), $"第 {i:00} 首，第一张{new string('。', (12 - i) * 10)}");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", album);
        await RefillWithLookAlikesAsync(album);
        foreach (var name in new[] { "11.mp3", "12.mp3" }) File.SetLastWriteTimeUtc(At("专辑", name), File.GetLastWriteTimeUtc(At("专辑", "10.mp3")));
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        if (isWriting) _beforeWriting = () => { Change(); return Task.CompletedTask; };
        else Change();
        draft.IsFileAccepted = true;
        var result = await CommitAsync(draft);
        if (what == "rewritten") Assert.Contains("没有入库", result);
        else Assert.Null(result);
        Assert.Equal(what == "rewritten" ? 0 : 1, await CountMediasAsync());

        void Change()
        {
            var (one, other) = (At("专辑", "11.mp3"), At("专辑", "12.mp3"));
            if (what == "renamed")
            {
                File.Move(one, At("专辑", "临时.mp3"));
                File.Move(other, one);
                File.Move(At("专辑", "临时.mp3"), other);
                return;
            }
            var (modified, text, shorter) = (File.GetLastWriteTimeUtc(one), File.ReadAllText(one), File.ReadAllText(other));
            foreach (var (song, content) in new[] { (one, shorter), (other, text) })
            {
                File.WriteAllText(song, content.Replace("第二张", "第四张"));
                File.SetLastWriteTimeUtc(song, modified);
            }
        }
    }

    /// <summary>
    /// 同上，第十首和第十一首一样长，改了名字之后挑出来的就换成了另一首。只改了名的不用再核对，换过其中一首的照样看得出来。最长的那一首改了名也一样。
    /// </summary>
    [Theory]
    [InlineData("10.mp3", false, false)]
    [InlineData("10.mp3", false, true)]
    [InlineData("11.mp3", false, false)]
    [InlineData("01.mp3", false, false)]
    [InlineData("01.mp3", false, true)]
    [InlineData("10.mp3", true, false)]
    [InlineData("10.mp3", true, true)]
    [InlineData("01.mp3", true, false)]
    [InlineData("01.mp3", false, true, "none")]
    public async Task SongOfTheSameLengthRenamedOnceItWasAccepted_IsNotAnotherOne(string renamed, bool isReplaced, bool isWriting, string storage = "")
    {
        if (storage == "none") Mount(storage); // 没有标识的，最长的那一首靠内容的样本认
        else if (!CanProve) return;
        var album = At("专辑");
        for (var i = 1; i <= 11; i++) Write(At("专辑", $"{i:00}.mp3"), $"第 {i:00} 首，第一张{new string('。', i > 9 ? 10 : 200 - i * 10)}");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", album);
        await RefillWithLookAlikesAsync(album);
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        if (isWriting) _beforeWriting = () => { Change(); return Task.CompletedTask; };
        else Change();
        draft.IsFileAccepted = true;
        var result = await CommitAsync(draft);
        if (isReplaced) Assert.Contains("没有入库", result);
        else Assert.Null(result);
        Assert.Equal(isReplaced ? 0 : 1, await CountMediasAsync());

        void Change()
        {
            File.Move(At("专辑", renamed), At("专辑", "Z.mp3"));
            if (isReplaced) ReplaceAccepted(album, ["11.mp3"]);
        }
    }

    /// <summary>
    /// 只有名字变过的，内容一点没有变，不用再问。traded 是最长的那一首和另一首对调了名字，back 是识别时的那一张整个放了回来、最长的又改了名，moved 是最长的改过名，正要写进去的那一下整个文件夹也改了名。
    /// </summary>
    [Theory]
    [InlineData("traded", false)]
    [InlineData("traded", true)]
    [InlineData("back", false)]
    [InlineData("moved", true)]
    public async Task LongestSongUnderAnotherName_IsStillTheSame(string what, bool isWriting)
    {
        if (!CanProve) return;
        var (album, renamed) = (At("专辑"), At("改了名字的专辑"));
        WriteAlbum(album);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", album);
        var away = await RefillWithLookAlikesAsync(album);
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        if (what == "moved") Rename(Longest, "Z.mp3");
        if (isWriting) _beforeWriting = () => { Change(); return Task.CompletedTask; };
        else Change();
        draft.IsFileAccepted = true;
        Assert.Null(await CommitAsync(draft));
        Assert.Equal([what == "moved" ? "改了名字的专辑 = A" : "专辑 = A"], await RowsAsync());
        Assert.Equal(1, await CountMediasAsync());

        void Rename(string from, string to) => File.Move(Path.Combine(album, from), Path.Combine(album, to));
        void Change()
        {
            if (what == "moved") MoveFolder(album, renamed);
            else if (what == "back")
            {
                PutBack(album, away);
                Rename(Longest, "Z.mp3");
            }
            else
            {
                Rename(Longest, "Z.mp3");
                Rename(Others[0], Longest);
                Rename("Z.mp3", Others[0]);
            }
        }
    }

    /// <summary>核对的时候最长的那一首不在原来的名字上，正要去找，存储断了一下，没能列全。说的是读不到，不能说内容又变了。</summary>
    [Fact]
    public async Task StorageLostWhileLookingForTheLongestSong_IsNotAChange()
    {
        if (!CanProve) return;
        var (album, hidden) = (At("专辑"), Folder + "-暂时断开");
        WriteAlbum(album);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", album);
        await RefillWithLookAlikesAsync(album);
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        File.Move(Path.Combine(album, Longest), Path.Combine(album, "Z.mp3"));
        var isLost = false;
        _storage.Alter = (path, found) =>
        {
            if (path != Path.Combine(album, Longest) || isLost) return found;
            isLost = true;
            Directory.Move(album, hidden);
            return found;
        };
        _storage.Failing = _ =>
        {
            if (Directory.Exists(hidden)) Directory.Move(hidden, album); // 再看的时候已经接上了
            return null;
        };
        draft.IsFileAccepted = true;
        Assert.Contains("暂时读不到要入库的文件", await CommitAsync(draft));
        (_storage.Alter, _storage.Failing) = (null, null);
        Assert.True(isLost);
        if (Directory.Exists(hidden)) Directory.Move(hidden, album);
        draft.IsFileAccepted = true;
        Assert.Null(await CommitAsync(draft));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>
    /// 用户核对过的大游戏，剩下的一千个以上，不逐个读标识。他打开玩了一下，多出来的存档比记着的最小的那一个大，把它挤了出去：它还在那里，一点没有变，不能因为没有读它的标识就说变了。
    /// </summary>
    [Fact]
    public async Task SaveLargerThanARememberedFileOfALargeGame_IsStillJustPlaying()
    {
        if (!CanProve) return;
        var game = At("游戏");
        foreach (var name in new[] { "Game.exe", "main.pak" }) Write(Path.Combine(game, name), $"第一张，{name}{new string('长', 90000 - name.Length)}");
        for (var i = 1; i <= 10; i++) Write(Path.Combine(game, "data", $"Map{i:000}.rvdata2"), $"第一张，地图{new string('长', 300 - i)}");
        for (var i = 1; i <= 1020; i++) Write(Path.Combine(game, "img", $"{i:0000}.png"), $"第一张，图{i:0000}");
        var draft = await OpenAsync("form", game);
        Directory.Move(game, game + "-原来的");
        await Task.Delay(20);
        foreach (var file in Directory.GetFiles(game + "-原来的", "*", SearchOption.AllDirectories)) Write(game + file[(game + "-原来的").Length..], File.ReadAllText(file) + "换上来的");
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        Write(Path.Combine(game, "Save01.rvdata2"), new string('存', 310));
        draft.IsFileAccepted = true;
        Assert.Null(await CommitAsync(draft));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>同上，分成十几卷的压缩包。卷多，每一卷都要还是那一个。</summary>
    [Theory]
    [InlineData("part12.rar", false)]
    [InlineData("part12.rar", true)]
    [InlineData("", false)]
    public async Task PartOfAnAcceptedArchiveReplaced_HasToBeCheckedAgain(string what, bool isWriting)
    {
        if (!CanProve) return;
        var folder = At("作品");
        for (var i = 1; i <= 12; i++) Write(Path.Combine(folder, $"part{i:00}.rar"), $"第一张，第 {i:00} 卷，{new string('长', 40 - i)}");
        var draft = await OpenAsync("form", folder);
        await RefillWithLookAlikesAsync(folder);
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        draft.IsFileAccepted = true;
        if (isWriting) _beforeWriting = () => { ReplaceWithLookAlike(Path.Combine(folder, what)); return Task.CompletedTask; };
        else if (what.Length > 0) ReplaceWithLookAlike(Path.Combine(folder, what));
        var result = await CommitAsync(draft);
        if (what.Length > 0) Assert.Contains("没有入库", result);
        else Assert.Null(result);
        Assert.Equal(what.Length > 0 ? 0 : 1, await CountMediasAsync());
    }

    /// <summary>
    /// 用户核对过的游戏，他打开玩了一下来核对，新多出来的存档和日志加起来只有一点点，不算内容又变了。记着的换过一个就要再核对，原来就有的设置改写过的分不清，也要。放进来了新的程序、声音，或者多出来很多的，不是玩出来的。
    /// </summary>
    /// <param name="what">换过的是哪一个。played 是玩过一次。</param>
    /// <param name="count">图片、声音和数据各有几个。多的时候启动程序和它们比很小，没有一个个记下来，设置变了也不算。少的时候一个个都记着，存档看上去像程序、带着缩略图的也认得出是多出来的。</param>
    [Theory]
    [InlineData("played", 12)]
    [InlineData("Game.exe", 12)]
    [InlineData("img/12.png", 12)]
    [InlineData("audio/11.ogg", 12)]
    [InlineData("played", 1)]
    [InlineData("Game.exe", 1)]
    [InlineData("data/01.pak", 1)]
    [InlineData("config.ini", 1)]
    [InlineData("large.pak", 1)]
    [InlineData("patch.exe", 1)]
    [InlineData("patch.exe", 12)]
    [InlineData("voice.ogg", 1)]
    public async Task AcceptedGame_IsNotAnotherOneJustBecauseItWasPlayed(string what, int count)
    {
        if (!CanProve) return;
        var game = At("游戏");
        void WriteGame(string which)
        {
            for (var i = 1; i <= count; i++)
                foreach (var name in new[] { $"img/{i:00}.png", $"audio/{i:00}.ogg", $"data/{i:00}.pak" }) Write(Path.Combine(game, name), $"{which}，{name}，{new string('长', 2000 - i)}");
            Write(Path.Combine(game, "Game.exe"), $"{which}，启动程序");
            Write(Path.Combine(game, "config.ini"), "音量=5");
        }
        WriteGame("第一个");
        var draft = await OpenAsync("form", game);
        Directory.Move(game, game + "-原来的");
        await Task.Delay(20);
        WriteGame("换上来的");
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        if (what == "played")
        {
            foreach (var name in new[] { "save/file1.rpgsave", "log.txt" }) Write(Path.Combine(game, name), "存档");
            if (count > 1) Write(Path.Combine(game, "config.ini"), "音量=8，全屏");
            else foreach (var name in new[] { "save/save.bin", "savedata/data000.bmp" }) Write(Path.Combine(game, name), "存档");
        }
        else if (what is "config.ini" or "large.pak" or "patch.exe" or "voice.ogg") Write(Path.Combine(game, what), what == "large.pak" ? new string('长', 2000) : "音量=8，全屏");
        else ReplaceWithLookAlike(Path.Combine([game, .. what.Split('/')]));
        draft.IsFileAccepted = true;
        var result = await CommitAsync(draft);
        if (what == "played") Assert.Null(result);
        else Assert.Contains("你核对之后，这个位置的内容又变了", result);
        Assert.Equal(what == "played" ? 1 : 0, await CountMediasAsync());
    }

    /// <summary>同上，存档比记着的最小的那一个大，把它从记着的三十个、同一种扩展名的十个里挤了出去。它还在那里，一点没有变。</summary>
    [Theory]
    [InlineData(10, "file1.rpgsave")]
    [InlineData(2, "save01.dat")]
    public async Task SaveLargerThanTheSmallestRememberedFile_IsStillJustPlaying(int count, string save)
    {
        if (!CanProve) return;
        var game = At("游戏");
        void WriteGame(string which)
        {
            Write(Path.Combine(game, "data", "main.pak"), $"{which}，{new string('长', 200000)}");
            Write(Path.Combine(game, "Game.exe"), $"{which}，启动程序{new string('。', 3000)}");
            for (var i = 1; i <= count; i++)
                foreach (var name in new[] { $"img/{i:00}.png", $"audio/{i:00}.ogg", $"js/{i:00}.js" }) Write(Path.Combine(game, name), $"{which}，{name}，{new string('长', 300 + i)}");
            for (var i = 1; i <= 10; i++) Write(Path.Combine(game, "data", $"map{i:00}.dat"), $"{which}，地图 {i:00}，{new string('长', 300 + i)}");
        }
        WriteGame("第一个");
        var draft = await OpenAsync("form", game);
        Directory.Move(game, game + "-原来的");
        await Task.Delay(20);
        WriteGame("换上来的");
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        Write(Path.Combine(game, "save", save), new string('存', 400)); // 不到全部的百分之一
        draft.IsFileAccepted = true;
        Assert.Null(await CommitAsync(draft));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>同上，专辑里带着一段现场的视频，就按视频算，歌不代表它。用户核对的时候看着的也有那些歌，换过一首也要再核对。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SongBesideAnAcceptedVideoReplaced_HasToBeCheckedAgain(bool isWriting)
    {
        if (!CanProve) return;
        var album = At("专辑");
        WriteAlbum(album);
        Write(At("专辑", "现场.mp4"), "现场，第一张" + new string('。', 100));
        var draft = await OpenAsync("form", album);
        await RefillWithLookAlikesAsync(album);
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        draft.IsFileAccepted = true;
        if (isWriting) _beforeWriting = () => { ReplaceAccepted(album); return Task.CompletedTask; };
        else ReplaceAccepted(album);
        Assert.Contains("没有入库", await CommitAsync(draft));
        Assert.Equal(0, await CountMediasAsync());
        draft.IsFileAccepted = true;
        Assert.Null(await CommitAsync(draft));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>用户核对的时候标识证明得了是哪一个，之后换成了另外几首，长度和时间都一样，偏偏又读不到标识了。确认不了还是他看着的那一份，要再核对。核对过没有标识的这一份，就照这一份比。</summary>
    [Theory]
    [InlineData("before", false)]
    [InlineData("before", true)]
    [InlineData("writing", false)]
    [InlineData("writing", true)]
    public async Task AcceptedOneWhoseIdentitiesCannotBeReadAnyMore_HasToBeCheckedAgain(string when, bool isFolder)
    {
        if (!CanProve) return;
        var path = isFolder ? At("专辑") : At("A.mp3");
        if (isFolder) WriteAlbum(path);
        else Write(path, "作品，第一张");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", path);
        if (isFolder) await RefillWithLookAlikesAsync(path);
        else ReplaceWithLookAlike(path);
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        if (when == "before") Change();
        else _beforeWriting = () => { Change(); return Task.CompletedTask; };
        draft.IsFileAccepted = true;
        Assert.Contains("没有入库", await CommitAsync(draft));
        Assert.Equal(0, await CountMediasAsync());
        Assert.Equal([$"{Path.GetFileName(path)} = A"], await WorksAsync());
        draft.IsFileAccepted = true;
        Assert.Null(await CommitAsync(draft));
        Assert.Equal(1, await CountMediasAsync());

        void Change()
        {
            ReplaceAccepted(isFolder ? path : Folder, isFolder ? [Longest, .. Others] : ["A.mp3"]);
            _storage.Alter = (at, found) => at == Folder || at == path && isFolder ? found : found with { Identity = null };
        }
    }

    /// <summary>换上来的这一张里有两首是同一个文件的两个名字（硬链接）。用户核对之后其中一个换成了另一首，长度和时间都一样，剩下的那一个不能抵两次。都没有变、只改了名的照常入库。</summary>
    /// <param name="what">before 是写之前换的，writing 是正要写的那一下。</param>
    [Theory]
    [InlineData("before")]
    [InlineData("writing")]
    [InlineData("renamed")]
    [InlineData("")]
    public async Task AcceptedAlbumWhoseHardLinkedSongIsReplaced_HasToBeCheckedAgain(string what)
    {
        if (!CanProve) return;
        var album = At("专辑");
        var (kept, linked) = (Path.Combine(album, Others[0]), Path.Combine(album, Others[1]));
        WriteAlbum(album);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", album);
        await RefillWithLookAlikesAsync(album);
        File.Delete(linked);
        if (!HardLink(kept, linked)) return;
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        if (what == "before") ReplaceAccepted(album, [Others[1]]);
        else if (what == "writing") _beforeWriting = () => { ReplaceAccepted(album, [Others[1]]); return Task.CompletedTask; };
        else if (what == "renamed") File.Move(linked, Path.Combine(album, "03，改过名.mp3"));
        draft.IsFileAccepted = true;
        var result = await CommitAsync(draft);
        if (what is "before" or "writing")
        {
            Assert.Contains("没有入库", result);
            Assert.Equal(0, await CountMediasAsync());
            Assert.Equal(["专辑 = A"], await RowsAsync());
            draft.IsFileAccepted = true;
            result = await CommitAsync(draft);
        }
        Assert.Null(result);
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>
    /// 往网络盘上拷的时候先占好了地方，还没有写到的地方读出来都是 0。用户核对的时候看着的就是它，之后写进了内容，大小和时间都没有变，也不是他看着的那一个了。
    /// </summary>
    /// <param name="content">核对的时候是什么。前面一段已经写了、后面还是 0 的也一样。</param>
    /// <param name="then">written 是核对之后写进了内容，writing 是正要写进库里的那一下才写，busy 是正被别的程序占着，看不出来。moment 是正要写进库里的那一下只占了一小会儿，没有变过，不用再核对。为空时没有变。</param>
    /// <param name="identities">见 <see cref="RenameFixture.Mount"/>，都是证明不了的。证明得了还是同一个文件的，接着写完也是它。</param>
    [Theory]
    [InlineData("empty", "")]
    [InlineData("empty", "written")]
    [InlineData("empty", "writing")]
    [InlineData("empty", "busy")]
    [InlineData("half", "")]
    [InlineData("half", "written")]
    [InlineData("half", "writing")]
    [InlineData("half", "busy")]
    [InlineData("half", "moment")]
    [InlineData("empty", "written", true)]
    [InlineData("half", "writing", true)]
    [InlineData("empty", "", false, "reused place")]
    [InlineData("empty", "written", false, "reused place")]
    [InlineData("empty", "writing", false, "reused place")]
    [InlineData("half", "writing", false, "reused place")]
    public async Task AcceptedFileThatWasNotWrittenYet_HasToBeCheckedAgainOnceItIs(string content, string then, bool isFolder = false, string identities = "none")
    {
        Mount(identities);
        var (path, head) = (isFolder ? At("专辑") : At("A.mp3"), new string('头', 2000));
        var song = Write(isFolder ? At("专辑", "01.mp3") : path, "作品");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", path);
        Write(song, (content == "half" ? head : new string('\0', 6000)) + new string('\0', 60000));
        var modified = File.GetLastWriteTimeUtc(song);
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        draft.IsFileAccepted = true;
        if (then == "busy")
            using (Hold(song)) Assert.Contains("暂时读不到", await CommitAsync(draft));
        else if (then == "moment") _beforeWriting = () =>
        {
            var busy = Hold(song);
            _ = Task.Delay(300).ContinueWith(_ => busy.Dispose());
            return Task.CompletedTask;
        };
        else if (then != "")
        {
            if (then == "written") Fill();
            else _beforeWriting = () => { Fill(); return Task.CompletedTask; };
            Assert.Contains(then == "written" ? "你核对之后" : "没有入库", await CommitAsync(draft));
            Assert.Contains("不一样了，没有入库", await CommitAsync(await LoadAsync(path)));
        }
        if (then is not ("" or "moment"))
        {
            Assert.Equal(0, await CountMediasAsync());
            Assert.Equal([$"{Path.GetFileName(path)} = A"], await RowsAsync());
        }
        draft.IsFileAccepted = true;
        Assert.Null(await CommitAsync(draft));
        Assert.Equal(1, await CountMediasAsync());

        void Fill() => File.SetLastWriteTimeUtc(Write(song, (content == "half" ? head : new string('写', 2000)) + new string('入', 20000)), modified);
    }
}
