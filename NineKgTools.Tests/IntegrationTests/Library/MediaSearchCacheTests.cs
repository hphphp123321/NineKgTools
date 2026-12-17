using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Audio;
using NineKgTools.Core.Models.Media.Game;
using NineKgTools.Core.Models.Search;
using NineKgTools.Core.Models.Tags;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Search;
using NineKgTools.Core.Services.Tags;

namespace NineKgTools.Tests.IntegrationTests.Library;

public class MediaSearchCacheTests : LibraryFixture
{
    private ScopedOperation<MediaService> Media => Root.GetRequiredService<ScopedOperation<MediaService>>();
    private SearchCacheManager Cache => Root.GetRequiredService<SearchCacheManager>();
    private static GlobalSearchOptions Options(string query) => new()
    {
        Query = query, EntityTypes = SearchEntityTypes.Media, MinRelevanceScore = 0.95
    };

    private async Task<List<SearchResultItem<MediaBase>>> SearchAsync(string query)
    {
        var result = await Root.GetRequiredService<ScopedOperation<GlobalSearchService>>()
            .RunAsync(s => s.SearchAsync(Options(query)));
        Assert.Null(result.ErrorMessage);
        return result.MediaResults;
    }

    [Fact]
    public async Task ImportEditConversionAndDeletion_InvalidatePositiveAndNegativeResultsInOtherScopes()
    {
        const string first = "Before", second = "Renamed";
        Assert.Empty(await SearchAsync(first));
        Assert.NotNull(await Cache.GetCachedResultAsync(Options(first)));
        var album = Audio("music.mp3", first);
        await SaveAsync(album);
        Assert.IsType<AudioMedia>(Assert.Single(await SearchAsync(first)).Entity);
        Assert.Empty(await SearchAsync(second));

        var edit = (await Media.LoadEditAsync(album.Id))!;
        edit.Draft.Title = second;
        var saved = await Media.SaveEditAsync(edit);
        Assert.Empty(await SearchAsync(first));
        Assert.Equal(album.Id, Assert.Single(await SearchAsync(second)).Entity.Id);
        var conversion = await Media.BeginConversionAsync(saved);
        await Media.ConfirmConversionAsync(conversion.Preview(StaticCategories.OtherGame.Id));
        Assert.IsType<GameMedia>(Assert.Single(await SearchAsync(second)).Entity);
        await Media.RunAsync(s => s.RemoveMediaAsync(album.Id));
        Assert.Empty(await SearchAsync(second));
    }

    [Fact]
    public async Task CachedItems_DoNotShareMutableEntitiesHighlightsOrTiming()
    {
        var album = Audio("book.mp3", "Story");
        album.Circle = new Circle { Name = "Studio" };
        album.Poster = new Image([1, 2, 3], "poster.jpg") { Width = 1, Height = 1 };
        await SaveAsync(album);
        var first = Assert.Single(await SearchAsync("Story"));
        var posterId = first.Entity.Poster!.Id;
        var circleId = first.Entity.Circle!.Id;
        Assert.True(posterId > 0 && circleId > 0);
        first.Entity.Poster.Content![0] = 99;
        first.Entity.Circle.Name = "Edited";
        first.Entity.Title = "Changed";
        first.Highlights.Clear();

        var second = Assert.Single(await SearchAsync("Story"));
        Assert.Equal("Story", second.Entity.Title);
        Assert.Equal("Studio", second.Entity.Circle!.Name);
        Assert.Equal(circleId, second.Entity.Circle.Id);
        Assert.Equal(posterId, second.Entity.Poster!.Id);
        Assert.Equal(1, second.Entity.Poster.Content![0]);
        Assert.NotEmpty(second.Highlights);
        second.Highlights[0].HighlightedText = "changed";
        second.Entity.AliasTitles.Add("draft");
        var cached = await Cache.GetCachedResultAsync(Options("STORY"));
        Assert.Equal("STORY", cached!.Query);
        Assert.Equal(0, cached.ElapsedMilliseconds);
        var item = Assert.Single(cached.MediaResults);
        Assert.Empty(item.Entity.AliasTitles);
        Assert.NotEqual("changed", item.Highlights[0].HighlightedText);
    }

    [Fact]
    public async Task DirectChangesToTagsCreatorsAndCircles_ExpireEarlierResults()
    {
        var tags = Root.GetRequiredService<ScopedOperation<TagService>>();
        var creators = Root.GetRequiredService<ScopedOperation<CreatorService>>();
        var group = await tags.RunAsync(s => s.AddTopTagAsync(new TopTag { Name = "Group" }));
        var tag = await tags.RunAsync(s => s.AddTagAsync(new Tag { Name = "Tag", TopTag = group }));
        var options = new GlobalSearchOptions { Query = "New name" };
        var empty = new GlobalSearchResult { Query = options.Query };
        await Cache.SetCachedResultAsync(options, empty);
        tag.Name = options.Query;
        await tags.RunAsync(s => s.UpdateTagAsync(tag));
        Assert.Null(await Cache.GetCachedResultAsync(options));
        await Cache.SetCachedResultAsync(options, empty);
        await creators.RunAsync(s => s.CreateCreatorAsync(options.Query));
        Assert.Null(await Cache.GetCachedResultAsync(options));
        await Cache.SetCachedResultAsync(options, empty);
        await creators.RunAsync(s => s.CreateCircleAsync(options.Query));
        Assert.Null(await Cache.GetCachedResultAsync(options));
    }

    [Fact]
    public async Task CancellingOneSearchScope_DoesNotStopAnother()
    {
        using var first = Root.CreateScope();
        using var second = Root.CreateScope();
        var a = first.ServiceProvider.GetRequiredService<CancellableSearchManager>();
        var b = second.ServiceProvider.GetRequiredService<CancellableSearchManager>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<GlobalSearchResult> Wait(CancellationToken ct)
        {
            await release.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            return new GlobalSearchResult();
        }

        var one = a.ExecuteSearchAsync(Options("First"), Wait);
        var two = b.ExecuteSearchAsync(Options("Second"), Wait);
        a.CancelCurrentSearch();
        Assert.True((await one).WasCancelled);
        Assert.True(b.HasActiveSearch);
        release.SetResult();
        Assert.False((await two).WasCancelled);
    }

    [Fact]
    public async Task LateResultsCannotRepublishAnInvalidatedEntry()
    {
        var options = Options("Story");
        var result = new GlobalSearchResult
        {
            Query = "Story", CreatorResults = [new() { Entity = new Creator { Id = 13, Name = "Alice", Types = [CreatorType.Author] } }],
            TagResults = [new() { Entity = new Tag { Id = 21, Name = "Tag", TopTag = new TopTag { Name = "Group" } } }],
            CircleResults = [new() { Entity = new Circle { Id = 30, Name = "Studio", Medias = [Audio("a.mp3", "Story")] } }]
        };
        await Cache.SetCachedResultAsync(options, result);
        result.TagResults[0].Entity.TopTag.Name = "Changed";
        result.CreatorResults[0].Entity.Types.Clear();
        result.CircleResults[0].Entity.Medias.Clear();
        var copy = (await Cache.GetCachedResultAsync(options))!;
        Assert.Equal("Group", copy.TagResults[0].Entity.TopTag.Name);
        Assert.Equal(13, copy.CreatorResults[0].Entity.Id);
        Assert.Single(copy.CreatorResults[0].Entity.Types);
        Assert.Single(copy.CircleResults[0].Entity.Medias);
        Cache.ClearAll();
        await Cache.SetCachedResultAsync(options, copy, revision: 0);
        Assert.Null(await Cache.GetCachedResultAsync(options));
    }
}
