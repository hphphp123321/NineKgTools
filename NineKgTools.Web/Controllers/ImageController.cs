using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Services.Images;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace NineKgTools.Controllers;

[Route("api/[controller]")]
[Authorize]
[ApiController]
public sealed class ImageController(ImageService images) : ControllerBase
{
    private static string GetContentType(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".png" => "image/png",
        ".gif" => "image/gif",
        ".bmp" => "image/bmp",
        ".webp" => "image/webp",
        _ => "application/octet-stream"
    };

    [HttpGet("{imageName}")]
    public async Task<IActionResult> GetImage(string imageName, CancellationToken ct)
    {
        var stream = await images.GetImageByNameAsync(imageName, ct);
        return stream == null ? NotFound() : File(stream, GetContentType(imageName));
    }

    [HttpPost]
    public async Task<IActionResult> UploadImage([FromForm] IFormFile file, CancellationToken ct)
    {
        if (file.Length == 0) return BadRequest("上传文件为空");
        using var buffer = new MemoryStream();
        await file.CopyToAsync(buffer, ct);
        var image = await images.SaveUploadAsync(new Image(buffer.ToArray(), file.FileName), ct);
        return Ok(new { ImageUrl = image.GetImageUrl() });
    }
}
