using System.Collections.Concurrent;
using System.Reflection;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using AngleSharp.Dom;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using MudBlazor;
using NineKgTools.Components.FileExplorer;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Models.Tasks;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Source;
using NineKgTools.Core.Services.Tasks;
using NineKgTools.HostFiles;
using NineKgTools.Pages.Medias;
using NineKgTools.Pages.Sources;
using NineKgTools.Pages.Tasks;

namespace NineKgTools.Web.Tests;

/// <summary>来源所在的存储一直没有答复，像断开的网络盘那样。页面照常显示，等的时候还能做别的。</summary>
public sealed class SilentStorageTests : WebTest
{
    private readonly SilentStorage _storage = new(patience: 1500);

    private readonly Launcher _launcher = new();

    protected override void ConfigureServices(IServiceCollection services) => _launcher.Install(services, _storage);

    private Task<MediaDbContext> DbAsync() => Services.GetRequiredService<IDbContextFactory<MediaDbContext>>().CreateDbContextAsync();

    private void AssertToast(string message) => Assert.Equal([message], Toasts.ShownSnackbars.Select(s => s.Message));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SourceDetails_AreShownWithoutWaitingForTheFile(bool folder)
    {
        var nas = Folder("nas");
        var path = folder ? Folder("nas", "专辑") : Path.Combine(nas, "作品.mp3");
        await File.WriteAllTextAsync(folder ? Path.Combine(path, "01.mp3") : path, "12345");
        await using (var db = await DbAsync())
            await db.MediaSources.Where(s => s.Id == 1).ExecuteUpdateAsync(set => set
                .SetProperty(s => s.FullPath, path).SetProperty(s => s.IsFolder, folder).SetProperty(s => s.EntryFilePath, path));

        _storage.Folder = nas;
        var page = Render<SourceDetailPage>(p => p.Add(x => x.Id, 1));
        page.WaitForAssertion(() => Assert.Contains("正在读取…", page.Markup));
        page.WaitForAssertion(() => Assert.Contains("存储没有答复", page.Markup));
        Assert.Contains(path, page.Markup);
        if (folder) page.WaitForAssertion(() => Assert.Contains("它所在的存储没有答复，请恢复连接后重试。", page.Markup)); // 目录树
        else Assert.Contains("读不到文件", page.Markup);

        _storage.Recover();
        page = Render<SourceDetailPage>(p => p.Add(x => x.Id, 1));
        page.WaitForAssertion(() => Assert.Contains("5 B", page.Markup));
    }

    [Fact]
    public async Task EntryOnASilentStorage_IsExplainedAndNotStartedLater()
    {
        var nas = Folder("nas");
        var (first, second) = (Path.Combine(nas, "1.exe"), Path.Combine(nas, "2.exe"));
        await File.WriteAllTextAsync(first, "test");
        await File.WriteAllTextAsync(second, "test");
        await using (var db = await DbAsync())
            await db.MediaSources.Where(s => s.Id == 1).ExecuteUpdateAsync(set => set
                .SetProperty(s => s.FullPath, nas).SetProperty(s => s.IsFolder, true)
                .SetProperty(s => s.PossibleTopCategory, TopCategory.Game).SetProperty(s => s.EntryFilePath, first));
        var page = Render<SourceDetailPage>(p => p.Add(x => x.Id, 1));
        page.WaitForAssertion(() => Assert.Contains(page.FindAll(".mud-treeview-item-content"), i => i.TextContent.Contains("2.exe")));

        // 点“启动”，等的时候不能再点，等够了说明原因。恢复之后不会自己启动
        _storage.Folder = nas;
        IElement Start() => page.FindAll("button").Single(b => b.TextContent.Trim() == "启动");
        await page.InvokeAsync(() => Start().Click());
        Assert.True(Start().HasAttribute("disabled"));
        page.WaitForAssertion(() => AssertToast("没有打开：它所在的存储没有答复，请恢复连接后重试。"));
        Toasts.Clear();

        // 另选入口照样能保存，只是记不下标识
        await page.InvokeAsync(() => page.FindAll(".mud-treeview-item-content").First(i => i.TextContent.Contains("2.exe")).Click());
        page.WaitForAssertion(() => AssertToast("入口文件已保存"));
        await using (var db = await DbAsync())
            Assert.Equal((second, null), await db.MediaSources.Where(s => s.Id == 1).Select(s => new ValueTuple<string?, string?>(s.EntryFilePath, s.EntryFileKey)).SingleAsync());
        _storage.Recover();
        Assert.Empty(_launcher.Opened);
        await page.InvokeAsync(() => Start().Click());
        page.WaitForAssertion(() => Assert.Equal([second], _launcher.Opened));
    }

