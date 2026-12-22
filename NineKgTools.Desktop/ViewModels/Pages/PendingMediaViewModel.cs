using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Progress;
using NineKgTools.Core.Services.Source;
using NineKgTools.Desktop.Services;
using NineKgTools.Desktop.Views.Dialogs;
using Serilog;

namespace NineKgTools.Desktop.ViewModels.Pages;

public partial class PendingMediaViewModel : PageViewModelBase
{
    private readonly PendingBatchService _batches;
    private readonly ScopedOperation<SourceService> _sourceService;
    private readonly ScopedOperation<PendingIdentificationService> _pendingService;
    private readonly DesktopMediaWriter _writer;
    private readonly IdentificationFlowService _identificationFlow;
    private readonly ManualAddMediaHelper _manualAdd;
    private readonly TaskProgressService _progress;
    private readonly NavigationService _navigation;

    // 后台还在进行的识别。识别完的作品会离开列表，没识别成的会补上原因，所以跟着刷新。
    private IdentificationActivity _loadedAt;
    private DateTime _lastLoad;
    private DispatcherTimer? _activityTimer;
    private readonly HashSet<int> _retrying = [];

    public override string Title => "待处理";

    /// <summary>还有识别在进行时的说明，没有时为空。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdentifying))]
    [NotifyPropertyChangedFor(nameof(IdentifyEmptyTitle))]
    [NotifyPropertyChangedFor(nameof(IdentifyEmptyText))]
    private string? _activityText;
    public bool IsIdentifying => ActivityText != null;

