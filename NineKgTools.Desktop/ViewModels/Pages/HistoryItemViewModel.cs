using NineKgTools.Core.Models.Tasks;
using Avalonia.Media;
using NineKgTools.Core.Services.Tasks;
using NineKgTools.Desktop.Services;

namespace NineKgTools.Desktop.ViewModels.Pages;

/// <summary>
/// BackgroundTasksPage "历史" Tab 的行 VM——纯只读包装 TaskExecutionInfo。
/// 字段格式化为可绑定的 string，AXAML 直接显示，不需要 converter。
/// </summary>
public sealed class HistoryItemViewModel
{
    public HistoryItemViewModel(TaskExecutionInfo info)
    {
        TaskId = info.TaskId;
        TaskName = info.TaskName;
        TaskTypeText = info.TaskType.ToString();
        Success = info.Success;
        Failed = info.Status == TaskExecutionStatus.Failed;
        var cancelled = info.Status == TaskExecutionStatus.Cancelled;
        StatusIcon = cancelled ? "⊘" : info.Success ? "✓" : "✕";
        StatusText = cancelled ? "已取消" : info.Success ? "成功" : "失败";

        StartTimeText = info.StartTime.ToString("yyyy-MM-dd HH:mm:ss");
        DurationText = FormatDuration(info.Duration);

        ProcessedItems = info.ProcessedItems;
        FailedItems = info.FailedItems;
        StatsText = info.ProcessedItems + info.FailedItems + info.CancelledItems > 0
            ? $"{info.ProcessedItems} 成功 / {info.FailedItems} 失败 / {info.CancelledItems} 取消"
            : "—";

        Message = info.Message ?? "";
        SourcePath = info.SourcePath ?? "";
        HasSourcePath = !string.IsNullOrEmpty(SourcePath);

        StatusBrush = ResourceLookup.Brush(cancelled ? "TextFillColorTertiaryBrush" : info.Success
            ? "SystemFillColorSuccessBrush"
            : "SystemFillColorCriticalBrush");
        StatusIconData = ResourceLookup.Geometry(cancelled ? "IconCancel" : info.Success ? "IconCheck" : "IconClose");
    }

    public string TaskId { get; }
    public string TaskName { get; }
    public string TaskTypeText { get; }
    public bool Success { get; }
    public bool Failed { get; }
    public string StatusIcon { get; }
    public string StatusText { get; }
    public IBrush? StatusBrush { get; }
    public Geometry? StatusIconData { get; }

    public string StartTimeText { get; }
    public string DurationText { get; }

    public int ProcessedItems { get; }
    public int FailedItems { get; }
    public string StatsText { get; }

    public string Message { get; }
    public string SourcePath { get; }
    public bool HasSourcePath { get; }

    private static string FormatDuration(TimeSpan d)
    {
        if (d.TotalSeconds < 1) return $"{d.TotalMilliseconds:F0} ms";
        if (d.TotalMinutes < 1) return $"{d.TotalSeconds:F1} s";
        if (d.TotalHours < 1) return $"{d.Minutes}m {d.Seconds}s";
        return $"{(int)d.TotalHours}h {d.Minutes}m";
    }

}
