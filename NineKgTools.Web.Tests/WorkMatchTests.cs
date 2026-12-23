using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NineKgTools.Components.Medias;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Websites;
using NineKgTools.Pages.Medias;
using NineKgTools.Pages.Sources;

namespace NineKgTools.Web.Tests;

/// <summary>核对识别结果、查找作品、换成另一部作品。都从真正的页面里打开对话框。</summary>
public class WorkMatchTests : WebTest
{
    private readonly ExampleSite _site = new()
    {
        Works = { ["EX-1"] = "月下旅馆", ["EX-2"] = "月下旅馆 II", ["EX-3"] = "月下旅馆 特别篇" },
        Unlisted = { "EX-1" }
    };

    private ScopedOperation<FilesService> Files => Services.GetRequiredService<ScopedOperation<FilesService>>();
    private ScopedOperation<MediaService> Media => Services.GetRequiredService<ScopedOperation<MediaService>>();

    private readonly PauseCommit _commit = new();

    protected override void ConfigureServices(IServiceCollection services)
    {
        services.RemoveAll<IWebsite>();
        services.AddSingleton<IWebsite>(_site);
        services.ConfigureDbContext<MediaDbContext>(options => options.AddInterceptors(_commit));
    }

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        Settings.Current.Website.Priority.Unknown = ["Example"];
        await using var db = await DbAsync();
        await db.PendingIdentifications.ExecuteDeleteAsync();
        await db.MediaSources.Where(s => !s.InDatabase).ExecuteDeleteAsync();
    }

    private Task<MediaDbContext> DbAsync() => Services.GetRequiredService<IDbContextFactory<MediaDbContext>>().CreateDbContextAsync();

    private async Task<T> ReadAsync<T>(Func<MediaDbContext, Task<T>> read)
    {
        await using var db = await DbAsync();
        return await read(db);
    }

    /// <summary>识别一个文件夹，返回等用户确认的结果。</summary>
    private async Task<MediaDraft> IdentifyAsync(params string[] folder)
    {
        var path = Folder(folder);
        await File.WriteAllTextAsync(Path.Combine(path, "正文.txt"), "test");
        return Assert.IsType<IdentificationOutcome.Matched>(await Files.RunAsync(s => s.IdentifyAsync(path))).Draft;
    }

    private async Task<IRenderedComponent<UnknownPage>> OpenPendingAsync(Func<MediaDbContext, Task>? change = null)
    {
        await Files.RunAsync(async s => await s.SavePendingAsync(await IdentifyAsync("月下旅馆")));
        await using (var db = await DbAsync()) await (change?.Invoke(db) ?? Task.CompletedTask);
        var page = Render<UnknownPage>();
        page.WaitForElement("#tab-pending");
        await page.InvokeAsync(() => page.Find("#tab-pending").Click());
        page.WaitForElement(".pending-row-actions");
        return page;
    }

    private Task ChooseAsync(string title)
    {
        bool Matches(AngleSharp.Dom.IElement e) => e.QuerySelector(".work-candidate__title")!.TextContent == title;
        Dialogs.WaitForAssertion(() => Assert.Contains(Dialogs.FindAll(".mud-dialog").Last().QuerySelectorAll(".work-candidate"), Matches));
        return Dialogs.InvokeAsync(() => Dialogs.FindAll(".mud-dialog").Last().QuerySelectorAll(".work-candidate").Single(Matches).Click());
    }

    private Task TypeAsync(string label, string text) => Dialogs.ActAsync("label", label,
        e => Dialogs.Find($"#{e.GetAttribute("for")}").Input(text));

    private void WaitClosed() => Dialogs.WaitForAssertion(() => Assert.Empty(Dialogs.FindAll(".mud-dialog")));
    private void WaitToast(string message) => Dialogs.WaitForAssertion(() => Assert.Contains(Toasts.ShownSnackbars, s => s.Message == message));
    private bool CanImport => !Dialogs.FindAll("button").Single(b => b.TextContent.Trim() == "入库").HasAttribute("disabled");

    [Fact]
    public async Task PendingResult_ShowsWhereItCameFromAndAnotherCandidateCanBeChosen()
    {
        var page = await OpenPendingAsync();
        Assert.Equal("Example · 匹配度 90% · 名称不完全一致", page.Find(".pending-reason--outage").TextContent);
        await page.ClickAsync("button", "核对并入库 月下旅馆");
        var check = Dialogs.WaitForElement(".match-check").TextContent;
        Assert.Contains("月下旅馆 II", check);
        Assert.Contains("匹配度 90% · 名称不完全一致，请核对", check);
        Assert.Equal(["月下旅馆 II", "月下旅馆 特别篇"], Dialogs.FindAll(".work-candidate__title").Select(e => e.TextContent));

        // 换候选只换预览，取消后待入库的结果还是原来那个。
        await ChooseAsync("月下旅馆 特别篇");
        Dialogs.WaitForAssertion(() => Assert.Contains("按编号 EX-3 找到", Dialogs.Find(".match-check").TextContent));
        Assert.Contains("月下旅馆 特别篇的简介", Dialogs.Markup);
        await Dialogs.ClickAsync("button", "取消");
        WaitClosed();
        page.WaitForAssertion(() => Assert.Contains("月下旅馆 II", page.Find(".unknown-datagrid").TextContent));

        await page.ClickAsync("button", "核对并入库 月下旅馆");
        await ChooseAsync("月下旅馆 特别篇");
        Dialogs.WaitForAssertion(() => Assert.Contains("EX-3", Dialogs.Find(".match-check").TextContent));
        await Dialogs.ClickAsync("button", "入库");
        WaitToast("已入库：月下旅馆 特别篇");
        page.WaitForAssertion(() => Assert.Empty(page.FindAll(".pending-row-actions")));
        Assert.False(await ReadAsync(db => db.PendingIdentifications.AnyAsync()));
        Assert.True(await ReadAsync(db => db.Medias.AnyAsync(m => m.Title == "月下旅馆 特别篇")));
    }

    [Fact]
    public async Task PendingRow_HasOneMainActionAndKeepsTheRestInTheMenu()
    {
        var page = await OpenPendingAsync();
        Assert.Equal("核对并入库", Assert.Single(page.FindAll(".pending-row-actions button"), b => b.TextContent.Trim() != "").TextContent.Trim());
        await page.ClickAsync("button", "月下旅馆 的更多操作");
        Popovers.WaitForAssertion(() => Assert.Equal(["直接入库", "重新匹配", "按识别选项识别", "查看来源详情", "丢弃识别结果"],
            Popovers.FindAll(".mud-menu-item").Select(i => i.TextContent.Trim()).Where(t => t != "打开位置")));
    }

    [Fact]
    public async Task SameTitle_ComparesBothLocationsAndNeverSuggestsRenamingWhileTheOriginalIsUnreachable()
    {
        var original = await IdentifyAsync("NAS", "月下旅馆");
        await Files.RunAsync(s => s.CommitAsync(original));
        var page = await OpenPendingAsync();
        Assert.Equal("库里已有同名作品，请核对", page.Find(".pending-reason--outage").TextContent);

        // 直接入库遇到同名时，打开核对界面而不是只弹一句失败。
        await page.ClickAsync("button", "月下旅馆 的更多操作");
        await Popovers.ClickAsync(".mud-menu-item", "直接入库");
        Dialogs.WaitForAssertion(() => Assert.Contains("它的文件还在原位置", Dialogs.Find(".library-conflict").TextContent));
        Assert.Equal([original.Source.FullPath, Folder("月下旅馆")], Dialogs.FindAll(".library-conflict dd").Select(e => e.TextContent));
        Assert.False(CanImport);
        await TypeAsync("入库标题", "月下旅馆 II（另一份）");
        Dialogs.WaitForAssertion(() => Assert.True(CanImport));
        await TypeAsync("入库标题", "月下旅馆 II");

        // NAS 断开后只剩一个空的挂载点。
        var storage = Path.GetDirectoryName(original.Source.FullPath)!;
        Directory.Move(original.Source.FullPath, storage + "-断开");
        await Dialogs.ClickAsync("button", "重新检查");
        Dialogs.WaitForAssertion(() => Assert.Contains("原位置暂不可访问，已保留原关联和候选", Dialogs.Find(".library-conflict").TextContent));
        Assert.Contains("先不要改标题", Dialogs.Find(".library-conflict").TextContent);
        Assert.False(CanImport);

        // 存储读得到、只是文件不在了，可以试着入库：能确认是同一份时原记录会跟过来，不能确认时仍然保留两边。
        await File.WriteAllTextAsync(Path.Combine(storage, "别的作品.txt"), "test");
        await Dialogs.ClickAsync("button", "重新检查");
        Dialogs.WaitForAssertion(() => Assert.Contains("原位置已经找不到它的文件", Dialogs.Find(".library-conflict").TextContent));
        Assert.True(CanImport);
        await Dialogs.ClickAsync("button", "稍后处理");
        WaitClosed();
        Assert.Equal(1, await ReadAsync(db => db.PendingIdentifications.CountAsync()));
        Assert.Equal(original.Source.FullPath, await ReadAsync(db => db.Medias.Where(m => m.Title == "月下旅馆 II").Select(m => m.Source!.FullPath).SingleAsync()));
    }

    [Fact]
    public async Task FolderThatWasReplaced_IsImportedOnceTheUserConfirmsItIsStillTheWork()
    {
        var page = await OpenPendingAsync(async db =>
        {
            // 换成另一个同名文件夹，里面的文件也不一样。Windows 让很快重建的文件沿用原来的创建时间，所以改登记的标识
            var source = await db.MediaSources.SingleAsync(s => !s.InDatabase);
            var seen = source.FileKey!.Split('|');
            var identity = seen[0].Split(':');
            (identity[3], seen[1]) = ("7f", seen[1] + "0");
            source.FileKey = string.Join('|', [string.Join(':', identity), .. seen[1..]]);
            await db.SaveChangesAsync();
        });
        await page.ClickAsync("button", "月下旅馆 的更多操作");
        await Popovers.ClickAsync(".mud-menu-item", "直接入库");
        Dialogs.WaitForAssertion(() => Assert.Contains("文件夹里的“正文.txt”在识别之后换过，没有入库。请核对还是不是这部作品。", Dialogs.Markup));
        Assert.DoesNotContain(Dialogs.FindAll("button"), b => b.TextContent.Trim() == "入库");
        await Dialogs.ClickAsync("button", "还是这部作品，入库"); // 双击的第二下，不算看过说明
        Assert.True(await ReadAsync(db => db.PendingIdentifications.AnyAsync()));
        await Task.Delay(1100);
        await Dialogs.ClickAsync("button", "还是这部作品，入库");
        WaitClosed();
        Assert.True(await ReadAsync(db => db.Medias.AnyAsync(m => m.Title == "月下旅馆 II")));
        page.WaitForAssertion(() => Assert.Empty(page.FindAll(".pending-row-actions")));
    }

    [Fact]
    public async Task WorkPage_ReplacesAWronglyIdentifiedWorkAfterListingManualEdits()
    {
        var id = await Files.RunAsync(async s => await s.CommitAsync(await IdentifyAsync("月下旅馆")));
        var edit = (await Media.LoadEditAsync(id))!;
        edit.Draft.Summary = "月下旅馆 特别篇的简介 <我的笔记>"; // 去掉尖括号里的字就和新作品的一样
        await Media.SaveEditAsync(edit);
        var page = Render<MediaPage>(p => p.Add(x => x.Id, id));
        Assert.Equal("月下旅馆 II", page.WaitForElement(".media-title").TextContent.Trim());

        async Task OpenAsync()
        {
            await page.ClickAsync("button", "更多操作");
            await Popovers.ClickAsync(".mud-menu-item", "换成另一部作品");
            await ChooseAsync("月下旅馆 特别篇"); // 打开时已经按文件夹名找过一次
            Dialogs.WaitForElement(".replaced-fields");
        }

        await OpenAsync();
        var warning = Dialogs.Find(".mud-alert").TextContent;
        Assert.Contains("你手工改过的 1 项会被覆盖", warning);
        Assert.Contains("月下旅馆 特别篇的简介 <我的笔记>", warning);
        await Dialogs.ClickAsync("button", "取消");
        WaitClosed();
        Assert.Equal("月下旅馆 特别篇的简介 <我的笔记>", (await Media.LoadEditAsync(id))!.Draft.Summary);

        // 库里已经有这个标题时留在对话框里，改个标题就能继续。
        var other = (await Media.LoadEditAsync(1))!;
        other.Draft.Title = "月下旅馆 特别篇";
        await Media.SaveEditAsync(other);
        await OpenAsync();
        await Dialogs.ClickAsync("button", "换成这部作品");
        Dialogs.WaitForAssertion(() => Assert.Contains("已被其他媒体使用", Dialogs.Find("[role=alert]").TextContent));
        await TypeAsync("替换后的标题", "月下旅馆 特别篇（音声）");
        await Dialogs.ClickAsync("button", "换成这部作品");
        WaitToast("已换成：月下旅馆 特别篇（音声）");
        page.WaitForAssertion(() => Assert.Equal("月下旅馆 特别篇（音声）", page.Find(".media-title").TextContent.Trim()));
        Assert.Equal("月下旅馆 特别篇的简介", (await Media.LoadEditAsync(id))!.Draft.Summary);
    }

    [Fact]
    public async Task SourcePage_OffersReplacingOrRematchingDependingOnTheState()
    {
        var draft = await IdentifyAsync("月下旅馆");
        var id = await Files.RunAsync(s => s.CommitAsync(draft));
        var source = await ReadAsync(db => db.Medias.Where(m => m.Id == id).Select(m => m.Source!.Id).SingleAsync());
        var page = Render<SourceDetailPage>(p => p.Add(x => x.Id, source));
        await page.ClickAsync("button", "换成另一部作品");
        Dialogs.WaitForElement(".work-picker__form");
        await TypeAsync("作品名称、编号或作品页地址", "https://example.invalid/work/EX-1/月下旅馆");
        await Dialogs.InvokeAsync(() => Dialogs.Find(".work-picker__form").Submit());
        await ChooseAsync("编号 EX-1");
        Dialogs.WaitForAssertion(() => Assert.Contains("Example · 按编号 EX-1 找到", Dialogs.Find(".replacement-work").TextContent));
        await Dialogs.ClickAsync("button", "换成这部作品");
        WaitToast("已换成：月下旅馆");

        var waiting = await IdentifyAsync("另一个", "月下旅馆");
        await Files.RunAsync(s => s.SavePendingAsync(waiting));
        source = await ReadAsync(db => db.PendingIdentifications.Select(p => p.MediaSourceId).SingleAsync());
        page = Render<SourceDetailPage>(p => p.Add(x => x.Id, source));
        await page.ClickAsync("button", "重新匹配");
        await ChooseAsync("月下旅馆 特别篇");
        await Dialogs.ClickAsync("button", "入库");
        WaitToast("已入库：月下旅馆 特别篇");
    }

    [Fact]
    public async Task RefreshPreview_SaysItOnlyFillsBlanksAndOffersReplacingInstead()
    {
        var draft = await IdentifyAsync("月下旅馆");
        var id = await Files.RunAsync(s => s.CommitAsync(draft));
        var source = await ReadAsync(db => db.Medias.Where(m => m.Id == id).Select(m => m.Source!).SingleAsync());
        var done = Dialogs.InvokeAsync(() => Services.GetRequiredService<IdentificationDialogService>().RematchAsync(source));
        await ChooseAsync("月下旅馆 特别篇");
        Dialogs.WaitForAssertion(() => Assert.Contains("只补空缺", Dialogs.Find(".mud-alert").TextContent));
        Assert.Equal(["取消", "换成这部作品", "更新资料"], Dialogs.FindAll(".mud-dialog-actions button").Select(b => b.TextContent.Trim()));
        await Dialogs.ClickAsync("button", "换成这部作品");
        Dialogs.WaitForElement(".replacement-work");
        await Dialogs.ClickAsync("button", "取消");
        Assert.False(await done);
        Assert.Equal("月下旅馆 II的简介", (await Media.LoadEditAsync(id))!.Draft.Summary);
    }

    [Fact]
    public async Task DialogCannotBeDismissedWhileTheImportIsBeingWritten()
    {
        var page = await OpenPendingAsync();
        await page.ClickAsync("button", "核对并入库 月下旅馆");
        bool HasCloseButton() => Dialogs.FindAll(".mud-dialog-title button").Count > 0;
        Dialogs.WaitForAssertion(() => Assert.True(HasCloseButton()));

        _commit.Armed = true;
        var import = Dialogs.ClickAsync("button", "入库");
        await _commit.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Dialogs.WaitForAssertion(() => Assert.False(HasCloseButton()));
        Assert.False(((MudBlazor.IMudDialogInstance)Dialogs.FindComponent<MudBlazor.MudDialogContainer>().Instance).Options.CloseOnEscapeKey);
        _commit.Release.SetResult();
        await import;
        WaitToast("已入库：月下旅馆 II");
        WaitClosed();
    }

    [Fact]
    public async Task Search_IgnoresAnOvertakenAnswerAndExplainsMissingResults()
    {
        var slow = new TaskCompletionSource();
        _site.BeforeSearch = name => name == "月下旅馆" ? slow.Task : name == "坏掉" ? throw new HttpRequestException("no route") : Task.CompletedTask;
        var picked = Dialogs.InvokeAsync(() => WorkPickerDialog.ShowAsync(
            Services.GetRequiredService<MudBlazor.IDialogService>(), new(Folder("月下旅馆"))));
        Dialogs.WaitForAssertion(() => Assert.Contains("正在各个站点上查找", Dialogs.Markup));

        async Task SearchAsync(string text)
        {
            await TypeAsync("作品名称、编号或作品页地址", text);
            await Dialogs.InvokeAsync(() => Dialogs.Find(".work-picker__form").Submit());
        }

        await SearchAsync("特别篇");
        Dialogs.WaitForAssertion(() => Assert.Equal("月下旅馆 特别篇", Dialogs.Find(".work-candidate__title").TextContent));
        slow.SetResult();
        await Task.Delay(100);
        Assert.Single(Dialogs.FindAll(".work-candidate"));

        await SearchAsync("没有这部作品");
        Dialogs.WaitForAssertion(() => Assert.Contains("没有找到", Dialogs.Find(".work-picker__note").TextContent));
        await SearchAsync("https://other.invalid/work/EX-1");
        Dialogs.WaitForAssertion(() => Assert.Contains("没有认出这个地址", Dialogs.Find(".work-picker__note").TextContent));
        await SearchAsync("坏掉");
        Dialogs.WaitForAssertion(() => Assert.Contains("连不上 Example", Dialogs.Find(".mud-alert").TextContent));
        await Dialogs.ClickAsync("button", "取消");
        Assert.Null(await picked);
    }
}
