using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Media.Picture;
using NineKgTools.Core.Services.Configs;

namespace NineKgTools.Core.Services.Media.Picture;

public class PictureMediaService(Config config, MediaDbContext dbContext, CreatorService creatorService)
{
    public async Task<PictureMedia> AddOrUpdatePictureAsync(PictureMedia pictureMedia)
    {
        pictureMedia.Actors = pictureMedia.Actors == null
            ? null
            : await creatorService.AddOrUpdateCreators(pictureMedia.Actors);
        pictureMedia.Illustrators = pictureMedia.Illustrators == null
            ? null
            : await creatorService.AddOrUpdateCreators(pictureMedia.Illustrators);
        pictureMedia.Authors = pictureMedia.Authors == null
            ? null
            : await creatorService.AddOrUpdateCreators(pictureMedia.Authors);

        await dbContext.AddAsync(pictureMedia);
        await dbContext.SaveChangesAsync();

        return pictureMedia;
    }
}