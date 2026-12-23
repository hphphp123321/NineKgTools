using System.Collections.Concurrent;
using System.Diagnostics;
using NineKgTools.Desktop.Services;
using Xunit;

namespace NineKgTools.Desktop.Tests;

// 同一用户、同一数据目录只能有一个进程，不管从哪个会话启动。后来的进程只转发命令，不碰数据目录。
public sealed class SingleInstanceTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("ninekg-instance-").FullName;

    // 子进程按 HOME 定位数据目录，规则见 Program.GetPlatformDataDirectory。
    private string DataDir => Path.Combine(_home, OperatingSystem.IsMacOS()
        ? "Library/Application Support/NineKgTools.Desktop"
        : ".local/share/NineKgTools.Desktop");

    public void Dispose() => Directory.Delete(_home, recursive: true);

    [Fact]
    public void Lock_CoversOneDataDirectoryUntilReleased()
    {
        if (OperatingSystem.IsWindows()) return;
        using (var first = SingleInstance.TryAcquire(DataDir))
        {
            Assert.NotNull(first);
            Assert.True(first.IsEnforced);
            Assert.Null(SingleInstance.TryAcquire(DataDir));

            // 锁认的是目录本身，换一条路径也绕不开。
            var link = Path.Combine(_home, "link");
            Directory.CreateSymbolicLink(link, DataDir);
            Assert.Null(SingleInstance.TryAcquire(link));

            // 另一份便携版用自己的数据目录，不受影响。
            using var other = SingleInstance.TryAcquire(Path.Combine(_home, "other"));
            Assert.NotNull(other);
        }

        // 锁文件留在原处，不影响下次启动。
        Assert.True(File.Exists(Path.Combine(DataDir, SingleInstance.LockFileName)));
        using var next = SingleInstance.TryAcquire(DataDir);
        Assert.NotNull(next);
    }

    [Fact]
    public void Lock_OnWindowsStillCoversTheWholeUser()
    {
        if (!OperatingSystem.IsWindows()) return;
        // 开发机上可能正开着桌面端，这时第一次就拿不到，不影响后面的判断。
        using var first = SingleInstance.TryAcquire(Path.Combine(_home, "a"));
        Assert.Null(SingleInstance.TryAcquire(Path.Combine(_home, "b")));
        Assert.True(Mutex.TryOpenExisting($@"Local\NineKgTools.Desktop.{Environment.UserName}", out var mutex));
        mutex.Dispose();
        Assert.Empty(Directory.EnumerateFileSystemEntries(_home));
    }

    [Fact]
    public void Lock_ReportsAnUnusableDataDirectoryInsteadOfARunningInstance()
    {
        if (OperatingSystem.IsWindows()) return;
        var file = Path.Combine(_home, "file");
        File.WriteAllText(file, "");
        Assert.ThrowsAny<IOException>(() => SingleInstance.TryAcquire(Path.Combine(file, "data")));

        // 锁文件的位置被目录占用，也不能当成已有实例。
        Directory.CreateDirectory(Path.Combine(DataDir, SingleInstance.LockFileName));
        Assert.Throws<UnauthorizedAccessException>(() => SingleInstance.TryAcquire(DataDir));
    }

    [Fact]
    public async Task Lock_HeldInAnotherSessionIsReleasedWhenThatProcessIsKilled()
    {
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(DataDir);
        using var holder = StartInNewSession("perl", "-MFcntl=:flock", "-e",
            "$| = 1; open(my $f, '+>>', $ARGV[0]) or die $!; flock($f, LOCK_EX | LOCK_NB) or die $!; print qq(held\n); sleep 120",
            Path.Combine(DataDir, SingleInstance.LockFileName));
        try
        {
            Assert.Equal("held", await holder.StandardOutput.ReadLineAsync());
            Assert.Null(SingleInstance.TryAcquire(DataDir));
        }
        finally
        {
            holder.Kill();
            await holder.WaitForExitAsync();
        }
        using var next = SingleInstance.TryAcquire(DataDir);
        Assert.NotNull(next);
    }

    [Fact]
    public async Task LaterLaunches_FromOtherSessionsOnlyForwardTheirCommand()
    {
        if (OperatingSystem.IsWindows()) return;
        using var instance = SingleInstance.TryAcquire(DataDir);
        var received = new ConcurrentQueue<string>();
        using var server = new IpcService(IpcService.ChannelFor(Environment.UserName, DataDir), cmd =>
        {
            received.Enqueue($"{cmd.Cmd}:{cmd.Path}");
            return Task.CompletedTask;
        });
        server.StartServer();

        // --autostart 遇到已有实例时不发命令。放在最前面，误发的命令会让后面对不上。
        Assert.Equal(0, await RunDesktopAsync("--autostart"));
        (string[] Args, string Command)[] launches =
        [
            (["--show-main"], "show-main:"),
            (["--identify", "/媒体/新 作品"], "identify:/媒体/新 作品"),
            ([], "show-main:"),
            (["--quit"], "quit:")
        ];
        foreach (var (args, expected) in launches)
        {
            Assert.Equal(0, await RunDesktopAsync(args));
            string? command = null;
            await IpcServiceTests.UntilAsync(() => received.TryDequeue(out command));
            Assert.Equal(expected, command);
        }
        Assert.Empty(received);
        AssertDataDirectoryUntouched();
    }

    [Fact]
    public async Task LaterLaunch_ExitsWithCode2WhenItsCommandIsNotDelivered()
    {
        if (OperatingSystem.IsWindows()) return;
        using var instance = SingleInstance.TryAcquire(DataDir);
        // 在套接字的位置放一个指向自己的链接，连接会立刻失败，不用等满 30 秒。
        var socket = IpcService.PipePath(IpcService.ChannelFor(Environment.UserName, DataDir));
        File.CreateSymbolicLink(socket, socket);
        try { Assert.Equal(2, await RunDesktopAsync("--show-main")); }
        finally { File.Delete(socket); }
        AssertDataDirectoryUntouched();
    }

    // 没有建库，也没有写配置和日志。
    private void AssertDataDirectoryUntouched() =>
        Assert.Equal([SingleInstance.LockFileName],
            Directory.EnumerateFileSystemEntries(DataDir).Select(Path.GetFileName));

    private async Task<int> RunDesktopAsync(params string[] args)
    {
        var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        using var process = StartInNewSession([dotnet, typeof(IpcService).Assembly.Location, .. args]);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
        return process.ExitCode;
    }

    // 先 setsid 再 exec，命令在自己的会话里运行，和从另一个终端或桌面图标启动一样。
    // Linux 和 macOS 都自带 perl，setsid 命令只有 Linux 有。
    private Process StartInNewSession(params string[] command)
    {
        var start = new ProcessStartInfo("perl", ["-MPOSIX=setsid", "-e", "setsid() > 0 or die $!; exec @ARGV or die $!", .. command])
        {
            RedirectStandardOutput = true
        };
        start.Environment["HOME"] = _home;
        start.Environment.Remove("XDG_DATA_HOME");
        // 不同会话的临时目录可以不同。
        start.Environment["TMPDIR"] = _home;
        // 万一没有挡住，让它启动失败，不要弹出窗口。
        start.Environment.Remove("DISPLAY");
        return Process.Start(start)!;
    }
}
