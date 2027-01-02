using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.SemanticKernel.Connectors.SqliteVec;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Search;
using NineKgTools.Core.Models.Tags;
using NineKgTools.Core.Models.Tasks;
using NineKgTools.Core.Models.Vectors;
using NineKgTools.Core.Services.Progress;
using NineKgTools.Core.Services.Tasks.ScheduledTasks;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Search;
using NineKgTools.Core.Services.Tags;
using NineKgTools.Core.Services.Vectors;

namespace NineKgTools.Tests.IntegrationTests.Library;

public class SearchRecoveryTests : VectorLibraryFixture
{
    private Config Config => Root.GetRequiredService<Config>();
    private static GlobalSearchOptions Options() => new()
    {
        Query = "Orbit", EnableVectorSearch = true, EntityTypes = SearchEntityTypes.Media,
        MinRelevanceScore = 0.85
    };

    private Task<GlobalSearchResult> SearchAsync(GlobalSearchOptions options, CancellationToken ct = default) =>
        Root.GetRequiredService<GlobalSearchService>().SearchAsync(options, ct);

    [Fact]
    public async Task IndependentVectorStore_RepairAndRemovalInvalidateSemanticResults()
    {
        await using var server = await StartAsync((_, _) => Task.FromResult(Valid()));
        var album = Audio("other.mp3", "Comet");
        await SaveAsync(album);
        using var writer = new VectorService(Config.Ai.Vector.Db);
        var record = (await writer.GetMediaVectorByMediaIdAsync(album.Id))!;
        using var external = new SqliteVectorStore(Config.Ai.Vector.Db.ConnectionString);
        var media = external.GetCollection<string, MediaVector>("Media");
        await media.DeleteAsync(record.Id);
        Assert.Empty((await SearchAsync(Options())).MediaResults);

        var text = Options() with { Query = "Comet", EnableVectorSearch = false };
        Assert.Single((await SearchAsync(text)).MediaResults);
        await writer.PublishMediaAsync(record, () => Task.FromResult(true), CancellationToken.None);
        var cache = Root.GetRequiredService<SearchCacheManager>();
        Assert.NotNull(cache.Find(new SearchRequest(text, Config), out _));
        var repaired = await SearchAsync(Options());
        Assert.Equal(SearchMode.Hybrid, repaired.Mode);
        Assert.Equal(album.Id, Assert.Single(repaired.MediaResults).Entity.Id);
        await media.DeleteAsync(record.Id);
        Assert.Empty((await SearchAsync(Options())).MediaResults);
    }

    [Theory]
    [InlineData("disconnect")]
    [InlineData("timeout")]
    [InlineData("zero")]
    [InlineData("dimension")]
    public async Task FailedEmbedding_PreservesTextResults_AndRetriesAfterRecovery(string fault)
    {
        var offline = false;
        await using var server = await StartAsync(async (text, context) =>
        {
            if (!offline || !text.Contains("Orbit")) return Valid();
            if (fault == "disconnect") context.Abort();
            if (fault == "timeout") await Task.Delay(TimeSpan.FromSeconds(10), context.RequestAborted);
            return fault == "dimension" ? [1f, 0f] : new float[1536];
        });
        // 先正常建立索引，只有查询时端点不可用。
        await SaveAsync(Audio("a.mp3", "Orbit"));
        await SaveAsync(Audio("b.mp3", "Galaxy"));
        offline = true;
        Config.Search.SearchTimeoutSeconds = 4;
        var options = Options();
        var before = Requests;
        var first = await SearchAsync(options);
        Assert.Null(first.ErrorMessage);
        Assert.Equal("Orbit", Assert.Single(first.MediaResults).Entity.Title);
        Assert.Equal(new SearchHighlight(0, 5), first.MediaResults[0].Highlight);
        Assert.Equal(SearchMode.TextFallback, first.Mode);
        Assert.True(Requests > before);

        offline = false;
        var failed = Requests;
        var recovered = await SearchAsync(options);
        Assert.Equal(SearchMode.Hybrid, recovered.Mode);
        Assert.Contains(recovered.MediaResults, r => r.Entity.Title == "Galaxy");
        Assert.Equal(failed + 1, Requests);
        Assert.Equal(2, (await SearchAsync(options)).MediaResults.Count);
        Assert.Equal(failed + 1, Requests);
    }

