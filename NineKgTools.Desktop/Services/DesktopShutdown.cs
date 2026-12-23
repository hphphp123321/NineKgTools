using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Serilog;

namespace NineKgTools.Desktop.Services;

/// <summary>在 UI 线程协调交互式写入与退出。等待时保留窗口、调度器及依赖注入容器。</summary>
public sealed class DesktopShutdown
{
    private int _saving;
    private bool _exitRequested;
    private TaskCompletionSource<bool>? _drained;
    private IClassicDesktopStyleApplicationLifetime? _lifetime;
    private bool _asking;

    /// <summary>退出前先问的问题，返回 false 时留在应用里。</summary>
    internal Func<Task<bool>> ConfirmExit { get; set; } = () => Task.FromResult(true);

    internal void Attach(IClassicDesktopStyleApplicationLifetime lifetime)
    {
        _lifetime = lifetime;
        lifetime.ShutdownRequested += (_, e) =>
        {
            if (_saving == 0 || e.Cancel) return;
            e.Cancel = true;
            RequestExit();
        };
    }

    public async void RequestExit()
    {
        if (_lifetime is not { } lifetime) return;
        try { await ExitAsync(() => lifetime.Shutdown()); }
        catch (Exception ex) { Log.Error(ex, "退出桌面应用失败"); }
    }

    /// <summary>先问没保存的修改，再等正在进行的写入，然后执行 <paramref name="exit"/>。所有退出都经过这里，包括安装更新之后的重启。</summary>
    /// <returns>是否已经退出。用户选择留下、写入没有成功，或者已经有一次退出在进行时为 false。</returns>
    internal async Task<bool> ExitAsync(Action exit)
    {
        if (_asking) return false;
        _asking = true;
        try { return await ConfirmExit() && await TryExitAsync(exit); }
        finally { _asking = false; }
    }

    internal async Task<T> SaveAsync<T>(Func<Task<T>> save, Func<T, bool>? succeeded = null)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (_exitRequested) throw new InvalidOperationException("应用正在退出，未开始新的保存。");
        _saving++;
        var completed = false;
        try
        {
            var result = await save();
            completed = succeeded?.Invoke(result) ?? true;
            return result;
        }
        finally
        {
            _saving--;
            // 失败要留在界面展示错误，用户修正后可重新保存、退出。
            if (!completed) _drained?.TrySetResult(false);
            else if (_saving == 0) _drained?.TrySetResult(true);
        }
    }

    internal async Task<bool> TryExitAsync(Action exit)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (_exitRequested) return false;
        _exitRequested = true;
        try
        {
            if (_saving > 0)
            {
                _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
                if (!await _drained.Task)
                {
                    _exitRequested = false;
                    return false;
                }
            }
            // 脱离 Closing / ShutdownRequested 的调用栈，先让保存命令处理返回结果。
            await Dispatcher.UIThread.InvokeAsync(exit, DispatcherPriority.Background);
            return true;
        }
        catch
        {
            _exitRequested = false;
            throw;
        }
        finally { _drained = null; }
    }
}
