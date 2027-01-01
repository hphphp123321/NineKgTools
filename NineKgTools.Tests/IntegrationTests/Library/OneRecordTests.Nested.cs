using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Source;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>
/// 作品自己的文件夹里只有一段很短的广告，正文在里面单独挂载、链接过去的另一块存储上。只有那一块断开了的时候，文件夹照样读得到，正文没有了和删掉了一模一样：
/// 核实不了的不入库，候选和改过的资料都留着，接回来再说。
/// </summary>
public sealed partial class OneRecordTests
{
    // 作品里的“正文”，单独挂载着另一块存储，里面是一套图。多的分在几个文件夹里
    private string MountBody(string folder, int count = 12)
    {
        Fill(folder, "广告.mp4", 30);
        return DrawBody(Path.Combine(folder, "正文"), count, 3000, "第一套");
    }

    private string DrawBody(string body, int count, int size, string work)
    {
        if (Directory.Exists(body)) DeleteFolder(body);
        for (var i = 1; i <= count; i++) Fill(body, $"第{i % 3 + 1}话/{i:000}.jpg", size + i, work);
        return _storage.Nested = body;
    }

    // 断开，剩下空的挂载点
    private string Detach(string body)
    {
        var away = $"{Folder}-另一块存储 {++_detached}";
        MoveFolder(body, away);
        Directory.CreateDirectory(body);
        _storage.Nested = null;
        return away;
    }

    private void Attach(string body, string away)
    {
        DeleteFolder(body);
        MoveFolder(away, body);
        _storage.Nested = body;
    }

    // 两碟的专辑，第二碟单独挂载着另一块存储，第一碟里有最长的那一首
    private string MountDisc(string folder)
    {
        for (var i = 1; i <= 6; i++) Fill(folder, $"CD1/{i:00}.mp3", 9000 - i);
        for (var i = 1; i <= 6; i++) Fill(folder, $"CD2/{i:00}.mp3", 7000 - i);
        return _storage.Nested = Path.Combine(folder, "CD2");
    }

    // 链接过去的。Windows 上没有开发者模式的不能建链接
    private static bool TryLink(string link, string target)
    {
        try { _ = Directory.Exists(target) ? Directory.CreateSymbolicLink(link, target) : File.CreateSymbolicLink(link, target); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        return true;
    }

    private int _detached;

    // 正要写进去的那一下才断开的，只知道读不到了
    private static string NotAttached(string name, bool isWriting = false) => isWriting ? "内容读不到了" : $"作品里面的“{name}”所在的存储没有接上，没有入库";

    /// <summary>
    /// 入库之前、正要写进去的那一下，正文所在的存储断开了：同一批的别的照常入库，它留下。断开的时候扫描过、重新识别过、监视又看过一遍，候选和记着的都不变。接上的是另一块的要核对，原来的接回来才入库，只有一条。
    /// </summary>
    /// <param name="count">一共几张图，70 张多得不逐个读标识。</param>
    /// <param name="storage">none 是两块都不提供标识，只知道不在一起，NFS 就是这样。</param>
    [Theory]
    [InlineData(false, 12)]
    [InlineData(true, 12)]
    [InlineData(false, 70)]
    [InlineData(true, 70)]
    [InlineData(false, 12, "none")]
    [InlineData(true, 70, "none")]
    public async Task BodyOnAStorageThatWasLost_WaitsUntilItIsBack(bool isWriting, int count, string storage = "")
    {
        if (storage == "" && !CanProve) return;
        if (storage != "") Mount(storage);
        var (folder, other) = (At("作品"), Write(At("别的.mp3"), "别的作品"));
        var (body, away) = (MountBody(folder, count), "");
        await StageAsync(folder, "我改过的");
        await StageAsync(other, "别的");
        var (draft, before) = (await LoadAsync(folder), await ReadRowAsync(folder));
        if (isWriting) _beforeWriting = () => { away = Detach(body); return Task.CompletedTask; };
        else away = Detach(body);
        var items = (await Root.GetRequiredService<PendingBatchService>().ApproveAsync([draft, await LoadAsync(other)])).Items;
        Assert.Equal([false, true], items.Select(item => item.Success));
        Assert.Contains(NotAttached("正文", isWriting), items[0].Message);

        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "站点上的"));
        await ScanAllAsync();
        await IdentifyAsync(folder);
        Assert.False(await Use<SourceService>().RunAsync(s => s.RefreshSeenAsync(folder, default)));
        var after = await ReadRowAsync(folder);
        Assert.Equal((before.Id, before.FileKey), (after.Id, after.FileKey));
        Assert.Equal(["作品 = 我改过的", "别的.mp3 = 别的"], await RowsAsync());
        Assert.Contains(NotAttached("正文"), await CommitAsync(await LoadAsync(folder)));
        Assert.Equal(1, await CountMediasAsync());

        // 接上的是另一块
        DrawBody(body, count, 3500, "另一套");
        Assert.Contains("不一样了，没有入库", await CommitAsync(await LoadAsync(folder)));
        Assert.Equal(1, await CountMediasAsync());

