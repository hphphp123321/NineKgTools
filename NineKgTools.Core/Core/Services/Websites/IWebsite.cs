using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services.Tasks.Interfaces;
using Serilog;

namespace NineKgTools.Core.Services.Websites;

/// <summary>查询仅包含文件名、推测分类和可选的直查 ID。站点无需接触本地来源或数据库实体。</summary>
/// <param name="IsFolder">文件夹没有扩展名，名字里的点（例如“Dr.Stone”）是作品名的一部分。</param>
public sealed record WebsiteQuery(string FileName, TopCategory Category, string? ExternalId = null, bool IsFolder = false)
{
    /// <summary>不含扩展名的名字，用来搜索和比较。</summary>
    public string Name => IsFolder ? FileName : Path.GetFileNameWithoutExtension(FileName);

    /// <summary>只用来核对的一页最多等多久。整个站点有时限，在这里一直等下去，已经读到的作品也会跟着丢掉。</summary>
    public TimeSpan CrossCheckLimit { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>读一页只用来核对的内容，例如同名的另一部、另一种语言的名字。没有读到时返回 <paramref name="otherwise"/>，不影响已经读到的作品。</summary>
    internal async Task<T> CrossCheckAsync<T>(string page, Func<CancellationToken, Task<T>> read, T otherwise, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(CrossCheckLimit);
        try { return await read(limit.Token); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Log.Warning(ex, "没有读到 {Page}", page);
            return otherwise;
        }
    }
}

/// <summary>站点找到的作品，以及它是凭什么找到的。</summary>
public sealed record WebsiteResult(WorkMetadata Work, WorkMatch Match);

public interface IWebsite
{
    WebsiteDefinition Definition { get; }

    /// <summary>未命中返回 null。直查命中须返回请求的作品，查询失败或取消则抛出异常。</summary>
    Task<WebsiteResult?> GetWorkAsync(WebsiteQuery query,
        IProgressReporter? progressReporter = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// 只按名称查找，不读取详情，供用户自己挑选。推测分类可能不对，只用来排序，不筛掉结果。不支持搜索的站点返回空列表。
    /// </summary>
    Task<IReadOnlyList<WorkCandidate>> SearchAsync(WebsiteQuery query, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<WorkCandidate>>([]);
}
