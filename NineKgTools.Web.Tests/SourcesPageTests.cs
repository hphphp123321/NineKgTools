using Bunit;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using NineKgTools.Pages.Sources;

namespace NineKgTools.Web.Tests;

public sealed class SourcesPageTests : WebTest
{
    /// <summary>设置 <see cref="Answer"/> 后不再打开选择框，直接答复这个路径，用来检查页面自己有没有把关。</summary>
    private sealed class PickedPath : DialogService, IDialogService
    {
        public string? Answer { get; set; }

        Task<IDialogReference> IDialogService.ShowAsync<T>(string? title, DialogParameters parameters, DialogOptions? options)
        {
            if (Answer == null) return ShowAsync<T>(title, parameters, options);
            var dialog = CreateReference();
            dialog.Dismiss(DialogResult.Ok(Answer));
            return Task.FromResult(dialog);
        }
    }

    private readonly PickedPath _dialogs = new();

    protected override void ConfigureServices(IServiceCollection services) => services.AddScoped<IDialogService>(_ => _dialogs);

    private static Task ClickAddAsync(IRenderedComponent<SourcesPage> page) => page.ClickAsync("button", "添加新监控文件夹");

    [Fact]
    public async Task PickingAFolder_AddsItOnceAndStartsOneScan()
    {
        var folder = Folder("新作品");
        var page = Render<SourcesPage>();
        await ClickAddAsync(page);
        await Dialogs.ActAsync("input", "当前路径", input => input.Change(folder));
        await Dialogs.InvokeAsync(() => Dialogs.Find("form").Submit());
        var confirm = () => Dialogs.FindAll("button").SingleOrDefault(b => b.TextContent.Trim() == "选择此文件夹");
        Dialogs.WaitForAssertion(() => Assert.False(confirm()!.HasAttribute("disabled")));
        await Dialogs.InvokeAsync(() =>
        {
            confirm()?.Click();
            confirm()?.Click(); // 双击
        });

        page.WaitForAssertion(() => Assert.Equal([folder], Settings.Current.Source.WatchFolders));
        page.WaitForAssertion(() => Assert.Contains(folder, File.ReadAllText(Settings.ConfigPath)));
        Assert.Single(Jobs.Submitted);
        Assert.Contains("新作品", page.Markup);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("刚断开的网络盘")]
    public async Task UnusablePath_IsRefusedBeforeAnythingIsSaved(string? name)
    {
        var watched = Folder("已监控");
        Settings.Current.Source.WatchFolders = [watched];
        var path = name == null ? "" : Path.Combine(watched, name);
        _dialogs.Answer = path;
        var page = Render<SourcesPage>();
        await ClickAddAsync(page);

        page.WaitForAssertion(() => Assert.Equal(Severity.Error, Assert.Single(Toasts.ShownSnackbars).Severity));
        Assert.Equal([watched], Settings.Current.Source.WatchFolders);
        Assert.False(File.Exists(Settings.ConfigPath));
        Assert.Empty(Jobs.Submitted);

        if (name == null) return;
        Directory.CreateDirectory(path); // 网络盘恢复
        await ClickAddAsync(page);
        page.WaitForAssertion(() => Assert.Equal([watched, path], Settings.Current.Source.WatchFolders));
        page.WaitForAssertion(() => Assert.Contains(path, File.ReadAllText(Settings.ConfigPath)));
        Assert.Single(Jobs.Submitted);
    }
}
