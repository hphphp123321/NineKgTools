using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using NineKgTools.Core.Services.Files;
using NineKgTools.Desktop.Services;

namespace NineKgTools.Desktop.ViewModels.Pages;

/// <summary>
/// 监视文件夹列表中每一行的 VM。包装路径 + MonitorService 实时状态。
/// 由 <see cref="SourcesViewModel"/> 在轮询时构造或更新。
/// </summary>
public partial class WatchFolderItemViewModel : ObservableObject
{
    public string Path { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    [NotifyPropertyChangedFor(nameof(StatusIcon))]
    [NotifyPropertyChangedFor(nameof(StatusBrush))]
    [NotifyPropertyChangedFor(nameof(StatsText))]
    private MonitorState _state = MonitorState.Pending;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatsText))]
    private int _processedCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatsText))]
    private int _failedCount;

    [ObservableProperty]
    private string? _startTimeText;

    public WatchFolderItemViewModel(string path)
    {
        Path = path;
    }

    public string FolderName
    {
        get
        {
            try { return System.IO.Path.GetFileName(Path.TrimEnd(System.IO.Path.DirectorySeparatorChar)); }
            catch { return Path; }
        }
    }

    /// <summary>现在读得到。断开的网络盘可能一直没有答复，在后台限时检查，见 <see cref="RefreshAsync"/>。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    [NotifyPropertyChangedFor(nameof(StatsText))]
    private bool _directoryExists;

    /// <summary>上次没能开始监听的原因。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    [NotifyPropertyChangedFor(nameof(StatsText))]
    private string? _problem;

    public string StatusText => State switch
    {
        MonitorState.Active => "监控中",
        MonitorState.Recovering => !DirectoryExists ? "读不到，等它恢复" : Problem != null ? "现在不能监听" : "正在重连并补扫",
        MonitorState.Stopped => "已停止",
        MonitorState.Missing => "读不到",
        _ => "等待启动",
    };

    public string StatusIcon => State switch
    {
        MonitorState.Active => "●",
        MonitorState.Recovering => "↻",
        MonitorState.Stopped => "○",
        MonitorState.Missing => "⚠",
        _ => "·",
    };

    public IBrush? StatusBrush
    {
        get
        {
            string key = State switch
            {
                MonitorState.Active => "SystemFillColorSuccessBrush",
                MonitorState.Missing => "SystemFillColorCriticalBrush",
                MonitorState.Stopped => "TextFillColorTertiaryBrush",
                _ => "SystemFillColorAttentionBrush",
            };
            // ResourceLookup 沿 Styles 链搜索，FluentAvalonia 主题 brush 才命中；
            // 旧的 Application.Current.Resources.TryGetResource 只搜 App 字典会 miss → 返回 null
            // → 状态徽文字 / 状态点变透明（"test 右边空灰框" bug）。见 CLAUDE.md §4.8。
            return ResourceLookup.Brush(key);
        }
    }

    public string StatsText
    {
        get
        {
            if (State == MonitorState.Recovering && !DirectoryExists) return "请检查 NAS 或硬盘有没有接上，恢复后自动继续，漏掉的会补扫";
            if (State == MonitorState.Recovering && Problem is { } problem) return $"{problem}（会自动重试）"; // 例如系统的监听数量到了上限
            if (State == MonitorState.Missing) return "请检查路径有没有改过，NAS 或硬盘有没有接上";
            if (ProcessedCount == 0 && FailedCount == 0)
                return State == MonitorState.Active ? "启动后尚未触发识别" : "暂无统计";
            return FailedCount == 0
                ? $"已处理 {ProcessedCount}"
                : $"已处理 {ProcessedCount} · 失败 {FailedCount}";
        }
    }

    private bool _refreshing;

    /// <summary>
    /// 用 MonitorService 的实时状态刷新本行。
    /// </summary>
    public async Task RefreshAsync(MonitorService monitor, StorageProbe storage)
    {
        if (_refreshing) return; // 每隔几秒刷新一次，断开时上一次可能还没有结果
        _refreshing = true;
        try { DirectoryExists = (await storage.ReadAsync(Path, () => System.IO.Directory.Exists(Path))).Value; }
        finally { _refreshing = false; }
        var stats = monitor.GetStatus(Path);
        State = stats switch
        {
            { IsRecovering: true } => MonitorState.Recovering,
            not null => MonitorState.Active,
            _ => DirectoryExists ? MonitorState.Stopped : MonitorState.Missing
        };
        Problem = stats?.Problem;
        ProcessedCount = stats?.ProcessedCount ?? 0;
        FailedCount = stats?.FailedCount ?? 0;
        StartTimeText = stats?.StartTime.ToLocalTime().ToString("HH:mm:ss");
    }
}

/// <summary>监视文件夹的 实时状态。</summary>
public enum MonitorState
{
    /// <summary>等待 MonitorService 启动监视——FilesService.StartProcessConfiguredFolders 还没跑到。</summary>
    Pending,

    /// <summary>FileSystemWatcher 已挂载，文件加入会自动识别。</summary>
    Active,

    Recovering,

    /// <summary>用户暂停或启动失败——配置在 yaml 里，但 MonitorService 没有该路径的 watcher。</summary>
    Stopped,

    /// <summary>配置存在但路径不存在——常见于盘符断开 / 文件夹被删。</summary>
    Missing,
}
