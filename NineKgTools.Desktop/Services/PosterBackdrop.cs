using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;

namespace NineKgTools.Desktop.Services;

/// <summary>把海报首帧缩到背景尺寸，增强饱和度后模糊。返回独立的 Avalonia 位图。</summary>
internal static class PosterBackdrop
{
    private const int MaxWidth = 900;
    private const int MaxHeight = 1350;
    private const float Sigma = 24;
    private const float Saturation = 1.6f;

    public static Bitmap? Render(Stream source)
    {
        using var codec = SKCodec.Create(source);
        if (codec is null) return null;

        var info = codec.Info;
        var scale = Math.Min(1d, Math.Min((double)MaxWidth / info.Width, (double)MaxHeight / info.Height));
        var width = Math.Max(1, (int)(info.Width * scale));
        var height = Math.Max(1, (int)(info.Height * scale));

        // JPEG 等格式在解码时就能缩小。无法预缩的超大图片跳过背景，避免单帧分配超过 128 MiB。
        var size = codec.GetScaledDimensions((float)scale);
        if (size.Width <= 0 || size.Height <= 0 || (long)size.Width * size.Height > 32L * 1024 * 1024)
            return null;

        var decodeInfo = new SKImageInfo(size.Width, size.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var decoded = SKBitmap.Decode(codec, decodeInfo);
        if (decoded is null) return null;

        var target = decodeInfo.WithSize(width, height);
        using var scaled = new SKBitmap(target);
        using (var canvas = new SKCanvas(scaled))
        using (var image = SKImage.FromBitmap(decoded))
        using (var color = CreateSaturationFilter())
        using (var paint = new SKPaint { ColorFilter = color })
        {
            canvas.DrawImage(image, SKRect.Create(width, height), new SKSamplingOptions(SKFilterMode.Linear), paint);
        }

        using var blurred = new SKBitmap(target);
        using (var canvas = new SKCanvas(blurred))
        using (var filter = SKImageFilter.CreateBlur(Sigma, Sigma, SKShaderTileMode.Clamp))
        using (var paint = new SKPaint { ImageFilter = filter })
        {
            canvas.DrawBitmap(scaled, 0, 0, paint);
        }

        // Bitmap 构造函数复制像素，无需 JPEG 压缩和二次解码。
        return new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Premul, blurred.GetPixels(),
            new PixelSize(width, height), new Vector(96, 96), blurred.RowBytes);
    }

    private static SKColorFilter CreateSaturationFilter()
    {
        // 以 Rec. 709 的亮度为中心增强 RGB，保留透明度。
        const float r = (1 - Saturation) * 0.2126f;
        const float g = (1 - Saturation) * 0.7152f;
        const float b = (1 - Saturation) * 0.0722f;
        return SKColorFilter.CreateColorMatrix([
            r + Saturation, g, b, 0, 0,
            r, g + Saturation, b, 0, 0,
            r, g, b + Saturation, 0, 0,
            0, 0, 0, 1, 0
        ]);
    }
}
