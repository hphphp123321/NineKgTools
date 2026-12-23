using System.Text.Json;

namespace NineKgTools.Components.Common;

/// <summary>记住上次读取或保存时的内容，和现在的比较，就知道有没有没保存的修改。</summary>
public sealed class SavedContent
{
    private string? _saved; // 最后一次写好的内容，不是最后一次提交的
    private readonly List<(string Content, Task<bool> Result)> _saving = []; // 正在写的，先开始的在前

    /// <summary>正在进行的保存，内容写好或者没有成功时结束，结果是有没有写好。它不抛出异常，没有在保存时为 null。</summary>
    public Task<bool>? Saving => _saving is [.., var last] ? last.Result : null;

    /// <summary>把现在的内容当作已保存的。</summary>
    public void Remember(object content)
    {
        var text = JsonSerializer.Serialize(content);
        // 正在写的时候重新读到的就是正在写的内容，能不能算数还要等结果。
        if (_saving is [.., var last]) _saving[^1] = last with { Content = text };
        else _saved = text;
    }

    /// <summary>还没有读取到内容时不算有修改。</summary>
    public bool Differs(object content) =>
        (_saving is [.., var last] ? last.Content : _saved) is { } saved && saved != JsonSerializer.Serialize(content);

    /// <summary>
    /// 保存这时的内容。保存期间又改的内容仍然算没保存。没有成功时回到上一次写好的内容，连着几次都没有成功也一样。
    /// 写好之前离开页面要等结果，见 <see cref="UnsavedChangesGuard"/>。
    /// </summary>
    public Task SaveAsync(object content, Func<Task> save) => SaveAsync(content, _ => save());

    /// <param name="save">参数在内容写好之后调用。后面还有更新搜索索引一类的事要做时，离开页面不必等它们。</param>
    public Task SaveAsync(object content, Func<Action, Task> save) => SaveAsync([(this, content)], save);

    /// <summary>几处内容写进同一个地方，一起保存。</summary>
    public static async Task SaveAsync(IReadOnlyCollection<(SavedContent Saved, object Content)> parts, Func<Action, Task> save)
    {
        // 页面先显示这次保存的结果，再轮到等着离开的一方。
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        foreach (var (saved, content) in parts) saved._saving.Add((JsonSerializer.Serialize(content), result.Task));
        try
        {
            await save(() => Finish(true));
            Finish(true);
        }
        finally { Finish(false); }

        void Finish(bool written)
        {
            if (!result.TrySetResult(written)) return; // 已经有结果了
            foreach (var (saved, _) in parts) saved.End(result.Task, written);
        }
    }

    // 写入按开始的顺序完成。没有写成的去掉就行，前面写成的和后面还在写的都不受影响。
    private void End(Task<bool> save, bool written)
    {
        var i = _saving.FindIndex(s => s.Result == save);
        if (written) _saved = _saving[i].Content;
        _saving.RemoveAt(i);
    }
}
