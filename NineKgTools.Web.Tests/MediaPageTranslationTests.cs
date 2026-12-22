using Bunit;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Media;
using NineKgTools.Pages.Medias;

namespace NineKgTools.Web.Tests;

public sealed class MediaPageTranslationTests : WebTest
{
    private readonly TaskCompletionSource _asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly WebApplication _ai = WebApplication.CreateSlimBuilder().Build();

    public override async Task InitializeAsync()
    {
        // 代替 OpenAI 接口，收到请求后先不回答。
        _ai.Urls.Add("http://127.0.0.1:0");
        _ai.MapPost("/{**path}", async () =>
        {
            _asked.TrySetResult();
            await _answer.Task;
            return Results.Json(new { choices = new[] { new { message = new { role = "assistant", content = "译文" } } } });
        });
        await _ai.StartAsync();
        await base.InitializeAsync();
    }

    protected override void ConfigureServices(IServiceCollection services)
    {
        Settings.Current.Ai.OpenAi.ApiKey = "test";
        Settings.Current.Ai.OpenAi.BaseDomain = _ai.Urls.Single();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Translation_IsWrittenOnlyToTheWorkItWasAskedFor(bool moved)
    {
        await using var _ = _ai;
        var other = (await Services.GetRequiredService<ScopedOperation<MediaService>>().LoadEditAsync(2))!.Draft.Title;
        var page = Render<MediaPage>(p => p.Add(x => x.Id, 1));
        await page.ClickAsync("button", "编辑");
        await page.ClickAsync("button", "翻译简介");
        await _asked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (moved)
        {
            page.Render(p => p.Add(x => x.Id, 2));
            page.WaitForAssertion(() => Assert.Equal(other, page.Find(".media-title").TextContent.Trim()));
            await page.ClickAsync("button", "编辑");
        }

        // 有译文的作品才有“翻译”页签
        bool Shown() => page.FindAll(".mud-tab").Any(tab => tab.TextContent.Trim() == "翻译");
        Assert.False(Shown());
        _answer.SetResult();
        if (moved)
        {
            await Task.Delay(500);
            Assert.False(Shown());
        }
        else page.WaitForAssertion(() => Assert.True(Shown()));
    }
}
