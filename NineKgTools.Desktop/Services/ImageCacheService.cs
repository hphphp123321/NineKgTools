using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.Messaging;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Images;
using NineKgTools.Desktop.Services.Messages;
using Serilog;

namespace NineKgTools.Desktop.Services;

/// <summary>
/// 内存级 LRU 图片缓存。封面图从 ImageService 拉 Stream 后解码成 Avalonia Bitmap，
/// 在容量上限内（200 张，约 50–100MB）保留；超过容量驱逐最久未访问的条目。
/// 媒体编辑后，调用方通过 <see cref="WeakReferenceMessenger"/> 广播
/// <see cref="ImageInvalidatedMessage"/>，本服务订阅后驱逐对应缓存条目。
/// </summary>
public sealed class ImageCacheService : IDisposable
{
    private readonly ScopedOperation<ImageService> _images;
    private readonly int _capacity;
    private readonly object _lock = new();
    private readonly LinkedList<string> _lruOrder = new();
    private readonly Dictionary<string, (LinkedListNode<string> Node, Bitmap Bitmap)> _cache = new();

    public ImageCacheService(ScopedOperation<ImageService> images, int capacity = 200)
    {
        _images = images;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _capacity = capacity;

        // 订阅图片失效广播，编辑保存后自动驱逐
        WeakReferenceMessenger.Default.Register<ImageInvalidatedMessage>(this, (recipient, msg) =>
        {
            ((ImageCacheService)recipient).Invalidate(msg.ImageName);
        });
    }

    public Task<Bitmap?> GetOrLoadAsync(string? imageName) => LoadAsync(imageName, blurred: false);

    public Task<Bitmap?> GetOrLoadBlurredAsync(string? imageName) => LoadAsync(imageName, blurred: true);

    private async Task<Bitmap?> LoadAsync(string? imageName, bool blurred)
    {
        if (string.IsNullOrWhiteSpace(imageName)) return null;
        var key = blurred ? "blur:" + imageName : imageName;
        lock (_lock)
        {
            if (TryGet(key) is { } cached) return cached;
        }

        Bitmap? bitmap;
        try
        {
            bitmap = await _images.RunAsync(async images =>
            {
                if (blurred)
                {
                    var bytes = await images.GetBlurredImageBytesAsync(imageName);
                    if (bytes is null) return null;
                    using var buffer = new MemoryStream(bytes);
                    return new Bitmap(buffer);
                }
                await using var stream = await images.GetImageByNameAsync(imageName);
                return stream is null ? null : new Bitmap(stream);
            });
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "ImageCacheService 加载图片失败：{Name}", imageName);
            return null;
        }
        if (bitmap is null) return null;

        lock (_lock)
        {
            if (TryGet(key) is { } existing)
            {
                bitmap.Dispose();
                return existing;
            }

            _cache[key] = (_lruOrder.AddFirst(key), bitmap);
            if (_cache.Count > _capacity && _lruOrder.Last is { } oldest)
            {
                _lruOrder.RemoveLast();
                if (_cache.Remove(oldest.Value, out var stale)) stale.Bitmap.Dispose();
            }
            return bitmap;
        }
    }

    // 调用方持有 _lock。
    private Bitmap? TryGet(string key)
    {
        if (!_cache.TryGetValue(key, out var entry)) return null;
        _lruOrder.Remove(entry.Node);
        _lruOrder.AddFirst(entry.Node);
        return entry.Bitmap;
    }

    public void Invalidate(string imageName)
    {
        lock (_lock)
        {
            if (_cache.Remove(imageName, out var entry))
            {
                _lruOrder.Remove(entry.Node);
                entry.Bitmap.Dispose();
            }
            var blurKey = "blur:" + imageName;
            if (_cache.Remove(blurKey, out var blurEntry))
            {
                _lruOrder.Remove(blurEntry.Node);
                blurEntry.Bitmap.Dispose();
            }
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            foreach (var (_, entry) in _cache)
            {
                entry.Bitmap.Dispose();
            }
            _cache.Clear();
            _lruOrder.Clear();
        }
    }

    public int Count
    {
        get { lock (_lock) return _cache.Count; }
    }

    public void Dispose()
    {
        WeakReferenceMessenger.Default.UnregisterAll(this);
        Clear();
    }
}
