using System.Text;
using Microsoft.Data.Sqlite;

namespace NineKgTools.Desktop.Services;

/// <summary>
/// 找出连接串实际会打开的磁盘文件，规则和 Microsoft.Data.Sqlite、SQLite 一致。只用于 macOS 和 Linux。
/// </summary>
internal static class SqliteFile
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

    /// <summary>
    /// 返回绝对路径，文件不一定存在。内存库和临时库返回 null。
    /// 文件名不是有效的 UTF-8 时抛出 <see cref="IOException"/>，这时无法知道会打开哪个文件。
    /// </summary>
    public static string? Resolve(SqliteConnectionStringBuilder options)
    {
        var source = options.DataSource;
        var memory = options.Mode == SqliteOpenMode.Memory;
        // 连接串指定内存模式时，驱动会补上 file:，判断时不分大小写。SQLite 只认小写的。
        if (memory && !source.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) source = "file:" + source;
        if (!source.StartsWith("file:", StringComparison.Ordinal))
            return memory || source is "" or ":memory:" ? null : Expand(source);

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
        return memory || path is "" or ":memory:" ? null : Expand(path);
    }

    // SQLite 自己展开路径：符号链接换成它的目标，".." 去掉前一段，哪怕前一段不存在。
    // 系统不接受不存在的前一段，把路径原样交给它，会以为数据库还没有创建。
    private static string Expand(string path)
    {
        var result = path.StartsWith('/') ? "/" : Environment.CurrentDirectory;
        var rest = new Stack<string>(path.Split('/').Reverse());
        for (var links = 0; rest.TryPop(out var name);)
        {
            if (name is "" or ".") continue;
            if (name == "..") { result = Path.GetDirectoryName(result) ?? result; continue; }
            var next = Path.Combine(result, name);
            if (new FileInfo(next).LinkTarget is not { } target) { result = next; continue; }
            if (++links > 200) throw new IOException("符号链接的层数太多");
            if (target.StartsWith('/')) result = "/";
            foreach (var part in target.Split('/').Reverse()) rest.Push(part);
        }
        return result;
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
