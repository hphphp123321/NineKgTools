using System.Runtime.InteropServices;
using Avalonia;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NineKgTools.Core.Hosting;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Desktop.Services;
using NineKgTools.Desktop.ViewModels;
using NineKgTools.Desktop.ViewModels.Pages;
using Serilog;

namespace NineKgTools.Desktop;

internal static class Program
{
    /// <summary>
    /// 应用全局服务容器。Avalonia App 类、ViewModel 等可通过此静态属性获取已注册服务。
    /// 启动期通过 BootstrapAsync 填充。
    /// </summary>
    public static IServiceProvider Services { get; private set; } = null!;

    /// <summary>
    /// 本进程的数据目录。启动后会切换工作目录，所以一开始就取绝对路径。
    /// </summary>
    internal static string DataDirectory { get; } = Path.GetFullPath(GetPlatformDataDirectory());

    /// <summary>
    /// 数据目录的单实例锁和 IPC 通道。
    /// </summary>
    internal static SingleInstance Instance { get; private set; } = null!;

    [STAThread]
    public static int Main(string[] args)
    {
        // Velopack 必须在最前：安装/卸载/更新阶段它会拦截 --veloapp-* hook 参数、执行后直接退出进程，
        // 绝不能晚于单实例锁 / IPC / Avalonia（否则 hook 期会误触发我们的启动逻辑）。
        // 普通运行下它快速返回，无副作用。
        Velopack.VelopackApp.Build().Run();

        // 解析命令行命令（--identify <path> / --quit / --show-main）
        var pendingCommand = ParseCliCommand(args);
        // --autostart：开机自启拉起，要求静默隐藏到托盘启动（不弹主窗）。不是 IPC 转发命令，是本进程启动模式。
        var startHidden = args.Contains("--autostart", StringComparer.OrdinalIgnoreCase);

        try
        {
            // 单实例守门：如果已有进程在跑 → 把命令转发给它，自己退出。无法确认独占时抛出异常，以 1 退出。
            // 必须早于其他读写数据目录的代码，后来的进程不能碰配置和数据库。
            Instance = SingleInstance.Open(DataDirectory);
            if (!Instance.IsOwner) return ForwardToRunningInstance(pendingCommand, startHidden);

            StartHidden = startHidden;

            BootstrapAsync().GetAwaiter().GetResult();

            // 启动所有 IHostedService（关键：Hangfire.NetCore 的 BackgroundJobServer 是 IHostedService，
            // ASP.NET 下由 WebApplication.Run 自动 Start，Avalonia 没有 IHost runner 必须手动驱动，
            // 否则任务会停留在内存队列中）
            StartHostedServicesAsync().GetAwaiter().GetResult();

            // 把首次启动时携带的命令交给本进程处理（在 UI 框架启动后由 OnFrameworkInitializationCompleted 完成主窗后再触发）
            if (pendingCommand is not null)
            {
                Pending = pendingCommand;
            }

            var exitCode = BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);

            // 先阻止监控继续投递，再停后台服务器，最后刷新日志。
            AppBootstrap.StopFolderMonitors(Services);
            StopHostedServices();
            Log.CloseAndFlush();
            return exitCode;
        }
        catch (Exception ex)
        {
            try { Log.Fatal(ex, "桌面端启动失败"); } catch { /* logger 可能未初始化 */ }
            Console.Error.WriteLine($"桌面端启动失败：{ex}");
            return 1;
        }
        finally
        {
            try
            {
                if (Services is IAsyncDisposable provider)
                    provider.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            finally
            {
                Instance?.Dispose();
            }
        }
    }

    /// <summary>
    /// 把命令交给已有实例，返回本进程的退出码。命令没有送达时返回 2。
    /// </summary>
    private static int ForwardToRunningInstance(IpcCommand? command, bool startHidden)
    {
        if (command is not null)
        {
            // 现有进程可能还在启动，通道稍后才出现，所以多等一会儿。
            // 仍然失败时用退出码告诉调用方命令没有送达（WinExe 没有控制台回显）。
            var ok = IpcService.TrySendAsync(command, IpcService.ForwardTimeout).GetAwaiter().GetResult();
            Console.WriteLine(ok ? "已转发命令到现有进程" : "转发命令失败（连接超时）");
            if (!ok) return 2;
        }
        else if (!startHidden)
        {
            // 双击启动 / 无命令——让现有进程把主窗显示出来。
            // 但 --autostart 自启场景下若已有实例（如手动开过）则静默退出，不打扰已运行的窗口。
            _ = IpcService.TrySendAsync(new IpcCommand { Cmd = "show-main" }, IpcService.ForwardTimeout).GetAwaiter().GetResult();
        }
        return 0;
    }

