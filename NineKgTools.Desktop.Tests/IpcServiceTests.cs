using System.Collections.Concurrent;
using NineKgTools.Desktop.Services;
using Xunit;

namespace NineKgTools.Desktop.Tests;

// 右键菜单和命令行通过这条通道把命令交给已经在运行的进程。命令不能因为时机不巧就丢掉。
public class IpcServiceTests
{
    private static string NewChannel() => $"ninekg-test-{Guid.NewGuid():N}";

    [Fact]
    public void ChannelNames_AreStableDistinctAndFitUnixSocketPaths()
    {
        var user = new string('测', 60);
        var name = SingleInstance.ChannelFor(user, 1, 2);
        Assert.Equal(name, SingleInstance.ChannelFor(user, 1, 2));
        Assert.NotEqual(name, SingleInstance.ChannelFor(user + "2", 1, 2));
        Assert.NotEqual(name, SingleInstance.ChannelFor(user, 2, 2));
        Assert.NotEqual(name, SingleInstance.ChannelFor(user, 1, 3));
        // macOS 的套接字路径最多 103 字节。
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(IpcService.PipePath(name)), 1, 103);
    }

    internal static async Task UntilAsync(Func<bool> condition, int seconds = 15)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        while (!condition()) await Task.Delay(25, timeout.Token);
    }

    [Fact]
    public async Task CommandsStillArriveWhileAnEarlierIdentifyDialogIsOpen()
    {
        var channel = NewChannel();
        var dialogOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var received = new ConcurrentQueue<string>();
        using var server = new IpcService(channel, async cmd =>
        {
            received.Enqueue($"{cmd.Cmd}:{cmd.Path}");
            // 第一条识别命令模拟一个迟迟不关的对话框。
            if (cmd.Path == "first") await dialogOpen.Task;
        });
        server.StartServer();

        var wait = TimeSpan.FromSeconds(10);
        Assert.True(await IpcService.TrySendAsync(new IpcCommand { Cmd = "identify", Path = "first" }, wait, channel));
        await UntilAsync(() => received.Contains("identify:first"));

        // 以前这时通道没人在听，后来的命令会在 2 秒后超时并丢失。
        Assert.True(await IpcService.TrySendAsync(new IpcCommand { Cmd = "identify", Path = "second" }, wait, channel));
        Assert.True(await IpcService.TrySendAsync(new IpcCommand { Cmd = "show-main" }, wait, channel));
        await UntilAsync(() => received.Contains("show-main:"));
        // 不弹对话框的命令立即执行，第二个识别对话框等第一个结束再出现。
        Assert.DoesNotContain("identify:second", received);

        dialogOpen.SetResult();
        await UntilAsync(() => received.Contains("identify:second"));
        Assert.Equal(3, received.Count);
    }

    [Fact]
    public async Task SenderWaitsForAnInstanceThatIsStillStartingUp()
    {
        var channel = NewChannel();
        var received = new ConcurrentQueue<string>();
        var sending = IpcService.TrySendAsync(new IpcCommand { Cmd = "identify", Path = "early" },
            TimeSpan.FromSeconds(20), channel);
        await Task.Delay(1500);
        Assert.False(sending.IsCompleted);

        using var server = new IpcService(channel, cmd =>
        {
            received.Enqueue($"{cmd.Cmd}:{cmd.Path}");
            return Task.CompletedTask;
        });
        server.StartServer();
        Assert.True(await sending);
        await UntilAsync(() => received.Contains("identify:early"));
    }

    [Fact]
    public async Task HandlerFailureOrGarbageInput_DoesNotStopTheChannel()
    {
        var channel = NewChannel();
        var received = new ConcurrentQueue<string>();
        using var server = new IpcService(channel, cmd =>
        {
            received.Enqueue(cmd.Cmd);
            return cmd.Cmd == "boom" ? throw new InvalidOperationException("handler failed") : Task.CompletedTask;
        });
        server.StartServer();
        var wait = TimeSpan.FromSeconds(10);
        Assert.True(await IpcService.TrySendAsync(new IpcCommand { Cmd = "boom" }, wait, channel));
        Assert.True(await IpcService.TrySendAsync(new IpcCommand { Cmd = "show-main" }, wait, channel));
        await UntilAsync(() => received.Contains("show-main") && received.Contains("boom")); // 各自在线程池上处理，先后不一定

        // 没有进程在听时，短超时的发送返回 false 而不是抛异常。
        Assert.False(await IpcService.TrySendAsync(new IpcCommand { Cmd = "show-main" },
            TimeSpan.FromMilliseconds(300), NewChannel()));
    }
}
