using Avalonia;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Images;
using NineKgTools.Desktop.Services;
using NineKgTools.Desktop.Services.Messages;
using SkiaSharp;
using Xunit;

namespace NineKgTools.Desktop.Tests;

public partial class DesktopLifetimeTests
{
    private static byte[] SplitPoster(int width, int height, SKEncodedImageFormat format)
    {
        using var bitmap = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(bitmap))
        using (var paint = new SKPaint { Color = SKColors.Blue })
        {
            canvas.Clear(SKColors.Red);
            canvas.DrawRect(width / 2, 0, width / 2, height, paint);
        }
        using var data = bitmap.Encode(format, 95);
        return data.ToArray();
    }

    [Theory]
    [InlineData(1800, 600, 900, 300, SKEncodedImageFormat.Jpeg)]
    [InlineData(600, 2700, 300, 1350, SKEncodedImageFormat.Png)]
    [InlineData(240, 160, 240, 160, SKEncodedImageFormat.Webp)]
    public Task Backdrop_ClampsSizePreservesEdgesAndBlursTransition(
        int width, int height, int expectedWidth, int expectedHeight, SKEncodedImageFormat format) =>
        RunDesktopAsync(async (root, _, ct) =>
        {
            var bytes = SplitPoster(width, height, format);
            var images = root.GetRequiredService<ScopedOperation<ImageService>>();
            var poster = await images.RunAsync(s => s.SaveUploadAsync(new Image(bytes, "split.jpg"), ct));
            var cache = root.GetRequiredService<ImageCacheService>();
            var requests = Enumerable.Range(0, 6).Select(_ => cache.GetBackdropAsync(poster.Name)).ToArray();
            var backdrops = await Task.WhenAll(requests);
            var backdrop = Assert.IsType<Bitmap>(backdrops[0]);
            Assert.All(backdrops, result => Assert.Same(backdrop, result));
            Assert.Equal(new PixelSize(expectedWidth, expectedHeight), backdrop.PixelSize);
            Assert.Equal(1, cache.Count);

            // 从 Avalonia 的最终位图取样，覆盖临时 Skia 对象已释放后的像素所有权。
            using var pixels = new SKBitmap(expectedWidth, expectedHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
            backdrop.CopyPixels(new PixelRect(backdrop.PixelSize), pixels.GetPixels(), pixels.ByteCount, pixels.RowBytes);
            var middle = pixels.GetPixel(expectedWidth / 2, expectedHeight / 2);
            Assert.InRange(middle.Red, (byte)80, (byte)175);
            Assert.InRange(middle.Blue, (byte)80, (byte)175);
            Assert.True(pixels.GetPixel(0, 0).Red > 225);
            Assert.True(pixels.GetPixel(expectedWidth - 1, 0).Blue > 225);
            Assert.Equal(255, pixels.GetPixel(0, 0).Alpha);

            var original = await cache.GetOrLoadAsync(poster.Name);
            Assert.NotNull(original);
            Assert.Equal(new PixelSize(width, height), original.PixelSize);
            Assert.Equal(2, cache.Count);
            WeakReferenceMessenger.Default.Send(new ImageInvalidatedMessage(poster.Name));
            Assert.Equal(0, cache.Count);
            Assert.NotSame(backdrop, await cache.GetBackdropAsync(poster.Name));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(poster.File!.FullName, ct));
        });

    [Fact]
    public Task Eviction_UsesDecodedBytesAndKeepsDisplayedBitmapAlive() =>
        RunDesktopAsync(async (root, _, ct) =>
        {
            var images = root.GetRequiredService<ScopedOperation<ImageService>>();
            async Task<string> Upload(int width)
            {
                var png = SplitPoster(width, 64, SKEncodedImageFormat.Png);
                var poster = await images.RunAsync(s => s.SaveUploadAsync(new Image(png, "cover.png"), ct));
                return poster.Name;
            }

            var first = await Upload(100);
            var second = await Upload(120);
            var third = await Upload(128);
            var large = await Upload(300);
            using var cache = new ImageCacheService(images, byteLimit: 250 * 64 * 4);
            var firstDisplay = await cache.GetOrLoadAsync(first);
            var secondDisplay = await cache.GetOrLoadAsync(second);
            Assert.NotNull(secondDisplay);
            Assert.Same(firstDisplay, await cache.GetOrLoadAsync(first));
            var thirdDisplay = await cache.GetOrLoadAsync(third);
            Assert.Equal(2, cache.Count);
            Assert.NotNull(await cache.GetOrLoadAsync(large));
            Assert.Same(firstDisplay, await cache.GetOrLoadAsync(first));
            Assert.Same(thirdDisplay, await cache.GetOrLoadAsync(third));
            Assert.NotSame(secondDisplay, await cache.GetOrLoadAsync(second));
            Assert.Equal(new PixelSize(120, 64), secondDisplay.PixelSize);
            cache.Clear();
            Assert.Equal(0, cache.Count);
            Assert.NotNull(firstDisplay);
            Assert.Equal(new PixelSize(100, 64), firstDisplay.PixelSize);
        });

    [Fact]
    public Task InvalidPoster_DoesNotCacheFailedDecode() =>
        RunDesktopAsync(async (root, _, ct) =>
        {
            var images = root.GetRequiredService<ScopedOperation<ImageService>>();
            var invalid = await images.RunAsync(s => s.SaveUploadAsync(new Image([1, 2, 3]), ct));
            var cache = root.GetRequiredService<ImageCacheService>();
            Assert.Null(await cache.GetBackdropAsync(invalid.Name));
            Assert.Null(await cache.GetBackdropAsync("missing"));
            Assert.Equal(0, cache.Count);
        });

    [Fact]
    public async Task Shutdown_WaitsForAnInvalidatedImageScope()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        await RunDesktopAsync(async (root, _, ct) =>
        {
            var cache = root.GetRequiredService<ImageCacheService>();
            var load = cache.GetOrLoadAsync("poster.png");
            Task shutdown;
            try
            {
                await started.Task.WaitAsync(ct);
                cache.Invalidate("poster.png");
                shutdown = cache.DisposeAsync().AsTask();
                Assert.False(shutdown.IsCompleted);
            }
            finally { resume.Set(); }
            await shutdown.WaitAsync(ct);
            Assert.Null(await load);
            Assert.Equal(0, cache.Count);
        }, services => services.AddScoped(sp =>
        {
            var imageService = ActivatorUtilities.CreateInstance<ImageService>(sp);
            started.TrySetResult();
            if (!resume.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
            return imageService;
        }));
    }

    [Fact]
    public async Task InvalidationDuringDecode_RejectsOnlyTheStaleResult()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var loads = 0;
        await RunDesktopAsync(async (root, _, ct) =>
        {
            var cache = root.GetRequiredService<ImageCacheService>();
            var name = await root.GetRequiredService<ScopedOperation<MediaDbContext>>()
                .RunAsync(db => db.Images.OrderBy(i => i.Id).Select(i => i.Name).FirstAsync(ct));
            Task<Bitmap?> stale;
            Task<Bitmap?> replacement;
            try
            {
                stale = cache.GetBackdropAsync(name);
                await started.Task.WaitAsync(ct);
                Assert.Same(stale, cache.GetBackdropAsync(name));
                cache.Invalidate(name);
                replacement = cache.GetBackdropAsync(name);
            }
            finally { resume.Set(); }

            Assert.Null(await stale);
            var current = await replacement;
            Assert.NotNull(current);
            Assert.Same(current, await cache.GetBackdropAsync(name));
            Assert.Equal(2, loads);
            Assert.Equal(1, cache.Count);
        }, services => services.AddScoped(sp =>
        {
            if (Interlocked.Increment(ref loads) == 1)
            {
                started.TrySetResult();
                if (!resume.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
            }
            return ActivatorUtilities.CreateInstance<ImageService>(sp);
        }));
    }
}
