using NineKgTools.Core.Services.Files;

namespace NineKgTools.Desktop.Services;

/// <summary>读取用户选的图片。它可能在断开的网络盘上，所以在后台限时读取，窗口照常可用。</summary>
internal static class PickedImage
{
    /// <exception cref="IOException">读不到，或者所在的存储没有答复。</exception>
    public static async Task<byte[]> ReadAsync(StorageProbe storage, string path)
    {
        var (answered, bytes) = await storage.ReadAsync(path, () => File.ReadAllBytes(path), patient: true);
        return answered ? bytes! : throw new IOException(StorageProbe.NoAnswer);
    }
}
