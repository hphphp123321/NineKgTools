using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using HtmlAgilityPack;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;

namespace NineKgTools.Core.Services.Websites.DLsite;

/// <summary>单个作品页。只读取主体表格，不把推荐区和重复的移动版页面并入作品。</summary>
internal sealed partial class DLsiteWorkPage
{
    private readonly HtmlNode _root;
    private readonly Dictionary<string, HtmlNode> _fields = new();

    public string Id { get; }
    public Uri Link { get; }
    public string Title { get; }
    public Category Category { get; }

    public DLsiteWorkPage(HtmlDocument document, string expectedId)
    {
        _root = document.DocumentNode;
        Id = expectedId;
        Link = VerifiedLink();
        Title = CleanTitle(Meta("og:title") ?? Text(_root.SelectSingleNode("//h1[@id='work_name']")));
        if (Title.Length == 0) throw new InvalidDataException($"DLsite 作品 {Id} 缺少标题");

        ReadTable("work_outline");
        ReadTable("work_maker");
        var kind = Field("作品形式", "作品类型");
        var format = Field("文件形式");
        if (kind.Length == 0 && format.Length == 0)
            throw new InvalidDataException($"DLsite 作品 {Id} 缺少作品和文件类型");
        Category = Classify(kind, format);
    }

    private Uri VerifiedLink()
    {
        Uri? result = null;
        var links = _root.SelectNodes("//meta[@property='og:url'] | //link[@rel='canonical']");
        foreach (var node in links ?? Enumerable.Empty<HtmlNode>())
        {
            var url = Attribute(node, node.Name == "meta" ? "content" : "href");
            if (DLsiteUtils.ProductLink(url) is not { } product || product.Id != Id)
                throw new InvalidDataException($"DLsite 作品 {Id} 的页面链接无效或编号不符");
            result ??= product.Link;
        }
        return result ?? throw new InvalidDataException($"DLsite 作品 {Id} 缺少可核对的页面链接");
    }

    private void ReadTable(string id)
    {
        var table = _root.SelectSingleNode($"//table[@id='{id}']");
        if (table == null) return;
        foreach (var row in table.SelectNodes(".//tr[th and td]") ?? Enumerable.Empty<HtmlNode>())
            _fields.TryAdd(Text(row.SelectSingleNode("th")), row.SelectSingleNode("td"));
    }

    internal static string Text(HtmlNode? node) => WebUtility.HtmlDecode(node?.InnerText ?? "").Trim();

    internal static string? Attribute(HtmlNode? node, string name) =>
        WebUtility.HtmlDecode(node?.GetAttributeValue(name, ""))?.Trim() is { Length: > 0 } text ? text : null;

    private string? Meta(string name) => Attribute(_root.SelectSingleNode($"//meta[@property='{name}']"), "content");

    private string Field(params string[] keys) =>
        keys.Select(key => Text(_fields.GetValueOrDefault(key))).FirstOrDefault(value => value.Length > 0) ?? "";

    private IEnumerable<string> Names(params string[] keys)
    {
        foreach (var key in keys)
        {
            if (!_fields.TryGetValue(key, out var cell)) continue;
            if (cell.SelectNodes(".//a") is { Count: > 0 } links)
            {
                foreach (var link in links)
                    if (Text(link) is { Length: > 0 } name) yield return name;
            }
            else if (Text(cell) is { Length: > 0 } text && text != "-")
            {
                yield return text;
            }
        }
    }

    public IEnumerable<string> TagNames => Names("分类");

    public DateTime? ReleaseDate => DateTime.TryParseExact(Field("发售日", "贩卖日"),
        ["yyyy年M月d日", "yyyy-MM-dd", "yyyy/M/d"], CultureInfo.InvariantCulture,
        DateTimeStyles.AllowWhiteSpaces, out var date) ? date : null;

    public string Summary
    {
        get
        {
            var summary = Meta("og:description") ?? "";
            var end = summary.IndexOf("「DLsite", StringComparison.Ordinal);
            if (end >= 0) summary = summary[..end].TrimEnd();
            return summary.Length == 0 ? "暂无简介" : summary;
        }
    }

    public string Description => _root.SelectSingleNode("//div[@itemprop='description']")?.InnerHtml.Trim()
        is { Length: > 0 } html ? html : "暂无描述";

    public WorkImage? Poster => ImageUrl(Meta("og:image")) is { } uri ? Artwork(uri) : null;

    public ImmutableArray<WorkImage> Pictures
    {
        get
        {
            var slider = _root.SelectSingleNode("//div[@ref='product_slider_data']");
            if (slider?.SelectNodes(".//div[@data-src]") is not { } pictures) return [];
            return [.. pictures.Select(n => ImageUrl(Attribute(n, "data-src"))).OfType<Uri>().Distinct().Select(Artwork)];
        }
    }

    private static WorkImage Artwork(Uri url) => new("", url, null, null, 0, 0);

    internal static Uri? ImageUrl(string? url)
    {
        if (url?.StartsWith("//", StringComparison.Ordinal) == true) url = "https:" + url;
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri : null;
    }

    internal static string CleanTitle(string title)
    {
        // 作品页给出的是“作品名 [社团] | DLsite”。搜索列表里只有作品名，末尾的括号可能写着“完全版”，不能当成社团去掉。
        var suffix = title.IndexOf(" | DLsite", StringComparison.Ordinal);
        if (suffix >= 0) title = CircleSuffix().Replace(title[..suffix].TrimEnd(), "");
        return TitleDecoration().Replace(title.Trim(), "").Trim();
    }

    [GeneratedRegex(@" \[[^\]]*\]$")]
    private static partial Regex CircleSuffix();

    [GeneratedRegex(@"【\d+%OFF】|【期間限定\d+円】|<[^>]+>")]
    private static partial Regex TitleDecoration();
}
