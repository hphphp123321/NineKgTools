using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Favorites;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Audio;
using NineKgTools.Core.Models.Media.Game;
using NineKgTools.Core.Models.Media.Picture;
using NineKgTools.Core.Models.Media.Text;
using NineKgTools.Core.Models.Media.Video;
using NineKgTools.Core.Models.Tags;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;

namespace NineKgTools.Tests.IntegrationTests.Library;

public class MediaConversionTests : LibraryFixture
{
    private ScopedOperation<MediaService> Media => Root.GetRequiredService<ScopedOperation<MediaService>>();
    private ScopedOperation<MediaDbContext> Database => Root.GetRequiredService<ScopedOperation<MediaDbContext>>();

    private static Creator Person(string name) => new() { Name = name, Types = [] };

    private static readonly Dictionary<TopCategory, Category> Categories = new()
    {
        [TopCategory.Audio] = StaticCategories.Asmr,
        [TopCategory.Game] = StaticCategories.RpgGame,
        [TopCategory.Picture] = StaticCategories.Manga,
        [TopCategory.Text] = StaticCategories.Novel,
        [TopCategory.Video] = StaticCategories.OtherVideo
    };

    public static IEnumerable<object[]> Directions =>
        from fromType in Categories.Keys
        from toType in Categories.Keys
        where fromType != toType
        select new object[] { fromType, toType };

    private async Task<MediaEdit> SeedAsync(TopCategory type)
    {
        MediaBase original = type switch
        {
            TopCategory.Audio => new AudioMedia
            {
                Authors = [Person("Author")], VoiceActors = [Person("Voice")],
                Illustrators = [Person("Art")], ScreenWriters = [Person("Script")], Musicians = [Person("Music")]
            },
            TopCategory.Game => new GameMedia
            {
                Authors = [Person("Author")], VoiceActors = [Person("Voice")], Platforms = [Platform.Linux],
                Illustrators = [Person("Art")], ScreenWriters = [Person("Script")], Musicians = [Person("Music")]
            },
            TopCategory.Video => new VideoMedia
            {
                Actors = [Person("Actor")], Directors = [Person("Director")], Makers = [new Circle { Name = "Studio" }],
                Illustrators = [Person("Art")], ScreenWriters = [Person("Script")], Musicians = [Person("Music")],
                Episodes = 12
            },
            TopCategory.Picture => new PictureMedia
            {
                Authors = [Person("Author")], Illustrators = [Person("Art")], Actors = [Person("Actor")], PageNum = 40
            },
            TopCategory.Text => new TextMedia
            {
                Author = Person("Author"), Illustrators = [Person("Art")], BookNum = 3, WordCount = 12345
            },
            _ => throw new ArgumentOutOfRangeException(nameof(type))
        };
        original.Category = Categories[type];
        original.Title = "Original";
        original.Source = Source("media.ogg");
        original.Source.EntryFilePath = "entry";
        original.Favorites = [StaticFavorites.DefaultFavorite];
        original.Summary = "Local notes";
        original.Rating = 4.5f;
        original.AliasTitles = ["Alias"];
        await SaveAsync(original);
        return (await Media.LoadEditAsync(original.Id))!;
    }

