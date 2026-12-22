using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Audio;
using NineKgTools.Core.Models.Media.Game;
using NineKgTools.Core.Models.Media.Picture;
using NineKgTools.Core.Models.Media.Text;
using NineKgTools.Core.Models.Media.Video;

namespace NineKgTools.Core.Services.Media;

/// <summary>入库的资料从哪来，决定以后能不能分辨哪些内容是手工改过的。</summary>
/// <param name="SiteTitle">站点给出的标题。为空表示全部资料都是手工填写的。</param>
internal readonly record struct ImportOrigin(bool IsKnown, string? SiteTitle)
{
    internal static ImportOrigin Unknown => default;
    internal static ImportOrigin Manual => new(true, null);
    internal static ImportOrigin Site(string title) => new(true, title);
}

/// <summary>
/// 一部作品里由站点给出、也可以手工修改的各项资料。换成另一部作品时按这份清单说明会覆盖什么。
/// 入库时记下站点原值的摘要，之后和当前值不同的就是手工改过的，不需要在每个编辑入口分别登记。
/// </summary>
internal static partial class MediaFields
{
    /// <param name="Stored">库里的值，关联按编号比较，改名不算修改。没有内容时为 null。</param>
    /// <param name="Text">给用户看的内容。没有内容时为空字符串。</param>
    /// <param name="Identity">判断两部作品的这一项是否相同。默认比较显示的内容。</param>
    private sealed record Field(string Key, string Name, Func<MediaBase, object?> Stored, Func<MediaBase, string> Text,
        Func<MediaBase, object?>? Identity = null);

    private static readonly Field[] All =
    [
        new("Title", "标题", m => Filled(m.Title), m => m.Title),
        new("Category", "类型", m => m.Category.Id, m => $"{m.Category.TopCategory.GetCnName()} · {m.Category.Name}"),
        new("AliasTitles", "别名", m => m.AliasTitles.Count == 0 ? null : m.AliasTitles, m => string.Join("、", m.AliasTitles)),
        new("Circle", "社团", m => m.Circle?.Id, m => m.Circle?.Name ?? ""),
        new("Creators", "创作者", StoredPeople, DescribePeople),
        new("ReleaseDate", "发行日期", m => m.ReleaseDate?.Ticks, m => m.ReleaseDate?.ToString("yyyy-MM-dd") ?? ""),
        new("Rating", "评分", m => m.Rating == 0 ? null : m.Rating, m => m.Rating == 0 ? "" : m.Rating.ToString("0.0")),
        new("Summary", "简介", m => Filled(m.Summary, "暂无简介"), m => Plain(Filled(m.Summary, "暂无简介"))),
        new("SummaryTranslated", "简介翻译", m => Filled(m.SummaryTranslated), m => Plain(Filled(m.SummaryTranslated))),
        new("Description", "详细描述", m => Filled(m.Description, "暂无描述"), m => Plain(Filled(m.Description, "暂无描述"))),
        new("DescriptionTranslated", "描述翻译", m => Filled(m.DescriptionTranslated), m => Plain(Filled(m.DescriptionTranslated))),
        new("Tags", "标签", m => m.Tags.Count == 0 ? null : m.Tags.Select(t => t.Id).Order().ToArray(),
            m => string.Join("、", m.Tags.Select(t => t.Name).Order(StringComparer.Ordinal))),
        new("Poster", "封面", m => m.Poster?.Id, m => m.Poster == null ? "" : "已有封面", m => m.Poster?.Url?.AbsoluteUri ?? m.Poster?.Hash),
        new("Pictures", "图片", m => m.Pictures.Count == 0 ? null : m.Pictures.Select(p => p.Id).Order().ToArray(),
            m => m.Pictures.Count == 0 ? "" : $"{m.Pictures.Count} 张",
            m => string.Join('\n', m.Pictures.Select(p => p.Url?.AbsoluteUri ?? p.Hash).Order(StringComparer.Ordinal))),
        new("Links", "链接", m => m.Links.Count == 0 ? null : m.Links.Select(l => l.OriginalString), m => string.Join("、", m.Links)),
        new("Infos", "其他信息", m => m.Infos.Count == 0 ? null : m.Infos.OrderBy(i => i.Key, StringComparer.Ordinal).Select(i => new[] { i.Key, i.Value }),
            m => string.Join("；", m.Infos.Select(i => $"{i.Key}：{i.Value}"))),
        new("Details", "专有资料", StoredDetails, m => string.Join("；", DescribeDetails(m)))
    ];

    /// <summary>记下刚入库的各项内容。标题用站点原来的，用户入库前改过的名字也算手工修改。</summary>
    internal static string Record(MediaBase saved, ImportOrigin origin)
    {
        var values = new Dictionary<string, string>();
        if (origin.SiteTitle is { } title)
        {
            foreach (var field in All)
                if (Digest(field.Stored(saved)) is { } digest) values[field.Key] = digest;
            values["Title"] = Digest(Filled(title))!;
        }
        return JsonSerializer.Serialize(values);
    }

    /// <summary>重新识别补上的空缺来自站点，不再算手工修改。</summary>
    internal static string? RecordFilled(string? recorded, MediaBase current, RefreshFields filled, bool titleFromSite)
    {
        if (Read(recorded) is not { } values) return null;
        foreach (var field in All)
        {
            var fromSite = field.Key == "Title" ? titleFromSite
                : Enum.TryParse<RefreshFields>(field.Key, out var flag) && filled.HasFlag(flag);
            if (fromSite && Digest(field.Stored(current)) is { } digest) values[field.Key] = digest;
        }
        return JsonSerializer.Serialize(values);
    }

