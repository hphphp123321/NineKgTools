using NineKgTools.Core.Services.Configs;
using Serilog;
using Serilog.Core;
using Serilog.Enrichers.CallerInfo;
using Serilog.Events;
using Serilog.Formatting.Compact;

namespace NineKgTools.Core.Services.Logger;

public class LoggerService
{
    // 设置页保存时会整体替换 Config.Log，这里必须每次从根配置读取，不能留住启动时的那份。
    private readonly Config _root;
    private LogConfig _config => _root.Log;
    private readonly LoggingLevelSwitch _level = new();

    public LoggerService(Config config)
    {
        _root = config;
    }

    public void ConfigureLogger()
    {
        Log.CloseAndFlush();
        _level.MinimumLevel = _config.LogLevel;
        var loggerConfiguration = ConfigureLogging();
        Log.Logger = loggerConfiguration.CreateLogger();
    }

    /// <summary>
    /// 配置保存后调用：日志级别立即生效，不需要重启。输出方式、路径、模板和日志服务器仍在下次启动时生效。
    /// </summary>
    public void ApplyLevel()
    {
        var level = _config.LogLevel;
        if (_level.MinimumLevel == level) return;
        _level.MinimumLevel = level;
        Log.Information("日志级别已切换为 {Level}", level);
    }

    /// 配置日志输出
    private LoggerConfiguration ConfigureLogging()
    {
        var loggerConfiguration = new LoggerConfiguration()
            .MinimumLevel.ControlledBy(_level)
            .MinimumLevel.Override("Microsoft", LogEventLevel.Warning) // 仅记录来自'Microsoft'命名空间的警告或更高级别的日志
            .MinimumLevel.Override("System", LogEventLevel.Warning) // 同上，适用于'System'命名空间
            .MinimumLevel.Override("Hangfire", LogEventLevel.Information) // 同上，适用于'Hangfire'命名空间
            .MinimumLevel.Override("MudBlazor", LogEventLevel.Information) // 同上，适用于'Microsoft.Hosting.Lifetime'命名空间
            .Enrich.WithCallerInfo(
                includeFileInfo: true,
                assemblyPrefix: "NineKgTools",
                filePathDepth: 1
                );


        if (_config.LogTypes.Contains(LogType.Console))
        {
            if (OperatingSystem.IsWindows())
            {
                try
                {
                    Console.OutputEncoding = System.Text.Encoding.UTF8;
                }
                catch (Exception)
                {
                    // 无控制台（WinExe / 服务进程）时设置失败，无需处理
                }
            }

            // 容器环境下用 JSON 单行格式，便于 Loki / Promtail / docker logs --format 解析
            // 检测 .NET 官方约定的 DOTNET_RUNNING_IN_CONTAINER（aspnet 镜像默认设为 true）
            var isContainer = string.Equals(
                Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER"),
                "true",
                StringComparison.OrdinalIgnoreCase);

            if (isContainer)
            {
                loggerConfiguration.WriteTo.Console(new CompactJsonFormatter());
            }
            else
            {
                // 新版 Rider（2024.1+）的运行控制台是重定向管道，Serilog 检测到重定向会自动关掉主题色。
                // 显式用 ANSI 主题 + applyThemeToRedirectedOutput 恢复着色（Rider / Windows Terminal 都支持 ANSI）。
                // 容器分支不受影响（JSON 日志本就不该带 ANSI 转义码）。
                loggerConfiguration.WriteTo.Console(
                    outputTemplate: _config.LogTemplate,
                    theme: Serilog.Sinks.SystemConsole.Themes.AnsiConsoleTheme.Code,
                    applyThemeToRedirectedOutput: true);
            }
        }

        if (_config.LogTypes.Contains(LogType.File))
        {
            if (!Path.Exists(_config.LogPath))
            {
                // 创建日志文件夹
                Directory.CreateDirectory(_config.LogPath);
            }

            loggerConfiguration.WriteTo.File(
                Path.Combine(_config.LogPath, "log-.log"),
                rollingInterval: RollingInterval.Day,
                outputTemplate: _config.LogTemplate);
        }

        // 仅在 LogServer 真有值时才注册 Syslog sink。
        // 否则空字符串会让 UdpSyslog 持续尝试解析空 host 失败，污染日志且无意义。
        // 用户在 Docker 中默认 LogServer 为空，避免内网地址硬编码进镜像。
        if (_config.LogTypes.Contains(LogType.Server) && !string.IsNullOrWhiteSpace(_config.LogServer))
        {
            var (logServerHost, logServerPort) = ParseLogServer(_config.LogServer);

            loggerConfiguration.WriteTo.UdpSyslog(
                logServerHost,
                logServerPort,
                appName: "9KgTools",
                outputTemplate: _config.LogTemplate);
        }

        return loggerConfiguration;
    }

    private static (string Host, int Port) ParseLogServer(string logServer)
    {
        var parts = logServer.Split(':');
        var host = parts[0];
        var port = parts.Length > 1 && int.TryParse(parts[1], out var parsedPort) ? parsedPort : 514; // 默认端口 514

        return (host, port);
    }

}
