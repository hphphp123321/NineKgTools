using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.Messaging;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Images;
using NineKgTools.Desktop.Services.Messages;
using Serilog;

namespace NineKgTools.Desktop.Services;

/// <summary>原图和背景按各自的键缓存，并发请求共用一次加载。仅解码完成的位图参与 LRU。</summary>
public sealed class ImageCacheService : IDisposable, IAsyncDisposable
{
    private readonly record struct Key(string Name, bool Backdrop);

    private sealed class Entry
    {
        public Task<Bitmap?> Load { get; set; } = null!;
        public LinkedListNode<Key>? Node { get; set; }
        public long PixelBytes { get; set; }
    }

    private readonly ScopedOperation<ImageService> _images;
    private readonly int _capacity;
    private readonly long _byteLimit;
    private long _pixelBytes;
    private readonly SemaphoreSlim _decodeSlots = new(2, 2);
    private readonly object _lock = new();
    private readonly LinkedList<Key> _lru = new();
    private readonly Dictionary<Key, Entry> _entries = new();
    // 失效项已不在 _entries 中，但它的后台任务可能还持有数据库作用域。
    private readonly HashSet<Entry> _loading = [];
    private readonly CancellationTokenSource _shutdown = new();
    private bool _disposed;

    public ImageCacheService(ScopedOperation<ImageService> images, int capacity = 200,
        long byteLimit = 128L * 1024 * 1024)
    {
        _images = images;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(byteLimit);
        _capacity = capacity;
        _byteLimit = byteLimit;
        WeakReferenceMessenger.Default.Register<ImageInvalidatedMessage>(this, static (recipient, msg) =>
            ((ImageCacheService)recipient).Invalidate(msg.ImageName));
    }

    public Task<Bitmap?> GetOrLoadAsync(string? imageName) => GetAsync(imageName, backdrop: false);

    public Task<Bitmap?> GetBackdropAsync(string? imageName) => GetAsync(imageName, backdrop: true);

    private Task<Bitmap?> GetAsync(string? imageName, bool backdrop)
    {
        if (string.IsNullOrWhiteSpace(imageName)) return Task.FromResult<Bitmap?>(null);
        var key = new Key(imageName, backdrop);
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_entries.TryGetValue(key, out var cached))
            {
                if (cached.Node is { } node)
                {
                    _lru.Remove(node);
                    _lru.AddFirst(node);
                }
                return cached.Load;
            }

            // 后台线程独立解析作用域，避免在 UI 线程解码。锁内只登记任务。
            var entry = new Entry();
            _entries.Add(key, entry);
            _loading.Add(entry);
            var token = _shutdown.Token;
            entry.Load = Task.Run(async () =>
            {
                try { return await LoadAsync(key, entry, token); }
                finally { lock (_lock) _loading.Remove(entry); }
            });
            return entry.Load;
        }
    }

    private async Task<Bitmap?> LoadAsync(Key key, Entry entry, CancellationToken token)
    {
        Bitmap? bitmap = null;
        try
        {
            bitmap = await _images.RunAsync(async images =>
            {
                await using var stream = await images.GetImageByNameAsync(key.Name, token);
                if (stream is null) return null;
                await _decodeSlots.WaitAsync(token);
                try
                {
                    lock (_lock)
                    {
                        if (_entries.GetValueOrDefault(key) != entry) return null;
                    }
                    return key.Backdrop ? PosterBackdrop.Render(stream) : new Bitmap(stream);
                }
                finally { _decodeSlots.Release(); }
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return null; }
        catch (Exception ex)
        {
            Log.Warning(ex, "加载图片失败：{Name}", key.Name);
        }

        lock (_lock)
        {
            // 等待期间可能已清空、失效或为同一键启动了新请求。
            if (_entries.GetValueOrDefault(key) != entry)
            {
                bitmap?.Dispose();
                return null;
            }
            if (bitmap is null)
            {
                _entries.Remove(key);
                return null;
            }

            // 以解码后的 32 位像素估算内存。单张超限时直接返回，保留原有热点图片。
            var bytes = (long)bitmap.PixelSize.Width * bitmap.PixelSize.Height * 4;
            if (bytes > _byteLimit)
            {
                _entries.Remove(key);
                return bitmap;
            }
            entry.PixelBytes = bytes;
            _pixelBytes += bytes;
            entry.Node = _lru.AddFirst(key);
            while (_lru.Count > _capacity || _pixelBytes > _byteLimit) Remove(_lru.Last!.Value);
            return bitmap;
        }
    }

    private void Remove(Key key)
    {
        if (!_entries.Remove(key, out var entry)) return;
        if (entry.Node != null) _lru.Remove(entry.Node);
        // 已发布的位图可能仍绑定在其他窗口中，驱逐时只释放缓存持有的引用。
        _pixelBytes -= entry.PixelBytes;
    }

    public void Invalidate(string imageName)
    {
        lock (_lock)
        {
            Remove(new Key(imageName, false));
            Remove(new Key(imageName, true));
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _pixelBytes = 0;
            _entries.Clear();
            _lru.Clear();
        }
    }

    public int Count
    {
        get { lock (_lock) return _lru.Count; }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            Clear();
        }
        WeakReferenceMessenger.Default.UnregisterAll(this);
        _shutdown.Cancel();
        _shutdown.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        Task[] pending;
        lock (_lock) pending = _loading.Select(entry => entry.Load).ToArray();
        await Task.WhenAll(pending).ConfigureAwait(false);
    }
}
