using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using NineKgTools.Core.Services.Configs;
using Serilog;

namespace NineKgTools.Desktop.Services;

/// <summary>
/// 没有保存按钮的设置：改动马上生效，停手半秒之后写进文件。从改动开始就算正在保存，这时退出程序会先等它写完。
/// 整个应用共用一份。写不进去的改动只在内存里，离开页面再回来还要说明；后来从别处一起写好了，就不再提，也不再拦着退出。
/// </summary>
public sealed partial class AutoSave : ObservableObject
{
    private readonly DesktopShutdown _shutdown;
    private readonly ConfigStore _store;
    private readonly DesktopPreferences _preferences;
    private volatile bool _isConfigBehind; // 配置里有改动没能写进文件
    private int _writes; // 正在写配置的，和排在后面等着写的
    private int _requests;

    /// <summary>有改动没能写进文件时的说明。</summary>
    [ObservableProperty] private string? _problem;

    public AutoSave(DesktopShutdown shutdown, ConfigStore store, DesktopPreferences preferences)
    {
        (_shutdown, _store, _preferences) = (shutdown, store, preferences);
        store.Saved += () => // 别处写配置时，内存里的改动都会一起写进去。还有排在后面的，要等它写完，刚写好的里面没有它的改动
        {
            if (Volatile.Read(ref _writes) == 0) NoteConfig(isBehind: false);
        };
        preferences.Written += Refresh;
        Refresh();
    }

    /// <summary>配置改过了。在 UI 线程上调用。</summary>
    /// <param name="report">写好时收到说明。没有写好时收到空，原因在 <see cref="Problem"/>。</param>
    public void Request(Action<string?> report)
    {
        var request = ++_requests;
        _ = _shutdown.SaveAsync(async () =>
        {
            await Task.Delay(500);
            if (request != _requests) return true; // 又改过了，由后面那一次来写
            // 配置目录所在的存储可能一直没有答复，退出时不能一直等着这一次。之后又写成了的话，会收到 Saved
            var write = WriteConfigAsync();
            var isWritten = await Task.WhenAny(write, Task.Delay(_shutdown.WriteLimit)) == write && await write;
            if (!write.IsCompleted) NoteConfig(isBehind: true);
            report(isWritten ? Saved : null);
            return true; // 没有写成的，退出之前会再写一次
        });
    }

    /// <summary>用户检查过之后，把没有写成的再写一次。</summary>
    public async Task SaveAgainAsync(Action<string?> report) => report(await FlushAsync() ? Saved : null);

    /// <summary>没有写成的、还没有来得及写的马上写。退出之前调用。</summary>
    /// <returns>false 表示用户改的没能写进去。</returns>
    internal async Task<bool> FlushAsync()
    {
        var saved = await _preferences.FlushAsync();
        return (!_isConfigBehind || await WriteConfigAsync()) && saved;
    }

    /// <returns>现在有什么没能写进去，都写好了时为空。</returns>
    internal string? FindProblem() => _isConfigBehind ? ConfigStore.NotSaved : _preferences.HasUnsavedChoices ? DesktopPreferences.NotSaved : null;

    private static string Saved => $"已保存 · {DateTime.Now:HH:mm:ss}";

    private async Task<bool> WriteConfigAsync()
    {
        Interlocked.Increment(ref _writes);
        var isWritten = false;
        try
        {
            await _store.SaveAsync();
            isWritten = true;
        }
        catch (Exception ex) { Log.Error(ex, "自动保存设置失败"); }
        if (Interlocked.Decrement(ref _writes) == 0 || !isWritten) NoteConfig(isBehind: !isWritten);
        return isWritten;
    }

    private void NoteConfig(bool isBehind)
    {
        _isConfigBehind = isBehind;
        Refresh();
    }

    // 不一定在 UI 线程上。系统要求退出时，UI 线程正等着写完，所以只通知它，不等它
    private void Refresh() => Dispatcher.UIThread.Post(() => Problem = FindProblem() is { } problem ? $"没有保存：{problem}" : null);
}
