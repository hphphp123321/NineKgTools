using Avalonia.Controls;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Desktop.ViewModels;
using NineKgTools.Desktop.ViewModels.Pages;
using NineKgTools.Desktop.Views.Dialogs;
using NineKgTools.Desktop.Views.Windows;
using Serilog;

namespace NineKgTools.Desktop.Services;

/// <summary>
/// 管理所有非主窗子窗（媒体详情、独立任务进度等）。
/// 同一媒体重复请求时 Activate 现有窗口（不重复开），主窗关闭时 CloseAll。
/// </summary>
public sealed class WindowManager
{
    private readonly IServiceProvider _services;
    private readonly Dictionary<string, MediaDetailWindow> _openWindows = new();

    public WindowManager(IServiceProvider services)
    {
        _services = services;
    }

    /// <summary>打开媒体详情独立窗口；同一 mediaId 二次调用则把现有窗口拉到前台</summary>
    public MediaDetailWindow OpenMediaDetail(int mediaId)
    {
        var key = $"media:{mediaId}";
        if (_openWindows.TryGetValue(key, out var existing) && existing.IsVisible)
        {
            existing.Activate();
            return existing;
        }

        var vm = _services.GetRequiredService<MediaDetailViewModel>();
        var window = new MediaDetailWindow { DataContext = vm };

        vm.RequestOpenDetail(mediaId);
        _ = vm.OnEnterAsync();

        window.Closed += (_, _) =>
        {
            _openWindows.Remove(key);
            Log.Debug("MediaDetail 窗口已关闭：mediaId={Id}", mediaId);
        };

        _openWindows[key] = window;
        try
        {
            window.Show();
            return window;
        }
        catch
        {
            _openWindows.Remove(key);
            _ = vm.OnLeaveAsync();
            throw;
        }
    }

    /// <summary>独立窗口里的，和主窗口里打开过的页面。它们的草稿都还在。</summary>
    private (Window? Window, PageViewModelBase Page)[] Pages => [
        .. _openWindows.Values.Where(w => w.Page != null).Select(w => ((Window?)w, (PageViewModelBase)w.Page!)),
        .. _services.GetRequiredService<NavigationService>().Pages.Select(page => ((Window?)null, page))];

    /// <summary>
    /// 退出前等正在进行的保存写完，再问一次没保存的修改。询问框要显示在看得见的窗口里，主窗可能正收在托盘。
    /// </summary>
    /// <returns>可以退出时是用户同意不要的那些，见 <see cref="FindUnsaved"/>。要留下时为空。</returns>
    internal async Task<string[]?> CanExitAsync(Window main)
    {
        while (Pages.Select(p => p.Page.Saving).OfType<Task>().ToArray() is { Length: > 0 } saving) await Task.WhenAll(saving);
        var asked = FindUnsaved();
        if (asked.Length == 0) return asked;
        var unsaved = Pages.Where(p => p.Page.UnsavedChanges != null).ToArray();
        var owner = unsaved.Select(p => p.Window).FirstOrDefault(window => window != null) ?? main;
        Present(owner);
        return await UnsavedChangesDialog.ConfirmAsync(owner, unsaved.Select(p => p.Page.UnsavedChanges!).Distinct().ToArray()) ? asked : null;
    }

    /// <summary>每一处还没有保存的内容，见 <see cref="DesktopShutdown.FindUnsaved"/>。</summary>
    internal string[] FindUnsaved() => Pages.Select(p => p.Page.Saving != null ? $"{p.Page.GetHashCode()} 正在保存"
        : p.Page.UnsavedContent is { } content ? $"{p.Page.GetHashCode()} {content}" : null).OfType<string>().ToArray();

    /// <summary>设置写不进去时，问用户还要不要退出。</summary>
    /// <param name="problem">什么没能写进去，见 <see cref="AutoSave.FindProblem"/>。</param>
    internal static Task<bool> ConfirmLosingSettingsAsync(Window main, string? problem)
    {
        Present(main);
        return NineKgConfirmDialog.ShowAsync(main, "设置没有保存", $"{problem ?? ConfigStore.NotSaved}。现在退出的话，刚才改的设置会丢失。",
            DialogIntent.Destructive, confirmText: "放弃修改，退出", cancelText: "留在应用里", defaultToCancel: true);
    }

    // 可能最小化了，或者藏在托盘里
    private static void Present(Window window)
    {
        window.Show();
        if (window.WindowState == Avalonia.Controls.WindowState.Minimized) window.WindowState = Avalonia.Controls.WindowState.Normal;
        window.Activate();
    }

    /// <summary>主窗关闭时调用，清理所有子窗</summary>
    public void CloseAll()
    {
        foreach (var w in _openWindows.Values.ToList())
        {
            try { w.CloseNow(); }
            catch (Exception ex) { Log.Warning(ex, "关闭子窗失败"); }
        }
        _openWindows.Clear();
    }
}
