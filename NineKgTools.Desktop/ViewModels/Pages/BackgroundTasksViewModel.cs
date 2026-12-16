using System.Collections.ObjectModel;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hangfire;
using Hangfire.Storage;
using NineKgTools.Core.Models.Tasks;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Progress;
using NineKgTools.Core.Services.Tasks;
using NineKgTools.Desktop.Views.Dialogs;
using NineKgTools.Desktop.Views.Windows;
using Serilog;

namespace NineKgTools.Desktop.ViewModels.Pages;

public enum TaskStatusFilter { All, Running, Succeeded, Failed, Cancelled }

public partial class BackgroundTasksViewModel : PageViewModelBase
{
    private readonly TaskProgressService _progressService;
    private readonly UnifiedTaskService _taskService;
    private readonly Config _config;
    private readonly JobStorage _jobStorage;
    private DispatcherTimer? _refreshTimer;

    public override string Title => "任务";

    /// <summary>0=运行中 / 1=历史 / 2=定时</summary>
    [ObservableProperty]
    private int _selectedTabIndex;

    [ObservableProperty]
    private ObservableCollection<TaskItemViewModel> _items = new();

    /// <summary>"历史" Tab 的项（每次切到该 Tab 重新拉一次）</summary>
    [ObservableProperty]
    private ObservableCollection<HistoryItemViewModel> _historyItems = new();

    [ObservableProperty]
    private bool _showHistoryEmpty;

    /// <summary>"定时" Tab 的项（从 Config.Tasks.ScheduledTasks 读取）</summary>
    [ObservableProperty]
    private ObservableCollection<ScheduledItemViewModel> _scheduledItems = new();

