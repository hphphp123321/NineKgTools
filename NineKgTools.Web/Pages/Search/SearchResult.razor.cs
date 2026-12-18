using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using MudBlazor;
using NineKgTools.Components.Search;
using NineKgTools.Core.Models.Search;
using NineKgTools.Core.Services.Search;
using Serilog;

namespace NineKgTools.Pages.Search;

public partial class SearchResult : ComponentBase, IDisposable
{
    [Inject] protected GlobalSearchService GlobalSearchService { get; set; } = null!;
    [Inject] protected NavigationManager NavigationManager { get; set; } = null!;
    [Inject] protected IDialogService DialogService { get; set; } = null!;
    [Inject] protected ISnackbar Snackbar { get; set; } = null!;
    
    // 搜索状态
    protected GlobalSearchOptions _searchOptions = new();
    protected GlobalSearchResult? _searchResult;
    private const int MediaPageSize = 24;
    private int _mediaPage = 1;
    private int MediaPageCount => ((_searchResult?.MediaResults.Count ?? 0) + MediaPageSize - 1) / MediaPageSize;
    protected string _currentQuery = string.Empty;
    protected bool _isLoading = false;
    protected string _errorMessage = string.Empty;
    protected bool _disposed = false;
    
    // 取消令牌
    private CancellationTokenSource? _searchCancellationTokenSource;

    // 在搜索页内使用顶部搜索框时，Blazor 会复用当前页面实例。
    [SupplyParameterFromQuery(Name = "q")] private string? SearchTerm { get; set; }
    private string? _lastUri;

    protected override async Task OnParametersSetAsync()
    {
        // 预渲染和交互阶段使用不同组件实例。只有交互实例可以发出外部嵌入请求。
        if (!RendererInfo.IsInteractive)
        {
            _isLoading = !string.IsNullOrWhiteSpace(SearchTerm);
            return;
        }
        if (_lastUri == NavigationManager.Uri) return;
        _lastUri = NavigationManager.Uri;
        _searchOptions = SearchUrl.Read(new Uri(_lastUri));
        _currentQuery = _searchOptions.Query;
        if (!string.IsNullOrWhiteSpace(_currentQuery))
            await ExecuteSearchInternal();
        else
        {
            _searchCancellationTokenSource?.Cancel();
            _errorMessage = string.Empty;
            _searchResult = null;
        }
    }

    private void UpdateUrlParameters()
    {
        var path = SearchUrl.Build(_searchOptions);
        _lastUri = NavigationManager.ToAbsoluteUri(path).AbsoluteUri;
        NavigationManager.NavigateTo(path, replace: true);
    }

    /// <summary>
    /// 执行搜索
    /// </summary>
    protected async Task ExecuteSearch()
    {
        if (string.IsNullOrWhiteSpace(_currentQuery))
        {
            Snackbar.Add("请输入搜索关键词", Severity.Warning);
            return;
        }
        
        _searchOptions.Query = _currentQuery.Trim();
        UpdateUrlParameters();
        await ExecuteSearchInternal();
    }

