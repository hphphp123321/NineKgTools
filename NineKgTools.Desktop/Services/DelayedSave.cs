namespace NineKgTools.Desktop.Services;

/// <summary>没有保存按钮的设置：停手半秒之后写盘。从改动开始就算正在保存，这时退出程序会先等它写完。</summary>
/// <param name="save">写盘，自己处理并说明失败。</param>
internal sealed class DelayedSave(DesktopShutdown shutdown, Func<Task> save)
{
    private int _requests;

    /// <summary>在 UI 线程上调用。</summary>
    public void Request()
    {
        var request = ++_requests;
        _ = shutdown.SaveAsync(async () =>
        {
            await Task.Delay(500);
            if (request == _requests) await save(); // 又改过的话，由后面那一次来写
            return true;
        });
    }
}
