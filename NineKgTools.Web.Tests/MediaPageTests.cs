using Bunit;
using Microsoft.AspNetCore.Components;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Favorites;
using NineKgTools.Core.Services.Media;
using NineKgTools.Pages.Medias;

namespace NineKgTools.Web.Tests;

public sealed class MediaPageTests : WebTest
{
    private const int Id = 1, OtherId = 2;

    /// <summary>把数据库提交停在半路，模拟很慢的保存。</summary>
    private sealed class PauseCommit : DbTransactionInterceptor
    {
        public bool Armed { get; set; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (!Armed) return result;
            Entered.TrySetResult();
            await Release.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            return result;
        }
    }

    private readonly PauseCommit _commit = new();
    private IRenderedComponent<MediaPage> _page = null!;
    private Dictionary<int, string> _before = null!;

    protected override void ConfigureServices(IServiceCollection services) =>
        services.ConfigureDbContext<MediaDbContext>(options => options.AddInterceptors(_commit));

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        _before = await TitlesAsync();
        _page = Render<MediaPage>(p => p.Add(x => x.Id, Id));
        _page.WaitForElement(".media-title");
    }

    private async Task<Dictionary<int, string>> TitlesAsync()
    {
        await using var db = await Services.GetRequiredService<IDbContextFactory<MediaDbContext>>().CreateDbContextAsync();
        return await db.Medias.ToDictionaryAsync(m => m.Id, m => m.Title);
    }

    private Task ClickAsync(string button) => _page.ClickAsync("button", button);

    private Task RenameAsync(string title) => _page.ActAsync("label", "标题",
        label => _page.Find($"#{label.GetAttribute("for")}").Change(title));

    private bool CanRemove => _page.FindAll("[aria-label=更多操作]").Count > 0;

    /// <summary>从更多菜单打开移除确认框，返回框里写的作品名。</summary>
    private async Task<string> AskToRemoveAsync()
    {
        await ClickAsync("更多操作");
        await Popovers.ClickAsync(".mud-menu-item", "从库中移除");
        return Dialogs.WaitForElement(".nk-dialog-target-card__name").TextContent.Trim();
    }

    private async Task AnswerAsync(string button)
    {
        await Dialogs.ClickAsync("button", button);
        Dialogs.WaitForAssertion(() => Assert.Empty(Dialogs.FindAll(".mud-dialog")));
    }

    [Fact]
    public async Task RemovalNamesTheSavedWork_AndIsUnavailableWhileEditing()
    {
        await ClickAsync("编辑");
        await RenameAsync(_before[OtherId]);
        Assert.False(CanRemove);
        await ClickAsync("保存");
        _page.WaitForAssertion(() => Assert.Contains("已被其他媒体使用", _page.Markup));
        Assert.False(CanRemove); // 重名保存失败后还在编辑

        await ClickAsync("取消");
        Assert.Equal(_before[Id], await AskToRemoveAsync());
        await AnswerAsync("取消");
        Assert.Equal(_before, await TitlesAsync());

        await ClickAsync("编辑");
        await RenameAsync("改好的标题");
        await ClickAsync("保存");
        Assert.Equal("改好的标题", await AskToRemoveAsync());
        await AnswerAsync("移除");
        _page.WaitForAssertion(() => Assert.Contains(Toasts.ShownSnackbars, s => s.Message == "已从库中移除"));
        _before.Remove(Id);
        Assert.Equal(_before, await TitlesAsync());
    }

    [Theory]
    [InlineData("标题")]
    [InlineData("收藏")]
    [InlineData("关联作品")]
    public async Task RemovalStops_WhenTheWorkWasChangedElsewhere(string change)
    {
        await using (var db = await Services.GetRequiredService<IDbContextFactory<MediaDbContext>>().CreateDbContextAsync())
            await db.MediaFavorites.Where(f => f.MediaBaseId == Id).ExecuteDeleteAsync();
        Assert.Equal(_before[Id], await AskToRemoveAsync());
        var media = Services.GetRequiredService<ScopedOperation<MediaService>>();
        switch (change)
        {
            case "标题":
                var edit = (await media.LoadEditAsync(Id))!;
                edit.Draft.Title = _before[Id] = "另一个窗口改的标题";
                await media.SaveEditAsync(edit);
                break;
            case "收藏":
                await Services.GetRequiredService<ScopedOperation<FavoriteService>>()
                    .RunAsync(s => s.AddMediaToFavoriteAsync(1, Id));
                break;
            case "关联作品":
                await media.RunAsync(s => s.UpdateRelatedMediasAsync(Id, [OtherId], []));
                break;
        }

        await AnswerAsync("移除");
        _page.WaitForAssertion(() => Assert.Contains(Toasts.ShownSnackbars, s => s.Severity == Severity.Warning));
        Assert.Equal(_before, await TitlesAsync());

        // 页面换成最新内容，看得到刚才的变化，核对后可以重新移除
        _page.WaitForAssertion(() =>
        {
            Assert.Equal(_before[Id], _page.Find(".media-title").TextContent.Trim());
            if (change == "收藏") Assert.Equal("已收藏", _page.Find(".favorite-button").TextContent.Trim());
            if (change == "关联作品") Assert.Contains(_before[OtherId], _page.Markup);
        });
        await AskToRemoveAsync();
        await AnswerAsync("移除");
        _page.WaitForAssertion(() => Assert.Contains(Toasts.ShownSnackbars, s => s.Message == "已从库中移除"));
        _before.Remove(Id);
        Assert.Equal(_before, await TitlesAsync());
    }

    [Fact]
    public async Task SaveThatFinishesAfterThePageMoved_LeavesTheNewWorkOnScreen()
    {
        await ClickAsync("编辑");
        await RenameAsync("改好的标题");
        _commit.Armed = true;
        await ClickAsync("保存");
        await _commit.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        _page.Render(p => p.Add(x => x.Id, OtherId));
        _page.WaitForAssertion(() => Assert.Equal(_before[OtherId], _page.Find(".media-title").TextContent.Trim()));

        _commit.Release.SetResult();
        _page.WaitForAssertion(() => Assert.Contains(Toasts.ShownSnackbars, s => s.Message == "保存成功"));
        Assert.Equal(_before[OtherId], _page.Find(".media-title").TextContent.Trim());
        _before[Id] = "改好的标题";
        Assert.Equal(_before, await TitlesAsync());
    }

    [Fact]
    public async Task RemovalStops_WhenThePageMovedToAnotherWork()
    {
        Assert.Equal(_before[Id], await AskToRemoveAsync());
        _page.Render(p => p.Add(x => x.Id, OtherId));
        _page.WaitForAssertion(() => Assert.Equal(_before[OtherId], _page.Find(".media-title").TextContent.Trim()));

        await AnswerAsync("移除");
        _page.WaitForAssertion(() => Assert.Contains(Toasts.ShownSnackbars, s => s.Severity == Severity.Warning));
        Assert.Equal(_before, await TitlesAsync());
    }
}
