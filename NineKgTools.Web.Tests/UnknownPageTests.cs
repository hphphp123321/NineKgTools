using Bunit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Tasks;
using NineKgTools.Core.Services.Progress;
using NineKgTools.Pages.Sources;

namespace NineKgTools.Web.Tests;

public class UnknownPageTests : WebTest
{
    private readonly PauseInbox _inbox = new();

    protected override void ConfigureServices(IServiceCollection services) =>
        services.ConfigureDbContext<MediaDbContext>(options => options.AddInterceptors(_inbox));

    private TaskProgressService Progress => Services.GetRequiredService<TaskProgressService>();

    private async Task ChangeAsync(Func<MediaDbContext, Task> change)
    {
        await using var db = await Services.GetRequiredService<IDbContextFactory<MediaDbContext>>().CreateDbContextAsync();
        await change(db);
    }

    /// <summary>演示库里有 4 个待识别的来源，把其中一部分改成因为站点没有答复而没识别成。</summary>
    private Task FailAsync(int count, params SiteFailure[] failures) => ChangeAsync(async db =>
    {
        var sources = await db.MediaSources.Where(s => !s.Identified).OrderBy(s => s.Id).Take(count).ToListAsync();
        Assert.Equal(count, sources.Count);
        foreach (var source in sources)
        {
            source.SiteFailures = failures;
            // 重新排队时要求文件确实存在。
            source.FullPath = Path.Combine(Folder("没识别成"), $"{source.Id}.mp3");
            await File.WriteAllTextAsync(source.FullPath, "test");
        }
        await db.SaveChangesAsync();
    });

    private void Start(string id) => Progress.CreateProgressReporter(id, "识别", taskType: TaskType.SingleSourceIdentification);

    private Task FinishAsync(string id) =>
        Progress.FinishAsync(TaskResult.CreateSuccess(id, "识别", taskType: TaskType.SingleSourceIdentification));

    private static async Task FollowAsync(IRenderedComponent<UnknownPage> page) =>
        await page.InvokeAsync(page.Instance.FollowActivityAsync);

    [Fact]
    public async Task Outage_IsExplainedPerRowAndRetryQueuesOnlyThoseSources()
    {
        await FailAsync(3, new SiteFailure("DLsite", SiteProblem.Unreachable), new SiteFailure("Steam", SiteProblem.Unreachable));
        var page = Render<UnknownPage>();
        var notice = page.WaitForElement(".pending-outage");
        Assert.Contains("3 个作品没能识别", notice.TextContent);
        Assert.Contains("连不上 DLsite、Steam，请检查网络或代理。", notice.TextContent);
        Assert.Equal("/settings", page.FindAll("a").Single(a => a.TextContent.Trim() == "设置代理").GetAttribute("href"));
        var reasons = page.FindAll(".pending-reason").Select(r => r.TextContent).ToArray();
        Assert.Equal(3, reasons.Count(r => r == "连不上 DLsite、Steam"));
        Assert.Equal(1, reasons.Count(r => r == "没有匹配结果"));

        await page.ClickAsync("button", "全部重试");
        page.WaitForAssertion(() => Assert.Equal(3, page.FindAll(".pending-reason").Count(r => r.TextContent == "正在重新识别")));
        Assert.Equal(3, Jobs.Submitted.Count);
        // 已经重新排队的不再提示，也就不会重复提交。
        Assert.Empty(page.FindAll(".pending-outage"));
        Assert.Contains("正在识别，还有 3 个作品", page.Markup);
    }

    [Fact]
    public async Task FinishedWork_UpdatesTheListWithoutARefresh()
    {
        Start("work");
        var page = Render<UnknownPage>();
        page.WaitForAssertion(() => Assert.Equal(4, page.FindAll(".pending-reason").Count));
        Assert.Contains("正在识别，还有 1 个作品", page.Markup);

        await FailAsync(1, new SiteFailure("Bangumi", SiteProblem.Timeout));
        await FinishAsync("work");
        await FollowAsync(page);
        Assert.DoesNotContain("正在识别", page.Markup);
        Assert.Contains("Bangumi 没有及时响应，请检查网络或代理。", page.Find(".pending-outage").TextContent);
    }

