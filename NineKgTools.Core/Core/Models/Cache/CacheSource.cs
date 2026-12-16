namespace NineKgTools.Core.Models.Cache;

/// <summary>
/// 缓存来源类型
/// </summary>
public enum CacheSource
{
    /// <summary>
    /// 自动识别产生的缓存
    /// </summary>
    Automatic,

    /// <summary>
    /// 手动识别产生的缓存
    /// </summary>
    Manual,

    /// <summary>
    /// 预加载的缓存
    /// </summary>
    Preloaded,

    /// <summary>
    /// 批量导入的缓存
    /// </summary>
    BatchImport
}
