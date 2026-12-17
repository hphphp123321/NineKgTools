using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Tasks.Interfaces;
using NineKgTools.Core.Services.Websites;

namespace NineKgTools.Desktop.Tests;

/// <summary>只注册在测试宿主中，不访问网络。</summary>
public sealed class ExampleWebsite(Config config) : MetadataWebsiteProvider(config, ExampleWebsite.Site)
{
    public static WebsiteDefinition Site { get; } = new("ExampleAudio", [TopCategory.Audio], new ExampleId());

    private sealed class ExampleId : IWebsiteIdValidator
    {
        public bool IsValidId(string id) => id.Length == 6 && id.StartsWith("EA-", StringComparison.Ordinal) &&
            id.AsSpan(3).IndexOfAnyExceptInRange('0', '9') < 0;
        public string GetIdFormat() => "EA- 加三位数字";
        public string GetIdExample() => "EA-123";
    }

    public override Task<WorkMetadata?> GetWorkAsync(WebsiteQuery query,
        IProgressReporter? progressReporter = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Site.IsValidId(query.ExternalId)) return Task.FromResult<WorkMetadata?>(null);
        var category = StaticCategories.OtherAudio;
        var audio = new WorkDetails.Audio([], [], [], [], []);
        return Task.FromResult<WorkMetadata?>(new WorkMetadata(Name, query.ExternalId, $"Example album {query.ExternalId}", audio)
        {
            CategoryId = category.Id, CategoryName = category.Name, Category = category.TopCategory,
            Summary = "", Description = ""
        });
    }
}
