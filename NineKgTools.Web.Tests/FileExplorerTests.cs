using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Server.ProtectedBrowserStorage;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using NineKgTools.Components.FileExplorer;

namespace NineKgTools.Web.Tests;

public sealed class FileExplorerTests : WebTest
{
    /// <summary>读取每个目录之前先执行一段代码，可以卡住或抛出异常。测试可能以 root 运行，改文件权限模拟不出无权访问。</summary>
    public sealed class NetworkExplorer : FileExplorer
    {
        [Parameter] public Func<string, Task>? BeforeRead { get; set; }

        protected override (string[] Folders, string[] Files) ListDirectory(string path)
        {
            BeforeRead?.Invoke(path).GetAwaiter().GetResult();
            return base.ListDirectory(path);
        }
    }

    private sealed class Picker(IRenderedComponent<MudDialogProvider> dialogs, string confirm, Task<string?> result)
    {
        private const string List = ".file-explorer-panel--main .mud-list-item";

        public Task<string?> Result => result;
        public string? Address => dialogs.Find("input[aria-label=当前路径]").GetAttribute("value");
        public string Text => dialogs.Find(".mud-dialog").TextContent;
        public string[] Items => dialogs.FindAll(List).Select(i => i.TextContent.Trim()).ToArray();
        public bool CanConfirm => IsEnabled(confirm);

        public bool IsEnabled(string button) => !dialogs.FindAll(".mud-dialog button")
            .Single(b => b.TextContent.Trim() == button || b.GetAttribute("aria-label") == button).HasAttribute("disabled");

        public Task ClickAsync(string button) => dialogs.ClickAsync(".mud-dialog button", button);
        public Task ConfirmAsync() => ClickAsync(confirm);
        public Task SelectAsync(string name) => dialogs.ClickAsync(List, name);

        public Task GoAsync(string path) => dialogs.InvokeAsync(() =>
        {
            dialogs.Find("input[aria-label=当前路径]").Change(path);
            dialogs.Find("form").Submit();
        });

        public void Until(Action assertion) => dialogs.WaitForAssertion(assertion);

        public void UntilAt(string path) => Until(() =>
        {
            Assert.Equal(path, Address);
            Assert.DoesNotContain("正在读取目录", Text);
        });
    }

    private Picker Show(string mode = FileSelectMode.Folder) =>
        Show(mode == FileSelectMode.Folder ? "选择此文件夹" : "选择此文件", dialogs => FileExplorer.ShowAsync(dialogs, mode));

    private Picker Show(Func<string, Task> beforeRead) => Show("选择此文件夹", async dialogs =>
    {
        var dialog = await dialogs.ShowAsync<NetworkExplorer>(null, new DialogParameters<NetworkExplorer>
        {
            { x => x.SelectFolderMode, FileSelectMode.Folder }, { x => x.BeforeRead, beforeRead }
        });
        return (await dialog.Result)?.Data as string;
    });

    private Picker Show(string confirm, Func<IDialogService, Task<string?>> open)
    {
        Task<string?> result = null!;
        Dialogs.InvokeAsync(() => { result = open(Services.GetRequiredService<IDialogService>()); });
        Dialogs.WaitForElement(".mud-dialog input[aria-label=当前路径]");
        return new Picker(Dialogs, confirm, result);
    }

    private ProtectedLocalStorage Storage => Services.GetRequiredService<ProtectedLocalStorage>();
    private async Task<string[]> RememberedAsync() =>
        (await Storage.GetAsync<string[]>("file-explorer-recent")).Value ?? [];
    private Task RememberAsync(params string[] folders) => Storage.SetAsync("file-explorer-recent", folders).AsTask();

    [Fact]
    public async Task NothingCanBeConfirmedUntilTheDefaultFolderIsRead()
    {
        var last = Folder("上次选的");
        await RememberAsync(last);
        var answer = new TaskCompletionSource();
        Browser.Answer = answer.Task;

        var picker = Show();
        Assert.Equal("", picker.Address);
        Assert.Contains("正在读取目录", picker.Text);
        Assert.All(["选择此文件夹", "跳到父级目录", "刷新当前目录"], button => Assert.False(picker.IsEnabled(button)));
        await picker.ConfirmAsync();
        await picker.ClickAsync("跳到父级目录");
        Assert.False(picker.Result.IsCompleted);

        answer.SetResult();
        picker.UntilAt(last);
        await picker.ConfirmAsync();
        Assert.Equal(last, await picker.Result);
        Assert.Equal([last], await RememberedAsync());
    }

    [Fact]
    public async Task ChoosingAFolderWhileTheDefaultLoads_IsNotOverridden()
    {
        var chosen = Folder("自己选的");
        await RememberAsync(Folder("上次选的"));
        var answer = new TaskCompletionSource();
        Browser.Answer = answer.Task;

        var picker = Show();
        await picker.GoAsync(chosen);
        picker.UntilAt(chosen);
        answer.SetResult();
        await Task.Delay(200);
        Assert.Equal(chosen, picker.Address);
        await picker.ConfirmAsync();
        Assert.Equal(chosen, await picker.Result);
    }

