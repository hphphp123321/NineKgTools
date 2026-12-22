using System.Text.Json;

namespace NineKgTools.Components.Common;

/// <summary>记住上次读取或保存时的内容，和现在的比较，就知道有没有没保存的修改。</summary>
public sealed class SavedContent
{
    private string? _saved;

    public static string Read(object content) => JsonSerializer.Serialize(content);

    public void Remember(object content) => _saved = Read(content);

    /// <summary>保存需要时间，期间可能又改了别的。保存前先 <see cref="Read"/>，成功后记住当时的内容。</summary>
    public void RememberSaved(string content) => _saved = content;

    /// <summary>还没有读取到内容时不算有修改。</summary>
    public bool Differs(object content) => _saved != null && _saved != Read(content);
}