    /// <summary>两个文件夹互换过名字，又没能对过来（例如不提供标识的网络盘，或者原来的那个已经拿走了）。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EntryThatNowBelongsToAnotherWork_IsExplainedInsteadOfOpened(bool onTheWorkPage)
    {
        var (mine, taken) = (Folder("月下旅馆"), Folder("别处"));
        var entry = Path.Combine(mine, "1.exe");
        await File.WriteAllTextAsync(entry, "test");
        await using var db = await DbAsync();
        var works = await db.Medias.OrderBy(m => m.Id).Take(2).ToListAsync();
        MediaSource Of(string path, string file) => new() { FullPath = path, IsFolder = true, Identified = true, InDatabase = true, PossibleTopCategory = TopCategory.Game, FileKey = FileIdentity.Read(file) };
        (works[0].Source, works[1].Source) = (Of(mine, file: taken), Of(taken, file: mine));
        works[0].Source!.EntryFilePath = entry;
        await db.SaveChangesAsync();
        var reason = $"这个位置上现在是“{works[1].Title}”的文件，可能是存储断开或者程序没有运行的时候换过名字。请核对之后把名字改回来，或者把已经不在了的那一部从库中移除，再重新扫描。";
        if (onTheWorkPage)
        {
            var page = Render<MediaPage>(p => p.Add(x => x.Id, works[0].Id));
            IElement? Open() => page.FindAll("button").SingleOrDefault(b => b.TextContent.Trim() is "启动游戏" or "打开文件");
            page.WaitForAssertion(() => Assert.NotNull(Open()));
            await page.InvokeAsync(() => Open()!.Click());
            page.WaitForAssertion(() => AssertToast("没有打开：" + reason));
        }
        else
        {
            var page = Render<SourceDetailPage>(p => p.Add(x => x.Id, works[0].Source!.Id));
            page.WaitForAssertion(() => Assert.Contains(reason, page.FindAll(".mud-alert-message").Select(a => a.TextContent.Trim())));
            await page.InvokeAsync(() => page.FindAll("button").Single(b => b.TextContent.Trim() == "启动").Click());
            page.WaitForAssertion(() => AssertToast("没有打开：" + reason));
        }
        Assert.Empty(_launcher.Opened);
    }

    [Fact]
    public async Task EntryChosenAgainAsTheExplanationSays_IsNoLongerRefused()
    {
        // 两个文件夹没有动，入口却成了另一部作品的。用户确实要用它，照说明重新选择一次
        var (mine, other) = (Folder("月下旅馆"), Folder("星海旅人"));
        var (entry, taken) = (Path.Combine(mine, "game.exe"), Path.Combine(other, "game.exe"));
        await File.WriteAllTextAsync(entry, "第一部");
        await File.WriteAllTextAsync(taken, "第二部的启动程序");
        await using (var db = await DbAsync())
        {
            var works = await db.Medias.OrderBy(m => m.Id).Take(2).ToListAsync();
            foreach (var (work, folder, file) in new[] { (works[0], mine, entry), (works[1], other, taken) })
            {
                work.Source = new() { FullPath = folder, IsFolder = true, Identified = true, InDatabase = true, PossibleTopCategory = TopCategory.Game, EntryFilePath = file };
                (work.Source.FileKey, work.Source.EntryFileKey) = (await _storage.SeeAsync(folder, default), FileMark.Read(file, _storage.Inspect)!.ToString());
            }
            await db.SaveChangesAsync();
        }
        File.Move(taken, entry, overwrite: true);
        int id;
        await using (var db = await DbAsync()) id = await db.MediaSources.Where(s => s.FullPath == mine).Select(s => s.Id).SingleAsync();
        IRenderedComponent<SourceDetailPage> page = null!;
        void Open()
        {
            page = Render<SourceDetailPage>(p => p.Add(x => x.Id, id));
            page.WaitForAssertion(() => Assert.Contains(page.FindAll(".mud-alert-message"), a => a.TextContent.Contains("入口文件现在是“")));
        }
        Open();
        Task StartAsync() => page.InvokeAsync(() => page.FindAll("button").Single(b => b.TextContent.Trim() == "启动").Click());
        await StartAsync();
        page.WaitForAssertion(() => Assert.Contains(Toasts.ShownSnackbars, toast => toast.Message!.StartsWith("没有打开：入口文件现在是“")));
        Assert.Empty(_launcher.Opened);

        Open();
        page.WaitForAssertion(() => Assert.Contains(page.FindAll(".mud-treeview-item-content"), i => i.TextContent.Contains("game.exe")));
        await page.InvokeAsync(() => page.FindAll(".mud-treeview-item-content").First(i => i.TextContent.Contains("game.exe")).Click());
        page.WaitForAssertion(() => Assert.DoesNotContain(page.FindAll(".mud-alert-message"), a => a.TextContent.Contains("入口文件现在是“")));
        await StartAsync();
        page.WaitForAssertion(() => Assert.Equal([entry], _launcher.Opened));
    }

