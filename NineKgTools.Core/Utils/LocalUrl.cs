namespace NineKgTools.Utils;

public static class LocalUrl
{
    /// <summary>
    /// 登录后的跳转目标只能是站内路径。浏览器把反斜杠当作斜杠，并在解析前丢弃制表符和换行，
    /// 因此以 "/\" 开头或夹带控制字符的地址与 "//host" 一样会跳到站外。
    /// </summary>
    public static bool IsLocal(string? url) =>
        !string.IsNullOrEmpty(url) && url[0] == '/' && !url.StartsWith("//", StringComparison.Ordinal)
        && !url.Any(c => c == '\\' || char.IsControl(c));
}
