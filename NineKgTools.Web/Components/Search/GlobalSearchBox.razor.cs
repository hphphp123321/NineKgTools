using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using MudBlazor;
using NineKgTools.Core.Models.Search;
using NineKgTools.Core.Services.Search;
using Serilog;

namespace NineKgTools.Components.Search;

public partial class GlobalSearchBox : ComponentBase, IDisposable
{
    [Inject] protected GlobalSearchService GlobalSearchService { get; set; } = null!;
    [Inject] protected IJSRuntime JSRuntime { get; set; } = null!;
    [Inject] protected IDialogService DialogService { get; set; } = null!;
    [Inject] protected NavigationManager NavigationManager { get; set; } = null!;
    
    // 搜索输入相关状态
    protected string _searchQuery = string.Empty;
    protected string _userInputQuery = string.Empty; // 保存用户实际输入的查询，不被占位符覆盖
    protected string _lastSearchQuery = string.Empty; // 跟踪最后的搜索查询，用于NoItemsTemplate状态判断
    protected bool _isSearching = false;
    protected bool _disposed = false;

    // 中文输入法（IME）组合状态：为 true 时用户还在拼音中间态，
    // MudAutocomplete 的 SearchFunc 每次输入都会被调用，这里用它过滤掉
    // "ren"→"ren'q"→"ren'qi" 这类无意义的中间态搜索。compositionend 时
    // 输入值已经是最终汉字（如"人妻"），MudAutocomplete 会再触发一次 SearchFunc。
    protected bool _isImeComposing = false;
    
    // 搜索结果相关状态
    protected GlobalSearchResult? _currentSearchResult;
    protected GlobalSearchOptions _searchOptions = new();
    private CancellationTokenSource? _suggestions;

    /// <summary>
    /// 搜索建议函数 - 执行搜索并返回结果用于ItemTemplate显示
    /// </summary>
    protected async Task<IEnumerable<string?>?> SearchSuggestions(string value, CancellationToken cancellationToken)
    {
        if (_disposed) return null;

        _suggestions?.Cancel();
        if (_isImeComposing) return [];
        _userInputQuery = value;
        if (string.IsNullOrWhiteSpace(value) || value.Length < 2)
        {
            _currentSearchResult = null;
            _lastSearchQuery = string.Empty;
            return [];
        }

        using var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _suggestions = source;
        _isSearching = true;
        _lastSearchQuery = value;
        _searchOptions.Query = value;
        try
        {
            var result = await GlobalSearchService.SearchAsync(_searchOptions, source.Token);
            if (source.IsCancellationRequested) return null;
            _currentSearchResult = result;
            return result.TotalCount > 0 || result.ErrorMessage != null ? [value] : [];
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { return null; }
        finally
        {
            if (_suggestions == source)
            {
                _suggestions = null;
                _isSearching = false;
                if (!_disposed) StateHasChanged();
            }
        }
    }

    /// <summary>
    /// IME 开始组合输入（用户开始敲拼音/日文罗马字等）。此阶段 MudAutocomplete 每次
    /// 按键都会以中间态文本触发 SearchFunc，SearchSuggestions 会检查这个标志直接返回空。
    /// </summary>
    protected void OnCompositionStart() => _isImeComposing = true;

    /// <summary>
    /// IME 组合结束。此时输入框 value 是最终敲定的汉字，MudAutocomplete 会再触发一次
    /// SearchFunc 用这个最终值去搜索——所以本方法里无需手动触发。
    /// </summary>
    protected void OnCompositionEnd() => _isImeComposing = false;

    /// <summary>
    /// 处理文本变化事件
    /// </summary>
    protected void OnTextChanged(string value)
    {
        if (_disposed) return;

        // 只有当文本不是占位符时才更新用户输入查询
        if (!string.IsNullOrEmpty(value) && value != "search-results" && value != "search-error")
        {
            _userInputQuery = value;
        }
        else if (string.IsNullOrEmpty(value))
        {
            _userInputQuery = string.Empty;
        }
    }

    /// <summary>
    /// 处理键盘事件
    /// </summary>
    protected void OnKeyDown(KeyboardEventArgs args)
    {
        if (_disposed) return;

        if (args.Key == "Enter")
        {
            // 使用用户实际输入的查询，而不是可能被占位符覆盖的_searchQuery
            var queryToUse = !string.IsNullOrWhiteSpace(_userInputQuery) ? _userInputQuery : _searchQuery;
            
            // 清空_searchQuery
            _searchQuery = string.Empty;
            StateHasChanged();
            
            if (!string.IsNullOrWhiteSpace(queryToUse))
            {
                NavigateToSearchResults(queryToUse.Trim());
            }
        }
        else if (args.Key == "Escape")
        {
            _searchQuery = string.Empty;
            _userInputQuery = string.Empty;
            StateHasChanged();
        }
    }
    
    /// <summary>
    /// 执行搜索
    /// </summary>
    protected void OnSearchClicked()
    {
        if (_disposed) return;

        // 使用用户实际输入的查询，而不是可能被占位符覆盖的_searchQuery
        var queryToUse = !string.IsNullOrWhiteSpace(_userInputQuery) ? _userInputQuery : _searchQuery;
        if (!string.IsNullOrWhiteSpace(queryToUse))
        {
            NavigateToSearchResults(queryToUse.Trim());
        }
    }
    
    /// <summary>
    /// 打开筛选器对话框
    /// </summary>
    protected async Task OpenFilterDialog()
    {
        await HandleOpenFilter();
    }
    
    /// <summary>
    /// 处理打开筛选器事件
    /// </summary>
    protected async Task HandleOpenFilter()
    {
        if (_disposed) return;
        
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
                
                // 如果有当前搜索查询，重新搜索应用新筛选
                if (!string.IsNullOrWhiteSpace(newOptions.Query))
                {
                    // 重新执行搜索
                    StateHasChanged();
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "打开搜索筛选器失败");
        }
    }
    