    [Fact]
    public async Task SimilarityScores_HighForIdentical_LowForOrthogonal()
    {
        await using var server = await StartAsync((text, _) => Task.FromResult(Valid(text.Contains("Other") ? 1 : 0)));
        await SaveAsync(Audio("a.mp3", "Same"));
        await SaveAsync(Audio("b.mp3", "Other"));
        var results = await Root.GetRequiredService<VectorService>().SearchMediaAsync(Valid(), threshold: 0);
        Assert.Equal(1, results.Single(r => r.Record.MediaTitle == "Same").Score, 5);
        Assert.Equal(0, results.Single(r => r.Record.MediaTitle == "Other").Score, 5);
    }

    [Fact]
    public async Task CombinedSearch_EmbedsOnce_AndNeverCreatesAMapping()
    {
        await using var server = await StartAsync((_, _) => Task.FromResult(Valid()));
        var tags = Root.GetRequiredService<ScopedOperation<TagService>>();
        var group = await tags.RunAsync(s => s.AddTopTagAsync(new TopTag { Name = "Group" }));
        var tag = await tags.RunAsync(s => s.AddTagAsync(new Tag { Name = "Stars", TopTag = group }));
        await SaveAsync(Audio("a.mp3", "Galaxy"));
        var options = Options();
        options.EntityTypes |= SearchEntityTypes.Tag;
        var before = Requests;
        var result = await SearchAsync(options);
        Assert.Equal(before + 1, Requests);
        Assert.Equal(tag.Id, Assert.Single(result.TagResults).Entity.Id);
        Assert.Equal("Galaxy", Assert.Single(result.MediaResults).Entity.Title);
        Assert.False(await Root.GetRequiredService<ScopedOperation<MediaDbContext>>()
            .RunAsync(db => db.TagMappings.AnyAsync()));
    }

