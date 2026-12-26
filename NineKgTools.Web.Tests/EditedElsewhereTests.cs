using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Favorites;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Tags;
using NineKgTools.Pages.Creators;
using NineKgTools.Pages.Medias;
using NineKgTools.Pages.Tags;

namespace NineKgTools.Web.Tests;

/// <summary>页面开着的时候，同一条记录在另一个窗口里或者入库时变了。</summary>
public sealed class EditedElsewhereTests : WebTest
{
    private Task<MediaDbContext> DbAsync() => Services.GetRequiredService<IDbContextFactory<MediaDbContext>>().CreateDbContextAsync();
    private ScopedOperation<T> Use<T>() where T : notnull => Services.GetRequiredService<ScopedOperation<T>>();

    private static Task FillAsync<T>(IRenderedComponent<T> page, string label, string value) where T : IComponent =>
        page.ActAsync("label", label, e => page.Find($"#{e.GetAttribute("for")}").Change(value));

    private void AssertToast(Severity severity, string message) =>
        Assert.Equal((severity, message), (Assert.Single(Toasts.ShownSnackbars).Severity, Toasts.ShownSnackbars.Single().Message));

    /// <summary>编辑到一半打开收藏夹弹层。</summary>
    private async Task<IRenderedComponent<MediaPage>> OpenFavoritesAsync()
    {
        await using (var db = await DbAsync()) await db.MediaFavorites.Where(f => f.MediaBaseId == 1).ExecuteDeleteAsync();
        var page = Render<MediaPage>(p => p.Add(x => x.Id, 1));
        await page.ClickAsync("button", "编辑");
        await FillAsync(page, "标题", "改过的标题");
        await page.InvokeAsync(() => page.Find(".favorite-button").Click());
        Popovers.WaitForElement(".favorite-list");
        return page;
    }

    [Fact]
    public async Task FavoriteDeletedElsewhere_IsNotTicked()
    {
        var page = await OpenFavoritesAsync();
        var count = Popovers.FindAll(".favorite-item").Count;
        await Use<FavoriteService>().RunAsync(s => s.RemoveFavoriteAsync(2));
        await Popovers.InvokeAsync(() => Popovers.FindAll(".favorite-item input[type=checkbox]")[1].Change(true));
        page.WaitForAssertion(() => AssertToast(Severity.Error, "这个收藏夹已经被删除，没有收藏。"));
        Popovers.WaitForAssertion(() => Assert.Equal(count - 1, Popovers.FindAll(".favorite-item").Count));
        Assert.Equal("收藏", page.Find(".favorite-button").TextContent.Trim());

        // 收藏和编辑的内容互不影响
        await Popovers.InvokeAsync(() => Popovers.FindAll(".favorite-item input[type=checkbox]")[0].Change(true));
        await page.ClickAsync("button", "保存");
        page.WaitForAssertion(() => Assert.Contains(Toasts.ShownSnackbars, s => s.Message == "保存成功"));
        await using var db = await DbAsync();
        var saved = await db.Medias.Where(m => m.Id == 1).Select(m => new { m.Title, Favorites = m.Favorites.Count }).SingleAsync();
        Assert.Equal(("改过的标题", 1), (saved.Title, saved.Favorites));
    }

    [Fact]
    public async Task FavoriteNameThatExists_IsExplainedAndTheDraftSurvives()
    {
        var page = await OpenFavoritesAsync();
        await Popovers.InvokeAsync(() => Popovers.FindAll("input").Last().Change("个人精选"));
        await Popovers.InvokeAsync(() => Popovers.FindAll("input").Last().KeyUp(new KeyboardEventArgs { Key = "Enter" }));
        page.WaitForAssertion(() => AssertToast(Severity.Error, "已经有名为“个人精选”的收藏夹了。"));
        Assert.Equal("个人精选", Popovers.FindAll("input").Last().GetAttribute("value")); // 名字留着，改一改就能用
        Assert.Contains("改过的标题", page.Markup);
    }

