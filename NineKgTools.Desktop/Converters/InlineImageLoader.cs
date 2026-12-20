using System.Collections.Concurrent;
using Avalonia.Media.Imaging;
using Serilog;
using SkiaSharp;

namespace NineKgTools.Desktop.Converters;

internal readonly record struct InlineImage(Bitmap? Bitmap, string? Error);

/// <summary>
/// 简介里的外链图片来自抓取的网页，数量、大小都不可控。这里统一限制单张大小和同时下载的数量，
/// 按显示尺寸解码，并缓存最近用过的图片，避免每次打开详情页都把原图完整下载一遍。
/// </summary>
internal static class InlineImageLoader
{
    /// <summary>单张图片的下载上限。超过的不加载，只显示提示。</summary>
    internal const long MaxBytes = 8 * 1024 * 1024;

    /// <summary>显示框宽 240，按两倍解码已足够清晰。更宽的原图不整张留在内存里。</summary>
    internal const int DecodeWidth = 480;

    internal const int CacheCapacity = 32;

    /// <summary>
    /// 一张图片从发出请求到读完正文的总时限。HttpClient 自带的超时只管到响应头，
    /// 正文读到一半连接僵死时不会触发；不设总时限的话，这样的请求会一直占着下载名额。
    /// </summary>
    internal static TimeSpan DownloadTimeout { get; set; } = TimeSpan.FromSeconds(30);

    private static readonly HttpClient Http = CreateHttpClient();
    private static readonly SemaphoreSlim Downloads = new(4, 4);
    private static readonly object CacheLock = new();
    private static readonly LinkedList<KeyValuePair<string, Bitmap>> Recent = new();
    private static readonly Dictionary<string, LinkedListNode<KeyValuePair<string, Bitmap>>> Cache = new(StringComparer.Ordinal);
    // 同一张图同时出现多次（或页面被重复渲染）时只下载一次。
    private static readonly ConcurrentDictionary<string, Task<InlineImage>> InFlight = new(StringComparer.Ordinal);

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.All,
            // 跟随 redirects（部分 CDN 会 302）
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
        };
        // 15s 内要拿到响应头（DLsite 图片 CDN 通常 1-2s 出来；放宽到 15s 兼容慢网络）。整张图的时限见 DownloadTimeout。
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        // 默认 UA：DLsite 等部分 CDN 对没 UA 的请求返回 403
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 NineKgTools/1.0");
        return client;
    }

    public static Task<InlineImage> LoadAsync(string url)
    {
        if (TryGetCached(url) is { } cached) return Task.FromResult(new InlineImage(cached, null));
        return InFlight.GetOrAdd(url, static key => DownloadAndForgetAsync(key));
    }

    internal static void ClearCache()
    {
        lock (CacheLock)
        {
            Cache.Clear();
            Recent.Clear();
        }
    }

    private static async Task<InlineImage> DownloadAndForgetAsync(string url)
    {
        // 让出当前调用，保证 GetOrAdd 先把任务登记上，再在完成时移除。
        await Task.Yield();
        try
        {
            var result = await DownloadAsync(url);
            if (result.Bitmap != null) Remember(url, result.Bitmap);
            return result;
        }
        finally
        {
            InFlight.TryRemove(url, out _);
        }
    }

    private static Bitmap? TryGetCached(string url)
    {
        lock (CacheLock)
        {
            if (!Cache.TryGetValue(url, out var node)) return null;
            Recent.Remove(node);
            Recent.AddFirst(node);
            return node.Value.Value;
        }
    }

    private static void Remember(string url, Bitmap bitmap)
    {
        lock (CacheLock)
        {
            if (Cache.Remove(url, out var existing)) Recent.Remove(existing);
            Cache[url] = Recent.AddFirst(new KeyValuePair<string, Bitmap>(url, bitmap));
            while (Cache.Count > CacheCapacity)
            {
                // 被淘汰的图片可能还显示在界面上，只移出缓存，不主动释放。
                var oldest = Recent.Last!;
                Recent.RemoveLast();
                Cache.Remove(oldest.Value.Key);
            }
        }
    }

    private static async Task<InlineImage> DownloadAsync(string url)
    {
        await Downloads.WaitAsync();
        using var deadline = new CancellationTokenSource(DownloadTimeout);
        try
        {
            // 部分 CDN（含 DLsite img.dlsite.jp）对无 Referer 的请求返回 403。
            // 用 image URL 自身的 origin 作 Referer 通常能通过 hotlink 检查。
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
                request.Headers.Referrer = new Uri($"{uri.Scheme}://{uri.Authority}/");

            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (!response.IsSuccessStatusCode)
            {
                Log.Information("HTML inline 图片 HTTP {Status}：{Url}", (int)response.StatusCode, url);
                return new InlineImage(null, $"🖼 图片加载失败 (HTTP {(int)response.StatusCode})");
            }

            if (response.Content.Headers.ContentLength > MaxBytes) return TooLarge(url);

            // 没有声明长度、或声明不实的响应，在读取过程中同样按上限截断。
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk, deadline.Token)) > 0)
            {
                if (buffer.Length + read > MaxBytes) return TooLarge(url);
                buffer.Write(chunk, 0, read);
            }

            try
            {
                var bitmap = Decode(buffer.ToArray());
                Log.Debug("HTML inline 图片加载成功：{Url} ({W}x{H})", url, bitmap.PixelSize.Width, bitmap.PixelSize.Height);
                return new InlineImage(bitmap, null);
            }
            catch (Exception ex)
            {
                Log.Information(ex, "HTML inline 图片解码失败：{Url}", url);
                return new InlineImage(null, "🖼 图片解码失败");
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            Log.Information("HTML inline 图片在 {Seconds} 秒内没有下载完，已放弃：{Url}", DownloadTimeout.TotalSeconds, url);
            return new InlineImage(null, "🖼 图片加载超时");
        }
        catch (Exception ex)
        {
            Log.Information(ex, "HTML inline 图片加载异常：{Url}", url);
            return new InlineImage(null, "🖼 图片加载失败");
        }
        finally
        {
            Downloads.Release();
        }
    }

    private static InlineImage TooLarge(string url)
    {
        Log.Information("HTML inline 图片超过 {Limit} MB，未加载：{Url}", MaxBytes / 1024 / 1024, url);
        return new InlineImage(null, $"🖼 图片超过 {MaxBytes / 1024 / 1024} MB，未加载");
    }

    private static Bitmap Decode(byte[] data)
    {
        // 先只读图像头拿到宽度。读头和解码各用一个流：解码器释放时会连带关闭传给它的流。
        int width;
        using (var header = new MemoryStream(data, writable: false))
        using (var codec = SKCodec.Create(header))
            width = codec?.Info.Width ?? 0;

        using var content = new MemoryStream(data, writable: false);
        // 只缩不放：小图按原样解码。
        return width > DecodeWidth ? Bitmap.DecodeToWidth(content, DecodeWidth) : new Bitmap(content);
    }
}
