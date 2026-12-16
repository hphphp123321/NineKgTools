using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Media.Video;
using NineKgTools.Core.Services.Configs;

namespace NineKgTools.Core.Services.Media.Video;

public class VideoMediaService(Config config, MediaDbContext dbContext, CreatorService creatorService)
{
    public async Task<VideoMedia> AddOrUpdateVideoAsync(VideoMedia videoMedia)
    {
        videoMedia.Makers = videoMedia.Makers == null
            ? null
            : await creatorService.AddOrUpdateCircles(videoMedia.Makers);
        videoMedia.Actors = videoMedia.Actors == null
            ? null
            : await creatorService.AddOrUpdateCreators(videoMedia.Actors);
        videoMedia.Illustrators = videoMedia.Illustrators == null
            ? null
            : await creatorService.AddOrUpdateCreators(videoMedia.Illustrators);
        videoMedia.Musicians = videoMedia.Musicians == null
            ? null
            : await creatorService.AddOrUpdateCreators(videoMedia.Musicians);
        videoMedia.ScreenWriters = videoMedia.ScreenWriters == null
            ? null
            : await creatorService.AddOrUpdateCreators(videoMedia.ScreenWriters);
        videoMedia.Directors = videoMedia.Directors == null
            ? null
            : await creatorService.AddOrUpdateCreators(videoMedia.Directors);

        await dbContext.AddAsync(videoMedia);
        await dbContext.SaveChangesAsync();

        return videoMedia;
    }
}