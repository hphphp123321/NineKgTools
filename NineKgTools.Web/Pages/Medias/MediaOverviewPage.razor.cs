using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using MudBlazor;
using NineKgTools.Components.Medias;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Services.Media.QueryParameters;
using NineKgTools.Utils;

namespace NineKgTools.Pages.Medias;

public partial class MediaOverviewPage : ComponentBase
{
    [Inject] private ManualAddMediaHelper ManualAdd { get; set; } = null!;
    [Inject] private IDbContextFactory<MediaDbContext> DbContextFactory { get; set; } = null!;
    [Inject] private NavigationManager NavigationManager { get; set; } = null!;

    [Parameter] public string? Category { get; set; }

    // 状态
    private TopCategory? _selectedCategory;
    private int _mediaShownViewKey = 0; // 用于强制刷新 MediaShownView
    private bool _isTransitioning = false; // 分类切换过渡动画状态
    private bool _isLoadingStats = true; // 统计数据加载状态

    // 统计数据
    private int _totalCount;
    private bool _statsFailed;
    private bool IsLibraryEmpty => !_isLoadingStats && !_statsFailed && _totalCount == 0;
    private readonly Dictionary<TopCategory, int> _categoryCounts = new();

    // 作品入库时必须选定类型，所以这里没有“未知”
    private static readonly TopCategory[] Categories =
        TopCategoryExtensions.All.Where(c => c != TopCategory.Unknown).ToArray();

    private string FormatCount(int count) => _statsFailed ? "—" : count.ToString();

    // 查询参数
    private MediaQueryParameters _queryParams = new()
    {
        SortOption = MediaSortOption.StoreDateDesc
    };

    // UI 属性
    private string _pageTitle => _selectedCategory.HasValue
        ? _selectedCategory.Value.GetCnName()
        : "媒体库";

    private string _mediaViewTitle => _selectedCategory.HasValue
        ? _selectedCategory.Value.GetCnName()
        : "全部媒体";

    private string _selectedIcon => _selectedCategory.HasValue
        ? MediaUIHelper.GetCategoryIcon(_selectedCategory.Value)
        : Icons.Material.Filled.Dashboard;

    private Color _selectedColor => _selectedCategory.HasValue
        ? MediaUIHelper.GetMediaColor(_selectedCategory.Value)
        : Color.Primary;

    protected override async Task OnInitializedAsync()
    {
        // 解析 URL 参数中的分类
        ParseCategoryFromUrl();
        await LoadStatistics();
    }

    protected override async Task OnParametersSetAsync()
    {
        // URL 参数变化时更新
        var oldCategory = _selectedCategory;
        ParseCategoryFromUrl();
        if (oldCategory != _selectedCategory)
        {
            UpdateQueryParams();
        }
    }

    private void ParseCategoryFromUrl()
    {
        if (string.IsNullOrEmpty(Category))
        {
            _selectedCategory = null;
            return;
        }

        _selectedCategory = Category.ToLower() switch
        {
            "video" or "videos" => TopCategory.Video,
            "audio" or "audios" => TopCategory.Audio,
            "picture" or "pictures" => TopCategory.Picture,
            "text" or "texts" => TopCategory.Text,
            "game" or "games" => TopCategory.Game,
            _ => null
        };
    }

    private async Task LoadStatistics()
    {
        _isLoadingStats = true;
        _statsFailed = false;
        try
        {
            // 获取各分类统计
            await using var db = await DbContextFactory.CreateDbContextAsync();
            var stats = await db.Medias
                .GroupBy(m => m.Category.TopCategory)
                .Select(g => new { Category = g.Key, Count = g.Count() })
                .ToListAsync();

            _categoryCounts.Clear();
            foreach (var s in stats)
                _categoryCounts[s.Category] = s.Count;
            _totalCount = stats.Sum(s => s.Count);

            UpdateQueryParams();
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "加载媒体统计数据失败");
            _statsFailed = true;
        }
        finally
        {
            _isLoadingStats = false;
        }
    }

    private async Task SelectCategory(TopCategory? category)
    {
        if (_selectedCategory == category) return;

        // 触发淡出动画
        _isTransitioning = true;
        StateHasChanged();

        // 等待淡出完成（需与 CSS transition duration 一致）
        await Task.Delay(160);

        _selectedCategory = category;
        _isTransitioning = false; // 先解除过渡状态，后续 StateHasChanged 会触发淡入
        UpdateQueryParams();

        // 更新 URL
        var url = category.HasValue
            ? $"/media/overview/{category.Value.ToString().ToLower()}"
            : "/media/overview";
        NavigationManager.NavigateTo(url, replace: true);
    }

    private void UpdateQueryParams()
    {
        _queryParams = new MediaQueryParameters
        {
            TopCategory = _selectedCategory,
            SortOption = MediaSortOption.StoreDateDesc
        };
        _mediaShownViewKey++; // 强制刷新 MediaShownView
        StateHasChanged();
    }

    private string GetCategoryCardClass(TopCategory? category)
    {
        var isSelected = _selectedCategory == category;
        var baseClass = "pa-4 cursor-pointer card-stat";

        if (isSelected)
        {
            var colorSuffix = category.HasValue
                ? GetColorSuffix(MediaUIHelper.GetMediaColor(category.Value))
                : "primary";
            return $"{baseClass} card-bordered-{colorSuffix}";
        }

        return baseClass;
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
}