    /// <summary>换成另一部作品后会失去的内容。原来就空着的、两边相同的不列。手工改过的排在前面。</summary>
    internal static List<ReplacedField> Compare(MediaBase current, MediaBase work)
    {
        var recorded = Read(current.SiteValues);
        var changes = new List<ReplacedField>();
        foreach (var field in All)
        {
            var before = field.Text(current);
            var after = field.Text(work);
            if (before.Length == 0 || (field.Identity == null ? before == after : Equals(field.Identity(current), field.Identity(work)))) continue;
            var edited = recorded != null && Digest(field.Stored(current)) is { } digest && recorded.GetValueOrDefault(field.Key) != digest;
            changes.Add(new ReplacedField(field.Name, Shorten(before), Shorten(after), edited));
        }
        return changes.OrderByDescending(c => c.IsEdited).ToList();
    }

    /// <summary>编辑界面上可以修改的全部内容。入库日期不随作品替换，但可以修改，也算在内。</summary>
    internal static string Fingerprint(MediaBase media) =>
        Digest(All.Select(field => field.Stored(media)).Append(media.StoreDate?.Ticks).ToArray())!;

    private static Dictionary<string, string>? Read(string? recorded)
    {
        if (recorded == null) return null;
        try { return JsonSerializer.Deserialize<Dictionary<string, string>>(recorded); }
        catch (JsonException) { return null; }
    }

    private static string? Digest(object? value) =>
        value == null ? null : Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)))[..16];

    // 首尾的空白和占位文字不算内容。
    private static string? Filled(string? text, string? placeholder = null) =>
        text?.Trim() is { Length: > 0 } filled && filled != placeholder ? filled : null;

    private static string Plain(string? html) =>
        html == null ? "" : Blank().Replace(WebUtility.HtmlDecode(Markup().Replace(html, " ")), " ").Trim();

    private static string Shorten(string text) => text.Length <= 80 ? text : $"{text[..80]}…";

    // 职责之外，从创作者页面直接关联到作品的人也算在内。
    private static object? StoredPeople(MediaBase media)
    {
        var roles = Roles(media).Where(r => r.People.Count > 0)
            .ToDictionary(r => r.Name, r => r.People.Select(p => p.Id).Order().ToArray());
        var all = media.Creators.Select(c => c.Id).Order().ToArray();
        return roles.Count == 0 && all.Length == 0 ? null : new { roles, all };
    }

    private static string DescribePeople(MediaBase media)
    {
        var roles = Roles(media).Where(r => r.People.Count > 0).ToArray();
        var named = roles.SelectMany(r => r.People).Select(p => p.Name).ToHashSet();
        var others = media.Creators.Where(c => !named.Contains(c.Name)).Select(c => c.Name).ToArray();
        return string.Join("；", roles.Select(r => $"{r.Name} {string.Join("、", r.People.Select(p => p.Name))}")
            .Concat(others.Length == 0 ? [] : [$"其他 {string.Join("、", others)}"]));
    }

    private static IEnumerable<(string Name, List<Creator> People)> Roles(MediaBase media)
    {
        (string, List<Creator>?)[] roles = media switch
        {
            AudioMedia a => [("作者", a.Authors), ("配音", a.VoiceActors), ("编剧", a.ScreenWriters), ("插画", a.Illustrators), ("音乐", a.Musicians)],
            GameMedia g => [("作者", g.Authors), ("配音", g.VoiceActors), ("编剧", g.ScreenWriters), ("插画", g.Illustrators), ("音乐", g.Musicians)],
            VideoMedia v => [("导演", v.Directors), ("演员", v.Actors), ("编剧", v.ScreenWriters), ("插画", v.Illustrators), ("音乐", v.Musicians)],
            PictureMedia p => [("作者", p.Authors), ("演员", p.Actors), ("插画", p.Illustrators)],
            TextMedia t => [("作者", t.Author == null ? null : [t.Author]), ("插画", t.Illustrators)],
            _ => []
        };
        return roles.Select(r => (r.Item1, r.Item2 ?? []));
    }

    private static object? StoredDetails(MediaBase media) => media switch
    {
        GameMedia { Platforms.Count: > 0 } g => g.Platforms.Order().ToArray(),
        PictureMedia { PageNum: not 0 } p => p.PageNum,
        VideoMedia v when v.Episodes != 0 || v.Makers is { Count: > 0 } =>
            new { v.Episodes, Makers = (v.Makers ?? []).Select(m => m.Id).Order().ToArray() },
        TextMedia t when t.BookNum != 0 || t.WordCount != 0 => new { t.BookNum, t.WordCount },
        _ => null
    };

    private static IEnumerable<string> DescribeDetails(MediaBase media)
    {
        switch (media)
        {
            case GameMedia { Platforms.Count: > 0 } game:
                yield return $"平台 {string.Join("、", game.Platforms)}";
                break;
            case PictureMedia { PageNum: not 0 } picture:
                yield return $"{picture.PageNum} 页";
                break;
            case VideoMedia video:
                if (video.Episodes != 0) yield return $"{video.Episodes} 集";
                if (video.Makers is { Count: > 0 } makers) yield return $"制作 {string.Join("、", makers.Select(m => m.Name))}";
                break;
            case TextMedia text:
                if (text.BookNum != 0) yield return $"{text.BookNum} 卷";
                if (text.WordCount != 0) yield return $"{text.WordCount} 字";
                break;
        }
    }

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex Markup();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Blank();
}

/// <summary>换作品时会被覆盖的一项资料。</summary>
/// <param name="After">新作品的内容，没有时为空字符串。</param>
/// <param name="IsEdited">入库之后手工改过，或者本来就是手工填写的。</param>
public sealed record ReplacedField(string Name, string Before, string After, bool IsEdited);
