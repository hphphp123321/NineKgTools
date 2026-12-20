using NineKgTools.Utils;

namespace NineKgTools.Tests.Utils;

public class HtmlSanitizerTests
{
    [Theory]
    [InlineData("<p>第一段<br>第二段</p>", "<p>第一段<br>第二段</p>")]
    [InlineData("<P ALIGN=\"center\">文本 &amp; &lt;符号&gt;</P>", "<p align=\"center\">文本 &amp; &lt;符号&gt;</p>")]
    [InlineData("<ruby>漢<rt>かん</rt></ruby>", "<ruby>漢<rt>かん</rt></ruby>")]
    [InlineData("<table><tr><td colspan=\"2\">A</td></tr></table>", "<table><tr><td colspan=\"2\">A</td></tr></table>")]
    public void LayoutMarkup_IsPreserved(string html, string expected) =>
        Assert.Equal(expected, HtmlSanitizer.Sanitize(html));

    [Theory]
    [InlineData("前<script>alert(1)</script>后", "前后")]
    [InlineData("<style>p{display:none}</style><p>A</p>", "<p>A</p>")]
    [InlineData("<iframe src=\"https://example.com\"></iframe>B", "B")]
    [InlineData("<svg onload=alert(1)><circle /></svg>C", "C")]
    [InlineData("<form action=\"/api/auth/logout\"><input name=\"x\">D</form>", "D")]
    [InlineData("<!-- 注释 --><p>E</p>", "<p>E</p>")]
    public void ActiveContent_IsRemovedWithItsBody(string html, string expected) =>
        Assert.Equal(expected, HtmlSanitizer.Sanitize(html));

    [Theory]
    [InlineData("<p onclick=\"alert(1)\" style=\"position:fixed\" title=\"a\">A</p>", "<p title=\"a\">A</p>")]
    // 类名可能撞上界面自己的样式类，例如铺满全屏的遮罩，让一个外链盖住整个页面。
    [InlineData("<a href=\"https://example.org/\" class=\"mud-overlay z-100\">x</a>",
        "<a href=\"https://example.org/\" target=\"_blank\" rel=\"noopener noreferrer\">x</a>")]
    [InlineData("<span class=\"mud-dialog\">y</span>", "<span>y</span>")]
    [InlineData("<img src=x onerror=alert(1)>", "<img src=\"x\">")]
    [InlineData("<img src=\"javascript:alert(1)\" alt=\"封面\">", "")]
    [InlineData("<img src=\"data:image/svg+xml;base64,AAAA\">", "")]
    [InlineData("<a href=\"javascript:alert(1)\">链接</a>", "<a>链接</a>")]
    [InlineData("<a href=\"&#106;avascript:alert(1)\">链接</a>", "<a>链接</a>")]
    [InlineData("<a href=\"java&#9;script:alert(1)\">链接</a>", "<a>链接</a>")]
    [InlineData("<a href=\"vbscript:msgbox(1)\">链接</a>", "<a>链接</a>")]
    public void ScriptableAttributesAndUrls_AreDropped(string html, string expected) =>
        Assert.Equal(expected, HtmlSanitizer.Sanitize(html));

    [Theory]
    [InlineData("<a href=\"https://www.dlsite.com/maniax/work/=/product_id/RJ01081508.html\">作品页</a>",
        "<a href=\"https://www.dlsite.com/maniax/work/=/product_id/RJ01081508.html\" target=\"_blank\" rel=\"noopener noreferrer\">作品页</a>")]
    [InlineData("<a href=\"mailto:someone@example.com\">邮件</a>",
        "<a href=\"mailto:someone@example.com\" target=\"_blank\" rel=\"noopener noreferrer\">邮件</a>")]
    [InlineData("<img src=\"//img.dlsite.jp/a.jpg\" alt=\"图 &quot;1&quot;\">", "<img alt=\"图 &quot;1&quot;\" src=\"//img.dlsite.jp/a.jpg\">")]
    [InlineData("<img src=\"api/image/abc.png\">", "<img src=\"api/image/abc.png\">")]
    public void SafeLinksAndImages_AreKept(string html, string expected) =>
        Assert.Equal(expected, HtmlSanitizer.Sanitize(html));

    // U+FFFF 以上的数字实体（表情符号等）要按字符显示，不能变成一串可见的乱码。
    [Theory]
    [InlineData("&#128512; &#x1F600; \ud83d\ude00", "&#128512; &#128512; &#128512;")]
    [InlineData("<p title=\"&#128512;\">&hearts;&nbsp;&amp;lt;</p>", "<p title=\"&#128512;\">♥&#160;&amp;lt;</p>")]
    public void CharacterReferences_AreDecodedOnceIncludingAstralPlanes(string html, string expected) =>
        Assert.Equal(expected, HtmlSanitizer.Sanitize(html));

    [Fact]
    public void UnknownTags_KeepTheirText()
    {
        Assert.Equal("<p>标题正文</p>", HtmlSanitizer.Sanitize("<p><custom-tag>标题</custom-tag><blink>正文</blink></p>"));
    }

    [Fact]
    public void AttributeValues_CannotBreakOutOfQuotes()
    {
        var html = HtmlSanitizer.Sanitize("<p title='a\" onmouseover=\"alert(1)'>A</p>");
        Assert.Equal("<p title=\"a&quot; onmouseover=&quot;alert(1)\">A</p>", html);
    }

    [Fact]
    public void DeepNesting_IsTruncatedInsteadOfOverflowing()
    {
        var html = string.Concat(Enumerable.Repeat("<div>", 5000)) + "深处" + string.Concat(Enumerable.Repeat("</div>", 5000));
        var result = HtmlSanitizer.Sanitize(html);
        Assert.DoesNotContain("深处", result);
        Assert.StartsWith("<div><div>", result);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Empty_ReturnsEmpty(string? html) => Assert.Equal("", HtmlSanitizer.Sanitize(html));
}
