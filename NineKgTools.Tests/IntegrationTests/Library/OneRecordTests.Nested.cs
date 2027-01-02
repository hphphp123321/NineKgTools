using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media.Source;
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

    // 那里换成了另一个空的文件夹
    private void Replace(string folder)
    {
        MoveFolder(folder, $"{Folder}-换下来的 {Path.GetFileName(folder)}");
        Directory.CreateDirectory(folder);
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

    /// <summary>测不测得了没有权限的样子：Windows 上的权限不是这样设的，root 什么都列得出来。</summary>
    private static bool CanDeny => !OperatingSystem.IsWindows() && Environment.UserName != "root";

    private static void SetMode(string folder, UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute)
    {
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(folder, mode);
    }

    /// <summary>
    /// 正文所在的文件夹还在、也还接着，只是没有权限看里面有什么：和删掉了不一样，不入库，同一批的别的照常。这时扫描过、重新识别过，候选和记着的都不变。恢复之后再入库，只有一条。本机上的文件夹也一样。
    /// </summary>
    /// <param name="where">mounted 是正文在里面单独挂载的存储上，beside 是就在本机上，chapters 是里面的三话都看不了。</param>
    /// <param name="mode">还剩下什么权限：只能进去、列不出来，只列得出名字、进不去，什么都没有。</param>
    [Theory]
    [InlineData("mounted", false, UnixFileMode.UserExecute)]
    [InlineData("mounted", true, UnixFileMode.UserExecute)]
    [InlineData("mounted", false, UnixFileMode.UserRead)]
    [InlineData("mounted, chapters", false, UnixFileMode.None)]
    [InlineData("beside", false, UnixFileMode.UserExecute)]
    [InlineData("beside", true, UnixFileMode.UserExecute)]
    [InlineData("beside", false, UnixFileMode.UserRead)]
    [InlineData("beside", true, UnixFileMode.None)]
    [InlineData("beside, chapters", false, UnixFileMode.UserExecute)]
    [InlineData("beside, chapters", false, UnixFileMode.UserRead)]
    public async Task BodyThatCannotBeListed_IsNotTakenAsRemoved(string where, bool isWriting, UnixFileMode mode)
    {
        if (!CanProve || !CanDeny) return;
        var (folder, other) = (At("作品"), Write(At("别的.mp3"), "别的作品"));
        var body = MountBody(folder);
        if (!where.StartsWith("mounted")) _storage.Nested = null;
        await StageAsync(folder, "我改过的");
        await StageAsync(other, "别的");
        var (draft, before, denied) = (await LoadAsync(folder), await ReadRowAsync(folder), where.EndsWith("chapters") ? Directory.GetDirectories(body) : [body]);
        var notice = "没有权限读取作品里面的“正文" + (where.EndsWith("chapters") ? Path.DirectorySeparatorChar + "第" : "”");
        void Deny() => Array.ForEach(denied, part => SetMode(part, mode));
        try
        {
            if (isWriting) _beforeWriting = () => { Deny(); return Task.CompletedTask; };
            else Deny();
            var items = (await Root.GetRequiredService<PendingBatchService>().ApproveAsync([draft, await LoadAsync(other)])).Items;
            Assert.Equal([false, true], items.Select(item => item.Success));
            Assert.Contains(isWriting ? "内容读不到了" : notice, items[0].Message);

            Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "站点上的"));
            await ScanAllAsync();
            await IdentifyAsync(folder);
            Assert.False(await Use<SourceService>().RunAsync(s => s.RefreshSeenAsync(folder, default)));
            Assert.Contains("不能手动添加：" + notice, (await Assert.ThrowsAsync<MediaConflictException>(() => Use<FilesService>().RunAsync(s => s.BeginManualAddAsync(folder)))).Message);
            Assert.Equal((before.Id, before.FileKey), ((await ReadRowAsync(folder)).Id, (await ReadRowAsync(folder)).FileKey));
            Assert.Equal(["作品 = 我改过的", "别的.mp3 = 别的"], await RowsAsync());
            Assert.Equal(1, await CountMediasAsync());
        }
        finally { Array.ForEach(denied, part => SetMode(part)); }
        Assert.Null(await CommitAsync(await LoadAsync(folder)));
        Assert.Equal(["作品 = 我改过的", "别的.mp3 = 别的"], await RowsAsync());
        Assert.Equal(2, await CountMediasAsync());
    }

    /// <summary>
    /// 正文链接到别处的文件夹，或者是一本本链接过去的。那里后来没有权限进去了，链接指着的在不在都不知道：同上。
    /// </summary>
    /// <param name="isTarget">是指着的文件夹自己没有权限，不然是放着它的那一个。</param>
    /// <param name="isApart">别处在另一块存储上。说的也是没有权限，不能叫用户去恢复连接、删掉链接。</param>
    [Theory]
    [InlineData("folder", true, false)]
    [InlineData("folder", false, false)]
    [InlineData("files", false, false)]
    [InlineData("folder", true, true)]
    [InlineData("folder", false, true)]
    [InlineData("files", false, true)]
    public async Task LinkedBodyThatCannotBeListed_IsNotTakenAsRemoved(string what, bool isTarget, bool isApart)
    {
        if (!CanProve || !CanDeny) return;
        var (folder, target) = (At("作品"), Path.Combine(Folder + "-别处", "私人", "正文"));
        Fill(folder, "广告.mp4", 3000);
        for (var i = 1; i <= 6; i++) Fill(target, $"{i:00}.epub", 9000 + i);
        if (what == "folder") Directory.CreateSymbolicLink(At("作品", "正文"), target);
        else for (var i = 1; i <= 6; i++) File.CreateSymbolicLink(At("作品", $"{i:00}.epub"), Path.Combine(target, $"{i:00}.epub"));
        if (isApart) _storage.Linked = what == "folder" ? [At("作品", "正文")] : [.. Enumerable.Range(1, 6).Select(i => At("作品", $"{i:00}.epub"))];
        await StageAsync(folder, "我改过的");
        var denied = isTarget ? target : Path.GetDirectoryName(target)!;
        SetMode(denied, UnixFileMode.None);
        try { Assert.Contains(what == "folder" ? "没有权限读取作品里面的“正文”，没有入库" : ".epub”，没有入库", await CommitAsync(await LoadAsync(folder))); }
        finally { SetMode(denied); }
        Assert.Null(await CommitAsync(await LoadAsync(folder)));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>
    /// 两碟的专辑，第二碟单独挂载着、还接着，只是整个没有权限看，或者它自己列得出来、歌都在里面没有权限看的文件夹里：和没有接上一样，要等，同一批的别的照常。最长的那一首在第一碟里，好好的。
    /// </summary>
    /// <param name="inside">第二碟的歌放在里面的哪个文件夹，没有权限的是它。</param>
    [Theory]
    [InlineData("", false)]
    [InlineData("", true)]
    [InlineData("曲目", false)]
    [InlineData("曲目", true)]
    public async Task SecondDiscThatCannotBeListed_WaitsUntilItCan(string inside, bool isWriting)
    {
        if (!CanProve || !CanDeny) return;
        var (folder, other) = (At("专辑"), Write(At("别的.mp3"), "别的作品"));
        var songs = MountDisc(folder);
        if (inside != "")
        {
            songs = Path.Combine(songs, inside);
            MoveFolder(_storage.Nested!, Folder + "-歌");
            Directory.CreateDirectory(_storage.Nested!);
            MoveFolder(Folder + "-歌", songs);
        }
        await StageAsync(folder, "我改过的");
        await StageAsync(other, "别的");
        var (draft, before) = (await LoadAsync(folder), await ReadRowAsync(folder));
        if (isWriting) _beforeWriting = () => { SetMode(songs, UnixFileMode.UserExecute); return Task.CompletedTask; };
        else SetMode(songs, UnixFileMode.UserExecute);
        try
        {
            var items = (await Root.GetRequiredService<PendingBatchService>().ApproveAsync([draft, await LoadAsync(other)])).Items;
            Assert.Equal([false, true], items.Select(item => item.Success));
            Assert.Contains(isWriting ? "内容读不到了" : $"没有权限读取作品里面的“{Path.Combine("CD2", inside).TrimEnd(Path.DirectorySeparatorChar)}”，没有入库", items[0].Message);
            var after = await ReadRowAsync(folder);
            Assert.Equal((before.Id, before.FileKey), (after.Id, after.FileKey));
        }
        finally { SetMode(songs); }
        _beforeWriting = null;
        Assert.Null(await CommitAsync(await LoadAsync(folder)));
        Assert.Equal(["专辑 = 我改过的", "别的.mp3 = 别的"], await RowsAsync());
        Assert.Equal(2, await CountMediasAsync());
    }

    /// <summary>正文没有权限看了，正好又放进来一张封面、一页说明：说的是没有权限，不是换过了，不然再点一次就少了正文入了库。又放进来的有一大半那么多，看着就是另一部，请用户核对。</summary>
    [Theory]
    [InlineData("封面.jpg", 9000, "没有权限读取作品里面的“正文”")]
    [InlineData("说明.pdf", 9000, "没有权限读取作品里面的“正文”")]
    [InlineData("另一部.pdf", 90000, "不一样了")]
    public async Task BodyThatCannotBeListedBesideWhatWasPutIn_IsExplained(string added, int size, string expected)
    {
        if (!CanProve || !CanDeny) return;
        var folder = At("作品");
        var body = MountBody(folder);
        _storage.Nested = null;
        var draft = await OpenAsync("form", folder);
        Fill(folder, added, size);
        SetMode(body, UnixFileMode.UserExecute);
        try { Assert.Contains(expected, await CommitAsync(draft)); }
        finally { SetMode(body); }
    }

    /// <summary>
    /// 专辑的第一碟没有权限看了，旁边又放进来一段 PV、一套扫描图。大部分还在那个文件夹里：不能照剩下的重新填、重新识别，把记着整张的、用户改过的换掉。没有匹配上过的，后台扫描也不能照剩下的入库。
    /// </summary>
    [Theory]
    [InlineData("", true)]
    [InlineData("PV.mp4", true)]
    [InlineData("扫描图", true)]
    [InlineData("扫描图", false)]
    [InlineData("扫描图", true, 9000)]
    public async Task AlbumMostlyInADeniedFolder_IsNotRecordedAgainOnceSomethingIsPutIn(string added, bool isStaged, int size = 1000)
    {
        if (!CanProve || !CanDeny) return;
        var (folder, denied) = (At("专辑"), At("专辑", "CD1"));
        for (var i = 1; i <= 6; i++) Fill(folder, $"CD1/{i:00}.mp3", 9000 + i);
        Fill(folder, "序曲.mp3", 1000);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("unmatched"));
        if (isStaged) await StageAsync(folder, "我改过的");
        else await IdentifyAsync(folder);
        var before = await ReadRowAsync(folder);
        if (added == "PV.mp4") Fill(folder, added, 3000, "后来的");
        if (added == "扫描图") for (var i = 1; i <= 12; i++) Fill(folder, $"扫描图/{i:00}.jpg", size + i, "后来的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "站点上的"));
        SetMode(denied, UnixFileMode.None);
        try
        {
            Assert.Contains("没有权限读取作品里面的“CD1”", (await Assert.ThrowsAsync<MediaConflictException>(() => Use<FilesService>().RunAsync(s => s.BeginManualAddAsync(folder)))).Message);
            await IdentifyAsync(folder, isScan: !isStaged, isImported: !isStaged);
        }
        finally { SetMode(denied); }
        Assert.Equal((before.FileKey, 0), ((await ReadRowAsync(folder)).FileKey, await CountMediasAsync()));
        Assert.Equal([isStaged ? "专辑 = 我改过的" : "专辑 = "], await RowsAsync());
    }

    /// <summary>用户给专辑填了编号，排队的时候第一碟没有权限看了，旁边又放进来一套扫描图：说的是没有权限，不是换成了别的、编号不能用了。</summary>
    [Theory]
    [InlineData(1000)]
    [InlineData(9000)]
    public async Task QueuedAlbumOfWhichADiscIsDenied_IsNotSaidToBeReplaced(int size)
    {
        if (!CanProve || !CanDeny) return;
        var (folder, denied) = (At("专辑"), At("专辑", "CD1"));
        for (var i = 1; i <= 6; i++) Fill(folder, $"CD1/{i:00}.mp3", 9000 + i);
        for (var i = 1; i <= 3; i++) Fill(folder, $"CD2/{i:00}.mp3", 8000 + i);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "用户选的"));
        var task = await SubmitAsync(folder, options: PickNumber());
        for (var i = 1; i <= 12; i++) Fill(folder, $"扫描图/{i:00}.png", size + i, "后来的");
        SetMode(denied, UnixFileMode.None);
        try { await Runner.ExecuteTaskAsync(task, null); }
        finally { SetMode(denied); }
        Assert.Contains("没有权限读取作品里面的“CD1”", ReadMessage(task));
    }

    /// <summary>漫画三话里有一话没有权限看，别的都还在：照看得到的重新填，页数多得合起来记的也一样。</summary>
    [Theory]
    [InlineData(45)]
    [InlineData(90)]
    public async Task ComicOfWhichAChapterCannotBeListed_CanBeFilledInAgain(int count)
    {
        if (!CanProve || !CanDeny) return;
        var (folder, denied) = (At("作品"), At("作品", "第2话"));
        for (var i = 1; i <= count; i++) Fill(folder, $"第{i % 3 + 1}话/{i:000}.jpg", 3000 + i);
        await StageAsync(folder, "我改过的");
        SetMode(denied, UnixFileMode.None);
        try { await Use<FilesService>().RunAsync(s => s.BeginManualAddAsync(folder)); }
        finally { SetMode(denied); }
    }

    /// <summary>用户核对过的漫画，一千多页，入库的时候有一话没有权限看：说没有权限，不能说又变过了，不然他再点一次头，记下的就只有看得到的。</summary>
    [Theory]
    [InlineData(900)]
    [InlineData(1200)]
    public async Task CheckedComicOfWhichAChapterCannotBeListed_IsNotToBeCheckedAgain(int count)
    {
        if (!CanProve || !CanDeny) return;
        var (folder, denied) = (At("作品"), At("作品", "第2话"));
        void Draw(string work, int size) { for (var i = 1; i <= count; i++) Fill(folder, $"第{i % 3 + 1}话/{i:0000}.jpg", size + i % 7, work); }
        Draw("第一套", 20);
        var draft = await OpenAsync("form", folder);
        DeleteFolder(folder);
        Draw("第二套", 30);
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        draft.IsFileAccepted = true;
        SetMode(denied, UnixFileMode.None);
        try { Assert.Contains("没有权限读取作品里面的“第2话”，没有入库", await CommitAsync(draft)); }
        finally { SetMode(denied); }
        draft.IsFileAccepted = true;
        Assert.Null(await CommitAsync(draft));
    }

    /// <summary>挂载点自己不让别人看，免得没有接上的时候写到里面去。那一块断开了，说的还是没有接上，改权限没有用。</summary>
    [Fact]
    public async Task ClosedMountPointThatCannotBeListed_IsSaidToBeDetached()
    {
        if (!CanProve || !CanDeny) return;
        var folder = At("作品");
        var body = MountBody(folder);
        await StageAsync(folder, "我改过的");
        var away = Detach(body);
        SetMode(body, UnixFileMode.None);
        try { Assert.Contains(NotAttached("正文"), await CommitAsync(await LoadAsync(folder))); }
        finally { SetMode(body); }
        Attach(body, away);
        Assert.Null(await CommitAsync(await LoadAsync(folder)));
    }

    /// <summary>三话里只有一话没有权限看，别的都还是它的，认得出来：照常入库，也能重新填。入库的大小、记下的内容都是整部的，监视不会照剩下的重新记。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OneChapterThatCannotBeListed_DoesNotStopTheImport(bool isApart)
    {
        if (!CanProve || !CanDeny) return;
        var folder = At("作品");
        var chapter = Path.Combine(MountBody(folder), "第2话");
        if (!isApart) _storage.Nested = null;
        await StageAsync(folder, "我改过的");
        var before = (await ReadRowAsync(folder)).FileKey;
        SetMode(chapter, UnixFileMode.UserExecute);
        try
        {
            await Use<FilesService>().RunAsync(s => s.BeginManualAddAsync(folder));
            Assert.Null(await CommitAsync(await LoadAsync(folder)));
            Assert.False(await Use<SourceService>().RunAsync(s => s.RefreshSeenAsync(folder, default)));
        }
        finally { SetMode(chapter); }
        Assert.Equal((before, 1), ((await ReadRowAsync(folder)).FileKey, await CountMediasAsync()));
    }

    /// <summary>游戏里最大的是数据包，看不出是哪一类。后来多出来一个没有权限看的文件夹，看到过的一个都没有少：能重新填，也能入库。</summary>
    [Fact]
    public async Task GameBesideAFolderThatCannotBeListed_CanBeFilledInAgain()
    {
        if (!CanProve || !CanDeny) return;
        var folder = At("游戏");
        Fill(folder, "data.xp3", 60000);
        Fill(folder, "Game.exe", 6000);
        for (var i = 1; i <= 4; i++) Fill(folder, $"bgm/{i:00}.ogg", 3000 + i);
        await StageAsync(folder, "我改过的");
        var denied = Directory.CreateDirectory(At("游戏", "存档")).FullName;
        SetMode(denied, UnixFileMode.None);
        try
        {
            await Use<FilesService>().RunAsync(s => s.BeginManualAddAsync(folder));
            Assert.Null(await CommitAsync(await LoadAsync(folder)));
        }
        finally { SetMode(denied); }
    }

    /// <summary>用户核对过的，入库的时候有一部分没有权限看，只是三话里的一话也算：不能说又变过了、再请他核对一次，不然他再点一次头，记下的就只有看得到的那些了。恢复之后照常入库。</summary>
    [Theory]
    [InlineData("正文")]
    [InlineData("正文/第2话")]
    public async Task CheckedWorkOfWhichAPartCannotBeListed_IsNotToBeCheckedAgain(string denied)
    {
        if (!CanProve || !CanDeny) return;
        var folder = At("作品");
        var body = MountBody(folder);
        _storage.Nested = null;
        var draft = await OpenAsync("form", folder);
        DrawBody(body, 12, 3500, "第二套");
        _storage.Nested = null;
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        draft.IsFileAccepted = true;
        SetMode(Path.Combine(folder, denied), UnixFileMode.UserExecute);
        try { Assert.Contains($"没有权限读取作品里面的“{denied}”，没有入库", await CommitAsync(draft)); }
        finally { SetMode(Path.Combine(folder, denied)); }
        Assert.Equal(0, await CountMediasAsync());
        draft.IsFileAccepted = true;
        Assert.Null(await CommitAsync(draft));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>用户核对过的一个都没有少，里面又多出来一个没有权限看的文件夹：照他说的入库。</summary>
    [Fact]
    public async Task CheckedWorkBesideAFolderThatCannotBeListed_IsImported()
    {
        if (!CanProve || !CanDeny) return;
        var folder = At("作品");
        for (var i = 1; i <= 3; i++) Fill(folder, $"{i:00}.mp3", 9000 + i);
        var draft = await OpenAsync("form", folder);
        foreach (var song in Directory.GetFiles(folder)) File.Delete(song);
        for (var i = 1; i <= 3; i++) Fill(folder, $"{i:00}.mp3", 8000 + i, "另一张");
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        draft.IsFileAccepted = true;
        var denied = Directory.CreateDirectory(At("作品", "私人")).FullName;
        SetMode(denied, UnixFileMode.None);
        try { Assert.Null(await CommitAsync(draft)); }
        finally { SetMode(denied); }
    }

    /// <summary>用户核对过之后又放进来一首新的，原来的一首没少，里面又多了一个没有权限看的文件夹：说的是内容又变了，和权限没有关系。再核对一次就入库。</summary>
    [Fact]
    public async Task SongAddedToACheckedAlbumBesideAPrivateFolder_IsSaidToBeAChange()
    {
        if (!CanProve || !CanDeny) return;
        var (folder, denied) = (At("专辑"), At("专辑", "私人"));
        void Put(string work, int size)
        {
            for (var i = 1; i <= 6; i++)
            {
                File.Delete(Path.Combine(folder, $"{i:00}.mp3"));
                Fill(folder, $"{i:00}.mp3", size + i, work);
            }
        }
        Directory.CreateDirectory(folder);
        Put("第一张", 9000);
        var draft = await OpenAsync("form", folder);
        Put("第二张", 9700);
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        draft.IsFileAccepted = true;
        Fill(folder, "07.mp3", 5000, "新的");
        Directory.CreateDirectory(denied);
        SetMode(denied, UnixFileMode.None);
        try
        {
            Assert.Contains("内容又变了，没有入库", await CommitAsync(draft));
            draft.IsFileAccepted = true;
            Assert.Null(await CommitAsync(draft));
        }
        finally { SetMode(denied); }
    }

    /// <summary>第二碟单独挂载着，一直接着，用户删掉了里面的大半。专辑里还有一个没有权限看的文件夹，在本机上：删掉的不在它里面，照常入库。</summary>
    [Fact]
    public async Task SongsDeletedFromAMountBesideAPrivateFolder_AreNotWaitedFor()
    {
        if (!CanProve || !CanDeny) return;
        var folder = At("专辑");
        var (disc, denied) = (MountDisc(folder), At("专辑", "私人"));
        await StageAsync(folder, "我改过的");
        foreach (var i in new[] { 1, 2, 3, 4 }) File.Delete(Path.Combine(disc, $"{i:00}.mp3"));
        Directory.CreateDirectory(denied);
        SetMode(denied, UnixFileMode.None);
        try { Assert.Null(await CommitAsync(await LoadAsync(folder))); }
        finally { SetMode(denied); }
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>等着确认的那一部删掉了，同一个名字放进来另一部，一张专辑、小得多的一张、只有一首的、一套图、几十篇短文都一样，原来的是几十页漫画、合起来记的也一样，里面有一个没有权限看的文件夹：看得到的照常识别、重新填，不能一直卡在旧的那一份上。</summary>
    [Theory]
    [InlineData(".mp3")]
    [InlineData(".mp3", 3, 3, 2000)]
    [InlineData(".mp3", 1, 3, 9500)]
    [InlineData(".jpg")]
    [InlineData(".txt")]
    [InlineData(".jpg", 60, 90)]
    public async Task AnotherWorkBesideAFolderThatCannotBeListed_CanBeIdentified(string extension, int count = 30, int then = 3, int size = 4000)
    {
        if (!CanProve || !CanDeny) return;
        var folder = At("作品");
        for (var i = 1; i <= then; i++) Fill(folder, then > 3 ? $"{i:00}.jpg" : $"{i:00}.mp3", 9000 + i);
        await StageAsync(folder, "旧的资料");
        DeleteFolder(folder);
        for (var i = 1; i <= count; i++) Fill(folder, $"新 {i:00}{extension}", size + i, "另一部");
        var denied = Directory.CreateDirectory(At("作品", "私人")).FullName;
        SetMode(denied, UnixFileMode.None);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "站点上的"));
        try
        {
            await Use<FilesService>().RunAsync(s => s.BeginManualAddAsync(folder));
            var task = await SubmitAsync(folder);
            await Runner.ExecuteTaskAsync(task, null);
            Assert.DoesNotContain("没有权限", ReadMessage(task));
            if (extension == ".mp3") Assert.Equal(["作品 = 站点上的"], await RowsAsync()); // 测试用的站点只认得音声
        }
        finally { SetMode(denied); }
    }

    /// <summary>三首歌都还在，旁边的歌词本没有了，又多出来一个没有权限看的文件夹：歌词本可能在它里面，不入库。那是别人私有的、他自己也看不了的话，可以照现在的重新填。</summary>
    [Fact]
    public async Task BookletThatMayBeInADeniedFolder_LeavesAWayOut()
    {
        if (!CanProve || !CanDeny) return;
        var (folder, denied) = (At("专辑"), At("专辑", "私人"));
        for (var i = 1; i <= 3; i++) Fill(folder, $"{i:00}.mp3", 30000 + i);
        Fill(folder, "歌词本.pdf", 12000);
        await StageAsync(folder, "我改过的");
        Directory.CreateDirectory(denied);
        File.Move(At("专辑", "歌词本.pdf"), Path.Combine(denied, "歌词本.pdf"));
        SetMode(denied, UnixFileMode.None);
        try
        {
            Assert.Contains("没有权限读取作品里面的“私人”，没有入库", await CommitAsync(await LoadAsync(folder)));
            await Use<FilesService>().RunAsync(s => s.BeginManualAddAsync(folder));
        }
        finally { SetMode(denied); }
    }

    /// <summary>
    /// 同一个发布者的两部，开头的广告一模一样，标识证明不了，其中一部里有一个一直都没有权限看的文件夹。程序没有开着的时候互换了名字：打开的时候说得出那里现在是谁的。
    /// </summary>
    [Theory]
    [InlineData("none")]
    [InlineData("reused place")]
    public async Task SwappedWorksOfWhichOneHasADeniedFolder_AreToldApart(string storage)
    {
        if (!CanDeny) return;
        Mount(storage);
        foreach (var (name, size) in new[] { ("甲", 20000), ("乙", 26000) })
        {
            File.SetLastWriteTimeUtc(Fill(At(name), "广告.mp4", 3000), new DateTime(2026, 1, 2, 3, 4, 6, DateTimeKind.Utc));
            Fill(At(name), $"{name}.epub", size, name);
            if (name == "甲") SetMode(Directory.CreateDirectory(At(name, "私人")).FullName, UnixFileMode.None);
            await ImportAsync(At(name), name + "的资料");
        }
        MoveFolder(At("甲"), At("临时"));
        MoveFolder(At("乙"), At("甲"));
        MoveFolder(At("临时"), At("乙"));
        try { Assert.Equal(("乙的资料", "甲的资料"), (await FindOccupantAsync(1), await FindOccupantAsync(2))); }
        finally { SetMode(At("乙", "私人")); }
    }

    /// <summary>没有匹配上的，里面的大部分没有权限看的时候又识别一次：和存储没有接上一样处理，写着是哪一个，恢复之后再扫描一遍就有结果。</summary>
    [Fact]
    public async Task UnmatchedWorkOfWhichAPartCannotBeListed_IsIdentifiedOnceItCan()
    {
        if (!CanProve || !CanDeny) return;
        var (folder, disc) = (At("专辑"), At("专辑", "CD1"));
        MountDisc(folder);
        _storage.Nested = null;
        Fill(folder, "序曲.mp3", 100);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("unmatched"));
        await IdentifyAsync(folder);
        SetMode(disc, UnixFileMode.UserExecute);
        try
        {
            await IdentifyAsync(folder);
            Assert.False((await Use<SourceService>().RunAsync(s => s.FindSettledAsync([folder], default)))[folder]); // 补扫的时候还要再试
            Assert.Equal("没有权限读取作品里面的“CD1”", SiteFailure.Summarize((await Use<MediaDbContext>().RunAsync(db => db.MediaSources.SingleAsync())).SiteFailures!)); // 待识别列表里写的
        }
        finally { SetMode(disc); }
        var before = Website.Calls;
        await ScanAllAsync();
        Assert.Null((await Use<MediaDbContext>().RunAsync(db => db.MediaSources.SingleAsync())).SiteFailures);
        Assert.Equal(before + 1, Website.Calls);
    }

    /// <summary>正文有五千多页，多得合起来记，整个没有权限看：同上。只有一话看不了的，别的还是不是那些看不出来，也要等，不能说换过了。</summary>
    [Theory]
    [InlineData("正文")]
    [InlineData("正文/第2话")]
    public async Task ThousandsOfPagesThatCannotBeListed_AreNotTakenAsRemoved(string denied)
    {
        if (!CanProve || !CanDeny) return;
        var folder = At("作品");
        MountBody(folder, OtherFiles.Most + 1);
        _storage.Nested = null;
        await StageAsync(folder, "我改过的");
        SetMode(Path.Combine(folder, denied), UnixFileMode.UserExecute);
        try { Assert.Contains($"没有权限读取作品里面的“{denied}”，没有入库", await CommitAsync(await LoadAsync(folder))); }
        finally { SetMode(Path.Combine(folder, denied)); }
        Assert.Null(await CommitAsync(await LoadAsync(folder)));
    }

    /// <summary>排着队等识别的时候，正文没有权限看了：不能说已经换掉了，写着是哪一个，之后再试。</summary>
    [Fact]
    public async Task QueuedWorkOfWhichAPartCannotBeListed_IsNotTakenAsReplaced()
    {
        if (!CanProve || !CanDeny) return;
        var folder = At("作品");
        var body = MountBody(folder);
        _storage.Nested = null;
        var task = await SubmitAsync(folder);
        SetMode(body, UnixFileMode.UserExecute);
        try { await Runner.ExecuteTaskAsync(task, null); }
        finally { SetMode(body); }
        Assert.Equal("没有权限读取作品里面的“正文”", SiteFailure.Summarize((await Use<MediaDbContext>().RunAsync(db => db.MediaSources.SingleAsync())).SiteFailures!));
    }

    /// <summary>入了库的，监视照写完之后的重新记的时候正好没有权限：不能把剩下的当成全部，大小也会变小。</summary>
    [Fact]
    public async Task ImportedWorkOfWhichAPartCannotBeListed_IsNotRecordedAgain()
    {
        if (!CanProve || !CanDeny) return;
        var folder = At("作品");
        var body = MountBody(folder);
        _storage.Nested = null;
        await ImportAsync(folder, "作品");
        var before = (await ReadRowAsync(folder)).FileKey;
        SetMode(body, UnixFileMode.UserExecute);
        try { Assert.False(await Use<SourceService>().RunAsync(s => s.RefreshSeenAsync(folder, default))); }
        finally { SetMode(body); }
        Assert.Equal(before, (await ReadRowAsync(folder)).FileKey);
    }

    /// <summary>作品的文件夹自己没有权限看，不能当成空的。</summary>
    [Fact]
    public void FolderThatCannotBeListed_IsNotEmpty()
    {
        if (!CanDeny) return;
        var folder = At("作品");
        MountBody(folder);
        foreach (var mode in new[] { UnixFileMode.None, UnixFileMode.UserExecute, UnixFileMode.UserRead })
        {
            SetMode(folder, mode);
            try { Assert.True(SourceContent.Read(folder, isFolder: true).IsPartial); }
            finally { SetMode(folder); }
        }
        Assert.Equal((13, false), (SourceContent.Read(folder, isFolder: true).FileCount, SourceContent.Read(folder, isFolder: true).IsPartial));

        var song = Path.GetDirectoryName(Fill(At("专辑"), "01.mp3", 100))!; // 里面只有文件，列得出名字
        SetMode(song, UnixFileMode.UserRead);
        try { Assert.Throws<UnauthorizedAccessException>(() => SourceContent.List(song).Count()); }
        finally { SetMode(song); }
    }

    /// <summary>
    /// 识别之前就没有权限看的文件夹，从来都不知道里面有什么；NAS 自己放缩略图的也一样：之后删掉了别的，照常入库，不用先去改它的权限。
    /// 正文在移动硬盘上，接到 Mac 上过，系统在里面放了一个没有权限看的；用文件管理器删掉了一大半，它们进了别人看不到的回收站，是他自己删的。都照常入库。
    /// </summary>
    [Theory]
    [InlineData("没有权限", true)]
    [InlineData("@eaDir", false)]
    [InlineData("正文/.Spotlight-V100", false)]
    [InlineData("正文/.Trash-1000", false)]
    public async Task FolderThatIsNotPartOfTheWork_DoesNotStopTheImportWhenItCannotBeListed(string name, bool isDeniedFirst)
    {
        if (!CanProve || !CanDeny) return;
        var (folder, denied) = (At("作品"), At("作品", name));
        var body = MountBody(folder);
        if (!name.StartsWith("正文")) _storage.Nested = null;
        if (isDeniedFirst) SetMode(Directory.CreateDirectory(denied).FullName, UnixFileMode.None);
        try
        {
            await StageAsync(folder, "我改过的");
            if (!isDeniedFirst) Directory.CreateDirectory(denied);
            if (name.EndsWith("1000")) foreach (var picture in Directory.GetFiles(body, "*.jpg", SearchOption.AllDirectories).Take(8)) File.Move(picture, Path.Combine(denied, Path.GetFileName(picture)));
            SetMode(denied, UnixFileMode.None);
            if (!name.StartsWith("正文")) DeleteFolder(body);
            Assert.Null(await CommitAsync(await LoadAsync(folder)));
            Assert.Equal(1, await CountMediasAsync());
        }
        finally { SetMode(denied); }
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

    /// <summary>正文没有了，看得出是不是断开：还接着的是真的删掉了，挂载点也删掉的是不要了，拷过来放在一起的、拷到了新的一块上的还在，都照常入库。挂载点里留着一个占位的文件、链接指向的位置不在了的，是没有接上。</summary>
    [Theory]
    [InlineData("deleted", true)]
    [InlineData("gone for good", true)]
    [InlineData("copied", true)]
    [InlineData("copied, without the notes", true)]
    [InlineData("on a new disk", true)]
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
            case "on a new disk": // 拷到了新的一块上，挂载在原处，少了两张
                var old = Detach(body);
                foreach (var file in Directory.GetFiles(old, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).Skip(2))
                {
                    var copy = Path.Combine(body, Path.GetRelativePath(old, file));
                    Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                    File.Copy(file, copy); // 修改时间也一样
                }
                (_storage.Nested, _storage.NestedDevice) = (body, "78");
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

    /// <summary>重新启动之后那一块的设备号变了，还挂载在原处：没有动过、删掉了的照常入库，认得出还是那个文件夹。挂载成了另一块的请用户核对：容器里就是这样，宿主机上的存储没有接上时，挂载进来的是宿主机上的文件夹，可能还有一句说明。</summary>
    [Theory]
    [InlineData(0, "", true)]
    [InlineData(8, "", true)]
    [InlineData(12, "", true)]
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
        if (!isImported) Replace(body);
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
        Replace(mount);
        Write(Path.Combine(mount, "没有挂载.txt"), "看到它就是存储没有挂载上");
        _storage.NestedDevice = "78"; // 露出来的那个文件夹在第三块盘上
        Assert.Contains("可能没有接上（接好之后再试），也可能已经不用了", await CommitAsync(await LoadAsync(folder)));
        Assert.Equal(0, await CountMediasAsync());
    }

    /// <summary>
    /// 专辑里有的是链接过来的：同一个文件夹里一半的歌在本机上，一半一个个链接到不提供标识的存储上；或者第二碟、第三碟都链接到同一块存储。有的链接断了，要等接回来，链接自己后来改过名字也一样。登记的时候就是断开的不影响。
    /// </summary>
    [Theory]
    [InlineData("songs")]
    [InlineData("discs")]
    [InlineData("discs, renamed")]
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
        var isDisc = what.StartsWith("discs");
        var names = isDisc ? new[] { "CD2", "CD3" } : ["07.mp3", "08.mp3", "09.mp3"];
        string FindDisc(string name) => isDisc ? name : Path.Combine(name == "09.mp3" ? "CD3" : "CD2", name);
        foreach (var name in names)
            if (!TryLink(Path.Combine(folder, name), Path.Combine(away, FindDisc(name)))) return;
        _storage.Linked = [.. names.Append("第三碟").Select(name => Path.Combine(folder, name))];
        if (!isDisc) _storage.Alter = (path, found) => names.Contains(Path.GetFileName(path)) ? found with { Identity = null } : found;
        var (lost, returned) = (Path.Combine(away, "CD3"), away + "-断开的");
        void Lose() => MoveFolder(lost, returned);
        if (what.StartsWith("always broken")) Lose();
        await StageAsync(folder, "我改过的");
        if (!what.StartsWith("always broken"))
        {
            var isRenamed = what == "discs, renamed";
            if (isRenamed) MoveFolder(Path.Combine(folder, "CD3"), Path.Combine(folder, "第三碟"));
            Lose();
            Assert.Contains(NotAttached(isRenamed ? "第三碟" : isDisc ? "CD3" : "09.mp3"), await CommitAsync(await LoadAsync(folder)));
            MoveFolder(returned, lost);
        }
        Assert.Null(await CommitAsync(await LoadAsync(folder)));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>登记的时候就有一首的链接是断开的。之后把它删掉了、接好了、改了名，同时另一首的存储断开：断开的一共还是那么多，也要看得出是哪一首新断开的，等它接回来。</summary>
    [Theory]
    [InlineData("deleted")]
    [InlineData("repaired")]
    [InlineData("renamed")]
    [InlineData("untouched")]
    public async Task LinkThatBrokeWhileAnOldOneWasTidied_IsWaitedFor(string what)
    {
        if (!CanProve) return;
        var (folder, away) = (At("专辑"), Folder + "-另一块存储");
        for (var i = 1; i <= 6; i++) Fill(folder, $"{i:00}.mp3", 9000 - i);
        for (var i = 7; i <= 9; i++)
            if (!TryLink(At("专辑", $"{i:00}.mp3"), Fill(away, $"第 {i} 块/{i:00}.mp3", 7000 - i))) return;
        _storage.Linked = [At("专辑", "07.mp3"), At("专辑", "08.mp3"), At("专辑", "09.mp3")];
        void Lose(int i) => MoveFolder(Path.Combine(away, $"第 {i} 块"), Path.Combine(away, $"第 {i} 块，断开了"));
        void Return(int i) => MoveFolder(Path.Combine(away, $"第 {i} 块，断开了"), Path.Combine(away, $"第 {i} 块"));
        Lose(9);
        await StageAsync(folder, "我改过的");
        var before = (await ReadRowAsync(folder)).FileKey;
        if (what == "deleted") File.Delete(At("专辑", "09.mp3"));
        else if (what == "repaired") Return(9);
        else if (what == "renamed") File.Move(At("专辑", "09.mp3"), At("专辑", "第 9 首.mp3"));
        Lose(8);
        Assert.Contains(NotAttached("08.mp3"), await CommitAsync(await LoadAsync(folder)));
        Assert.Equal((before, 0), ((await ReadRowAsync(folder)).FileKey, await CountMediasAsync()));
        Return(8);
        Assert.Null(await CommitAsync(await LoadAsync(folder)));
        Assert.Equal(["专辑 = 我改过的"], await RowsAsync());
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>
    /// 两条链接写的一模一样，都是相对路径，放在不同的文件夹里，指着的不是一处：登记时断开着的那一条删掉、接好了，同时另一条的存储断开，看得出是新断开的，等它接回来。
    /// </summary>
    [Theory]
    [InlineData("deleted")]
    [InlineData("repaired")]
    [InlineData("untouched")]
    public async Task RelativeLinksWrittenTheSame_AreToldApart(string what)
    {
        if (!CanProve) return;
        var folder = At("专辑");
        for (var i = 1; i <= 6; i++) Fill(folder, $"{i:00}.mp3", 9000 - i);
        Directory.CreateDirectory(At("专辑", "CD"));
        var (old, song, text) = (At("专辑", "09.mp3"), At("专辑", "CD", "08.mp3"), Path.Combine("..", "..", $"{Path.GetFileName(Folder)}-NAS", "track.mp3"));
        var (oldTarget, target) = (Path.GetFullPath(text, folder), Path.GetFullPath(text, At("专辑", "CD")));
        Assert.NotEqual(oldTarget, target);
        Fill(Path.GetDirectoryName(target)!, "track.mp3", 5000);
        if (!TryLink(old, text) || !TryLink(song, text)) return;
        _storage.Linked = [song];
        await StageAsync(folder, "我改过的");
        var before = (await ReadRowAsync(folder)).FileKey;
        if (what == "deleted") File.Delete(old);
        else if (what == "repaired") Fill(Path.GetDirectoryName(oldTarget)!, "track.mp3", 4000);
        var share = Path.GetDirectoryName(target)!;
        MoveFolder(share, share + " 断开了");
        Assert.Contains(NotAttached(Path.Combine("CD", "08.mp3")), await CommitAsync(await LoadAsync(folder)));
        Assert.Equal((before, 0), ((await ReadRowAsync(folder)).FileKey, await CountMediasAsync()));
        MoveFolder(share + " 断开了", share);
        Assert.Null(await CommitAsync(await LoadAsync(folder)));
        Assert.Equal(["专辑 = 我改过的"], await RowsAsync());
        DeleteFolder(share);
        if (what == "repaired") DeleteFolder(Path.GetDirectoryName(oldTarget)!);
    }

    /// <summary>
    /// 专辑里有一首链接到 NAS 上。NAS 卸载之后，挂载点下面正好有一个同名的占位文件，链接照样打得开，只是很小：没有接上，等接回来。差一些、又不算很小的说不清，请用户核对。拷回来了、只是重新挂载之后设备号变了的照常入库。
    /// </summary>
    /// <param name="size">挂载点下面那一个多大，原来的是 7000。</param>
    /// <param name="device">现在在哪一块上，空的是和专辑一起。</param>
    [Theory]
    [InlineData(10, "", false, "wait")]
    [InlineData(10, "", true, "wait")]
    [InlineData(3000, "", false, "ask")]
    [InlineData(7000, "", false, "")]
    [InlineData(7000, "78", false, "")]
    [InlineData(10, "78", false, "ask")]
    public async Task LinkThatLeadsToWhatWasUnderTheMountPoint_IsNotTheSong(int size, string device, bool isWriting, string expected)
    {
        if (!CanProve) return;
        var (folder, mount) = (At("专辑"), Folder + "-挂载点");
        for (var i = 1; i <= 6; i++) Fill(folder, $"{i:00}.mp3", 9000 - i);
        var (song, away) = (Fill(mount, "07.mp3", 7000), Folder + "-NAS");
        if (!TryLink(At("专辑", "07.mp3"), song)) return;
        _storage.Linked = [At("专辑", "07.mp3")];
        await StageAsync(folder, "我改过的");
        var before = (await ReadRowAsync(folder)).FileKey;
        Task LoseAsync()
        {
            if (device == "") _storage.Linked = [];
            else _storage.NestedDevice = device;
            if (size == 7000 && device != "") return Task.CompletedTask;
            MoveFolder(mount, away);
            Directory.CreateDirectory(mount);
            if (size == 7000) File.Copy(Path.Combine(away, "07.mp3"), song);
            else Fill(mount, "07.mp3", size, "占位的");
            return Task.CompletedTask;
        }
        if (isWriting) _beforeWriting = LoseAsync;
        else await LoseAsync();
        var result = await CommitAsync(await LoadAsync(folder));
        _beforeWriting = null;
        if (expected == "") Assert.Null(result);
        else
        {
            Assert.Contains(expected == "wait" ? NotAttached("07.mp3", isWriting) : "“07.mp3”原来在另一块存储上，可能没有接上（接好之后再试），也可能已经不用了", result);
            Assert.Equal((before, 0), ((await ReadRowAsync(folder)).FileKey, await CountMediasAsync()));
            DeleteFolder(mount);
            MoveFolder(away, mount);
            (_storage.Linked, _storage.NestedDevice) = ([At("专辑", "07.mp3")], "77");
            Assert.Null(await CommitAsync(await LoadAsync(folder)));
        }
        Assert.Equal(["专辑 = 我改过的"], await RowsAsync());
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>专辑里有一首链接到 NAS 上，好好的。另一首链接到同一块盘上、专辑外面的文件，那个文件删掉了：就是删掉了，和 NAS 没有关系，照常入库。</summary>
    [Fact]
    public async Task LinkOnTheSameDiskBesideOneToAnotherStorage_IsNotWaitedFor()
    {
        if (!CanProve) return;
        var (folder, away) = (At("专辑"), Folder + "-另一块存储");
        for (var i = 1; i <= 4; i++) Fill(folder, $"{i:00}.mp3", 9000 - i);
        var song = Fill(Folder + "-别处", "05.mp3", 7000);
        if (!TryLink(At("专辑", "05.mp3"), song) || !TryLink(At("专辑", "07.mp3"), Fill(away, "07.mp3", 6000))) return;
        _storage.Linked = [At("专辑", "07.mp3")];
        await StageAsync(folder, "我改过的");
        Assert.True(SeenFile.HasApart((await ReadRowAsync(folder)).FileKey));
        File.Delete(song);
        Assert.Null(await CommitAsync(await LoadAsync(folder)));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>专辑里三首链接到 NAS 上同一个文件夹里，那一块一直接着，用户在 NAS 上删掉了几首，忘了删链接：那个文件夹还在，就是删掉了，不是存储没有接上，照常入库。</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task LinkedSongDeletedOnTheAttachedStorage_IsNotWaitedFor(int deleted)
    {
        if (await LinkThreeSongsAsync() is not var (folder, away)) return;
        for (var i = 7; i < 7 + deleted; i++) File.Delete(Path.Combine(away, $"{i:00}.mp3"));
        Assert.Null(await CommitAsync(await LoadAsync(folder)));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>同上，用户不要其中两首了，删掉的是链接，NAS 又重新挂载过、设备号变了：还是那个文件夹，照常入库。</summary>
    [Theory]
    [InlineData("77")]
    [InlineData("78")]
    [InlineData("78", "none")]
    public async Task LinksRemovedAfterTheStorageWasRenumbered_AreNotWaitedFor(string device, string storage = "")
    {
        if (storage != "") Mount(storage);
        if (await LinkThreeSongsAsync() is not var (folder, _)) return;
        _storage.NestedDevice = device;
        foreach (var name in new[] { "07.mp3", "08.mp3" }) File.Delete(Path.Combine(folder, name));
        Assert.Null(await CommitAsync(await LoadAsync(folder)));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>同上，登记之后链接重新建过，原来写的是相对路径，现在写完整的，或者反过来，指着的还是那几首。之后那一块断开了：要等接回来。</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task RelinkedSongsWhoseStorageWasLost_AreWaitedFor(bool wasFull, bool isFull)
    {
        if (await LinkThreeSongsAsync(wasFull) is not var (folder, away)) return;
        foreach (var name in new[] { "07.mp3", "08.mp3", "09.mp3" })
        {
            File.Delete(Path.Combine(folder, name));
            TryLink(Path.Combine(folder, name), isFull ? Path.Combine(away, name) : Path.GetRelativePath(folder, Path.Combine(away, name)));
        }
        MoveFolder(away, away + " 断开了");
        Assert.Contains(NotAttached("07.mp3"), await CommitAsync(await LoadAsync(folder)));
        MoveFolder(away + " 断开了", away);
        Assert.Null(await CommitAsync(await LoadAsync(folder)));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>同上，NAS 换了一台，三首里有一首没有拷过去：大半都打得开，是换了一块，不是没有接上，照常入库。</summary>
    [Fact]
    public async Task LinkedSongMissingOnTheNewStorage_IsNotWaitedFor()
    {
        if (await LinkThreeSongsAsync() is not var (folder, away)) return;
        MoveFolder(away, away + "，旧的");
        Directory.CreateDirectory(away);
        foreach (var name in new[] { "07.mp3", "08.mp3" }) File.Copy(Path.Combine(away + "，旧的", name), Path.Combine(away, name));
        Assert.Null(await CommitAsync(await LoadAsync(folder)));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>同上，三首都打不开，NAS 还挂载着，访问里面却报错：不知道还在不在，要等，不能当作删掉了。</summary>
    [Fact]
    public async Task LinkedSongsOnAStorageThatFails_AreWaitedFor()
    {
        if (await LinkThreeSongsAsync() is not var (folder, away)) return;
        foreach (var name in new[] { "07.mp3", "08.mp3", "09.mp3" }) File.Move(Path.Combine(away, name), Path.Combine(away, "读不到 " + name));
        _storage.Alter = (path, found) => path.StartsWith(away + Path.DirectorySeparatorChar) ? new(PathState.Unknown, IsFolder: false, Identity: null) : found;
        Assert.Contains(NotAttached("07.mp3"), await CommitAsync(await LoadAsync(folder)));
        _storage.Alter = null;
        Assert.Null(await CommitAsync(await LoadAsync(folder)));
    }

    /// <summary>
    /// 同上，登记之后用户在 NAS 上把那几首挪进了一个子文件夹，或者把其中两首挪到了又一块盘上，链接跟着重新建过，没有记过它们现在指着哪里。之后那一块断开了：要等接回来。
    /// </summary>
    [Theory]
    [InlineData(3, false)]
    [InlineData(2, true)]
    public async Task SongsLinkedElsewhereBeforeTheirStorageWasLost_AreWaitedFor(int count, bool isOther)
    {
        if (await LinkThreeSongsAsync() is not var (folder, away)) return;
        var place = isOther ? Folder + "-又一块" : Path.Combine(away, "整理过");
        Directory.CreateDirectory(place);
        foreach (var name in new[] { "07.mp3", "08.mp3", "09.mp3" }.Take(count))
        {
            File.Move(Path.Combine(away, name), Path.Combine(place, name));
            File.Delete(Path.Combine(folder, name));
            TryLink(Path.Combine(folder, name), Path.Combine(place, name));
        }
        var lost = isOther ? place : away;
        MoveFolder(lost, lost + " 断开了");
        Assert.Contains(NotAttached("07.mp3"), await CommitAsync(await LoadAsync(folder)));
        MoveFolder(lost + " 断开了", lost);
        Assert.Null(await CommitAsync(await LoadAsync(folder)));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>专辑里的链接指着第二块盘上的链接，那些再指着 NAS 上的歌。NAS 断开了，第二块盘还接着：要等接回来，不是删掉了。NAS 接着，歌却没有了的，是真的删掉了。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SongsLinkedThroughAnotherDiskWhoseStorageWasLost_AreWaitedFor(bool isDeleted)
    {
        if (!CanProve) return;
        var (folder, second, away) = (At("专辑"), Folder + "-第二块盘", Folder + "-另一块存储");
        Directory.CreateDirectory(second);
        for (var i = 1; i <= 6; i++) Fill(folder, $"{i:00}.mp3", 9000 - i);
        for (var i = 7; i <= 9; i++)
            if (!TryLink(Path.Combine(second, $"{i:00}.mp3"), Fill(away, $"{i:00}.mp3", 7000 - i)) || !TryLink(At("专辑", $"{i:00}.mp3"), Path.Combine(second, $"{i:00}.mp3"))) return;
        (_storage.Linked, _storage.Mounted) = ([At("专辑", "07.mp3"), At("专辑", "08.mp3"), At("专辑", "09.mp3")], away);
        await StageAsync(folder, "我改过的");
        if (isDeleted)
        {
            foreach (var song in Directory.GetFiles(away)) File.Delete(song);
            Assert.Null(await CommitAsync(await LoadAsync(folder)));
            return;
        }
        MoveFolder(away, away + " 断开了");
        Assert.Contains(NotAttached("07.mp3"), await CommitAsync(await LoadAsync(folder)));
        MoveFolder(away + " 断开了", away);
        Assert.Null(await CommitAsync(await LoadAsync(folder)));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>
    /// 专辑里的链接都指着一个放链接的文件夹，那里的再各自指着两块存储，或者一半就在本机上。断开的那一块上的占了小半：看它们最后指着哪里，不能因为大半还打得开就当作拷过去了、删掉了。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SongsLinkedThroughOneFolder_AreGroupedByWhereTheyEnd(bool isPartlyHere)
    {
        if (!CanProve) return;
        var (folder, links, near, away) = (At("专辑"), Folder + "-放链接的", Folder + (isPartlyHere ? "-下载" : "-一块存储"), Folder + "-另一块存储");
        Directory.CreateDirectory(links);
        for (var i = 1; i <= 2; i++) Fill(folder, $"{i:00}.mp3", 9000 - i);
        for (var i = 3; i <= 9; i++)
            if (!TryLink(Path.Combine(links, $"{i:00}.mp3"), Fill(i <= 6 ? near : away, $"{i:00}.mp3", 7000 - i)) || !TryLink(At("专辑", $"{i:00}.mp3"), Path.Combine(links, $"{i:00}.mp3"))) return;
        _storage.Linked = [.. Enumerable.Range(3, 7).Where(i => i > 6 || !isPartlyHere).Select(i => At("专辑", $"{i:00}.mp3"))];
        _storage.Mounted = away;
        await StageAsync(folder, "我改过的");
        MoveFolder(away, away + " 断开了");
        Assert.Contains(NotAttached("07.mp3"), await CommitAsync(await LoadAsync(folder)));
        MoveFolder(away + " 断开了", away);
        Assert.Null(await CommitAsync(await LoadAsync(folder)));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>漫画有两千多话，每一话都链接到另一块存储上自己的文件夹里，真的在另一块上，不用模拟：登记、入库都不能慢得像卡住了。</summary>
    /// <param name="isFolder">链接的是一话的文件夹，不然是里面的那一页。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ThousandsOfLinkedChapters_AreImportedInTime(bool isFolder)
    {
        if (!OperatingSystem.IsLinux() || !CanProve || !Directory.Exists("/dev/shm") || new DriveInfo("/dev/shm").AvailableFreeSpace < 1L << 30) return; // 容器里可能只有几十 MB
        const int chapters = 2500;
        var (folder, away) = (Directory.CreateDirectory(At("作品")).FullName, Directory.CreateDirectory($"/dev/shm/{Path.GetFileName(Path.GetDirectoryName(Folder))}-漫画").FullName);
        try
        {
            for (var i = 1; i <= chapters; i++)
            {
                for (var page = 1; page <= (isFolder ? 20 : 1); page++) Fill(away, $"第{i}话/{page}.jpg", 50);
                if (!isFolder) Directory.CreateDirectory(At("作品", $"第{i}话"));
                File.CreateSymbolicLink(isFolder ? At("作品", $"第{i}话") : At("作品", $"第{i}话", "1.jpg"), Path.Combine(away, $"第{i}话", isFolder ? "" : "1.jpg"));
            }
            if (!FileIdentity.IsOnAnotherDevice(FileIdentity.Read(folder), FileIdentity.Read(away))) return;
            await StageAsync(folder, "我改过的");
            Assert.Equal(chapters, SeenFile.ReadApart((await ReadRowAsync(folder)).FileKey).Count);
            var (draft, since) = (await LoadAsync(folder), Stopwatch.GetTimestamp());
            Assert.Null(await CommitAsync(draft));
            Assert.True(Stopwatch.GetElapsedTime(since) < TimeSpan.FromSeconds(25), $"用了 {Stopwatch.GetElapsedTime(since).TotalSeconds:0} 秒"); // 每一话都把记录、里面的文件从头过一遍的话，要四十秒到两分钟
        }
        finally { Directory.Delete(away, recursive: true); }
    }

    /// <summary>监视的位置是一个链接，里面的专辑用相对路径链接到 NAS 上的歌，照字面算出来的不是那里。用户不要其中两首了，删掉了链接，NAS 一直接着，重新挂载过：照常入库。</summary>
    [Theory]
    [InlineData("77")]
    [InlineData("78")]
    public async Task RelativeLinksBehindALinkedFolder_AreNotWaitedFor(string device)
    {
        if (!CanProve) return;
        var (real, shelf) = (Folder + "-真的", At("架子"));
        var (songs, folder) = (Path.Combine(real, "库", "专辑"), Path.Combine(shelf, "专辑"));
        for (var i = 1; i <= 6; i++) Fill(songs, $"{i:00}.mp3", 9000 - i);
        for (var i = 7; i <= 9; i++)
            if (Fill(Path.Combine(real, "NAS"), $"{i:00}.mp3", 7000 - i) is var _ && !TryLink(Path.Combine(songs, $"{i:00}.mp3"), Path.Combine("..", "..", "NAS", $"{i:00}.mp3"))) return;
        if (!TryLink(shelf, Path.Combine(real, "库"))) return;
        _storage.Linked = [.. new[] { "07.mp3", "08.mp3", "09.mp3" }.Select(name => Path.Combine(folder, name))];
        await StageAsync(folder, "我改过的");
        _storage.NestedDevice = device;
        foreach (var name in new[] { "07.mp3", "08.mp3" }) File.Delete(Path.Combine(folder, name));
        Assert.Null(await CommitAsync(await LoadAsync(folder)));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>
    /// 第二碟链接到 NAS 上的文件夹，或者漫画的每一页都链接过去。用户在 NAS 上把其中一个文件夹整个换成了小得多的另一个版本，文件夹是新建的，名字一样，或者删掉了：NAS 一直接着，还在那一块上，没有动的占了大半，照常入库。连放着它们的那个文件夹也不在了的，说不清是不是那里面另外挂载的没有接上，请用户核对。
    /// </summary>
    [Theory]
    [InlineData("disc", false)]
    [InlineData("disc deleted", false)]
    [InlineData("disc moved", true)]
    [InlineData("disc relinked, moved again", true)]
    [InlineData("pages", false)]
    [InlineData("pages deleted", true)]
    public async Task LinkedFolderReplacedOnTheAttachedStorage_IsNotWaitedFor(string what, bool isAsked)
    {
        if (!CanProve) return;
        var (folder, away, links) = (At("作品"), Folder + "-另一块存储", new List<string>());
        if (what.StartsWith("disc"))
        {
            for (var i = 1; i <= 6; i++) Fill(folder, $"CD1/{i:00}.flac", 9000 - i);
            for (var i = 1; i <= 6; i++) Fill(away, $"专辑/第2话/{i:00}.flac", 7000 - i);
            if (!TryLink(At("作品", "CD2"), Path.Combine(away, "专辑", "第2话"))) return;
            links.Add(At("作品", "CD2"));
        }
        else
        {
            Fill(folder, "主题曲.mp3", 1000);
            for (var i = 1; i <= 30; i++)
            {
                var (name, page) = ($"第{i % 3 + 1}话/{i:00}.jpg", Fill(away, $"第{i % 3 + 1}话/{i:00}.jpg", 3000 + i));
                Directory.CreateDirectory(Path.GetDirectoryName(At("作品", name))!);
                if (!TryLink(At("作品", name), page)) return;
                links.Add(Path.GetFullPath(At("作品", name))); // 斜杠换成和列出来的一样
            }
        }
        (_storage.Linked, _storage.Mounted) = ([.. links], away);
        await StageAsync(folder, "我改过的");
        if (what.StartsWith("disc relinked")) // 在 NAS 上挪了位置，链接跟着重新建过
        {
            Directory.Delete(At("作品", "CD2"));
            Directory.CreateDirectory(Path.Combine(away, "整理"));
            MoveFolder(Path.Combine(away, "专辑", "第2话"), Path.Combine(away, "整理", "第2话"));
            TryLink(At("作品", "CD2"), Path.Combine(away, "整理", "第2话"));
        }
        var replaced = what.EndsWith("again") ? Path.Combine(away, "整理") : what == "disc moved" ? Path.Combine(away, "专辑") : what.StartsWith("disc") ? Path.Combine(away, "专辑", "第2话") : Path.Combine(away, "第2话");
        MoveFolder(replaced, replaced + "，原来的");
        for (var i = 1; i <= 30 && !what.Contains(' '); i++)
            if (what == "disc" && i <= 6) Fill(replaced, $"{i:00}.mp3", 2000 - i, "转换过的");
            else if (what == "pages" && i % 3 == 1) Fill(replaced, $"{i:00}.jpg", 1000 + i, "小一些的");
        var result = await CommitAsync(await LoadAsync(folder));
        if (isAsked) Assert.Contains("原来在另一块存储上，可能没有接上", result);
        else Assert.Null(result);
        Assert.Equal(isAsked ? 0 : 1, await CountMediasAsync());
    }

    // 六首在本机上，三首链接到另一块存储上的，已经改好资料等着确认。不能建链接的为空
    private async Task<(string Folder, string Away)?> LinkThreeSongsAsync(bool isFull = true)
    {
        var (folder, away) = (At("专辑"), Folder + "-另一块存储");
        if (!CanProve) return null;
        for (var i = 1; i <= 6; i++) Fill(folder, $"{i:00}.mp3", 9000 - i);
        for (var i = 7; i <= 9; i++)
            if (Fill(away, $"{i:00}.mp3", 7000 - i) is var song && !TryLink(Path.Combine(folder, $"{i:00}.mp3"), isFull ? song : Path.GetRelativePath(folder, song))) return null;
        _storage.Linked = [At("专辑", "07.mp3"), At("专辑", "08.mp3"), At("专辑", "09.mp3")];
        await StageAsync(folder, "我改过的");
        return (folder, away);
    }

    /// <summary>歌都在本机上，只有封面、歌词、几张扫描图，游戏的存档在另一块存储上。那一块断开了：平常就不比这些，照常入库，也能重新填。</summary>
    [Theory]
    [InlineData("封面.jpg", ".mp3")]
    [InlineData("01.lrc", ".mp3")]
    [InlineData("扫描图", ".mp3")]
    [InlineData("存档.dat", ".exe")]
    public async Task OnlyAccompanimentsAreOnTheLostStorage_IsNotWaitedFor(string what, string extension)
    {
        if (!CanProve) return;
        var (folder, away) = (At("作品"), Folder + "-另一块存储");
        for (var i = 1; i <= 8; i++) Fill(folder, $"{i:00}{extension}", 9000 + i);
        if (what == "扫描图")
        {
            for (var i = 1; i <= 12; i++) Fill(folder, $"扫描图/{i:00}.jpg", 2000 + i);
            _storage.Nested = At("作品", "扫描图");
        }
        else
        {
            if (!TryLink(At("作品", what), Fill(away, what, 500))) return;
            _storage.Linked = [At("作品", what)];
        }
        await StageAsync(folder, "我改过的");
        if (what == "扫描图") Detach(At("作品", "扫描图"));
        else MoveFolder(away, away + " 断开了");
        await Use<FilesService>().RunAsync(s => s.BeginManualAddAsync(folder));
        Assert.Null(await CommitAsync(await LoadAsync(folder)));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>
    /// 在另一块存储上的是平常不比的：游戏的数据包一个个链接过去，或者单独挂载着、本机上还有三十个更大的；一套图旁边只有一首主题曲；小说分成很多章、每章很短，旁边只有一张封面。断开了一样要等，入了库的也不能照剩下的重记。
    /// </summary>
    [Theory]
    [InlineData("linked packs")]
    [InlineData("packs")]
    [InlineData("pictures")]
    [InlineData("chapters")]
    public async Task PartThatIsUsuallyNotCompared_IsWaitedForToo(string what)
    {
        if (!CanProve) return;
        var (folder, body, away) = (At("作品"), At("作品", "正文"), Folder + "-另一块存储");
        if (what.EndsWith("packs")) Fill(folder, "Game.exe", 9500);
        if (what == "linked packs")
        {
            Fill(folder, "op.mp4", 20000);
            foreach (var name in new[] { "data.xp3", "voice.xp3", "patch.pak" }) if (!TryLink(At("作品", name), Fill(away, name, 15000 + name.Length, name))) return;
            _storage.Linked = [At("作品", "data.xp3"), At("作品", "voice.xp3"), At("作品", "patch.pak")];
        }
        else if (what == "packs") foreach (var name in new[] { "bgm/{0:00}.ogg", "movie/{0:00}.mp4", "cg/{0:00}.png" }) for (var i = 1; i <= 10; i++) Fill(folder, string.Format(name, i), 9000 + i);
        else Fill(folder, what == "pictures" ? "主题曲.mp3" : "封面.jpg", 1000);
        for (var i = 1; i <= 70 && what != "linked packs"; i++) Fill(body, $"{i:000}{(what == "packs" ? ".pak" : what == "pictures" ? ".jpg" : ".txt")}", 3000 + i);
        if (what != "linked packs") _storage.Nested = body;
        await StageAsync(folder, "我改过的");
        void Lose() { if (what == "linked packs") MoveFolder(away, away + " 断开了"); else away = Detach(body); }
        void Return() { if (what == "linked packs") MoveFolder(away + " 断开了", away); else Attach(body, away); }
        Lose();
        Assert.Contains("所在的存储没有接上，没有入库", await CommitAsync(await LoadAsync(folder)));
        Assert.Equal(0, await CountMediasAsync());
        Return();
        Assert.Null(await CommitAsync(await LoadAsync(folder)));
        var before = await ReadRowAsync(folder);
        Lose();
        Assert.False(await Use<SourceService>().RunAsync(s => s.RefreshSeenAsync(folder, default)));
        Assert.Equal(before.FileKey, (await ReadRowAsync(folder)).FileKey);
    }

    /// <summary>正文所在的移动硬盘拔掉了，同一个挂载点上接着另一块，空的，或者只有一句说明，系统给的设备号还是刚空出来的那一个：不是都删掉了，请用户核对，原来的接回来照常入库。</summary>
    [Theory]
    [InlineData("")]
    [InlineData("新买的移动硬盘")]
    public async Task AnotherDiskUnderTheSameNumber_IsNotADeletion(string note)
    {
        if (!CanProve) return;
        var folder = At("作品");
        var body = MountBody(folder);
        await StageAsync(folder, "我改过的");
        var away = Detach(body);
        if (note != "") Write(Path.Combine(body, "使用说明.txt"), note);
        _storage.Nested = body;
        Assert.Contains("“正文”原来在另一块存储上，可能没有接上", await CommitAsync(await LoadAsync(folder)));
        Assert.Equal(0, await CountMediasAsync());
        Attach(body, away);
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
    /// 第二碟断开着，本机上第一碟的歌全没有了，换成了另一部的一套图、几十篇短文，文件夹也改成了那一部的名字：记录和收藏不能跟过去。专辑里原来就有一套扫描图、换上来的还没有它大，或者只有很长的三张的也是。
    /// </summary>
    [Theory]
    [InlineData(".jpg", false)]
    [InlineData(".jpg", true)]
    [InlineData(".jpg", false, 12, 30, 2300)]
    [InlineData(".jpg", false, 0, 3, 30000)]
    [InlineData(".jpg", false, 0, 30, 5000, 20000)]
    [InlineData(".txt", false)]
    public async Task VisibleDiscReplacedByAnotherKindOfWork_DoesNotFollow(string extension, bool isStaged, int scans = 0, int count = 30, int size = 5000, int away = 0)
    {
        if (!CanProve) return;
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("unmatched"));
        var folder = At("专辑");
        var disc = MountDisc(folder);
        for (var i = 1; i <= scans; i++) Fill(folder, $"CD1/扫描图/{i:00}.jpg", 6000 + i);
        for (var i = 1; i <= 6 && away > 0; i++) Fill(disc, $"扫描图/{i:00}.jpg", away + i);
        if (isStaged) await StageAsync(folder, "我改过的");
        else await ImportAsync(folder, "我改过的");
        Detach(disc);
        DeleteFolder(Path.Combine(folder, "CD1"));
        for (var i = 1; i <= count; i++) Fill(folder, $"正文/{i:00}{extension}", size + i, "另一部");
        MoveFolder(folder, At("另一部"));
        await ScanAllAsync();
        Assert.Contains("专辑 = 我改过的", await WorksAsync());
        Assert.DoesNotContain("另一部 = 我改过的", await WorksAsync());
    }

    /// <summary>第二碟断开着，长的几首都在里面，文件夹只是改了名：看得到的一首没有变，记录和收藏马上跟过去，第一碟有几十首的、又放进来一段 PV、一套扫描图的也是。</summary>
    [Theory]
    [InlineData(6, "")]
    [InlineData(6, "PV.mp4")]
    [InlineData(6, "扫描图")]
    [InlineData(60, "")]
    public async Task AlbumRenamedWhileItsLongDiscWasLost_StillFollows(int count, string added)
    {
        if (!CanProve) return;
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("unmatched"));
        var folder = At("专辑");
        for (var i = 1; i <= count; i++) Fill(folder, $"{i:00}.mp3", 1000 + i);
        for (var i = 1; i <= 12; i++) Fill(folder, $"CD2/{i:00}.mp3", 9000 + i);
        _storage.Nested = At("专辑", "CD2");
        await ImportAsync(folder, "我收藏的");
        await FavoriteAllAsync();
        Detach(At("专辑", "CD2"));
        if (added == "扫描图") for (var i = 1; i <= 12; i++) Fill(folder, $"扫描图/{i:00}.jpg", 2000 + i, "后来放进来的");
        else if (added != "") Fill(folder, added, 2000, "后来放进来的");
        MoveFolder(folder, At("改了名字"));
        await ScanAllAsync();
        Assert.Equal(["改了名字 = 我收藏的"], await WorksAsync());
        Assert.Equal([1], (await FavoritesAsync()).Select(media => media.Favorites));
    }

    /// <summary>
    /// 游戏的语音在里面单独挂载的存储上，断开着。最大的是数据包，看不出是哪一类，平常和存档一样，变了不算。它换成了另一个游戏的，大小和时间都一样，文件夹又改了名：不能跟过去。最长的一段语音比数据包还长、数据包不止一个的也是。
    /// 没有换过的、打过补丁还是那个文件的马上跟过去，多出来的存档不算。
    /// </summary>
    [Theory]
    [InlineData("replaced", 7000)]
    [InlineData("replaced", 30000)]
    [InlineData("played", 7000)]
    [InlineData("played", 30000)]
    [InlineData("patched", 7000)]
    public async Task VisibleGameDataReplacedWhileItsVoicesWereLost_DoesNotFollow(string what, int voice)
    {
        if (!CanProve) return;
        Write(At("说明.txt"), "这里还有别的");
        var (folder, renamed) = (At("游戏"), At("改了名字"));
        var data = Fill(folder, "data.xp3", 12000);
        Fill(folder, "Game.exe", 3000);
        for (var i = 1; i <= 6; i++) Fill(folder, $"voice/{i:00}.ogg", voice - i);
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
        Fill(folder, "存档1.sav", 100);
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

    /// <summary>长篇漫画，本机上有很多话，每一话一个文件夹，番外放在里面单独挂载的存储上，比别的都小。只断开那一块，也要等接回来。都在本机上的照常入库。</summary>
    [Theory]
    [InlineData(60, true)]
    [InlineData(999, true)]
    [InlineData(1000, true)]
    [InlineData(1000, false)]
    public async Task SmallPartBesideManyChaptersWasLost_IsWaitedFor(int chapters, bool isApart)
    {
        Mount("none");
        var (folder, body) = (At("漫画"), At("漫画", "番外"));
        for (var chapter = 1; chapter <= chapters; chapter++) Fill(folder, $"第{chapter:0000}话/01.jpg", 300 + chapter % 100);
        Fill(body, "01.jpg", 200);
        if (isApart) _storage.Nested = body;
        await StageAsync(folder, "我改过的");
        Assert.Equal(isApart, SeenFile.HasApart((await ReadRowAsync(folder)).FileKey));
        if (isApart)
        {
            var away = Detach(body);
            Assert.Contains(NotAttached("番外"), await CommitAsync(await LoadAsync(folder)));
            Assert.Equal(0, await CountMediasAsync());
            Attach(body, away);
        }
        Assert.Null(await CommitAsync(await LoadAsync(folder)));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>有很多首是链接过来的，前面的都在同一块盘上，只有最后一首在另一块存储上，它断开了要等接回来。</summary>
    [Theory]
    [InlineData(50)]
    [InlineData(51)]
    public async Task LastOfManyLinksWasLost_IsWaitedFor(int count)
    {
        if (!CanProve) return;
        var (folder, away) = (At("专辑"), Folder + "-别处");
        Fill(folder, "最长的.mp3", 9000);
        for (var i = 1; i <= count; i++)
            if (!TryLink(At("专辑", $"{i:00}.mp3"), Fill(away, $"{i:00}.mp3", 300 + i))) return;
        var last = new DirectoryInfo(folder).EnumerateFiles().Where(song => song.LinkTarget != null).Last().Name; // 列出来的先后不一定是名字的先后
        File.Delete(At("专辑", last));
        away = Folder + "-另一块存储";
        TryLink(At("专辑", last), Fill(away, last, 300));
        _storage.Linked = [At("专辑", last)];
        await StageAsync(folder, "我改过的");
        MoveFolder(away, away + " 断开了");
        Assert.Contains(NotAttached(last), await CommitAsync(await LoadAsync(folder)));
        MoveFolder(away + " 断开了", away);
        Assert.Null(await CommitAsync(await LoadAsync(folder)));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>
    /// 正文链接到 NAS 上的文件夹。重新启动之后 NAS 的设备号变了，用户又删掉了很大的那一种格式，留下来的只有一点：认得出还是那个文件夹，照常入库。
    /// 不提供标识的看不出是不是断开了，请用户核对，他说还是这部作品就入库，不能一直卡着。
    /// </summary>
    /// <param name="left">留下的每一个多大，删掉的每一个 20000 个字。</param>
    [Theory]
    [InlineData(2000, true)]
    [InlineData(2000, false)]
    [InlineData(100, true)]
    [InlineData(100, false)]
    public async Task LinkedFolderWithAnotherNumber_CanStillBeChecked(int left, bool hasIdentity)
    {
        if (!CanProve) return;
        var (folder, away) = (At("专辑"), Folder + "-另一块存储");
        for (var i = 1; i <= 6; i++) Fill(folder, $"CD1/{i:00}.mp3", 30000 + i);
        for (var i = 1; i <= 6; i++) Fill(away, $"{i:00}.wav", 20000 + i);
        for (var i = 1; i <= 6; i++) Fill(away, $"{i:00}.mp3", left + i);
        if (!TryLink(At("专辑", "正文"), away)) return;
        _storage.Linked = [At("专辑", "正文")];
        if (!hasIdentity) _storage.Alter = (path, found) => path.StartsWith(away) || path.StartsWith(At("专辑", "正文")) ? found with { Identity = null } : found;
        await StageAsync(folder, "我改过的");
        _storage.NestedDevice = "78";
        foreach (var file in Directory.GetFiles(away, "*.wav")) File.Delete(file);
        var draft = await LoadAsync(folder);
        if (!hasIdentity)
        {
            Assert.Contains("可能没有接上（接好之后再试），也可能已经不用了", await CommitAsync(draft));
            draft.IsFileAccepted = true;
        }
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
