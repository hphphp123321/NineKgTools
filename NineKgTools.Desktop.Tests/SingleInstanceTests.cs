using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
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
        Assert.True(File.Exists(SingleInstance.LockFile(DataDir)));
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
        Directory.CreateDirectory(SingleInstance.LockFile(DataDir));
        Assert.Throws<UnauthorizedAccessException>(() => SingleInstance.TryAcquire(DataDir));
    }

    [Fact]
    public async Task Lock_HeldInAnotherSessionIsReleasedWhenThatProcessIsKilled()
    {
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(DataDir);
        using var holder = StartInNewSession("perl", "-MFcntl=:flock", "-e",
            "$| = 1; open(my $f, '+>>', $ARGV[0]) or die $!; flock($f, LOCK_EX | LOCK_NB) or die $!; print qq(held\n); sleep 120",
            SingleInstance.LockFile(DataDir));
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
        using var server = Listen(received);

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
    public async Task LaterLaunch_WithDotnetFileLocksDisabledStillFindsTheInstance()
    {
        if (OperatingSystem.IsWindows()) return;
        using var instance = SingleInstance.TryAcquire(DataDir);
        var received = new ConcurrentQueue<string>();
        using var server = Listen(received);

        // 这个开关让 FileShare.None 不再加锁。后来的进程仍要认出已有实例，不能自己启动。
        Assert.Equal(0, await RunDesktopThroughAsync(["env", "DOTNET_SYSTEM_IO_DISABLEFILELOCKING=1"], "--quit"));
        await IpcServiceTests.UntilAsync(() => received.Count == 1);
        // 已有实例的通道没有被接管，之后的命令照常送达。
        Assert.Equal(0, await RunDesktopAsync("--show-main"));
        await IpcServiceTests.UntilAsync(() => received.Count == 2);
        Assert.Equal(["quit:", "show-main:"], received);
        AssertDataDirectoryUntouched();
    }

    [Fact]
    public async Task Launches_ThatCannotConfirmTheLockExitWithCode1AndChangeNothing()
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64) return;
        // 首次启动
        Assert.Equal(1, await RunDesktopThroughAsync(WithoutFlock));
        AssertDataDirectoryUntouched();

        // 已有实例在运行。它的通道没有被接管，之后的命令照常送达。
        using var instance = SingleInstance.TryAcquire(DataDir);
        Assert.NotNull(instance);
        var received = new ConcurrentQueue<string>();
        using var server = Listen(received);
        Assert.Equal(1, await RunDesktopThroughAsync(WithoutFlock, "--quit"));
        Assert.Equal(0, await RunDesktopAsync("--show-main"));
        await IpcServiceTests.UntilAsync(() => !received.IsEmpty);
        Assert.Equal(["show-main:"], received);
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

    // 让 flock 一律返回“不支持”，和不支持文件锁的文件系统一样。
    // 用 seccomp 过滤系统调用，只影响由它启动的进程。编号是 Linux x64 的。
    private static readonly string[] WithoutFlock = ["perl", "-e", """
        my $filter = pack('(SCCL)4',
            0x20, 0, 0, 0,             # 取系统调用编号
            0x15, 0, 1, 73,            # 不是 flock 就跳过下一条
            0x06, 0, 0, 0x50000 | 95,  # 返回 ENOTSUP
            0x06, 0, 0, 0x7fff0000);   # 其余放行
        syscall(157, 38, 1, 0, 0, 0) == 0 or die $!;                   # PR_SET_NO_NEW_PRIVS
        syscall(157, 22, 2, pack('Sx6P', 4, $filter)) == 0 or die $!;  # PR_SET_SECCOMP
        exec @ARGV or die $!;
        """];

    // 代替已有实例接收命令，不需要拉起窗口。
    private IpcService Listen(ConcurrentQueue<string> received)
    {
        var server = new IpcService(IpcService.ChannelFor(Environment.UserName, DataDir), cmd =>
        {
            received.Enqueue($"{cmd.Cmd}:{cmd.Path}");
            return Task.CompletedTask;
        });
        server.StartServer();
        return server;
    }

    // 没有建库，也没有写配置和日志。
    private void AssertDataDirectoryUntouched() =>
        Assert.Equal([SingleInstance.LockFileName],
            Directory.EnumerateFileSystemEntries(DataDir).Select(Path.GetFileName));

    private Task<int> RunDesktopAsync(params string[] args) => RunDesktopThroughAsync([], args);

    // 由 launcher 命令启动桌面端，用来改变它的运行环境。
    private Task<int> RunDesktopThroughAsync(string[] launcher, params string[] args)
    {
        var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        return RunAsync([.. launcher, dotnet, typeof(IpcService).Assembly.Location, .. args]);
    }

    private async Task<int> RunAsync(params string[] command)
    {
        using var process = StartInNewSession(command);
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
