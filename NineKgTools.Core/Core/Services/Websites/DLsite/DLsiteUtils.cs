using System.Web;
using NineKgTools.Core.Models.Identification;

namespace NineKgTools.Core.Services.Websites.DLsite;

public static class DLsiteUtils
{
    private static readonly Uri Origin = new("https://www.dlsite.com/");

    public static string? GetUrlByDLsiteCode(string dlsiteCode)
    {
        var id = DLsiteIdValidator.Normalize(dlsiteCode);
        if (id == null) return null;
        var section = id[0] switch { 'R' => "maniax", 'B' => "books", 'V' => "pro", _ => throw new InvalidDataException() };
        return $"{Origin}{section}/work/=/product_id/{id}.html?locale={DLsiteService.CnLang}";
    }

    public static string? TryGetDLsiteCodeByName(string name) => DLsiteIdValidator.Extract(name);

    // 只接受本站作品页。编号必须来自路径，搜索参数和推荐作品中的编号不代表当前作品。
    internal static (string Id, Uri Link)? ProductLink(string? value)
    {
        if (!Uri.TryCreate(Origin, value, out var url) || url.Scheme != Uri.UriSchemeHttps ||
            !url.IsDefaultPort || url.UserInfo.Length != 0 || url.Host is not ("www.dlsite.com" or "dlsite.com"))
            return null;
        var parts = url.AbsolutePath.Trim('/').Split('/');
        if (parts is not [var section, "work", "=", "product_id", var file] ||
            !section.All(char.IsAsciiLetter) || !file.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ||
            DLsiteIdValidator.Normalize(file[..^5]) is not { } id)
            return null;
        return (id, new Uri(Origin, $"{section}/work/=/product_id/{id}.html"));
    }

    public static void AddUrlLocaleSuffix(ref string url, string locale)
    {
        var builder = new UriBuilder(new Uri(Origin, url));
        var query = HttpUtility.ParseQueryString(builder.Query);
        query["locale"] = locale;
        builder.Query = query.ToString();
        url = builder.Uri.AbsoluteUri;
    }
}
