using System.Net;
using System.Text;
using HtmlAgilityPack;

namespace NineKgTools.Utils;

/// <summary>
/// 站点简介和手写描述只保留排版标签与安全属性。输出由这里重新拼接，不沿用原始标签文本。
/// </summary>
public static class HtmlSanitizer
{
    private static readonly HashSet<string> Allowed = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "abbr", "b", "blockquote", "br", "caption", "center", "code", "col", "colgroup", "dd", "del", "div",
        "dl", "dt", "em", "figcaption", "figure", "font", "h1", "h2", "h3", "h4", "h5", "h6", "hr", "i", "img",
        "ins", "li", "mark", "ol", "p", "pre", "q", "rp", "rt", "ruby", "s", "small", "span", "strike", "strong",
        "sub", "sup", "table", "tbody", "td", "tfoot", "th", "thead", "tr", "u", "ul"
    };

    // 连同内容一起丢弃。其余未知标签只去掉标签本身，保留里面的文字。
    private static readonly HashSet<string> Dropped = new(StringComparer.OrdinalIgnoreCase)
    {
        "applet", "audio", "base", "button", "canvas", "embed", "frame", "frameset", "head", "iframe",
        "input", "link", "math", "meta", "noscript", "object", "option", "script", "select", "source", "style",
        "svg", "template", "textarea", "title", "track", "video"
    };

    private static readonly HashSet<string> Void = new(StringComparer.OrdinalIgnoreCase) { "br", "col", "hr", "img" };

    private static readonly HashSet<string> Attributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "align", "alt", "class", "color", "colspan", "dir", "face", "height", "lang", "rowspan", "size", "title",
        "valign", "width"
    };

    public static string Sanitize(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return string.Empty;
        var document = new HtmlDocument();
        document.LoadHtml(html);
        var output = new StringBuilder(html.Length);
        foreach (var node in document.DocumentNode.ChildNodes) Write(node, output, 0);
        return output.ToString();
    }

    private static void Write(HtmlNode node, StringBuilder output, int depth)
    {
        // 正常页面远低于这个层数。异常嵌套只截断更深的内容，避免递归耗尽调用栈。
        if (depth > 128) return;
        if (node.NodeType == HtmlNodeType.Text)
        {
            output.Append(WebUtility.HtmlEncode(HtmlEntity.DeEntitize(((HtmlTextNode)node).Text)));
            return;
        }
        if (node.NodeType != HtmlNodeType.Element || Dropped.Contains(node.Name)) return;

        var keep = Allowed.Contains(node.Name);
        var name = node.Name.ToLowerInvariant();
        if (keep)
        {
            var attributes = new StringBuilder();
            foreach (var attribute in node.Attributes)
            {
                if (Attributes.Contains(attribute.Name))
                    Append(attributes, attribute.Name.ToLowerInvariant(), HtmlEntity.DeEntitize(attribute.Value));
            }

            if (name == "a")
            {
                if (SafeUrl(node.GetAttributeValue("href", ""), "mailto") is { } href)
                {
                    Append(attributes, "href", href);
                    Append(attributes, "target", "_blank");
                    Append(attributes, "rel", "noopener noreferrer");
                }
            }
            else if (name == "img")
            {
                // 没有可用地址的图片只会留下破图图标。
                if (SafeUrl(node.GetAttributeValue("src", "")) is not { } source) return;
                Append(attributes, "src", source);
            }
            output.Append('<').Append(name).Append(attributes).Append('>');
        }

        if (Void.Contains(name)) return;
        foreach (var child in node.ChildNodes) Write(child, output, depth + 1);
        if (keep) output.Append("</").Append(name).Append('>');
    }

    private static void Append(StringBuilder attributes, string name, string value) =>
        attributes.Append(' ').Append(name).Append("=\"").Append(WebUtility.HtmlEncode(value)).Append('"');

    // 只放行 http、https、额外指定的协议和站内相对地址。浏览器会忽略地址中的控制字符，须先拒绝。
    private static string? SafeUrl(string? value, string? extraScheme = null)
    {
        var url = HtmlEntity.DeEntitize(value ?? "").Trim();
        if (url.Length == 0 || url.Any(char.IsControl)) return null;
        if (url.StartsWith("//", StringComparison.Ordinal)) return url.Contains('\\') ? null : url;

        var separator = url.IndexOfAny([':', '/', '?', '#']);
        if (separator < 0 || url[separator] != ':') return url.Contains('\\') ? null : url;
        var scheme = url[..separator];
        return scheme.Equals("http", StringComparison.OrdinalIgnoreCase)
               || scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
               || extraScheme != null && scheme.Equals(extraScheme, StringComparison.OrdinalIgnoreCase)
            ? url
            : null;
    }
}
