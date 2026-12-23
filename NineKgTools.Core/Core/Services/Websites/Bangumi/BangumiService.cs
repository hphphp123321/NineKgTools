using System.Globalization;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Http;
using NineKgTools.Core.Services.Tags;
using NineKgTools.Core.Services.Tasks.Diagnostics;
using NineKgTools.Core.Services.Tasks.Interfaces;
using NineKgTools.Core.Services.Websites.Bangumi.Model;

namespace NineKgTools.Core.Services.Websites.Bangumi;

public partial class BangumiService(Config config, HttpService http, TagService tagService,
    MediaNameSplitterService splitterService) : IWebsite
{
    public WebsiteDefinition Definition => Site;
    public static WebsiteDefinition Site { get; } = new("Bangumi",
        [TopCategory.Video, TopCategory.Game, TopCategory.Text, TopCategory.Picture],
        new("纯数字ID", "22905", PositiveWebsiteId.Normalize), Settings: static website => website.Bangumi,
        Locale: static website => website.Bangumi.GetLocale(),
        ReadLink: WebsiteDefinition.LinkUnder("subject", "bgm.tv", "bangumi.tv", "chii.in"));

    public async Task<IReadOnlyList<WorkCandidate>> SearchAsync(WebsiteQuery query, CancellationToken cancellationToken = default) =>
        RankedCandidate.ForUser(Site.Name, await new BangumiSearch(new BangumiApi(http, config.Website.Bangumi.ApiKey), splitterService)
            .SearchCandidatesAsync(query.Name, query.Category, null, cancellationToken));

    public async Task<WebsiteResult?> GetWorkAsync(WebsiteQuery query,
        IProgressReporter? progressReporter = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var api = new BangumiApi(http, config.Website.Bangumi.ApiKey);
        var preferChinese = config.Website.Bangumi.PreferChineseTitle;
        var locale = config.Website.Bangumi.GetLocale();
        SubjectInfo? subject;
        var match = WorkMatch.ById(Site.Name, query.ExternalId);
        if (query.ExternalId is { } id)
        {
            if (!PositiveWebsiteId.TryParse(id.Trim(), out var number)) return null;
            subject = await api.SubjectAsync(number, cancellationToken);
        }
        else
        {
            if (await FindSubjectAsync(api, query, cancellationToken) is not { } found) return null;
            (subject, match) = found;
        }
        if (subject == null || CategoryOf(subject) is not { } category) return null;
        var fields = new BangumiFields(subject.Infobox);
        if (subject.Type == SubjectType.Game)
            category = ParseCategory(fields.Take("游戏类型").FirstOrDefault());
        if (progressReporter != null)
            await progressReporter.DebugAsync($"[Bangumi] 条目 {subject.Id} {subject.Name}，分类 {category.Name}");

        var credits = await BangumiCredits.LoadAsync(api, subject.Id, category.TopCategory, cancellationToken);
        var tags = await tagService.ResolveWorkTagsAsync((subject.Tags ?? []).Select(t => t.Name), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var details = CreateDetails(subject, category.TopCategory, fields, credits);
        var original = subject.Name;
        var title = preferChinese && !string.IsNullOrWhiteSpace(subject.Name_Cn) ? subject.Name_Cn.Trim() : original;
        return new WebsiteResult(new WorkMetadata(Site.Name, subject.Id.ToString(CultureInfo.InvariantCulture), title, details)
        {
            Locale = locale,
            CategoryId = category.Id, CategoryName = category.Name, Category = category.TopCategory,
            // 没有用作标题的那个名字放在别名里，两个都能搜到。
            AliasTitles = fields.Aliases(title == original ? subject.Name_Cn : original, title),
            Summary = string.IsNullOrWhiteSpace(subject.Summary) ? "暂无简介" : subject.Summary,
            Description = "暂无描述",
            ReleaseDate = DateTime.TryParseExact(subject.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date) ? date : null,
            Rating = (float)(subject.Rating?.Score ?? 0) / 2,
            Poster = subject.Images.ToWorkImage(),
            Links = fields.Links(subject.Id),
            Tags = tags, Circle = credits.Circle,
            Infos = fields.Remaining()
        }, match);
    }

    private async Task<(SubjectInfo Subject, WorkMatch Match)?> FindSubjectAsync(BangumiApi api, WebsiteQuery query, CancellationToken ct)
    {
        var search = new BangumiSearch(api, splitterService);
        var candidates = await search.SearchCandidatesAsync(query.Name, query.Category, config.Identification.MinSimilarity, ct);
        foreach (var candidate in candidates)
        {
            if (await ReadAsync(candidate, ct) is not { } subject) continue;
            IdentificationDiagnosticsContext.MarkChosen(candidate.Item.Id, candidate.Score);
            return (subject, await RankedCandidate.MatchAsync(Site.Name, query, candidate, candidates,
                async (other, token) => await ReadAsync(other, token) != null, ct));
        }
        return null;

        // 类型不符的返回空。漫画和小说在搜索列表里分不出来，要看详情。
        async Task<SubjectInfo?> ReadAsync(RankedCandidate candidate, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!PositiveWebsiteId.TryParse(candidate.Item.Id, out var id)) return null;
            var subject = await api.SubjectAsync(id, token);
            if (subject == null || CategoryOf(subject) is not { } category) return null;
            if (query.Category == TopCategory.Unknown || category.TopCategory == query.Category) return subject;
            await IdentificationDiagnosticsContext.DebugAsync($"[Bangumi] 跳过 {id}，详情分类为 {category.Name}");
            return null;
        }
    }
}
