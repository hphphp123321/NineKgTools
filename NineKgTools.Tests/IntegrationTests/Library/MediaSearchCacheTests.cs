using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Audio;
using NineKgTools.Core.Models.Media.Game;
using NineKgTools.Core.Models.Search;
using NineKgTools.Core.Models.Tags;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Search;
using NineKgTools.Core.Services.Tags;

namespace NineKgTools.Tests.IntegrationTests.Library;

public class MediaSearchCacheTests : LibraryFixture
{
    private ScopedOperation<MediaService> Media => Root.GetRequiredService<ScopedOperation<MediaService>>();
    private SearchCacheManager Cache => Root.GetRequiredService<SearchCacheManager>();
    private SearchRequest Request(GlobalSearchOptions options) => new(options, Root.GetRequiredService<Config>());
    private static GlobalSearchOptions Options(string query) => new()
    {
        Query = query, EntityTypes = SearchEntityTypes.Media, MinRelevanceScore = 0.95
    };

    private async Task<List<SearchResultItem<MediaBase>>> SearchAsync(string query)
    {
        var result = await Root.GetRequiredService<GlobalSearchService>().SearchAsync(Options(query));
        Assert.Null(result.ErrorMessage);
        return result.MediaResults;
    }

    [Fact]
    public async Task ImportEditConversionAndDeletion_InvalidatePositiveAndNegativeResultsInOtherScopes()
    {
        const string first = "Before", second = "Renamed";
        Assert.Empty(await SearchAsync(first));
        Assert.NotNull(Cache.Find(Request(Options(first)), out _));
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

    // 标题或别名里没有任何可比较的字符（纯符号、韩文、西里尔字母）时，模糊匹配不能让整次搜索失败。
    [Theory]
    [InlineData("[]")]
    [InlineData("♥★")]
    [InlineData("한국어 제목")]
    [InlineData("Война и мир")]
    public async Task TextWithoutComparableCharacters_DoesNotBreakFuzzySearch(string text)
    {
        var odd = Audio("odd.mp3", text);
        odd.AliasTitles = [text];
        await SaveAsync(odd);
        await SaveAsync(Audio("plain.mp3", "Night Flight"));

        // 查询不是任何标题的子串，走模糊匹配。
        var fuzzy = await Root.GetRequiredService<GlobalSearchService>().SearchAsync(new GlobalSearchOptions
        {
            Query = "Nite Flight", EntityTypes = SearchEntityTypes.Media, MinRelevanceScore = 0.1
        });
        Assert.Null(fuzzy.ErrorMessage);
        Assert.Contains(fuzzy.MediaResults, r => r.Entity.Title == "Night Flight");
        // 原样的文字仍然能按子串搜到。
        Assert.Equal(odd.Id, Assert.Single(await SearchAsync(text)).Entity.Id);
        // 查询本身没有可比较的字符时同样不报错。
        Assert.Empty(await SearchAsync("※※"));
    }

    [Fact]
    public async Task IndependentConnection_OnlyCommittedChangesExpireCachedHitsAndMisses()
    {
        var album = Audio("outside.mp3", "Original");
        await SaveAsync(album);
        Assert.Single(await SearchAsync("Original"));
        Assert.Empty(await SearchAsync("Renamed"));

        var config = Root.GetRequiredService<Config>();
        await using var writer = new SqliteConnection(config.Database.GetConnectionString());
        await writer.OpenAsync();
        await using var command = writer.CreateCommand();
        command.CommandText = "UPDATE Medias SET Title = 'Renamed' WHERE Id = $id";
        command.Parameters.AddWithValue("$id", album.Id);
        await using (var transaction = writer.BeginTransaction())
        {
            command.Transaction = transaction;
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
            Assert.Single(await SearchAsync("Original"));
            await transaction.RollbackAsync();
        }
        Assert.NotNull(Cache.Find(Request(Options("Original")), out _));

        command.Transaction = null;
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
        Assert.Empty(await SearchAsync("Original"));
        Assert.Equal(album.Id, Assert.Single(await SearchAsync("Renamed")).Entity.Id);
        command.CommandText = "DELETE FROM Medias WHERE Id = $id";
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
        Assert.Empty(await SearchAsync("Renamed"));
    }

    [Fact]
    public async Task MissingLibrary_BypassesCacheWithoutCreatingFilesOrReusingOldVersions()
    {
        await SaveAsync(Audio("song.mp3", "Song"));
        var request = Request(Options("Song"));
        Assert.Single(await SearchAsync("Song"));
        var cached = Cache.Find(request, out var version);
        Assert.NotNull(cached);
        var config = Root.GetRequiredService<Config>();
        var original = config.Database.Path;
        config.Database.Path = Path.Combine(Folder, "offline.db");
        Assert.Null(Cache.Find(request, out var unavailable));
        Assert.Null(unavailable);
        Assert.False(File.Exists(config.Database.Path));
        config.Database.Path = original;
        Cache.Store(request, cached, version);
        Assert.Null(Cache.Find(request, out _));
        Assert.Single(await SearchAsync("Song"));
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
        first.Highlight = null;

        var second = Assert.Single(await SearchAsync("Story"));
        Assert.Equal("Story", second.Entity.Title);
        Assert.Equal("Studio", second.Entity.Circle!.Name);
        Assert.Equal(circleId, second.Entity.Circle.Id);
        Assert.Equal(posterId, second.Entity.Poster!.Id);
        Assert.Equal(1, second.Entity.Poster.Content![0]);
        Assert.Equal(new SearchHighlight(0, 5), second.Highlight);
        second.Highlight = null;
        second.Entity.AliasTitles.Add("draft");
        var cached = Cache.Find(Request(Options("STORY")), out _);
        Assert.Equal("STORY", cached!.Query);
        Assert.Equal(0, cached.ElapsedMilliseconds);
        var item = Assert.Single(cached.MediaResults);
        Assert.Empty(item.Entity.AliasTitles);
        Assert.Equal(new SearchHighlight(0, 5), item.Highlight);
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
        void Prime()
        {
            Cache.Find(Request(options), out var version);
            Cache.Store(Request(options), empty, version);
            Assert.NotNull(Cache.Find(Request(options), out _));
        }
        Prime();
        await tags.RunAsync(s => s.UpdateTagAsync(new Tag { Name = options.Query, TopTag = group }, tag));
        Assert.Null(Cache.Find(Request(options), out _));
        Prime();
        await creators.RunAsync(s => s.CreateCreatorAsync(options.Query));
        Assert.Null(Cache.Find(Request(options), out _));
        Prime();
        await creators.RunAsync(s => s.CreateCircleAsync(options.Query));
        Assert.Null(Cache.Find(Request(options), out _));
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
        Cache.Find(Request(options), out var revision);
        Cache.Store(Request(options), result, revision);
        result.TagResults[0].Entity.TopTag.Name = "Changed";
        result.CreatorResults[0].Entity.Types.Clear();
        result.CircleResults[0].Entity.Medias.Clear();
        var copy = (Cache.Find(Request(options), out _))!;
        Assert.Equal("Group", copy.TagResults[0].Entity.TopTag.Name);
        Assert.Equal(13, copy.CreatorResults[0].Entity.Id);
        Assert.Single(copy.CreatorResults[0].Entity.Types);
        Assert.Single(copy.CircleResults[0].Entity.Medias);
        await SaveAsync(Audio("new.mp3", "New"));
        Cache.Store(Request(options), copy, revision);
        Assert.Null(Cache.Find(Request(options), out _));
    }
}
