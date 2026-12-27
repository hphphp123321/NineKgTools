namespace NineKgTools.Core.Services.Files;

/// <summary>
/// 登记的位置在不在一个文件夹里。写法一样的不用看磁盘。只有大小写不一样的，可能是同一个文件夹，也可能是旁边的另一个，到磁盘上看，同一种写法只看一次。
/// </summary>
/// <param name="folder">见 <see cref="SourceDiscovery.Normalize"/>。</param>
internal sealed class FolderScope(string folder, StorageProbe storage)
{
    private readonly Dictionary<string, bool> _spellings = new(StringComparer.Ordinal);

    /// <returns>它自己也算。现在看不出来的不算。</returns>
    public async Task<bool> ContainsAsync(string path, CancellationToken ct)
    {
        if (SourcePresence.IsInside(folder, path)) return true;
        if (!SourcePresence.MayBeInside(folder, path)) return false;
        var spelling = path[..folder.Length];
        if (!_spellings.TryGetValue(spelling, out var isSame)) _spellings[spelling] = isSame = await storage.AreSamePlaceAsync(folder, spelling, ct) == true;
        return isSame;
    }
}
