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
        page.WaitForAssertion(() => Assert.NotEmpty(Jobs.Submitted)); // 写好配置之后才开始识别
        Assert.Single(Jobs.Submitted);
        // 配置写好以后页面才重新渲染
        page.WaitForAssertion(() => Assert.Equal([folder], page.FindAll(".sources-folder-path").Select(p => p.TextContent.Trim())));
    }

    [Fact]
    public async Task LeavingWhileAConfirmationWaits_AddsNothing()
    {
        var watched = Folder("已监控");
        var local = Folder("已监控", "本地");
        var slow = Folder("很慢的网络盘");
        Settings.Current.Source.WatchFolders = [watched];
        var reading = new TaskCompletionSource();
        var finish = new TaskCompletionSource();
        BeforeRead = path =>
        {
            if (path != slow) return Task.CompletedTask;
            reading.TrySetResult();
            return finish.Task;
        };
        var page = Render<SourcesPage>();
        await ClickAddAsync(page);
        Dialogs.WaitForAssertion(() => Assert.Equal(watched, Dialogs.Find("input[aria-label=当前路径]").GetAttribute("value")));

        // 输入慢目录后不按回车，直接确认，没等读完又进了另一个目录
        await Dialogs.ActAsync("input", "当前路径", input => input.Change(slow));
        await Dialogs.ClickAsync("button", "选择此文件夹");
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Dialogs.ActAsync("input", "当前路径", input => input.Change(local));
        await Dialogs.InvokeAsync(() => Dialogs.Find("form").Submit());
        var confirm = () => Dialogs.FindAll("button").Single(b => b.TextContent.Trim() == "选择此文件夹");
        Dialogs.WaitForAssertion(() => Assert.False(confirm().HasAttribute("disabled")));

        finish.SetResult();
        await Task.Delay(300);
        Assert.Equal(local, Dialogs.Find("input[aria-label=当前路径]").GetAttribute("value"));
        Assert.Equal([watched], Settings.Current.Source.WatchFolders);
        Assert.False(File.Exists(Settings.ConfigPath));
        Assert.Empty(Jobs.Submitted);

        await Dialogs.ClickAsync("button", "选择此文件夹");
        page.WaitForAssertion(() => Assert.Contains(local, File.Exists(Settings.ConfigPath) ? File.ReadAllText(Settings.ConfigPath) : ""));
        Assert.Equal([watched, local], Settings.Current.Source.WatchFolders);
        page.WaitForAssertion(() => Assert.Single(Jobs.Submitted));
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
        page.WaitForAssertion(() => Assert.Single(Jobs.Submitted));
    }

    [Fact]
    public async Task ChangeThatCannotBeSaved_IsUndoneAndExplained()
    {
        var (watched, added) = (Folder("已监控"), Folder("新加的"));
        Settings.Current.Source.WatchFolders = [watched];
        await Settings.SaveAsync();
        File.SetAttributes(Settings.ConfigPath, FileAttributes.ReadOnly);
        _dialogs.Answer = added;
        var page = Render<SourcesPage>();
        await ClickAddAsync(page);
        page.WaitForAssertion(() => Assert.Equal("没有添加监控：没能写进配置文件，请检查配置目录能否写入，再试一次。", Assert.Single(Toasts.ShownSnackbars).Message));
        async Task RemoveAsync()
        {
            _dialogs.Answer = null;
            await page.ClickAsync("button", $"移除监控 {watched}");
            await Dialogs.ClickAsync("button", "取消监控");
        }
        await RemoveAsync();
        page.WaitForAssertion(() => Assert.Contains(Toasts.ShownSnackbars, toast => toast.Message == "没有删除，仍然在监控：没能写进配置文件，请检查配置目录能否写入，再试一次。"));
        Assert.Equal([watched], Settings.Current.Source.WatchFolders);
        Assert.Empty(Jobs.Submitted);
        await page.ClickAsync("button", "保存配置");
        page.WaitForAssertion(() => Assert.Contains(Toasts.ShownSnackbars, toast => toast.Message == "没有保存：没能写进配置文件，请检查配置目录能否写入，再试一次。"));

        // 修好之后原样再来一次
        File.SetAttributes(Settings.ConfigPath, FileAttributes.Normal);
        _dialogs.Answer = added;
        await ClickAddAsync(page);
        page.WaitForAssertion(() => Assert.Contains(added, File.ReadAllText(Settings.ConfigPath)));
        await RemoveAsync();
        page.WaitForAssertion(() => Assert.DoesNotContain(watched, File.ReadAllText(Settings.ConfigPath)));
        Assert.Equal([added], Settings.Current.Source.WatchFolders);
    }
}
