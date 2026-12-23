using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Serilog;

namespace NineKgTools.Desktop.Services;

/// <summary>
/// 跨进程命令通道。用于 Shell 右键集成 / 命令行参数：
/// - 现有进程时：新进程把命令通过 pipe 转发，自己退出
/// - 无进程时：新进程启动后处理命令
///
/// 协议：JSON-Lines（每行一个 <see cref="IpcCommand"/>）
/// 平台：
/// - Windows → NamedPipe `NineKgTools.Desktop.IPC.{username}`
/// - macOS / Linux → Unix Domain Socket `/tmp/nkg-{用户名和数据目录的摘要}`
/// </summary>
public class IpcService : IDisposable
{
    /// <summary>
    /// 命令行转发等待现有进程的时间。现有进程可能还在启动（迁移数据库、启动后台服务），
    /// 通道要过一会儿才出现，等得太短会把右键菜单发来的命令悄悄丢掉。
    /// </summary>
    public static readonly TimeSpan ForwardTimeout = TimeSpan.FromSeconds(30);

    // 只有当前用户能连接：同一台机器上的其他账号不能让这个进程识别任意路径或退出。
    private const PipeOptions ChannelOptions = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;

    private readonly DragDropDispatcher? _dragDispatcher;
    private readonly TrayService? _trayService;
    private readonly DesktopShutdown? _shutdown;
    private readonly string _pipeName;
    private readonly Func<IpcCommand, Task> _handler;
    // 识别命令会弹对话框，同一时间只处理一条。显示主窗、退出、重新扫描不排队。
    private readonly SemaphoreSlim _interactive = new(1, 1);

    private CancellationTokenSource? _serverCts;
    private Task? _serverTask;
    private bool _disposed;

    public IpcService(DragDropDispatcher dragDispatcher, TrayService trayService, DesktopShutdown shutdown)
    {
        _dragDispatcher = dragDispatcher;
        _trayService = trayService;
        _shutdown = shutdown;
        _pipeName = PipeName;
        _handler = HandleAsync;
    }

    // 测试使用独立的通道名和命令处理，不需要拉起窗口。
    internal IpcService(string pipeName, Func<IpcCommand, Task> handler)
    {
        _pipeName = pipeName;
        _handler = handler;
    }

    /// <summary>
    /// 当前进程的 IPC 通道名，范围和 <see cref="SingleInstance"/> 一致：
    /// Windows 每用户一个，macOS / Linux 每用户、每个数据目录一个。
    /// </summary>
    public static string PipeName => ChannelFor(Environment.UserName, Program.DataDirectory);