    /// <summary>
    /// 处理查看全部结果事件
    /// </summary>
    protected void HandleViewAllResults()
    {
        // 使用用户实际输入的查询或搜索选项中的查询
        var queryToUse = !string.IsNullOrWhiteSpace(_userInputQuery) ? _userInputQuery : _searchOptions.Query;
        if (!string.IsNullOrWhiteSpace(queryToUse))
        {
            NavigateToSearchResults(queryToUse);
        }
    }
    
    /// <summary>
    /// 处理项目点击事件
    /// </summary>
    protected void HandleItemClick(string itemInfo)
    {
        // 解析项目信息并导航到对应页面
        if (!string.IsNullOrEmpty(itemInfo))
        {
            var parts = itemInfo.Split(':');
            if (parts.Length == 2)
            {
                var itemType = parts[0];
                var itemId = parts[1];
                
                // 根据类型导航到不同页面
                switch (itemType.ToLower())
                {
                    case "media":
                        // NavigationManager.NavigateTo($"/media/{itemId}");
                        break;
                    case "tag":
                        // NavigationManager.NavigateTo($"/tags/{itemId}");
                        break;
                    case "circle":
                        // NavigationManager.NavigateTo($"/circles/{itemId}");
                        break;
                    case "creator":
                        // NavigationManager.NavigateTo($"/creators/{itemId}");
                        break;
                }
            }
        }
        
        StateHasChanged();
    }
    
    /// <summary>
    /// 清除搜索
    /// </summary>
    public void ClearSearch()
    {
        _searchQuery = string.Empty;
        _userInputQuery = string.Empty;
        StateHasChanged();
    }

    /// <summary>
    /// 设置搜索查询
    /// </summary>
    public void SetSearchQuery(string query)
    {
        _searchQuery = query;
        _userInputQuery = query;
        StateHasChanged();
    }
    
    /// <summary>
    /// 导航到搜索结果页面
    /// </summary>
    protected void NavigateToSearchResults(string query) =>
        NavigationManager.NavigateTo(SearchUrl.Build(_searchOptions with { Query = query }));

    /// <summary>
    /// 聚焦到搜索框
    /// </summary>
    public async Task FocusAsync()
    {
        try
        {
            await JSRuntimeExtensions.InvokeVoidAsync(JSRuntime, "focusElement", ".search-autocomplete input");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "聚焦搜索框失败");
        }
    }
    
    public void Dispose()
    {
        _disposed = true;
        _suggestions?.Cancel();
        GC.SuppressFinalize(this);
    }
}