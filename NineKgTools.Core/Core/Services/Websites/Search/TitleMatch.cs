using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;

namespace NineKgTools.Core.Services.Websites.Search;

/// <summary>
/// 判断文件名和站点标题说的是不是同一个名字。多一个续作编号、副标题或季数都算不同，交给用户确认。
/// 只忽略文件名里常见的标注（社团、编号、版本、格式、集数），以及标点、空格和全半角的差别。
/// 开头的括号可能写着社团，也可能写着另一个版本，见 <see cref="FindUnexplained"/>。
/// </summary>
internal static partial class TitleMatch
{
    /// <summary>
    /// 名称一致时，再看文件名开头的括号有没有依据可以忽略。它不是常见的标注，和站点给出的社团、开发商、作者也对不上时，
    /// 可能是另一个版本的标识，不能只凭后面的名字一致就直接入库。
    /// </summary>
    /// <returns>说不清是什么的那段内容，没有时为空。</returns>
    internal static string? FindUnexplained(string name, TopCategory category, WorkMetadata work)
    {
        var file = FromFileName(name, category);
        // 站点的标题也带着同样的括号，就没有疑问了。
        if (file.Groups.Count == 0 || work.AliasTitles.Prepend(work.Title).Any(title => file.IsWhole(Normalize(title)))) return null;
        var credited = Credits(work).SelectMany(WithParts).ToHashSet();
        return file.Groups.FirstOrDefault(group => !WithParts(group).Any(credited.Contains));

        // “社团 (作者)”“甲×乙”这样的写法，认出其中一个就够了。
        static IEnumerable<string> WithParts(string text) =>
            Separator().Split(text).Prepend(text).Select(Normalize).Where(part => part.Length > 0);
    }

    /// <summary>作品页给出的名字里，有没有和文件名一致的。</summary>
    internal static bool IsNamed(string name, TopCategory category, WorkMetadata work)
    {
        var file = FromFileName(name, category);
        return work.AliasTitles.Prepend(work.Title).Any(title => file.IsSame(Normalize(title)));
    }

    /// <summary>从文件名（不含扩展名）取出作品名，并整理成可以直接比较的写法。</summary>
    internal static FileTitle FromFileName(string name, TopCategory category)
    {
        var text = ProductCode().Replace(name, " ");
        var title = Read(Version().Replace(text, " "), name, category);
        // 作品名自己也可能带着“V2”这样的字样，站点上有完全相同的名字时要认得出来。
        return Version().IsMatch(text) ? title with { Versioned = Read(text, name, category) } : title;
    }

    private static FileTitle Read(string text, string name, TopCategory category)
    {
        var video = category == TopCategory.Video;
        // 剧集的 S01E03 后面都是格式和发布信息。不是第一季时保留季数参与比较，S00 是特别篇。
        if (video) text = SeasonEpisode().Replace(Airing().Replace(text, ""),
            m => int.Parse(m.Groups["season"].Value) is not 1 and var season ? $" S{season}" : "");

        // 字幕组常把各部分全放在括号里：[字幕组][作品名][01][1080p]。去掉第一个和标注，剩下唯一的一个才是作品名。
        if (video && string.IsNullOrWhiteSpace(Bracket().Replace(text, "")) &&
            Bracket().Matches(text).Select(m => m.Groups["text"].Value.Trim()).ToArray() is [var first, .. var rest] &&
            rest.Where(part => !IsLabel(part)).ToArray() is [var only] && Normalize(only).Length > 0)
        {
            return Kind(first) switch
            {
                Prefix.Label => new FileTitle(only, only, []),
                Prefix.Edition => new FileTitle(first + only, first + only, []),
                _ => new FileTitle(only, first + only, [first])
            };
        }

        // 开头的括号按惯例是社团、字幕组或展会。写着季数、外传、重制版等内容的是作品名的一部分，要保留。
        var (core, whole, groups) = ("", "", new List<string>());
        while (LeadingBracket().Match(text) is { Success: true } leading)
        {
            text = text[leading.Length..];
            var part = leading.Groups["text"].Value.Trim();
            var kind = part.Length == 0 ? Prefix.Label : Kind(part);
            if (kind == Prefix.Label) continue;
            whole += leading.Value;
            if (kind == Prefix.Edition) core += part;
            else groups.Add(part);
        }
        // 后面的括号只有写着格式、语言等标注时才去掉。
        text = Bracket().Replace(text, group => IsLabel(group.Groups["text"].Value.Trim()) ? " " : group.Value);
        if (video) text = Episode().Replace(text.TrimEnd(), "");

        return Normalize(core + text).Length > 0 ? new FileTitle(core + text, whole + text, groups) : new FileTitle(name, name, []);

        bool IsLabel(string part) => video && Episodes().IsMatch(part) || !Edition().IsMatch(part) && (Label().IsMatch(part) || IsTeam(part));
    }

