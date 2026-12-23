using Avalonia.Controls;
using Microsoft.Extensions.DependencyInjection;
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

    /// <summary>
    /// 退出前等正在进行的保存写完，再问一次没保存的修改。包括主窗口里打开过的页面。
    /// 询问框要显示在看得见的窗口里，主窗可能正收在托盘。
    /// </summary>
    internal async Task<bool> CanExitAsync(Window main)
    {
        await Task.WhenAll(_openWindows.Values.Select(w => w.Saving).OfType<Task>());
        var pages = await NavigationService.FindUnsavedAsync(_services.GetRequiredService<NavigationService>().Pages);
        var windows = _openWindows.Values.Where(w => w.UnsavedChanges != null).ToArray();
        var titles = windows.Select(w => w.UnsavedChanges!).Concat(pages).Distinct().ToArray();
        if (titles.Length == 0) return true;
        var owner = windows.FirstOrDefault() ?? main;
        owner.Show();
        if (owner.WindowState == Avalonia.Controls.WindowState.Minimized) owner.WindowState = Avalonia.Controls.WindowState.Normal;
        owner.Activate();
        return await UnsavedChangesDialog.ConfirmAsync(owner, titles);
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
