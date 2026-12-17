using System.Globalization;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Http;
using NineKgTools.Core.Services.Tags;
using NineKgTools.Core.Services.Tasks.Diagnostics;
using NineKgTools.Core.Services.Tasks.Interfaces;
using NineKgTools.Core.Services.Websites.Bangumi.Model;

namespace NineKgTools.Core.Services.Websites.Bangumi;

public partial class BangumiService(Config config, HttpService http, TagService tagService,
    MediaNameSplitterService splitterService) : MetadataWebsiteProvider(config, BangumiService.Site)
{
    private readonly Config _config = config;

    public static WebsiteDefinition Site { get; } = new(BangumiIdValidator.WebsiteName,
        [TopCategory.Video, TopCategory.Game, TopCategory.Text, TopCategory.Picture],
        new BangumiIdValidator(), Settings: static website => website.Bangumi);

    public override async Task<WorkMetadata?> GetWorkAsync(WebsiteQuery query,
        IProgressReporter? progressReporter = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var api = new BangumiApi(http, Settings.Bangumi.ApiKey);
        SubjectInfo? subject;
        if (query.ExternalId is { } id)
        {
            if (!PositiveWebsiteId.TryParse(id.Trim(), out var number)) return null;
            subject = await api.SubjectAsync(number, cancellationToken);
        }
        else
        {
            subject = await FindSubjectAsync(api, query, cancellationToken);
        }
        if (subject == null || CategoryOf(subject) is not { } category) return null;
        var fields = new BangumiFields(subject.Infobox);
        if (subject.Type == SubjectType.Game)
            category = ParseCategory(fields.Take("游戏类型").FirstOrDefault());
        if (progressReporter != null)
            await progressReporter.DebugAsync($"[Bangumi] 条目 {subject.Id} {subject.Name}，分类 {category.Name}");

        var credits = await BangumiCredits.LoadAsync(api, subject.Id, category.TopCategory, cancellationToken);
        var tags = await ResolveTagsAsync(tagService, (subject.Tags ?? []).Select(t => t.Name), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var details = CreateDetails(subject, category.TopCategory, fields, credits);
        return new WorkMetadata(Name, subject.Id.ToString(CultureInfo.InvariantCulture), subject.Name, details)
        {
            CategoryId = category.Id, CategoryName = category.Name, Category = category.TopCategory,
            AliasTitles = fields.Aliases(subject.Name_Cn, subject.Name),
            Summary = string.IsNullOrWhiteSpace(subject.Summary) ? "暂无简介" : subject.Summary,
            Description = "暂无描述",
            ReleaseDate = DateTime.TryParseExact(subject.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date) ? date : null,
            Rating = (float)(subject.Rating?.Score ?? 0) / 2,
            Poster = subject.Images.ToWorkImage(),
            Links = fields.Links(subject.Id),
            Tags = tags, Circle = credits.Circle,
            Infos = fields.Remaining()
        };
    }

    public override Task<PriorityQueue<MediaSearchResult, double>> SearchMediaAsync(MediaSource mediaSource,
        CancellationToken cancellationToken = default) =>
        new BangumiSearch(_config, http, splitterService)
            .SearchCandidatesAsync(mediaSource.GetFileName(), TopCategory.Unknown, cancellationToken);

    private async Task<SubjectInfo?> FindSubjectAsync(BangumiApi api, WebsiteQuery query, CancellationToken ct)
    {
        var search = new BangumiSearch(_config, api, splitterService);
        var queue = await search.SearchCandidatesAsync(query.FileName, query.Category, ct);
        while (queue.TryDequeue(out var item, out var priority))
        {
            ct.ThrowIfCancellationRequested();
            if (!PositiveWebsiteId.TryParse(item.Id, out var id)) continue;
            var subject = await api.SubjectAsync(id, ct);
            if (subject == null || CategoryOf(subject) is not { } category) continue;
            if (query.Category != TopCategory.Unknown && category.TopCategory != query.Category)
            {
                await IdentificationDiagnosticsContext.DebugAsync($"[Bangumi] 跳过 {id}，详情分类为 {category.Name}");
                continue;
            }
            IdentificationDiagnosticsContext.MarkChosen(item.Id, item.Title, -priority);
            return subject;
        }
        return null;
    }
}
