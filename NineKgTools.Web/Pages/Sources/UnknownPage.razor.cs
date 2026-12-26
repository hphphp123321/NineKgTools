using Microsoft.AspNetCore.Components;
using MudBlazor;
using NineKgTools.Components.Common;
using NineKgTools.Components.Medias;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Source;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Progress;
using NineKgTools.HostFiles;
using NineKgTools.Core.Services.Media;
using NineKgTools.Utils;
using Serilog;

namespace NineKgTools.Pages.Sources;

public partial class UnknownPage : ComponentBase, IDisposable
{
    [Inject] private ManualAddMediaHelper ManualAdd { get; set; } = null!;
    [Inject] private IdentificationDialogService IdentificationDialogs { get; set; } = null!;
    [Inject] private ScopedOperation<SourceService> SourceService { get; set; } = default!;
    [Inject] private ScopedOperation<FilesService> FilesService { get; set; } = default!;
    [Inject] private ScopedOperation<PendingIdentificationService> PendingIdentificationService { get; set; } = default!;
    [Inject] private PendingBatchService Batches { get; set; } = default!;
    [Inject] private IDialogService DialogService { get; set; } = default!;
    [Inject] private ISnackbar Snackbar { get; set; } = default!;
    [Inject] private IFileExplorerService FileExplorerService { get; set; } = default!;
    [Inject] private TaskProgressService Progress { get; set; } = default!;

    /// <summary>
    /// 查询参数 ?tab= —— 支持从主页"待处理"卡片或其它入口直接落到指定 Tab：
    /// "unidentified" → 待识别（index 0），"pending" → 待入库（index 1）。
    /// 缺省或无效值时维持默认行为（0 = 待识别）。大小写不敏感。
    /// </summary>
    [SupplyParameterFromQuery(Name = "tab")]
    public string? Tab { get; set; }

    // 0 = 待识别，1 = 待入库
    private int _activeTabIndex;

    private IReadOnlyList<SourceIssue> _issues = [];
    private IReadOnlyList<MediaSource> _failed = [];
    private bool _nothingImported;
    private IReadOnlySet<string> _takenTitles = new HashSet<string>();
    private PendingBatchResult? _lastBatch;
    private IReadOnlyList<MediaSource> _allUnprocessedSources = [];
    private List<MediaSource> _filteredSources = new();

    private IReadOnlyList<MediaDraft> _allPendingSources = [];
    private List<MediaDraft> _filteredPendingSources = new();

    // 正在入库中的 MediaSource Id 集合，支持多行独立 loading 态、防止同一行双击重复触发
    private readonly HashSet<int> _committingSourceIds = new();

    private bool IsCommitting(int sourceId) => _committingSourceIds.Contains(sourceId);

    // 两个 Tab 共享筛选条件
    private TopCategory? _categoryFilter;
    private string _searchText = "";

    // 两个 Tab 的选中项独立维护，切 Tab 时各自清空（OnActiveTabChanged）
    private HashSet<MediaSource> _selectedItems = new();
    private HashSet<MediaDraft> _selectedPendingItems = new();

    // 统计：两个 Tab 各算一份分类计数，都按全部内容统计，不受筛选影响
    private int _totalCount;
    private int _pendingTotalCount;
    private IReadOnlyDictionary<TopCategory, int> _unidentifiedCategoryCounts = new Dictionary<TopCategory, int>();
    private IReadOnlyDictionary<TopCategory, int> _pendingCategoryCounts = new Dictionary<TopCategory, int>();

    private bool IsUnidentifiedTab => _activeTabIndex == 0;

    private int CurrentTabTotal => IsUnidentifiedTab ? _totalCount : _pendingTotalCount;

    /// <summary>当前 Tab 筛选后的数量，也就是列表里能看到的数量。</summary>
    private int CurrentFilteredCount => IsUnidentifiedTab ? _filteredSources.Count : _filteredPendingSources.Count;

    private bool HasFilter => _categoryFilter.HasValue || !string.IsNullOrWhiteSpace(_searchText);

    private bool _isLoading;
    private bool _loadFailed;
    private bool _isBatchProcessing;

