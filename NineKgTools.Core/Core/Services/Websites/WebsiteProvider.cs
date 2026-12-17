using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Tasks.Interfaces;

namespace NineKgTools.Core.Services.Websites;

/// <summary>从站点声明提供旧接口属性。返回作品资料的新站点请继承 <see cref="MetadataWebsiteProvider"/>。</summary>
public abstract class WebsiteProvider(Config config, WebsiteDefinition definition) : IWebsite
{
    protected WebsiteConfig Settings => config.Website;
    public WebsiteDefinition Definition { get; } = definition;
    public string Name => Definition.Name;
    public List<TopCategory> TopCategories => [.. Definition.Categories];
    public bool Enable => Definition.IsEnabled(Settings);

    public abstract Task<MediaBase?> GetMediaInfoAsync(MediaSource mediaSource,
        IProgressReporter? progressReporter = null, CancellationToken cancellationToken = default);

    public abstract Task<MediaBase?> GetMediaInfoAsync(string id, MediaSource? mediaSource,
        IProgressReporter? progressReporter = null, CancellationToken cancellationToken = default);

    // 仅兼容仍调用同步入口的外部代码。宿主和识别流程均调用异步入口。
    public MediaBase? GetMediaInfo(MediaSource mediaSource) => GetMediaInfoAsync(mediaSource).GetAwaiter().GetResult();

    public virtual Task<PriorityQueue<MediaSearchResult, double>> SearchMediaAsync(MediaSource mediaSource,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new PriorityQueue<MediaSearchResult, double>());
    }
}
