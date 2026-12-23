using System.Data.Common;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Media;
using NineKgTools.Pages.Creators;
using NineKgTools.Pages.Medias;

namespace NineKgTools.Web.Tests;

/// <summary>从一部作品、一个人物跳到另一个时，页面组件还是原来那个，只是编号变了。不能把两个的内容混在一起。</summary>
public sealed class PageReuseTests : WebTest
{
    /// <summary>停住下一次读取作品的查询。</summary>
    private sealed class PauseRead : DbCommandInterceptor
    {
        public bool Armed { get; set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (!Armed || !command.CommandText.Contains("Medias")) return result;
            Armed = false;
            Entered.TrySetResult();
            await Release.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            return result;
        }
    }

    private readonly PauseRead _read = new();
    private BunitNavigationManager Navigation => Services.GetRequiredService<BunitNavigationManager>();

    protected override void ConfigureServices(IServiceCollection services) =>
        services.ConfigureDbContext<MediaDbContext>(options => options.AddInterceptors(_read));

    private Task<MediaDbContext> DbAsync() => Services.GetRequiredService<IDbContextFactory<MediaDbContext>>().CreateDbContextAsync();

    [Theory]
    [InlineData("人物")]
    [InlineData("社团")]
    public async Task AnotherCreatorOrCircle_IsReadAgainAndTheDraftIsDropped(string kind)
    {
        int[] ids;
        await using (var db = await DbAsync())
        {
            var (people, groups) = (await db.Creators.OrderBy(c => c.Id).Take(2).ToListAsync(), await db.Circles.OrderBy(c => c.Id).Take(2).ToListAsync());
            for (var i = 0; i < 2; i++)
                (people[i].Description, people[i].AliasNames, groups[i].Description, groups[i].AliasNames) = ($"简介 {i}", [$"别名 {i}"], $"简介 {i}", [$"别名 {i}"]);
            await db.SaveChangesAsync();
            ids = kind == "人物" ? [people[0].Id, people[1].Id] : [groups[0].Id, groups[1].Id];
        }
        async Task<string[]> StoredAsync()
        {
            await using var db = await DbAsync();
            return kind == "人物"
                ? (await db.Creators.Where(c => ids.Contains(c.Id)).ToListAsync()).Select(c => $"{c.Id} {c.Name} {string.Join(",", c.AliasNames)} {c.Description} {string.Join(",", c.Types)}").ToArray()
                : (await db.Circles.Where(c => ids.Contains(c.Id)).ToListAsync()).Select(c => $"{c.Id} {c.Name} {string.Join(",", c.AliasNames)} {c.Description}").ToArray();
        }
        var before = await StoredAsync();
        if (kind == "人物") await CheckAsync(Render<CreatorPage>(p => p.Add(x => x.Id, ids[0])), page => page.Render(p => p.Add(x => x.Id, ids[1])), "creator");
        else await CheckAsync(Render<CirclePage>(p => p.Add(x => x.Id, ids[0])), page => page.Render(p => p.Add(x => x.Id, ids[1])), "circle");

        async Task CheckAsync<T>(IRenderedComponent<T> page, Action<IRenderedComponent<T>> open, string css) where T : IComponent
        {
            var box = $".{css}-description-card textarea";
            page.WaitForElement(box);
            await page.InvokeAsync(() => page.Find(box).Input("写给第一个的"));
            // 在询问框里选了不保存。
            await Dialogs.InvokeAsync(() => Navigation.NavigateTo($"/{css}/{ids[1]}"));
            await Dialogs.ClickAsync("button", "不保存，离开");
            Dialogs.WaitForAssertion(() => Assert.Empty(Dialogs.FindAll(".mud-dialog")));
            open(page);
            page.WaitForAssertion(() => Assert.Contains("简介 1", page.Find(box).TextContent + page.Find(box).GetAttribute("value")));
            Assert.DoesNotContain("写给第一个的", page.Markup);

            await page.ClickAsync("button", "保存修改");
            page.WaitForAssertion(() => Assert.Contains(Toasts.ShownSnackbars, s => s.Message == "保存成功"));
            Assert.Equal(before, await StoredAsync());
        }
    }

