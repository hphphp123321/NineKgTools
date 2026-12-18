using Microsoft.EntityFrameworkCore;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Search;
using NineKgTools.Core.Models.Tags;
using NineKgTools.Core.Services.Tags;

namespace NineKgTools.Core.Services.Search;

internal sealed class SearchReader(MediaDbContext db, SearchRequest request, SearchVectors vectors)
{
    private readonly string _query = request.Query;

    public async Task<GlobalSearchResult> ReadAsync(List<MediaBase> media, CancellationToken ct)
    {
        var result = new GlobalSearchResult { Query = _query, Mode = vectors.Mode };
        if (request.Includes(SearchEntityTypes.Media))
        {
            result.MediaResults = RankMedia(media, ct);
            await LoadPostersAsync(result.MediaResults, ct);
        }
        if (request.Includes(SearchEntityTypes.Tag))
            result.TagResults = await TagsAsync(ct);
        if (request.Includes(SearchEntityTypes.Circle))
        {
            var circles = await db.Circles.AsNoTracking().Include(c => c.Medias).ToListAsync(ct);
            result.CircleResults = Rank(circles, c => Name(c.Name, c.AliasNames, c.Description),
                c => c.Id, ct, c => -c.Medias.Count);
        }
        if (request.Includes(SearchEntityTypes.Creator))
        {
            var creators = await db.Creators.AsNoTracking().ToListAsync(ct);
            result.CreatorResults = Rank(creators, c => Name(c.Name, c.AliasNames, c.Description),
                c => c.Id, ct, c => (int)c.Types.FirstOrDefault());
        }
        return result;
    }

    internal static async Task<List<MediaBase>> LoadMediaAsync(MediaDbContext db, SearchRequest request, CancellationToken ct)
    {
        if (!request.Includes(SearchEntityTypes.Media)) return [];
        var query = db.Medias.AsNoTracking();
        if (request.Categories.Length > 0)
            query = query.Where(m => request.Categories.Contains(m.Category.Id));
        if (request.Rating is { } rating)
            query = query.Where(m => m.Rating >= rating.MinRating && m.Rating <= rating.MaxRating);
        if (request.Tags.Length > 0)
        {
            query = request.RequireAllTags
                ? query.Where(m => m.Tags.Count(t => request.Tags.Contains(t.Id)) == request.Tags.Length)
                : query.Where(m => m.Tags.Any(t => request.Tags.Contains(t.Id)));
        }

        return await query.Include(m => m.Category)
            .Include(m => m.Tags).Include(m => m.Circle).ToListAsync(ct);
    }

    // 封面可能含有大块二进制数据。只取实际展示的媒体封面。
    private async Task LoadPostersAsync(List<SearchResultItem<MediaBase>> results, CancellationToken ct)
    {
        if (results.Count == 0) return;
        var ids = results.Select(r => r.Entity.Id).ToArray();
        var posters = await db.Medias.AsNoTracking().Where(m => ids.Contains(m.Id))
            .Select(m => new { m.Id, m.Poster }).ToDictionaryAsync(m => m.Id, m => m.Poster, ct);
        foreach (var result in results) result.Entity.Poster = posters.GetValueOrDefault(result.Entity.Id);
    }

    private List<SearchResultItem<MediaBase>> RankMedia(List<MediaBase> media, CancellationToken ct)
    {
        return Rank(media, m =>
        {
            var match = Field("Title", m.Title, fuzzy: true);
            foreach (var title in m.AliasTitles)
                match = match.Best(Field("AliasTitle", title, fuzzy: true));
            match = match.Best(Field("Summary", m.Summary, fuzzy: true))
                .Best(Field("Description", m.Description, fuzzy: true));
            return WithVector(match, vectors.Media.GetValueOrDefault(m.Id));
        }, m => m.Id, ct);
    }

