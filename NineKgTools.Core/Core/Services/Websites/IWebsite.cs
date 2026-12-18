using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services.Tasks.Interfaces;

namespace NineKgTools.Core.Services.Websites;

/// <summary>查询仅包含文件名、推测分类和可选的直查 ID。站点无需接触本地来源或数据库实体。</summary>
public sealed record WebsiteQuery(string FileName, TopCategory Category, string? ExternalId = null);

public interface IWebsite
{
    WebsiteDefinition Definition { get; }

    /// <summary>未命中返回 null。直查命中须返回请求的作品，查询失败或取消则抛出异常。</summary>
    Task<WorkMetadata?> GetWorkAsync(WebsiteQuery query,
        IProgressReporter? progressReporter = null, CancellationToken cancellationToken = default);
}
