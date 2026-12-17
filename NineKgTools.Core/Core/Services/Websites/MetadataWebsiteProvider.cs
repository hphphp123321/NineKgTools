using System.Collections.Immutable;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Tags;
using NineKgTools.Core.Services.Tasks.Interfaces;

namespace NineKgTools.Core.Services.Websites;

/// <summary>站点只接收文件名、推测分类和可选的直查 ID，不持有本地路径或媒体实体。</summary>
public sealed record WebsiteQuery(string FileName, TopCategory Category, string? ExternalId = null)
{
    internal static WebsiteQuery From(MediaSource? source, string? id) =>
        new(source?.GetFileName() ?? "", source?.PossibleTopCategory ?? TopCategory.Unknown, id);
}

/// <summary>站点直接返回作品资料。只有旧接口的调用者需要在此处转换成媒体预览。</summary>
public abstract class MetadataWebsiteProvider(Config config, WebsiteDefinition definition)
    : WebsiteProvider(config, definition)
{
    public abstract Task<WorkMetadata?> GetWorkAsync(WebsiteQuery query,
        IProgressReporter? progressReporter = null, CancellationToken cancellationToken = default);

    protected static async Task<ImmutableArray<WorkTag>> ResolveTagsAsync(TagService tagService,
        IEnumerable<string?> names, CancellationToken ct)
    {
        var tags = ImmutableArray.CreateBuilder<WorkTag>();
        foreach (var name in names.OfType<string>().Where(n => !string.IsNullOrWhiteSpace(n))
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var tag = await tagService.GetTagByNameAsync(name);
            if (tag != null) tags.Add(new WorkTag(tag.Name, tag.Description, tag.TopTag?.Name));
        }
        return tags.ToImmutable();
    }

    public sealed override Task<MediaBase?> GetMediaInfoAsync(MediaSource mediaSource,
        IProgressReporter? progressReporter = null, CancellationToken cancellationToken = default) =>
        PreviewAsync(null, mediaSource, progressReporter, cancellationToken);

    public sealed override Task<MediaBase?> GetMediaInfoAsync(string id, MediaSource? mediaSource,
        IProgressReporter? progressReporter = null, CancellationToken cancellationToken = default) =>
        PreviewAsync(id, mediaSource, progressReporter, cancellationToken);

    private async Task<MediaBase?> PreviewAsync(string? id, MediaSource? source, IProgressReporter? reporter,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var work = await GetWorkAsync(WebsiteQuery.From(source, id), reporter, ct);
        ct.ThrowIfCancellationRequested();
        return work?.CreatePreview(source);
    }
}
