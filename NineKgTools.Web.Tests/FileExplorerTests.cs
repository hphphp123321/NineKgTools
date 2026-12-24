using Bunit;
using Microsoft.AspNetCore.Components.Server.ProtectedBrowserStorage;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using NineKgTools.Components.FileExplorer;

namespace NineKgTools.Web.Tests;

public sealed class FileExplorerTests : WebTest
{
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
        public Task ClickRecentAsync(string name) => dialogs.ClickAsync(".file-explorer-panel--sidebar .mud-list-item", name);

        /// <summary>只在地址栏里写上路径，不按回车。</summary>
        public Task TypeAsync(string path) => dialogs.ActAsync("input", "当前路径", input => input.Change(path));

        public Task SubmitAsync() => dialogs.InvokeAsync(() => dialogs.Find("form").Submit());

        public async Task GoAsync(string path)
        {
            await TypeAsync(path);
            await SubmitAsync();
        }

        public void Until(Action assertion) => dialogs.WaitForAssertion(assertion);

        public void UntilAt(string path) => Until(() =>
        {
            Assert.Equal(path, Address);
            Assert.DoesNotContain("正在读取目录", Text);
        });
    }

    private Picker Show(string mode = FileSelectMode.Folder)
    {
        Task<string?> result = null!;
        Dialogs.InvokeAsync(() => { result = FileExplorer.ShowAsync(Services.GetRequiredService<IDialogService>(), mode); });
        Dialogs.WaitForElement(".mud-dialog input[aria-label=当前路径]");
        return new Picker(Dialogs, mode == FileSelectMode.Folder ? "选择此文件夹" : "选择此文件", result);
    }

    /// <summary>让这个目录读到一半停住。返回的两个任务分别表示已经开始读、可以读完了。</summary>
    private (Task Reading, TaskCompletionSource Finish) Slow(string folder)
    {
        var reading = new TaskCompletionSource();
        var finish = new TaskCompletionSource();
        BeforeRead = path =>
        {
            if (path != folder) return Task.CompletedTask;
            reading.TrySetResult();
            return finish.Task;
        };
        return (reading.Task.WaitAsync(TimeSpan.FromSeconds(10)), finish);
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
    public async Task AddressTypedWhileTheDefaultLoads_IsKept()
    {
        var (last, chosen) = (Folder("上次选的"), Folder("自己选的"));
        Folder("上次选的", "作品");
        await RememberAsync(last);
        var answer = new TaskCompletionSource();
        Browser.Answer = answer.Task;

        // 地址写好了还没有按回车，默认位置这时才读出来
        var picker = Show();
        await picker.TypeAsync(chosen);
        answer.SetResult();
        picker.Until(() => Assert.Equal(["作品"], picker.Items));
        Assert.Equal(chosen, picker.Address);
        await picker.SubmitAsync();
        picker.UntilAt(chosen);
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
        var (reading, finish) = Slow(slow);

        var picker = Show();
        await reading;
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
        BeforeRead = path => path == folder && denied ? throw new UnauthorizedAccessException() : Task.CompletedTask;
        var picker = Show();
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

    /// <summary>确认之后要等磁盘：输入了路径时先读这个目录，单击选中时检查它能不能读。</summary>
    private async Task<(Picker Picker, string Local, TaskCompletionSource Finish)> ConfirmSlowFolderAsync(bool typed)
    {
        var start = Folder("网络盘");
        var slow = Folder("网络盘", "很慢的目录");
        Folder("网络盘", "旁边的目录");
        var local = Folder("本地");
        await RememberAsync(start, local);
        var picker = Show();
        picker.UntilAt(start);
        var (reading, finish) = Slow(slow);

        if (typed) await picker.TypeAsync(slow);
        else await picker.SelectAsync("很慢的目录");
        await picker.ConfirmAsync();
        await reading;
        Assert.False(picker.IsEnabled("正在确认"));
        return (picker, local, finish);
    }

    private async Task AssertDroppedAsync(Picker picker, TaskCompletionSource finish)
    {
        var before = await RememberedAsync();
        finish.SetResult();
        await Task.Delay(200);
        Assert.False(picker.Result.IsCompleted);
        Assert.Equal(before, await RememberedAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GoingElsewhere_DropsAConfirmationStillWaiting(bool typed)
    {
        var (picker, local, finish) = await ConfirmSlowFolderAsync(typed);
        await picker.ClickRecentAsync("本地");
        picker.UntilAt(local);
        Assert.True(picker.CanConfirm); // 不用等旧的确认结束

        await AssertDroppedAsync(picker, finish);
        Assert.Equal(local, picker.Address);
        await picker.ConfirmAsync();
        Assert.Equal(local, await picker.Result);
        Assert.Equal(local, (await RememberedAsync())[0]);
    }

    [Fact]
    public async Task ChoosingAnotherFolder_DropsAConfirmationStillWaiting()
    {
        var (picker, _, finish) = await ConfirmSlowFolderAsync(typed: false);
        await picker.SelectAsync("旁边的目录");
        await AssertDroppedAsync(picker, finish);
        await picker.ConfirmAsync();
        Assert.EndsWith("旁边的目录", await picker.Result);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancelling_DropsAConfirmationStillWaiting(bool typed)
    {
        var (picker, _, finish) = await ConfirmSlowFolderAsync(typed);
        var before = await RememberedAsync();
        await picker.ClickAsync("取消");
        Assert.Null(await picker.Result);
        finish.SetResult();
        await Task.Delay(200);
        Assert.Equal(before, await RememberedAsync());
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
