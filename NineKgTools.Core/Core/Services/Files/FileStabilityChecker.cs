using System.Collections.Concurrent;
using System.Diagnostics;
using NineKgTools.Core.Models.Media.Source;
using Serilog;

namespace NineKgTools.Core.Services.Files;

/// <summary>等一个文件或文件夹写完，等到了什么。</summary>
internal enum Stability
{
    /// <summary>写完了。</summary>
    Ready,

    /// <summary>不在了，或者那里已经换成了别的文件夹。</summary>
    Gone,

    /// <summary>同一个位置已经有一个在等，由它继续。</summary>
    AlreadyWaiting
}

/// <summary>
/// 确认文件和文件夹完全写入之后再处理。大文件可能要拷几个小时，先建好文件夹、过一会儿才往里放的也很多，所以一直等到有结果，
/// 时间长了就看得少一点。监视停止时取消。
/// </summary>
internal sealed class FileStabilityChecker(StorageProbe storage)
{
    private TimeSpan Interval => storage.SettleInterval;
    private const int RequiredStableChecks = 3;

    /// <summary>
    /// 防止同一路径重复检测。值是用来叫醒正在等的那一个的：空着等了很久的隔很长时间才看一次，这时又有人提到它，多半是有了变化。
    /// </summary>
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _pendingPaths = new(SourceDiscovery.PathComparer);

    // 一次放进来很多作品时，同时检查的不能太多。
    private readonly SemaphoreSlim _reading = new(8);

    /// <summary>
    /// 断开的网络盘可能一直没有答复。直接访问会把后台线程全部占住，别的页面打不开，程序也退不出。
    /// </summary>
    private async Task<T?> ReadAsync<T>(string path, Func<T> read, CancellationToken cancellationToken)
    {
        await _reading.WaitAsync(cancellationToken);
        try
        {
            var (answered, value) = await storage.ListAsync(path, read, cancellationToken);
            return answered ? value : throw new IOException("所在的存储没有答复");
        }
        finally { _reading.Release(); }
    }

