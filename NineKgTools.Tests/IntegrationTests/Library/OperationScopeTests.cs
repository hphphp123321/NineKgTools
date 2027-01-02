using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Favorites;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Audio;
using NineKgTools.Core.Models.Tags;
using NineKgTools.Core.Services.Media.QueryParameters;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Favorites;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Source;
using NineKgTools.Core.Services.Tags;

namespace NineKgTools.Tests.IntegrationTests.Library;

public class OperationScopeTests : LibraryFixture
{
    private ScopedOperation<MediaService> Media => Root.GetRequiredService<ScopedOperation<MediaService>>();
    private ScopedOperation<MediaDbContext> Database => Root.GetRequiredService<ScopedOperation<MediaDbContext>>();

    [Fact]
    public async Task MovingDetachedTag_UsesCurrentParentWithoutReinsertingIt()
    {
        var tags = Root.GetRequiredService<ScopedOperation<TagService>>();
        var first = await tags.RunAsync(s => s.AddTopTagAsync(new TopTag { Name = "First" }));
        var second = await tags.RunAsync(s => s.AddTopTagAsync(new TopTag { Name = "Second" }));
        var tag = await tags.RunAsync(s => s.AddTagAsync(new Tag { Name = "Tag", TopTag = first }));
        await tags.RunAsync(s => s.UpdateTagAsync(new Tag { Name = "Tag", TopTag = second }, tag));
        Assert.Equal(2, await Database.RunAsync(db => db.TopTags.CountAsync()));
        Assert.Equal(second.Id, await Database.RunAsync(db => db.Tags.Select(t => t.TopTag.Id).SingleAsync()));
    }

    [Fact]
    public async Task RelatedSelection_IsBidirectionalAndAtomicAndPreservesTheDraft()
    {
        var a = Audio("a.mp3", "A");
        var b = Audio("b.mp3", "B");
        var c = Audio("c.mp3", "C");
        await SaveAsync(a);
        await SaveAsync(b);
        await SaveAsync(c);
        var edit = (await Media.LoadEditAsync(a.Id))!;
        edit.Draft.Title = "Edited";
        var links = await Media.RunAsync(s => s.UpdateRelatedMediasAsync(a.Id, [b.Id, c.Id], []));
        Assert.Equal(2, links.Count);
        await Assert.ThrowsAsync<MediaConflictException>(() =>
            Media.RunAsync(s => s.UpdateRelatedMediasAsync(a.Id, [int.MaxValue], [b.Id])));
        Assert.Equal(2, (await Media.LoadEditAsync(a.Id))!.Draft.RelatedMedias.Count);
        await Media.RunAsync(s => s.UpdateRelatedMediasAsync(a.Id, [], [b.Id]));
        var saved = await Media.SaveEditAsync(edit);
        Assert.Equal("Edited", saved.Draft.Title);
        Assert.Equal(c.Id, Assert.Single(saved.Draft.RelatedMedias).Id);
        Assert.Empty((await Media.LoadEditAsync(b.Id))!.Draft.RelatedMedias);
        Assert.Equal(a.Id, Assert.Single((await Media.LoadEditAsync(c.Id))!.Draft.RelatedMedias).Id);
    }