    internal static string ChannelFor(string user, string dataDir)
    {
        if (OperatingSystem.IsWindows()) return $"NineKgTools.Desktop.IPC.{user}";

        // macOS 的套接字路径最多 103 字节，放不下完整的用户名和目录，所以取固定 20 个 ASCII 字节的摘要。
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes($"{user}\0{RealPath(dataDir)}"));
        return "nkg-" + Convert.ToHexString(digest.AsSpan(0, 8));
    }

    // 锁认的是目录本身，不管路径怎么写。这里逐级解开符号链接，同一个目录才会得到同一个通道名。
    private static string RealPath(string path)
    {
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (Path.GetDirectoryName(path) is not { } parent) return path;

        var directory = new DirectoryInfo(Path.Combine(RealPath(parent), Path.GetFileName(path)));
        return directory.LinkTarget is null
            ? directory.FullName
            : RealPath(directory.ResolveLinkTarget(returnFinalTarget: true)!.FullName);
    }

    // .NET 默认把套接字放在 TMPDIR 下，不同会话的 TMPDIR 可能不同，后来的进程就找不到已有实例。
    // 也不能放进数据目录，它可能在不支持套接字的 U 盘（exFAT）上。给出绝对路径时 .NET 会原样使用。
    internal static string PipePath(string channel) => OperatingSystem.IsWindows() ? channel : "/tmp/" + channel;

    /// <summary>
    /// 启动后台 server——监听新连接，反序列化命令，调度到对应 handler。
    /// 失败时静默——其他平台 NamedPipe 限制可能导致启动失败，应用主流程不应被阻塞。
    /// </summary>
    public void StartServer()
    {
        if (_disposed || _serverTask is not null) return;
        try
        {
            _serverCts = new CancellationTokenSource();
            var token = _serverCts.Token;
            _serverTask = Task.Run(() => RunServerLoopAsync(token), token);
            Log.Information("IpcService server 已启动：{Pipe}", _pipeName);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "IpcService server 启动失败（平台可能不支持 NamedPipe），跳过 IPC 功能");
            _serverTask = null;
            _serverCts?.Dispose();
            _serverCts = null;
        }
    }

    private async Task RunServerLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = new NamedPipeServerStream(
                    PipePath(_pipeName),
                    PipeDirection.In,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    ChannelOptions);

                await server.WaitForConnectionAsync(token);

                // 连接交给独立的任务读取，本循环立刻回去等下一条。
                // 上一条命令的对话框还开着时，后面的命令也必须连得上，否则发送方超时后命令就丢了。
                var connection = server;
                server = null;
                _ = Task.Run(() => ReadConnectionAsync(connection, token), CancellationToken.None);
            }
            catch (OperationCanceledException) { /* 退出 */ }
            catch (Exception ex)
            {
                Log.Warning(ex, "IpcService server loop 异常，重试");
                await Task.Delay(500, token).ContinueWith(_ => { });
            }
            finally
            {
                server?.Dispose();
            }
        }
    }

    private async Task ReadConnectionAsync(NamedPipeServerStream connection, CancellationToken token)
    {
        try
        {
            using var reader = new StreamReader(connection, leaveOpen: false);
            while (!token.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(token);
                if (line is null) break;
                if (line.Length == 0) continue;
                await DispatchAsync(line, token);
            }
        }
        catch (OperationCanceledException) { /* 退出 */ }
        catch (Exception ex)
        {
            Log.Warning(ex, "IpcService 读取命令失败");
        }
    }

    private async Task DispatchAsync(string line, CancellationToken token)
    {
        IpcCommand? cmd;
        try
        {
            cmd = JsonSerializer.Deserialize<IpcCommand>(line, JsonOpts);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "IpcService 反序列化命令失败：{Line}", line);
            return;
        }
        if (cmd is null) return;

        Log.Information("IpcService 收到命令：{Cmd} {Path}", cmd.Cmd, cmd.Path);

        var interactive = string.Equals(cmd.Cmd, "identify", StringComparison.OrdinalIgnoreCase);
        try
        {
            if (interactive) await _interactive.WaitAsync(token);
            try
            {
                await _handler(cmd);
            }
            finally
            {
                if (interactive) _interactive.Release();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { /* 退出 */ }
        catch (Exception ex)
        {
            Log.Error(ex, "IpcService 处理命令失败：{Cmd}", cmd.Cmd);
        }
    }

    private async Task HandleAsync(IpcCommand cmd)
    {
        switch (cmd.Cmd?.ToLowerInvariant())
        {
            case "identify":
                if (!string.IsNullOrEmpty(cmd.Path))
                {
                    // 切回 UI 线程后再调 dispatcher（HandleDropAsync 会弹对话框）
                    await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(async () =>
                    {
                        _trayService!.ShowMainWindow(); // 拉起主窗
                        await _dragDispatcher!.HandleDropAsync(new[] { cmd.Path });
                    });
                }
                break;
            case "rescan-folder":
                if (!string.IsNullOrEmpty(cmd.Path))
                {
                    // 忽略识别缓存重新扫描：重试未入库的来源，已入库的作品只补回缺失的图片。
                    await _dragDispatcher!.RescanFolderAsync(cmd.Path);
                }
                break;
            case "show-main":
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => _trayService!.ShowMainWindow());
                break;
            case "quit":
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(_shutdown!.RequestExit);
                break;
            default:
                Log.Warning("IpcService 未识别命令：{Cmd}", cmd.Cmd);
                break;
        }
    }

    /// <summary>
    /// 客户端：尝试连接已有进程的 IPC 通道并转发命令。
    /// 默认只等 2 秒，适合界面上的连通性测试。命令行转发应传入 <see cref="ForwardTimeout"/>。
    /// </summary>
    public static Task<bool> TrySendAsync(IpcCommand cmd, TimeSpan? timeout = null) =>
        TrySendAsync(cmd, timeout, PipeName);

    internal static async Task<bool> TrySendAsync(IpcCommand cmd, TimeSpan? timeout, string pipeName)
    {
        timeout ??= TimeSpan.FromSeconds(2);
        try
        {
            using var client = new NamedPipeClientStream(".", PipePath(pipeName), PipeDirection.Out, ChannelOptions);
            using var connectCts = new CancellationTokenSource(timeout.Value);
            await client.ConnectAsync(connectCts.Token);

            var json = JsonSerializer.Serialize(cmd, JsonOpts) + "\n";
            var bytes = System.Text.Encoding.UTF8.GetBytes(json);
            await client.WriteAsync(bytes, 0, bytes.Length);
            await client.FlushAsync();
            return true;
        }
        catch (TimeoutException) { return false; }
        catch (OperationCanceledException) { return false; }
        catch (IOException) { return false; }
        catch (Exception ex)
        {
            Log.Warning(ex, "IpcService 转发失败");
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            _serverCts?.Cancel();
            _serverTask?.Wait(TimeSpan.FromSeconds(1));
        }
        catch { }
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}

/// <summary>
/// 一条 IPC 命令的载荷。
/// </summary>
public class IpcCommand
{
    public string Cmd { get; set; } = "";
    public string? Path { get; set; }
}
