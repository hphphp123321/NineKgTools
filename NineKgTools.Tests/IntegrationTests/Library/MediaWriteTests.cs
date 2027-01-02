using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Favorites;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Game;
using NineKgTools.Core.Models.Media.Picture;
using NineKgTools.Core.Models.Media.Text;
using NineKgTools.Core.Models.Media.Video;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Favorites;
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

    [Fact]
    public async Task SummaryOnlyEdit_KeepsDecimalRating()
    {
        var original = Draft("A", TopCategory.Audio);
        original.Rating = 3.7f;
        await SaveAsync(original);
        var service = Root.GetRequiredService<ScopedOperation<MediaService>>();
        var edit = (await service.LoadEditAsync(original.Id))!;
        edit.Draft.Summary = "只改了简介";
        await service.SaveEditAsync(edit);
        var reloaded = (await service.LoadEditAsync(original.Id))!.Draft;
        Assert.Equal("只改了简介", reloaded.Summary);
        Assert.Equal(3.7f, reloaded.Rating);
    }

    [Fact]
    public async Task Remove_TakesTheSavedRecordEvenIfTheDraftIsNamedLikeAnother()
    {
        var mine = Audio("A", "要移除的");
        var other = Audio("B", "另一部");
        await SaveAsync(mine);
        await SaveAsync(other);
        var service = Root.GetRequiredService<ScopedOperation<MediaService>>();
        var edit = (await service.LoadEditAsync(mine.Id))!;
        edit.Draft.Title = "另一部";
        await Assert.ThrowsAsync<MediaConflictException>(() => service.SaveEditAsync(edit));

        var removal = await service.BeginRemovalAsync(edit);
        Assert.Equal((mine.Id, "要移除的"), (removal.MediaId, removal.Title));
        await using (var db = await ContextAsync()) // 另一个窗口只是打开看看，不影响移除
            await db.Medias.Where(m => m.Id == mine.Id).ExecuteUpdateAsync(m => m.SetProperty(x => x.LastOpenDate, DateTime.Now));
        await service.ConfirmRemovalAsync(removal);
        Assert.Null(await service.LoadEditAsync(mine.Id));
        Assert.Equal("另一部", (await service.LoadEditAsync(other.Id))!.Draft.Title);
        await Assert.ThrowsAsync<MediaConflictException>(() => service.ConfirmRemovalAsync(removal));
    }

    private Task<MediaDbContext> ContextAsync() =>
        Root.GetRequiredService<IDbContextFactory<MediaDbContext>>().CreateDbContextAsync();

    // 移除会把这些一起删掉，而它们都能在别的窗口单独修改。
    [Theory]
    [InlineData("标题")]
    [InlineData("收藏")]
    [InlineData("关联作品")]
    [InlineData("创作者")]
    [InlineData("入口文件")]
    public async Task Remove_IsRefusedOnceAnythingItWouldDeleteChanged(string change)
    {
        var media = Audio("A", "要移除的");
        var other = Audio("B", "另一部");
        await SaveAsync(media);
        await SaveAsync(other);
        var service = Root.GetRequiredService<ScopedOperation<MediaService>>();
        var edit = (await service.LoadEditAsync(media.Id))!;
        var removal = await service.BeginRemovalAsync(edit);

        await using (var db = await ContextAsync())
        {
            switch (change)
            {
                case "标题":
                    var elsewhere = (await service.LoadEditAsync(media.Id))!;
                    elsewhere.Draft.Title = "别处改过的标题";
                    await service.SaveEditAsync(elsewhere);
                    break;
                case "收藏":
                    await Root.GetRequiredService<ScopedOperation<FavoriteService>>()
                        .RunAsync(s => s.AddMediaToFavoriteAsync(StaticFavorites.DefaultFavorite.Id, media.Id));
                    break;
                case "关联作品":
                    await service.RunAsync(s => s.UpdateRelatedMediasAsync(media.Id, [other.Id], []));
                    break;
                case "创作者":
                    (await db.Medias.Include(m => m.Creators).SingleAsync(m => m.Id == media.Id)).Creators.Add(new Creator { Name = "从创作者页关联的人", Types = [] });
                    await db.SaveChangesAsync();
                    break;
                case "入口文件":
                    await db.MediaSources.Where(m => m.MediaBase!.Id == media.Id)
                        .ExecuteUpdateAsync(m => m.SetProperty(x => x.EntryFilePath, "/手选的入口.mp3"));
                    break;
            }
        }

        async Task<string> StateAsync()
        {
            var one = (await service.LoadEditAsync(media.Id))!.Draft;
            var two = (await service.LoadEditAsync(other.Id))!.Draft;
            return $"{one.Title} 收藏{one.Favorites.Count} 关联{one.RelatedMedias.Count}/{two.RelatedMedias.Count} " +
                   $"创作者{one.Creators.Count} 入口{one.Source!.EntryFilePath}";
        }

        var before = await StateAsync();
        await Assert.ThrowsAsync<MediaConflictException>(() => service.ConfirmRemovalAsync(removal));
        Assert.Equal(before, await StateAsync());

        // 核对最新内容后重新确认，可以正常移除，对方只少了这条关联。
        var latest = (await service.LoadEditAsync(media.Id))!;
        await service.ConfirmRemovalAsync(await service.BeginRemovalAsync(latest));
        Assert.Null(await service.LoadEditAsync(media.Id));
        Assert.Empty((await service.LoadEditAsync(other.Id))!.Draft.RelatedMedias);
    }

    [Fact]
    public async Task Remove_StartsFromWhatThePageShows()
    {
        var media = Audio("A", "页面上的标题");
        await SaveAsync(media);
        var service = Root.GetRequiredService<ScopedOperation<MediaService>>();
        var shown = (await service.LoadEditAsync(media.Id))!;

        // 在这个页面上点收藏会立即写入，之后仍可以直接移除。
        await Root.GetRequiredService<ScopedOperation<FavoriteService>>()
            .RunAsync(s => s.AddMediaToFavoriteAsync(StaticFavorites.DefaultFavorite.Id, media.Id));
        await service.BeginRemovalAsync(shown);

        var elsewhere = (await service.LoadEditAsync(media.Id))!;
        elsewhere.Draft.Title = "别处改过的标题";
        await service.SaveEditAsync(elsewhere);
        await Assert.ThrowsAsync<MediaConflictException>(() => service.BeginRemovalAsync(shown));
    }

    [Fact]
    public async Task SummaryOnlyEdit_KeepsFavoritesAndRelationsAddedElsewhere()
    {
        var media = Audio("A", "正在编辑");
        var other = Audio("B", "另一部");
        await SaveAsync(media);
        await SaveAsync(other);
        var service = Root.GetRequiredService<ScopedOperation<MediaService>>();
        var edit = (await service.LoadEditAsync(media.Id))!;
        await Root.GetRequiredService<ScopedOperation<FavoriteService>>()
            .RunAsync(s => s.AddMediaToFavoriteAsync(StaticFavorites.DefaultFavorite.Id, media.Id));
        await service.RunAsync(s => s.UpdateRelatedMediasAsync(media.Id, [other.Id], []));

        edit.Draft.Summary = "只改了简介";
        await service.SaveEditAsync(edit);
        var saved = (await service.LoadEditAsync(media.Id))!.Draft;
        Assert.Equal("只改了简介", saved.Summary);
        Assert.Equal([StaticFavorites.DefaultFavorite.Id], saved.Favorites.Select(f => f.Id));
        Assert.Equal([other.Id], saved.RelatedMedias.Select(m => m.Id));
        Assert.Equal([media.Id], (await service.LoadEditAsync(other.Id))!.Draft.RelatedMedias.Select(m => m.Id));
    }

    [Theory]
    [InlineData(true, false)] // 另一个窗口加入了收藏
    [InlineData(false, false)] // 另一个窗口取消了收藏
    [InlineData(false, true)] // 在这份草稿里取消了收藏
    public async Task EditContinuedAfterASave_KeepsTheLatestFavorites(bool added, bool here)
    {
        await SaveAsync(Audio("A", "原来的标题", favorite: !added));
        var service = Root.GetRequiredService<ScopedOperation<MediaService>>();
        var favorites = Root.GetRequiredService<ScopedOperation<FavoriteService>>();
        var id = await Root.GetRequiredService<ScopedOperation<MediaDbContext>>().RunAsync(db => db.Medias.Select(m => m.Id).SingleAsync());
        var edit = (await service.LoadEditAsync(id))!;
        edit.Draft.Title = "第一次";
        if (here) edit.Draft.Favorites = [];
        else if (added) await favorites.RunAsync(s => s.AddMediaToFavoriteAsync(StaticFavorites.DefaultFavorite.Id, id));
        else await favorites.RunAsync(s => s.RemoveMediaFromFavoriteAsync(StaticFavorites.DefaultFavorite.Id, id));

        var saved = await service.SaveEditAsync(edit);
        edit.Draft.Title = "第二次"; // 保存期间又改了
        var next = edit.ContinueFrom(saved);
        Assert.Equal((true, false), (next.HasChanges, next.FavoritesChanged));
        await service.SaveEditAsync(next);
        var stored = (await service.LoadEditAsync(id))!.Draft;
        Assert.Equal(("第二次", added ? 1 : 0), (stored.Title, stored.Favorites.Count));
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

        await Assert.ThrowsAsync<MediaConflictException>(() => SaveAsync(Audio("A.mp3", "New")));
        var files = Root.GetRequiredService<ScopedOperation<FilesService>>();
        var preview = await files.RunAsync(s => s.IdentifyForPreviewAsync(original.Source.FullPath,
            new IdentificationOptions { Strategy = IdentificationStrategy.ForceRefresh }));
        var draft = Assert.IsType<MediaDraft>(preview.Draft);
        Assert.Equal("Original", draft.Preview.Title);
        draft.Preview.Title = "New";
        Assert.Equal(original.Id, await files.RunAsync(s => s.CommitAsync(draft)));
        using var verify = Root.CreateScope();
        var read = verify.ServiceProvider.GetRequiredService<MediaDbContext>();
        var media = await read.Medias.Include(x => x.Source).SingleAsync();
        Assert.Equal("New", media.Title);
        Assert.Equal("Local edit", media.Summary);
        Assert.Equal(original.Source.Id, media.Source!.Id);
        Assert.Equal("custom", media.Source.EntryFilePath);
        Assert.Equal(time, (await read.MediaFavorites.SingleAsync()).CreatedTime);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportOrRefresh_SameImageContentCannotMoveAnExistingGalleryPicture(bool refresh)
    {
        var original = Audio("first.mp3", "First");
        original.Pictures.Add(new Image([1, 2, 3], "same.jpg") { Width = 1, Height = 1 });
        await SaveAsync(original);
        var second = Audio("second.mp3", "Second");
        if (refresh) await SaveAsync(second);
        var files = Root.GetRequiredService<ScopedOperation<FilesService>>();
        var preview = await files.RunAsync(s => s.IdentifyForPreviewAsync(second.Source!.FullPath,
            new IdentificationOptions { Strategy = IdentificationStrategy.ForceRefresh }));
        var draft = Assert.IsType<MediaDraft>(preview.Draft);
        draft.Preview.Pictures.Add(new Image([1, 2, 3], "same.jpg") { Width = 1, Height = 1 });
        var secondId = await files.RunAsync(s => s.CommitAsync(draft));
        using var verify = Root.CreateScope();
        var db = verify.ServiceProvider.GetRequiredService<MediaDbContext>();
        var records = await db.Medias.Include(m => m.Pictures).ToDictionaryAsync(m => m.Id);
        var firstPicture = Assert.Single(records[original.Id].Pictures);
        var secondPicture = Assert.Single(records[secondId].Pictures);
        Assert.NotEqual(firstPicture.Id, secondPicture.Id);
        Assert.NotEqual(firstPicture.Name, secondPicture.Name);
        Assert.NotNull(firstPicture.Hash);
        Assert.Equal(firstPicture.Hash, secondPicture.Hash);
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
