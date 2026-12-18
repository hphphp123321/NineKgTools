using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using MudBlazor;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Search;
using NineKgTools.Utils;
using NineKgTools.Core.Services.Configs;

namespace NineKgTools.Components.Search;

public partial class SearchResultPreview : ComponentBase
{
    [Inject] private NavigationManager Navigation { get; set; } = null!;
    
    [Parameter] public GlobalSearchResult? SearchResult { get; set; }
    [Parameter] public EventCallback OnViewAllResults { get; set; }
    [Parameter] public EventCallback<string> OnItemClick { get; set; }
    [Parameter] public int MaxItemsPerSection { get; set; } = 3;
    
    /// <summary>
    /// 获取媒体海报URL
    /// </summary>
    protected string GetMediaPosterUrl(MediaBase media)
    {
        // 使用 Poster 属性获取图片URL
        if (media.Poster != null)
        {
            return media.Poster.GetImageUrl();
        }
        return StaticStrings.ImageNotFound;
    }
    
    [Inject] private Config Config { get; set; } = null!;

    private RenderFragment Highlight(string text, SearchHighlight? highlight) => builder =>
    {
        if (highlight is not { } hit)
        {
            builder.AddContent(0, text);
            return;
        }

        var element = Config.Search.TextSearch.HighlightTag switch
        {
            "<strong>" => "strong", "<em>" => "em", "<b>" => "b", "<i>" => "i", _ => "mark"
        };
        builder.AddContent(1, text[..hit.Start]);
        builder.OpenElement(2, element);
        builder.AddContent(3, text.Substring(hit.Start, hit.Length));
        builder.CloseElement();
        builder.AddContent(4, text[(hit.Start + hit.Length)..]);
    };

    /// <summary>
    /// 获取匹配类型颜色
    /// </summary>
    protected Color GetMatchTypeColor(SearchMatchType matchType)
    {
        return matchType switch
        {
            SearchMatchType.Exact => Color.Success,
            SearchMatchType.Fuzzy => Color.Warning,
            SearchMatchType.Contains => Color.Info,
            SearchMatchType.Vector => Color.Secondary,
            SearchMatchType.Alias => Color.Primary,
            SearchMatchType.Description => Color.Tertiary,
            _ => Color.Default
        };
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
            _ => "其他"
        };
    }
    
    /// <summary>
    /// 处理项目点击事件
    /// </summary>
    protected async Task HandleItemClick(string itemId, string itemType)
    {
        if (OnItemClick.HasDelegate)
        {
            await OnItemClick.InvokeAsync($"{itemType}:{itemId}");
        }
    }
    
    /// <summary>
    /// 导航到媒体详情页面
    /// </summary>
    protected void NavigateToMedia(int mediaId)
    {
        Navigation.NavigateTo($"/media/{mediaId}");
        Navigation.Refresh();
    }
    
    /// <summary>
    /// 导航到标签页面
    /// </summary>
    protected void NavigateToTag(int tagId)
    {
        Navigation.NavigateTo($"/tag/{tagId}");
    }
    
    /// <summary>
    /// 导航到社团页面
    /// </summary>
    protected void NavigateToCircle(int circleId)
    {
        Navigation.NavigateTo($"/circles/{circleId}");
    }
    
    /// <summary>
    /// 导航到创作者页面
    /// </summary>
    protected void NavigateToCreator(int creatorId)
    {
        Navigation.NavigateTo($"/creators/{creatorId}");
    }
    
    /// <summary>
    /// 更新搜索结果
    /// </summary>
    public void UpdateResult(GlobalSearchResult? result)
    {
        SearchResult = result;
        StateHasChanged();
    }
}