    /// <summary>
    /// 启动时携带的命令——由 App.OnFrameworkInitializationCompleted 在主窗显示后消费。
    /// </summary>
    public static IpcCommand? Pending { get; private set; }

    /// <summary>
    /// 是否以 <c>--autostart</c> 静默模式启动（开机自启）。为 true 时 App 让主窗启动后立即隐藏到托盘，
    /// 文件夹监控 / 识别队列照常在后台跑；用户从托盘单击可还原主窗。
    /// </summary>
    public static bool StartHidden { get; private set; }

    /// <summary>
    /// 启动所有通过 DI 注册的 IHostedService。Hangfire.NetCore 的
    /// BackgroundJobServerHostedService 在此被驱动起来——没有这步，任务能
    /// 加入内存队列 但永远不会被 worker 取出执行。
    /// </summary>
    private static async Task StartHostedServicesAsync()
    {
        var hosted = Services.GetServices<IHostedService>().ToList();
        var started = 0;
        foreach (var svc in hosted)
        {
            try
            {
                await svc.StartAsync(CancellationToken.None);
                started++;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "IHostedService 启动失败：{Type}", svc.GetType().Name);
            }
        }
        Log.Information("已启动 {Started}/{Total} 个 IHostedService（含 Hangfire BackgroundJobServer）",
            started, hosted.Count);
    }

    /// <summary>
    /// 按注册顺序反向停止所有 IHostedService。内存队列在退出后释放。
    /// </summary>
    private static void StopHostedServices()
    {
        try
        {
            var hosted = Services.GetServices<IHostedService>().Reverse().ToList();
            foreach (var svc in hosted)
            {
                try { svc.StopAsync(CancellationToken.None).GetAwaiter().GetResult(); }
                catch (Exception ex) { Log.Warning(ex, "IHostedService 停止失败：{Type}", svc.GetType().Name); }
            }
        }
        catch (Exception ex) { Log.Warning(ex, "StopHostedServices 异常"); }
    }

    /// <summary>
    /// 把命令行参数解析为 IpcCommand。识别：
    /// <c>--identify &lt;path&gt;</c> / <c>--quit</c> / <c>--show-main</c>
    /// 不识别返回 null。
    /// </summary>
    private static IpcCommand? ParseCliCommand(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--identify" when i + 1 < args.Length:
                    return new IpcCommand { Cmd = "identify", Path = args[i + 1] };
                case "--rescan-folder" when i + 1 < args.Length:
                    return new IpcCommand { Cmd = "rescan-folder", Path = args[i + 1] };
                case "--quit":
                    return new IpcCommand { Cmd = "quit" };
                case "--show-main":
                    return new IpcCommand { Cmd = "show-main" };
            }
        }
        return null;
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithAppFonts()
            .LogToTrace();

    // 弹窗和浮层不一定继承 Window 的字体。系统默认字体可能无法加载半粗体。
    internal static AppBuilder WithAppFonts(this AppBuilder builder) =>
        builder.WithInterFont().With(new Avalonia.Media.FontManagerOptions
        {
            DefaultFamilyName = "avares://Avalonia.Fonts.Inter/Assets#Inter"
        });

    private static async Task BootstrapAsync()
    {
        var dataDir = DataDirectory;
        Directory.CreateDirectory(dataDir);
        Environment.CurrentDirectory = dataDir;
        var store = await ConfigStore.OpenAsync("Config");
        var config = store.Current;
        var logger = AppBootstrap.ConfigureLogger(config);
        Log.Information("桌面端数据目录：{DataDir}", dataDir);

        // 加载桌面端独有的 UI 偏好（关窗行为 / 主题 / 窗口位置等），与 config.yaml 解耦
        var preferences = DesktopPreferences.Load(dataDir);

        Services = BuildServices(store, logger, preferences);
        await AppBootstrap.RunStartupAsync(Services);
    }

    internal static ServiceProvider BuildServices(
        ConfigStore store,
        NineKgTools.Core.Services.Logger.LoggerService logger,
        DesktopPreferences preferences, Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        AppBootstrap.ConfigureCoreServices(services, store, logger);
        HardLinkedDatabase.GuardLibrary(services);
        HardLinkedDatabase.GuardVectors(services);
        services.AddTaskWorkers("NineKgTools.Desktop", store.Current.Tasks);
        ConfigureDesktopServices(services, preferences);
        configure?.Invoke(services);

        return services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });
    }

    /// <summary>
    /// 桌面端独有服务：NavigationService（Singleton 全局导航状态）+ 全部 ViewModel（Transient，每次导航新实例）。
    /// </summary>
    private static void ConfigureDesktopServices(IServiceCollection services, DesktopPreferences preferences)
    {
        services.AddSingleton(preferences);
        services.AddSingleton<NavigationService>();
        services.AddSingleton<ImageCacheService>();
        services.AddSingleton<WindowManager>();
        services.AddSingleton<DesktopShutdown>();
        services.AddSingleton<AutoSave>();
        services.AddSingleton<DesktopMediaWriter>();
        services.AddSingleton<TrayService>();
        services.AddSingleton<DragDropDispatcher>();
        services.AddSingleton<WindowStateService>();
        services.AddSingleton<IpcService>();
        services.AddSingleton<ShellIntegrationService>();
        services.AddSingleton<AutoStartService>();
        // 自动更新（Velopack）——仅 Velopack 安装版生效，dev/portable 下 IsSupported=false 全 no-op
        services.AddSingleton<UpdateService>();
        // 共享交互式识别流程（选项 / 进度+诊断 / 预览三步链；MediaDetailVM、PendingMediaVM 都会用）
        services.AddSingleton<IdentificationFlowService>();
        services.AddSingleton<ManualAddMediaHelper>();

        // Window-level VM
        services.AddTransient<MainWindowViewModel>();
        services.AddTransient<GlobalSearchFlyoutViewModel>();

        // Page VMs（PageViewModelBase 子类，由 NavigationService 解析）
        services.AddTransient<HomeViewModel>();
        services.AddTransient<MediaOverviewViewModel>();
        services.AddTransient<PendingMediaViewModel>();
        services.AddTransient<SourcesViewModel>();
        services.AddTransient<WatchFoldersViewModel>();
        services.AddTransient<BackgroundTasksViewModel>();
        services.AddTransient<TagsViewModel>();
        services.AddTransient<TagsMappingsViewModel>();
        services.AddTransient<CreatorsViewModel>();
        services.AddTransient<CirclesViewModel>();
        services.AddTransient<SearchResultViewModel>();
        services.AddTransient<FavoritesViewModel>();
        services.AddTransient<WebsitesViewModel>();
        services.AddTransient<SettingsViewModel>();
        // 媒体详情 VM（同时被 NavigationService 内嵌页 / WindowManager 独立窗 复用）
        // 升级为 PageViewModelBase 之后由 NavigationService 解析，独立窗 OpenMediaDetail 也走同一 DI
        services.AddTransient<MediaDetailViewModel>();
    }

    /// <summary>
    /// 平台特定数据目录：Win → LocalAppData，Mac → ~/Library/Application Support，Linux → $XDG_DATA_HOME。
    /// 该目录下会包含 Config/、Database/、Logs/、.cache/ 等子目录，与 Web 端独立隔离。
    /// </summary>
    private static string GetPlatformDataDirectory()
    {
        // Portable 模式：exe 同目录存在 .portable 标记文件 → 数据落 <exeDir>/data，
        // 不写 LocalAppData。让用户把整个目录拷到 U 盘 / 另一台机器带着数据走。
        // 标记文件需用户手动创建（不是默认值），避免安装版被误判 portable 把数据写进 Program Files。
        // 单文件发布下 AppContext.BaseDirectory 指向 exe 所在目录（非临时解压目录），正合适。
        var exeDir = AppContext.BaseDirectory;
        if (File.Exists(Path.Combine(exeDir, ".portable")))
        {
            return Path.Combine(exeDir, "data");
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "NineKgTools.Desktop");
        }
        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Library", "Application Support", "NineKgTools.Desktop");
        }
        // Linux / 其他
        var xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (string.IsNullOrEmpty(xdg))
        {
            xdg = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".local", "share");
        }
        return Path.Combine(xdg, "NineKgTools.Desktop");
    }
}
