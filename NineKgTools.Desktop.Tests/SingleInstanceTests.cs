using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using NineKgTools.Core.Services.Configs;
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
        using (var first = SingleInstance.Open(DataDir))
        {
            Assert.True(first.IsOwner);
            using var second = SingleInstance.Open(DataDir);
            Assert.False(second.IsOwner);
        }
        // 上一个实例退出后就能重新取得，也没有在数据目录里留下文件。
        using var next = SingleInstance.Open(DataDir);
        Assert.True(next.IsOwner);
        AssertDataDirectoryUntouched();
    }

    // 拿不到锁的路径必须算出已有实例的通道，拿得到锁的路径不能和它共用通道。
    [Fact]
    public void Lock_AndChannelAgreeOnWhichPathsAreTheSameDirectory()
    {
        if (OperatingSystem.IsWindows()) return;
        var data = Path.Combine(_home, "real", "data");
        using var instance = SingleInstance.Open(data);
        Assert.True(instance.IsOwner);

        // 末尾斜杠、多余的层级、上级目录是链接、链接指向另一个链接。
        Directory.CreateSymbolicLink(Path.Combine(_home, "parent"), "real");
        Directory.CreateSymbolicLink(Path.Combine(_home, "chain"), "parent/data");
        List<string> same = [$"{data}/", $"{_home}/real/./data", $"{_home}/parent/data", $"{_home}/chain"];
        // 另一份便携版有自己的数据目录。
        List<string> different = [Path.Combine(_home, "real", "other")];
        // 换一种大小写，在不区分大小写的卷（macOS 默认）上还是同一个目录，在区分的卷上是另一个。
        var upper = Path.Combine(_home, "real", "DATA");
        (Directory.Exists(upper) ? same : different).Add(upper);

        foreach (var path in same)
        {
            using var alias = SingleInstance.Open(path);
            Assert.False(alias.IsOwner);
            Assert.Equal(instance.Channel, alias.Channel);
        }
        foreach (var path in different)
        {
            using var other = SingleInstance.Open(path);
            Assert.True(other.IsOwner);
            Assert.NotEqual(instance.Channel, other.Channel);
        }
    }

    [Fact]
    public void Lock_OnWindowsStillCoversTheWholeUser()
    {
        if (!OperatingSystem.IsWindows()) return;
        // 开发机上可能正开着桌面端，这时第一次就拿不到锁，不影响后面的判断。
        using var first = SingleInstance.Open(Path.Combine(_home, "a"));
        using var second = SingleInstance.Open(Path.Combine(_home, "b"));
        Assert.False(second.IsOwner);
        // 名称不能变，否则升级时新旧版本互相找不到。
        Assert.Equal($"NineKgTools.Desktop.IPC.{Environment.UserName}", first.Channel);
        Assert.Equal(first.Channel, second.Channel);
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
        Assert.ThrowsAny<IOException>(() => SingleInstance.Open(Path.Combine(file, "data")));
    }

    [Fact]
    public async Task Lock_HeldInAnotherSessionIsReleasedWhenThatProcessIsKilled()
    {
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(DataDir);
        using var holder = StartInNewSession("perl", "-MFcntl=:flock", "-e",
            "$| = 1; open(my $d, '<', $ARGV[0]) or die $!; flock($d, LOCK_EX | LOCK_NB) or die $!; print qq(held\n); sleep 120",
            DataDir);
        try
        {
            Assert.Equal("held", await holder.StandardOutput.ReadLineAsync());
            using var later = SingleInstance.Open(DataDir);
            Assert.False(later.IsOwner);
        }
        finally
        {
            holder.Kill();
            await holder.WaitForExitAsync();
        }
        using var next = SingleInstance.Open(DataDir);
        Assert.True(next.IsOwner);
    }

    [Fact]
    public async Task LaterLaunches_FromOtherSessionsOnlyForwardTheirCommand()
    {
        if (OperatingSystem.IsWindows()) return;
        using var running = new RunningInstance(DataDir);

        // --autostart 遇到已有实例时不发命令。放在最前面，误发的命令会让后面对不上。
        Assert.Equal(0, await RunDesktopAsync("--autostart"));
        Assert.Equal(0, await RunDesktopAsync("--show-main"));
        await running.ReceivesAsync("show-main:");
        Assert.Equal(0, await RunDesktopAsync("--identify", "/媒体/新 作品"));
        await running.ReceivesAsync("identify:/媒体/新 作品");
        Assert.Equal(0, await RunDesktopAsync());
        await running.ReceivesAsync("show-main:");
        Assert.Equal(0, await RunDesktopAsync("--quit"));
        await running.ReceivesAsync("quit:");
        running.ReceivedNothingElse();
        AssertDataDirectoryUntouched();
    }

    // 整个数据目录经另一条路径打开，还是同一个媒体库。
    [Theory]
    [InlineData("symlink")]
    [InlineData("case")] // 换一种大小写，区分大小写的卷上跳过
    [InlineData("mount")] // 另一个挂载点，系统不允许普通用户挂载时跳过
    public async Task LaterLaunches_ThroughAnotherPathReachTheSameInstance(string kind)
    {
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(DataDir);
        var alias = Path.Combine(_home, "alias");
        string[] launcher = [];
        var user = Environment.UserName;
        switch (kind)
        {
            case "symlink":
                Directory.CreateSymbolicLink(alias, _home);
                break;
            case "case":
                alias = Path.Combine(Path.GetDirectoryName(_home)!, Path.GetFileName(_home).ToUpperInvariant());
                if (!Directory.Exists(alias)) return;
                break;
            case "mount":
                // 在子进程自己的命名空间里挂载，退出后自动消失。那里的当前用户显示为 root。
                Directory.CreateDirectory(alias);
                launcher = ["unshare", "--user", "--map-root-user", "--mount", "sh", "-c",
                    "mount --bind \"$0\" \"$1\" && shift && exec \"$@\"", _home, alias];
                if (await RunAsync([.. launcher, "true"]) != 0) return;
                user = "root";
                break;
        }

        using var running = new RunningInstance(DataDir, user);
        launcher = [.. launcher, "env", $"HOME={alias}"];
        Assert.Equal(0, await RunDesktopThroughAsync(launcher, "--show-main"));
        await running.ReceivesAsync("show-main:");
        Assert.Equal(0, await RunDesktopThroughAsync(launcher, "--quit"));
        await running.ReceivesAsync("quit:");
        running.ReceivedNothingElse();
        AssertDataDirectoryUntouched();
    }

    // 两个媒体库各有自己的数据目录。用硬链接做的副本里，没改过的文件还是同一个 inode，也不能因此串到一起。
    [Fact]
    public async Task SeparateDataDirectories_NeverReceiveEachOthersCommandsEvenWhenTheyShareHardLinks()
    {
        if (OperatingSystem.IsWindows()) return;
        var copyHome = Path.Combine(_home, "copy");
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(DataDirIn(copyHome));
        foreach (var name in new[] { ".instance.lock", "unchanged" })
        {
            File.WriteAllText(Path.Combine(DataDir, name), "");
            Assert.Equal(0, await RunAsync("ln", Path.Combine(DataDir, name), Path.Combine(DataDirIn(copyHome), name)));
        }

        // 两边能同时运行，各收各的命令。
        using var original = new RunningInstance(DataDir);
        using var copy = new RunningInstance(DataDirIn(copyHome));
        string[] fromCopy = ["env", $"HOME={copyHome}"];
        Assert.Equal(0, await RunDesktopThroughAsync(fromCopy, "--identify", "copy"));
        await copy.ReceivesAsync("identify:copy");
        Assert.Equal(0, await RunDesktopThroughAsync(fromCopy, "--quit"));
        await copy.ReceivesAsync("quit:");
        Assert.Equal(0, await RunDesktopAsync("--identify", "original"));
        await original.ReceivesAsync("identify:original");
        original.ReceivedNothingElse();
        copy.ReceivedNothingElse();
    }

    // 用硬链接复制的数据目录有自己的锁，数据库却还是同一个文件，不能让它使用。
    [Theory]
    [InlineData("default")]
    [InlineData("custom path")]
    [InlineData("through a link")] // 先换成链接的目标，再回到上一级
    [InlineData("relative uri")] // SQLite 也接受 file: 形式，指向的还是磁盘文件
    [InlineData("escaped uri")]
    public async Task HardLinkedDatabase_IsRefusedBeforeItIsUsed(string kind)
    {
        if (OperatingSystem.IsWindows()) return;
        var copyHome = Path.Combine(_home, "copy");
        var copyDir = DataDirIn(copyHome);
        var original = Path.Combine(DataDir, "Database", "database.db");
        var elsewhere = Path.Combine(_home, "else where", "媒体.db");
        var (setting, linked) = kind switch
        {
            "custom path" => (elsewhere, elsewhere),
            "through a link" => ("link/../媒体.db", elsewhere),
            "relative uri" => ("file:Database/database.db", Path.Combine(copyDir, "Database", "database.db")),
            "escaped uri" => ($"file://localhost{_home}/else%20where/%E5%AA%92%E4%BD%93.db?cache=private#x", elsewhere),
            _ => ("Database/database.db", Path.Combine(copyDir, "Database", "database.db"))
        };
        Directory.CreateDirectory(Path.GetDirectoryName(original)!);
        Directory.CreateDirectory(Path.GetDirectoryName(linked)!);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "seed", "demo.db"), original);
        Assert.Equal(0, await RunAsync("ln", original, linked));
        Directory.CreateDirectory(copyDir);
        File.CreateSymbolicLink(Path.Combine(copyDir, "link"), Directory.CreateDirectory(Path.Combine(_home, "else where", "dir")).FullName);
        var store = await ConfigStore.OpenAsync(Path.Combine(copyDir, "Config"));
        store.Current.Database.Path = setting;
        // 没有启用向量功能，写错的连接串不能影响启动。
        store.Current.Ai.Vector.Db.ConnectionString = "Data Source=Database/vectors.db;Default Timeout=abc";
        await store.SaveAsync();
        var content = await File.ReadAllBytesAsync(original);

        using var running = new RunningInstance(DataDir);
        string[] fromCopy = ["env", $"HOME={copyHome}"];
        Assert.Equal(1, await RunDesktopThroughAsync(fromCopy, "--identify", "/x"));
        Assert.Equal(1, await RunDesktopThroughAsync(fromCopy, "--quit"));

        // 原因写进日志，从图标启动也能查到。没有执行过任何语句，也就没有第二套 WAL。
        Assert.Contains("还有其他硬链接", ReadLogs(copyDir));
        Assert.DoesNotContain("媒体库迁移检查", ReadLogs(copyDir));
        Assert.Equal([Path.GetFileName(linked)], Directory.EnumerateFiles(Path.GetDirectoryName(linked)!).Select(Path.GetFileName));
        Assert.Equal(content, await File.ReadAllBytesAsync(original));

        // 换成普通复制的文件后，能和原来的那份同时运行。
        // 只在 Linux 上验证：没有显示器时它会在打开数据库之后停下，不会真的弹出窗口。
        if (OperatingSystem.IsLinux() && (kind is "default" or "relative uri"))
        {
            File.Delete(linked);
            File.Copy(original, linked);
            await RunDesktopThroughAsync(fromCopy, "--quit");
            Assert.Contains("媒体库迁移检查完成", ReadLogs(copyDir));
            Assert.Equal(content, await File.ReadAllBytesAsync(original));
        }
        running.ReceivedNothingElse();
    }

    // 向量库不能用时只停用向量功能。只在 Linux 上验证，原因同上。
    [Theory]
    [InlineData("hard link")]
    [InlineData("password")] // 能解析，打开时才报错
    public async Task UnusableVectors_AreSkippedForOneReasonAndTheAppStillStarts(string kind)
    {
        if (!OperatingSystem.IsLinux()) return;
        var vectors = Path.Combine(DataDir, "Database", "vectors.db");
        Directory.CreateDirectory(Path.GetDirectoryName(vectors)!);
        await File.WriteAllTextAsync(vectors, "");
        var store = await ConfigStore.OpenAsync(Path.Combine(DataDir, "Config"));
        store.Current.Ai.UseAi = store.Current.Ai.Vector.Enable = true;
        if (kind == "password") store.Current.Ai.Vector.Db.ConnectionString += ";Password=do-not-log-me";
        else Assert.Equal(0, await RunAsync("ln", vectors, Path.Combine(_home, "copy.db")));
        await store.SaveAsync();

        await RunDesktopAsync();
        var log = ReadLogs(DataDir);
        Assert.Contains("媒体库迁移检查完成", log);
        Assert.Single(log.Split('\n'), line => line.Contains("不使用向量功能"));
        Assert.DoesNotContain("向量同步失败", log); // 新库里有几百个标签，不能逐个失败
        Assert.DoesNotContain("do-not-log-me", log);
        Assert.Equal(0, new FileInfo(vectors).Length);
    }

    private static string ReadLogs(string dataDir) =>
        string.Concat(Directory.EnumerateFiles(Path.Combine(dataDir, "Logs")).Order().Select(File.ReadAllText));

    // 后来的进程环境受限，也要认出已有实例，并算出和它相同的通道。
    [Theory]
    [InlineData("dotnet-file-locks")] // FileShare.None 不再加锁
    [InlineData("statx")] // 读不到 statx，沙箱里常见
    public async Task LaterLaunch_InARestrictedEnvironmentStillReachesTheInstance(string missing)
    {
        if (OperatingSystem.IsWindows() || missing == "statx" && !CanDenySystemCalls) return;
        using var running = new RunningInstance(DataDir);
        string[] launcher = missing == "statx"
            ? Denying(systemCall: 332, error: 1)
            : ["env", "DOTNET_SYSTEM_IO_DISABLEFILELOCKING=1"];

        Assert.Equal(0, await RunDesktopThroughAsync(launcher, "--quit"));
        await running.ReceivesAsync("quit:");
        // 已有实例的通道没有被接管，之后的命令照常送达。
        Assert.Equal(0, await RunDesktopAsync("--show-main"));
        await running.ReceivesAsync("show-main:");
        running.ReceivedNothingElse();
        AssertDataDirectoryUntouched();
    }

    [Fact]
    public async Task Launches_ThatCannotConfirmTheLockExitWithCode1AndChangeNothing()
    {
        if (!CanDenySystemCalls) return;
        // 让 flock 返回 ENOTSUP，和不支持文件锁的文件系统一样。
        var withoutFlock = Denying(systemCall: 73, error: 95);
        // 首次启动
        Assert.Equal(1, await RunDesktopThroughAsync(withoutFlock));
        AssertDataDirectoryUntouched();

        // 已有实例在运行。它的通道没有被接管，之后的命令照常送达。
        using var running = new RunningInstance(DataDir);
        Assert.Equal(1, await RunDesktopThroughAsync(withoutFlock, "--quit"));
        Assert.Equal(0, await RunDesktopAsync("--show-main"));
        await running.ReceivesAsync("show-main:");
        running.ReceivedNothingElse();
        AssertDataDirectoryUntouched();
    }

    [Fact]
    public async Task LaterLaunch_ExitsWithCode2WhenItsCommandIsNotDelivered()
    {
        if (OperatingSystem.IsWindows()) return;
        using var instance = SingleInstance.Open(DataDir);
        // 在套接字的位置放一个指向自己的链接，连接会立刻失败，不用等满 30 秒。
        var socket = IpcService.PipePath(instance.Channel);
        File.CreateSymbolicLink(socket, socket);
        try { Assert.Equal(2, await RunDesktopAsync("--show-main")); }
        finally { File.Delete(socket); }
        AssertDataDirectoryUntouched();
    }

    // 程序会打开文件管理器、播放器等。它们比程序活得久，不能把锁一起带走。
    [Fact]
    public void Lock_IsNotInheritedByChildProcesses()
    {
        if (OperatingSystem.IsWindows()) return;
        using var instance = SingleInstance.Open(DataDir);
        using var child = Process.Start("sleep", "60");
        try
        {
            instance.Dispose();
            using var next = SingleInstance.Open(DataDir);
            Assert.True(next.IsOwner);
            Assert.False(child.HasExited);
        }
        finally { child.Kill(); }
    }

    // 没有建库，也没有写配置和日志。
    private void AssertDataDirectoryUntouched() => Assert.Empty(Directory.EnumerateFileSystemEntries(DataDir));

    // 代替已有的桌面端持有锁并接收命令，不需要拉起窗口。
    private sealed class RunningInstance : IDisposable
    {
        private readonly SingleInstance _instance;
        private readonly IpcService _server;
        private readonly ConcurrentQueue<string> _received = new();

        // user 是子进程看到的用户名，只有在它自己的用户命名空间里才和这里不同。
        public RunningInstance(string dataDir, string? user = null)
        {
            _instance = SingleInstance.Open(dataDir);
            Assert.True(_instance.IsOwner);
            var channel = user is null || user == Environment.UserName ? _instance.Channel : ChannelAs(user, dataDir);
            _server = new IpcService(channel, cmd =>
            {
                _received.Enqueue($"{cmd.Cmd}:{cmd.Path}");
                return Task.CompletedTask;
            });
            _server.StartServer();
        }

        public async Task ReceivesAsync(string expected)
        {
            string? command = null;
            await IpcServiceTests.UntilAsync(() => _received.TryDequeue(out command));
            Assert.Equal(expected, command);
        }

        public void ReceivedNothingElse() => Assert.Empty(_received);

        private static string ChannelAs(string user, string dataDir)
        {
            using var stat = Process.Start(new ProcessStartInfo("stat", ["-c", "%d %i", dataDir]) { RedirectStandardOutput = true })!;
            var id = stat.StandardOutput.ReadToEnd().Split(' ').Select(ulong.Parse).ToArray();
            return SingleInstance.ChannelFor(user, id[0], id[1]);
        }

        public void Dispose()
        {
            _server.Dispose();
            _instance.Dispose();
        }
    }

    private static bool CanDenySystemCalls =>
        OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.X64;

    // 用 seccomp 让一个系统调用总是失败，只影响由它启动的进程。编号是 Linux x64 的。
    private static string[] Denying(int systemCall, int error) => ["perl", "-e", """
        my ($number, $errno) = (shift, shift);
        my $filter = pack('(SCCL)4',
            0x20, 0, 0, 0,                 # 取系统调用编号
            0x15, 0, 1, $number,           # 不是要拦的就跳过下一条
            0x06, 0, 0, 0x50000 | $errno,  # 返回 errno
            0x06, 0, 0, 0x7fff0000);       # 其余放行
        syscall(157, 38, 1, 0, 0, 0) == 0 or die $!;                   # PR_SET_NO_NEW_PRIVS
        syscall(157, 22, 2, pack('Sx6P', 4, $filter)) == 0 or die $!;  # PR_SET_SECCOMP
        exec @ARGV or die $!;
        """, $"{systemCall}", $"{error}"];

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