    [ObservableProperty]
    private bool _showScheduledEmpty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFilterAll))]
    [NotifyPropertyChangedFor(nameof(IsFilterRunning))]
    [NotifyPropertyChangedFor(nameof(IsFilterSucceeded))]
    [NotifyPropertyChangedFor(nameof(IsFilterFailed))]
    [NotifyPropertyChangedFor(nameof(IsFilterCancelled))]
    private TaskStatusFilter _selectedFilter = TaskStatusFilter.All;

    [ObservableProperty]
    private int _allCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRunningTasks))]
    private int _runningCount;

    /// <summary>头部"N 个任务运行中" live chip 的可见性</summary>
    public bool HasRunningTasks => RunningCount > 0;

    [ObservableProperty]
    private int _succeededCount;

    [ObservableProperty]
    private int _failedCount;

    [ObservableProperty]
    private int _cancelledCount;

    [ObservableProperty]
    private bool _showEmpty = true;

    public bool IsFilterAll => SelectedFilter == TaskStatusFilter.All;
    public bool IsFilterRunning => SelectedFilter == TaskStatusFilter.Running;
    public bool IsFilterSucceeded => SelectedFilter == TaskStatusFilter.Succeeded;
    public bool IsFilterFailed => SelectedFilter == TaskStatusFilter.Failed;
    public bool IsFilterCancelled => SelectedFilter == TaskStatusFilter.Cancelled;

    public BackgroundTasksViewModel(
        TaskProgressService progressService,
        UnifiedTaskService taskService,
        Config config,
        JobStorage jobStorage)
    {
        _progressService = progressService;
        _taskService = taskService;
        _config = config;
        _jobStorage = jobStorage;
    }

    private static readonly TimeSpan PollActive = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan PollIdle = TimeSpan.FromMilliseconds(1500);

    public override Task OnEnterAsync()
    {
        Refresh();
        // 自适应轮询：有任务在跑用 500ms（够实时），空闲降到 1500ms 省 CPU
        // 注：定时器只刷新 Tab 0「运行中」；历史 / 定时 Tab 在切换时 lazy-load
        _refreshTimer = new DispatcherTimer { Interval = PollActive };
        _refreshTimer.Tick += (_, _) =>
        {
            if (SelectedTabIndex == 0) Refresh();

            // RunningCount 在 Refresh 内更新；据此调轮询频率（设 Interval 会重启计时器，仅在变化时设）
            var desired = RunningCount > 0 ? PollActive : PollIdle;
            if (_refreshTimer is not null && _refreshTimer.Interval != desired)
                _refreshTimer.Interval = desired;
        };
        _refreshTimer.Start();
        return Task.CompletedTask;
    }

    /// <summary>Tab 切换时按需加载——历史 + 定时不需要轮询，每次切换刷新一次</summary>
    partial void OnSelectedTabIndexChanged(int value)
    {
        switch (value)
        {
            case 0:
                // 切回运行中：立即刷新一次 + 恢复 500ms，避免从空闲 1500ms 进来时首屏滞后
                Refresh();
                if (_refreshTimer is not null) _refreshTimer.Interval = PollActive;
                break;
            case 1:
                LoadHistory();
                break;
            case 2:
                LoadScheduled();
                break;
        }
    }

    private void LoadHistory()
    {
        try
        {
            var history = _taskService.GetExecutionHistory()
                .Select(h => new HistoryItemViewModel(h))
                .ToList();
            HistoryItems = new ObservableCollection<HistoryItemViewModel>(history);
            ShowHistoryEmpty = history.Count == 0;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "BackgroundTasks LoadHistory 失败");
        }
    }

    private void LoadScheduled()
    {
        try
        {
            // Hangfire 自己按 cron + 时区算出的下次/上次执行时间（仅 enabled 且注册了 RecurringJob 的有）
            // recurring job 的 id = config.Name（见 UnifiedTaskService.RegisterScheduledTask）
            var recurring = new Dictionary<string, RecurringJobDto>(StringComparer.Ordinal);
            try
            {
                using var conn = _jobStorage.GetConnection();
                foreach (var dto in conn.GetRecurringJobs())
                    recurring[dto.Id] = dto;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "读取 Hangfire recurring jobs 失败，下次执行时间回退到 cron 描述");
            }

            var scheduled = _config.Tasks?.ScheduledTasks?
                .Select(c =>
                {
                    recurring.TryGetValue(c.Name, out var dto);
                    return new ScheduledItemViewModel(c, dto?.NextExecution, dto?.LastExecution);
                })
                .ToList() ?? new List<ScheduledItemViewModel>();
            ScheduledItems = new ObservableCollection<ScheduledItemViewModel>(scheduled);
            ShowScheduledEmpty = scheduled.Count == 0;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "BackgroundTasks LoadScheduled 失败");
        }
    }

    /// <summary>
    /// 手动触发定时任务（"立即执行"）——不等下次 cron。
    /// 在后台线程跑（ExecuteScheduledTaskAsync 内部用工厂自建 DI 作用域，线程安全），
    /// 任务进度会出现在"运行中" Tab；完成后刷新定时列表更新上次/下次执行时间。
    /// </summary>
    [RelayCommand]
    private async Task TriggerScheduledAsync(ScheduledItemViewModel? item)
    {
        if (item is null || item.IsTriggering || !item.CanTrigger) return;

        item.IsTriggering = true;
        try
        {
            await Task.Run(() => _taskService.ExecuteScheduledTaskAsync(item.Type, CancellationToken.None));
            // 刷新"上次执行""下次执行"
            if (SelectedTabIndex == 2) LoadScheduled();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "手动触发定时任务失败：{Type}", item.Type);
        }
        finally
        {
            item.IsTriggering = false;
        }
    }

    public override Task OnResumeAsync() => OnEnterAsync();

    public override Task OnLeaveAsync()
    {
        _refreshTimer?.Stop();
        _refreshTimer = null;
        return Task.CompletedTask;
    }

    [RelayCommand]
    private void SelectFilter(string? filter)
    {
        if (string.IsNullOrEmpty(filter)) return;
        if (Enum.TryParse<TaskStatusFilter>(filter, ignoreCase: true, out var f))
        {
            SelectedFilter = f;
            Refresh();
        }
    }

    [RelayCommand]
    private async Task CancelTaskAsync(TaskItemViewModel? item)
    {
        if (item is null) return;
        try
        {
            await _taskService.CancelByIdAsync(item.TaskId);
            Refresh();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "取消任务失败：{Id}", item.TaskId);
        }
    }

    [RelayCommand]
    private void OpenDiagnostics(TaskItemViewModel? item)
    {
        if (item is null) return;

        // 优先取 live 上挂的诊断（运行中 + 刚完成都在）
        var diagnostics = item.Progress.IdentificationDiagnostics;

        // live 没有就回退到执行历史（如果用户已经 ClearCompleted 过、TaskProgress 被清掉的情况）
        if (diagnostics is null)
        {
            var history = _taskService.GetExecutionHistory()
                .FirstOrDefault(h => h.TaskId == item.TaskId);
            diagnostics = history?.GetIdentificationDiagnostics();
        }

        try
        {
            var window = new TaskDiagnosticsWindow(diagnostics, item.DisplayName);

            // 找到主窗当 Owner，保证 z-order + 居中
            if (Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime lifetime
                && lifetime.MainWindow is not null)
            {
                window.Show(lifetime.MainWindow);
            }
            else
            {
                window.Show();
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "打开识别诊断窗口失败：{Id}", item.TaskId);
        }
    }

    /// <summary>由运行中行 / 历史行的"详情"按钮触发。dialog 内部按 history > progress 优先级聚合。</summary>
    [RelayCommand]
    private async Task OpenTaskDetailsAsync(string? taskId)
    {
        if (string.IsNullOrEmpty(taskId)) return;
        try
        {
            await TaskDetailsDialog.ShowAsync(taskId, _progressService, _taskService);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "打开任务详情失败：{Id}", taskId);
        }
    }

    [RelayCommand]
    private void ClearCompleted()
    {
        // 清理 1 分钟前完成的任务（保留最近的让用户能看到刚完成的状态）
        try
        {
            _progressService.CleanupCompletedTasks(TimeSpan.FromMinutes(1));
            Refresh();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "清理已完成任务失败");
        }
    }

    /// <summary>差量更新：相同 taskId 的项就地刷新，新增则插入，消失则移除</summary>
    private void Refresh()
    {
        try
        {
            var allTasks = _progressService.GetAllRootTasks().ToList();

            // 各分类计数（基于全集，不受过滤影响）
            AllCount = allTasks.Count;
            RunningCount = allTasks.Count(t => t.Status is TaskExecutionStatus.Running
                or TaskExecutionStatus.Pending
                or TaskExecutionStatus.Retrying);
            SucceededCount = allTasks.Count(t => t.Status == TaskExecutionStatus.Succeeded);
            FailedCount = allTasks.Count(t => t.Status is TaskExecutionStatus.Failed
                or TaskExecutionStatus.Timeout);
            CancelledCount = allTasks.Count(t => t.Status == TaskExecutionStatus.Cancelled);

            // 应用 filter
            var filtered = SelectedFilter switch
            {
                TaskStatusFilter.Running => allTasks.Where(t => t.Status is TaskExecutionStatus.Running
                    or TaskExecutionStatus.Pending
                    or TaskExecutionStatus.Retrying),
                TaskStatusFilter.Succeeded => allTasks.Where(t => t.Status == TaskExecutionStatus.Succeeded),
                TaskStatusFilter.Failed => allTasks.Where(t => t.Status is TaskExecutionStatus.Failed
                    or TaskExecutionStatus.Timeout),
                TaskStatusFilter.Cancelled => allTasks.Where(t => t.Status == TaskExecutionStatus.Cancelled),
                _ => allTasks,
            };

            // 排序：运行中 / 排队 → 完成 → 失败 → 取消（同状态按 StartTime 倒序）
            var sorted = filtered
                .OrderBy(t => StatusOrder(t.Status))
                .ThenByDescending(t => t.StartTime ?? DateTime.MinValue)
                .ToList();

            // 差量更新 Items
            var freshIds = sorted.Select(t => t.TaskId).ToHashSet();

            // 1. 移除消失的
            for (int i = Items.Count - 1; i >= 0; i--)
            {
                if (!freshIds.Contains(Items[i].TaskId)) Items.RemoveAt(i);
            }

            // 2. 更新 + 按目标顺序插入新项
            for (int i = 0; i < sorted.Count; i++)
            {
                var fresh = sorted[i];
                var existingIdx = -1;
                for (int j = 0; j < Items.Count; j++)
                {
                    if (Items[j].TaskId == fresh.TaskId) { existingIdx = j; break; }
                }

                if (existingIdx == -1)
                {
                    Items.Insert(i, new TaskItemViewModel(fresh));
                }
                else
                {
                    if (existingIdx != i) Items.Move(existingIdx, i);
                    // 脏检查：只刷新进度真正变化的行（完成态行每 tick 跳过 binding 重算）
                    Items[i].NotifyIfChanged();
                }
            }

            ShowEmpty = Items.Count == 0;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "BackgroundTasks Refresh 失败");
        }
    }

    private static int StatusOrder(TaskExecutionStatus s) => s switch
    {
        TaskExecutionStatus.Running or TaskExecutionStatus.Retrying => 0,
        TaskExecutionStatus.Pending => 1,
        TaskExecutionStatus.Succeeded => 2,
        TaskExecutionStatus.Failed or TaskExecutionStatus.Timeout => 3,
        TaskExecutionStatus.Cancelled or TaskExecutionStatus.Skipped => 4,
        _ => 5
    };
}
