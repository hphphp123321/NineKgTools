using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.EntityFrameworkCore;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Source;
using NineKgTools.Desktop.Services;
using NineKgTools.Desktop.Views.Dialogs;
using Serilog;

namespace NineKgTools.Desktop.ViewModels.Pages;

public partial class PendingMediaViewModel : PageViewModelBase
{
    private readonly IDbContextFactory<MediaDbContext> _dbFactory;
    private readonly ScopedOperation<SourceService> _sourceService;
    private readonly ScopedOperation<PendingIdentificationService> _pendingService;
    private readonly ScopedOperation<FilesService> _filesService;
    private readonly IdentificationFlowService _identificationFlow;
    private readonly ManualAddMediaHelper _manualAdd;

    public override string Title => "待处理";

    [ObservableProperty]
    private ObservableCollection<PendingMediaItemViewModel> _pendingIdentifyItems = new();

    [ObservableProperty]
    private ObservableCollection<PendingMediaItemViewModel> _pendingDatabaseItems = new();

    [ObservableProperty]
    private int _pendingIdentifyCount;

    [ObservableProperty]
    private int _pendingDatabaseCount;

    /// <summary>选中 Tab 索引：0=待识别 / 1=待入库</summary>
    [ObservableProperty]
    private int _selectedTabIndex;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _showIdentifyEmpty;

    [ObservableProperty]
    private bool _showDatabaseEmpty;

    public PendingMediaViewModel(
        IDbContextFactory<MediaDbContext> dbFactory,
        ScopedOperation<SourceService> sourceService,
        ScopedOperation<PendingIdentificationService> pendingService,
        ScopedOperation<FilesService> filesService,
        IdentificationFlowService identificationFlow,
        ManualAddMediaHelper manualAdd)
    {
        _dbFactory = dbFactory;
        _sourceService = sourceService;
        _pendingService = pendingService;
        _filesService = filesService;
        _identificationFlow = identificationFlow;
        _manualAdd = manualAdd;
    }

    public override Task OnEnterAsync() => RefreshAsync();

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (IsLoading) return;
        IsLoading = true;

        try
        {
            // Tab 1: 待识别 = MediaSources where Identified=false
            await using var db = await _dbFactory.CreateDbContextAsync();
            var pendingIdentify = await db.MediaSources
                .AsNoTracking()
                .Where(s => !s.Identified)
                .OrderBy(s => s.Id)
                .ToListAsync();

            PendingIdentifyItems = new ObservableCollection<PendingMediaItemViewModel>(
                pendingIdentify.Select(s => new PendingMediaItemViewModel(s)));
            PendingIdentifyCount = pendingIdentify.Count;
            ShowIdentifyEmpty = pendingIdentify.Count == 0;

            // Tab 2: 待入库 = PendingIdentificationService.GetAllPendingAsync
            var pendingDatabase = await _pendingService.RunAsync(service => service.GetAllPendingAsync());
            PendingDatabaseItems = new ObservableCollection<PendingMediaItemViewModel>(
                pendingDatabase.Select(t => new PendingMediaItemViewModel(t.source, t.media)));
            PendingDatabaseCount = pendingDatabase.Count;
            ShowDatabaseEmpty = pendingDatabase.Count == 0;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "PendingMediaViewModel 刷新失败");
        }
        finally
        {
            IsLoading = false;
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
        var result = await _identificationFlow.RunInteractiveAsync(item.FullPath, IdentificationFlowKind.FirstTime);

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
        var newId = await _manualAdd.OpenByPathAsync(item.FullPath);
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
            Log.Error(ex, "丢弃媒体源失败：{Path}", item.FullPath);
        }
    }

    // ========== 待入库 Tab 行操作 ==========

    [RelayCommand]
    private async Task ApproveDatabaseAsync(PendingMediaItemViewModel? item)
    {
        if (item is null || item.IdentifiedMedia is null) return;
        try
        {
            // 把识别得到的 MediaBase 正式写入数据库；FilesService.AddMediaToDatabase 内部
            // 会同时维护 Identified/InDatabase 标志 + 清理 PendingIdentification 记录
            await _filesService.RunAsync(service => service.AddMediaToDatabase(item.IdentifiedMedia));
            Log.Information("已入库：{Title}", item.IdentifiedMedia.Title);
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
        // 把 SkipCache=true 预填进选项。入库成功 → 旧 Pending 行被 AddMediaToDatabase 清理 + source
        // 标 InDatabase=true，该行从"待入库"列表消失。用户取消预览（UserDeclined）则旧 Pending 行还在。
        var result = await _identificationFlow.RunInteractiveAsync(item.FullPath, IdentificationFlowKind.Reidentify);

        if (result == IdentificationFlowResult.Imported)
        {
            await RefreshAsync();
        }
    }

    [RelayCommand]
    private async Task DiscardDatabaseAsync(PendingMediaItemViewModel? item)
    {
        if (item is null) return;
        var confirmed = await NineKgConfirmDialog.ShowAsync(null,
            title: "丢弃识别结果",
            message: "丢弃后此识别结果将不再保留，媒体源也会从待入库列表移除。",
            intent: DialogIntent.Destructive,
            targetName: item.IdentifiedTitle ?? item.DisplayName,
            confirmText: "确认丢弃");
        if (!confirmed) return;

        try
        {
            await _pendingService.RunAsync(service => service.DiscardAsync(item.SourceId, removeSource: true));
            await RefreshAsync();
        }
        catch (Exception ex)
        {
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
