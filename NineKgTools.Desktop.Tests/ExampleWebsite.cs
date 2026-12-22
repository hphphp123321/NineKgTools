using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services.Tasks.Interfaces;
using NineKgTools.Core.Services.Websites;

namespace NineKgTools.Desktop.Tests;

/// <summary>只注册在测试宿主中，不访问网络。</summary>
public sealed class ExampleWebsite : IWebsite
{
    public WebsiteDefinition Definition => Site;
    public static WebsiteDefinition Site { get; } = new("ExampleAudio", [TopCategory.Audio],
        new("EA- 加三位数字", "EA-123", static id => id.Length == 6 && id.StartsWith("EA-", StringComparison.Ordinal) &&
            id.AsSpan(3).IndexOfAnyExceptInRange('0', '9') < 0 ? id : null));

    public Task<WebsiteResult?> GetWorkAsync(WebsiteQuery query,
        IProgressReporter? progressReporter = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Site.NormalizeId(query.ExternalId) == null) return Task.FromResult<WebsiteResult?>(null);
        var category = StaticCategories.OtherAudio;
        var audio = new WorkDetails.Audio([], [], [], [], []);
        var work = new WorkMetadata(Site.Name, query.ExternalId, $"Example album {query.ExternalId}", audio)
        {
            CategoryId = category.Id, CategoryName = category.Name, Category = category.TopCategory,
            Summary = "", Description = ""
        };
        return Task.FromResult<WebsiteResult?>(new WebsiteResult(work, WorkMatch.ById(Site.Name, query.ExternalId)));
    }
}
