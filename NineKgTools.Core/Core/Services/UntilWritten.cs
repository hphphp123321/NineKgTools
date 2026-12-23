namespace NineKgTools.Core.Services;

/// <summary>
/// 保存之后还要更新搜索索引，可能要等很久的网络。已经写好的内容不受影响，界面不等它：写好就接着用，剩下的在后台做完。
/// </summary>
public static class UntilWritten
{
    /// <summary>内容写好就返回。没有写成时抛出原因。</summary>
    /// <param name="save">写好时把结果交给参数里的方法。</param>
    public static async Task<T> RunAsync<T>(Func<Action<T>, Task<T>> save)
    {
        var written = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        return await await Task.WhenAny(written.Task, save(result => written.TrySetResult(result)));
    }

    /// <inheritdoc cref="RunAsync{T}"/>
    public static Task RunAsync(Func<Action, Task> save) => RunAsync<bool>(async written =>
    {
        await save(() => written(true));
        return true;
    });
}
