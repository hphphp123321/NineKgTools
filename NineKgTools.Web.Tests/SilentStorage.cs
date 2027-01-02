using NineKgTools.Core.Services.Files;

namespace NineKgTools.Web.Tests;

/// <summary>其中一个文件夹所在的存储一直没有答复，像断开的网络盘那样。等待的时间缩短，测试不用等满。</summary>
internal sealed class SilentStorage : StorageProbe
{
    private readonly ManualResetEventSlim _answer = new();

    /// <param name="patience">要写入或者打开时等多久。</param>
    public SilentStorage(int patience = 500) => (Limit, PatientLimit) = (TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(patience));

    /// <summary>没有答复的文件夹，为空时全部正常。</summary>
    public string? Folder { get; set; }

    /// <summary>恢复连接，等卡住的访问都返回。测试结束前也要调用。</summary>
    public void Recover()
    {
        var folder = Folder;
        Folder = null;
        _answer.Set();
        if (folder != null) SpinWait.SpinUntil(() => !IsStuck(folder), TimeSpan.FromSeconds(10));
    }

    /// <summary>访问每一级目录和文件之前执行，可以在里面停下来，做完别的事再继续。</summary>
    public Action<string>? Touching { get; set; }

    protected override void Touch(string path)
    {
        if (Folder is { } folder && SourcePresence.IsInside(folder, path)) _answer.Wait();
        Touching?.Invoke(path);
        base.Touch(path);
    }
}
