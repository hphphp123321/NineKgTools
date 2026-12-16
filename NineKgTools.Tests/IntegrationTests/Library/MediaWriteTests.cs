using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Favorites;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Game;
using NineKgTools.Core.Models.Media.Picture;
using NineKgTools.Core.Models.Media.Text;
using NineKgTools.Core.Models.Media.Video;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;

namespace NineKgTools.Tests.IntegrationTests.Library;

public class MediaWriteTests : LibraryFixture
{
    private MediaBase Draft(string name, TopCategory type)
    {
        MediaBase media = type switch
        {
            TopCategory.Game => new GameMedia { Category = StaticCategories.OtherGame },
            TopCategory.Video => new VideoMedia { Category = StaticCategories.OtherVideo },
            TopCategory.Picture => new PictureMedia { Category = StaticCategories.OtherPicture },
            TopCategory.Text => new TextMedia { Category = StaticCategories.OtherText },
            _ => Audio(name, "Same")
        };
        media.Title = "Same";
        media.Source = Source(name);
        return media;
    }

    [Theory]
    [InlineData(TopCategory.Audio)]
    [InlineData(TopCategory.Game)]
    [InlineData(TopCategory.Video)]
    [InlineData(TopCategory.Picture)]
    [InlineData(TopCategory.Text)]
    public async Task DetachedEdit_CanSaveAgainWithoutReloading(TopCategory type)
    {
        var original = Draft("A", type);
        await SaveAsync(original);
        var service = Root.GetRequiredService<ScopedOperation<MediaService>>();
        var edit = (await service.LoadEditAsync(original.Id))!;
        edit.Draft.Title = "First";
        edit.Draft.ReleaseDate = DateTime.Today;
        var saved = await service.SaveEditAsync(edit);
        saved.Draft.Title = "Second";
        await service.SaveEditAsync(saved);
        var reloaded = (await service.LoadEditAsync(original.Id))!.Draft;
        Assert.Equal("Second", reloaded.Title);
        Assert.Equal(type, reloaded.Category.TopCategory);
        Assert.Equal(original.Source!.FullPath, reloaded.Source!.FullPath);
        Assert.Equal(edit.Draft.ReleaseDate, reloaded.ReleaseDate);
    }

    [Theory]
    [InlineData(TopCategory.Audio, TopCategory.Audio)]
    [InlineData(TopCategory.Game, TopCategory.Game)]
    [InlineData(TopCategory.Video, TopCategory.Video)]
    [InlineData(TopCategory.Picture, TopCategory.Picture)]
    [InlineData(TopCategory.Text, TopCategory.Text)]
    [InlineData(TopCategory.Audio, TopCategory.Text)]
    public async Task TitleCollision_PreservesOriginalMediaAndFavorite(TopCategory first, TopCategory second)
    {
        var original = Draft("A", first);
        original.Favorites = [StaticFavorites.DefaultFavorite];
        await SaveAsync(original);
        var conflict = Draft("B", second);
        var error = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => SaveAsync(conflict));
        Assert.Contains("标题", error.Message);
        Assert.False(conflict.Source!.InDatabase);

        using var scope = Root.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDbContext>();
        Assert.Equal(original.Id, (await db.Medias.SingleAsync()).Id);
        Assert.Equal(original.Source!.FullPath, (await db.MediaSources.SingleAsync()).FullPath);
        Assert.Equal(original.Id, (await db.MediaFavorites.SingleAsync()).MediaBaseId);
    }

    [Fact]
    public async Task SameSource_RefreshPreservesIdentityAndLocalChanges()
    {
        var original = Audio("A.mp3", "Original", favorite: true);
        original.Summary = "Local edit";
        original.Source!.EntryFilePath = "custom";
        await SaveAsync(original);
        DateTime time;
        using (var scope = Root.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MediaDbContext>();
            time = (await db.MediaFavorites.SingleAsync()).CreatedTime;
        }

        var draft = Audio("A.mp3", "New");
        await SaveAsync(draft);
        Assert.Equal(original.Id, draft.Id);
        using var verify = Root.CreateScope();
        var read = verify.ServiceProvider.GetRequiredService<MediaDbContext>();
        var media = await read.Medias.Include(x => x.Source).SingleAsync();
        Assert.Equal("New", media.Title);
        Assert.Equal("Local edit", media.Summary);
        Assert.Equal(original.Source.Id, media.Source!.Id);
        Assert.Equal("custom", media.Source.EntryFilePath);
        Assert.Equal(time, (await read.MediaFavorites.SingleAsync()).CreatedTime);
    }

    [Fact]
    public async Task ChangingTopCategory_DoesNotDeleteMedia()
    {
        var original = Audio("A.mp3", "Song", favorite: true);
        await SaveAsync(original);
        var service = Root.GetRequiredService<ScopedOperation<MediaService>>();
        var edit = (await service.LoadEditAsync(original.Id))!;
        edit.Draft.Category = StaticCategories.OtherGame;
        await Assert.ThrowsAsync<MediaConflictException>(() => service.SaveEditAsync(edit));
        using var verify = Root.CreateScope();
        var db = verify.ServiceProvider.GetRequiredService<MediaDbContext>();
        Assert.Equal(original.Id, (await db.Audios.SingleAsync()).Id);
        Assert.Equal(original.Id, (await db.MediaFavorites.SingleAsync()).MediaBaseId);
    }
}