    // 开头的括号整个都认得出来才能忽略。季数和版本最先看，它们也会和字幕组写在一起。
    // 单独的数字在后面是集数，放在开头分不清是集数还是季数，算说不清的。
    private static Prefix Kind(string part) =>
        Edition().IsMatch(part) ? Prefix.Edition
        : Label().IsMatch(part) || Event().IsMatch(part) || IsTeam(part) ? Prefix.Label
        : EditionLike().IsMatch(part) ? Prefix.Edition : Prefix.Unknown;

    // 几个小组合作时用 & 连起来，认得其中一个，其余的也是小组。
    private static bool IsTeam(string part) => Partners().Split(part).Any(name => Team().IsMatch(name));

    private enum Prefix { Label, Edition, Unknown }

    // 站点给出的、和这部作品有关的全部名字。
    private static IEnumerable<string> Credits(WorkMetadata work)
    {
        IEnumerable<WorkCreator> people = work.Details switch
        {
            WorkDetails.Audio a => [.. a.Authors, .. a.VoiceActors, .. a.ScreenWriters, .. a.Illustrators, .. a.Musicians],
            WorkDetails.Game g => [.. g.Authors, .. g.VoiceActors, .. g.ScreenWriters, .. g.Illustrators, .. g.Musicians],
            WorkDetails.Video v => [.. v.Directors, .. v.Actors, .. v.ScreenWriters, .. v.Illustrators, .. v.Musicians],
            WorkDetails.Picture p => [.. p.Authors, .. p.Actors, .. p.Illustrators],
            WorkDetails.Text x => x.Author == null ? x.Illustrators : [x.Author, .. x.Illustrators],
            _ => []
        };
        IEnumerable<WorkCircle?> circles = work.Details is WorkDetails.Video { Makers: var makers } ? [work.Circle, .. makers] : [work.Circle];
        return people.Concat(work.Creators).SelectMany(p => p.Aliases.Prepend(p.Name))
            .Concat(circles.OfType<WorkCircle>().SelectMany(c => c.Aliases.Prepend(c.Name)))
            // 其余的开发商、发行商和出版社等只写在附加信息里。
            .Concat(work.Infos.Values.SelectMany(value => Separator().Split(value)));
    }

    /// <summary>只忽略大小写、全半角和空格，标点都保留。</summary>
    internal static string Spell(string title) =>
        string.Concat(WebUtility.HtmlDecode(title).Normalize(NormalizationForm.FormKC).Where(c => !char.IsWhiteSpace(c))).ToLowerInvariant();

