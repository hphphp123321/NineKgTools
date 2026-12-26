using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Files;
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
    private readonly StorageProbe _storage;

    // 后台还在进行的识别。识别完的作品会离开列表，没识别成的会补上原因，所以跟着刷新。
    private IdentificationActivity _loadedAt;
    private DateTime _lastLoad;
    private int _loadId;
    private bool _reload; // 正在读取时又要求刷新
    private bool _readingSizes;
    private DispatcherTimer? _activityTimer;
    private readonly HashSet<int> _retrying = [];

    public override string Title => "待处理";

    /// <summary>页面显示时由视图填写，对话框打开在它所在的窗口里。</summary>
    internal Visual? Owner { get; set; }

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
    [NotifyPropertyChangedFor(nameof(HasSiteOutage))]
    private IReadOnlyList<PendingMediaItemViewModel> _outages = [];
    public bool HasOutage => Outages.Count > 0;
    /// <summary>有的是站点连不上。只是存储读不到时不用去设置代理。</summary>
    public bool HasSiteOutage => Outages.Any(row => row.Source.SiteFailures!.Any(f => f.Problem != SiteProblem.Storage));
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
    public string PrimaryAction => SelectedTabIndex == 0 ? "重新识别" : "批量入库";
    public string SecondaryAction => SelectedTabIndex == 0 ? "从列表移除" : "丢弃结果";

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
        NavigationService navigation,
        StorageProbe storage)
    {
        _storage = storage;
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
        if (IsLoading)
        {
            // 正在读取的可能还是处理之前的内容，读完再来一次
            _reload |= !quiet;
            return;
        }
        _reload = false;
        var id = ++_loadId;
        IsLoading = !quiet;

        try
        {
            _loadedAt = ReadActivity();
            _lastLoad = DateTime.UtcNow;
            var inbox = await _pendingService.RunAsync(service => service.LoadInboxAsync());
            // 等待期间又刷新过，或者开始了批量操作（它结束后会自己刷新），以后面的为准，旧结果不能盖上去。
            if (id != _loadId || quiet && IsLoading) return;
            var selected = !quiet ? [] : PendingIdentifyItems.Concat(PendingDatabaseItems).Where(row => row.IsSelected).ToArray();
            var sizes = !quiet ? [] : PendingIdentifyItems.ToDictionary(row => row.Source.FullPath, row => row.SizeText);
            foreach (var row in PendingIdentifyItems.Concat(PendingDatabaseItems))
                row.PropertyChanged -= RowChanged;
            PendingIdentifyItems = new(inbox.Unidentified.Select(source => new PendingMediaItemViewModel(source)
            {
                IsRetrying = _retrying.Contains(source.Id),
                SizeText = sizes.GetValueOrDefault(source.FullPath)
            }));
            PendingDatabaseItems = new(inbox.Drafts.Select(draft =>
                new PendingMediaItemViewModel(draft, inbox.TakenTitles.Contains(draft.Preview.Title))));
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
            _ = FillSizesAsync();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "PendingMediaViewModel 刷新失败");
        }
        finally
        {
            if (!quiet) IsLoading = false;
        }
        if (_reload) await LoadAsync(quiet: false);
    }

    // 逐个在后台限时读取，网络盘没有答复时页面照常可用，其余的照样显示。同一时间只读一个，列表反复刷新也不会越等越多。
    private async Task FillSizesAsync()
    {
        if (_readingSizes) return;
        _readingSizes = true;
        try
        {
            while (PendingIdentifyItems.FirstOrDefault(row => row.SizeText == null) is { } row)
                row.SizeText = (await _storage.ListAsync(row.Source.FullPath, () => PendingMediaItemViewModel.ReadSize(row.Source))).Value ?? "";
        }
        finally
        {
            _readingSizes = false;
        }
    }

    /// <summary>站点恢复后，把没识别成的来源全部重新排队。</summary>
    [RelayCommand]
    private Task RetryFailedAsync() => QueueAsync(Outages);

    /// <summary>重新识别一个来源。它在列表里标成“正在重新识别”，不另外弹出结果。</summary>
    [RelayCommand]
    private Task RetryAsync(PendingMediaItemViewModel? item) => QueueAsync(item == null ? [] : [item]);

    private async Task QueueAsync(IReadOnlyList<PendingMediaItemViewModel> rows)
    {
        if (IsLoading || rows.Count == 0) return;
        IsLoading = true;
        try
        {
            var batch = await _batches.QueueAsync(rows.Select(row => row.Source));
            LastBatch = rows.Count > 1 || batch.Failed > 0 ? batch : null;
            ReportExpanded = batch.Failed > 0;
            TrackQueued(batch);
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
            (false, true) => "只移除选中的记录，磁盘上的文件不会删除。还在监视文件夹里的，下次扫描会重新出现。",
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

    // ========== 行操作 ==========

    private async Task HandleAsync(Func<Task<IdentificationFlowResult>> run)
    {
        // 入库后这一行会离开列表；失败多半是来源在别处被处理过，也要换成最新内容。取消时什么都没变。
        if (await run() is not (IdentificationFlowResult.Canceled or IdentificationFlowResult.UserDeclined))
            await RefreshAsync();
    }

    /// <summary>按名称、编号或作品页重新找一部作品，核对后入库。</summary>
    [RelayCommand]
    private Task RematchAsync(PendingMediaItemViewModel? item) =>
        item == null ? Task.CompletedTask : HandleAsync(() => _identificationFlow.RematchAsync(Owner, item.Source));

    /// <summary>自己选择站点、编号和策略。已有识别结果时跳过缓存。</summary>
    [RelayCommand]
    private Task IdentifyAsync(PendingMediaItemViewModel? item) =>
        item == null ? Task.CompletedTask : HandleAsync(() => _identificationFlow.RunInteractiveAsync(item.FullPath,
            item.Draft == null ? IdentificationFlowKind.FirstTime : IdentificationFlowKind.Reidentify, item.Source));

    [RelayCommand]
    private Task ReviewAsync(PendingMediaItemViewModel? item) =>
        item?.Draft is { } draft ? HandleAsync(() => _identificationFlow.ReviewAsync(Owner, draft)) : Task.CompletedTask;

    /// <summary>不打开预览，直接入库。</summary>
    [RelayCommand]
    private Task ImportAsync(PendingMediaItemViewModel? item) =>
        item?.Draft is { } draft ? HandleAsync(() => _identificationFlow.ImportAsync(Owner, draft)) : Task.CompletedTask;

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
    private async Task RemoveAsync(PendingMediaItemViewModel? item)
    {
        if (item is null) return;
        var confirmed = await NineKgConfirmDialog.ShowAsync(Owner,
            title: "从列表移除",
            message: "只移除这条记录，磁盘上的文件不会删除。它还在监视文件夹里时，下次扫描会重新出现。",
            intent: DialogIntent.Destructive,
            targetName: item.DisplayName,
            confirmText: "移除");
        if (!confirmed) return;

        try
        {
            await _sourceService.RunAsync(service => service.RemoveUnidentifiedAsync(item.SourceId));
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            if (ex is MediaConflictException)
                await NineKgConfirmDialog.ShowAsync(Owner, "未能移除", ex.Message, confirmText: "知道了", cancelText: "");
            Log.Error(ex, "移除媒体源失败：{Path}", item.FullPath);
        }
    }

    [RelayCommand]
    private async Task DiscardAsync(PendingMediaItemViewModel? item)
    {
        if (item?.Draft is not { } draft) return;
        var confirmed = await NineKgConfirmDialog.ShowAsync(Owner,
            title: "丢弃识别结果",
            message: "丢弃后此识别结果将被清除，来源回到待识别列表。",
            intent: DialogIntent.Destructive,
            targetName: draft.Preview.Title,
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
                await NineKgConfirmDialog.ShowAsync(Owner, "未能丢弃", ex.Message, confirmText: "知道了", cancelText: "");
            Log.Error(ex, "丢弃待入库记录失败：{Path}", item.FullPath);
        }
    }
}
