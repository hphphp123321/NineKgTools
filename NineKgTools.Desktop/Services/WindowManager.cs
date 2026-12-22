using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Desktop.ViewModels.Pages;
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

    /// <summary>有没保存的修改的窗口。</summary>
    internal MediaDetailWindow[] Unsaved => _openWindows.Values.Where(w => w.UnsavedChanges != null).ToArray();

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
