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

    private string DataDir => DataDirIn(_home);

    // 子进程按 HOME 定位数据目录，规则见 Program.GetPlatformDataDirectory。
    private static string DataDirIn(string home) => Path.Combine(home, OperatingSystem.IsMacOS()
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
        }

        // 锁文件留在原处，不影响下次启动。
        Assert.True(File.Exists(SingleInstance.LockFile(DataDir)));
        using var next = SingleInstance.TryAcquire(DataDir);
        Assert.NotNull(next);
    }

    // 锁和通道的范围必须一致：拿不到锁的路径要能算出已有实例的通道，拿得到锁的路径不能和它共用通道。
    [Fact]
    public void Lock_AndChannelAgreeOnWhichPathsAreTheSameDirectory()
    {
        if (OperatingSystem.IsWindows()) return;
        var data = Path.Combine(_home, "real", "data");
        using var instance = SingleInstance.TryAcquire(data);
        Assert.NotNull(instance);
        var channel = IpcService.ChannelFor("user", data);

        // 末尾斜杠、多余的层级、上级目录是链接、链接指向另一个链接。
        Directory.CreateSymbolicLink(Path.Combine(_home, "parent"), "real");
        Directory.CreateSymbolicLink(Path.Combine(_home, "chain"), "parent/data");
        List<string> same = [$"{data}/", $"{_home}/real/x/../data", $"{_home}/parent/data", $"{_home}/chain"];
        // 另一份便携版有自己的数据目录。
        List<string> different = [Path.Combine(_home, "real", "other")];
        // 换一种大小写，在不区分大小写的卷（macOS 默认）上还是同一个目录，在区分的卷上是另一个。
        var upper = Path.Combine(_home, "real", "DATA");
        (Directory.Exists(upper) ? same : different).Add(upper);

        foreach (var path in same)
        {
            Assert.Null(SingleInstance.TryAcquire(path));
            Assert.Equal(channel, IpcService.ChannelFor("user", path));
        }
        foreach (var path in different)
        {
            using var other = SingleInstance.TryAcquire(path);
            Assert.NotNull(other);
            Assert.NotEqual(channel, IpcService.ChannelFor("user", path));
        }
    }

    [Fact]
    public void Lock_OnWindowsStillCoversTheWholeUser()
    {
        if (!OperatingSystem.IsWindows()) return;
        // 名称不能变，否则升级时新旧版本互相找不到。
        // 开发机上可能正开着桌面端，这时第一次就拿不到锁，不影响后面的判断。
        string a = Path.Combine(_home, "a"), b = Path.Combine(_home, "b");
        using var first = SingleInstance.TryAcquire(a);
        Assert.Null(SingleInstance.TryAcquire(b));
        Assert.Equal("NineKgTools.Desktop.IPC.user", IpcService.ChannelFor("user", a));
        Assert.Equal("NineKgTools.Desktop.IPC.user", IpcService.ChannelFor("user", b));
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
        using var server = Listen(received, DataDir);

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

    // 两条路径解开符号链接后仍然不同，指向的却是同一个锁文件。
    [Theory]
    [InlineData(false)] // 硬链接
    [InlineData(true)] // 另一个挂载点，系统不允许普通用户挂载时跳过
    public async Task LaterLaunches_ThroughAnotherPathReachTheSameInstance(bool mount)
    {
        if (OperatingSystem.IsWindows()) return;
        using var instance = SingleInstance.TryAcquire(DataDir);
        Assert.NotNull(instance);
        var otherHome = Path.Combine(_home, "other-home");
        string[] launcher = ["env", $"HOME={otherHome}"];
        var user = Environment.UserName;
        if (mount)
        {
            // 在子进程自己的命名空间里挂载，退出后自动消失。那里的当前用户显示为 root。
            Directory.CreateDirectory(otherHome);
            launcher = ["unshare", "--user", "--map-root-user", "--mount", "sh", "-c",
                "mount --bind \"$0\" \"$1\" && shift && exec \"$@\"", _home, otherHome, .. launcher];
            if (await RunAsync([.. launcher, "true"]) != 0) return;
            user = "root";
        }
        else
        {
            Directory.CreateDirectory(DataDirIn(otherHome));
            Assert.Equal(0, await RunAsync("ln", SingleInstance.LockFile(DataDir), SingleInstance.LockFile(DataDirIn(otherHome))));
        }

        var received = new ConcurrentQueue<string>();
        using var server = Listen(received, DataDir, user);
        Assert.Equal(0, await RunDesktopThroughAsync(launcher, "--show-main"));
        Assert.Equal(0, await RunDesktopThroughAsync(launcher, "--quit"));
        await IpcServiceTests.UntilAsync(() => received.Count >= 2);
        Assert.Equal(["quit:", "show-main:"], received.Order());
        AssertDataDirectoryUntouched();
    }

    [Fact]
    public async Task Instances_OfDifferentDataDirectoriesReceiveOnlyTheirOwnCommands()
    {
        if (OperatingSystem.IsWindows()) return;
        var otherHome = Path.Combine(_home, "other-home");
        using var first = SingleInstance.TryAcquire(DataDir);
        using var second = SingleInstance.TryAcquire(DataDirIn(otherHome));
        ConcurrentQueue<string> toFirst = new(), toSecond = new();
        using var firstServer = Listen(toFirst, DataDir);
        using var secondServer = Listen(toSecond, DataDirIn(otherHome));

        Assert.Equal(0, await RunDesktopAsync("--identify", "first"));
        Assert.Equal(0, await RunDesktopThroughAsync(["env", $"HOME={otherHome}"], "--identify", "second"));
        await IpcServiceTests.UntilAsync(() => !toFirst.IsEmpty && !toSecond.IsEmpty);
        Assert.Equal(["identify:first"], toFirst);
        Assert.Equal(["identify:second"], toSecond);
    }

    [Fact]
    public async Task LaterLaunch_WithDotnetFileLocksDisabledStillFindsTheInstance()
    {
        if (OperatingSystem.IsWindows()) return;
        using var instance = SingleInstance.TryAcquire(DataDir);
        var received = new ConcurrentQueue<string>();
        using var server = Listen(received, DataDir);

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
        using var server = Listen(received, DataDir);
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
    private static IpcService Listen(ConcurrentQueue<string> received, string dataDir, string? user = null)
    {
        var server = new IpcService(IpcService.ChannelFor(user ?? Environment.UserName, dataDir), cmd =>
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