    private async Task<List<SearchResultItem<Tag>>> TagsAsync(CancellationToken ct)
    {
        var tags = await db.Tags.AsNoTracking().Include(t => t.TopTag).ToListAsync(ct);
        var local = new Dictionary<int, Match>();
        if (request.Vectors?.TagThreshold != null)
        {
            // 识别导入会更新命中次数和创建映射。搜索只读已启用的映射。
            var mapped = await db.TagMappings.AsNoTracking()
                .Where(m => m.IsActive && m.SourceName == _query)
                .Select(m => m.TargetTagId).FirstOrDefaultAsync(ct);
            if (mapped is int id) local[id] = new(1, SearchMatchType.Exact, "标签映射");
            foreach (var hit in TagMatchingService.MatchLocal(_query, tags, request.Matching, ct))
            {
                if (hit.Tag == null) continue;
                var type = hit.MatchType switch
                {
                    Models.Tags.MatchType.Exact => SearchMatchType.Exact,
                    Models.Tags.MatchType.Contains => SearchMatchType.Contains,
                    _ => SearchMatchType.Fuzzy
                };
                local.TryAdd(hit.Tag.Id, new(hit.Confidence, type, "标签名称"));
            }
        }
        return Rank(tags, t =>
        {
            var match = Name(t.Name, [], t.Description).Best(local.GetValueOrDefault(t.Id));
            return WithVector(match, vectors.Tags.GetValueOrDefault(t.Id));
        }, t => t.Id, ct);
    }

    private readonly record struct Match(double Score, SearchMatchType Type, string Field, string? Text = null)
    {
        public Match Best(Match other) => other.Score > Score ? other : this;
    }

    private Match Name(string name, List<string> aliases, string? description)
    {
        var match = Field("Name", name);
        foreach (var alias in aliases) match = match.Best(Field("AliasName", alias));
        return match.Best(Field("Description", description));
    }

    private Match Field(string field, string? text, bool fuzzy = false)
    {
        if (string.IsNullOrWhiteSpace(text)) return default;
        var score = RelevanceScorer.Score(_query, text, field, fuzzy);
        var type = field switch
        {
            "AliasName" or "AliasTitle" => SearchMatchType.Alias,
            "Summary" or "Description" => SearchMatchType.Description,
            _ when text.Equals(_query, StringComparison.OrdinalIgnoreCase) => SearchMatchType.Exact,
            _ when text.Contains(_query, StringComparison.OrdinalIgnoreCase) => SearchMatchType.Contains,
            _ => SearchMatchType.Fuzzy
        };
        return new(score, type, field, text);
    }

    private Match WithVector(Match text, double similarity)
    {
        if (similarity <= 0 || text.Type == SearchMatchType.Exact && text.Score == 1) return text;
        var vector = new Match(similarity, SearchMatchType.Vector, $"向量相似度 {similarity:P1}");
        // 弱模糊匹配不能把原本达标的单项结果拉到阈值以下。
        if (text.Score <= 0 || Math.Min(text.Score, similarity) < request.Minimum)
            return text.Best(vector);
        var weight = request.Vectors!.Weight;
        return text.Best(vector) with { Score = text.Score * (1 - weight) + similarity * weight };
    }

    private List<SearchResultItem<T>> Rank<T>(List<T> items, Func<T, Match> evaluate, Func<T, int> id,
        CancellationToken ct, Func<T, int>? tieBreaker = null)
    {
        var matches = new List<(T Entity, Match Match)>();
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            var match = evaluate(item);
            if (match.Score > 0 && match.Score >= request.Minimum) matches.Add((item, match));
        }

        return matches.OrderByDescending(x => x.Match.Score)
            .ThenBy(x => tieBreaker?.Invoke(x.Entity))
            .ThenBy(x => id(x.Entity))
            .Take(request.Limit)
            .Select(x => Result(x.Entity, x.Match))
            .ToList();
    }

    private static string RoleName(CreatorType type) => type switch
    {
        CreatorType.Author => "作者", CreatorType.Illustrator => "画师", CreatorType.Musician => "音乐",
        CreatorType.ScreenWriter => "编剧", CreatorType.VoiceActor => "声优", CreatorType.Director => "导演",
        CreatorType.Actor => "演员", _ => type.ToString()
    };

    private SearchResultItem<T> Result<T>(T entity, Match match)
    {
        var item = new SearchResultItem<T>
        {
            Entity = entity, RelevanceScore = match.Score, MatchType = match.Type,
            MatchDetails = entity switch
            {
                Circle c => $"作品数 {c.Medias.Count}",
                Creator c => string.Join("、", c.Types.Select(RoleName)),
                _ => match.Field
            }
        };
        if (request.Highlight && match.Field is ("Name" or "Title") && match.Text is { } text)
        {
            var index = text.IndexOf(_query, StringComparison.OrdinalIgnoreCase);
            if (index >= 0) item.Highlight = new(index, _query.Length);
        }
        return item;
    }
}
