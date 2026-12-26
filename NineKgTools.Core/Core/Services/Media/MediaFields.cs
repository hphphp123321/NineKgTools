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
    /// <param name="Text">有内容时给用户看的文字，只用于展示，不能用来判断有没有内容、是否相同。</param>
    /// <param name="Identity">判断两部作品的这一项是否相同。默认比较库里的值，图片入库后才有编号，改为比较来源。</param>
    /// <param name="Alike">两边看起来一样、实际不同时的说明。</param>
    private sealed record Field(string Key, string Name, Func<MediaBase, object?> Stored, Func<MediaBase, string> Text,
        Func<MediaBase, object?>? Identity = null, string Alike = "文字相同，换行、空格或格式不同");

    private const string Namesake = "名称相同，但不是同一条记录";

    private static readonly Field[] All =
    [
        new("Title", "标题", m => Filled(m.Title), m => m.Title),
        new("Category", "类型", m => m.Category.Id, m => $"{m.Category.TopCategory.GetCnName()} · {m.Category.Name}"),
        new("AliasTitles", "别名", m => m.AliasTitles.Count == 0 ? null : m.AliasTitles, m => string.Join("、", m.AliasTitles)),
        new("Circle", "社团", m => m.Circle?.Id, m => m.Circle!.Name, Alike: Namesake),
        new("Creators", "创作者", StoredPeople, DescribePeople, Alike: Namesake),
        new("ReleaseDate", "发行日期", m => m.ReleaseDate?.Ticks,
            m => m.ReleaseDate!.Value.ToString(m.ReleaseDate.Value.TimeOfDay == default ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm:ss")),
        new("Rating", "评分", m => m.Rating == 0 ? null : m.Rating, m => m.Rating.ToString("0.0##")),
        new("Summary", "简介", m => Filled(m.Summary, "暂无简介"), m => m.Summary),
        new("SummaryTranslated", "简介翻译", m => Filled(m.SummaryTranslated), m => m.SummaryTranslated),
        new("Description", "详细描述", m => Filled(m.Description, "暂无描述"), m => Plain(m.Description)),
        new("DescriptionTranslated", "描述翻译", m => Filled(m.DescriptionTranslated), m => Plain(m.DescriptionTranslated)),
        new("Tags", "标签", m => m.Tags.Count == 0 ? null : m.Tags.Select(t => t.Id).Order().ToArray(),
            m => string.Join("、", m.Tags.Select(t => t.Name).Order(StringComparer.Ordinal)), Alike: Namesake),
        new("Poster", "封面", m => m.Poster?.Id, _ => "已有封面", m => m.Poster == null ? null : Origin(m.Poster), "换成新作品的封面"),
        new("Pictures", "图片", m => m.Pictures.Count == 0 ? null : m.Pictures.Select(p => p.Id).Order().ToArray(),
            m => $"{m.Pictures.Count} 张", m => m.Pictures.Select(Origin).Order(StringComparer.Ordinal), "换成新作品的图片"),
        // 和写进库里的形式一致，地址里有没有转义不算不同。
        new("Links", "链接", m => m.Links.Count == 0 ? null : m.Links.Select(l => l.IsAbsoluteUri ? l.AbsoluteUri : l.OriginalString),
            m => string.Join("、", m.Links)),
        new("Infos", "其他信息", m => m.Infos.Count == 0 ? null : m.Infos.OrderBy(i => i.Key, StringComparer.Ordinal).Select(i => new[] { i.Key, i.Value }),
            m => string.Join("；", m.Infos.Select(i => $"{i.Key}：{i.Value}"))),
        new("Details", "专有资料", StoredDetails, m => string.Join("；", DescribeDetails(m)), Alike: Namesake)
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

    /// <summary>
    /// 换成另一部作品后会失去的内容。原来就空着的、两边相同的不列。手工改过的排在前面。
    /// 列不列只看实际写入的值。整理过的文字会丢掉格式和换行，看起来一样也可能不同。
    /// </summary>
    /// <param name="written">新作品写入后的样子，社团、创作者和标签已经对应到库里的记录。</param>
    internal static List<ReplacedField> Compare(MediaBase current, MediaBase written)
    {
        var recorded = Read(current.SiteValues);
        var changes = new List<ReplacedField>();
        foreach (var field in All)
        {
            var identity = field.Identity ?? field.Stored;
            if (Digest(field.Stored(current)) is not { } now || Digest(identity(current)) == Digest(identity(written))) continue;
            var (before, after) = Excerpt(Describe(field, current), Describe(field, written));
            var edited = recorded != null && recorded.GetValueOrDefault(field.Key) != now;
            changes.Add(new ReplacedField(field.Name, before, before == after ? field.Alike : after, edited));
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

    // 首尾的空白和占位文字不算内容。浏览器和各站点用的换行符不一样，也不算不同。
    private static string? Filled(string? text, string? placeholder = null) =>
        text?.Trim().ReplaceLineEndings("\n") is { Length: > 0 } filled && filled != placeholder ? filled : null;

    private static string Origin(Image image) => image.Url?.AbsoluteUri ?? image.Hash ?? "";

    // 详细描述是 HTML。标签以字母开头，用户写的“<笔记>”不是标签，详情页不显示它，这里要让人看到会失去什么。
    private static string Plain(string html) => WebUtility.HtmlDecode(Markup().Replace(html, " "));

    private static string Describe(Field field, MediaBase media)
    {
        if (field.Stored(media) == null) return "";
        var text = Blank().Replace(field.Text(media), " ").Trim();
        return text.Length > 0 ? text : "（没有文字，只有图片或格式）";
    }

    // 只显示一小段。开头相同的长文字从不同的地方附近开始，看得出差别在哪。
    private static (string Before, string After) Excerpt(string before, string after)
    {
        const int length = 80, context = 20;
        var same = before.AsSpan().CommonPrefixLength(after);
        var start = before == after || Math.Max(before.Length, after.Length) <= length || same < length - context ? 0 : same - context;
        return (Cut(before), Cut(after));

        string Cut(string text)
        {
            // 不能把表情等占两个字符的文字从中间切开。
            var from = start > 0 && char.IsLowSurrogate(text[start]) ? start - 1 : start;
            var to = Math.Min(text.Length, start + length);
            if (to < text.Length && char.IsLowSurrogate(text[to])) to--;
            return $"{(from > 0 ? "…" : "")}{text[from..to]}{(to < text.Length ? "…" : "")}";
        }
    }

    // 职责之外，从创作者页面直接关联到作品的人也算在内。
    private static object? StoredPeople(MediaBase media)
    {
        var roles = Roles(media).Where(r => r.People.Count > 0)
            .ToDictionary(r => r.Name, r => r.People.Select(p => p.Id).Distinct().Order().ToArray()); // 两个别名可能是同一个人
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

    [GeneratedRegex("<(?:/?[A-Za-z]|!)[^>]*>")]
    private static partial Regex Markup();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Blank();
}

/// <summary>换作品时会被覆盖的一项资料。</summary>
/// <param name="Before">现在的内容，只是摘要。</param>
/// <param name="After">新作品的内容，没有时为空字符串。摘要和现在的一样时说明哪里不同。</param>
/// <param name="IsEdited">入库之后手工改过，或者本来就是手工填写的。</param>
public sealed record ReplacedField(string Name, string Before, string After, bool IsEdited);