        Attach(body, away);
        draft = await LoadAsync(folder);
        if (storage != "") draft.IsFileAccepted = await CommitAsync(draft) != null; // 没有标识的，看出换过一次之后要再核对
        Assert.Null(await CommitAsync(draft));
        Assert.Equal(["作品 = 我改过的", "别的.mp3 = 别的"], await RowsAsync());
        Assert.Equal((before.Id, 2), ((await ReadRowAsync(folder)).Id, await CountMediasAsync()));
    }

    /// <summary>用户对着现在的内容核对过了，入库的时候正文所在的存储断开：不能拿剩下的那一段广告再请他核对一次，等接回来。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CheckedWorkWhoseBodyWasLost_IsNotToBeCheckedAgain(bool isWriting)
    {
        if (!CanProve) return;
        var folder = At("作品");
        var (body, away) = (MountBody(folder), "");
        var draft = await OpenAsync("form", folder);
        DrawBody(body, 12, 3500, "第二套");
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        draft.IsFileAccepted = true;
        if (isWriting) _beforeWriting = () => { away = Detach(body); return Task.CompletedTask; };
        else away = Detach(body);
        Assert.Contains(NotAttached("正文", isWriting), await CommitAsync(draft));
        Assert.Equal(0, await CountMediasAsync());
        Attach(body, away);
        draft.IsFileAccepted = true;
        Assert.Null(await CommitAsync(draft));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>两碟的专辑，最长的那一首在本机上，第二碟在另一块存储上。断开了的时候最长的那一首好好的，也要等接回来：入库的大小、记下的内容都要是整张的。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SecondDiscOnAStorageThatWasLost_WaitsUntilItIsBack(bool isWriting)
    {
        if (!CanProve) return;
        var (folder, away) = (At("专辑"), "");
        var disc = MountDisc(folder);
        await StageAsync(folder, "我改过的");
        Assert.False(SeenFile.HasBodyBeside((await ReadRowAsync(folder)).FileKey));
        if (isWriting) _beforeWriting = () => { away = Detach(disc); return Task.CompletedTask; };
        else away = Detach(disc);
        Assert.Contains(NotAttached("CD2", isWriting), await CommitAsync(await LoadAsync(folder)));
        Assert.Equal(0, await CountMediasAsync());
        Attach(disc, away);
        Assert.Null(await CommitAsync(await LoadAsync(folder)));
        Assert.Equal(["专辑 = 我改过的"], await RowsAsync());
        Assert.Equal(Enumerable.Range(1, 6).Sum(i => 9000L - i + 7000 - i) * 3, SeenFile.ReadSize((await ReadRowAsync(folder)).FileKey));
    }

    /// <summary>登记过、没有匹配上的，里面那一块存储断开了的时候又识别一次：看到的只是一部分，和存储没有答复一样，不照剩下的重新记，也不能照它填资料。接回来再识别一次就有结果。</summary>
    [Fact]
    public async Task UnmatchedWorkOfWhichAPartWasLost_IsIdentifiedOnceItIsBack()
    {
        if (!CanProve) return;
        var folder = At("专辑");
        var disc = MountDisc(folder);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("unmatched"));
        await IdentifyAsync(folder);
        var before = (await ReadRowAsync(folder)).FileKey;
        Assert.True(SeenFile.HasApart(before));
        var away = Detach(disc);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "站点上的"));
        await IdentifyAsync(folder);
        Assert.Equal(["专辑 = "], await RowsAsync());
        Assert.Equal(before, (await ReadRowAsync(folder)).FileKey);
        Assert.Equal("作品里面的“CD2”所在的存储没有接上", SiteFailure.Summarize((await Use<MediaDbContext>().RunAsync(db => db.MediaSources.SingleAsync())).SiteFailures!)); // 待识别列表里写的
        Assert.Contains("不能手动添加：作品里面的“CD2”所在的存储没有接上", (await Assert.ThrowsAsync<MediaConflictException>(() => Use<FilesService>().RunAsync(s => s.BeginManualAddAsync(folder)))).Message);
        Attach(disc, away);
        await IdentifyAsync(folder);
        Assert.Equal(["专辑 = 站点上的"], await RowsAsync());
        Assert.Null(await CommitAsync(await LoadAsync(folder)));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>正文没有了，看得出是不是断开：还接着的是真的删掉了，挂载点也删掉的是不要了，拷过来放在一起的还在，都照常入库。挂载点里留着一个占位的文件、链接指向的位置不在了的，是没有接上。</summary>
    [Theory]
    [InlineData("deleted", true)]
    [InlineData("gone for good", true)]
    [InlineData("copied", true)]
    [InlineData("copied, without the notes", true)]
    [InlineData("deleted beside it", true)]
    [InlineData("marked", false)]
    [InlineData("unlinked", false)]
    [InlineData("unlinked, renamed", false)]
    [InlineData("largest one lost", false)]
    public async Task BodyThatIsNoLongerThere_IsLostOnlyWhenItsStorageIs(string what, bool isImported)
    {
        if (!CanProve || what.EndsWith("renamed") && OperatingSystem.IsWindows()) return; // Windows 上断开的文件夹链接列不出来
        var (folder, away) = (At("作品"), Folder + "-另一块存储");
        if (what.StartsWith("unlinked"))
        {
            var linked = MountBody(folder);
            MoveFolder(linked, away);
            if (!TryLink(linked, away)) return;
        }
        else MountBody(folder);
        var body = _storage.Nested!;
        if (what.EndsWith("notes")) Fill(body, "下载说明.txt", 300);
        if (what == "deleted beside it") foreach (var i in new[] { 1, 2, 3 }) Fill(folder, $"特典/{i}.jpg", 9000);
        if (what == "largest one lost") foreach (var i in new[] { 1, 2, 3, 4 }) Fill(folder, $"{i}.mp4", 20000 + i);
        if (what == "largest one lost") Fill(body, "最大的.mp4", 30000);
        var draft = await OpenAsync("form", folder);
        switch (what)
        {
            case "deleted":
                foreach (var chapter in Directory.GetDirectories(body)) DeleteFolder(chapter);
                break;
            case "gone for good":
                Detach(body);
                Directory.Delete(body);
                break;
            case "copied":
                _storage.Nested = null;
                break;
            case "copied, without the notes":
                _storage.Nested = null;
                File.Delete(Path.Combine(body, "下载说明.txt"));
                break;
            case "deleted beside it":
                DeleteFolder(At("作品", "特典"));
                break;
            case "marked":
                Detach(body);
                Write(Path.Combine(body, "没有挂载.txt"), "看到它就是存储没有挂载上");
                break;
            case "unlinked":
                MoveFolder(away, away + " 断开了");
                break;
            case "unlinked, renamed":
                Directory.Move(body, At("作品", "本篇"));
                MoveFolder(away, away + " 断开了");
                break;
            default:
                Detach(body);
                break;
        }
        var result = await CommitAsync(draft);
        if (isImported) Assert.Null(result);
        else Assert.Contains(NotAttached(what.EndsWith("renamed") ? "本篇" : "正文"), result);
        Assert.Equal(isImported ? 1 : 0, await CountMediasAsync());
    }

    /// <summary>
    /// 原来挂载在那里的换成了别的，说不清是没有接上、还是不再用那一块了：挂载之前就留在那里的几个文件（拷到一半停下的有一大半），转换成小一些的，拷回来又更新过一版的。请用户核对，他说还是这部作品就入库，不能一直卡着。
    /// </summary>
    /// <param name="local">本机上的是什么。</param>
    /// <param name="now">现在那里的。left 是挂载之前拷进去过的头几个，和记着的一模一样。</param>
    [Theory]
    [InlineData("广告.mp4", ".jpg", "left 1")]
    [InlineData("广告.mp4", ".jpg", "left 2")]
    [InlineData("广告.mp4", ".jpg", "left 7")]
    [InlineData("广告.mp4", ".jpg", "left 1", "none")]
    [InlineData("CD1/01.mp3", ".mp3", "left 1")]
    [InlineData("广告.mp4", ".png", ".webp")]
    [InlineData("CD1/01.flac", ".flac", ".mp3")]
    [InlineData("Game.exe", ".pak", ".pak")]
    public async Task MountPointHoldingSomethingElse_IsLeftToTheUser(string local, string extension, string now, string storage = "")
    {
        if (storage == "" && !CanProve) return;
        if (storage != "") Mount(storage);
        var (folder, body) = (At("作品"), At("作品", "data"));
        Fill(folder, local, 9000);
        for (var i = 1; i <= 12; i++) Fill(body, $"{i:00}{extension}", 3000);
        _storage.Nested = body;
        await StageAsync(folder, "我改过的");
        var away = Detach(body);
        for (var i = 1; i <= 12; i++)
            if (!now.StartsWith("left")) Fill(body, $"新版 {i:00}{now}", 1000, "现在的");
            else if (i <= int.Parse(now[^1..])) File.Copy(Path.Combine(away, $"{i:00}{extension}"), Path.Combine(body, $"{i:00}{extension}")); // 修改时间也一样
        var (draft, before) = (await LoadAsync(folder), (await ReadRowAsync(folder)).FileKey);
        await Use<SourceService>().RunAsync(s => s.RefreshSeenAsync(folder, default)); // 不能当作写完了，照剩下的重记
        Assert.Equal(before, (await ReadRowAsync(folder)).FileKey);
        Assert.Contains("“data”原来在另一块存储上，可能没有接上（接好之后再试），也可能已经不用了", await CommitAsync(draft));
        Assert.Equal(0, await CountMediasAsync());
        draft.IsFileAccepted = true;
        Assert.Null(await CommitAsync(draft));
        Assert.Equal(["作品 = 我改过的"], await RowsAsync());
    }

    /// <summary>同上，用户不核对，重新填、重新识别的也行，照现在的记，之后入库不用再问。</summary>
    [Fact]
    public async Task MountPointHoldingSomethingElse_CanBeIdentifiedAgain()
    {
        if (!CanProve) return;
        var folder = At("专辑");
        var disc = MountDisc(folder);
        await StageAsync(folder, "我改过的");
        Detach(disc);
        for (var i = 1; i <= 6; i++) Fill(disc, $"新版 {i:00}.mp3", 1000, "现在的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "站点上的"));
        Assert.NotNull(await Use<FilesService>().RunAsync(s => s.BeginManualAddAsync(folder)));
        await IdentifyAsync(folder);
        Assert.Equal(["专辑 = 站点上的"], await RowsAsync());
        Assert.Null(await CommitAsync(await LoadAsync(folder)));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>重新启动之后那一块的设备号变了，还挂载在原处：没有动过、删掉了一些的照常入库。一个都没有了的，也可能挂载成了另一块，请用户核对：容器里就是这样，宿主机上的存储没有接上时，挂载进来的是宿主机上的文件夹，可能还有一句说明。</summary>
    [Theory]
    [InlineData(0, "", true)]
    [InlineData(8, "", true)]
    [InlineData(12, "", false)]
    [InlineData(12, "看到它就是宿主机上没有接上", false)]
    public async Task StorageWithAnotherNumberAfterARestart_IsStillAttached(int removed, string note, bool isImported)
    {
        if (!CanProve) return;
        var folder = At("作品");
        var body = MountBody(folder);
        await StageAsync(folder, "我改过的");
        _storage.NestedDevice = "78";
        foreach (var file in Directory.GetFiles(body, "*.jpg", SearchOption.AllDirectories).Take(removed)) File.Delete(file);
        if (note != "") Write(Path.Combine(body, "说明.txt"), note);
        var draft = await LoadAsync(folder);
        if (!isImported)
        {
            Assert.Contains("可能没有接上（接好之后再试），也可能已经不用了", await CommitAsync(draft));
            draft.IsFileAccepted = true;
        }
        Assert.Null(await CommitAsync(draft));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>正文链接到一个挂载点上，挂载点和作品不在同一块盘上。断开之后那里只有一个占位的文件，和哪一块都对不上：也可能是重新启动之后设备号变了，请用户核对，不能当成都删掉了。</summary>
    [Fact]
    public async Task LinkToAMountPointOnAThirdDisk_IsLeftToTheUser()
    {
        if (!CanProve) return;
        var (folder, mount) = (At("作品"), Folder + "-挂载点");
        MoveFolder(MountBody(folder), mount);
        if (!TryLink(At("作品", "正文"), mount)) return;
        await StageAsync(folder, "我改过的");
        foreach (var chapter in Directory.GetDirectories(mount)) MoveFolder(chapter, $"{Folder}-断开的 {Path.GetFileName(chapter)}");
        Write(Path.Combine(mount, "没有挂载.txt"), "看到它就是存储没有挂载上");
        _storage.NestedDevice = "78"; // 露出来的那个文件夹在第三块盘上
        Assert.Contains("可能没有接上（接好之后再试），也可能已经不用了", await CommitAsync(await LoadAsync(folder)));
        Assert.Equal(0, await CountMediasAsync());
    }

    /// <summary>
    /// 专辑里有的是链接过来的：同一个文件夹里一半的歌在本机上，一半一个个链接到不提供标识的存储上；或者第二碟、第三碟都链接到同一块存储。有的链接断了，要等接回来。登记的时候就是断开的不影响。
    /// </summary>
    [Theory]
    [InlineData("songs")]
    [InlineData("discs")]
    [InlineData("always broken")]
    [InlineData("always broken, one of many")] // 多得合起来记，看不出是哪一个
    public async Task LinksThatNoLongerLead_AreWaitedFor(string what)
    {
        if (!CanProve) return;
        var (folder, away) = (At("专辑"), Folder + "-另一块存储");
        for (var i = 1; i <= 6; i++) Fill(folder, $"{i:00}.mp3", 9000 - i);
        for (var i = 1; i <= 90 && what.EndsWith("many"); i++) Fill(folder, $"短的/{i:00}.mp3", 900 - i);
        foreach (var disc in new[] { "CD2", "CD3" })
            for (var i = 7; i <= 9; i++) Fill(away, $"{disc}/{i:00}.mp3", 7000 - i);
        var names = what == "discs" ? new[] { "CD2", "CD3" } : ["07.mp3", "08.mp3", "09.mp3"];
        foreach (var name in names)
            if (!TryLink(Path.Combine(folder, name), Path.Combine(away, what == "discs" ? name : Path.Combine("CD2", name)))) return;
        _storage.Linked = [.. names.Select(name => Path.Combine(folder, name))];
        if (what != "discs") _storage.Alter = (path, found) => names.Contains(Path.GetFileName(path)) ? found with { Identity = null } : found;
        var (lost, returned) = (Path.Combine(away, what == "discs" ? "CD3" : Path.Combine("CD2", "09.mp3")), away + "-断开的");
        void Lose() { if (Directory.Exists(lost)) MoveFolder(lost, returned); else File.Move(lost, returned); }
        if (what.StartsWith("always broken")) Lose();
        await StageAsync(folder, "我改过的");
        if (!what.StartsWith("always broken"))
        {
            Lose();
            Assert.Contains(NotAttached(what == "discs" ? "CD3" : "09.mp3"), await CommitAsync(await LoadAsync(folder)));
            if (what == "discs") MoveFolder(returned, lost);
            else File.Move(returned, lost);
        }
        Assert.Null(await CommitAsync(await LoadAsync(folder)));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>
    /// 专辑里有一首链接到另一块存储上，它好好的，断了的是别的链接：链接过来的封面平常就不比；“最新”指着同一个文件夹里的另一首，那一首改了名、删掉了。都不是存储没有接上，照常入库。
    /// </summary>
    [Theory]
    [InlineData("cover")]
    [InlineData("renamed")]
    [InlineData("deleted")]
    public async Task OtherLinksThatNoLongerLead_AreNotWaitedFor(string what)
    {
        if (!CanProve) return;
        var (folder, away) = (At("专辑"), Folder + "-另一块存储");
        for (var i = 1; i <= 4; i++) Fill(folder, $"{i:00}.mp3", 9000 - i);
        var cover = Fill(away, "封面.jpg", 1000);
        _storage.Linked = [At("专辑", "05.mp3"), At("专辑", "封面.jpg")];
        if (!TryLink(_storage.Linked[0], Fill(away, "05.mp3", 7000)) || !TryLink(_storage.Linked[1], cover) || !TryLink(At("专辑", "最新.mp3"), "04.mp3")) return;
        await StageAsync(folder, "我改过的");
        Assert.True(SeenFile.HasApart((await ReadRowAsync(folder)).FileKey));
        if (what == "cover") File.Delete(cover);
        else if (what == "renamed") File.Move(At("专辑", "04.mp3"), At("专辑", "第 4 首.mp3"));
        else File.Delete(At("专辑", "04.mp3"));
        Assert.Null(await CommitAsync(await LoadAsync(folder)));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>正文单独挂载在里面，一直接着。识别之前就有一个链接是断开的：作品里的封面，或者 NAS 上的一首，写的是 NAS 自己的路径，在这台电脑上本来就打不开。什么都没有变，照常入库。</summary>
    [Theory]
    [InlineData("封面.jpg")]
    [InlineData("正文/主题曲.mp3")]
    public async Task LinkThatNeverLed_DoesNotStopTheImport(string link)
    {
        if (!CanProve) return;
        var folder = At("作品");
        MountBody(folder);
        if (!TryLink(Path.Combine(folder, link), Path.GetFullPath(Path.Combine(Folder, "..", "不在这台电脑上", Path.GetFileName(link))))) return;
        await StageAsync(folder, "我改过的");
        Assert.Null(await CommitAsync(await LoadAsync(folder)));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>链接过来的都和作品在同一块盘上：不另外记，指着的文件删掉了就是删掉了。</summary>
    [Fact]
    public async Task LinksOnTheSameDisk_AreNotWaitedFor()
    {
        var folder = At("专辑");
        for (var i = 1; i <= 4; i++) Fill(folder, $"{i:00}.mp3", 9000 - i);
        var song = Fill(Folder + "-别处", "05.mp3", 7000);
        if (!TryLink(At("专辑", "05.mp3"), song)) return;
        await StageAsync(folder, "我改过的");
        Assert.False(SeenFile.HasApart((await ReadRowAsync(folder)).FileKey));
        File.Delete(song);
        Assert.Null(await CommitAsync(await LoadAsync(folder)));
    }

    /// <summary>第二碟是本机上的文件夹，里面的每一首都链接到另一块存储上，那一块一直接着。用户删掉了链接、挪到了外面、换成了小一些的另一个版本，旁边还留着封面：只是整理过，最长的那一首没有动，照常入库。</summary>
    [Theory]
    [InlineData("deleted")]
    [InlineData("moved up")]
    [InlineData("smaller")]
    public async Task LinksTidiedWhileTheirStorageIsThere_AreNotWaitedFor(string what)
    {
        if (!CanProve) return;
        var (folder, away) = (At("专辑"), Folder + "-另一块存储");
        for (var i = 1; i <= 6; i++) Fill(folder, $"CD1/{i:00}.mp3", 9000 - i);
        Fill(folder, "CD2/封面.jpg", 1000);
        for (var i = 1; i <= 6; i++)
        {
            Fill(away, $"128k/{i:00}.mp3", 3000 - i);
            if (!TryLink(At("专辑", "CD2", $"{i:00}.mp3"), Fill(away, $"320k/{i:00}.mp3", 7000 - i))) return;
        }
        await StageAsync(folder, "我改过的");
        for (var i = 1; i <= 6; i++)
        {
            File.Delete(At("专辑", "CD2", $"{i:00}.mp3"));
            if (what == "moved up") TryLink(At("专辑", $"2-{i:00}.mp3"), Path.Combine(away, "320k", $"{i:00}.mp3"));
            if (what == "smaller") TryLink(At("专辑", "CD2", $"{i:00} [128k].mp3"), Path.Combine(away, "128k", $"{i:00}.mp3"));
        }
        Assert.Null(await CommitAsync(await LoadAsync(folder)));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>
    /// 歌都在里面单独挂载的存储上，本机上只有一张封面。用户点了识别，轮到之前断开了：说的是哪个文件夹的存储没有接上，不是换过内容，也不能照剩下的那张封面识别、登记。
    /// 已经有候选的接回来之后一点没有变，照常入库，没有标识的也不用再核对。断开之后挂载点里露出来以前残留的一首也一样。
    /// </summary>
    [Theory]
    [InlineData("", true)]
    [InlineData("none", true)]
    [InlineData("none", true, true)]
    [InlineData("", false)]
    [InlineData("none", false)]
    [InlineData("none", false, true)]
    public async Task BodyLostWhileTheRequestWaited_IsNotAReplacement(string storage, bool isKnown, bool hasLeftover = false)
    {
        if (storage != "") Mount(storage);
        else if (!CanProve) return;
        var (folder, body) = (At("作品"), At("作品", "正文"));
        Fill(folder, "封面.jpg", 1000);
        for (var i = 1; i <= 6; i++) Fill(body, $"{i:00}.mp3", 7000 + i);
        _storage.Nested = body;
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "站点上的"));
        if (isKnown) await IdentifyAsync(folder, isScan: true);
        var task = await SubmitAsync(folder, options: isKnown ? PickNumber() : null);
        var away = Detach(body);
        if (hasLeftover) Fill(body, "以前的.mp3", 7001);
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Contains("作品里面的“正文”所在的存储没有接上，请恢复连接后重试，不再用那一块的，先删掉这个空的文件夹或者断开的链接。", ReadMessage(task));
        Attach(body, away);
        if (!isKnown)
        {
            Assert.DoesNotContain("作品 = 站点上的", await RowsAsync());
            await IdentifyAsync(folder);
        }
        Assert.Equal(["作品 = 站点上的"], await RowsAsync());
        Assert.Null(await CommitAsync(await LoadAsync(folder)));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>正片在里面单独挂载的、不提供标识的存储上，本机上只有一首主题曲。断开着、程序没有开着的时候文件夹改了名，扫描过一遍：标识证明得了还是那个文件夹，记录和收藏马上跟过去，新的名字上不会又登记一条。</summary>
    [Theory]
    [InlineData("")]
    [InlineData("none")]
    public async Task FolderRenamedWhileItsMainPartWasLost_StillFollows(string inside)
    {
        if (!CanProve) return;
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "站点上的"));
        var (folder, renamed, name) = (At("作品"), At("改了名字"), "正片");
        Fill(folder, "主题曲.mp3", 1000);
        for (var i = 1; i <= 6; i++) Fill(folder, $"{name}/{i:00}.mp4", 7000 + i);
        if (inside == "none") _storage.Alter = (path, found) => path.Contains(name) ? found with { Identity = null } : found;
        _storage.Nested = Path.Combine(folder, name);
        await ImportAsync(folder, "我改过的");
        await FavoriteAllAsync();
        var away = Detach(Path.Combine(folder, name));
        MoveFolder(folder, renamed);
        await ScanAllAsync();
        Assert.Equal(["改了名字 = 我改过的"], await WorksAsync());
        Attach(Path.Combine(renamed, name), away);
        await ScanAllAsync();
        Assert.Equal(["改了名字 = 我改过的"], await WorksAsync());
        Assert.Equal([1], (await FavoritesAsync()).Select(media => media.Favorites));
    }

    /// <summary>
    /// 里面单独挂载的存储断开着、不再用了，看得到的已经是另一部，文件夹也改成了那一部的名字，程序没有开着：文件夹还是那一个，里面的不是，记录和收藏不能不说一声就跟过去。
    /// </summary>
    /// <param name="what">mount 是歌都在那一块上，原处放进去了另一部小一些的几首；local 是第二碟在那一块上，本机上的第一碟换成了另一部，最长的一首在第一碟里，longest lost 是在第二碟里：第二碟里还有扫描图、第一碟有六十首的也一样。</param>
    [Theory]
    [InlineData("mount", false)]
    [InlineData("mount", true)]
    [InlineData("local", false)]
    [InlineData("local", true)]
    [InlineData("local, longest lost", false)]
    [InlineData("local, longest lost", true)]
    [InlineData("local, scans and longest lost", false)]
    [InlineData("local of sixty, longest lost", false)]
    public async Task FolderRenamedAfterWhatIsThereBecameAnotherWork_DoesNotFollow(string what, bool isStaged)
    {
        if (!CanProve) return;
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("unmatched"));
        var (folder, renamed, disc) = (At("作品"), At("改了名字"), At("作品", "CD2"));
        if (what.StartsWith("local")) MountDisc(folder);
        else
        {
            Fill(folder, "封面.jpg", 1000);
            for (var i = 1; i <= 6; i++) Fill(disc, $"{i:00}.mp3", 7000 - i);
            _storage.Nested = disc;
        }
        if (what.EndsWith("lost")) Fill(disc, "07.mp3", 12000);
        for (var i = 1; i <= 12 && what.Contains("scans"); i++) Fill(disc, $"扫描图/{i:00}.jpg", 9000);
        for (var i = 7; i <= 60 && what.Contains("sixty"); i++) Fill(folder, $"CD1/{i:00}.mp3", 1000 + i);
        if (isStaged) await StageAsync(folder, "我改过的");
        else await ImportAsync(folder, "我改过的");
        await FavoriteAllAsync();
        Detach(disc);
        if (what != "mount") DeleteFolder(Path.Combine(folder, "CD1"));
        for (var i = 1; i <= 3; i++) Fill(folder, $"{(what == "mount" ? "CD2" : "CD1")}/另一部 {i}.mp3", 4000 + i, "另一部");
        MoveFolder(folder, renamed);
        await ScanAllAsync();
        Assert.Contains("作品 = 我改过的", await WorksAsync());
        Assert.DoesNotContain("改了名字 = 我改过的", await WorksAsync());
    }

    /// <summary>
    /// 第二碟在里面单独挂载的存储上，断开着。本机上第一碟的六首全部换成了另一张的，名字、大小和修改时间都一样，标识说得清是别的文件，文件夹又改了名：看得到的都不是它的了，记录和收藏不能跟过去，扫描两遍、第二碟接回来之后也一样，新的名字另外识别。
    /// 第一碟没有换过的马上跟过去，只有一条。
    /// </summary>
    /// <param name="longest">最长的那一首在第几碟。在第二碟的，接回来之后看得出还是那张专辑，只是第一碟换过。</param>
    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(1, false, false)]
    [InlineData(2, true, false)]
    public async Task VisibleDiscReplacedByAnotherOfTheSameSizesAndTimes_DoesNotFollow(int longest, bool isStaged, bool isReplaced = true)
    {
        if (!CanProve) return;
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("unmatched"));
        var (folder, renamed, disc) = (At("作品"), At("改了名字"), At("作品", "CD1"));
        var body = MountDisc(folder);
        if (longest == 2) Fill(body, "07.mp3", 12000);
        if (isStaged) await StageAsync(folder, "我改过的");
        else await ImportAsync(folder, "我改过的");
        await FavoriteAllAsync();
        var away = Detach(body);
        if (isReplaced)
        {
            MoveFolder(disc, Folder + "-原来的第一碟");
            foreach (var song in new DirectoryInfo(Folder + "-原来的第一碟").GetFiles())
                File.SetLastWriteTimeUtc(Fill(disc, song.Name, (int)song.Length / 3, "另一张"), song.LastWriteTimeUtc);
        }
        MoveFolder(folder, renamed);
        for (var again = 0; again < 2; again++)
        {
            await ScanAllAsync();
            if (isReplaced) Assert.Contains("作品 = 我改过的", await WorksAsync());
            else Assert.Equal(["改了名字 = 我改过的"], await WorksAsync());
        }
        Attach(Path.Combine(renamed, "CD2"), away);
        await ScanAllAsync();
        if (isReplaced && longest == 1) await IdentifyAsync(renamed); // 里面只有分碟的文件夹，扫描不会当成作品，由监视、用户自己来
        if (!isReplaced) Assert.Equal(["改了名字 = 我改过的"], await WorksAsync());
        else if (longest == 1) Assert.Equal(["作品 = 我改过的", "改了名字 = "], (await WorksAsync()).Order(StringComparer.Ordinal));
        if (!isStaged) Assert.Equal([1], (await FavoritesAsync()).Select(media => media.Favorites));
    }

    /// <summary>
    /// 游戏的语音在里面单独挂载的存储上，断开着。最大的是数据包，看不出是哪一类，平常和存档一样，变了不算。它换成了另一个游戏的，大小和时间都一样，文件夹又改了名：不能跟过去。
    /// 没有换过的、打过补丁还是那个文件的马上跟过去，多出来的存档不算。
    /// </summary>
    [Theory]
    [InlineData("replaced")]
    [InlineData("played")]
    [InlineData("patched")]
    public async Task VisibleGameDataReplacedWhileItsVoicesWereLost_DoesNotFollow(string what)
    {
        if (!CanProve) return;
        Write(At("说明.txt"), "这里还有别的");
        var (folder, renamed) = (At("游戏"), At("改了名字"));
        var data = Fill(folder, "data.xp3", 12000);
        Fill(folder, "Game.exe", 3000);
        for (var i = 1; i <= 6; i++) Fill(folder, $"voice/{i:00}.ogg", 7000 - i);
        _storage.Nested = At("游戏", "voice");
        await StageAsync(folder, "我改过的");
        Detach(At("游戏", "voice"));
        if (what == "replaced")
        {
            var time = File.GetLastWriteTimeUtc(data);
            File.Move(data, Folder + "-原来的.xp3");
            File.SetLastWriteTimeUtc(Fill(folder, "data.xp3", 12000, "另一个"), time);
        }
        else if (what == "patched") File.AppendAllText(data, "补丁");
        Fill(folder, "存档1.sav", 300);
        MoveFolder(folder, renamed);
        for (var again = 0; again < 2; again++)
        {
            await ScanAllAsync();
            Assert.Equal(what == "replaced", (await WorksAsync()).Contains("游戏 = 我改过的"));
            Assert.Equal(what != "replaced", (await WorksAsync()).Contains("改了名字 = 我改过的"));
        }
    }

    /// <summary>第二碟断开着，里面有最长的那一首。本机上第一碟有一首改过标签，长了一点，还是那个文件；文件夹又改了名：看得到的都是它的，马上跟过去，不用等接回来。</summary>
    [Fact]
    public async Task VisibleSongRetaggedWhileADiscWasLost_StillFollows()
    {
        if (!CanProve) return;
        Write(At("说明.txt"), "这里还有别的");
        var (folder, renamed) = (At("作品"), At("改了名字"));
        var body = MountDisc(folder);
        Fill(body, "07.mp3", 12000);
        await StageAsync(folder, "我改过的");
        Detach(body);
        File.AppendAllText(At("作品", "CD1", "03.mp3"), "标签");
        MoveFolder(folder, renamed);
        await ScanAllAsync();
        Assert.Equal(["改了名字 = 我改过的"], await WorksAsync());
    }

    /// <summary>最长的那一首链接到不提供标识的存储上，识别的时候取过样本。第二碟断开着，那一首换成了一样长、时间也一样的另一首，文件夹又改了名：样本不一样，不跟过去。没有换过的跟过去。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LinkedSongReplacedWhileADiscWasLost_DoesNotFollow(bool isReplaced)
    {
        if (!CanProve) return;
        Write(At("说明.txt"), "这里还有别的");
        var (folder, renamed, song) = (At("作品"), At("改了名字"), Fill(Folder + "-别处", "00.mp3", 12000));
        var body = MountDisc(folder);
        DeleteFolder(At("作品", "CD1"));
        if (!TryLink(At("作品", "00.mp3"), song)) return;
        _storage.Alter = (path, found) => Path.GetFileName(path) == "00.mp3" ? found with { Identity = null } : found;
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "站点上的"));
        await IdentifyAsync(folder);
        Assert.NotEqual("", SeenFile.ReadSample((await ReadRowAsync(folder)).FileKey) ?? "");
        Detach(body);
        if (isReplaced)
        {
            var time = File.GetLastWriteTimeUtc(song);
            File.SetLastWriteTimeUtc(Write(song, new string('另', 12000)), time);
        }
        MoveFolder(folder, renamed);
        await ScanAllAsync();
        Assert.Equal(isReplaced ? ["作品 = 站点上的", "改了名字 = 站点上的"] : ["改了名字 = 站点上的"], (await WorksAsync()).Where(row => row.EndsWith("站点上的")).Order(StringComparer.Ordinal)); // 换上来的另外识别
    }

    /// <summary>标识证明不了的存储上（Windows 上的 Samba），里面那一块断开着的时候文件夹改了名，扫描过一遍：看得到的都没有变，记录和收藏马上跟过去，挂载点里残留着几个也一样，接回来之后还是那一条。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WeakFolderRenamedWhileItsBodyWasLost_StillFollows(bool hasLeftovers)
    {
        Mount("reused name");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "站点上的"));
        var (folder, renamed, body) = (At("作品"), At("改了名字"), At("作品", "正文"));
        Fill(folder, "主题曲.mp3", 3000);
        for (var i = 1; i <= 12; i++) Fill(body, $"{i:00}.epub", 3000 + i);
        _storage.Nested = body;
        await ImportAsync(folder, "我改过的");
        await FavoriteAllAsync();
        var away = Detach(body);
        if (hasLeftovers) foreach (var i in new[] { 1, 2 }) File.Copy(Path.Combine(away, $"{i:00}.epub"), Path.Combine(body, $"{i:00}.epub"));
        MoveFolder(folder, renamed);
        await ScanAllAsync();
        Assert.Equal(["改了名字 = 我改过的"], await WorksAsync());
        Attach(Path.Combine(renamed, "正文"), away);
        await ScanAllAsync();
        Assert.Equal(["改了名字 = 我改过的"], await WorksAsync());
        Assert.Equal([1], (await FavoritesAsync()).Select(media => media.Favorites));
    }

    /// <summary>同上，正片就在断开的那一块上，看得到的只有一首主题曲：同一个社团的另一部里也可能有，标识又证明不了，不能马上跟过去。接回来再扫描一遍就跟过去，只有一条。</summary>
    [Fact]
    public async Task WeakFolderRenamedWhileItsMainPartWasLost_FollowsOnceItIsBack()
    {
        Mount("reused name");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("unmatched"));
        var (folder, renamed, body) = (At("作品"), At("改了名字"), At("作品", "正片"));
        Fill(folder, "主题曲.mp3", 1000);
        for (var i = 1; i <= 6; i++) Fill(body, $"{i:00}.mp4", 7000 + i);
        _storage.Nested = body;
        await ImportAsync(folder, "我改过的");
        await FavoriteAllAsync();
        var away = Detach(body);
        MoveFolder(folder, renamed);
        await ScanAllAsync();
        Assert.Contains("作品 = 我改过的", await WorksAsync());
        Attach(Path.Combine(renamed, "正片"), away);
        await ScanAllAsync();
        Assert.Equal(["改了名字 = 我改过的"], await WorksAsync());
        Assert.Equal([1], (await FavoritesAsync()).Select(media => media.Favorites));
    }

    /// <summary>不提供标识的那一块断开了，挂载点里残留着一张，入库的时候请用户核对。他看出来是没有接上，接回来再入库：里面一点没有变，不用再问，更不能说换过。</summary>
    [Fact]
    public async Task LeftoverUnderTheMountPoint_IsForgottenOnceTheStorageIsBack()
    {
        Mount("none");
        var folder = At("作品");
        var body = MountBody(folder);
        await StageAsync(folder, "我改过的");
        var (away, before) = (Detach(body), (await ReadRowAsync(folder)).FileKey);
        Fill(body, "以前的.jpg", 3000, "第一套");
        Assert.Contains("可能没有接上（接好之后再试），也可能已经不用了", await CommitAsync(await LoadAsync(folder)));
        Assert.Equal(before, (await ReadRowAsync(folder)).FileKey);
        Attach(body, away);
        Assert.Null(await CommitAsync(await LoadAsync(folder)));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>正在识别，刚刚列完里面的文件，那一块就断开了：看得出里面有的在另一块存储上，之后断开着的时候不能当成都删掉了。</summary>
    [Fact]
    public async Task BodyLostWhileItWasBeingLookedAt_IsNotForgotten()
    {
        Mount("none");
        var (folder, isLost) = (At("作品"), false);
        var body = MountBody(folder);
        var look = _storage.Alter!;
        _storage.Alter = (path, found) =>
        {
            if (isLost || !path.EndsWith("005.jpg")) return look(path, found);
            isLost = true;
            Detach(body);
            return new(PathState.Missing, IsFolder: false, null);
        };
        await StageAsync(folder, "我改过的");
        Assert.True(isLost);
        Assert.Contains(NotAttached("正文"), await CommitAsync(await LoadAsync(folder)));
        Assert.Equal(0, await CountMediasAsync());
    }

    /// <summary>长篇漫画，本机上有六十话，番外放在里面单独挂载的存储上，比别的都小。只断开那一块，也要等接回来。</summary>
    [Fact]
    public async Task SmallPartBesideSixtyChaptersWasLost_IsWaitedFor()
    {
        Mount("none");
        var (folder, body) = (At("漫画"), At("漫画", "番外"));
        for (var chapter = 1; chapter <= 60; chapter++) Fill(folder, $"第{chapter:00}话/01.jpg", 300 + chapter);
        Fill(body, "01.jpg", 200);
        _storage.Nested = body;
        await StageAsync(folder, "我改过的");
        Detach(body);
        Assert.Contains(NotAttached("番外"), await CommitAsync(await LoadAsync(folder)));
        Assert.Equal(0, await CountMediasAsync());
    }

    /// <summary>正文链接到 NAS 上的文件夹。重新启动之后 NAS 的设备号变了，用户又删掉了很大的那一种格式，留下来的只有一点：看不出是不是断开了，请用户核对，他说还是这部作品就入库，不能一直卡着。</summary>
    /// <param name="left">留下的每一个多大，删掉的每一个 20000 个字。</param>
    [Theory]
    [InlineData(2000)]
    [InlineData(100)]
    public async Task LinkedFolderWithAnotherNumber_CanStillBeChecked(int left)
    {
        if (!CanProve) return;
        var (folder, away) = (At("专辑"), Folder + "-另一块存储");
        for (var i = 1; i <= 6; i++) Fill(folder, $"CD1/{i:00}.mp3", 30000 + i);
        for (var i = 1; i <= 6; i++) Fill(away, $"{i:00}.wav", 20000 + i);
        for (var i = 1; i <= 6; i++) Fill(away, $"{i:00}.mp3", left + i);
        if (!TryLink(At("专辑", "正文"), away)) return;
        _storage.Linked = [At("专辑", "正文")];
        await StageAsync(folder, "我改过的");
        _storage.NestedDevice = "78";
        foreach (var file in Directory.GetFiles(away, "*.wav")) File.Delete(file);
        var draft = await LoadAsync(folder);
        Assert.Contains("可能没有接上（接好之后再试），也可能已经不用了", await CommitAsync(draft));
        draft.IsFileAccepted = true;
        Assert.Null(await CommitAsync(draft));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>正文所在的存储断开着，程序没有开着的时候文件夹改了名。标识证明得了还是那个文件夹，记录和收藏照样跟过去，不然留在已经没有了的名字上；候选跟过去之后也要等接回来才入库。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FolderRenamedWhileItsBodyWasLost_StillFollows(bool isStaged)
    {
        if (!CanProve) return;
        var (folder, renamed) = (At("作品"), At("改了名字"));
        var body = MountBody(folder);
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("unmatched"));
        if (isStaged) await StageAsync(folder, "我改过的");
        else await ImportAsync(folder, "我改过的");
        await FavoriteAllAsync();
        var away = Detach(body);
        MoveFolder(folder, renamed);
        await ScanAllAsync();
        Assert.Equal(["改了名字 = 我改过的"], await WorksAsync());
        if (isStaged) Assert.Contains(NotAttached("正文"), await CommitAsync(await LoadAsync(renamed)));
        Attach(Path.Combine(renamed, "正文"), away);
        if (isStaged) Assert.Null(await CommitAsync(await LoadAsync(renamed)));
        Assert.Equal(["改了名字 = 我改过的"], await WorksAsync());
        Assert.Equal(1, await CountMediasAsync());
    }
}
