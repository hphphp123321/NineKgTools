using Bunit;
using Bunit.TestDoubles;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Auth;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Auth;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Media;
using NineKgTools.Pages.Creators;
using NineKgTools.Pages.Medias;
using NineKgTools.Pages.Tags;
using NineKgTools.Pages.Tasks;
using NineKgTools.Pages.Websites;
using SettingsPage = NineKgTools.Pages.Settings.Settings;

namespace NineKgTools.Web.Tests;

/// <summary>带“保存”按钮的页面，有没保存的修改时离开前先询问，没有修改或已经保存时不打扰。</summary>
public class UnsavedChangesTests : WebTest
{
    private BunitNavigationManager Navigation => Services.GetRequiredService<BunitNavigationManager>();
    private string Location => Uri.UnescapeDataString(new Uri(Navigation.Uri).AbsolutePath);

    private readonly PauseSave _save = new();

    protected override void ConfigureServices(IServiceCollection services)
    {
        services.AddScoped<AuthService>().AddSingleton<IPasswordHasher<User>, PasswordHasher<User>>();
        services.ConfigureDbContext<MediaDbContext>(options => options.AddInterceptors(_save));
    }

    private Task GoAsync(string target) => Dialogs.InvokeAsync(() => Navigation.NavigateTo(target));

