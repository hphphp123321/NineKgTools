using System.Reflection;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using NineKgTools.Auth;
using NineKgTools.Components.Common;
using NineKgTools.Components.Search;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Services.Tags;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Auth;
using NineKgTools.Core.Models.Search;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Configs;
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
    private readonly PauseSave _save = new();
    private readonly PauseIndex _index = new();

    protected override void ConfigureServices(IServiceCollection services)
    {
        services.AddScoped<AuthService>().AddSingleton<IPasswordHasher<User>, PasswordHasher<User>>();
        services.ConfigureDbContext<MediaDbContext>(options => options.AddInterceptors(_save, _index));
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
    private async Task BrowserPromptAsync(bool enabled)
    {
        // 调用记录是界面的线程写的，也在那里数，不会数到一半又多一条
        async Task<bool> IsEnabledAsync()
        {
            var calls = Array.Empty<string>();
            await Dialogs.InvokeAsync(() => calls = [.. JSInterop.Invocations.Select(call => call.Identifier)]);
            return calls.Count(name => name.EndsWith("enableNavigationPrompt")) > calls.Count(name => name.EndsWith("disableNavigationPrompt"));
        }
        for (var i = 0; await IsEnabledAsync() != enabled; i++)
        {
            Assert.True(i < 100, "等了五秒还没有");
            await Task.Delay(50);
        }
    }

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
    public async Task SearchResult_OpensTheWorkFromAPageThatAsksBeforeLeaving()
    {
        var page = Render<MediaPage>(p => p.Add(x => x.Id, 1));
        page.WaitForElement(".media-title");
        await using var db = await Services.GetRequiredService<IDbContextFactory<MediaDbContext>>().CreateDbContextAsync();
        var other = await db.Medias.Include(m => m.Category).SingleAsync(m => m.Id == 3);
        var results = Render<SearchResultPreview>(p => p.Add(x => x.SearchResult, new GlobalSearchResult { MediaResults = [new() { Entity = other }] }));
        await results.InvokeAsync(() => results.Find(".media-result-card").Click());
        await EventuallyAsync(() => Location == "/media/3");
        Assert.DoesNotContain(Navigation.History, entry => entry.ForceLoad); // 不能接着刷新整个页面，那样会留在原处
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelledInfo_IsNotWrittenByTheNextSave(bool existing)
    {
        var media = Services.GetRequiredService<ScopedOperation<MediaService>>();
        var edit = (await media.LoadEditAsync(1))!;
        edit.Draft.Infos = new() { ["音轨"] = "双声道" };
        await media.SaveEditAsync(edit);
        var page = await EditMediaAsync();
        await page.ClickAsync("button", existing ? "编辑 音轨" : "添加信息");
        if (!existing) await FillAsync(page, "键", "备注");
        await FillAsync(page, "值", "写错了的内容");
        await page.ClickAsync("button", "取消");
        page.WaitForAssertion(() => Assert.Contains(page.FindAll("button"), b => b.TextContent.Trim() == "编辑"));
        Assert.DoesNotContain("写错了的内容", page.Markup);

        await page.ClickAsync("button", "编辑");
        await FillAsync(page, "标题", "只改了标题");
        await page.ClickAsync("button", "保存");
        page.WaitForAssertion(() => Assert.Contains(Toasts.ShownSnackbars, s => s.Message == "保存成功"));
        var saved = (await media.LoadEditAsync(1))!.Draft;
        Assert.Equal("只改了标题", saved.Title);
        Assert.Equal(new Dictionary<string, string> { ["音轨"] = "双声道" }, saved.Infos);
    }

    [Fact]
    public async Task EmptyDescription_CanBeAdded()
    {
        var media = Services.GetRequiredService<ScopedOperation<MediaService>>();
        var edit = (await media.LoadEditAsync(1))!;
        (edit.Draft.Description, edit.Draft.DescriptionTranslated) = ("", "");
        await media.SaveEditAsync(edit);
        var page = await EditMediaAsync();
        await page.ClickAsync("button", "添加描述");
        await FillAsync(page, "描述内容 (HTML)", "新写的描述");
        await page.ClickAsync("button", "保存");
        page.WaitForAssertion(() => Assert.Contains(Toasts.ShownSnackbars, s => s.Message == "保存成功"));
        Assert.Equal("新写的描述", (await media.LoadEditAsync(1))!.Draft.Description);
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

    /// <summary>一个可以修改、保存的页面，以及现在写在数据库或配置文件里的内容。</summary>
    private sealed record Editor(IRenderedComponent<IComponent> Page, string Button, Func<string, Task> FillAsync, Func<Task<string?>> ReadAsync, string First, string Second)
    {
        /// <summary>从点保存之前开始停住写入，返回结束它的方法，参数是有没有成功。</summary>
        public required Func<Task<Action<bool>>> Hold { get; init; }

        public Task Change() => FillAsync(First);
        public async Task<bool> IsStored() => await ReadAsync() == First;
    }

    private async Task<Editor> OpenAsync(string kind)
    {
        Task<Action<bool>> HoldDatabaseAsync()
        {
            _save.Arm();
            return Task.FromResult<Action<bool>>(succeeds =>
            {
                if (succeeds) _save.Release.SetResult();
                else _save.Release.SetException(new IOException("disk full"));
            });
        }
        Task<MediaDbContext> DbAsync() => Services.GetRequiredService<IDbContextFactory<MediaDbContext>>().CreateDbContextAsync();
        Editor InDatabase<T>(IRenderedComponent<T> page, string button, Action<IRenderedComponent<T>, string> fill, Func<MediaDbContext, IQueryable<string?>> read)
            where T : IComponent => new((IRenderedComponent<IComponent>)page, button, text => page.InvokeAsync(() => fill(page, text)), async () =>
            {
                await using var db = await DbAsync();
                return await read(db).SingleAsync();
            }, "新的内容", "后来又改的内容")
            { Hold = HoldDatabaseAsync };

        // 占住配置的写入。没有成功用只读的配置文件模拟。
        async Task<Action<bool>> HoldConfigAsync()
        {
            var writer = (SemaphoreSlim)typeof(ConfigStore).GetField("_writer", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(Settings)!;
            await writer.WaitAsync();
            return succeeds =>
            {
                File.SetAttributes(Settings.ConfigPath, succeeds ? FileAttributes.Normal : FileAttributes.ReadOnly);
                writer.Release();
            };
        }
        Editor InConfig<T>(IRenderedComponent<T> page, string button, Func<string, Task> fill, Func<Config, string?> read, string first, string second) where T : IComponent =>
            new((IRenderedComponent<IComponent>)page, button, fill,
                async () => read((await ConfigStore.OpenAsync(Path.GetDirectoryName(Settings.ConfigPath)!)).Current), first, second)
            { Hold = HoldConfigAsync };

        await using (var db = await DbAsync())
        {
            var (person, group, label) = (await db.Creators.FirstAsync(), await db.Circles.FirstAsync(), await db.Tags.FirstAsync());
            (person.Description, person.DescriptionTranslated, group.Description, group.DescriptionTranslated) = ("原来的内容", "", "原来的内容", "");
            await db.SaveChangesAsync();
            Settings.Current.Tasks.ScheduledTasks = [new() { Type = "Demo", Name = "演示任务", CronExpression = "0 3 * * *", Enabled = true }];
            var website = Settings.Current.Website;
            website.DLsite.Enable = website.Bangumi.Enable = website.Steam.Enable = false;
            await Settings.SaveAsync();
            switch (kind)
            {
                case "作品":
                    return InDatabase(await EditMediaAsync(), "保存", (page, text) => page.Find($"#{page.FindAll("label").Single(l => l.TextContent.Trim() == "标题").GetAttribute("for")}").Change(text),
                        saved => saved.Medias.Where(m => m.Id == 1).Select(m => m.Title));
                case "人物":
                    var people = Render<CreatorPage>(p => p.Add(x => x.Id, person.Id));
                    people.WaitForElement(".creator-description-card textarea");
                    return InDatabase(people, "保存修改", (page, text) => page.Find(".creator-description-card textarea").Input(text),
                        saved => saved.Creators.Where(c => c.Id == person.Id).Select(c => c.Description));
                case "社团":
                    var circles = Render<CirclePage>(p => p.Add(x => x.Id, group.Id));
                    circles.WaitForElement(".circle-description-card textarea");
                    return InDatabase(circles, "保存修改", (page, text) => page.Find(".circle-description-card textarea").Input(text),
                        saved => saved.Circles.Where(c => c.Id == group.Id).Select(c => c.Description));
                case "标签":
                    var tags = Render<TagPage>(p => p.Add(x => x.TagId, label.Id));
                    tags.WaitForElement("label");
                    return InDatabase(tags, "保存修改",
                        (page, text) => page.Find($"#{page.FindAll("label").Single(l => l.TextContent.Trim() == "标签描述").GetAttribute("for")}").Input(text),
                        saved => saved.Tags.Where(t => t.Id == label.Id).Select(t => t.Description));
                case "站点管理":
                    var sites = Render<WebsitePage>();
                    return InConfig(sites, "保存网站配置", async count =>
                        {
                            for (var i = 0; i < int.Parse(count); i++) await sites.InvokeAsync(() => sites.FindAll(".website-card input[type=checkbox]")[i].Change(true));
                        }, config => new[] { config.Website.DLsite.Enable, config.Website.Bangumi.Enable, config.Website.Steam.Enable }.Count(enabled => enabled).ToString(), "1", "2"); // 启用了几个站点
                case "定时任务":
                    var tasks = Render<ScheduledTasksPage>();
                    return InConfig(tasks, "保存配置", text => FillAsync(tasks, "Cron 表达式", text),
                        config => config.Tasks.ScheduledTasks.Single().CronExpression, "0 5 * * *", "0 6 * * *");
                default:
                    var settings = Render<SettingsPage>();
                    return InConfig(settings, kind, text => FillAsync(settings, "代理服务器地址", text),
                        config => config.App.Proxy.ProxyAddr, "http://127.0.0.1:7890", "http://127.0.0.1:7891");
            }
        }
    }

    public static TheoryData<string, bool> SlowSaves()
    {
        var data = new TheoryData<string, bool>();
        foreach (var kind in new[] { "作品", "人物", "社团", "标签", "站点管理", "定时任务", "保存应用设置", "保存全部" })
        {
            data.Add(kind, true);
            data.Add(kind, false);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(SlowSaves))]
    public async Task LeavingBeforeTheSaveIsDone_WaitsForTheResult(string kind, bool succeeds)
    {
        var editor = await OpenAsync(kind);
        var start = Location;
        await editor.Change();
        var finish = await editor.Hold();
        await editor.Page.ClickAsync("button", editor.Button);

        // 还没写完：刷新和关闭标签页要问，点了别的页面先等着。
        await BrowserPromptAsync(true);
        await GoAsync("/elsewhere");
        await Task.Delay(100);
        Assert.Equal((start, false), (Location, await editor.IsStored()));
        Assert.Empty(Dialogs.FindAll(".mud-dialog"));
        finish(succeeds);
        if (succeeds)
        {
            await EventuallyAsync(() => Location == "/elsewhere");
            Assert.Empty(Dialogs.FindAll(".mud-dialog"));
            Assert.True(await editor.IsStored());
            return;
        }

        // 没有保存成功：留在原处，内容还在，可以再保存。
        Assert.Contains("刚才没有保存成功", Dialogs.WaitForElement(".nk-dialog-content").TextContent);
        await Dialogs.ClickAsync("button", "继续编辑");
        Dialogs.WaitForAssertion(() => Assert.Empty(Dialogs.FindAll(".mud-dialog")));
        Assert.Equal((start, false), (Location, await editor.IsStored()));
        // 别的页面这时保存，不会把没有写成的带进配置文件。用户可能接着就选了放弃
        File.SetAttributes(Settings.ConfigPath, FileAttributes.Normal);
        await Settings.SaveAsync();
        Assert.False(await editor.IsStored());
        await BrowserPromptAsync(true);
        (await editor.Hold())(true);
        await editor.Page.ClickAsync("button", editor.Button);
        await BrowserPromptAsync(false);
        Assert.True(await editor.IsStored());
        await LeavesQuietlyAsync("/elsewhere");
    }

    /// <summary>保存要等一会儿才轮到，这期间又改了。写进去的是点保存时的内容，后来改的没有检查过，还算没有保存，放弃之后也不会留下。</summary>
    [Theory]
    [InlineData("作品")]
    [InlineData("人物")]
    [InlineData("社团")]
    [InlineData("标签")]
    [InlineData("站点管理")]
    [InlineData("定时任务")]
    [InlineData("保存应用设置")]
    [InlineData("保存全部")]
    public async Task ChangedWhileTheSaveIsWaiting_IsNotWrittenWithIt(string kind)
    {
        var editor = await OpenAsync(kind);
        await editor.FillAsync(editor.First);
        var finish = await editor.Hold();
        await editor.Page.ClickAsync("button", editor.Button);
        await editor.FillAsync(editor.Second);
        finish(true);
        // 有了结果才会问，没有保存成功时问的不一样。写完之前不能去读，Windows 上正打开着的配置文件换不掉
        Assert.Contains("改过之后还没有保存", await AsksAsync());
        Assert.Empty(Toasts.ShownSnackbars.Where(toast => toast.Severity == Severity.Error).Select(toast => toast.Message));
        Assert.Equal(editor.First, await editor.ReadAsync());

        await GoAsync("/elsewhere");
        Dialogs.WaitForElement(".mud-dialog");
        await Dialogs.ClickAsync("button", "不保存，离开");
        await EventuallyAsync(() => Location == "/elsewhere");
        await Settings.SaveAsync(); // 别的页面又保存了一次
        Assert.Equal(editor.First, await editor.ReadAsync());
    }

    /// <summary>点了保存，还没有写进去就点重置。要等有了结果再读，不然页面上是写进去之前的，实际生效的却是点保存时的那份，离开时也不会问。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResettingWhileTheSaveIsWaiting_ShowsWhatIsInEffect(bool succeeds)
    {
        var editor = await OpenAsync("保存全部");
        await editor.Change();
        var finish = await editor.Hold();
        await editor.Page.ClickAsync("button", editor.Button);
        await editor.Page.ClickAsync("button", "重置全部");
        finish(succeeds);
        editor.Page.WaitForAssertion(() => Assert.Contains(Toasts.ShownSnackbars, s => s.Message == "所有配置已重置"));
        var field = editor.Page.Find($"#{editor.Page.FindAll("label").Single(l => l.TextContent.Trim() == "代理服务器地址").GetAttribute("for")}");
        Assert.Equal((succeeds, succeeds ? editor.First : ""), (await editor.IsStored(), field.GetAttribute("value") ?? ""));
        await LeavesQuietlyAsync();
        File.SetAttributes(Settings.ConfigPath, FileAttributes.Normal);
    }

    /// <summary>定时任务在另一个页面维护。设置页打开之后、轮到写之前改过的，不能被它盖掉。</summary>
    [Fact]
    public async Task SavingAllSettings_KeepsTheScheduleThatIsWrittenJustBefore()
    {
        var schedule = await OpenAsync("定时任务");
        var settings = Render<SettingsPage>();
        await FillAsync(settings, "代理服务器地址", "http://127.0.0.1:7890");
        await schedule.Change();
        var finish = await schedule.Hold();
        await schedule.Page.ClickAsync("button", schedule.Button);
        await settings.ClickAsync("button", "保存全部");
        finish(true);
        settings.WaitForAssertion(() => Assert.Contains(Toasts.ShownSnackbars, s => s.Message == "所有配置保存成功"));
        Assert.Equal((schedule.First, "http://127.0.0.1:7890"), (await schedule.ReadAsync(), Settings.Current.App.Proxy.ProxyAddr));
    }

    [Fact]
    public async Task SlowSave_SaysThatItIsWaiting()
    {
        var editor = await OpenAsync("作品");
        await editor.Change();
        var finish = await editor.Hold();
        await editor.Page.ClickAsync("button", editor.Button);
        await GoAsync("/elsewhere");
        await EventuallyAsync(() => Toasts.ShownSnackbars.Any(s => s.Message == "正在保存，请稍等。"));
        finish(true);
        await EventuallyAsync(() => Location == "/elsewhere");
    }

    /// <summary>开着向量搜索时，写进数据库之后还要等 AI 服务。内容已经保存好了，离开不必等它。</summary>
    [Theory]
    [InlineData("作品")]
    [InlineData("标签")]
    public async Task LeavingWhileTheSearchIndexIsUpdated_DoesNotWait(string kind)
    {
        var editor = await OpenAsync(kind);
        var ai = Settings.Current.Ai;
        ai.UseAi = ai.Vector.Enable = ai.Vector.Media.Enable = ai.Vector.Tag.Enable = true;
        await editor.Change();
        _index.Armed = true;
        await editor.Page.ClickAsync("button", editor.Button);
        await _index.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(await editor.IsStored());
        await LeavesQuietlyAsync();
        _index.Release.SetException(new HttpRequestException("offline"));
    }

    /// <summary>开着向量搜索，写好之后 AI 服务一直没有答复。</summary>
    [Fact]
    public async Task SearchIndexStillBeingUpdated_LocksNothing()
    {
        var ai = Settings.Current.Ai;
        ai.UseAi = ai.Vector.Enable = ai.Vector.Media.Enable = true;
        var page = Render<MediaPage>(p => p.Add(x => x.Id, 1));
        await page.ClickAsync("button", "编辑");
        await FillAsync(page, "标题", "改过的标题");
        _index.Armed = true;
        await page.ClickAsync("button", "保存");
        await _index.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            // 同一部可以马上再改，不会被当成在别处改过
            page.WaitForAssertion(() => Assert.Contains(Toasts.ShownSnackbars, s => s.Message == "保存成功"));
            Toasts.Clear();
            await page.ClickAsync("button", "编辑");
            await FillAsync(page, "标题", "接着改的标题");
            await page.ClickAsync("button", "保存");
            page.WaitForAssertion(() => Assert.Contains(Toasts.ShownSnackbars, s => s.Message == "保存成功"));

            page.Render(p => p.Add(x => x.Id, 2));
            page.WaitForAssertion(() => Assert.False(page.FindAll("button").Single(b => b.TextContent.Trim() == "编辑").HasAttribute("disabled")));
        }
        finally { _index.Release.SetException(new HttpRequestException("offline")); }
        await using var db = await Services.GetRequiredService<IDbContextFactory<MediaDbContext>>().CreateDbContextAsync();
        Assert.Equal("接着改的标题", await db.Medias.Where(m => m.Id == 1).Select(m => m.Title).SingleAsync());
    }

    /// <summary>开着标签的向量搜索，AI 服务一直没有答复。以前要等它答复才显示新标签，用户以为没有成功，又建了一个同名的。</summary>
    [Fact]
    public async Task AddingATag_DoesNotWaitForTheSearchIndex()
    {
        var ai = Settings.Current.Ai;
        ai.UseAi = ai.Vector.Enable = ai.Vector.Tag.Enable = true;
        var page = Render<TagsPage>();
        IRenderedComponent<MudIconButton> Add() => page.FindComponents<MudIconButton>().First(b => b.Instance.Icon == Icons.Material.Filled.AddCircleOutline);
        page.WaitForAssertion(() => Add());
        _index.Armed = true;
        try
        {
            await page.InvokeAsync(() => Add().Find("button").Click());
            await FillAsync(Dialogs, "标签名字", "新标签");
            await Dialogs.ClickAsync("button", "添加");
            await _index.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            page.WaitForAssertion(() => Assert.Equal(["添加成功"], Toasts.ShownSnackbars.Select(s => s.Message)));
            page.WaitForAssertion(() => Assert.Contains(page.FindAll(".mud-chip"), c => c.TextContent.Trim() == "新标签"));
        }
        finally { _index.Release.SetException(new HttpRequestException("offline")); }
    }

    /// <summary>单页保存还没写完又点了保存全部，两次都没有写成。磁盘上还是原来的，要继续提醒。</summary>
    [Fact]
    public async Task SettingsSavedTwiceWithoutSuccess_StillCountAsUnsaved()
    {
        var editor = await OpenAsync("保存应用设置");
        await editor.Change();
        var finish = await editor.Hold();
        await editor.Page.ClickAsync("button", "保存应用设置");
        await editor.Page.ClickAsync("button", "保存全部");
        finish(false);
        await EventuallyAsync(() => Toasts.ShownSnackbars.Count(s => s.Severity == Severity.Error) == 2);
        Assert.False(await editor.IsStored());
        await BrowserPromptAsync(true);
        Assert.Contains("改过之后还没有保存", await AsksAsync());

        (await editor.Hold())(true);
        await editor.Page.ClickAsync("button", "保存全部");
        await BrowserPromptAsync(false);
        Assert.True(await editor.IsStored());
        await LeavesQuietlyAsync();
    }

    /// <summary>点了保存全部，没写完又改了文件配置单独保存，然后离开。前一次写好了，后一次还不知道能不能成功。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LeavingDuringTwoSettingsSaves_WaitsForBoth(bool succeeds)
    {
        const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Instance;
        var page = Render<SettingsPage>();
        var tabs = (Dictionary<string, SavedContent>)typeof(SettingsPage).GetField("_saved", hidden)!.GetValue(page.Instance)!;
        object Content(string tab) => typeof(SettingsPage).GetMethod("GetContent", hidden)!.Invoke(page.Instance, [tab])!;
        // 两次写入各自控制什么时候结束，其余和页面上的两个按钮一样
        TaskCompletionSource all = new(), files = new();
        var first = SavedContent.SaveAsync([.. tabs.Select(tab => (tab.Value, Content(tab.Key)))], () => all.Task);
        await page.InvokeAsync(() => page.FindAll(".mud-tab").Single(t => t.TextContent.Trim() == "文件配置").Click());
        await FillAsync(page, "最小文件大小（字节）", "2048");
        var second = tabs["files"].SaveAsync(Content("files"), () => files.Task);

        await GoAsync("/elsewhere");
        all.SetResult();
        await first;
        await Task.Delay(300);
        Assert.NotEqual("/elsewhere", Location);
        Assert.Empty(Dialogs.FindAll(".mud-dialog"));
        if (succeeds)
        {
            files.SetResult();
            await second;
            await EventuallyAsync(() => Location == "/elsewhere");
            Assert.Empty(Dialogs.FindAll(".mud-dialog"));
            Assert.Single(Navigation.History, entry => entry.Uri.EndsWith("elsewhere") && entry.Succeeded);
            return;
        }
        files.SetException(new IOException("disk full"));
        await Assert.ThrowsAsync<IOException>(() => second);
        Assert.Contains("“文件配置”刚才没有保存成功", Dialogs.WaitForElement(".nk-dialog-content").TextContent);
        await Dialogs.ClickAsync("button", "继续编辑");
        Dialogs.WaitForAssertion(() => Assert.Empty(Dialogs.FindAll(".mud-dialog")));
        Assert.NotEqual("/elsewhere", Location);
        Assert.Equal("2048", page.Find($"#{page.FindAll("label").Single(l => l.TextContent.Trim() == "最小文件大小（字节）").GetAttribute("for")}").GetAttribute("value"));
    }

    /// <summary>编辑期间另一个窗口把它删除了，这次保存没有写到任何地方。</summary>
    [Theory]
    [InlineData("标签", "这个标签已经被删除，没有保存。")]
    [InlineData("人物", "这个创作者已经被删除或合并，没有保存。")]
    [InlineData("社团", "这个社团已经被删除，没有保存。")]
    public async Task RecordDeletedMeanwhile_IsNotReportedAsSaved(string kind, string reason)
    {
        var editor = await OpenAsync(kind);
        await editor.Change();
        await using (var db = await Services.GetRequiredService<IDbContextFactory<MediaDbContext>>().CreateDbContextAsync())
        {
            var people = Services.GetRequiredService<ScopedOperation<CreatorService>>();
            if (kind == "标签") await Services.GetRequiredService<ScopedOperation<TagService>>().RunAsync(async s => await s.RemoveTagAsync(await db.Tags.FirstAsync()));
            else if (kind == "人物") await people.RunAsync(async s => await s.DeleteCreatorAsync(await db.Creators.Select(c => c.Id).FirstAsync()));
            else await people.RunAsync(async s => await s.DeleteCircleAsync(await db.Circles.Select(c => c.Id).FirstAsync()));
        }
        await editor.Page.ClickAsync("button", editor.Button);
        await EventuallyAsync(() => Toasts.ShownSnackbars.Any());
        Assert.Equal([(reason, Severity.Error)], Toasts.ShownSnackbars.Select(s => (s.Message, s.Severity)));
        Assert.Contains("新的内容", editor.Page.Markup); // 填写的还在，可以复制出来
        await BrowserPromptAsync(true);
        await AsksAsync();
    }

    [Theory]
    [InlineData(false, false, "甲")]
    [InlineData(true, false, "甲1")]
    [InlineData(false, true, "甲2")]
    [InlineData(true, true, "甲2")]
    public async Task SavedContent_IsTheLastOneThatWasWritten(bool first, bool second, string written)
    {
        var content = new SavedContent();
        content.Remember("甲");
        TaskCompletionSource one = new(), two = new();
        Task[] saves = [content.SaveAsync("甲1", () => one.Task), content.SaveAsync("甲2", () => two.Task)];
        Assert.False(content.Differs("甲2"));
        foreach (var (save, source, succeeds) in new[] { (saves[0], one, first), (saves[1], two, second) })
        {
            if (succeeds) source.SetResult();
            else source.SetException(new IOException("disk full"));
            await Record.ExceptionAsync(() => save);
        }
        Assert.Null(content.Saving);
        Assert.Equal([written], new[] { "甲", "甲1", "甲2" }.Where(text => !content.Differs(text)));
    }

    [Fact]
    public async Task SavedContent_ReadAgainWhileSaving_StillWaitsForTheResult()
    {
        // 保存期间点了重置，页面读到的正是还没写好的内容。
        var content = new SavedContent();
        content.Remember("甲");
        var writing = new TaskCompletionSource();
        var save = content.SaveAsync("甲1", () => writing.Task);
        content.Remember("甲1");
        writing.SetException(new IOException("disk full"));
        await Assert.ThrowsAsync<IOException>(() => save);
        Assert.Equal((true, false), (content.Differs("甲1"), content.Differs("甲")));
    }

    [Fact]
    public async Task SavedContent_TracksSeveralPartsAndOverlappingSaves()
    {
        SavedContent first = new(), second = new();
        first.Remember("甲");
        second.Remember("乙");
        TaskCompletionSource one = new(), both = new();
        var single = first.SaveAsync("甲1", () => one.Task);
        var all = SavedContent.SaveAsync([(first, "甲2"), (second, "乙2")], () => both.Task);
        var saving = first.Saving;
        Assert.Same(saving, second.Saving);
        one.SetResult();
        await single;
        Assert.Same(saving, first.Saving); // 先开始的那次写完了，后一次还没有

        both.SetException(new IOException("disk full"));
        await Assert.ThrowsAsync<IOException>(() => all);
        Assert.False(await saving!);
        Assert.Equal((null, null), (first.Saving, second.Saving));
        Assert.Equal((false, false), (first.Differs("甲1"), second.Differs("乙"))); // 回到各自上次写成功的内容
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
