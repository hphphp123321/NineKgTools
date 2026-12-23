using System.Collections.Concurrent;
using NineKgTools.Desktop.Services;
using Xunit;

namespace NineKgTools.Desktop.Tests;

// 右键菜单和命令行通过这条通道把命令交给已经在运行的进程。命令不能因为时机不巧就丢掉。
public class IpcServiceTests
{
    private static string NewChannel() =>
        IpcService.ChannelFor($"ninekg-test-{Guid.NewGuid():N}", Path.GetTempPath());

    [Fact]
    public void ChannelNames_AreStableDistinctAndFitUnixSocketPaths()
    {
        var user = new string('测', 60);
        var folder = Path.Combine(Path.GetTempPath(), new string('库', 60));
        var name = IpcService.ChannelFor(user, folder);
        Assert.Equal(name, IpcService.ChannelFor(user, folder));
        Assert.NotEqual(name, IpcService.ChannelFor(user + "2", folder));
        if (!OperatingSystem.IsWindows())
            Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(name), 1, 20);
    }

    [Fact]
    public void ChannelNames_FollowTheDataDirectoryExceptOnWindows()
    {
        var root = Directory.CreateTempSubdirectory("ninekg-channel-").FullName;
        try
        {
            var data = Directory.CreateDirectory(Path.Combine(root, "real", "data")).FullName;
            var other = Directory.CreateDirectory(Path.Combine(root, "real", "other")).FullName;
            var name = IpcService.ChannelFor("user", data);
            if (OperatingSystem.IsWindows())
            {
                // 名称不能变，否则升级时新旧版本互相找不到。
                Assert.Equal("NineKgTools.Desktop.IPC.user", name);
                Assert.Equal(name, IpcService.ChannelFor("user", other));
                return;
            }

            Assert.NotEqual(name, IpcService.ChannelFor("user", other));

            // 同一个目录的不同写法得到同一个通道：末尾斜杠、上级目录或目录本身是链接、链接指向另一个链接。
            Directory.CreateSymbolicLink(Path.Combine(root, "parent"), "real");
            Directory.CreateSymbolicLink(Path.Combine(root, "chain"), "parent/data");
            foreach (var alias in new[] { data + "/", $"{root}/real/other/../data", $"{root}/parent/data", $"{root}/chain" })
                Assert.Equal(name, IpcService.ChannelFor("user", alias));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task CommandsReachTheInstanceOfTheirOwnDataDirectory()
    {
        if (OperatingSystem.IsWindows()) return;
        var user = $"ninekg-test-{Guid.NewGuid():N}";
        string[] channels = [IpcService.ChannelFor(user, "/data/a"), IpcService.ChannelFor(user, "/data/b")];
        var received = new ConcurrentQueue<string>();
        IpcService Listen(string channel) => new(channel, cmd =>
        {
            received.Enqueue($"{Array.IndexOf(channels, channel)}:{cmd.Path}");
            return Task.CompletedTask;
        });
        using var first = Listen(channels[0]);
        using var second = Listen(channels[1]);
        first.StartServer();
        second.StartServer();

        var wait = TimeSpan.FromSeconds(10);
        for (var i = 0; i < 2; i++)
        {
            Assert.True(await IpcService.TrySendAsync(new IpcCommand { Cmd = "identify", Path = $"to-{i}" }, wait, channels[i]));
            await UntilAsync(() => received.Contains($"{i}:to-{i}"));
        }
        Assert.Equal(2, received.Count);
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
        await UntilAsync(() => received.Contains("show-main"));
        Assert.Contains("boom", received);

        // 没有进程在听时，短超时的发送返回 false 而不是抛异常。
        Assert.False(await IpcService.TrySendAsync(new IpcCommand { Cmd = "show-main" },
            TimeSpan.FromMilliseconds(300), NewChannel()));
    }
}