    // 跳转和通知浏览器都发生在渲染之后，不会再触发渲染，所以隔一会儿看一次，不能等下一次渲染。
    private static async Task EventuallyAsync(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++) await Task.Delay(50);
        Assert.True(condition());
    }

    private async Task LeavesQuietlyAsync(string target = "/elsewhere")
    {
        await GoAsync(target);
        await EventuallyAsync(() => Location == target);
        Assert.Empty(Dialogs.FindAll(".mud-dialog"));
    }

    /// <summary>试着离开，返回询问框里的说明，然后留在页面上。</summary>
    private async Task<string> AsksAsync()
    {
        var before = Location;
        await GoAsync("/elsewhere");
        var message = Dialogs.WaitForElement(".nk-dialog-content").TextContent.Trim();
        await Dialogs.ClickAsync("button", "继续编辑");
        Dialogs.WaitForAssertion(() => Assert.Empty(Dialogs.FindAll(".mud-dialog")));
        Assert.Equal(before, Location);
        return message;
    }

    /// <summary>刷新和关闭标签页时由浏览器询问，页面只负责打开或关掉它。</summary>
    private Task BrowserPromptAsync(bool enabled) => EventuallyAsync(() => enabled ==
        JSInterop.Invocations.Count(i => i.Identifier.EndsWith("enableNavigationPrompt")) >
        JSInterop.Invocations.Count(i => i.Identifier.EndsWith("disableNavigationPrompt")));

    private static Task FillAsync<T>(IRenderedComponent<T> page, string label, string value) where T : IComponent =>
        page.ActAsync("label", label, e => page.Find($"#{e.GetAttribute("for")}").Change(value));

    private async Task<IRenderedComponent<MediaPage>> EditMediaAsync()
    {
        var page = Render<MediaPage>(p => p.Add(x => x.Id, 1));
        await page.ClickAsync("button", "编辑");
        return page;
    }

    [Fact]
    public async Task MediaPage_AsksOnlyWhileSomethingIsUnsaved()
    {
        var page = await EditMediaAsync();
        await LeavesQuietlyAsync("/first");

        var original = page.Find(".media-header-title").TextContent.Trim();
        await FillAsync(page, "标题", "改过的标题");
        Assert.Contains("“作品资料”改过之后还没有保存。", await AsksAsync());
        await BrowserPromptAsync(true);
        await FillAsync(page, "标题", original);
        await LeavesQuietlyAsync("/second");
        await BrowserPromptAsync(false);

        await FillAsync(page, "标题", "改过的标题");
        await page.ClickAsync("button", "保存");
        page.WaitForAssertion(() => Assert.Empty(page.FindAll("button").Where(b => b.TextContent.Trim() == "取消")));
        await LeavesQuietlyAsync("/third");
    }

    [Fact]
    public async Task SecondNavigationWhileAsking_SharesTheSameAnswer()
    {
        var page = await EditMediaAsync();
        await FillAsync(page, "标题", "改过的标题");
        await GoAsync("/first");
        Dialogs.WaitForElement(".mud-dialog");
        await GoAsync("/second"); // 询问期间按了浏览器的后退
        await Task.Delay(50);
        Assert.Single(Dialogs.FindAll(".mud-dialog"));
        await Dialogs.ClickAsync("button", "不保存，离开");
        await EventuallyAsync(() => Location == "/second");
        Assert.NotEqual("改过的标题", (await Services.GetRequiredService<ScopedOperation<MediaService>>().LoadEditAsync(1))!.Draft.Title);
    }

    [Fact]
    public async Task HalfFilledInfo_CountsAsUnsavedAndIsSavedTogether()
    {
        var page = await EditMediaAsync();
        await page.ClickAsync("button", "添加信息");
        await LeavesQuietlyAsync("/first"); // 只是展开了，还没有填
        await FillAsync(page, "键", "音轨");
        await AsksAsync();

        // 只填了一半时不能保存，也不能悄悄丢掉。
        await page.ClickAsync("button", "保存");
        page.WaitForAssertion(() => Assert.Contains(Toasts.ShownSnackbars, s => s.Message == "扩展信息的键和值都不能为空"));
        Assert.Contains(page.FindAll("button"), b => b.TextContent.Trim() == "保存");
        await FillAsync(page, "值", "双声道");
        await page.ClickAsync("button", "保存");
        page.WaitForAssertion(() => Assert.Contains(Toasts.ShownSnackbars, s => s.Message == "保存成功"));
        Assert.Equal("双声道", (await Services.GetRequiredService<ScopedOperation<MediaService>>().LoadEditAsync(1))!.Draft.Infos["音轨"]);
        await LeavesQuietlyAsync("/second");
    }

    [Fact]
    public async Task CancelledDescription_IsTakenBackFromTheDraft()
    {
        var media = Services.GetRequiredService<ScopedOperation<MediaService>>();
        var edit = (await media.LoadEditAsync(1))!;
        (edit.Draft.Description, edit.Draft.DescriptionTranslated) = ("原来的描述", "");
        await media.SaveEditAsync(edit);
        var page = Render<MediaPage>(p => p.Add(x => x.Id, 1));
        await page.ClickAsync("button", "编辑");
        await page.InvokeAsync(() => page.FindAll(".media-description-card button").Single(b => b.TextContent.Trim() == "编辑").Click());
        await FillAsync(page, "描述内容 (HTML)", "写了一半");
        await AsksAsync();
        await page.InvokeAsync(() => page.FindAll(".media-description-card button").Single(b => b.TextContent.Trim() == "取消").Click());
        await LeavesQuietlyAsync();
        await page.ClickAsync("button", "保存");
        page.WaitForAssertion(() => Assert.Contains(Toasts.ShownSnackbars, s => s.Message == "保存成功"));
        Assert.Equal("原来的描述", (await media.LoadEditAsync(1))!.Draft.Description);
    }

    [Fact]
    public async Task Settings_NamesEveryTabThatStillHasChanges()
    {
        var page = Render<SettingsPage>();
        await LeavesQuietlyAsync("/first");
        await FillAsync(page, "代理服务器地址", "http://127.0.0.1:7890");
        await page.InvokeAsync(() => page.FindAll(".mud-tab").Single(t => t.TextContent.Trim() == "识别配置").Click());
        await FillAsync(page, "超时时间（秒）", "77");
        Assert.Contains("“应用设置、识别配置”", await AsksAsync());

        await page.ClickAsync("button", "保存识别配置");
        page.WaitForAssertion(() => Assert.Equal(77, Settings.Current.Identification.TimeoutSeconds));
        Assert.Contains("“应用设置”", await AsksAsync());
        await page.ClickAsync("button", "重置全部");
        await LeavesQuietlyAsync("/second");
    }

    [Fact]
    public async Task OtherPagesWithASaveButton_AskAsWell()
    {
        int tag, creator, circle;
        await using (var db = await Services.GetRequiredService<IDbContextFactory<MediaDbContext>>().CreateDbContextAsync())
        {
            tag = await db.Tags.Select(t => t.Id).FirstAsync();
            var person = await db.Creators.FirstAsync();
            var group = await db.Circles.FirstAsync();
            (person.Description, person.DescriptionTranslated, group.Description, group.DescriptionTranslated) = ("简介", "", "简介", "");
            await db.SaveChangesAsync();
            (creator, circle) = (person.Id, group.Id);
        }

        async Task CheckAsync<T>(IRenderedComponent<T> page, string name, Func<Task> change, Func<Task> save) where T : IComponent
        {
            await LeavesQuietlyAsync($"/before/{name}");
            await change();
            Assert.Contains(name, await AsksAsync());
            await save();
            await BrowserPromptAsync(false);
            await LeavesQuietlyAsync($"/after/{name}");
            await page.InvokeAsync(page.Dispose);
        }

        var tags = Render<TagPage>(p => p.Add(x => x.TagId, tag));
        await CheckAsync(tags, "标签信息", () => tags.ActAsync("label", "标签描述", e => tags.Find($"#{e.GetAttribute("for")}").Input("说明")),
            () => tags.ClickAsync("button", "保存修改"));
        var people = Render<CreatorPage>(p => p.Add(x => x.Id, creator));
        await CheckAsync(people, "人物资料", () => people.InvokeAsync(() => people.Find(".creator-description-card textarea").Input("新的简介")),
            () => people.ClickAsync("button", "保存修改"));
        var circles = Render<CirclePage>(p => p.Add(x => x.Id, circle));
        await CheckAsync(circles, "社团资料", () => circles.InvokeAsync(() => circles.Find(".circle-description-card textarea").Input("新的简介")),
            () => circles.ClickAsync("button", "保存修改"));
        var sites = Render<WebsitePage>();
        await CheckAsync(sites, "站点配置", () => sites.InvokeAsync(() => sites.FindAll(".website-card input[type=checkbox]").First().Change(true)),
            () => sites.ClickAsync("button", "保存网站配置"));
    }

    [Theory]
    [InlineData("人物", true)]
    [InlineData("人物", false)]
    [InlineData("社团", true)]
    [InlineData("社团", false)]
    public async Task CreatorsAndCircles_AreLockedWhileSavingAndKeepLateInput(string kind, bool saved)
    {
        int creator, circle;
        await using (var db = await Services.GetRequiredService<IDbContextFactory<MediaDbContext>>().CreateDbContextAsync())
        {
            var (person, group) = (await db.Creators.FirstAsync(), await db.Circles.FirstAsync());
            (person.Description, person.DescriptionTranslated, group.Description, group.DescriptionTranslated) = ("原来的简介", "", "原来的简介", "");
            await db.SaveChangesAsync();
            (creator, circle) = (person.Id, group.Id);
        }
        async Task<string?> StoredAsync()
        {
            await using var db = await Services.GetRequiredService<IDbContextFactory<MediaDbContext>>().CreateDbContextAsync();
            return kind == "人物" ? await db.Creators.Where(c => c.Id == creator).Select(c => c.Description).SingleAsync()
                : await db.Circles.Where(c => c.Id == circle).Select(c => c.Description).SingleAsync();
        }
        if (kind == "人物") await CheckAsync(Render<CreatorPage>(p => p.Add(x => x.Id, creator)), ".creator-description-card textarea");
        else await CheckAsync(Render<CirclePage>(p => p.Add(x => x.Id, circle)), ".circle-description-card textarea");

        async Task CheckAsync<T>(IRenderedComponent<T> page, string box) where T : IComponent
        {
            page.WaitForElement(box);
            await page.InvokeAsync(() => page.Find(box).Input("第一次"));
            Assert.Null(page.Find(box).Closest("[inert]"));
            _save.Arm();
            await page.ClickAsync("button", "保存修改");
            await _save.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            page.WaitForAssertion(() => Assert.NotNull(page.Find(box).Closest("[inert]")));
            await page.InvokeAsync(() => page.Find(box).Input("第二次"));
            if (saved) _save.Release.SetResult();
            else _save.Release.SetException(new IOException("disk full"));
            page.WaitForAssertion(() => Assert.Null(page.Find(box).Closest("[inert]")));

            Assert.Contains(Toasts.ShownSnackbars, s => s.Message == (saved ? "保存成功" : "保存失败，请稍后重试。"));
            Assert.Equal(saved ? "第一次" : "原来的简介", await StoredAsync());
            // 后来输入的还在，离开时照样会问，也还能保存。
            await AsksAsync();
            await page.ClickAsync("button", "保存修改");
            await BrowserPromptAsync(false);
            page.WaitForAssertion(() => Assert.Null(page.Find(box).Closest("[inert]")));
            Assert.Equal("第二次", await StoredAsync());
            await LeavesQuietlyAsync();
        }
    }

    [Fact]
    public async Task ScheduledTasks_RefreshButtonAsksBeforeDroppingEdits()
    {
        Settings.Current.Tasks.ScheduledTasks = [new() { Type = "Demo", Name = "演示任务", CronExpression = "0 3 * * *", Enabled = true }];
        var page = Render<ScheduledTasksPage>();
        await FillAsync(page, "Cron 表达式", "0 5 * * *");
        Assert.Contains("定时任务配置", await AsksAsync());
        await page.ClickAsync("button", "刷新");
        await Dialogs.ClickAsync("button", "继续编辑");
        Assert.Equal("0 5 * * *", page.Find("input[type=text]").GetAttribute("value"));
        await page.ClickAsync("button", "刷新");
        await Dialogs.ClickAsync("button", "不保存，离开");
        page.WaitForAssertion(() => Assert.Equal("0 3 * * *", page.Find("input[type=text]").GetAttribute("value")));
        await LeavesQuietlyAsync();
    }
}