    /// <summary>
    /// 内部搜索执行方法
    /// </summary>
    protected async Task ExecuteSearchInternal()
    {
        if (_disposed) return;
        _searchCancellationTokenSource?.Cancel();
        using var source = new CancellationTokenSource();
        _searchCancellationTokenSource = source;
        _isLoading = true;
        _mediaPage = 1;
        _errorMessage = string.Empty;
        _searchResult = null;
        try
        {
            var result = await GlobalSearchService.SearchAsync(_searchOptions, source.Token);
            if (source.IsCancellationRequested) return;
            if (result.ErrorMessage != null) _errorMessage = result.ErrorMessage;
            else _searchResult = result;
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        finally
        {
            if (_searchCancellationTokenSource == source)
            {
                _searchCancellationTokenSource = null;
                _isLoading = false;
            }
        }
    }

    /// <summary>
    /// 刷新搜索
    /// </summary>
    protected async Task RefreshSearch()
    {
        if (!string.IsNullOrWhiteSpace(_searchOptions.Query))
        {
            await ExecuteSearchInternal();
        }
    }

    /// <summary>
    /// 处理搜索框键盘事件
    /// </summary>
    protected async Task OnSearchKeyDown(KeyboardEventArgs args)
    {
        if (args.Key == "Enter")
        {
            await ExecuteSearch();
        }
    }

    /// <summary>
    /// 切换实体类型
    /// </summary>
    protected async Task ToggleEntityType(SearchEntityTypes entityType)
    {
        if (_searchOptions.EntityTypes.HasFlag(entityType))
        {
            _searchOptions.EntityTypes &= ~entityType;
        }
        else
        {
            _searchOptions.EntityTypes |= entityType;
        }
        
        // 至少保留一个类型
        if (_searchOptions.EntityTypes == SearchEntityTypes.None)
        {
            _searchOptions.EntityTypes = entityType;
        }
        
        await SearchOptionsChanged();
    }

    /// <summary>
    /// 启用向量搜索
    /// </summary>
    protected async Task EnableVectorSearch()
    {
        _searchOptions.EnableVectorSearch = true;
        await SearchOptionsChanged();
    }

    private async Task SearchOptionsChanged()
    {
        UpdateUrlParameters();
        
        if (!string.IsNullOrWhiteSpace(_searchOptions.Query))
        {
            await ExecuteSearchInternal();
        }
    }

    /// <summary>
    /// 打开筛选器对话框
    /// </summary>
    protected async Task OpenFilterDialog()
    {
        try
        {
            var parameters = new DialogParameters<SearchFilterDialog>
            {
                { x => x.InitialOptions, _searchOptions }
            };
            
            var options = new DialogOptions
            {
                CloseButton = true,
                MaxWidth = MaxWidth.Medium,
                FullWidth = true,
                CloseOnEscapeKey = true
            };
            
            var dialog = await DialogService.ShowAsync<SearchFilterDialog>("搜索筛选", parameters, options);
            var result = await dialog.Result;
            
            if (result is { Canceled: false } && result.Data is GlobalSearchOptions newOptions && !_disposed)
            {
                _searchOptions = newOptions;
                _searchOptions.Query = _currentQuery; // 保持当前查询
                
                UpdateUrlParameters();
                
                // 如果有查询，重新搜索
                if (!string.IsNullOrWhiteSpace(_searchOptions.Query))
                {
                    await ExecuteSearchInternal();
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "打开搜索筛选器失败");
            Snackbar.Add("打开筛选器失败", Severity.Error);
        }
    }

    /// <summary>
    /// 获取匹配类型文本
    /// </summary>
    protected string GetMatchTypeText(SearchMatchType matchType)
    {
        return matchType switch
        {
            SearchMatchType.Exact => "精确",
            SearchMatchType.Fuzzy => "模糊",
            SearchMatchType.Contains => "包含",
            SearchMatchType.Vector => "语义",
            SearchMatchType.Alias => "别名",
            SearchMatchType.Description => "描述",
            _ => "未知"
        };
    }

    /// <summary>
    /// 导航到标签页面
    /// </summary>
    protected void NavigateToTag(int tagId)
    {
        NavigationManager.NavigateTo($"/tag/{tagId}");
    }

    /// <summary>
    /// 导航到社团页面
    /// </summary>
    protected void NavigateToCircle(int circleId)
    {
        NavigationManager.NavigateTo($"/circle/{circleId}");
    }

    /// <summary>
    /// 导航到创作者页面
    /// </summary>
    protected void NavigateToCreator(int creatorId)
    {
        NavigationManager.NavigateTo($"/creator/{creatorId}");
    }

    public void Dispose()
    {
        _disposed = true;
        _searchCancellationTokenSource?.Cancel();
        GC.SuppressFinalize(this);
    }
}