    [Fact]
    public async Task EmptyList_ClaimsNothingIsLeftOnlyWhenThatIsTrue()
    {
        await ChangeAsync(db => db.MediaSources.ExecuteDeleteAsync());
        Start("work");
        var page = Render<UnknownPage>();
        Assert.Equal("还在识别", page.WaitForElement(".pending-empty-title").TextContent);
        await FinishAsync("work");
        await FollowAsync(page);
        Assert.Equal("没有待识别的媒体源", page.Find(".pending-empty-title").TextContent);

        // 从没有导入过时，没有待处理的内容不等于已经处理完。
        await ChangeAsync(db => db.Database.ExecuteSqlAsync($"DELETE FROM Medias"));
        await page.ClickAsync("button", "刷新列表");
        page.WaitForAssertion(() => Assert.Equal("还没有导入过作品", page.Find(".pending-empty-title").TextContent));
        Assert.Equal("/sources?add=true", page.FindAll("a").Single(a => a.TextContent.Trim() == "导入文件夹").GetAttribute("href"));
    }

    [Fact]
    public async Task ListUpdate_KeepsTheSelectionExceptForReplacedResults()
    {
        var page = Render<UnknownPage>();
        page.WaitForElement("#tab-pending");
        await page.InvokeAsync(() => page.Find("#tab-pending").Click());
        page.WaitForAssertion(() => Assert.Equal(4, page.FindAll("tbody input[type=checkbox]").Count));
        await page.InvokeAsync(() => page.Find("thead input[type=checkbox]").Change(true));
        page.WaitForAssertion(() => Assert.Equal("4", page.FindAll(".batch-count-chip").First().TextContent));

        // 其中一条在后台换成了新的识别结果，用户还没看过，不能留在选中里。
        await ChangeAsync(async db =>
        {
            var id = await db.PendingIdentifications.MinAsync(p => p.Id);
            await db.PendingIdentifications.Where(p => p.Id == id)
                .ExecuteUpdateAsync(set => set.SetProperty(p => p.IdentifiedAt, DateTime.UtcNow));
        });
        Start("quick");
        await FinishAsync("quick");
        await FollowAsync(page);
        Assert.Equal("3", page.FindAll(".batch-count-chip").First().TextContent);
    }

    [Fact]
    public async Task OvertakenUpdate_DoesNotBringBackHandledRows()
    {
        var page = Render<UnknownPage>();
        page.WaitForAssertion(() => Assert.Equal(4, page.FindAll(".pending-reason").Count));
        Start("work");
        await FinishAsync("work");
        _inbox.Armed = true;
        var update = FollowAsync(page);
        await _inbox.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // 后台更新已经读出旧的来源，用户这时处理掉一项，列表先刷新了一次。
        await ChangeAsync(db => db.MediaSources.Where(s => !s.Identified).Take(1).ExecuteDeleteAsync());
        await page.ClickAsync("button", "刷新列表");
        page.WaitForAssertion(() => Assert.Equal(3, page.FindAll(".pending-reason").Count));
        _inbox.Release.SetResult();
        await update;
        Assert.Equal(3, page.FindAll(".pending-reason").Count);
    }

    [Fact]
    public async Task ConfirmedBatch_IsNotDroppedWhileTheListIsRefreshing()
    {
        await FailAsync(4, new SiteFailure("Steam", SiteProblem.Unreachable));
        var page = Render<UnknownPage>();
        page.WaitForAssertion(() => Assert.Equal(4, page.FindAll("tbody input[type=checkbox]").Count));
        await page.InvokeAsync(() => page.Find("thead input[type=checkbox]").Change(true));
        await page.InvokeAsync(() => page.FindAll(".batch-btn").First(b => b.TextContent.Contains("重新识别")).Click());
        Dialogs.WaitForAssertion(() => Assert.Contains("确认批量识别", Dialogs.Markup));

        // 询问期间另一行刚处理完，列表正在刷新
        _inbox.Armed = true;
        var refreshing = page.ClickAsync("button", "刷新列表");
        await _inbox.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var confirming = Dialogs.ClickAsync("button", "加入队列");
        page.WaitForAssertion(() => Assert.Equal(4, Jobs.Submitted.Count));
        _inbox.Release.SetResult();
        await Task.WhenAll(refreshing, confirming);
    }
}
