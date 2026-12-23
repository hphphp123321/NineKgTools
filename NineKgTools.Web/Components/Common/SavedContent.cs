using System.Text.Json;

namespace NineKgTools.Components.Common;

/// <summary>记住上次读取或保存时的内容，和现在的比较，就知道有没有没保存的修改。</summary>
public sealed class SavedContent
{
    private string? _saved;

    /// <summary>正在进行的保存，内容写好或者没有成功时结束，结果是有没有写好。它不抛出异常，没有在保存时为 null。</summary>
    public Task<bool>? Saving { get; private set; }

    /// <summary>把现在的内容当作已保存的。</summary>
    public void Remember(object content) => _saved = JsonSerializer.Serialize(content);

    /// <summary>还没有读取到内容时不算有修改。</summary>
    public bool Differs(object content) => _saved != null && _saved != JsonSerializer.Serialize(content);

    /// <summary>
    /// 保存这时的内容。保存期间又改的内容仍然算没保存。没有成功时恢复成保存之前的样子。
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
        var before = parts.Select(part => part.Saved._saved).ToArray();
        foreach (var (saved, content) in parts)
        {
            saved.Remember(content);
            saved.Saving = result.Task;
        }
        try
        {
            await save(() => Finish(true));
            Finish(true);
        }
        finally { Finish(false); }

        void Finish(bool written)
        {
            if (!result.TrySetResult(written)) return; // 已经有结果了
            foreach (var ((saved, _), old) in parts.Zip(before))
            {
                if (!written) saved._saved = old;
                if (saved.Saving == result.Task) saved.Saving = null;
            }
        }
    }
}
