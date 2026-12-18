namespace NineKgTools.Core.Models.Search;

/// <summary>
/// 搜索结果项
/// </summary>
public class SearchResultItem<T>
{
    /// <summary>
    /// 搜索到的实体
    /// </summary>
    public T Entity { get; set; } = default!;
    
    /// <summary>
    /// 相关性分数 (0-1)
    /// </summary>
    public double RelevanceScore { get; set; }
    
    /// <summary>
    /// 匹配类型
    /// </summary>
    public SearchMatchType MatchType { get; set; }
    
    /// <summary>
    /// 匹配详情
    /// </summary>
    public string? MatchDetails { get; set; }
    
    public SearchHighlight? Highlight { get; set; }
}

/// <summary>
/// 搜索匹配类型
/// </summary>
public enum SearchMatchType
{
    /// <summary>
    /// 精确匹配
    /// </summary>
    Exact,
    
    /// <summary>
    /// 模糊匹配
    /// </summary>
    Fuzzy,
    
    /// <summary>
    /// 包含匹配
    /// </summary>
    Contains,
    
    /// <summary>
    /// 向量语义匹配
    /// </summary>
    Vector,
    
    /// <summary>
    /// 别名匹配
    /// </summary>
    Alias,
    
    /// <summary>
    /// 描述匹配
    /// </summary>
    Description
}

/// <summary>标题或名称中命中关键词的位置。界面负责渲染文本。</summary>
public readonly record struct SearchHighlight(int Start, int Length);
