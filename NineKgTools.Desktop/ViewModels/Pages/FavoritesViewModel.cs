using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Favorites;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Favorites;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Media.QueryParameters;
using NineKgTools.Core.Services.Tags;
using NineKgTools.Desktop.Services;
using NineKgTools.Desktop.Views.Dialogs;
using Serilog;

namespace NineKgTools.Desktop.ViewModels.Pages;

public partial class FavoritesViewModel : PageViewModelBase
{
    private readonly ScopedOperation<FavoriteService> _favoriteService;
    private readonly ScopedOperation<MediaService> _mediaService;
    private readonly ScopedOperation<TagService> _tagService;
    private readonly ImageCacheService _imageCache;

    public override string Title => "收藏夹";

    /// <summary>排序选项（首项"最近收藏"为默认——按收藏时间倒序）</summary>
    public IReadOnlyList<SortChoice> AvailableSorts { get; } = new[]
    {
        new SortChoice(MediaSortOption.FavoriteTimeDesc, "最近收藏"),
        new SortChoice(MediaSortOption.FavoriteTimeAsc, "最早收藏"),
        new SortChoice(MediaSortOption.TitleAsc, "标题 A→Z"),
        new SortChoice(MediaSortOption.TitleDesc, "标题 Z→A"),
        new SortChoice(MediaSortOption.RatingDesc, "评分高→低"),
        new SortChoice(MediaSortOption.RatingAsc, "评分低→高"),
        new SortChoice(MediaSortOption.SizeDesc, "文件大→小"),
        new SortChoice(MediaSortOption.LastOpenDateDesc, "最近打开"),
    };

