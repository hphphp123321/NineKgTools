using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Http;
using NineKgTools.Core.Services.Media;
using Microsoft.EntityFrameworkCore;
using Serilog;
using ImageSharpImage = SixLabors.ImageSharp.Image;

namespace NineKgTools.Core.Services.Images;

public sealed partial class ImageService(MediaDbContext dbContext, Config config, HttpService http)
{
    private readonly HashSet<Image> _deferredImages = [];

    internal void DiscardDeferredImages() => _deferredImages.Clear();

    internal async Task StoreDeferredImagesAsync(bool allowNetwork)
    {
        try
        {
            foreach (var image in _deferredImages)
                await EnsureCachedAsync(image, allowNetwork, CancellationToken.None);
        }
        finally { _deferredImages.Clear(); }
    }

    public async Task<Stream?> GetImageByNameAsync(string imageName, CancellationToken ct = default)
    {
        var image = await dbContext.Images.AsNoTracking().FirstOrDefaultAsync(i => i.Name == imageName, ct);
        return image == null ? null : await OpenOrRebuildAsync(image, true, ct);
    }

    /// <summary>
    /// 取图片的"重模糊 + 降采样"版本——供桌面端 MediaDetailContent "封面玻璃背景"使用。
    /// 一次性算 + 缓存（由调用方 LRU），避免实时 BlurEffect 每帧 GPU 重算。
    /// 实际处理委托给 <see cref="ImageBlurHelper"/>——本文件已 alias 化 ImageSharp.Image
    /// 避免与 Models.Media.Image 冲突，引入完整 SixLabors namespace 会破坏 alias 隔离。
    /// </summary>
    public async Task<byte[]?> GetBlurredImageBytesAsync(
        string imageName,
        float blurRadius = 24f,
        int maxWidth = 900,
        int maxHeight = 1350)
    {
        await using var stream = await GetImageByNameAsync(imageName);
        if (stream is null) return null;
        return await ImageBlurHelper.BlurAndDownscaleAsync(stream, blurRadius, maxWidth, maxHeight);
    }

    // 海报与头像可共享一条记录。附图有 MediaId，不能用它承载其他对象的引用。
    internal async Task<Image?> ResolveSharedAsync(Image? input, CancellationToken ct = default)
    {
        if (input == null) return null;
        var image = await ResolveInputAsync(input, ct);
        if (image.Id == 0 || Owner(image) != null)
        {
            var shared = dbContext.Images.Where(i => EF.Property<int?>(i, "MediaId") == null);
            Image? match = null;
            if (image.Hash != null || image.Url != null)
            {
                match = dbContext.Images.Local.FirstOrDefault(i => Owner(i) == null &&
                    (image.Hash != null ? i.Hash == image.Hash : i.Url == image.Url));
                match ??= image.Hash != null
                    ? await shared.FirstOrDefaultAsync(i => i.Hash == image.Hash, ct)
                    : await shared.FirstOrDefaultAsync(i => i.Url == image.Url, ct);
            }

            if (match == null)
            {
                match = NewRecord(image);
                dbContext.Images.Add(match);
            }
            else if (image.Content is { Length: > 0 } bytes && image.Hash == match.Hash
                     && (match.Content is not { Length: > 0 } || Image.CalculateHash(match.Content) != image.Hash))
            {
                // 旧记录可能只剩摘要或失效的文件引用。保留这次已验证的同一份原图。
                match.Content = bytes;
            }
            image = match;
        }
        _deferredImages.Add(image);
        return image;
    }

    internal async Task<List<Image>> ResolveGalleryAsync(IEnumerable<Image> inputs, int? ownerId = null)
    {
        var pictures = new List<Image>();
        var retained = new HashSet<int>();
        var hashes = new HashSet<string>();
        var urls = new HashSet<Uri>();
        foreach (var input in inputs)
        {
            var image = await ResolveInputAsync(input, CancellationToken.None);
            var owner = image.Id == 0 ? null : Owner(image);
            if (owner != null && owner != ownerId)
                throw new MediaConflictException("图片已属于其他媒体，请移除该图片后重试。");

            // 已入库的两张附图即使后来下载为同一份内容，编辑其他字段时也不能丢掉其中一条。
            if (owner != null && !retained.Add(image.Id)) continue;
            if (!string.IsNullOrEmpty(image.Hash))
            {
                if (!hashes.Add(image.Hash) && owner == null) continue;
            }
            else if (image.Url != null && !urls.Add(image.Url) && owner == null) continue;

            // 只保留这部作品已有的附图。新附图随作品一起保存，绝不接管共享记录。
            var picture = owner != null ? image : NewRecord(image);
            _deferredImages.Add(picture);
            pictures.Add(picture);
        }
        return pictures;
    }

    private int? Owner(Image image) => dbContext.Entry(image).Property<int?>("MediaId").CurrentValue;

    private async Task<Image> ResolveInputAsync(Image input, CancellationToken ct)
    {
        var hash = input.Content is { Length: > 0 } bytes ? Image.CalculateHash(bytes) : null;
        if (input.Id != 0)
        {
            var saved = await dbContext.Images.FindAsync([input.Id], ct)
                ?? throw new MediaConflictException("图片已被删除，请刷新后重新编辑。");
            if (hash == null || hash == saved.Hash || saved.Content?.AsSpan().SequenceEqual(input.Content) == true)
                return saved;
        }

        var image = input.Copy();
        if (input.Id != 0)
        {
            // 在原草稿上替换内容时，旧文件、地址和尺寸都属于上一个版本。
            image.Url = null;
            image.File = null;
            image.Width = image.Height = 0;
        }
        if (hash == null && image.File is { Exists: true, Length: > 0 } file)
        {
            image.Content = await File.ReadAllBytesAsync(file.FullName, ct);
            hash = Image.CalculateHash(image.Content);
        }
        image.Hash = hash;
        return image;
    }

    private static Image NewRecord(Image source)
    {
        var image = source.Id == 0 ? source : source.Copy();
        var extension = Path.GetExtension(image.Name);
        if (extension.Length == 0) extension = Path.GetExtension(image.Url?.LocalPath ?? image.File?.Name ?? "");
        if (extension.Length > 10 || extension.Skip(1).Any(c => !char.IsAsciiLetterOrDigit(c)))
            extension = "";
        image.Name = $"{Guid.NewGuid():N}{extension}";
        return image;
    }

    internal async Task<Image> SaveUploadAsync(Image input, CancellationToken ct)
    {
        var image = (await ResolveSharedAsync(input, ct))!;
        await dbContext.SaveChangesAsync(ct);
        await StoreDeferredImagesAsync(allowNetwork: false);
        return image;
    }

    private static void FillDimensions(Image image, byte[] content)
    {
        if (image.Width <= 0 || image.Height <= 0)
        {
            try
            {
                var info = ImageSharpImage.Identify(content);
                image.Width = info.Width;
                image.Height = info.Height;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "无法获取图片尺寸，使用默认值");
                image.Width = image.Height = 0;
            }
        }
    }
}
