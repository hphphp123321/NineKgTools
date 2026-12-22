using System.Text.Json;

namespace NineKgTools.Components.Common;

/// <summary>记住上次读取或保存时的内容，和现在的比较，就知道有没有没保存的修改。</summary>
public sealed class SavedContent
{
    private string? _saved;

    /// <summary>把现在的内容当作已保存的，返回之前记住的，供没有保存成功时恢复。</summary>
    public string? Remember(object content)
    {
        var before = _saved;
        _saved = JsonSerializer.Serialize(content);
        return before;
    }

    public void Restore(string? before) => _saved = before;

    /// <summary>还没有读取到内容时不算有修改。</summary>
    public bool Differs(object content) => _saved != null && _saved != JsonSerializer.Serialize(content);

    /// <summary>
    /// 保存这时的内容。写入期间离开页面不会丢，所以一开始就算已保存，没有成功再恢复。期间又改的内容仍然算没保存。
    /// </summary>
    public async Task SaveAsync(object content, Func<Task> save)
    {
        var before = Remember(content);
        try
        {
            await save();
        }
        catch
        {
            Restore(before);
            throw;
        }
    }
}