    /// <param name="isOld">早就在那里的，空着的文件夹也算写完了。刚建好的多半是还没有往里放。</param>
    /// <param name="isIgnored">系统自己放在文件夹里的文件，只有它们的也算空着。</param>
    public async Task<Stability> WaitAsync(string path, Func<bool> isOld, Func<FileInfo, bool> isIgnored, CancellationToken ct)
    {
        // 去重：同一路径只允许一个检测在进行
        var woken = new SemaphoreSlim(0);
        if (_pendingPaths.GetOrAdd(path, woken) is var pending && pending != woken)
        {
            Log.Debug("路径已在稳定性检测中，跳过重复事件: {Path}", path);
            if (pending.CurrentCount == 0) pending.Release();
            return Stability.AlreadyWaiting;
        }
        try
        {
            await Task.Delay(Interval * 0.75, ct); // 让操作系统完成基本的文件创建
            var (previous, stableCount, startedAt) = (default(Contents), 0, Stopwatch.GetTimestamp());
            while (true)
            {
                var (now, lookedAt) = (default(Contents), Stopwatch.GetTimestamp());
                try
                {
                    now = await ReadAsync(path, () => Measure(path, isIgnored, ct), ct);
                    if (now == null)
                    {
                        Log.Debug("等着写完的已经不在了: {Path}", path);
                        return Stability.Gone;
                    }
                    stableCount = now == previous && (!now.IsEmpty || isOld()) ? stableCount + 1 : 0;
                    previous = now;
                    if (stableCount >= RequiredStableChecks && await ReadAsync(path, () => IsReleased(path, now.IsFolder), ct))
                    {
                        Log.Debug("路径已稳定 (大小: {Size}, 文件数: {Count}): {Path}", now.Size, now.Count, path);
                        return Stability.Ready;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 正在写入，或者存储暂时没有答复。读取失败的不能算稳定
                    stableCount = 0;
                    Log.Debug(ex, "等着写完的暂时读不到: {Path}", path);
                }
                // 看到不再变了，按原来的间隔确认
                var delay = stableCount is > 0 and < RequiredStableChecks ? Interval : GetDelay(now, Stopwatch.GetElapsedTime(startedAt), Stopwatch.GetElapsedTime(lookedAt));
                if (delay > Interval && await woken.WaitAsync(delay - Interval, ct)) startedAt = Stopwatch.GetTimestamp();
                await Task.Delay(Interval, ct);
            }
        }
        finally { _pendingPaths.TryRemove(path, out _); }
    }

    /// <summary>现在是什么样。读不到、不在了时为空。</summary>
    public async Task<Taken?> SeeAsync(string path, Func<FileInfo, bool> isIgnored, CancellationToken ct)
    {
        try
        {
            return await ReadAsync(path, () =>
            {
                if (Measure(path, isIgnored, ct) is not { } contents) return null;
                // 刚开始写的还很小，排不进最大的那些，但是最近才改过
                var latest = !contents.IsFolder ? [] : SourceContent.List(path).Select(file => (file.FullName, Stamp: SourceContent.Follow(file)))
                    .OrderByDescending(file => file.Stamp.LastWriteTimeUtc).Take(100).Select(file => new MainFile(Path.GetRelativePath(path, file.FullName), new(file.Stamp.Length, file.Stamp.LastWriteTimeUtc)));
                return new Taken(contents, storage.Identify(path), (storage.Describe(path).Content?.MainFiles ?? []).UnionBy(latest, file => file.Path)
                    .Select(file => file with { Identity = storage.Inspect(Path.Combine(path, file.Path)).Identity }).ToArray());
            }, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// 收下之后再看十分钟，越看越少。Linux 和 macOS 上看不出还有程序开着写，写的一边停下来久一点就会当作写完了，这时收下的只有一半。
    /// </summary>
    /// <param name="taken">收下时是什么样。</param>
    /// <param name="quiet">又变过的，安静多久才算真的写完，是 <see cref="Interval"/> 的多少倍。</param>
    /// <param name="isTaken">还是收下的那一个。换过、改过名的由收到通知的那一边管。</param>
    /// <param name="isHere">看到的是不是原来那个文件夹里的。存储断开时露出来的挂载点里可能有同名的，等它接回来再看，断开的时间不算在里面。</param>
    /// <returns>又变过、安静下来之后是什么样。一直没有变的为空。</returns>
    public async Task<Taken?> WaitForMoreAsync(string path, Taken taken, int quiet, Func<bool> isTaken, Func<Task<bool>> isHere, Func<FileInfo, bool> isIgnored, CancellationToken ct)
    {
        for (var times = 5; times <= 160; times *= 2)
        {
            await Task.Delay(Interval * times, ct);
            while (isTaken() && !await isHere()) await Task.Delay(Interval * 15, ct);
            if (!isTaken()) return null;
            if (await MeasureAsync() is not { } now || now == taken.Contents) continue; // 这次读不到的下次再看
            // 可能一直在变，例如正在玩的游戏不断地写存档，看得越久歇得越久
            var (startedAt, took) = (Stopwatch.GetTimestamp(), TimeSpan.Zero);
            for (var changedAt = startedAt; Stopwatch.GetElapsedTime(changedAt) < Interval * quiet;)
            {
                var rest = GetDelay(now, Stopwatch.GetElapsedTime(startedAt), took);
                await Task.Delay(rest > Interval * 5 ? rest : Interval * 5, ct);
                if (!isTaken()) return null;
                var lookedAt = Stopwatch.GetTimestamp();
                var again = await MeasureAsync();
                took = Stopwatch.GetElapsedTime(lookedAt);
                if (again != null && again == now) continue;
                (now, changedAt) = (again ?? now, Stopwatch.GetTimestamp());
            }
            if (now != taken.Contents && await SeeAsync(path, isIgnored, ct) is { } seen && await isHere()) return seen;
        }
        return null;

        async Task<Contents?> MeasureAsync()
        {
            try { return await ReadAsync(path, () => Measure(path, isIgnored, ct), ct) is { } found && await isHere() ? found : null; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }
    }

    /// <summary>
    /// 过多久再看。等得越久看得越少，还在拷的最长隔 10 秒，文件夹每次都要列一遍里面的，最长隔半分钟，列一遍就要很久的歇得更久。
    /// 一直空着的可能不会再有人往里放东西，不设上限，不能让硬盘为它一直转着。
    /// </summary>
    /// <param name="now">这次看到的，读不到时为空。</param>
    /// <param name="waited">一共等了多久。</param>
    /// <param name="took">这次看了多久。</param>
    internal TimeSpan GetDelay(Contents? now, TimeSpan waited, TimeSpan took)
    {
        var (delay, slowest) = (waited / 20, Interval * (now?.IsFolder == true ? 15 : 5));
        if (now != null && took * 10 > slowest) slowest = took * 10;
        if (now?.IsEmpty != true && delay > slowest) delay = slowest;
        return delay > Interval ? delay : Interval;
    }

    /// <param name="Modified">全部文件的修改时间加在一起。有的先占好全部的位置再往里写（往 Samba 上拷就是这样），大小从头到尾都不变，要看这个。</param>
    /// <param name="IsEmpty">文件夹里还没有放东西。</param>
    internal sealed record Contents(bool IsFolder, long Size, int Count, long Modified, bool IsEmpty);

    /// <summary>收下的时候是什么样。</summary>
    /// <param name="Identity">它自己的标识，见 <see cref="FileIdentity"/>。</param>
    /// <param name="Files">代表作品的和最近改过的文件，连同各自的标识。来源就是单个文件时只有它自己。再看的时候变过的，以前看到的样子在前面。</param>
    internal sealed record Taken(Contents Contents, string? Identity, IReadOnlyList<MainFile> Files);

    /// <returns>不在了时为空。</returns>
    private static Contents? Measure(string path, Func<FileInfo, bool> isIgnored, CancellationToken ct)
    {
        if (SourcePresence.Probe(path) is var state and not PathState.Present) return state == PathState.Missing ? null : throw new IOException("现在读不到");
        var isFolder = Directory.Exists(path);
        var contents = new Contents(isFolder, 0, 0, 0, isFolder);
        foreach (var file in List(path, isFolder))
        {
            ct.ThrowIfCancellationRequested();
            contents = contents with
            {
                Size = contents.Size + file.Length, Count = contents.Count + 1, Modified = unchecked(contents.Modified + file.LastWriteTimeUtc.Ticks), IsEmpty = contents.IsEmpty && isIgnored(file)
            };
        }
        return contents;
    }

    // 没有权限的子文件夹跳过，和识别时一样
    private static IEnumerable<FileInfo> List(string path, bool isFolder) => isFolder ? SourceContent.List(path) : [new FileInfo(path)];

    /// <summary>
    /// Windows 上还在写的，修改时间要到写完才更新。打开时不允许别人写，打得开就是写的那一方已经放开了。只是有人在读的没有关系。
    /// 可能同时在写好几个（种子客户端直接下载到这里），所以都要看。文件特别多时只看最近修改过的。
    /// </summary>
    /// <exception cref="IOException">还有程序开着写。</exception>
    private static bool IsReleased(string path, bool isFolder)
    {
        foreach (var file in StorageProbe.Reporting(List(path, isFolder).OrderByDescending(file => file.LastWriteTimeUtc).Take(1000)))
            try
            {
                using var stream = File.Open(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
            }
            catch (UnauthorizedAccessException) { } // 没有访问权限，不代表文件在被写入
        return true;
    }
}