    /// <summary>因为站点没能答复而没识别成、也还没有重新排队的来源。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOutage))]
    [NotifyPropertyChangedFor(nameof(OutageTitle))]
    [NotifyPropertyChangedFor(nameof(OutageText))]
    private IReadOnlyList<PendingMediaItemViewModel> _outages = [];
    public bool HasOutage => Outages.Count > 0;
    public string OutageTitle => $"{Outages.Count} 个作品没能识别";
    public string OutageText =>
        SiteFailure.Describe(Outages.SelectMany(row => row.Source.SiteFailures!)) + "解决后点“全部重试”，下次启动时也会自动再试。";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IdentifyEmptyTitle))]
    [NotifyPropertyChangedFor(nameof(IdentifyEmptyText))]
    private bool _nothingImported;
    public string IdentifyEmptyTitle => IsIdentifying ? "还在识别" : NothingImported ? "还没有导入过作品" : "没有待识别的媒体源";
    public string IdentifyEmptyText => IsIdentifying ? "没识别成的和需要你确认的会出现在这里。"
        : NothingImported ? "先到媒体源页面添加文件夹。没识别成的作品会留在这里，并写明原因。" : "扫描到的作品都有识别结果了。";

    [ObservableProperty]
    private ObservableCollection<PendingMediaItemViewModel> _pendingIdentifyItems = new();

    [ObservableProperty]
    private ObservableCollection<PendingMediaItemViewModel> _pendingDatabaseItems = new();

    [ObservableProperty]
    private int _pendingIdentifyCount;

    [ObservableProperty]
    private int _pendingDatabaseCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasIssues))]
    private IReadOnlyList<SourceIssue> _issues = [];
    public bool HasIssues => Issues.Count > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBatchResult))]
    private PendingBatchResult? _lastBatch;
    public bool HasBatchResult => LastBatch != null;

    [ObservableProperty]
    private bool _reportExpanded;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    [NotifyPropertyChangedFor(nameof(SelectAllLabel))]
    private int _selectedCount;
    public bool HasSelection => SelectedCount > 0;
    public bool ShowBatchActions => CurrentItems.Count > 0;
    public string SelectAllLabel => SelectedCount == CurrentItems.Count ? "取消全选" : "全选";
    public string PrimaryAction => SelectedTabIndex == 0 ? "加入识别队列" : "批量入库";
    public string SecondaryAction => SelectedTabIndex == 0 ? "移除来源" : "批量丢弃";

    private IReadOnlyList<PendingMediaItemViewModel> CurrentItems => SelectedTabIndex switch
    {
        0 => PendingIdentifyItems,
        1 => PendingDatabaseItems,
        _ => []
    };

    /// <summary>0 为待识别，1 为待入库，2 为只读的待核对记录。</summary>
    [ObservableProperty]
    private int _selectedTabIndex;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _showIdentifyEmpty;

    [ObservableProperty]
    private bool _showDatabaseEmpty;

    public PendingMediaViewModel(
        PendingBatchService batches,
        ScopedOperation<SourceService> sourceService,
        ScopedOperation<PendingIdentificationService> pendingService,
        DesktopMediaWriter writer,
        IdentificationFlowService identificationFlow,
        ManualAddMediaHelper manualAdd,
        TaskProgressService progress,
        NavigationService navigation)
    {
        _progress = progress;
        _navigation = navigation;
        _batches = batches;
        _sourceService = sourceService;
        _pendingService = pendingService;
        _writer = writer;
        _identificationFlow = identificationFlow;
        _manualAdd = manualAdd;
    }

    public override async Task OnEnterAsync()
    {
        await RefreshAsync();
        await OnResumeAsync();
    }

    public override Task OnResumeAsync()
    {
        _activityTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _activityTimer.Tick += (_, _) => _ = FollowActivityAsync();
        _activityTimer.Start();
        return Task.CompletedTask;
    }

    public override Task OnLeaveAsync()
    {
        _activityTimer?.Stop();
        _activityTimer = null;
        return Task.CompletedTask;
    }

    private IdentificationActivity ReadActivity()
    {
        var activity = _progress.GetIdentificationActivity();
        ActivityText = activity.IsIdle ? null : activity.Describe();
        return activity;
    }

    /// <summary>识别有进展时更新列表。整批还没做完时隔一段时间更新一次，大批导入不会反复读取全部待处理项。</summary>
    internal async Task FollowActivityAsync()
    {
        var activity = ReadActivity();
        if (activity.IsIdle) _retrying.Clear();
        if (activity.Finished != _loadedAt.Finished && !IsLoading &&
            (activity.IsIdle || DateTime.UtcNow - _lastLoad > TimeSpan.FromSeconds(10)))
            await LoadAsync(quiet: true);
    }

    [RelayCommand]
    private Task RefreshAsync() => LoadAsync(quiet: false);

    /// <param name="quiet">后台识别有进展时的更新：页面保持可用，也保留用户已经勾选的行。</param>
    private async Task LoadAsync(bool quiet)
    {
        if (IsLoading) return;
        IsLoading = !quiet;

        try
        {
            _loadedAt = ReadActivity();
            _lastLoad = DateTime.UtcNow;
            var inbox = await _pendingService.RunAsync(service => service.LoadInboxAsync());
            // 安静更新期间用户可能开始了批量操作，它结束后会自己刷新。
            if (quiet && IsLoading) return;
            var selected = !quiet ? [] : PendingIdentifyItems.Concat(PendingDatabaseItems).Where(row => row.IsSelected).ToArray();
            foreach (var row in PendingIdentifyItems.Concat(PendingDatabaseItems))
                row.PropertyChanged -= RowChanged;
            PendingIdentifyItems = new(inbox.Unidentified.Select(source =>
                new PendingMediaItemViewModel(source) { IsRetrying = _retrying.Contains(source.Id) }));
            PendingDatabaseItems = new(inbox.Drafts.Select(draft => new PendingMediaItemViewModel(draft)));
            foreach (var row in PendingIdentifyItems.Concat(PendingDatabaseItems))
            {
                // 只保留内容没有变过的行，不能让一次批量操作处理用户没看过的新结果。
                row.IsSelected = selected.Any(row.IsSameAs);
                row.PropertyChanged += RowChanged;
            }
            Outages = PendingIdentifyItems.Where(row => row.IsOutage).ToArray();
            NothingImported = inbox.NothingImported;
            PendingIdentifyCount = PendingIdentifyItems.Count;
            PendingDatabaseCount = PendingDatabaseItems.Count;
            ShowIdentifyEmpty = PendingIdentifyCount == 0;
            ShowDatabaseEmpty = PendingDatabaseCount == 0;
            Issues = inbox.Issues;
            if (!HasIssues && SelectedTabIndex == 2) SelectedTabIndex = 0;
            UpdateSelection();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "PendingMediaViewModel 刷新失败");
        }
        finally
        {
            if (!quiet) IsLoading = false;
        }
    }

    /// <summary>站点恢复后，把没识别成的来源全部重新排队。</summary>
    [RelayCommand]
    private async Task RetryFailedAsync()
    {
        if (IsLoading || !HasOutage) return;
        var rows = Outages;
        IsLoading = true;
        try
        {
            LastBatch = await _batches.QueueAsync(rows.Select(row => row.Source));
            ReportExpanded = LastBatch.Failed > 0;
            TrackQueued(LastBatch);
        }
        finally
        {
            IsLoading = false;
            await RefreshAsync();
        }
    }

    // 排队的作品在识别完之前仍在列表里，标出来，免得用户以为没有生效又点一次。
    private void TrackQueued(PendingBatchResult batch) =>
        _retrying.UnionWith(batch.Items.Where(item => item.Success).Select(item => item.SourceId));

    [RelayCommand]
    private Task OpenProxySettingsAsync() =>
        _navigation.NavigateToAsync<SettingsViewModel>(page => page.SelectedGroup = SettingsGroup.Application);

    partial void OnSelectedTabIndexChanged(int value)
    {
        foreach (var item in PendingIdentifyItems.Concat(PendingDatabaseItems))
            item.IsSelected = false;
        UpdateSelection();
        OnPropertyChanged(nameof(PrimaryAction));
        OnPropertyChanged(nameof(SecondaryAction));
    }

    private void UpdateSelection()
    {
        SelectedCount = CurrentItems.Count(item => item.IsSelected);
        OnPropertyChanged(nameof(SelectAllLabel));
        OnPropertyChanged(nameof(ShowBatchActions));
    }

    private void RowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is PendingMediaItemViewModel row && e.PropertyName == nameof(row.IsSelected))
            SelectedCount += row.IsSelected ? 1 : -1;
    }

    [RelayCommand]
    private void ToggleAll()
    {
        var select = SelectedCount < CurrentItems.Count;
        foreach (var row in CurrentItems) row.IsSelected = select;
    }

    [RelayCommand]
    private Task PrimaryBatchAsync(Visual? owner) => ApplyBatchAsync(owner, false);

    [RelayCommand]
    private Task SecondaryBatchAsync(Visual? owner) => ApplyBatchAsync(owner, true);

    private async Task ApplyBatchAsync(Visual? owner, bool destructive)
    {
        if (IsLoading || !HasSelection) return;
        var selected = CurrentItems.Where(row => row.IsSelected).ToArray();
        var pending = SelectedTabIndex == 1;
        var action = destructive ? SecondaryAction : PrimaryAction;
        var message = (pending, destructive) switch
        {
            (true, true) => "清除所选识别结果，保留来源并退回待识别。",
            (true, false) => "逐项确认入库。失败的结果会保留，其他项目继续入库。",
            (false, true) => "从媒体库移除所选来源，磁盘文件会保留。",
            _ => "将所选来源加入识别队列，后台将按当前自动入库设置处理。"
        };
        if (!await NineKgConfirmDialog.ShowAsync(owner, $"确认{action}", message,
            destructive ? DialogIntent.DestructiveBatch : DialogIntent.Affirmative,
            confirmText: action, affectedCount: selected.Length)) return;

        IsLoading = true;
        try
        {
            var result = (pending, destructive) switch
            {
                (true, true) => await _batches.DiscardAsync(selected.Select(row => row.Draft!)),
                (true, false) => await _writer.ApproveAsync(selected.Select(row => row.Draft!)),
                (false, true) => await _batches.RemoveAsync(selected.Select(row => row.Source)),
                _ => await _batches.QueueAsync(selected.Select(row => row.Source))
            };
            LastBatch = result;
            ReportExpanded = result.Failed > 0;
            if (!pending && !destructive) TrackQueued(result);
        }
        finally
        {
            IsLoading = false;
            await RefreshAsync();
        }
    }

    // ========== 待识别 Tab 行操作 ==========

    [RelayCommand]
    private async Task IdentifyAsync(PendingMediaItemViewModel? item)
    {
        if (item is null) return;

        // 走 IdentificationFlowService：选项 → 进度+诊断 → 预览/入库。
        // 入库成功（Imported）该行就会从"待识别"列表消失——刷新两个 Tab。
        // 其他结果（取消 / 未匹配 / 用户拒绝）不影响状态，不需要刷新（页面已经在最新态）。
        var result = await _identificationFlow.RunInteractiveAsync(item.FullPath, IdentificationFlowKind.FirstTime, item.Source);

        if (result == IdentificationFlowResult.Imported)
        {
            await RefreshAsync();
        }
    }

    [RelayCommand]
    private async Task ManualAddAsync(PendingMediaItemViewModel? item)
    {
        if (item is null) return;

        // Helper 内部已处理：路径重复检测 → 对话框 → 入库 → 打开 MediaDetailWindow
        // 失败已经在 Helper 里 Log + InfoBar 提示，这里只关心成功后刷新两个 Tab
        var newId = await _manualAdd.OpenByPathAsync(item.FullPath, item.SourceId);
        if (newId.HasValue)
        {
            // 入库后该 MediaSource 通常会变 Identified=true && InDatabase=true，
            // 不再属于"待识别"——刷新让该行从列表消失
            await RefreshAsync();
        }
    }

    [RelayCommand]
    private async Task DiscardIdentifyAsync(PendingMediaItemViewModel? item)
    {
        if (item is null) return;
        var confirmed = await NineKgConfirmDialog.ShowAsync(null,
            title: "丢弃媒体源",
            message: "丢弃后该媒体源将不再出现在待识别列表中。已识别且入库的媒体不受影响。",
            intent: DialogIntent.Destructive,
            targetName: item.DisplayName,
            confirmText: "确认丢弃");
        if (!confirmed) return;

        try
        {
            await _sourceService.RunAsync(service => service.RemoveUnidentifiedAsync(item.SourceId));
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            if (ex is MediaConflictException)
                await NineKgConfirmDialog.ShowAsync(null, "未能移除", ex.Message, confirmText: "知道了", cancelText: "");
            Log.Error(ex, "丢弃媒体源失败：{Path}", item.FullPath);
        }
    }

    // ========== 待入库 Tab 行操作 ==========

    [RelayCommand]
    private async Task ApproveDatabaseAsync(PendingMediaItemViewModel? item)
    {
        if (item?.Draft is not { } draft) return;
        try
        {
            await _writer.CommitAsync(draft);
            Log.Information("已入库：{Title}", draft.Preview.Title);
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            if (ex is MediaConflictException)
                await NineKgConfirmDialog.ShowAsync(null, "未能入库", ex.Message, confirmText: "知道了", cancelText: "");
            Log.Error(ex, "入库失败：{Path}", item.FullPath);
        }
    }

    [RelayCommand]
    private async Task ReidentifyAsync(PendingMediaItemViewModel? item)
    {
        if (item is null) return;

        // 走 IdentificationFlowService：选项 → 进度+诊断 → 预览/入库。Reidentify 语义会自动
        // 把 SkipCache=true 预填进选项。入库成功 → 旧 Pending 行被 CommitAsync 清理 + source
        // 标 InDatabase=true，该行从"待入库"列表消失。用户取消预览（UserDeclined）则旧 Pending 行还在。
        var result = await _identificationFlow.RunInteractiveAsync(item.FullPath, IdentificationFlowKind.Reidentify, item.Source);

        if (result == IdentificationFlowResult.Imported)
        {
            await RefreshAsync();
        }
    }

    [RelayCommand]
    private async Task DiscardDatabaseAsync(PendingMediaItemViewModel? item)
    {
        if (item?.Draft is not { } draft) return;
        var confirmed = await NineKgConfirmDialog.ShowAsync(null,
            title: "丢弃识别结果",
            message: "丢弃后此识别结果将被清除，来源回到待识别列表。",
            intent: DialogIntent.Destructive,
            targetName: item.IdentifiedTitle ?? item.DisplayName,
            confirmText: "确认丢弃");
        if (!confirmed) return;

        try
        {
            await _pendingService.RunAsync(service => service.DiscardAsync(draft));
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            if (ex is MediaConflictException)
                await NineKgConfirmDialog.ShowAsync(null, "未能丢弃", ex.Message, confirmText: "知道了", cancelText: "");
            Log.Error(ex, "丢弃待入库记录失败：{Path}", item.FullPath);
        }
    }

    [RelayCommand]
    private async Task PreviewDatabaseAsync(PendingMediaItemViewModel? item)
    {
        if (item is null || item.IdentifiedMedia is null) return;

        // 弹预览 dialog；用户在预览里点"确认入库"则 ApproveDatabaseAsync 直接走一遍，省掉返回列表再点入库的二次操作
        var approve = await PendingMediaPreviewDialog.ShowAsync(item.IdentifiedMedia, item.Source);
        if (approve)
        {
            await ApproveDatabaseAsync(item);
        }
    }
}
