using System.Text;
using Microsoft.Data.Sqlite;

namespace NineKgTools.Desktop.Services;

/// <summary>
/// 找出连接串实际会打开的磁盘文件，规则和 Microsoft.Data.Sqlite、SQLite 一致。
/// </summary>
internal static class SqliteFile
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

    /// <summary>
    /// 内存库和临时库返回 null。相对路径原样返回，和 SQLite 一样相对于当前目录。
    /// 文件名不是有效的 UTF-8 时抛出 <see cref="IOException"/>，这时无法知道会打开哪个文件。
    /// </summary>
    public static string? Resolve(SqliteConnectionStringBuilder options)
    {
        var source = options.DataSource;
        var memory = options.Mode == SqliteOpenMode.Memory;
        // SQLite 只认小写的 file:。连接串指定内存模式时，驱动会补上这个前缀。
        if (!source.StartsWith("file:", StringComparison.Ordinal))
        {
            if (!memory) return source is "" or ":memory:" ? null : source;
            source = "file:" + source;
        }

        // 语法见 https://sqlite.org/uri.html
        var parts = source["file:".Length..].Split('#', 2)[0].Split('?', 2);
        var path = parts[0];
        if (path.StartsWith("//", StringComparison.Ordinal))
        {
            // 主机名只能为空或 localhost，写了别的 SQLite 自己会拒绝打开。
            var slash = path.IndexOf('/', 2);
            if (slash < 0 || path[2..slash] is not ("" or "localhost")) return null;
            path = path[slash..];
        }
        // 这里的 mode 优先于连接串的 Mode，写了几个时以最后一个为准。
        foreach (var option in parts.Length > 1 ? parts[1].Split('&') : [])
        {
            var pair = option.Split('=', 2);
            if (Decode(pair[0]) == "mode") memory = pair.Length > 1 && Decode(pair[1]) == "memory";
        }
        path = Decode(path);
        return memory || path is "" or ":memory:" ? null : path;
    }

    // 不完整的转义保持原样，%00 之后的内容会被忽略。
    private static string Decode(string text)
    {
        var raw = Encoding.UTF8.GetBytes(text);
        var bytes = new List<byte>(raw.Length);
        for (var i = 0; i < raw.Length; i++)
        {
            if (raw[i] == '%' && i + 2 < raw.Length && char.IsAsciiHexDigit((char)raw[i + 1]) && char.IsAsciiHexDigit((char)raw[i + 2]))
            {
                var value = Convert.ToByte(Encoding.ASCII.GetString(raw, i + 1, 2), 16);
                if (value == 0) break;
                bytes.Add(value);
                i += 2;
            }
            else bytes.Add(raw[i]);
        }
        try { return StrictUtf8.GetString(bytes.ToArray()); }
        catch (DecoderFallbackException) { throw new IOException("文件名不是有效的 UTF-8"); }
    }
}
