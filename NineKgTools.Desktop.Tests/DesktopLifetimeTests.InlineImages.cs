using System.Net;
using NineKgTools.Desktop.Converters;
using SkiaSharp;
using Xunit;

namespace NineKgTools.Desktop.Tests;

public partial class DesktopLifetimeTests
{
    // 只在本机回环地址上应答，统计每个地址被请求的次数。
    private sealed class LocalImages : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly Dictionary<string, int> _hits = new();
        public string BaseUrl { get; }
        public Dictionary<string, Func<HttpListenerResponse, Task>> Routes { get; } = new();

        public LocalImages()
        {
            var socket = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            socket.Start();
            var port = ((IPEndPoint)socket.LocalEndpoint).Port;
            socket.Stop();
            BaseUrl = $"http://127.0.0.1:{port}";
            _listener.Prefixes.Add(BaseUrl + "/");
            _listener.Start();
            _ = Task.Run(ServeAsync);
        }

        public int Hits(string path)
        {
            lock (_hits) return _hits.GetValueOrDefault(path);
        }

        private async Task ServeAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                HttpListenerContext context;
                try { context = await _listener.GetContextAsync(); }
                catch { return; }
                _ = Task.Run(async () =>
                {
                    var path = context.Request.Url!.AbsolutePath;
                    lock (_hits) _hits[path] = _hits.GetValueOrDefault(path) + 1;
                    try
                    {
                        if (Routes.TryGetValue(path, out var respond)) await respond(context.Response);
                        else context.Response.StatusCode = 404;
                    }
                    catch { /* 客户端因超出上限提前断开 */ }
                    finally
                    {
                        try { context.Response.Close(); } catch { }
                    }
                });
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Close();
        }
    }

    [Fact]
    public Task InlineImages_AreSizeCappedDownscaledAndFetchedOnce() =>
        RunDesktopAsync(async (_, _, ct) =>
        {
            InlineImageLoader.ClearCache();
            using var server = new LocalImages();
            var wide = SplitPoster(1600, 900, SKEncodedImageFormat.Png);
            var small = SplitPoster(120, 80, SKEncodedImageFormat.Png);
            async Task Send(HttpListenerResponse response, byte[] body)
            {
                response.ContentType = "image/png";
                response.ContentLength64 = body.Length;
                await response.OutputStream.WriteAsync(body, ct);
            }
            server.Routes["/wide.png"] = async response =>
            {
                await Task.Delay(300, ct); // 留出时间让并发的请求撞在一起
                await Send(response, wide);
            };
            server.Routes["/small.png"] = response => Send(response, small);
            // 声明了长度的超大文件：看到响应头就放弃，不读正文。
            var releaseBody = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            server.Routes["/declared.png"] = async response =>
            {
                // Windows HTTP.sys 不会为长度非零且没有任何写入的响应发送有效的头。
                // 先发一个字节，再等客户端仅凭声明长度拒绝，避免用断开的连接模拟大图。
                response.ContentLength64 = InlineImageLoader.MaxBytes + 1;
                await response.OutputStream.WriteAsync(wide.AsMemory(0, 1), ct);
                await response.OutputStream.FlushAsync(ct);
                await releaseBody.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            };
            // 不声明长度的超大文件：读到上限为止。
            server.Routes["/endless.png"] = async response =>
            {
                response.SendChunked = true;
                var block = new byte[256 * 1024];
                for (long sent = 0; sent < InlineImageLoader.MaxBytes * 2; sent += block.Length)
                    await response.OutputStream.WriteAsync(block, ct);
            };
            server.Routes["/broken.png"] = response => Send(response, [1, 2, 3, 4]);

            // 同一张图在一段简介里出现多次，只下载一次，之后再打开详情页走缓存。
            var loads = await Task.WhenAll(Enumerable.Range(0, 5)
                .Select(_ => InlineImageLoader.LoadAsync(server.BaseUrl + "/wide.png")));
            Assert.NotNull(loads[0].Bitmap);
            Assert.All(loads, image => Assert.Same(loads[0].Bitmap, image.Bitmap));
            Assert.Equal(1, server.Hits("/wide.png"));
            var again = await InlineImageLoader.LoadAsync(server.BaseUrl + "/wide.png");
            Assert.Same(loads[0].Bitmap, again.Bitmap);
            Assert.Equal(1, server.Hits("/wide.png"));

            // 大图按显示尺寸解码，小图保持原样。
            Assert.Equal(InlineImageLoader.DecodeWidth, loads[0].Bitmap!.PixelSize.Width);
            Assert.Equal(270, loads[0].Bitmap!.PixelSize.Height);
            var tiny = await InlineImageLoader.LoadAsync(server.BaseUrl + "/small.png");
            Assert.Equal(new Avalonia.PixelSize(120, 80), tiny.Bitmap!.PixelSize);

            try
            {
                foreach (var path in new[] { "/declared.png", "/endless.png" })
                {
                    var rejected = await InlineImageLoader.LoadAsync(server.BaseUrl + path);
                    Assert.Null(rejected.Bitmap);
                    Assert.Contains("未加载", rejected.Error);
                }
            }
            finally { releaseBody.TrySetResult(); }

            // 正文发到一半就僵住的连接：到总时限后放弃并让出下载名额，否则攒够四个，之后所有图片都卡在“加载中”。
            var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            server.Routes["/stalled.png"] = async response =>
            {
                response.ContentType = "image/png";
                response.ContentLength64 = wide.Length;
                await response.OutputStream.WriteAsync(wide.AsMemory(0, 512), ct);
                await response.OutputStream.FlushAsync(ct);
                await stalled.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            };
            var original = InlineImageLoader.DownloadTimeout;
            InlineImageLoader.DownloadTimeout = TimeSpan.FromSeconds(1);
            try
            {
                var hung = await Task.WhenAll(Enumerable.Range(0, 6)
                    .Select(i => InlineImageLoader.LoadAsync(server.BaseUrl + "/stalled.png?" + i)))
                    .WaitAsync(TimeSpan.FromSeconds(20), ct);
                Assert.All(hung, image => Assert.Contains("超时", image.Error));
            }
            finally
            {
                InlineImageLoader.DownloadTimeout = original;
                stalled.TrySetResult();
            }
            // 名额已经让出来，后面的图片照常加载。
            Assert.NotNull((await InlineImageLoader.LoadAsync(server.BaseUrl + "/small.png?after")).Bitmap);

            var broken = await InlineImageLoader.LoadAsync(server.BaseUrl + "/broken.png");
            Assert.Null(broken.Bitmap);
            Assert.Contains("解码失败", broken.Error);
            var missing = await InlineImageLoader.LoadAsync(server.BaseUrl + "/missing.png");
            Assert.Contains("404", missing.Error);
            // 失败的结果不缓存，下次还会再试。
            await InlineImageLoader.LoadAsync(server.BaseUrl + "/missing.png");
            Assert.Equal(2, server.Hits("/missing.png"));
        });
}
