using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Media.Game;
using NineKgTools.Core.Services.Configs;

namespace NineKgTools.Core.Services.Media.Game;

public class GameMediaService(
    Config config,
    MediaDbContext dbContext,
    CreatorService creatorService)
{
    public async Task<GameMedia> AddOrUpdateGameAsync(GameMedia gameMedia)
    {
        gameMedia.Authors = gameMedia.Authors == null
            ? null
            : await creatorService.AddOrUpdateCreators(gameMedia.Authors);
        gameMedia.Illustrators = gameMedia.Illustrators == null
            ? null
            : await creatorService.AddOrUpdateCreators(gameMedia.Illustrators);
        gameMedia.Musicians = gameMedia.Musicians == null
            ? null
            : await creatorService.AddOrUpdateCreators(gameMedia.Musicians);
        gameMedia.ScreenWriters = gameMedia.ScreenWriters == null
            ? null
            : await creatorService.AddOrUpdateCreators(gameMedia.ScreenWriters);
        gameMedia.VoiceActors = gameMedia.VoiceActors == null
            ? null
            : await creatorService.AddOrUpdateCreators(gameMedia.VoiceActors);

        await dbContext.AddAsync(gameMedia);
        await dbContext.SaveChangesAsync();

        return gameMedia;
    }
}