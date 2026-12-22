using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using NineKgTools.Core.Models.Categories;

namespace NineKgTools.Core.Services.Websites.Search;

/// <summary>
/// 判断文件名和站点标题说的是不是同一个名字。多一个续作编号、副标题或季数都算不同，交给用户确认。
/// 只忽略文件名里常见的标注（社团、编号、版本、格式、集数），以及标点、空格和全半角的差别。
/// </summary>
internal static partial class TitleMatch
{
    /// <summary>从文件名（不含扩展名）取出作品名，并整理成可以直接比较的写法。</summary>
    internal static string FromFileName(string name, TopCategory category)
    {
        var text = Version().Replace(ProductCode().Replace(name, " "), " ");
        // 开头的括号按惯例是社团、字幕组或展会，后面的括号只有写着格式、语言等标注时才去掉。
        while (LeadingBracket().Match(text) is { Success: true } leading) text = text[leading.Length..];
        text = Bracket().Replace(text, group => Label().IsMatch(group.Groups["text"].Value.Trim()) ? " " : group.Value);
        if (category == TopCategory.Video) text = Episode().Replace(text.TrimEnd(), "");
        var title = Normalize(text);
        return title.Length > 0 ? title : Normalize(name);
    }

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

    [GeneratedRegex(@"(?<![A-Za-z])(?:ver(?:sion)?[.\s]*|v)\d+(?:[._]\d+)*[a-z]?(?![A-Za-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex Version();

    [GeneratedRegex(@"^\s*(?:\[[^\[\]]*\]|【[^【】]*】|\([^()]*\)|（[^（）]*）)(?=\s*\S)")]
    private static partial Regex LeadingBracket();

    [GeneratedRegex(@"\[(?<text>[^\[\]]*)\]|【(?<text>[^【】]*)】|\((?<text>[^()]*)\)|（(?<text>[^（）]*)）")]
    private static partial Regex Bracket();

    // 整个括号里只有这些标注才算。写着别的内容时可能是季数、卷数或另一个版本，不能忽略。
    [GeneratedRegex("""
        ^(?:(?:
            音声|音聲|ボイス|ASMR|游戏|遊戲|ゲーム|漫画|漫畫|动画|動畫|アニメ|小说|小說|CG集?|写真集?|寫真集?|同人[志誌]?
            |[^\s\[\]]*(?:汉化|漢化|中字|字幕|翻译|翻譯|翻訳)[^\s\[\]]*
            |(?:简|簡|繁)[体體]?(?:中文)?版?|中文版?|日文版?|日[语語]版?|英文版?|生肉|熟肉|CH[ST]|JPN?|JAP|ENG?|DL版?
            |\d{3,4}p|[248]k|WEB(?:-?DL|Rip)?|BD(?:Rip)?|DVD(?:Rip)?|[xh]\.?26[45]|HEVC|AVC|AAC|FLAC|MP[34]|WAV|MKV|10-?bit
            |R-?18|18禁|无修正|無修正|无码|\d{8}|\d{4}[-.]\d{2}[-.]\d{2}
        )(?:[\s_&+,，、/\-]+|$))+$
        """, RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex Label();

    // 第二季以后写成 S02E01，季数要保留下来参与比较。
    [GeneratedRegex(@"(?:\s+-\s+|\s*第\s*|\s+(?:EP?|S0?1E)\s*|\s*[\[【])\d{1,3}(?:v\d)?\s*(?:[话話集]|[\]】])?$", RegexOptions.IgnoreCase)]
    private static partial Regex Episode();
}