    // 后台还在进行的识别。识别完的作品会离开这个列表，没识别成的会补上原因，所以跟着刷新。
    private IdentificationActivity _activity;
    private IdentificationActivity _loadedAt;
    private DateTime _lastLoad;
    private int _loadId;
    private Timer? _activityTimer;
    private readonly HashSet<int> _retrying = [];

    /// <summary>因为站点没能答复而没识别成、也还没有重新排队的来源。</summary>
    private MediaSource[] ToRetry => _failed.Where(s => !_retrying.Contains(s.Id)).ToArray();

    private bool IsRemoteAccess => !FileExplorerService.IsLocalAccessSupported;

    protected override async Task OnInitializedAsync()
    {
        ApplyTabQueryParameter();
        await LoadAllAsync();
    }

    protected override void OnAfterRender(bool firstRender)
    {
        if (firstRender) _activityTimer = new Timer(_ => InvokeAsync(FollowActivityAsync), null, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3));
    }

    public void Dispose() => _activityTimer?.Dispose();

    /// <summary>识别有进展时更新列表。整批还没做完时隔一段时间更新一次，大批导入不会反复读取全部待处理项。</summary>
    internal async Task FollowActivityAsync()
    {
        var activity = Progress.GetIdentificationActivity();
        if (activity.IsIdle) _retrying.Clear();
        if (activity.Finished != _loadedAt.Finished && !_isLoading && !_isBatchProcessing && _committingSourceIds.Count == 0 &&
            (activity.IsIdle || DateTime.UtcNow - _lastLoad > TimeSpan.FromSeconds(10)))
            await LoadAllAsync(quiet: true);
        else if (activity != _activity)
        {
            _activity = activity;
            StateHasChanged();
        }
    }

    /// <summary>
    /// 把 ?tab= 映射成 _activeTabIndex。大小写不敏感；无效值保持默认。
    /// </summary>
    private void ApplyTabQueryParameter()
    {
        if (string.IsNullOrWhiteSpace(Tab))
            return;

        _activeTabIndex = Tab.Trim().ToLowerInvariant() switch
        {
            "pending" => 1,
            "unidentified" => 0,
            _ => _activeTabIndex
        };
    }

    private Task LoadAllAsync() => LoadAllAsync(quiet: false);

    /// <summary>
    /// 加载两个 Tab 的数据
    /// </summary>
    /// <param name="quiet">后台识别有进展时的更新：不显示加载中，也保留用户已经勾选的行。</param>
    private async Task LoadAllAsync(bool quiet)
    {
        var id = ++_loadId;
        if (!quiet)
        {
            _isLoading = true;
            _loadFailed = false;
            StateHasChanged();
        }

        try
        {
            _activity = _loadedAt = Progress.GetIdentificationActivity();
            _lastLoad = DateTime.UtcNow;
            var inbox = await PendingIdentificationService.RunAsync(service => service.LoadInboxAsync());
            // 等待期间又重新加载过，或者开始了批量操作（它结束后会自己加载），以后面的为准。
            if (id != _loadId || quiet && _isBatchProcessing) return;
            _loadFailed = false;
            _allUnprocessedSources = inbox.Unidentified.OrderByDescending(s => s.FullPath).ToList();
            _allPendingSources = inbox.Drafts;
            _issues = inbox.Issues;
            _failed = inbox.Failed;
            _nothingImported = inbox.NothingImported;
            _takenTitles = inbox.TakenTitles;
            // 只保留内容没有变过的行，不能让一次批量操作处理用户没看过的新结果。
            _selectedItems = !quiet ? [] : _allUnprocessedSources
                .Where(s => _selectedItems.Any(old => old.Id == s.Id && old.FullPath == s.FullPath)).ToHashSet();
            _selectedPendingItems = !quiet ? [] : _allPendingSources
                .Where(d => _selectedPendingItems.Any(d.IsSameVersion)).ToHashSet();

            UpdateStatistics();
            ApplyFilters();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "加载待处理媒体源失败");
            if (!quiet && id == _loadId) _loadFailed = true;
        }
        finally
        {
            if (id == _loadId)
            {
                _isLoading = false;
                StateHasChanged();
            }
        }
    }

    /// <summary>
    /// 兼容别名，部分回调仍直接调它。
    /// </summary>
    private Task LoadUnprocessedSourcesAsync() => LoadAllAsync();

    /// <summary>
    /// 更新统计信息 —— 两个 Tab 的分类计数独立计算
    /// </summary>
    private void UpdateStatistics()
    {
        _unidentifiedCategoryCounts = _allUnprocessedSources.CountByTopCategory(s => s.PossibleTopCategory);
        _pendingCategoryCounts = _allPendingSources.CountByTopCategory(p => p.Source.PossibleTopCategory);
        _totalCount = _allUnprocessedSources.Count;
        _pendingTotalCount = _allPendingSources.Count;
    }

    /// <summary>
    /// 获取当前 Tab 下某分类的计数（供统计卡片使用），null 表示全部
    /// </summary>
    private int GetCategoryCount(TopCategory? category) => category is { } value
        ? (IsUnidentifiedTab ? _unidentifiedCategoryCounts : _pendingCategoryCounts).GetValueOrDefault(value)
        : CurrentTabTotal;

    /// <summary>
    /// 应用筛选条件（两个 Tab 共享同一份筛选条件）
    /// </summary>
    private void ApplyFilters()
    {
        var unidentifiedQuery = _allUnprocessedSources.AsEnumerable();
        var pendingQuery = _allPendingSources.AsEnumerable();

        if (_categoryFilter.HasValue)
        {
            unidentifiedQuery = unidentifiedQuery.Where(s => s.PossibleTopCategory == _categoryFilter.Value);
            pendingQuery = pendingQuery.Where(p => p.Source.PossibleTopCategory == _categoryFilter.Value);
        }

        if (!string.IsNullOrWhiteSpace(_searchText))
        {
            unidentifiedQuery = unidentifiedQuery
                .Where(s => s.FullPath.Contains(_searchText, StringComparison.OrdinalIgnoreCase));
            pendingQuery = pendingQuery
                .Where(p => p.Source.FullPath.Contains(_searchText, StringComparison.OrdinalIgnoreCase)
                            || p.Preview.Title.Contains(_searchText, StringComparison.OrdinalIgnoreCase));
        }

        _filteredSources = unidentifiedQuery.ToList();
        _filteredPendingSources = pendingQuery.ToList();
        // 过滤掉的行不应被下一次批量操作静默处理。
        _selectedItems.IntersectWith(_filteredSources);
        _selectedPendingItems.IntersectWith(_filteredPendingSources);
        StateHasChanged();
    }

    /// <summary>
    /// 设置类型筛选 —— 批量处理期间拒绝响应，避免筛选变动影响正在运行的批量任务
    /// </summary>
    private void SetCategoryFilter(TopCategory? category)
    {
        if (_isBatchProcessing)
            return;

        _categoryFilter = category;
        ApplyFilters();
    }

    /// <summary>
    /// 重置筛选条件 —— 批量处理期间拒绝响应
    /// </summary>
    private void ResetFilters()
    {
        if (_isBatchProcessing)
            return;

        _categoryFilter = null;
        _searchText = "";
        ApplyFilters();
    }

    /// <summary>
    /// Tab 切换处理 —— 清空选择（两个 Tab 的选择互不混用）并刷新 UI。
    /// 批量处理期间拒绝切换，避免选中项 / 筛选上下文错乱
    /// </summary>
    private void OnActiveTabChanged(int newIndex)
    {
        if (_isBatchProcessing)
            return;

        _activeTabIndex = newIndex;
        _selectedItems = new HashSet<MediaSource>();
        _selectedPendingItems = new HashSet<MediaDraft>();
        StateHasChanged();
    }

    /// <summary>
    /// 手动识别单个媒体源
    /// </summary>
    private async Task HandleIdentifyMediaAsync(MediaSource source)
    {
        await IdentificationDialogs.IdentifyAsync(source.FullPath, source, refresh: source.Identified);
        await LoadAllAsync();
    }

    /// <summary>按名称、编号或作品页重新找一部作品，核对后入库。</summary>
    private async Task HandleRematchAsync(MediaSource source)
    {
        await IdentificationDialogs.RematchAsync(source);
        await LoadAllAsync();
    }

    /// <summary>待入库结果的来历。需要用户留意的情况用醒目的颜色。</summary>
    private (string Text, bool NeedsCare) DescribeResult(MediaDraft draft)
    {
        if (_takenTitles.Contains(draft.Preview.Title)) return ("库里已有同名作品，请核对", true);
        return draft.Match is { } match ? (match.Describe(), !match.IsCertain) : ("", false);
    }

    private Task HandleManualAddMediaAsync(MediaSource source) =>
        ManualAdd.OpenByPathAsync(source.FullPath, source.Id);

    /// <summary>
    /// 加入识别队列
    /// </summary>
    private async Task HandleAddToQueueAsync(MediaSource source)
    {
        var batch = await Batches.QueueAsync([source]);
        var result = batch.Items.Single();
        Snackbar.Add($"{source.GetFileName()} · {result.Message}", result.Success ? Severity.Success : Severity.Error);
        if (!result.Success) await LoadAllAsync();
        else TrackQueued([source]);
    }

    /// <summary>站点恢复后，把没识别成的来源全部重新排队。</summary>
    private async Task RetryFailedAsync()
    {
        var sources = ToRetry;
        if (sources.Length == 0) return;
        await RunBatchAsync(() => Batches.QueueAsync(sources));
        if (_lastBatch is { } batch) TrackQueued(sources.Where(s => batch.Items.Any(i => i.Success && i.SourceId == s.Id)));
    }

    // 排队的作品在识别完之前仍在列表里，标出来，免得用户以为没有生效又点一次。
    private void TrackQueued(IEnumerable<MediaSource> sources)
    {
        _retrying.UnionWith(sources.Select(s => s.Id));
        _activity = Progress.GetIdentificationActivity();
    }

    /// <summary>
    /// 【待入库 Tab】预览识别结果 —— 弹 MediaInfoDialog。用户点"添加到数据库"即入库，点取消不丢弃。
    /// </summary>
    private async Task HandlePendingPreviewAsync(MediaDraft draft)
    {
        await IdentificationDialogs.ShowPreviewAsync(draft);
        await LoadAllAsync();
    }

    /// <summary>
    /// 【待入库 Tab】快捷入库 —— 按列表读取时的版本提交。
    /// 入库期间该行的按钮会切换为 loading 态，同一行其他操作被禁用。
    /// </summary>
    private async Task HandlePendingCommitAsync(MediaDraft draft)
    {
        var source = draft.Source;
        // 已在进行中则直接忽略（防止快速双击造成并发入库）
        if (!_committingSourceIds.Add(source.Id))
            return;

        StateHasChanged();

        try
        {
            await IdentificationDialogs.ImportAsync(draft);
            await LoadAllAsync();
        }
        finally
        {
            _committingSourceIds.Remove(source.Id);
            StateHasChanged();
        }
    }

    private async Task RunBatchAsync(Func<Task<PendingBatchResult>> execute)
    {
        if (_isBatchProcessing) return; // 列表正在刷新时照常进行：选中的是用户看过的版本，之后变过的会逐项说明
        _isBatchProcessing = true;
        _lastBatch = null;
        StateHasChanged();
        try
        {
            _lastBatch = await execute();
            Snackbar.Add(_lastBatch.Summary, _lastBatch.Failed > 0 ? Severity.Warning : Severity.Success);
        }
        finally
        {
            _isBatchProcessing = false;
            await LoadAllAsync();
        }
    }

    private async Task HandleBatchCommitPendingAsync()
    {
        if (_selectedPendingItems.Count == 0 || _isBatchProcessing)
            return;

        var selection = _selectedPendingItems.ToArray();
        var confirm = await NineKgConfirmDialog.ShowAsync(
            DialogService,
            "确认批量入库",
            "逐项确认所选结果。失败的项目会保留，其他项目继续入库。",
            intent: ConfirmIntent.Affirmative,
            confirmText: "入库",
            affectedCount: selection.Length);

        if (confirm) await RunBatchAsync(() => Batches.ApproveAsync(selection));
    }

    /// <summary>
    /// 【待入库 Tab】批量丢弃识别结果 —— 对选中的每条 MediaDraft 删除 Pending 行并把源回到"待识别"。
    /// </summary>
    private async Task HandleBatchDiscardPendingAsync()
    {
        if (_selectedPendingItems.Count == 0 || _isBatchProcessing)
            return;

        var selection = _selectedPendingItems.ToArray();
        var confirm = await NineKgConfirmDialog.ShowAsync(
            DialogService,
            "确认批量丢弃",
            "丢弃后这些媒体源会回到\"待识别\"状态，识别结果被清除。",
            intent: ConfirmIntent.DestructiveBatch,
            confirmText: "丢弃",
            affectedCount: selection.Length,
            warningLine: "丢弃不可恢复，但可重新识别");

        if (confirm) await RunBatchAsync(() => Batches.DiscardAsync(selection));
    }

    /// <summary>
    /// 【待入库 Tab】丢弃识别结果 —— 删除 PendingIdentification 并把 MediaSource 回到"待识别"状态。
    /// </summary>
    private async Task HandlePendingDiscardAsync(MediaDraft draft)
    {
        var source = draft.Source;
        var confirm = await NineKgConfirmDialog.ShowAsync(
            DialogService,
            "确认丢弃",
            "丢弃后该媒体源会回到\"待识别\"状态，识别结果被清除。",
            intent: ConfirmIntent.Destructive,
            confirmText: "丢弃",
            targetName: Path.GetFileName(source.FullPath),
            targetIcon: Icons.Material.Filled.InsertDriveFile,
            warningLine: "丢弃不可恢复，但可重新识别");

        if (!confirm)
            return;

        try
        {
            await PendingIdentificationService.RunAsync(service => service.DiscardAsync(draft));
            Snackbar.Add("已丢弃识别结果", Severity.Info);
            await LoadAllAsync();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "丢弃识别结果失败: {Path}", source.FullPath);
            Snackbar.Add($"没有丢弃。{(ex is MediaConflictException ? ex.Message : "请稍后重试。")}", Severity.Error);
        }
    }

    /// <summary>
    /// 删除单个媒体源
    /// </summary>
    private async Task HandleDeleteSourceAsync(MediaSource source)
    {
        var confirm = await NineKgConfirmDialog.ShowAsync(
            DialogService,
            "从列表移除",
            "只移除这条记录，磁盘上的文件不会删除。它还在监视文件夹里时，下次扫描会重新出现。",
            intent: ConfirmIntent.Destructive,
            confirmText: "移除",
            targetName: Path.GetFileName(source.FullPath),
            targetIcon: source.IsFolder
                ? Icons.Material.Filled.Folder
                : Icons.Material.Filled.InsertDriveFile);

        if (!confirm)
            return;

        try
        {
            await SourceService.RunAsync(service => service.RemoveUnidentifiedAsync(source.Id));

            Snackbar.Add("已从列表移除", Severity.Success);
            await LoadUnprocessedSourcesAsync();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "移除媒体源失败: {Path}", source.FullPath);
            Snackbar.Add($"没有移除。{(ex is MediaConflictException ? ex.Message : "请稍后重试。")}", Severity.Error);
        }
    }

    /// <summary>
    /// 打开文件位置
    /// </summary>
    private async Task HandleOpenLocationAsync(MediaSource source)
    {
        if (IsRemoteAccess)
        {
            Snackbar.Add("远程访问时无法打开本地文件位置", Severity.Warning);
            return;
        }

        try
        {
            if (!await SourceService.RunAsync(service => service.RefreshAsync(source)))
            {
                Snackbar.Add("它已经被处理或移除了，请刷新列表。", Severity.Warning);
                return;
            }
            var result = source.IsFolder
                ? await FileExplorerService.OpenFolderInExplorerAsync(source.FullPath)
                : await FileExplorerService.ShowFileInExplorerAsync(source.FullPath);

            if (!result.Success)
            {
                Snackbar.Add(result.ErrorMessage ?? "打开文件位置失败", Severity.Warning);
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "打开文件位置失败: {Path}", source.FullPath);
            Snackbar.Add($"打开文件位置失败: {ex.Message}", Severity.Error);
        }
    }

    /// <summary>
    /// 批量删除
    /// </summary>
    private async Task HandleBatchDeleteAsync()
    {
        if (_selectedItems.Count == 0 || _isBatchProcessing)
            return;

        var selection = _selectedItems.ToArray();
        var confirm = await NineKgConfirmDialog.ShowAsync(
            DialogService,
            "从列表移除",
            "只移除选中的记录，磁盘上的文件不会删除。还在监视文件夹里的，下次扫描会重新出现。",
            intent: ConfirmIntent.DestructiveBatch,
            confirmText: "移除",
            affectedCount: selection.Length);

        if (confirm) await RunBatchAsync(() => Batches.RemoveAsync(selection));
    }

    /// <summary>
    /// 批量重新识别（加入队列）
    /// </summary>
    private async Task HandleBatchReidentifyAsync()
    {
        if (_selectedItems.Count == 0 || _isBatchProcessing)
            return;

        var selection = _selectedItems.ToArray();
        var confirm = await NineKgConfirmDialog.ShowAsync(
            DialogService,
            "确认批量识别",
            "将选中的来源加入识别队列，后台将按当前自动入库设置处理。",
            intent: ConfirmIntent.Affirmative,
            confirmText: "加入队列",
            icon: Icons.Material.Filled.QueuePlayNext,
            affectedCount: selection.Length);

        if (!confirm) return;
        await RunBatchAsync(() => Batches.QueueAsync(selection));
        if (_lastBatch is { } batch) TrackQueued(selection.Where(s => batch.Items.Any(i => i.Success && i.SourceId == s.Id)));
    }

    /// <summary>
    /// 获取类型图标（复用 MediaUIHelper，Unknown 特殊处理）
    /// </summary>
    private static string GetCategoryIcon(TopCategory category) => category switch
    {
        TopCategory.Unknown => Icons.Material.Filled.QuestionMark,
        _ => MediaUIHelper.GetCategoryIcon(category)
    };

    /// <summary>
    /// 获取类型颜色（复用 MediaUIHelper，Unknown 特殊处理）
    /// </summary>
    private static Color GetCategoryColor(TopCategory category) => category switch
    {
        TopCategory.Unknown => Color.Warning,
        _ => MediaUIHelper.GetMediaColor(category)
    };

    /// <summary>
    /// 获取统计卡片的 CSS 类（与 MediaOverviewPage 保持一致）。
    /// 批量处理期间追加 card-disabled 工具类：降低透明度 + pointer-events:none，
    /// 给出明确的禁用视觉反馈（键盘分支仍由 SetCategoryFilter 内的 guard 拦截）
    /// </summary>
    private string GetStatCardClass(TopCategory? category, Color color)
    {
        var baseClass = "pa-4 cursor-pointer card-stat";

        if (_isBatchProcessing)
            baseClass += " card-disabled";

        return _categoryFilter == category ? $"{baseClass} card-bordered-{GetColorSuffix(color)}" : baseClass;
    }

    private static string GetColorSuffix(Color color) => color switch
    {
        Color.Primary => "primary",
        Color.Secondary => "secondary",
        Color.Info => "info",
        Color.Success => "success",
        Color.Warning => "warning",
        Color.Error => "error",
        Color.Tertiary => "tertiary",
        _ => "default"
    };

    /// <summary>
    /// 批量按钮的 CSS 类：选中态（hasSelection=true）时加 glow 以吸引注意
    /// </summary>
    private static string GetBatchButtonClass(bool hasSelection)
        => hasSelection ? "mt-2 batch-btn batch-btn-active" : "mt-2 batch-btn";

    /// <summary>
    /// 格式化 Tab badge 数字：≤999 原样显示，≥1000 显示为 "999+"
    /// 避免极大数字撑破 tab 布局；aria-label 仍用真实数字。没加载出来时显示“—”，不冒充 0
    /// </summary>
    private string FormatCount(int count) => _loadFailed ? "—" : count > 999 ? "999+" : count.ToString();
}