    [Fact]
    public async Task DefaultDatabaseOptions_DoNotLogSensitiveValues()
    {
        var factory = Root.GetRequiredService<IDbContextFactory<MediaDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        Assert.False(db.GetService<ILoggingOptions>().IsSensitiveDataLoggingEnabled);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PendingDiscard_RequiresAnUnprocessedResult(bool removeSource)
    {
        var sources = Root.GetRequiredService<ScopedOperation<SourceService>>();
        var pending = Root.GetRequiredService<ScopedOperation<PendingIdentificationService>>();
        var media = Audio("pending.mp3", "Pending");
        await Root.GetRequiredService<ScopedOperation<FilesService>>()
            .RunAsync(s => s.SavePendingAsync(new MediaDraft(media)));
        var source = media.Source!;
        var draft = (await pending.RunAsync(s => s.LoadDraftAsync(source.Id)))!;
        await Assert.ThrowsAsync<MediaConflictException>(() => sources.RunAsync(s => s.RemoveUnidentifiedAsync(source.Id)));
        await pending.RunAsync(s => s.DiscardAsync(draft));
        Assert.Null(await pending.RunAsync(s => s.LoadDraftAsync(source.Id)));
        var remaining = await sources.RunAsync(s => s.GetDetailsAsync(source.Id));
        Assert.False(remaining!.Identified);
        if (removeSource)
        {
            await sources.RunAsync(s => s.RemoveUnidentifiedAsync(source.Id));
            Assert.Null(await sources.RunAsync(s => s.GetDetailsAsync(source.Id)));
        }
        await Assert.ThrowsAsync<MediaConflictException>(() => pending.RunAsync(s => s.DiscardAsync(draft)));
    }

    [Fact]
    public async Task SourceCommands_ProtectImportedRecordsAndCheckOnlyTheEditedField()
    {
        var sources = Root.GetRequiredService<ScopedOperation<SourceService>>();
        var pending = Root.GetRequiredService<ScopedOperation<PendingIdentificationService>>();
        var media = Audio("imported.mp3", "Imported");
        await Root.GetRequiredService<ScopedOperation<FilesService>>()
            .RunAsync(s => s.SavePendingAsync(new MediaDraft(media)));
        var draft = (await pending.RunAsync(s => s.LoadDraftAsync(media.Source!.Id)))!;
        await SaveAsync(media);
        var source = (await sources.RunAsync(s => s.GetDetailsAsync(media.Source!.Id)))!;
        await sources.RunAsync(s => s.SetCategoryAsync(source, TopCategory.Game));
        await sources.RunAsync(s => s.SetEntryFileAsync(source, "new-entry"));
        await Assert.ThrowsAsync<MediaConflictException>(() => sources.RunAsync(s => s.SetCategoryAsync(source, TopCategory.Video)));
        await Assert.ThrowsAsync<MediaConflictException>(() => sources.RunAsync(s => s.SetEntryFileAsync(source, "stale-entry")));
        await Assert.ThrowsAsync<MediaConflictException>(() => sources.RunAsync(s => s.RemoveUnidentifiedAsync(source.Id)));
        await Assert.ThrowsAsync<MediaConflictException>(() => pending.RunAsync(s => s.DiscardAsync(draft)));
        var current = (await sources.RunAsync(s => s.GetDetailsAsync(source.Id)))!;
        Assert.Equal("new-entry", current.EntryFilePath);
        Assert.Equal(TopCategory.Game, current.PossibleTopCategory);
        Assert.Equal(media.Id, current.MediaBase!.Id);
    }

    [Fact]
    public async Task OverlappingOperations_UseDifferentContextsAndReleaseBothOnFailure()
    {
        Assert.Throws<InvalidOperationException>(() => Root.GetRequiredService<MediaDbContext>());
        MediaDbContext? outer = null;
        MediaDbContext? inner = null;
        await Assert.ThrowsAsync<OperationCanceledException>(() => Database.RunAsync(async first =>
        {
            outer = first;
            await Database.RunAsync(async second =>
            {
                inner = second;
                Assert.NotSame(first, second);
                await Task.WhenAll(first.Categories.CountAsync(), second.Categories.CountAsync());
            });
            Assert.Throws<ObjectDisposedException>(() => inner!.ChangeTracker);
            Assert.Empty(first.ChangeTracker.Entries());
            throw new OperationCanceledException();
        }));
        Assert.Throws<ObjectDisposedException>(() => outer!.ChangeTracker);
    }

    [Fact]
    public async Task DisconnectedEdit_PreservesLinksAndRejectsAStaleWindow()
    {
        var audio = Audio("song.mp3", "Original", favorite: true);
        await SaveAsync(audio);
        var time = await Database.RunAsync(db => db.MediaFavorites.Select(f => f.CreatedTime).SingleAsync());
        var first = (await Media.LoadEditAsync(audio.Id))!;
        var other = (await Media.LoadEditAsync(audio.Id))!;
        var draft = Assert.IsType<AudioMedia>(first.Draft);
        var creator = new Creator { Name = "Artist", Types = [] };
        await Database.RunAsync(async db =>
        {
            db.Creators.Add(creator);
            await db.SaveChangesAsync();
        });
        draft.Title = "Edited";
        draft.Category = StaticCategories.Asmr;
        draft.VoiceActors = [creator];
        draft.Authors = [creator];
        draft.AliasTitles.Add("Alias");
        draft.Pictures.Add(new Image([1, 2, 3], "test.jpg") { Width = 1, Height = 1 });
        var saved = await Media.SaveEditAsync(first);
        other.Draft.Title = "Stale";
        await Assert.ThrowsAsync<MediaConflictException>(() => Media.SaveEditAsync(other));

        var current = Assert.IsType<AudioMedia>(await Media.RunAsync(s => s.GetMediaAsync(audio.Id)));
        Assert.Equal("Edited", current.Title);
        Assert.Equal(StaticCategories.Asmr.Id, current.Category.Id);
        Assert.Equal("Alias", Assert.Single(current.AliasTitles));
        Assert.Equal(creator.Id, Assert.Single(current.Authors!).Id);
        Assert.Equal(creator.Id, Assert.Single(current.VoiceActors!).Id);
        Assert.Equal(creator.Id, Assert.Single(current.Creators).Id);
        Assert.True(Assert.Single(current.Pictures).Id > 0);
        Assert.Equal(time, await Database.RunAsync(db => db.MediaFavorites.Select(f => f.CreatedTime).SingleAsync()));

        saved.Draft.Favorites.Clear();
        await Media.SaveEditAsync(saved);
        Assert.False(await Database.RunAsync(db => db.MediaFavorites.AnyAsync()));
    }

    [Fact]
    public async Task DetachedPicture_CannotBeMovedFromAnotherMedia()
    {
        var first = Audio("first.mp3", "First");
        var second = Audio("second.mp3", "Second");
        await SaveAsync(first);
        await SaveAsync(second);
        var edit = (await Media.LoadEditAsync(first.Id))!;
        edit.Draft.Pictures.Add(new Image([1, 2, 3], "attached.jpg") { Width = 1, Height = 1 });
        var saved = await Media.SaveEditAsync(edit);
        var picture = Assert.Single(saved.Draft.Pictures);
        var other = (await Media.LoadEditAsync(second.Id))!;
        other.Draft.Pictures.Add(picture);
        await Assert.ThrowsAsync<MediaConflictException>(() => Media.SaveEditAsync(other));
        Assert.Equal(picture.Id, Assert.Single((await Media.LoadEditAsync(first.Id))!.Draft.Pictures).Id);
        Assert.Empty((await Media.LoadEditAsync(second.Id))!.Draft.Pictures);
    }

    [Fact]
    public async Task InvalidEdit_RollsBackNewImagesAndDoesNotPersistUnrelatedChanges()
    {
        var audio = Audio("conflict.mp3", "Unchanged");
        await SaveAsync(audio);
        var edit = (await Media.LoadEditAsync(audio.Id))!;
        edit.Draft.Poster = new Image([1, 2, 3]) { Width = 1, Height = 1 };
        edit.Draft.Favorites = [new Favorite { Id = 999, Name = "Missing" }];
        edit.Draft.Title = "Rejected";
        await Assert.ThrowsAsync<MediaConflictException>(() => Media.SaveEditAsync(edit));
        Assert.False(await Database.RunAsync(db => db.Images.AnyAsync()));
        Assert.Equal("Unchanged", await Database.RunAsync(db => db.Medias.Select(m => m.Title).SingleAsync()));
        Assert.Equal(0, edit.Draft.Poster.Id);
    }

    [Fact]
    public async Task EditingDetails_PreservesSeparateFavoriteChangesAndRejectsConflictingSelections()
    {
        var audio = Audio("favorite.mp3", "Song");
        await SaveAsync(audio);
        var favorites = Root.GetRequiredService<ScopedOperation<FavoriteService>>();
        var draft = (await Media.LoadEditAsync(audio.Id))!;
        draft.Draft.Title = "Edited";
        await favorites.RunAsync(s => s.AddMediaToDefaultFavoriteAsync(audio.Id));
        var saved = await Media.SaveEditAsync(draft);
        Assert.Single(saved.Draft.Favorites);
        saved.Draft.Favorites.Clear();
        await favorites.RunAsync(s => s.RemoveMediaFavoriteAsync(audio.Id));
        await Assert.ThrowsAsync<MediaConflictException>(() => Media.SaveEditAsync(saved));
        Assert.Equal("Edited", (await Media.LoadEditAsync(audio.Id))!.Draft.Title);
    }

    [Fact]
    public async Task DefaultEntities_AreNotSharedAndFavoriteOperationsAreIdempotent()
    {
        Assert.NotSame(StaticCategories.Asmr, StaticCategories.Asmr);
        Assert.NotSame(StaticFavorites.DefaultFavorite, StaticFavorites.DefaultFavorite);
        var audio = Audio("favorite.mp3", "Song");
        await SaveAsync(audio);
        var favorites = Root.GetRequiredService<ScopedOperation<FavoriteService>>();
        await favorites.RunAsync(s => s.AddMediaToDefaultFavoriteAsync(audio.Id));
        await favorites.RunAsync(s => s.AddMediaToDefaultFavoriteAsync(audio.Id));
        Assert.Equal(1, await Database.RunAsync(db => db.MediaFavorites.CountAsync()));
        await favorites.RunAsync(s => s.RemoveMediaFavoriteAsync(audio.Id));
        Assert.False(await Database.RunAsync(db => db.MediaFavorites.AnyAsync()));
    }

    [Fact]
    public async Task CategoryFilters_UseTheSameIdListForSingleAndMultipleSelections()
    {
        var first = Audio("first.mp3", "First");
        first.Category = StaticCategories.Asmr;
        await SaveAsync(first);
        await SaveAsync(Audio("second.mp3", "Second"));

        var filters = new MediaQueryParameters { TopCategory = TopCategory.Audio, Categories = [StaticCategories.Asmr] };
        Task<string[]> Titles() => Database.RunAsync(db => new MediaFilterSpecification(filters)
            .Apply(db.Medias).OrderBy(m => m.Title).Select(m => m.Title).ToArrayAsync());
        Assert.Equal(["First"], await Titles());
        filters.Categories.Add(StaticCategories.OtherAudio);
        Assert.Equal(["First", "Second"], await Titles());
        filters.Categories = [StaticCategories.Manga];
        filters.FilterByTopCategoryOnly = true;
        Assert.Equal(["First", "Second"], await Titles());
    }
}
