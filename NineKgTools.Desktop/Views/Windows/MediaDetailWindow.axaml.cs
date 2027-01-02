using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using NineKgTools.Desktop.Services;
using NineKgTools.Desktop.ViewModels.Pages;
using NineKgTools.Desktop.Views.Dialogs;

namespace NineKgTools.Desktop.Views.Windows;

/// <summary>
/// 媒体详情独立窗口（power-user 选项，由 in-page [↗ 在新窗口] 按钮触发）。
///
/// **共享 UI**：MediaDetailContent UserControl 同时被 Views/Pages/MediaDetailPage 和本窗口使用。
/// 差异在 host：本窗口提供 OS chrome + 图钉（VM.IsIndependentWindow=true 才可见），
/// 内嵌页提供顶部 nav bar（VM.IsEmbeddedPage=true 才用）。
///
/// **VM Mode 注入**：DataContext 赋值后立刻把 VM.Mode 设为 IndependentWindow，让 UserControl
/// 内的图钉等元素显示出来。
///
/// **Topmost 双向同步**：VM.IsTopmost 是 ObservableProperty —— 用户点 UserControl 内的图钉
/// 修改 VM.IsTopmost；本 code-behind 监听该 PropertyChanged 把变化同步到 Window.Topmost。
/// 反向：用户从外部（任务管理器 / Ctrl+T 快捷键等）改 Window.Topmost，监听 TopmostProperty 写回 VM。
/// 不能直接用 $parent[Window].Topmost 绑定——in-page 模式 UserControl 父级是 MainWindow 不是本窗口。
/// </summary>
public partial class MediaDetailWindow : Window
{
    public MediaDetailWindow()
    {
        InitializeComponent();
        // 同类型窗口共享一份位置记忆 — 不同 mediaId 用同一 key="media"，避免 N 个 media 各占一份冗余
        this.EnableChildWindowFeatures("media");

        DataContextChanged += OnDataContextChanged;
        // Window.Topmost 反向同步到 VM（外部触发 Topmost 变化时）
        PropertyChanged += OnWindowPropertyChanged;
    }

    private MediaDetailViewModel? _subscribedVm;

    private void OnDataContextChanged(object? sender, System.EventArgs e)
    {
        if (_subscribedVm is not null)
        {
            _subscribedVm.DeleteCompleted -= OnDeleteCompleted;
            _subscribedVm.PropertyChanged -= OnVmPropertyChanged;
            _subscribedVm = null;
        }
        if (DataContext is MediaDetailViewModel vm)
        {
            vm.DeleteCompleted += OnDeleteCompleted;
            vm.PropertyChanged += OnVmPropertyChanged;
            // 标记为独立窗模式——让 UserControl 内的图钉等元素可见
            vm.Mode = MediaDetailMode.IndependentWindow;
            vm.CanLeave = CanLeaveAsync;
            // 初始同步：Window 当前 Topmost → VM
            vm.IsTopmost = Topmost;
            _subscribedVm = vm;
        }
    }

    /// <summary>VM.IsTopmost 变化 → Window.Topmost</summary>
    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MediaDetailViewModel.IsTopmost) && _subscribedVm is not null)
        {
            if (Topmost != _subscribedVm.IsTopmost)
                Topmost = _subscribedVm.IsTopmost;
        }
    }

    /// <summary>Window.Topmost 变化 → VM.IsTopmost（避免循环：仅在值真的不同时写）</summary>
    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == TopmostProperty && _subscribedVm is not null)
        {
            if (_subscribedVm.IsTopmost != Topmost)
                _subscribedVm.IsTopmost = Topmost;
        }
    }

    private void OnDeleteCompleted(object? sender, System.EventArgs e)
    {
        // 切回 UI 线程关窗（VM 的 Save/Delete 走 RelayCommand 已经在 UI 线程，但 InvokeAsync 兜底）
        Avalonia.Threading.Dispatcher.UIThread.Post(CloseNow);
    }

    /// <summary>
    /// ←/→ 翻图。等焦点所在的控件用完再轮到这里，编辑时左右键才能移动光标。写成窗口的 KeyBindings 不行，它排在控件前面。
    /// </summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || e.KeyModifiers != KeyModifiers.None || e.Source is TextBox || this.HasOpenDialog()) return;
        var turn = e.Key switch
        {
            Key.Left => _subscribedVm?.PrevPictureCommand,
            Key.Right => _subscribedVm?.NextPictureCommand,
            _ => null
        };
        if (turn?.CanExecute(null) != true) return;
        turn.Execute(null);
        e.Handled = true;
    }

    private bool _discard;
    private bool _asking;

    internal MediaDetailViewModel? Page => _subscribedVm;
    internal string? UnsavedChanges => _subscribedVm?.UnsavedChanges;
    internal Task? Saving => _subscribedVm?.Saving;

    /// <summary>直接关闭，不询问没保存的修改。</summary>
    internal void CloseNow()
    {
        _discard = true;
        Close();
    }

    protected override async void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        // 退出程序时由退出流程统一询问，见 WindowManager.CanExitAsync。
        if (e.Cancel || _discard || e.CloseReason != WindowCloseReason.WindowClosing || (Saving == null && UnsavedChanges == null)) return;
        e.Cancel = true;
        try
        {
            if (await CanLeaveAsync()) CloseNow();
        }
        catch (System.Exception ex)
        {
            Serilog.Log.Error(ex, "关闭详情窗口前的询问失败");
        }
    }

    /// <summary>
    /// 关闭窗口、换成另一部作品都会丢掉草稿，由同一处判断。正在保存时先等它写完，没有保存成功时内容还在，照样询问。
    /// 正在等或者正在问的时候又点了别的，以正在进行的这次为准。
    /// </summary>
    private async Task<bool> CanLeaveAsync()
    {
        if (_asking) return false;
        _asking = true;
        try
        {
            if (Saving is { } saving) await saving;
            return UnsavedChanges is not { } title || await UnsavedChangesDialog.ConfirmAsync(this, [title]);
        }
        finally { _asking = false; }
    }

    /// <summary>Window 关闭时显式调 VM.OnLeaveAsync 让它取消 Singleton 服务订阅
    /// （NavigationService.CanGoBackChanged / DesktopPreferences.UseGlassBackgroundChanged）。
    /// 独立窗不走 NavigationService 流程，必须由本 host 主动通知否则 Singleton 累积 handler 引用 leak VM。</summary>
    protected override void OnClosed(System.EventArgs e)
    {
        if (_subscribedVm is not null)
        {
            try { _ = _subscribedVm.OnLeaveAsync(); }
            catch (System.Exception ex) { Serilog.Log.Warning(ex, "MediaDetailWindow.OnClosed: VM.OnLeaveAsync 失败"); }
        }
        base.OnClosed(e);
    }
}
