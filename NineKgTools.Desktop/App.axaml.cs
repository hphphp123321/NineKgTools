using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.Hosting;
using NineKgTools.Core.Models.Tasks;
using NineKgTools.Core.Services.Progress;
using NineKgTools.Core.Services.Tasks;
using NineKgTools.Desktop.Services;
using NineKgTools.Desktop.ViewModels;
using NineKgTools.Desktop.Views;
using NineKgTools.Desktop.Views.Dialogs;
using Serilog;

namespace NineKgTools.Desktop;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // OnExplicitShutdown：关主窗 ≠ 退应用——让 TrayService 控制真正退出时机。
            // 不开启则 OnMainWindowClose 默认会在 Hide 时也判定 lastWindowClose 退出。
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

            // 禁用 FluentAvalonia 全局动画——根因：FANavigationView 内部
            // PlayIndicatorAnimations 用 StepEasingFunction { Steps = 5 } 量化 position
            // 关键帧的进度（NavigationView.cs:3447），把"从旧位置滑到新位置"切成 5 档台阶。
            // 相邻 tab 距离小（每档几像素）肉眼看不出量化；跨多 tab 时每档几十上百像素，
            // 视觉上变成"几次跳跃" + 后续 400ms 静止 hold——感觉像低帧率瞬移。
            // FA 没有公开 API 单独关 indicator 动画或调 Steps；只能整体关。
            // trade-off：FAContentDialog / TeachingTip 等的 fade-in/scale-in 也会去掉，
            // 改成直接显示（这在桌面端很常见，VS/Rider 也是 instant 弹出）。
            FluentAvalonia.Core.FAUISettings.SetAnimationsEnabledAtAppLevel(false);

            // 应用启动时按 DesktopPreferences 还原主题
            var prefs = Program.Services.GetRequiredService<DesktopPreferences>();
            ApplyPersistedTheme(prefs.Theme);

            var vm = Program.Services.GetRequiredService<MainWindowViewModel>();
            var window = new MainWindow { DataContext = vm };

            // --autostart 静默启动：lifetime 仍会自动 Show 主窗，无法跳过。这里先让它以
            // Minimized + 不进任务栏的方式打开（屏幕上不可见、无任务栏闪烁），待 Opened 里
            // 跑完启动任务 + 托盘初始化后再 Hide() 彻底隐藏。托盘单击经 TrayService.ShowMainWindow
            // 还原（会重置 WindowState=Normal + ShowInTaskbar=true）。
            if (Program.StartHidden)
            {
                window.WindowState = Avalonia.Controls.WindowState.Minimized;
                window.ShowInTaskbar = false;
            }

            // 主窗显示后再触发 AfterStartup（拉起文件夹监控、定时任务），避免阻塞 UI 初始化。
            //
            // **once-only guard**：close-to-tray 后用户从托盘单击恢复主窗会再调 main.Show()，
            // Avalonia 12 的 Window.Opened 在每次 Show() 都会触发——若不挡，会让
            // RunAfterStartupAsync 重跑，里面 StartProcessConfiguredFolders 对每个监视
            // 文件夹除了启动监控外还会调 IdentifyBatchMedia 把整个文件夹重新批量识别一遍。
            // 用闭包 boolean 兜住，启动期任务只跑一次。
            bool startupTasksRan = false;
            window.Opened += async (_, _) =>
            {
                if (startupTasksRan) return;
                startupTasksRan = true;

                try
                {
                    await vm.InitializeAsync();
                    await AppBootstrap.RunAfterStartupAsync(Program.Services);

                    // Tray 必须在 MainWindow.Opened 之后初始化——某些平台（macOS）
                    // TrayIcon 注册需要 Application 已经显示过窗口
                    Program.Services.GetService<TrayService>()?.Initialize();

                    // --autostart：托盘已就绪，把启动期那个 Minimized 隐形窗彻底隐藏到托盘
                    if (Program.StartHidden)
                    {
                        window.Hide();
                        Log.Information("--autostart：启动完成，主窗已隐藏到托盘");
                    }

                    // 处理启动时携带的命令行命令（如 --identify <path>）
                    await ConsumePendingCliCommandAsync();

                    // 首次启动引导：非 autostart 静默启动时，未完成过引导则弹 3 步向导。
                    // 走完 / 跳过都置 FirstRunCompleted=true；失败不置（下次重走）。
                    if (!Program.StartHidden)
                    {
                        var prefs = Program.Services.GetRequiredService<DesktopPreferences>();
                        if (!prefs.FirstRunCompleted)
                        {
                            try
                            {
                                var cfg = Program.Services.GetRequiredService<NineKgTools.Core.Services.Configs.ConfigStore>();
                                var files = Program.Services.GetRequiredService<NineKgTools.Core.Services.ScopedOperation<NineKgTools.Core.Services.Files.FilesService>>();
                                var watched = Program.Services.GetRequiredService<NineKgTools.Core.Services.Files.WatchFolderService>();
                                await FirstRunWizardDialog.ShowAsync(cfg, files, watched, Environment.CurrentDirectory);
                                prefs.FirstRunCompleted = true;
                                await prefs.SaveAsync();
                            }
                            catch (Exception ex)
                            {
                                Log.Error(ex, "首次启动引导失败");
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "应用启动后初始化失败");
                }
            };

            var shutdown = Program.Services.GetRequiredService<DesktopShutdown>();
            shutdown.Attach(desktop);
            var windows = Program.Services.GetRequiredService<WindowManager>();
            shutdown.ConfirmExit = () => windows.CanExitAsync(window);
            shutdown.FindUnsaved = windows.FindUnsaved;
            shutdown.CountSettings = () => prefs.Choices;
            var autoSave = Program.Services.GetRequiredService<AutoSave>();
            shutdown.BeforeExit = autoSave.FlushAsync;
            shutdown.ConfirmLosingSettings = () => WindowManager.ConfirmLosingSettingsAsync(window, autoSave.FindProblem());
            AttachCloseAction(window, prefs, shutdown);

            desktop.MainWindow = window;

            // 必须先在主线程建立 Dispatcher、退出处理和主窗。过早接收 --show-main
            // 会让 IPC 工作线程首次访问 Dispatcher.UIThread，导致原生平台初始化失败。
            Program.Services.GetRequiredService<IpcService>().StartServer();
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// 用户关闭主窗时收进托盘，或者按设置退出。能不能退出在 <see cref="DesktopShutdown"/> 里已经问过了，
    /// 这时系统要关机、注销的，程序自己要退出的，都不能再拦，否则系统会说这个应用阻止关机。
    /// </summary>
    internal static void AttachCloseAction(Window window, DesktopPreferences prefs, DesktopShutdown shutdown) => window.Closing += (_, e) =>
    {
        if (e.Cancel || e.CloseReason is WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown) return;
        e.Cancel = true;
        if (prefs.CloseAction == CloseAction.Exit)
        {
            shutdown.RequestExit();
            return;
        }

        // close-to-tray：首次提示一次（不阻塞此次最小化，dialog 在隐藏后浮在屏幕上）
        if (!prefs.TrayHintShown)
        {
            prefs.TrayHintShown = true;
            prefs.RequestSave(isChoice: false);
            _ = ShowFirstTimeTrayHintAsync();
        }
        window.Hide();
        Log.Information("主窗最小化到托盘（close-to-tray）");
    };

    private static void ApplyPersistedTheme(string? themeName)
    {
        if (Application.Current is null) return;
        var variant = themeName switch
        {
            "Light" => ThemeVariant.Light,
            "Dark" => ThemeVariant.Dark,
            _ => ThemeVariant.Default,
        };
        Application.Current.RequestedThemeVariant = variant;
    }

    /// <summary>
    /// 首次关窗到托盘时的引导提示。fire-and-forget 调用——主窗已经 Hide，
    /// dialog 由 ContentDialog 的 OverlayLayer 浮在桌面上层（不依赖主窗可见）。
    /// </summary>
    private static async Task ShowFirstTimeTrayHintAsync()
    {
        try
        {
            await NineKgConfirmDialog.ShowAsync(null,
                title: "应用仍在托盘运行",
                message: "主窗已最小化到系统托盘。文件夹监控、识别队列继续在后台运行。\n\n" +
                         "· 单击托盘图标 → 重新打开主窗\n" +
                         "· 托盘菜单「退出 NineKgTools」→ 真正终止进程\n" +
                         "· 在「设置 / 通用」可改成「关闭主窗时直接退出」",
                intent: DialogIntent.Info,
                confirmText: "知道了");
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "首次托盘提示 dialog 显示失败");
        }
    }

    private static async Task ConsumePendingCliCommandAsync()
    {
        var pending = Program.Pending;
        if (pending is null) return;

        try
        {
            var dispatcher = Program.Services.GetRequiredService<DragDropDispatcher>();
            switch (pending.Cmd?.ToLowerInvariant())
            {
                case "identify" when !string.IsNullOrEmpty(pending.Path):
                    await dispatcher.HandleDropAsync(new[] { pending.Path });
                    break;
                case "rescan-folder" when !string.IsNullOrEmpty(pending.Path):
                    var taskId = await dispatcher.RescanFolderAsync(pending.Path);
                    if (!string.IsNullOrEmpty(taskId))
                    {
                        // Hangfire MemoryStorage 在进程退出时丢任务——必须等父任务跑完再退。
                        // 子任务（每个媒体的爬取 + 入库 + 写 .cache）也在父任务的"等子任务完成"环节里同步。
                        await WaitForTaskCompletionAsync(taskId, TimeSpan.FromMinutes(15));
                    }
                    // 完成后退出（一次性命令，不留进程）
                    Program.Services.GetRequiredService<DesktopShutdown>().RequestExit();
                    break;
                case "quit":
                    Program.Services.GetRequiredService<DesktopShutdown>().RequestExit();
                    break;
                // show-main：本进程已经把主窗显示出来了，no-op
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "消费启动命令失败：{Cmd}", pending.Cmd);
        }
    }

    /// <summary>一次性命令等待业务结果发布。父任务结束派发时，子任务可能仍在运行。</summary>
    private static async Task WaitForTaskCompletionAsync(string taskId, TimeSpan timeout)
    {
        var metadata = Program.Services.GetRequiredService<TaskMetadataStore>();
        try
        {
            await metadata.WaitForCompletionAsync(taskId, timeout);
            var status = Program.Services.GetRequiredService<TaskProgressService>().GetProgress(taskId)?.Status;
            Log.Information("任务已结束: {TaskId}, {Status}", taskId, status);
        }
        catch (TimeoutException)
        {
            Log.Warning("等待任务 {TaskId} 超时，已等待 {Timeout}", taskId, timeout);
        }
    }
}