    [Fact]
    public async Task CancellingOneSearch_AbortsItsHttpRequest_WhileAnotherSearchCompletes()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var aborted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = await StartAsync(async (text, context) =>
        {
            if (text.Contains("Orbit") && !started.Task.IsCompleted)
            {
                started.SetResult();
                try { await Task.Delay(TimeSpan.FromSeconds(10), context.RequestAborted); }
                finally { aborted.TrySetResult(); }
            }
            return Valid();
        });
        using var source = new CancellationTokenSource();
        var first = SearchAsync(Options(), source.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = await SearchAsync(Options() with { Query = "Galaxy" });
        Assert.Equal(SearchMode.Hybrid, second.Mode);
        source.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await aborted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(SearchMode.Hybrid, (await SearchAsync(Options())).Mode);
        Assert.Equal(3, Requests);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SearchAsync(Options(), source.Token));
    }

    [Fact]
    public async Task DisabledVectorsAndUnrelatedTypes_SkipEndpoint_ThenEnableWithoutReusingTextOnlyCache()
    {
        await using var server = await StartAsync((_, _) => Task.FromResult(Valid()));
        await SaveAsync(Audio("a.mp3", "Galaxy"));
        var before = Requests;
        Config.Ai.Vector.Media.Enable = false;
        Assert.Equal(SearchMode.Text, (await SearchAsync(Options())).Mode);
        Config.Ai.Vector.Media.Enable = true;
        Assert.Equal(SearchMode.Text, (await SearchAsync(Options() with { EntityTypes = SearchEntityTypes.Circle })).Mode);
        Assert.Equal(before, Requests);
        Assert.Single((await SearchAsync(Options())).MediaResults);
        Assert.Equal(before + 1, Requests);
    }

    [Fact]
    public async Task ActiveMapping_IsReadOnly_AndTogglingItInvalidatesSearch()
    {
        await using var server = await StartAsync((text, _) => Task.FromResult(Valid(text.Contains("Orbit") ? 1 : 0)));
        var tags = Root.GetRequiredService<ScopedOperation<TagService>>();
        var group = await tags.RunAsync(s => s.AddTopTagAsync(new TopTag { Name = "Group" }));
        var tag = await tags.RunAsync(s => s.AddTagAsync(new Tag { Name = "Stars", TopTag = group }));
        var options = Options() with { EntityTypes = SearchEntityTypes.Tag };
        var mappings = Root.GetRequiredService<ScopedOperation<TagMappingService>>();
        Assert.Empty((await SearchAsync(options)).TagResults);
        var mapping = await mappings.RunAsync(s => s.AddMappingAsync(options.Query, tag.Id));
        Assert.Equal(tag.Id, Assert.Single((await SearchAsync(options)).TagResults).Entity.Id);
        var unchanged = await mappings.RunAsync(s => s.GetMappingByIdAsync(mapping.Id));
        Assert.Equal(0, unchanged!.HitCount);
        await mappings.RunAsync(s => s.SetMappingActiveAsync(mapping.Id, false));
        Assert.Empty((await SearchAsync(options)).TagResults);
    }

    [Fact]
    public async Task InFlightFailure_UsesOriginalFiltersAndLimit_WithStableOrderAcrossRetries()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var offline = false;
        await using var server = await StartAsync(async (_, context) =>
        {
            if (!offline) return Valid();
            started.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(5), context.RequestAborted);
            return [];
        });
        var tags = Root.GetRequiredService<ScopedOperation<TagService>>();
        var group = await tags.RunAsync(s => s.AddTopTagAsync(new TopTag { Name = "Group" }));
        var a = await tags.RunAsync(s => s.AddTagAsync(new Tag { Name = "A", TopTag = group }));
        var b = await tags.RunAsync(s => s.AddTagAsync(new Tag { Name = "B", TopTag = group }));
        for (var i = 1; i <= 5; i++)
        {
            var album = Audio($"{i}.mp3", $"Orbit {i}");
            album.Tags = i == 1 ? [a] : [a, b];
            album.Category = i == 2 ? StaticCategories.Asmr : StaticCategories.OtherAudio;
            album.Rating = i == 3 ? 1 : 4;
            await SaveAsync(album);
        }

        offline = true;
        var options = Options() with
        {
            CategoryFilter = new() { CategoryIds = [StaticCategories.OtherAudio.Id] },
            TagFilter = new() { TagIds = [a.Id, b.Id], Mode = FilterMode.Intersection },
            RatingFilter = new() { MinRating = 3, MaxRating = 5 },
            MaxResultsPerType = 1
        };
        var input = options.Copy();
        var pending = SearchAsync(input);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        input.Query = "Galaxy";
        input.TagFilter!.TagIds.Clear();
        input.CategoryFilter!.CategoryIds.Clear();
        input.RatingFilter!.MinRating = 0;
        input.MaxResultsPerType = 5;
        release.SetResult();

        var first = await pending;
        Assert.Equal(SearchMode.TextFallback, first.Mode);
        Assert.Equal("Orbit", first.Query);
        Assert.Equal("Orbit 4", Assert.Single(first.MediaResults).Entity.Title);
        Assert.Equal("Orbit 4", Assert.Single((await SearchAsync(options)).MediaResults).Entity.Title);
        options.MaxResultsPerType = 2;
        Assert.Equal(["Orbit 4", "Orbit 5"], (await SearchAsync(options)).MediaResults.Select(r => r.Entity.Title));
        options.TagFilter.Mode = FilterMode.Union;
        Assert.Equal(["Orbit 1", "Orbit 4"], (await SearchAsync(options)).MediaResults.Select(r => r.Entity.Title));
    }

    [Fact]
    public async Task RebuildingTagVector_ExpiresNegativeResults_AndReportsFailedRepairs()
    {
        var offline = true;
        await using var server = await StartAsync((text, _) =>
            Task.FromResult(offline && text.Contains("Stars") ? new float[1536] : Valid()));
        var tags = Root.GetRequiredService<ScopedOperation<TagService>>();
        var group = await tags.RunAsync(s => s.AddTopTagAsync(new TopTag { Name = "Group" }));
        var tag = await tags.RunAsync(s => s.AddTagAsync(new Tag { Name = "Stars", TopTag = group }));
        var options = Options() with { EntityTypes = SearchEntityTypes.Tag };
        var store = Root.GetRequiredService<VectorService>();
        Task<TaskResult> RepairAsync() => Root.GetRequiredService<ScopedOperation<TagVectorSyncTask>>().RunAsync(task =>
        {
            task.Parameters = new() { ["batch_size"] = "1" };
            var progress = Root.GetRequiredService<TaskProgressService>().CreateProgressReporter(task.TaskId, task.TaskName);
            return task.ExecuteAsync(progress, CancellationToken.None);
        });

        Assert.Empty((await SearchAsync(options)).TagResults);
        Assert.Null(await store.GetTagAsync(tag.Id, CancellationToken.None));
        var failure = await RepairAsync();
        Assert.False(failure.Success);
        Assert.Equal(1, failure.FailedItems);
        offline = false;
        Assert.Equal(1, (await RepairAsync()).ProcessedItems);
        Assert.Equal(tag.Id, Assert.Single((await SearchAsync(options)).TagResults).Entity.Id);
        var requests = Requests;
        Assert.Equal(0, (await RepairAsync()).ProcessedItems);
        Assert.Equal(requests, Requests);
        await tags.RunAsync(s => s.RemoveTagAsync(tag));
        Assert.Null(await store.GetTagAsync(tag.Id, CancellationToken.None));
        Assert.Empty((await SearchAsync(options)).TagResults);
    }

    [Fact]
    public async Task QueuedCancellation_DoesNotConsumeAnEmbeddingOrReleaseAnotherSearchSlot()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = await StartAsync(async (_, context) =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(5), context.RequestAborted);
            return Valid();
        });
        Config.Search.MaxConcurrentSearches = 1;
        var active = SearchAsync(Options());
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var source = new CancellationTokenSource();
        var queued = SearchAsync(Options() with { Query = "Moon" }, source.Token);
        source.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        Assert.Equal(1, Requests);
        release.SetResult();
        Assert.Equal(SearchMode.Hybrid, (await active).Mode);
        Assert.Equal(SearchMode.Hybrid, (await SearchAsync(Options())).Mode);
        Assert.Equal(1, Requests);
    }

    [Fact]
    public async Task SemanticCandidates_AreLimitedAfterApplyingMediaFilters()
    {
        await using var server = await StartAsync((text, _) =>
        {
            var values = Valid();
            if (text.Contains("Galaxy")) values[1] = 0.3f;
            return Task.FromResult(values);
        });
        for (var i = 0; i < 4; i++)
        {
            var album = Audio($"{i}.mp3", $"Planet {i}");
            album.Category = StaticCategories.Asmr;
            await SaveAsync(album);
        }
        await SaveAsync(Audio("match.mp3", "Galaxy"));
        var result = await SearchAsync(Options() with
        {
            MaxResultsPerType = 1,
            CategoryFilter = new() { CategoryIds = [StaticCategories.OtherAudio.Id] }
        });
        Assert.Equal(SearchMode.Hybrid, result.Mode);
        Assert.Equal("Galaxy", Assert.Single(result.MediaResults).Entity.Title);
    }

    [Fact]
    public async Task TextDefaults_DoNotOverrideExplicitScoresOrModifyInput()
    {
        await SaveAsync(Audio("a.mp3", "Orbit 1"));
        var options = new GlobalSearchOptions { Query = "Orbit", EntityTypes = SearchEntityTypes.Media };
        Config.Search.DefaultMinRelevanceScore = 1;
        Assert.Empty((await SearchAsync(options)).MediaResults);
        Assert.Null(options.MinRelevanceScore);
        Assert.Null(options.MaxResultsPerType);
        var explicitOptions = options with { MinRelevanceScore = 0.3, MaxResultsPerType = 20 };
        Assert.Single((await SearchAsync(explicitOptions)).MediaResults);
        Config.Search = Config.Search.Copy();
        Config.Search.EnableSearchCache = false;
        Config.Search.TextSearch.EnableHighlighting = false;
        Assert.Null(Assert.Single((await SearchAsync(explicitOptions)).MediaResults).Highlight);
        var cache = Root.GetRequiredService<SearchCacheManager>();
        Config.Search.TextSearch.EnableHighlighting = true;
        Assert.Null(cache.Find(new SearchRequest(explicitOptions, Config), out _));
    }
}