    /// <summary>忽略大小写、全半角、空格，以及不能出现在文件名里或常被省略的标点。</summary>
    internal static string Normalize(string title)
    {
        var text = WebUtility.HtmlDecode(title).Normalize(NormalizationForm.FormKC);
        var result = new StringBuilder(text.Length);
        foreach (var c in text)
            // 感叹号和加号可以写进文件名，也常用来区分续作，要保留。
            if (char.IsLetterOrDigit(c) || c is '!' or '+' or '&' || char.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
                result.Append(char.ToLowerInvariant(c));
        return result.ToString();
    }

    /// <summary>较短的名字占较长名字的比例，用来区分同样包含文件名的几个候选。</summary>
    internal static double LengthRatio(string a, string b) =>
        a.Length == 0 || b.Length == 0 ? 0 : Math.Min(a.Length, b.Length) / (double)Math.Max(a.Length, b.Length);

    [GeneratedRegex(@"(?<![A-Za-z])(?:RJ|BJ|VJ|RE|RG)\d{5,8}(?!\d)", RegexOptions.IgnoreCase)]
    private static partial Regex ProductCode();

    // 版本号后面紧跟的“-GOG”一类是发布渠道，一起去掉。
    [GeneratedRegex(@"(?<![A-Za-z])(?:ver(?:sion)?[.\s]*|v)\d+(?:[._]\d+)*[a-z]?(?:-[A-Za-z][A-Za-z0-9]*\s*$|(?![A-Za-z0-9]))", RegexOptions.IgnoreCase)]
    private static partial Regex Version();

    [GeneratedRegex(@"^\s*(?:\[(?<text>[^\[\]]*)\]|【(?<text>[^【】]*)】|\((?<text>[^()]*)\)|（(?<text>[^（）]*)）)(?=\s*\S)")]
    private static partial Regex LeadingBracket();

    [GeneratedRegex(@"\[(?<text>[^\[\]]*)\]|【(?<text>[^【】]*)】|\((?<text>[^()]*)\)|（(?<text>[^（）]*)）")]
    private static partial Regex Bracket();

    // 整个括号里只有这些标注才算。写着别的内容时可能是季数、卷数或另一个版本，不能忽略。
    [GeneratedRegex("""
        ^(?:(?:
            音声|音聲|ボイス|ASMR|游戏|遊戲|ゲーム|漫画|漫畫|动画|動畫|アニメ|小说|小說|CG集?|写真集?|寫真集?|同人[志誌]?
            |[\p{L}\p{M}\p{N}.☆★!！]*(?:汉化|漢化|翻译|翻譯|翻訳)版?
            |(?:中文|日文|英文|[简簡繁日中英双雙][体體语語]?|[内內][嵌封]|外挂|外掛|特效|官方|无|無)*(?:中字|字幕)版?
            |(?:简|簡|繁)[体體]?(?:中文)?版?|中文版?|日文版?|日[语語]版?|英文版?|生肉|熟肉|CH[ST]|JPN?|JAP|ENG?|DL版?
            |\d{3,4}p|\d{3,4}x\d{3,4}|[248]k|WEB(?:-?DL|Rip)?|BD(?:Rip)?|DVD(?:Rip)?|[xh]\.?26[45]|HEVC|AVC|AAC|FLAC|MP[34]|WAV|MKV|10-?bit
            |(?:PC|Steam|GOG|Switch|PS[1-5V]|安卓|Android|iOS)版?|双端|雙端|官中|官方中文|机翻|機翻|RPG|SLG|ADV|AVG|ACT|STG
            |R-?18|18禁|无修正|無修正|无码|\d{8}|\d{6}|\d{4}[-.]\d{2}[-.]\d{2}
        )(?:[\s_&+,，、/\-]+|$))+$
        """, RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex Label();

    // 括号里有这些内容时说的是另一季、另一个版本或衍生作品，不是发布信息。
    [GeneratedRegex("""
        第\s*[0-9一二三四五六七八九十两兩]{1,3}\s*[季期部章卷巻作弹彈]
        |(?<![0-9])[0-9一二三四五六七八九十]{1,3}\s*[季期](?![0-9])
        |(?<![A-Za-z])(?:S|Seasons?|Vol(?:ume)?|Part|Chapter)[\s._-]*[0-9]{1,3}(?![0-9A-Za-z])
        |[0-9]+(?:st|nd|rd|th)\s+(?:season|stage|anniversary)
        |(?<![A-Za-z])(?:II|III|IV|VI{0,3}|IX)(?![A-Za-z])
        |重制|重製|复刻|復刻|リメイク|リマスター|高清版|完全版|完整版|[加强強増豪特限初通][强強華华装裝定回常版]版
        |外传|外傳|外伝|番外|特别篇|特別篇|特別編|特典|剧场版|劇場版|[总總総]集|[前后後中续続][篇編编]|[续続]作|序章|[终終]章|完结|完結
        |前[传傳伝]|[后後][传傳伝]|前日[谭譚谈談]|[后後]日[谭譚谈談]
        |导演剪辑|体验版|體驗版|体験版|试玩|試玩|抢先体验|追加|拡張|扩展|资料片|資料片|アペンド|ファンディスク
        |(?<![A-Za-z])(?:remake|remaster(?:ed)?|remix|reboot|definitive|enhanced|deluxe|complete|goty|edition|director'?s\s*cut
            |demo|trial|beta|early\s*access|DLC|append|fan\s*dis[ck]|FD|OVA|OAD|SP|movie|side\s*story|spin-?off|sequel|prequel)(?![A-Za-z])
        """, RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex Edition();

    // 不在上面列出、但结尾这样写的，多半也是某一篇、某一版。
    [GeneratedRegex(@"[篇編编版章部季卷巻]$")]
    private static partial Regex EditionLike();

    // 翻译、字幕和压制的小组，和作品本身无关。要整个是小组的名字，旁边还写着别的内容时不能一起忽略。
    // 最后一行是名字里看不出来、又很常见的几个。没有列出的会请用户确认。
    [GeneratedRegex("""
        ^(?:[A-Za-z0-9]+-)*[\p{L}\p{M}\p{N}_.☆★!！]*(?:
            (?:字幕|汉化|漢化|翻译|翻譯|翻訳|压制|壓制|搬运|搬運|发布|發布|制作|製作)[组組社团團]
            |(?i:subs?)|(?<![A-Za-z])(?i:raws?)|(?<=[a-z])Raws?)$
        |^(?i:ANi|LoliHouse|VCB-Studio|SubsPlease|Nekomoe\ kissaten|喵萌奶茶屋|澄空学园|雪飘工作室|UHA-WINGS|GM-Team)$
        """, RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex Team();

    [GeneratedRegex(@"\s*[&＆×]\s*|\s+x\s+")]
    private static partial Regex Partners();

    // 同人志写在最前面的展会。
    [GeneratedRegex(@"^(?:(?:C|FF|CP|CWT|M3)[\s\-]*\d{2,3}(?:春|秋)?|(?:コミケ(?:ット)?|Comiket|COMIC\s*1|COMITIA|コミティア|サンクリ|こみトレ|(?:博麗神社)?例大祭|(?:東方)?紅楼夢)[\s☆★\-]*\d{0,4})$", RegexOptions.IgnoreCase)]
    private static partial Regex Event();

    [GeneratedRegex(@"\s*[()（）×&＆/／、,，;；+＋|｜]\s*|\s+(?:x|feat\.?)\s+", RegexOptions.IgnoreCase)]
    private static partial Regex Separator();

    [GeneratedRegex(@"(?:\s+-\s+|\s*第\s*|\s+EP?\s*|\s*[\[【])\d{1,3}(?:v\d)?\s*(?:[话話集]|[\]】])?$", RegexOptions.IgnoreCase)]
    private static partial Regex Episode();

    // 单独占一个括号的集数，例如 [01]、[01-12 Fin]、[全12话]。
    [GeneratedRegex(@"^(?:全\s*\d{1,3}\s*[话話集]|(?:第\s*)?\d{1,3}(?:v\d)?(?:\s*[-~～]\s*\d{1,3})?\s*(?:[话話集]|END|FIN|完|全集|合集)*)$", RegexOptions.IgnoreCase)]
    private static partial Regex Episodes();

    [GeneratedRegex(@"[.\s_]+S(?<season>\d{1,2})[.\s_]*E\d{1,3}(?!\d).*$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex SeasonEpisode();

    [GeneratedRegex(@"★?\s*(?:\d{4}年)?\d{1,2}月新番\s*★?")]
    private static partial Regex Airing();
}

/// <summary>文件名里的作品名。</summary>
/// <param name="CoreText">作品名。开头说不清是社团还是作品名的括号不算在内。</param>
/// <param name="FullText">连同那些括号在内的名字。站点的标题本身也可能以括号开头。</param>
/// <param name="Groups">开头说不清是什么的括号，见 <see cref="TitleMatch.FindUnexplained"/>。</param>
internal sealed record FileTitle(string CoreText, string FullText, IReadOnlyList<string> Groups)
{
    /// <summary>没有去掉“v2”这类版本号的名字。文件名里没有版本号时为空。</summary>
    internal FileTitle? Versioned { get; init; }

    /// <summary>已经整理成可以直接比较的写法。</summary>
    internal string Core { get; } = TitleMatch.Normalize(CoreText);
    private string Full { get; } = TitleMatch.Normalize(FullText);

    /// <summary>从最完整的写法开始，标点都保留。</summary>
    private string[] Spellings => [.. Versioned?.Spellings ?? [], TitleMatch.Spell(FullText), TitleMatch.Spell(CoreText)];

    /// <param name="title">用 <see cref="TitleMatch.Normalize"/> 整理过的站点标题。</param>
    internal bool IsSame(string title) => title.Length > 0 && (title == Core || title == Full || Versioned?.IsSame(title) == true);

    /// <summary>连同开头说不清的括号都一致。</summary>
    internal bool IsWhole(string title) => title == Full || Versioned?.IsWhole(title) == true;

    /// <summary>名称都算一致时，看写法差多少。数字越小越接近，连标点都相同的排在最前。</summary>
    /// <param name="title">站点标题的原文。</param>
    internal int DistanceTo(string title)
    {
        var index = Array.IndexOf(Spellings, TitleMatch.Spell(title));
        return index < 0 ? int.MaxValue : index;
    }
}
