using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services.Tasks.Interfaces;
using NineKgTools.Core.Services.Websites;

namespace NineKgTools.Web.Tests;

/// <summary>替身站点，目录由测试给出，不访问网络。</summary>
internal sealed class ExampleSite : IWebsite
{
    public WebsiteDefinition Definition { get; } = new("Example",
        [TopCategory.Video, TopCategory.Audio, TopCategory.Picture, TopCategory.Text, TopCategory.Game],
        new("EX- 加数字", "EX-1", static id => id.StartsWith("EX-", StringComparison.Ordinal) ? id : null), EnabledByDefault: true,
        ReadLink: WebsiteDefinition.LinkUnder("work", "example.invalid"));

    /// <summary>编号和标题。</summary>
    public Dictionary<string, string> Works { get; } = [];
    /// <summary>按名称搜不到、只能用编号或地址打开的作品。</summary>
    public HashSet<string> Unlisted { get; } = [];
    /// <summary>答复搜索之前先执行它，可以卡住或抛出异常。</summary>
    public Func<string, Task>? BeforeSearch { get; set; }

    public async Task<IReadOnlyList<WorkCandidate>> SearchAsync(WebsiteQuery query, CancellationToken cancellationToken = default)
    {
        if (BeforeSearch != null) await BeforeSearch(query.Name).WaitAsync(cancellationToken);
        return Works.Where(w => w.Value.Contains(query.Name) && !Unlisted.Contains(w.Key))
            .Select((w, i) => new WorkCandidate(Definition.Name, w.Key, w.Value, null, w.Value == query.Name ? 1 : 0.9 - i * 0.1))
            .OrderByDescending(w => w.Score).ToArray();
    }

    public async Task<WebsiteResult?> GetWorkAsync(WebsiteQuery query, IProgressReporter? progressReporter = null,
        CancellationToken cancellationToken = default)
    {
        var found = query.ExternalId == null ? await SearchAsync(query, cancellationToken) : [];
        if ((query.ExternalId ?? found.FirstOrDefault()?.Id) is not { } id || !Works.TryGetValue(id, out var title)) return null;
        var category = StaticCategories.OtherAudio;
        var work = new WorkMetadata(Definition.Name, id, title, new WorkDetails.Audio([], [], [], [], []))
        {
            CategoryId = category.Id,
            CategoryName = category.Name,
            Category = category.TopCategory,
            Summary = $"{title}的简介",
            Description = "",
            Links = [new($"https://example.invalid/work/{id}")]
        };
        return new WebsiteResult(work, query.ExternalId != null ? WorkMatch.ById(Definition.Name, id)
            : new WorkMatch(Definition.Name, id, title == query.Name ? WorkMatchKind.SameTitle : WorkMatchKind.SimilarTitle, found[0].Score, [.. found]));
    }
}
