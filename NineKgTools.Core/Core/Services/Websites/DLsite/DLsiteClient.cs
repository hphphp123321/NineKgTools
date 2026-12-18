using System.Globalization;
using System.Net;
using HtmlAgilityPack;
using NineKgTools.Core.Services.Http;
using NineKgTools.Core.Services.Tasks.Interfaces;
using OpenQA.Selenium;
using OpenQA.Selenium.Support.UI;
using SeleniumExtras.WaitHelpers;
using Serilog;

namespace NineKgTools.Core.Services.Websites.DLsite;

internal sealed class DLsiteClient(HttpService http)
{
    public async Task<HtmlDocument?> LoadAsync(string url, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string? html;
        try
        {
            html = await http.Get(url, cancellationToken: ct);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(html)) throw new InvalidDataException("DLsite 返回空页面");
        var document = new HtmlDocument();
        document.LoadHtml(html);
        ct.ThrowIfCancellationRequested();
        if (!document.DocumentNode.ChildNodes.Any(node => node.NodeType == HtmlNodeType.Element))
            throw new InvalidDataException("DLsite 响应缺少 HTML 元素");
        return document;
    }

    public async Task<float> RatingAsync(Uri link, IProgressReporter? reporter, CancellationToken ct)
    {
        try
        {
            if (reporter != null) await reporter.DebugAsync("[DLsite] 正在通过 Selenium 获取评分");
            // Selenium 的启动、导航和显式等待均为同步操作，不能占用桌面 UI 线程。
            return await Task.Run(() =>
            {
                using var driver = http.GetNewChromeDriver();
                ct.ThrowIfCancellationRequested();
                driver.Manage().Timeouts().PageLoad = TimeSpan.FromSeconds(30);
                driver.Navigate().GoToUrl(link);
                var wait = new WebDriverWait(driver, TimeSpan.FromSeconds(30));
                var element = wait.Until(ExpectedConditions.ElementIsVisible(By.ClassName("average_count")), ct);
                return float.TryParse(element.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var rating)
                    && rating is >= 0 and <= 5 ? rating : 0;
            }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            Log.Warning(ex, "DLsite 评分获取失败");
            if (reporter != null) await reporter.WarningAsync("[DLsite] 评分不可用，保留其他作品资料");
            return 0;
        }
    }
}