    [Theory]
    [InlineData("人物")]
    [InlineData("社团")]
    public async Task SavingOnlyTheDescription_KeepsWhatWasMergedMeanwhile(string kind)
    {
        int id;
        string name;
        await using (var db = await DbAsync())
        {
            var (person, group) = (await db.Creators.FirstAsync(), await db.Circles.FirstAsync());
            (person.Description, group.Description) = ("原来的简介", "原来的简介"); // 没有简介时页面不显示输入框
            await db.SaveChangesAsync();
            (id, name) = kind == "人物" ? (person.Id, person.Name) : (group.Id, group.Name);
        }
        if (kind == "人物") await CheckAsync(Render<CreatorPage>(p => p.Add(x => x.Id, id)), ".creator-description-card textarea");
        else await CheckAsync(Render<CirclePage>(p => p.Add(x => x.Id, id)), ".circle-description-card textarea");

        async Task CheckAsync<T>(IRenderedComponent<T> page, string box) where T : IComponent
        {
            page.WaitForElement(box);
            var people = Use<CreatorService>();
            // 后台入库时，站点给了别名、职责和译文
            if (kind == "人物") await people.RunAsync(s => s.AddOrUpdateCreator(new Creator { Name = name, AliasNames = ["站点上的别名"], Types = [CreatorType.Director], DescriptionTranslated = "站点给的译文" }));
            else await people.RunAsync(s => s.AddOrUpdateCircle(new Circle { Name = name, AliasNames = ["站点上的别名"], DescriptionTranslated = "站点给的译文" }));

            await page.InvokeAsync(() => page.Find(box).Input("只改了简介"));
            await page.ClickAsync("button", "保存修改");
            page.WaitForAssertion(() => AssertToast(Severity.Success, "保存成功"));
            var (creator, circle) = (await people.RunAsync(s => s.GetCreatorAsync(id)), await people.RunAsync(s => s.GetCircleAsync(id)));
            var saved = kind == "人物" ? (creator!.Description, creator.DescriptionTranslated, creator.AliasNames) : (circle!.Description, circle.DescriptionTranslated, circle.AliasNames);
            Assert.Equal(("只改了简介", "站点给的译文"), (saved.Description, saved.DescriptionTranslated));
            Assert.Contains("站点上的别名", saved.AliasNames);
            if (kind == "人物") Assert.Contains(CreatorType.Director, creator!.Types);
        }
    }

    [Fact]
    public async Task SavingOnlyTheDescriptionOfATag_KeepsTheNewNameAndGroup()
    {
        var page = Render<TagPage>(p => p.Add(x => x.TagId, 1));
        page.WaitForElement("label");
        int group;
        await using (var db = await DbAsync())
        {
            var tag = await db.Tags.Include(t => t.TopTag).SingleAsync(t => t.Id == 1);
            (tag.Name, tag.TopTag) = ("另一个窗口改的名字", await db.TopTags.FirstAsync(t => t.Id != tag.TopTag.Id));
            await db.SaveChangesAsync();
            group = tag.TopTag.Id;
        }
        foreach (var text in new[] { "只改了描述", "又改了描述" }) // 不离开页面接着改
        {
            await page.InvokeAsync(() => page.Find($"#{page.FindAll("label").Single(l => l.TextContent.Trim() == "标签描述").GetAttribute("for")}").Input(text));
            await page.ClickAsync("button", "保存修改");
            page.WaitForAssertion(() => AssertToast(Severity.Success, "标签保存成功"));
            Toasts.Clear();
            await using var db = await DbAsync();
            var saved = await db.Tags.Where(t => t.Id == 1).Select(t => new { t.Name, Group = t.TopTag.Id, t.Description }).SingleAsync();
            Assert.Equal(("另一个窗口改的名字", group, text), (saved.Name, saved.Group, saved.Description));
        }
    }