    [Theory]
    [MemberData(nameof(Directions))]
    public async Task AllDirections_KeepIdentityCommonRolesAndFavorites(TopCategory from, TopCategory to)
    {
        var edit = await SeedAsync(from);
        var id = edit.Draft.Id;
        var time = await Database.RunAsync(db => db.MediaFavorites.Select(f => f.CreatedTime).SingleAsync());
        var conversion = await Media.BeginConversionAsync(edit);
        Assert.Equal(4, conversion.Targets.Select(t => t.Type).Distinct().Count());
        Assert.DoesNotContain(conversion.Targets, t => t.Type == from);
        var preview = conversion.Preview(Categories[to].Id);
        Assert.False(preview.NeedsAuthor);
        Assert.Contains(preview.RetainedRoles, item => item.Contains("Art"));
        switch (from)
        {
            case TopCategory.Game: Assert.Contains(preview.Losses, s => s.Contains("Linux")); break;
            case TopCategory.Picture: Assert.Contains(preview.Losses, s => s.Contains("40")); break;
            case TopCategory.Video:
                Assert.Contains(preview.Losses, s => s.Contains("12"));
                Assert.Contains(preview.Losses, s => s.Contains("Studio"));
                Assert.Contains(preview.Losses, s => s.Contains("Director"));
                break;
            case TopCategory.Text:
                Assert.Contains(preview.Losses, s => s.Contains("卷数"));
                Assert.Contains(preview.Losses, s => s.Contains("12345"));
                break;
        }

        var saved = await Media.ConfirmConversionAsync(preview);
        Assert.Equal(id, saved.Draft.Id);
        var result = (await Media.LoadEditAsync(id))!.Draft;
        Assert.Equal(Categories[to].Id, result.Category.Id);
        Assert.Equal(edit.Draft.Source!.Id, result.Source!.Id);
        Assert.Equal("entry", result.Source.EntryFilePath);
        Assert.Equal("Local notes", result.Summary);
        Assert.Equal(4.5f, result.Rating);
        Assert.Equal("Alias", Assert.Single(result.AliasTitles));
        Assert.Equal(time, await Database.RunAsync(db => db.MediaFavorites.Select(f => f.CreatedTime).SingleAsync()));

        var expected = new List<string> { "Art" };
        if (from != TopCategory.Video && to != TopCategory.Video) expected.Add("Author");
        if (from is TopCategory.Video or TopCategory.Picture && to is TopCategory.Video or TopCategory.Picture)
            expected.Add("Actor");
        if (from is TopCategory.Audio or TopCategory.Game && to is TopCategory.Audio or TopCategory.Game)
            expected.Add("Voice");
        if (from is TopCategory.Audio or TopCategory.Game or TopCategory.Video &&
            to is TopCategory.Audio or TopCategory.Game or TopCategory.Video)
            expected.AddRange(["Script", "Music"]);
        Assert.Equal(expected.Order(), result.Creators.Select(c => c.Name).Order());
        switch (to)
        {
            case TopCategory.Audio: Assert.IsType<AudioMedia>(result); break;
            case TopCategory.Game: Assert.Empty(Assert.IsType<GameMedia>(result).Platforms); break;
            case TopCategory.Picture: Assert.Equal(0, Assert.IsType<PictureMedia>(result).PageNum); break;
            case TopCategory.Text:
                Assert.Equal(from == TopCategory.Video ? null : "Author", Assert.IsType<TextMedia>(result).Author?.Name);
                break;
            case TopCategory.Video: Assert.Equal(0, Assert.IsType<VideoMedia>(result).Episodes); break;
        }
        Assert.Equal(0, await Database.RunAsync(db => db.Database.SqlQuery<int>(
            $"SELECT COUNT(*) AS Value FROM pragma_foreign_key_check").SingleAsync()));
        saved.Draft.Title = "After conversion";
        await Media.SaveEditAsync(saved);
        Assert.Equal("After conversion", (await Media.LoadEditAsync(id))!.Draft.Title);
    }

    [Fact]
    public async Task MultipleAuthors_RequireAnExplicitSelectionAndPreviewOtherLosses()
    {
        var audio = Audio("book.mp3", "Book");
        audio.Authors = [Person("First"), Person("Second")];
        await SaveAsync(audio);
        var edit = (await Media.LoadEditAsync(audio.Id))!;
        var conversion = await Media.BeginConversionAsync(edit);
        var target = StaticCategories.Novel.Id;
        var initial = conversion.Preview(target);
        Assert.True(initial.NeedsAuthor);
        Assert.Equal(2, initial.AuthorChoices.Length);
        await Assert.ThrowsAsync<MediaConflictException>(() => Media.ConfirmConversionAsync(initial));
        Assert.Throws<MediaConflictException>(() => conversion.Preview(target, -1));
        Assert.Throws<MediaConflictException>(() => conversion.Preview(StaticCategories.Asmr.Id));
        Assert.Throws<MediaConflictException>(() => conversion.Preview(StaticCategories.Unknown.Id));
        var second = initial.AuthorChoices.Single(c => c.Name == "Second");
        var chosen = conversion.Preview(target, second.Id);
        Assert.Contains(chosen.Losses, s => s.Contains("First"));
        Assert.Contains(chosen.RetainedRoles, s => s.Contains("Second"));
        var book = Assert.IsType<TextMedia>((await Media.ConfirmConversionAsync(chosen)).Draft);
        Assert.Equal(second.Id, book.Author!.Id);
        Assert.Equal(second.Id, Assert.Single(book.Creators).Id);
        Assert.Equal(2, await Database.RunAsync(db => db.Creators.CountAsync()));
        await Assert.ThrowsAsync<MediaConflictException>(() => Media.ConfirmConversionAsync(chosen));
    }