    /// <summary>页面早就打开了。这期间两个文件夹互换过名字，后台已经把记录对了过来，页面上还是原来的位置。</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PageOpenedBeforeTheRecordsWereMoved_NeverOpensTheOldPlace(bool onTheWorkPage, bool showFolder)
    {
        var root = Folder("库");
        var (mine, other) = (Folder("库", "月下旅馆"), Folder("库", "星海旅人"));
        await using (var db = await DbAsync())
        {
            var works = await db.Medias.OrderBy(m => m.Id).Take(2).ToListAsync();
            foreach (var (work, folder) in new[] { (works[0], mine), (works[1], other) })
            {
                var entry = Path.Combine(folder, "game.exe");
                await File.WriteAllTextAsync(entry, folder);
                work.Source = new() { FullPath = folder, IsFolder = true, Identified = true, InDatabase = true, PossibleTopCategory = TopCategory.Game, FileKey = await _storage.SeeAsync(folder, default), EntryFilePath = entry };
            }
            await db.SaveChangesAsync();
        }
        (int Source, int Media) id;
        await using (var db = await DbAsync())
            id = await db.MediaSources.Where(s => s.FullPath == mine).Select(s => new ValueTuple<int, int>(s.Id, s.MediaBase!.Id)).SingleAsync();
        IRenderedComponent<IComponent> page = onTheWorkPage ? Render<MediaPage>(p => p.Add(x => x.Id, id.Media)) : Render<SourceDetailPage>(p => p.Add(x => x.Id, id.Source));
        IElement? Button() => showFolder && onTheWorkPage
            ? page.FindComponents<MudIconButton>().SingleOrDefault(b => b.Instance.Icon == Icons.Material.Filled.FolderOpen)?.Find("button")
            : page.FindAll("button").SingleOrDefault(b => showFolder ? b.TextContent.Trim() == "打开位置" : b.TextContent.Trim() is "启动游戏" or "启动" or "打开文件");
        page.WaitForAssertion(() => Assert.NotNull(Button()));

        foreach (var (from, to) in new[] { (mine, root + "-临时"), (other, mine), (root + "-临时", other) }) Directory.Move(from, to);
        await Services.GetRequiredService<ScopedOperation<UnnoticedRenames>>().RunAsync(s => s.FollowAsync(root, _ => false, default));
        Task ClickAsync() => page.InvokeAsync(() => Button()!.Click());
        await ClickAsync();
        if (!showFolder)
        {
            page.WaitForAssertion(() => AssertToast("没有打开：它的位置或者入口刚刚变过，这里已经换成现在的。请核对之后再打开一次。"));
            Assert.Empty(_launcher.Opened);
            page.WaitForAssertion(() => Assert.False(Button()?.HasAttribute("disabled") ?? true));
            await ClickAsync();
        }
        page.WaitForAssertion(() => Assert.Equal([showFolder ? other : Path.Combine(other, "game.exe")], _launcher.Opened));
        Assert.Contains("月下旅馆", await File.ReadAllTextAsync(Path.Combine(other, "game.exe"))); // 打开的是自己的

        if (!onTheWorkPage)
        {
            // 接着点入口旁边的“保存”，存的也是现在的，不能把原来那个位置上的存进去，那是另一部的程序
            Toasts.Clear();
            IElement? Save() => page.FindAll("button").SingleOrDefault(b => b.TextContent.Trim() == "保存");
            page.WaitForAssertion(() => Assert.False(Save()?.HasAttribute("disabled") ?? true));
            await page.InvokeAsync(() => Save()!.Click());
            page.WaitForAssertion(() => AssertToast("入口文件已保存"));
            await using var db = await DbAsync();
            Assert.Equal(Path.Combine(other, "game.exe"), await db.MediaSources.Where(s => s.Id == id.Source).Select(s => s.EntryFilePath).SingleAsync());
        }

        await Services.GetRequiredService<ScopedOperation<MediaService>>().RunAsync(s => s.RemoveMediaAsync(id.Media));
        _launcher.Opened.Clear();
        await ClickAsync();
        await Task.Delay(300);
        Assert.Empty(_launcher.Opened);
    }