    [Fact]
    public async Task SlowReadOfThePreviousWork_DoesNotReplaceTheCurrentOne()
    {
        async Task<string> TitleAsync(int id) => (await Services.GetRequiredService<ScopedOperation<MediaService>>().LoadEditAsync(id))!.Draft.Title;
        var (first, second) = (await TitleAsync(1), await TitleAsync(2));
        var page = Render<MediaPage>(p => p.Add(x => x.Id, 1));
        page.WaitForAssertion(() => Assert.Equal(first, page.Find(".media-title").TextContent.Trim()));
        _read.Armed = true;
        page.Render(p => p.Add(x => x.Id, 2));
        await _read.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        page.Render(p => p.Add(x => x.Id, 1)); // 还没读完就按了浏览器的后退
        page.WaitForAssertion(() => Assert.Equal(first, page.Find(".media-title").TextContent.Trim()));
        _read.Release.SetResult();
        await Task.Delay(200);
        Assert.Equal(first, page.Find(".media-title").TextContent.Trim());
        page.Render(p => p.Add(x => x.Id, 2));
        page.WaitForAssertion(() => Assert.Equal(second, page.Find(".media-title").TextContent.Trim()));
    }

    [Theory]
    [InlineData("人物")]
    [InlineData("社团")]
    public async Task ManagingWorks_KeepsTheOnesAddedMeanwhile(string kind)
    {
        int id, late;
        Task<int[]> WorksOfAsync(MediaDbContext db, int owner) => kind == "人物"
            ? db.Creators.Where(c => c.Id == owner).SelectMany(c => c.Medias).Select(m => m.Id).Order().ToArrayAsync()
            : db.Circles.Where(c => c.Id == owner).SelectMany(c => c.Medias).Select(m => m.Id).Order().ToArrayAsync();
        await using (var db = await DbAsync())
        {
            id = kind == "人物" ? await db.Creators.Where(c => c.Medias.Count > 1).Select(c => c.Id).FirstAsync()
                : await db.Circles.Where(c => c.Medias.Count > 1).Select(c => c.Id).FirstAsync();
            var own = await WorksOfAsync(db, id);
            late = await db.Medias.Where(m => !own.Contains(m.Id)).Select(m => m.Id).FirstAsync();
        }
        if (kind == "人物") await CheckAsync(Render<CreatorPage>(p => p.Add(x => x.Id, id)));
        else await CheckAsync(Render<CirclePage>(p => p.Add(x => x.Id, id)));

        async Task CheckAsync<T>(IRenderedComponent<T> page) where T : IComponent
        {
            page.WaitForAssertion(() => Assert.Contains("保存修改", page.Markup));
            int[] before;
            await using (var db = await DbAsync())
            {
                // 页面开着的时候，后台又入库了一部。
                var media = await db.Medias.Include(m => m.Creators).SingleAsync(m => m.Id == late);
                if (kind == "人物") media.Creators.Add(await db.Creators.SingleAsync(c => c.Id == id));
                else media.Circle = await db.Circles.SingleAsync(c => c.Id == id);
                await db.SaveChangesAsync();
                before = await WorksOfAsync(db, id);
            }
            Assert.Contains(late, before);
            var open = ((IRenderedComponent<IComponent>)page).FindComponents<MudIconButton>().Single(b => b.Instance.Icon == Icons.Material.Filled.Edit && b.Instance.Color == Color.Warning);
            await page.InvokeAsync(() => open.Find("button").Click());
            Dialogs.WaitForAssertion(() => Assert.Contains(Dialogs.FindAll(".mud-dialog button"), b => b.TextContent.Trim().StartsWith("确定（")));
            await Dialogs.InvokeAsync(() => Dialogs.FindAll(".mud-dialog button").Single(b => b.TextContent.Trim().StartsWith("确定（")).Click());
            page.WaitForAssertion(() => Assert.Contains(Toasts.ShownSnackbars, s => s.Message == "关联作品已更新"));
            await using var after = await DbAsync();
            Assert.Equal(before, await WorksOfAsync(after, id));

            // 选择作品期间另一个窗口把它删除了，不能说成功，也不能让整个页面出错。
            await page.InvokeAsync(() => open.Find("button").Click());
            Dialogs.WaitForAssertion(() => Assert.Contains(Dialogs.FindAll(".mud-dialog button"), b => b.TextContent.Trim().StartsWith("确定（")));
            await Services.GetRequiredService<ScopedOperation<CreatorService>>().RunAsync(s => kind == "人物" ? s.DeleteCreatorAsync(id) : s.DeleteCircleAsync(id));
            await Dialogs.InvokeAsync(() => Dialogs.FindAll(".mud-dialog button").Single(b => b.TextContent.Trim().StartsWith("确定（")).Click());
            page.WaitForAssertion(() => Assert.Contains(Toasts.ShownSnackbars, s => s.Severity == Severity.Error && s.Message.Contains("已经被删除")));
            Assert.Single(Toasts.ShownSnackbars, s => s.Message == "关联作品已更新");
        }
    }
}