    [Theory]
    [InlineData("CREATE TRIGGER fail BEFORE INSERT ON Games BEGIN SELECT RAISE(ABORT, 'test failure'); END", true)]
    [InlineData("CREATE TRIGGER fail AFTER INSERT ON GameIllustrator BEGIN DELETE FROM GameIllustrator; END", false)]
    [InlineData("CREATE TRIGGER fail AFTER UPDATE OF CategoryId ON Medias BEGIN DELETE FROM MediaFavorite; END", false)]
    [InlineData("CREATE TRIGGER fail AFTER INSERT ON Games BEGIN UPDATE MediaSources SET EntryFilePath='lost'; END", false)]
    [InlineData("CREATE TRIGGER fail AFTER UPDATE OF CategoryId ON Medias BEGIN UPDATE Medias SET Summary='lost'; END", false)]
    public async Task FailureDuringConversion_RestoresAllRowsAndAllowsRetry(string trigger, bool sqlError)
    {
        var edit = await SeedAsync(TopCategory.Audio);
        var preview = (await Media.BeginConversionAsync(edit)).Preview(StaticCategories.OtherGame.Id);
        var time = await Database.RunAsync(db => db.MediaFavorites.Select(f => f.CreatedTime).SingleAsync());
        await Database.RunAsync(db => db.Database.ExecuteSqlRawAsync(trigger));
        var error = await Record.ExceptionAsync(() => Media.ConfirmConversionAsync(preview));
        if (sqlError) Assert.Equal(19, Assert.IsType<SqliteException>(error).SqliteErrorCode);
        else Assert.IsType<MediaConflictException>(error);
        var restored = Assert.IsType<AudioMedia>((await Media.LoadEditAsync(edit.Draft.Id))!.Draft);
        Assert.Equal(StaticCategories.Asmr.Id, restored.Category.Id);
        Assert.Equal("Local notes", restored.Summary);
        Assert.Equal("Art", Assert.Single(restored.Illustrators!).Name);
        Assert.Equal(5, restored.Creators.Count);
        Assert.Equal("entry", restored.Source!.EntryFilePath);
        Assert.Equal(time, await Database.RunAsync(db => db.MediaFavorites.Select(f => f.CreatedTime).SingleAsync()));
        Assert.False(await Database.RunAsync(db => db.Games.AnyAsync()));
        await Database.RunAsync(db => db.Database.ExecuteSqlRawAsync("DROP TRIGGER fail"));
        Assert.IsType<GameMedia>((await Media.ConfirmConversionAsync(preview)).Draft);
    }

    [Fact]
    public async Task ConcurrentEditOrChangedRoleName_RequiresNewPreview()
    {
        var edit = await SeedAsync(TopCategory.Video);
        var preview = (await Media.BeginConversionAsync(edit)).Preview(StaticCategories.OtherAudio.Id);
        await Database.RunAsync(db => db.Creators.Where(c => c.Name == "Director")
            .ExecuteUpdateAsync(set => set.SetProperty(c => c.Name, "New director")));
        await Assert.ThrowsAsync<MediaConflictException>(() => Media.ConfirmConversionAsync(preview));
        var fresh = (await Media.LoadEditAsync(edit.Draft.Id))!;
        var current = (await Media.BeginConversionAsync(fresh)).Preview(StaticCategories.OtherAudio.Id);
        Assert.Contains(current.Losses, loss => loss.Contains("New director"));
        var another = (await Media.LoadEditAsync(edit.Draft.Id))!;
        Assert.IsType<VideoMedia>(another.Draft).Episodes = 20;
        await Media.SaveEditAsync(another);
        await Assert.ThrowsAsync<MediaConflictException>(() => Media.ConfirmConversionAsync(current));
        await Assert.ThrowsAsync<MediaConflictException>(() => Media.BeginConversionAsync(fresh));
        Assert.Equal(20, await Database.RunAsync(db => db.Videos.Select(m => m.Episodes).SingleAsync()));
    }

    [Fact]
    public async Task IndependentCreator_StaysLinkedWhenRefreshingScalarFields()
    {
        var original = await SeedAsync(TopCategory.Audio);
        var direct = Person("Direct link");
        await Database.RunAsync(async db =>
        {
            db.Creators.Add(direct);
            await db.SaveChangesAsync();
        });
        await Root.GetRequiredService<ScopedOperation<CreatorService>>()
            .RunAsync(s => s.UpdateCreatorMediasAsync(direct.Id, [original.Draft.Id], []));
        var files = Root.GetRequiredService<ScopedOperation<FilesService>>();
        var match = await files.RunAsync(s => s.IdentifyForPreviewAsync(original.Draft.Source!.FullPath,
                new IdentificationOptions
                {
                    Strategy = IdentificationStrategy.ForceRefresh
                }));
        match.Draft!.Preview.Title = "Refreshed title";
        await files.RunAsync(s => s.CommitAsync(match.Draft));
        var result = (await Media.LoadEditAsync(original.Draft.Id))!.Draft;
        Assert.Equal("Refreshed title", result.Title);
        Assert.Contains(result.Creators, c => c.Id == direct.Id);
        Assert.Equal(6, result.Creators.Count);
    }