    [Fact]
    public async Task LeavingASlowFolder_IgnoresItsLateResult()
    {
        var slow = Folder("很慢的网络盘");
        Folder("很慢的网络盘", "迟到的结果");
        var local = Folder("本地");
        Folder("本地", "作品");
        await RememberAsync(slow);
        var reading = new TaskCompletionSource();
        var finish = new TaskCompletionSource();

        var picker = Show(path =>
        {
            if (path != slow) return Task.CompletedTask;
            reading.SetResult();
            return finish.Task;
        });
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(picker.CanConfirm);

        await picker.GoAsync(local);
        picker.UntilAt(local);
        finish.SetResult();
        await Task.Delay(200);
        Assert.Equal(local, picker.Address);
        Assert.Equal(["作品"], picker.Items);
        await picker.ConfirmAsync();
        Assert.Equal(local, await picker.Result);
    }

    [Fact]
    public async Task UnreachableFolders_FallBackToTheNextOne()
    {
        var watched = Folder("已监控");
        Settings.Current.Source.WatchFolders = [watched];
        await RememberAsync(Path.Combine(watched, "已断开的网络盘"));

        var picker = Show();
        picker.UntilAt(watched);
        Assert.True(picker.CanConfirm);
    }

    [Fact]
    public async Task UnreadableFolder_CannotBeConfirmedUntilItRecovers()
    {
        var folder = Folder("没有权限");
        var denied = true;
        var picker = Show(path => path == folder && denied ? throw new UnauthorizedAccessException() : Task.CompletedTask);
        await picker.GoAsync(folder);
        picker.UntilAt(folder);
        Assert.Contains("无权访问此目录", picker.Text);
        Assert.False(picker.CanConfirm);
        Assert.Empty(await RememberedAsync());

        denied = false;
        await picker.ClickAsync("刷新当前目录");
        picker.UntilAt(folder);
        await picker.ConfirmAsync();
        Assert.Equal(folder, await picker.Result);
    }

    [Fact]
    public async Task FolderThatDisappearsAfterBeingListed_IsRejectedAndCanBeRetried()
    {
        var parent = Folder("网络盘");
        var child = Folder("网络盘", "作品");
        await RememberAsync(parent);
        var picker = Show();
        picker.UntilAt(parent);
        await picker.SelectAsync("作品");
        Directory.Delete(child);

        await picker.ConfirmAsync();
        picker.Until(() =>
        {
            Assert.Contains("找不到这个目录", picker.Text);
            Assert.True(picker.CanConfirm);
        });
        Assert.False(picker.Result.IsCompleted);
        Assert.Equal([parent], await RememberedAsync());

        Folder("网络盘", "作品");
        await picker.ConfirmAsync();
        Assert.Equal(child, await picker.Result);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfirmedFolder_IsWhereThePickerOpensNextTime(bool enterFirst)
    {
        var parent = Folder("媒体");
        var child = Folder("媒体", "音声");
        await RememberAsync(parent);
        var picker = Show();
        picker.UntilAt(parent);
        if (enterFirst)
        {
            await picker.ClickAsync("打开 音声");
            picker.UntilAt(child);
        }
        else await picker.SelectAsync("音声");
        await picker.ConfirmAsync();
        Assert.Equal(child, await picker.Result);
        Assert.Equal([child, parent], await RememberedAsync());

        var next = Show();
        next.UntilAt(child);
        await next.ClickAsync("取消");
        Assert.Null(await next.Result);
    }

    [Fact]
    public async Task ConfirmedFile_RemembersItsFolder_AndCancelRemembersNothing()
    {
        var before = Folder("上次选的");
        var folder = Folder("单个文件");
        var file = Path.Combine(folder, "作品.mp3");
        await File.WriteAllTextAsync(file, "test");
        await RememberAsync(before);

        var picker = Show(FileSelectMode.File);
        picker.UntilAt(before);
        await picker.GoAsync(folder);
        picker.UntilAt(folder);
        Assert.False(picker.CanConfirm);
        await picker.SelectAsync("作品.mp3");
        await picker.ClickAsync("取消");
        Assert.Null(await picker.Result);
        Assert.Equal([before], await RememberedAsync());

        picker = Show(FileSelectMode.File);
        picker.UntilAt(before);
        await picker.GoAsync(folder);
        picker.UntilAt(folder);
        await picker.SelectAsync("作品.mp3");
        await picker.ConfirmAsync();
        Assert.Equal(file, await picker.Result);
        Assert.Equal([folder, before], await RememberedAsync());
    }
}