    [Fact]
    public async Task EntryChosenRightBeforeLeavingThePage_IsNotReportedAsFailed()
    {
        var nas = Folder("nas");
        var (first, second) = (Path.Combine(nas, "1.exe"), Path.Combine(nas, "2.exe"));
        await File.WriteAllTextAsync(first, "test");
        await File.WriteAllTextAsync(second, "test");
        await using (var db = await DbAsync())
            await db.MediaSources.Where(s => s.Id == 1).ExecuteUpdateAsync(set => set
                .SetProperty(s => s.FullPath, nas).SetProperty(s => s.IsFolder, true)
                .SetProperty(s => s.PossibleTopCategory, TopCategory.Game).SetProperty(s => s.EntryFilePath, first));
        var page = Render<SourceDetailPage>(p => p.Add(x => x.Id, 1));
        page.WaitForAssertion(() => Assert.Contains(page.FindAll(".mud-treeview-item-content"), i => i.TextContent.Contains("2.exe")));

        // 硬盘在休眠，保存要等它转起来，用户没有等就走了
        _storage.Folder = nas;
        await page.InvokeAsync(() => page.FindAll(".mud-treeview-item-content").First(i => i.TextContent.Contains("2.exe")).Click());
        await DisposeComponentsAsync();
        using (var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            while (!Toasts.ShownSnackbars.Any()) await Task.Delay(50, stop.Token);
        _storage.Recover();
        await Task.Delay(500);
        AssertToast("入口文件已保存");
        await using (var db = await DbAsync())
            Assert.Equal(second, await db.MediaSources.Where(s => s.Id == 1).Select(s => s.EntryFilePath).SingleAsync());
    }

    [Fact]
    public async Task EntryChosenForOneSource_IsNotUsedForTheNextOne()
    {
        var (nas, local) = (Folder("nas"), Folder("本机"));
        var (first, second) = (Path.Combine(nas, "1.exe"), Path.Combine(local, "2.exe"));
        await File.WriteAllTextAsync(first, "test");
        await File.WriteAllTextAsync(second, "test");
        await using (var db = await DbAsync())
        {
            foreach (var (id, folder, entry) in new[] { (1, nas, null), (2, local, second) })
                await db.MediaSources.Where(s => s.Id == id).ExecuteUpdateAsync(set => set
                    .SetProperty(s => s.FullPath, folder).SetProperty(s => s.IsFolder, true)
                    .SetProperty(s => s.PossibleTopCategory, TopCategory.Game).SetProperty(s => s.EntryFilePath, entry));
        }
        var page = Render<SourceDetailPage>(p => p.Add(x => x.Id, 1));
        page.WaitForAssertion(() => Assert.Contains(page.FindAll(".mud-treeview-item-content"), i => i.TextContent.Contains("1.exe")));
        _storage.Folder = nas; // 保存入口要等存储答复，等的时候打开了另一个来源
        await page.InvokeAsync(() => page.FindAll(".mud-treeview-item-content").First(i => i.TextContent.Contains("1.exe")).Click());
        page.Render(p => p.Add(x => x.Id, 2));
        page.WaitForAssertion(() => Assert.Contains(local, page.Markup));
        page.WaitForAssertion(() => AssertToast("入口文件已保存"));
        await page.InvokeAsync(() => page.FindAll("button").Single(b => b.TextContent.Trim() == "启动").Click());
        page.WaitForAssertion(() => Assert.Equal([second], _launcher.Opened));
        await using (var db = await DbAsync())
            Assert.Equal([first, second], await db.MediaSources.Where(s => s.Id <= 2).OrderBy(s => s.Id).Select(s => s.EntryFilePath!).ToArrayAsync());
        _storage.Recover();
    }

    [Fact]
    public async Task WatchFolderThatCannotBeWatched_ShowsWhy()
    {
        var monitors = Services.GetRequiredService<MonitorService>();
        var missing = Path.Combine(Folder("硬盘"), "拔掉了");
        Assert.True(await monitors.StartAsync(missing, "watch", null));
        try
        {
            var page = Render<BackgroundTasksPage>();
            page.WaitForAssertion(() => Assert.Contains($"现在不能监听：找不到这个文件夹: {missing}（会自动重试）", page.Markup));
        }
        finally { await monitors.StopAsync(missing); }
    }

    [Fact]
    public async Task IdentifyingAgainFromTheHistory_ExplainsTheSilentStorage()
    {
        var nas = Folder("nas");
        var path = Path.Combine(nas, "作品.mp3");
        await File.WriteAllTextAsync(path, "test");
        var history = typeof(UnifiedTaskService).GetField("_executionHistory", BindingFlags.Instance | BindingFlags.NonPublic)!;
        ((ConcurrentDictionary<string, TaskExecutionInfo>)history.GetValue(Services.GetRequiredService<UnifiedTaskService>())!)["1"] = new TaskExecutionInfo
        {
            TaskId = "1",
            TaskName = "识别 作品.mp3",
            TaskType = TaskType.SingleSourceIdentification,
            Status = TaskExecutionStatus.Failed,
            SourcePath = path
        };
        var page = Render<TaskExecutionHistoryPage>();
        page.WaitForAssertion(() => Assert.Contains("识别 作品.mp3", page.Markup));
        _storage.Folder = nas;
        await page.InvokeAsync(() => page.FindComponents<MudIconButton>().Single(b => b.Instance.Icon == Icons.Material.Filled.FindInPage).Find("button").Click());
        page.WaitForAssertion(() => AssertToast("没有开始识别：它所在的存储没有答复，请恢复连接后重试。"));
        Assert.Empty(Dialogs.FindAll(".mud-dialog"));
    }

    private static Task GoToAsync(IRenderedComponent<SourcesPage> page, string path) => page.InvokeAsync(() =>
        (Task)typeof(SourcesPage).GetMethod("NavigateToPath", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page.Instance, [path])!);

    [Fact]
    public async Task WatchingASilentFolder_IsExplainedAndKeepsWhatOthersAdded()
    {
        var (nas, other) = (Folder("nas"), Folder("本机"));
        var parent = Path.GetDirectoryName(nas)!;
        var (first, second) = (Render<SourcesPage>(), Render<SourcesPage>()); // 两个窗口
        foreach (var page in new[] { first, second })
        {
            await GoToAsync(page, parent);
            page.WaitForAssertion(() => Assert.Contains(page.FindAll("button"), b => b.GetAttribute("aria-label") == "监控 nas"));
        }
        Task WatchAsync(IRenderedComponent<SourcesPage> page, string name) =>
            page.InvokeAsync(() => page.FindAll("button").Single(b => b.GetAttribute("aria-label") == $"监控 {name}").Click());

        _storage.Folder = nas;
        await WatchAsync(first, "nas");
        first.WaitForAssertion(() => AssertToast("没有添加监控：它所在的存储没有答复，请恢复连接后重试。"));
        await WatchAsync(second, "本机");
        second.WaitForAssertion(() => Assert.Equal([other], Settings.Current.Source.WatchFolders));
        _storage.Recover();
        await WatchAsync(first, "nas");
        first.WaitForAssertion(() => Assert.Equal([other, nas], Settings.Current.Source.WatchFolders)); // 另一个窗口加的还在
    }

    /// <summary>
    /// 选的和监控着的只有大小写不一样，可能是同一个，也可能是旁边的另一个，要看磁盘才知道。正好读不到时说明原因，什么都不加。恢复之后，同一个的说已经有了，另一个的照常加入。
    /// </summary>
    [Fact]
    public async Task FolderSpelledLikeAWatchedOne_IsComparedOnTheDisk()
    {
        var (watched, other) = (Folder("Some shelf"), Folder("SOME SHELF"));
        var isAnother = Directory.GetDirectories(Path.GetDirectoryName(watched)!).Contains(other);
        if (isAnother) Directory.Delete(watched); // 两个都列得出来的，不用看就知道不是同一个
        var listed = watched + Path.DirectorySeparatorChar; // 直接改配置文件时常常带着
        Settings.Current.Source.WatchFolders = [listed];
        var page = Render<SourcesPage>();
        Task AddAsync() => page.InvokeAsync(() => (Task)typeof(SourcesPage).GetMethod("_addSourceFolder", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page.Instance, [other])!);
        var seen = 0;
        _storage.Touching = path => { if (path == other && Interlocked.Increment(ref seen) > 1) throw new IOException("读到一半断开"); }; // 页面自己先看过一眼
        await AddAsync();
        AssertToast($"没有添加监控：“{other}”和已经在用的“{watched}”只有大小写不一样，现在读不到，看不出是不是同一个文件夹。请检查存储有没有接上、有没有访问权限，再试一次。");
        Assert.Equal([listed], Settings.Current.Source.WatchFolders);
        Assert.False(File.Exists(Settings.ConfigPath));

        _storage.Touching = null;
        await AddAsync();
        Assert.Equal(isAnother ? [listed, other] : [listed], Settings.Current.Source.WatchFolders);
        Assert.Equal(isAnother ? "已添加“SOME SHELF”，正在识别里面的作品" : "目录已存在", Toasts.ShownSnackbars.Last().Message);
        Assert.Equal(isAnother ? 1 : 0, Jobs.Submitted.Count);
    }

    /// <summary>第一次打开或者刷新页面时，服务器要等所有组件准备好才返回网页。</summary>
    [Fact]
    public async Task FirstResponse_DoesNotWaitForTheStorage()
    {
        _storage.Folder = Folder("nas");
        await using var renderer = new HtmlRenderer(Services, NullLoggerFactory.Instance);
        var html = await renderer.Dispatcher.InvokeAsync(async () => (await renderer.RenderComponentAsync<DirectoryTreeView>(
            ParameterView.FromDictionary(new Dictionary<string, object?> { ["RootPath"] = _storage.Folder }))).ToHtmlString());
        Assert.Contains("mud-progress", html); // 还在读，没有等到它没有答复为止
    }

    [Fact]
    public async Task Browsing_CanGoElsewhereWhileOneFolderDoesNotAnswer()
    {
        var nas = Folder("nas");
        Folder("nas", "里面的");
        Folder("本机");
        _storage.Folder = nas;
        var page = Render<SourcesPage>();
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll(".sources-drive-bar .mud-chip"))); // 磁盘列表不等它
        // 从主目录一级一级点过去要经过系统的临时目录，里面的内容太多，直接到要测试的位置
        await GoToAsync(page, Path.GetDirectoryName(nas)!);
        string[] Names() => [.. page.FindAll(".sources-item-name").Select(n => n.TextContent)];
        Task OpenNasAsync() => page.InvokeAsync(() => page.FindAll(".sources-item-name").Single(n => n.TextContent == "nas").Click());

        await OpenNasAsync();
        page.WaitForAssertion(() => Assert.Contains("正在读取目录…", page.Markup));
        await page.InvokeAsync(() => page.Find(".sources-parent-dir").Click()); // 不等它，回到上一级
        page.WaitForAssertion(() => Assert.Equal(["nas", "本机"], Names().Order(StringComparer.Ordinal)));
        await Task.Delay(700); // 刚才那次读取到了时限，不能把现在的目录换掉
        Assert.Equal(["nas", "本机"], Names().Order(StringComparer.Ordinal));

        await OpenNasAsync();
        page.WaitForAssertion(() => Assert.Contains("它所在的存储没有答复，请恢复连接后重试。", page.Markup));
        _storage.Recover();
        await page.ClickAsync("button", "重新加载");
        page.WaitForAssertion(() => Assert.Equal(["里面的"], Names()));
    }
}
