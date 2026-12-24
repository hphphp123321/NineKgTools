using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Serilog;

namespace NineKgTools.Desktop.Services;

/// <summary>在 UI 线程协调交互式写入与退出。等待时保留窗口、调度器及依赖注入容器。</summary>
public sealed class DesktopShutdown
{
    private int _saving;
    private bool _exiting;
    private TaskCompletionSource<bool>? _drained;
    private IClassicDesktopStyleApplicationLifetime? _lifetime;

    /// <summary>退出前先问的问题。可以退出时返回用户同意不要的那些，见 <see cref="FindUnsaved"/>，返回空时留在应用里。</summary>
    internal Func<Task<string[]?>> ConfirmExit { get; set; } = () => Task.FromResult<string[]?>([]);

    /// <summary>
    /// 每一处还没有保存的内容，内容不变就一直一样。正在保存的也算，但不会和 <see cref="ConfirmExit"/> 返回的一样。马上就有答案，不能弹出对话框。
    /// </summary>
    internal Func<string[]> FindUnsaved { get; set; } = () => [];

    /// <summary>用户改过几次设置。开始写之后变了，就是又改过，还要再写。</summary>
    internal Func<int> CountSettings { get; set; } = () => 0;

    /// <summary>决定退出之后、真正退出之前要写好的设置。返回 false 时是用户改的没能写进去。</summary>
    internal Func<Task<bool>> BeforeExit { get; set; } = () => Task.FromResult(true);

    /// <summary>退出时最多等设置写多久。数据目录所在的存储可能一直没有答复。</summary>
    internal TimeSpan WriteLimit { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>设置还是写不进去，问用户要不要放弃它们、照样退出。返回 false 时留在应用里。</summary>
    internal Func<Task<bool>> ConfirmLosingSettings { get; set; } = () => Task.FromResult(false);

    internal void Attach(IClassicDesktopStyleApplicationLifetime lifetime)
    {
        _lifetime = lifetime;
        lifetime.ShutdownRequested += (_, e) =>
        {
            if (e.Cancel || !_exiting && _saving == 0 && FindUnsaved().Length == 0 && TryWriteSettings()) return;
            e.Cancel = true;
            RequestExit();
        };
    }

    /// <summary>注销、关机或者 macOS 的退出菜单。没有什么要问的就不取消它，只把刚改过的设置写完，平时马上就写好了。</summary>
    /// <returns>false 表示写不进去，或者还没有结果，要取消这一次，走平常的退出。</returns>
    private bool TryWriteSettings()
    {
        var write = Task.Run(BeforeExit);
        return write.Wait(TimeSpan.FromSeconds(2)) && write.Result;
    }

    /// <returns>false 表示写不进去。等不到结果的也一样，由用户决定还要不要等。</returns>
    private async Task<bool> WriteSettingsAsync()
    {
        var write = BeforeExit();
        return await Task.WhenAny(write, Task.Delay(WriteLimit)) == write && await write;
    }

    public async void RequestExit()
    {
        if (_lifetime is not { } lifetime) return;
        try { await ExitAsync(() => lifetime.Shutdown()); }
        catch (Exception ex) { Log.Error(ex, "退出桌面应用失败"); }
    }

    /// <summary>
    /// 先等正在进行的写入，再问没保存的修改，写好剩下的设置，然后执行 <paramref name="exit"/>。所有退出都经过这里，包括安装更新之后的重启。
    /// 作品写好之后还要更新搜索索引，可能要等几十秒，窗口这时照常可用。所以等完了再问，期间接着改的、又保存的才都不会丢。
    /// 询问框只挡着一个窗口，问完之后写设置也要等，这时又改的没有问到，要重新来过。
    /// </summary>
    /// <returns>是否已经退出。用户选择留下、写入没有成功，或者已经有一次退出在进行时为 false。</returns>
    internal async Task<bool> ExitAsync(Action exit)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (_exiting) return false;
        _exiting = true;
        try
        {
            string[]? agreed = null;
            while (true)
            {
                if (!await WaitForSavesAsync()) return false;
                // 重新来过时，同意过不要的没有再动过，就不用再问一遍
                if ((agreed == null || FindUnsaved().Except(agreed).Any()) && (agreed = await ConfirmExit()) == null) return false;
                var settings = CountSettings();
                if (!await WriteSettingsAsync() && !await ConfirmLosingSettings()) return false;
                // 脱离 Closing / ShutdownRequested 的调用栈，先让保存命令处理返回结果。
                if (await Dispatcher.UIThread.InvokeAsync(() => TryExit(agreed, settings), DispatcherPriority.Background)) return true;
            }
        }
        finally { _exiting = false; }

        bool TryExit(string[] agreed, int settings)
        {
            if (_saving > 0 || CountSettings() != settings || FindUnsaved().Except(agreed).Any()) return false;
            exit();
            return true;
        }
    }

    /// <returns>没有写入在进行，或者都写成了。</returns>
    private async Task<bool> WaitForSavesAsync()
    {
        if (_saving == 0) return true;
        _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try { return await _drained.Task; }
        finally { _drained = null; }
    }

    internal async Task<T> SaveAsync<T>(Func<Task<T>> save, Func<T, bool>? succeeded = null)
    {
        Dispatcher.UIThread.VerifyAccess();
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
}