    [Fact]
    public async Task ChangingManyMappings_IsNotStoppedByOneThatIsGone()
    {
        var page = Render<TagsMappingsPage>();
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("tbody input.mud-switch-input")));
        int[] active;
        await using (var db = await DbAsync()) active = await db.TagMappings.Where(m => m.IsActive).OrderBy(m => m.Id).Select(m => m.Id).ToArrayAsync();
        await Use<TagMappingService>().RunAsync(s => s.DeleteMappingAsync(active[0])); // 另一个窗口
        await page.InvokeAsync(() => page.FindAll("thead input[type=checkbox]").First().Change(true));
        await page.ClickAsync("button", "批量禁用");
        page.WaitForAssertion(() => AssertToast(Severity.Warning, $"已禁用 {active.Length - 1} 个映射，另外 1 个已经在别处删除"));
        page.WaitForAssertion(() => Assert.DoesNotContain(page.FindAll("tbody input.mud-switch-input"), i => i.HasAttribute("checked"))); // 列表也是新的
        await using var after = await DbAsync();
        Assert.False(await after.TagMappings.AnyAsync(m => m.IsActive));
    }

    [Fact]
    public async Task TagWithARemovedWork_CanStillBeOpened()
    {
        int media;
        string name;
        await using (var db = await DbAsync())
        {
            var tag = await db.Tags.Where(t => t.Medias.Count > 0).OrderBy(t => t.TopTag.Id).Select(t => new { t.Name, Media = t.Medias.First().Id }).FirstAsync();
            (name, media) = (tag.Name, tag.Media);
        }
        var page = Render<TagsPage>();
        page.WaitForAssertion(() => Assert.Contains(page.FindAll(".mud-chip"), c => c.TextContent.Trim() == name));
        await Use<MediaService>().RunAsync(s => s.RemoveMediaAsync(media));
        await page.InvokeAsync(() => page.FindAll(".mud-chip").First(c => c.TextContent.Trim() == name).Click());
        Dialogs.WaitForAssertion(() => Assert.Contains("编辑标签", Dialogs.Markup));
    }

    private IRenderedComponent<TagsMappingsPage> OpenMappings()
    {
        var page = Render<TagsMappingsPage>();
        page.WaitForAssertion(() => Assert.Contains("识别源原始标签1", page.Markup));
        return page;
    }

    private static AngleSharp.Dom.IElement Row(IRenderedComponent<TagsMappingsPage> page) =>
        page.FindAll("tr").Single(r => r.TextContent.Contains("识别源原始标签1"));

    [Fact]
    public async Task MappingDisabledElsewhere_IsNotEnabledByDisablingItAgain()
    {
        var page = OpenMappings();
        await Use<TagMappingService>().RunAsync(s => s.SetMappingActiveAsync(1, false));
        await page.InvokeAsync(() => Row(page).QuerySelector("input.mud-switch-input")!.Change(false));
        page.WaitForAssertion(() => AssertToast(Severity.Success, "已禁用映射"));
        await using var db = await DbAsync();
        Assert.False((await db.TagMappings.SingleAsync(m => m.Id == 1)).IsActive);
    }

    [Fact]
    public async Task MappingDeletedElsewhere_IsNotReportedAsSaved()
    {
        var page = OpenMappings();
        await page.InvokeAsync(() => Row(page).QuerySelectorAll("td[data-label=操作] button")[0].Click());
        Dialogs.WaitForElement(".mud-dialog input");
        await Use<TagMappingService>().RunAsync(s => s.DeleteMappingAsync(1));
        await Dialogs.ClickAsync("button", "保存更改");
        page.WaitForAssertion(() => AssertToast(Severity.Warning, "这条映射已经被删除，没有保存。"));
        page.WaitForAssertion(() => Assert.DoesNotContain("识别源原始标签1", page.Markup));
    }
}
