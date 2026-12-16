using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Media.Text;
using NineKgTools.Core.Services.Configs;

namespace NineKgTools.Core.Services.Media.Text;

public class TextMediaService(Config config, MediaDbContext dbContext, CreatorService creatorService)
{
    public async Task<TextMedia> AddOrUpdateTextAsync(TextMedia textMedia)
    {
        textMedia.Illustrators = textMedia.Illustrators == null
            ? null
            : await creatorService.AddOrUpdateCreators(textMedia.Illustrators);
        textMedia.Author = textMedia.Author == null
            ? null
            : await creatorService.AddOrUpdateCreator(textMedia.Author);

        await dbContext.AddAsync(textMedia);
        await dbContext.SaveChangesAsync();

        return textMedia;
    }
}