    [ObservableProperty]
    private ObservableCollection<FavoriteItemViewModel> _favorites = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedFavoriteName))]
    [NotifyPropertyChangedFor(nameof(SelectedFavoriteCountText))]
    [NotifyPropertyChangedFor(nameof(CanRenameSelected))]
    [NotifyPropertyChangedFor(nameof(CanDeleteSelected))]
    private FavoriteItemViewModel? _selectedFavorite;

    [ObservableProperty]
    private ObservableCollection<MediaCardViewModel> _items = new();

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _showEmpty = true;

    // ========== 排序 / 分页 ==========

    [ObservableProperty]
    private SortChoice _selectedSort;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(NextPageCommand))]
    [NotifyCanExecuteChangedFor(nameof(PrevPageCommand))]
    private int _pageNumber = 1;

    [ObservableProperty]
    private int _pageSize = 24; // 与媒体库页一致：6×4 每屏

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedFavoriteCountText))]
    private int _totalCount;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(NextPageCommand))]
    [NotifyPropertyChangedFor(nameof(ShowPager))]
    private int _totalPages;

    /// <summary>分页栏仅在结果超过一页时显示，避免小收藏夹底部多一条空栏</summary>
    public bool ShowPager => TotalPages > 1;

    // ========== 高级筛选状态（由 MediaFilterDialog 写入，收藏夹条件固定不在其内） ==========

    private bool _filterOnlyTopCategory;
    private TopCategory? _filterTopCategoryOverride;
    private List<Category> _filterCategories = new();
    private string? _filterTagName;
    private float? _filterMinRating;
    private DateFilterType? _filterDateType;
    private DateTime? _filterStartDate;
    private DateTime? _filterEndDate;

    /// <summary>是否设置了至少一项高级筛选——AXAML 用此控制筛选小圆点 + 状态条可见</summary>
    [ObservableProperty]
    private bool _hasActiveFilter;

    /// <summary>当前筛选条件的简短摘要</summary>
    [ObservableProperty]
    private string _filterSummary = "";

    // ========== 批量选择态 ==========

    /// <summary>是否进入批量选择模式。true 时卡片左上角 CheckBox 常驻显示，× 隐藏，
    /// header 右侧按钮组从"重命名/删除收藏夹"切到"移除选中(N)/取消选择"。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSingleActions))]
    [NotifyPropertyChangedFor(nameof(ShowBatchActions))]
    private bool _isBatchMode;

    /// <summary>当前选中媒体数。Items 内子项 IsSelected 改变不会自动通知此属性，
    /// 由 ToggleMediaSelection 命令显式触发 OnPropertyChanged。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BatchRemoveText))]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    private int _selectedCount;

    [ObservableProperty]
    private bool _isBatchRemoving;

    public bool ShowSingleActions => !IsBatchMode;
    public bool ShowBatchActions => IsBatchMode;
    public bool HasSelection => SelectedCount > 0;
    public string BatchRemoveText => $"移除 {SelectedCount} 项";

    public string SelectedFavoriteName => SelectedFavorite?.Name ?? "—";
    public string SelectedFavoriteCountText => SelectedFavorite is null
        ? ""
        : $"({TotalCount} 条媒体)";
    public bool CanRenameSelected => SelectedFavorite is { IsDefault: false };
    public bool CanDeleteSelected => SelectedFavorite is { IsDefault: false };

    public FavoritesViewModel(
        ScopedOperation<FavoriteService> favoriteService,
        ScopedOperation<MediaService> mediaService,
        ScopedOperation<TagService> tagService,
        ImageCacheService imageCache)
    {
        _favoriteService = favoriteService;
        _mediaService = mediaService;
        _tagService = tagService;
        _imageCache = imageCache;
        _selectedSort = AvailableSorts[0];
    }

    public override async Task OnEnterAsync()
    {
        await ReloadFavoritesAsync();

        // 默认选中默认收藏夹
        var defaultFav = Favorites.FirstOrDefault(f => f.IsDefault);
        if (defaultFav is not null)
        {
            await SelectFavoriteAsync(defaultFav);
        }
    }

    private async Task ReloadFavoritesAsync()
    {
        try
        {
            var list = await _favoriteService.RunAsync(service => service.GetAllFavoritesAsync());
            Favorites = new ObservableCollection<FavoriteItemViewModel>(
                list.Select(f => new FavoriteItemViewModel(f)));
        }
        catch (Exception ex)
        {
            Log.Error(ex, "加载收藏夹列表失败");
        }
    }

    [RelayCommand]
    private async Task SelectFavoriteAsync(FavoriteItemViewModel? item)
    {
        if (item is null) return;

        // 切换收藏夹强制退出批量态（已选媒体属于旧收藏夹，跨收藏夹批量没意义）
        if (IsBatchMode) ExitBatchMode();

        // 取消旧选中态
        foreach (var f in Favorites) f.IsSelected = false;
        item.IsSelected = true;
        SelectedFavorite = item;

        // 换收藏夹时清空高级筛选（与 Web 端一致：每个收藏夹从干净状态开始），排序保留
        ResetFilterState();
        PageNumber = 1;
        await LoadMediasAsync();
    }

    /// <summary>
    /// 按当前 收藏夹 + 排序 + 筛选 + 分页 加载媒体（走 MediaService.GetPagedMediaList，
    /// 与 Web 端 MediaShownView 同一条查询路径，收藏时间排序在 Core 层实现）。
    /// </summary>
    private async Task LoadMediasAsync()
    {
        if (SelectedFavorite is null)
        {
            Items = new ObservableCollection<MediaCardViewModel>();
            TotalCount = 0;
            TotalPages = 0;
            ShowEmpty = true;
            return;
        }

        IsLoading = true;
        try
        {
            var effectiveTop = _filterOnlyTopCategory ? _filterTopCategoryOverride : null;

            var parameters = new MediaQueryParameters
            {
                FavoriteNames = new List<string> { SelectedFavorite.Name },
                TopCategory = effectiveTop,
                FilterByTopCategoryOnly = _filterOnlyTopCategory || _filterCategories.Count == 0,
                Categories = _filterCategories.Count > 0 ? _filterCategories : null,
                TagNames = string.IsNullOrEmpty(_filterTagName) ? null : new List<string> { _filterTagName },
                MinRating = _filterMinRating,
                DateType = _filterDateType,
                StartDate = _filterStartDate,
                EndDate = _filterEndDate,
                SortOption = SelectedSort.Option,
                PageNumber = PageNumber,
                PageSize = PageSize,
            };

            // 同步调（DbContext 非线程安全）；分页 24 条 + AsNoTracking + Includes
            var paged = _mediaService.Run(service => service.GetPagedMediaList(parameters));
            Items = new ObservableCollection<MediaCardViewModel>(
                paged.Select(m => new MediaCardViewModel(m, _imageCache)));
            TotalCount = paged.TotalItemCount;
            TotalPages = paged.PageCount;
            ShowEmpty = Items.Count == 0;

            await Task.CompletedTask;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "加载收藏夹媒体失败：{Id}", SelectedFavorite?.Id);
            Items = new ObservableCollection<MediaCardViewModel>();
            TotalCount = 0;
            TotalPages = 0;
            ShowEmpty = true;
        }
        finally
        {
            IsLoading = false;
        }
    }

    // 排序切换：回到第 1 页并重新加载
    partial void OnSelectedSortChanged(SortChoice value)
    {
        if (SelectedFavorite is null) return;
        PageNumber = 1;
        _ = LoadMediasAsync();
    }

    [RelayCommand(CanExecute = nameof(CanGoNextPage))]
    private Task NextPageAsync()
    {
        PageNumber++;
        return LoadMediasAsync();
    }

    [RelayCommand(CanExecute = nameof(CanGoPrevPage))]
    private Task PrevPageAsync()
    {
        PageNumber--;
        return LoadMediasAsync();
    }

    private bool CanGoNextPage() => PageNumber < TotalPages;
    private bool CanGoPrevPage() => PageNumber > 1;

    /// <summary>
    /// 弹 MediaFilterDialog 多维筛选（隐藏收藏夹段——当前收藏夹即固定条件）；
    /// 应用 → 写回私有筛选字段 + 回第 1 页重载，取消则不动。
    /// </summary>
    [RelayCommand]
    private async Task OpenFilterAsync()
    {
        if (SelectedFavorite is null) return;
        try
        {
            var allTags = await _tagService.RunAsync(service => service.GetAllTagsAsync());

            var result = await MediaFilterDialog.ShowAsync(
                currentTopCategory: TopCategory.Unknown,
                allTags: allTags,
                allFavorites: Array.Empty<Favorite>(),
                initialOnlyTop: _filterOnlyTopCategory,
                initialSelectedTopFilter: _filterTopCategoryOverride ?? TopCategory.Unknown,
                initialSelectedCategories: _filterCategories,
                initialSelectedTagName: _filterTagName,
                initialSelectedFavoriteName: null,
                initialMinRating: _filterMinRating,
                initialDateFilterType: _filterDateType?.ToString() ?? "ReleaseDate",
                initialStartDate: _filterStartDate,
                initialEndDate: _filterEndDate,
                showFavoriteFilter: false);

            if (result is null) return; // 取消

            _filterOnlyTopCategory = result.OnlyTopCategory;
            _filterTopCategoryOverride = result.SelectedTopCategoryFilter == TopCategory.Unknown
                ? null
                : result.SelectedTopCategoryFilter;
            _filterCategories = result.SelectedCategories.ToList();
            _filterTagName = result.SelectedTagName;
            _filterMinRating = result.MinRating;
            _filterDateType = Enum.TryParse<DateFilterType>(result.DateFilterType, out var dt) ? dt : null;
            _filterStartDate = result.StartDate;
            _filterEndDate = result.EndDate;

            RefreshFilterSummary();
            PageNumber = 1;
            await LoadMediasAsync();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "收藏夹页 OpenFilterAsync 失败");
        }
    }

    /// <summary>清除全部高级筛选条件（排序不动）。</summary>
    [RelayCommand]
    private async Task ClearFilterAsync()
    {
        if (!HasActiveFilter) return;

        ResetFilterState();
        PageNumber = 1;
        await LoadMediasAsync();
    }

    private void ResetFilterState()
    {
        _filterOnlyTopCategory = false;
        _filterTopCategoryOverride = null;
        _filterCategories = new List<Category>();
        _filterTagName = null;
        _filterMinRating = null;
        _filterDateType = null;
        _filterStartDate = null;
        _filterEndDate = null;
        HasActiveFilter = false;
        FilterSummary = "";
    }

    private void RefreshFilterSummary()
    {
        var pieces = new List<string>();
        if (_filterOnlyTopCategory && _filterTopCategoryOverride.HasValue)
            pieces.Add("类型");
        if (_filterCategories.Count > 0)
            pieces.Add($"分类×{_filterCategories.Count}");
        if (!string.IsNullOrEmpty(_filterTagName))
            pieces.Add("标签");
        if (_filterMinRating.HasValue)
            pieces.Add($"≥{_filterMinRating}星");
        if (_filterStartDate.HasValue || _filterEndDate.HasValue)
            pieces.Add("日期");

        HasActiveFilter = pieces.Count > 0;
        FilterSummary = pieces.Count == 0 ? "" : $"已筛选：{string.Join(" · ", pieces)}";
    }

    [RelayCommand]
    private async Task NewFavoriteAsync()
    {
        // 不允许与已有收藏夹重名（包括默认收藏夹）
        var existingNames = Favorites.Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var name = await InputDialog.ShowAsync(
            title: "新建收藏夹",
            message: "起一个名字（可以稍后重命名）",
            placeholder: "例如：游戏精选 / 想看 / 已通关...",
            confirmText: "创建",
            maxLength: 64,
            validate: v => !existingNames.Contains(v));
        if (string.IsNullOrEmpty(name)) return;

        try
        {
            await _favoriteService.RunAsync(service => service.AddFavoriteAsync(new Favorite { Name = name }));
            await ReloadFavoritesAsync();
            // 选中新建的收藏夹（按名字找，避免依赖 Last 顺序）
            var newOne = Favorites.FirstOrDefault(f => f.Name == name);
            if (newOne is not null) await SelectFavoriteAsync(newOne);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "新建收藏夹失败");
        }
    }

    [RelayCommand(CanExecute = nameof(CanRenameSelected))]
    private async Task RenameSelectedAsync()
    {
        if (SelectedFavorite is null || SelectedFavorite.IsDefault) return;
        var item = SelectedFavorite;

        var existingNames = Favorites
            .Where(f => f.Id != item.Id)
            .Select(f => f.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var newName = await InputDialog.ShowAsync(
            title: "重命名收藏夹",
            message: $"将「{item.Name}」改为新名字",
            initialValue: item.Name,
            confirmText: "保存",
            maxLength: 64,
            validate: v => !existingNames.Contains(v) && v != item.Name);
        if (string.IsNullOrEmpty(newName) || newName == item.Name) return;

        try
        {
            // FavoriteService.UpdateFavoriteAsync 接收 Favorite 实例（id + 新 name）
            await _favoriteService.RunAsync(service => service.UpdateFavoriteAsync(new Favorite { Id = item.Id, Name = newName }));
            await ReloadFavoritesAsync();
            // 重命名后选中态可能丢（实例换了）—— 按 Id 找回
            var refreshed = Favorites.FirstOrDefault(f => f.Id == item.Id);
            if (refreshed is not null) await SelectFavoriteAsync(refreshed);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "重命名收藏夹失败：{Id}", item.Id);
            await FailureDialog.ShowAsync("收藏夹没有重命名", ex);
        }
    }

    [RelayCommand]
    private async Task RemoveMediaFromFavoriteAsync(MediaCardViewModel? media)
    {
        if (media is null || SelectedFavorite is null) return;
        var fav = SelectedFavorite;

        // 默认收藏夹的"移除"语义有歧义——意味着取消所有收藏？这里仍然走 RemoveMediaFromFavoriteAsync
        // （仅解除该 media 与默认收藏夹的关联），但用户可能没意识到——保持一致即可
        var confirmed = await NineKgConfirmDialog.ShowAsync(null,
            title: "从收藏夹移除",
            message: $"将「{media.Title}」从「{fav.Name}」中移除。**媒体本身不会被删除**，仅解除关联。",
            intent: DialogIntent.Destructive,
            targetName: media.Title,
            confirmText: "确认移除");
        if (!confirmed) return;

        try
        {
            await _favoriteService.RunAsync(service => service.RemoveMediaFromFavoriteAsync(fav.Id, media.Id));
            // 同步左侧 count chip：从底层 Favorite.Medias 集合移除对应项 + 通知 VM
            var src = fav.Favorite.Medias?.FirstOrDefault(m => m.Id == media.Id);
            if (src is not null) fav.Favorite.Medias!.Remove(src);
            fav.NotifyMediaCountChanged();
            Log.Information("已从收藏夹移除媒体：FavoriteId={FavoriteId}, MediaId={MediaId}", fav.Id, media.Id);

            // 重新加载当前页（后页媒体会顶上来；若当前页被移空则回退一页）
            if (Items.Count == 1 && PageNumber > 1) PageNumber--;
            await LoadMediasAsync();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "从收藏夹移除媒体失败：FavoriteId={FavoriteId}, MediaId={MediaId}", fav.Id, media.Id);
        }
    }

    [RelayCommand(CanExecute = nameof(CanDeleteSelected))]
    private async Task DeleteSelectedAsync()
    {
        if (SelectedFavorite is null || SelectedFavorite.IsDefault) return;
        var item = SelectedFavorite;

        var confirmed = await NineKgConfirmDialog.ShowAsync(null,
            title: "删除收藏夹",
            message: $"将解除 {item.MediaCount} 条媒体与「{item.Name}」的关联。**媒体本身不会被删除**。",
            intent: DialogIntent.Destructive,
            targetName: item.Name,
            confirmText: "确认删除");
        if (!confirmed) return;

        try
        {
            await _favoriteService.RunAsync(service => service.RemoveFavoriteAsync(item.Id));
            await ReloadFavoritesAsync();

            // 删完后切回默认收藏夹
            var defaultFav = Favorites.FirstOrDefault(f => f.IsDefault);
            if (defaultFav is not null) await SelectFavoriteAsync(defaultFav);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "删除收藏夹失败：{Id}", item.Id);
        }
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        await ReloadFavoritesAsync();
        if (SelectedFavorite is not null)
        {
            // 找到对应新实例（reload 后 VM 实例换了）
            var match = Favorites.FirstOrDefault(f => f.Id == SelectedFavorite.Id);
            if (match is not null) await SelectFavoriteAsync(match);
        }
    }

    // ==================== 批量选择 / 移除 ====================

    /// <summary>进入批量选择模式。所有卡片显左上角 CheckBox，× 隐藏，header 切换按钮组。</summary>
    [RelayCommand]
    private void EnterBatchMode()
    {
        if (IsBatchMode) return;
        foreach (var m in Items) m.IsSelected = false;
        SelectedCount = 0;
        IsBatchMode = true;
    }

    /// <summary>退出批量选择模式 + 清空选中。</summary>
    [RelayCommand]
    private void ExitBatchMode()
    {
        if (!IsBatchMode) return;
        foreach (var m in Items) m.IsSelected = false;
        SelectedCount = 0;
        IsBatchMode = false;
    }

    /// <summary>批量态下点卡片 → 切换该 media 的选中状态。子项 IsSelected 改变后
    /// 显式 OnPropertyChanged(SelectedCount) 让 header 按钮文案 / 启用态实时更新。</summary>
    [RelayCommand]
    private void ToggleMediaSelection(MediaCardViewModel? media)
    {
        if (media is null || !IsBatchMode) return;
        media.IsSelected = !media.IsSelected;
        SelectedCount = Items.Count(i => i.IsSelected);
    }

    /// <summary>批量移除选中媒体——弹 DestructiveBatch confirm → 循环调 service。</summary>
    [RelayCommand]
    private async Task BatchRemoveSelectedAsync()
    {
        if (!IsBatchMode || SelectedFavorite is null || IsBatchRemoving) return;
        var selected = Items.Where(i => i.IsSelected).ToList();
        if (selected.Count == 0) return;

        var fav = SelectedFavorite;
        var confirmed = await NineKgConfirmDialog.ShowAsync(null,
            title: "批量从收藏夹移除",
            message: $"将解除 {selected.Count} 条媒体与「{fav.Name}」的关联。**媒体本身不会被删除**。",
            intent: DialogIntent.DestructiveBatch,
            affectedCount: selected.Count,
            targetItems: selected.Take(20).Select(m => m.Title).ToList(),
            confirmText: "确认移除");
        if (!confirmed) return;

        IsBatchRemoving = true;
        var wholePageRemoved = selected.Count == Items.Count;
        try
        {
            var removedCount = 0;
            foreach (var media in selected)
            {
                try
                {
                    await _favoriteService.RunAsync(service => service.RemoveMediaFromFavoriteAsync(fav.Id, media.Id));
                    removedCount++;
                    var src = fav.Favorite.Medias?.FirstOrDefault(m => m.Id == media.Id);
                    if (src is not null) fav.Favorite.Medias!.Remove(src);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "批量移除中单项失败：FavoriteId={FavoriteId}, MediaId={MediaId}", fav.Id, media.Id);
                }
            }
            fav.NotifyMediaCountChanged();
            Log.Information("批量从收藏夹移除完成：FavoriteId={FavoriteId}, Count={Count}", fav.Id, removedCount);
        }
        finally
        {
            IsBatchRemoving = false;
            ExitBatchMode();
        }

        // 重新加载当前页（若当前页全部被移除则回退到上一页）
        if (PageNumber > 1 && wholePageRemoved) PageNumber--;
        await LoadMediasAsync();
    }
}
