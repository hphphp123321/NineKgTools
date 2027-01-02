using Microsoft.AspNetCore.Components;
using MudBlazor;
using NineKgTools.Components.Medias;
using NineKgTools.Components.Tasks;
using NineKgTools.Core.Models.Tasks;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Tasks;
using Serilog;

namespace NineKgTools.Pages.Tasks;

public partial class TaskExecutionHistoryPage : ComponentBase, IDisposable
{
    [Inject] private IdentificationDialogService IdentificationDialogs { get; set; } = null!;
    [Inject] private UnifiedTaskService TaskService { get; set; } = null!;
    [Inject] private IDialogService DialogService { get; set; } = null!;
    [Inject] private ISnackbar Snackbar { get; set; } = null!;
    [Inject] private StorageProbe Storage { get; set; } = null!;

    private List<TaskExecutionInfo> _allHistory = new();
    private List<TaskExecutionInfo> _filteredHistory = new();

    // 筛选条件
    private string _searchText = "";
    private TaskExecutionStatus? _statusFilter;
    private TaskType? _searchTaskType;

    private System.Threading.Timer? _refreshTimer;
    private bool _isDisposed;

    protected override async Task OnInitializedAsync()
    {
        await LoadHistoryAsync();

        // 定时刷新（每10秒一次）
        _refreshTimer = new System.Threading.Timer(OnTimerCallback, null,
            TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
    }

    private async void OnTimerCallback(object? state)
    {
        if (_isDisposed) return;

        try
        {
            await InvokeAsync(async () =>
            {
                await LoadHistoryAsync();
                StateHasChanged();
            });
        }
        catch (ObjectDisposedException)
        {
            // 组件已释放，忽略
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "定时刷新执行历史数据时出错");
        }
    }

    private Task LoadHistoryAsync()
    {
        try
        {
            _allHistory = TaskService.GetExecutionHistory().ToList();
            ApplyFilters();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "加载执行历史失败");
            Snackbar.Add("加载执行历史失败", Severity.Error);
        }

        return Task.CompletedTask;
    }

    private void ApplyFilters()
    {
        var query = _allHistory.AsEnumerable();

        if (!string.IsNullOrWhiteSpace(_searchText))
            query = query.Where(x => x.TaskName.Contains(_searchText, StringComparison.OrdinalIgnoreCase));

        if (_statusFilter.HasValue)
            query = query.Where(x => x.Status == _statusFilter.Value);

        if (_searchTaskType.HasValue)
            query = query.Where(x => x.TaskType == _searchTaskType.Value);

        _filteredHistory = query.OrderByDescending(x => x.StartTime).ToList();
    }

    private void ResetFilters()
    {
        _searchText = "";
        _statusFilter = null;
        _searchTaskType = null;
        ApplyFilters();
    }

    private async Task RefreshAsync()
    {
        await LoadHistoryAsync();
        Snackbar.Add("刷新成功", Severity.Success);
    }

    private async Task ShowHistoryDetailsAsync(TaskExecutionInfo info)
    {
        var parameters = new DialogParameters { ["ExecutionInfo"] = info };
        var options = new DialogOptions
        {
            MaxWidth = MaxWidth.Large,
            FullWidth = true,
            CloseButton = true,
            CloseOnEscapeKey = true,
            Position = DialogPosition.Center
        };

        await DialogService.ShowAsync<TaskHistoryDetailsDialog>("任务执行详情", parameters, options);
    }

    /// <summary>
    /// 判断是否可以重新识别
    /// </summary>
    private bool CanRetryIdentification(TaskExecutionInfo info)
    {
        // 只有失败的单文件识别任务且有源路径才能重新识别
        return info.Status == TaskExecutionStatus.Failed &&
               info.TaskType == TaskType.SingleSourceIdentification &&
               !string.IsNullOrEmpty(info.SourcePath);
    }

    /// <summary>
    /// 处理重新手动识别
    /// </summary>
    private async Task HandleRetryIdentificationAsync(TaskExecutionInfo info)
    {
        if (string.IsNullOrEmpty(info.SourcePath))
        {
            Snackbar.Add("无法获取源路径，请从媒体源页面重新识别", Severity.Error);
            return;
        }

        // 检查路径是否存在。断开的网络盘可能一直没有答复，不能停住整个页面
        var (answered, exists) = await Storage.ReadAsync(info.SourcePath, () => Path.Exists(info.SourcePath), patient: true);
        if (!answered)
        {
            Snackbar.Add($"没有开始识别：{StorageProbe.NoAnswer}。", Severity.Error);
            return;
        }
        if (!exists)
        {
            Log.Warning("源路径不存在: {Path}", info.SourcePath);
            Snackbar.Add("源路径不存在，可能已被移动或删除", Severity.Error);
            return;
        }

        await IdentificationDialogs.IdentifyAsync(info.SourcePath);
    }

    public void Dispose()
    {
        _isDisposed = true;
        _refreshTimer?.Dispose();
    }
}
