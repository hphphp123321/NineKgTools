using NineKgTools.Core.Services.Files;

namespace NineKgTools.Desktop.Services;

/// <summary>
/// 一次编辑里用户选的图片。它们可能在断开的网络盘上，所以在后台限时读取，窗口照常可用。
/// 每次编辑各有一份：取消之后又重新编辑，上一次的图片这时才读到，不能放进来。
/// </summary>
internal sealed class PickedImages(StorageProbe storage)
{
    private Task _reading = Task.CompletedTask;

    /// <summary>选好了，还没有读完。</summary>
    public bool IsReading => !_reading.IsCompleted;

    /// <param name="read">读完放进草稿。读不到时抛出，由调用方说明原因。</param>
    public Task ReadAsync(Func<Task> read)
    {
        var reading = read();
        _reading = IsReading ? Task.WhenAll(_reading, reading) : reading;
        return reading;
    }

    /// <summary>保存之前调用：刚选的图片还没有读完，等它们一起保存。</summary>
    /// <returns>可以接着保存。等的这会儿有没读到的时为 false，由用户决定换一张还是不换了。</returns>
    public async Task<bool> WaitAsync()
    {
        if (!IsReading) return true;
        try
        {
            await _reading;
            return true;
        }
        catch { return false; }
    }

    /// <exception cref="IOException">读不到，或者所在的存储没有答复。</exception>
    public async Task<byte[]> ReadFileAsync(string path)
    {
        var (answered, bytes) = await storage.ReadAsync(path, () => File.ReadAllBytes(path), patient: true);
        return answered ? bytes! : throw new IOException(StorageProbe.NoAnswer);
    }
}