    [Fact]
    public async Task CancellationOrInconsistentSubtype_LeavesOriginalUntouched()
    {
        var edit = await SeedAsync(TopCategory.Audio);
        var preview = (await Media.BeginConversionAsync(edit)).Preview(StaticCategories.OtherText.Id);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Media.ConfirmConversionAsync(preview, ct: new CancellationToken(true)));
        var id = edit.Draft.Id;
        await Database.RunAsync(db => db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO Pictures (Id, PageNum) VALUES ({id}, 1)"));
        await Assert.ThrowsAsync<MediaConflictException>(() => Media.ConfirmConversionAsync(preview));
        await Assert.ThrowsAsync<MediaConflictException>(() => Media.BeginConversionAsync(edit));
        Assert.True(await Database.RunAsync(db => db.Audios.AnyAsync()));
        Assert.True(await Database.RunAsync(db => db.Pictures.AnyAsync()));
        Assert.False(await Database.RunAsync(db => db.Texts.AnyAsync()));
    }

    [Fact]
    public async Task ConcurrentConfirmations_OnlyOneCanConsumeThePreview()
    {
        var edit = await SeedAsync(TopCategory.Audio);
        var conversion = await Media.BeginConversionAsync(edit);
        var game = conversion.Preview(StaticCategories.OtherGame.Id);
        var video = conversion.Preview(StaticCategories.OtherVideo.Id);
        var attempts = await Task.WhenAll(new[] { game, video }.Select(p =>
            Task.Run(() => Record.ExceptionAsync(() => Media.ConfirmConversionAsync(p)))));
        Assert.Single(attempts, ex => ex == null);
        Assert.Single(attempts, ex => ex is MediaConflictException);
        var final = (await Media.LoadEditAsync(edit.Draft.Id))!.Draft;
        Assert.True(final is GameMedia or VideoMedia);
        Assert.Single(final.Favorites);
        await Assert.ThrowsAsync<MediaConflictException>(() => Media.SaveEditAsync(edit));
    }

    [Fact]
    public async Task Conversion_PreservesIndependentLinksAndLatestFavoriteAndEntry()
    {
        var edit = await SeedAsync(TopCategory.Audio);
        var id = edit.Draft.Id;
        var other = Audio("related.mp3", "Related");
        await SaveAsync(other);
        var direct = Person("Direct link");
        await Database.RunAsync(async db =>
        {
            var first = await db.Medias.SingleAsync(m => m.Id == id);
            var second = await db.Medias.SingleAsync(m => m.Id == other.Id);
            first.Tags.Add(new Tag { Name = "Tag", TopTag = new TopTag { Name = "Group" } });
            first.RelatedMedias.Add(second);
            second.RelatedMedias.Add(first);
            first.Pictures.Add(new Image([1, 2, 3], "poster.jpg") { Width = 1, Height = 1 });
            db.Creators.Add(direct);
            await db.SaveChangesAsync();
        });
        await Root.GetRequiredService<ScopedOperation<CreatorService>>()
            .RunAsync(s => s.UpdateCreatorMediasAsync(direct.Id, [id], []));
        var fresh = (await Media.LoadEditAsync(id))!;
        var preview = (await Media.BeginConversionAsync(fresh)).Preview(StaticCategories.OtherText.Id);
        var time = new DateTime(2025, 1, 2, 3, 4, 5);
        await Database.RunAsync(async db =>
        {
            await db.MediaFavorites.ExecuteUpdateAsync(set => set.SetProperty(f => f.CreatedTime, time));
            await db.MediaSources.Where(s => s.Id == edit.Draft.Source!.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(s => s.EntryFilePath, "new entry"));
        });
        var converted = Assert.IsType<TextMedia>((await Media.ConfirmConversionAsync(preview)).Draft);
        Assert.Equal("Author", converted.Author!.Name);
        Assert.Contains(converted.Creators, c => c.Id == direct.Id);
        Assert.DoesNotContain(converted.Creators, c => c.Name == "Voice");
        Assert.Equal("new entry", converted.Source!.EntryFilePath);
        Assert.Equal(time, await Database.RunAsync(db => db.MediaFavorites.Select(f => f.CreatedTime).SingleAsync()));
        Assert.Equal("Tag", Assert.Single(converted.Tags).Name);
        Assert.Equal(Assert.Single(fresh.Draft.Pictures).Id, Assert.Single(converted.Pictures).Id);
        Assert.Equal(other.Id, Assert.Single(converted.RelatedMedias).Id);
        Assert.Equal(id, Assert.Single((await Media.LoadEditAsync(other.Id))!.Draft.RelatedMedias).Id);

        var next = (await Media.LoadEditAsync(id))!;
        next.Draft.Title = "New title";
        Assert.IsType<TextMedia>(next.Draft).Author = null;
        await Media.SaveEditAsync(next);
        var updated = (await Media.LoadEditAsync(id))!.Draft;
        Assert.Contains(updated.Creators, c => c.Id == direct.Id);
        Assert.DoesNotContain(updated.Creators, c => c.Name == "Author");
    }
}
