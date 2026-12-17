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
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Models.Media.Text;
using NineKgTools.Core.Models.Media.Video;
using NineKgTools.Core.Models.Tags;
using NineKgTools.Core.Models.Tasks;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Cache;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Favorites;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Media.QueryParameters;
using NineKgTools.Core.Services.Tasks;
using NineKgTools.Core.Services.Tasks.IdentificationTasks;

namespace NineKgTools.Tests.IntegrationTests.Library;

public class IdentificationWorkflowTests : LibraryFixture
{
    private ScopedOperation<T> Use<T>() where T : notnull => Root.GetRequiredService<ScopedOperation<T>>();
    private ScopedOperation<PendingIdentificationService> Pending => Use<PendingIdentificationService>();
    private ScopedOperation<MediaDbContext> Database => Use<MediaDbContext>();
    private ScopedOperation<FilesService> Files => Use<FilesService>();

    private IdentificationOptions ById(IdentificationStrategy strategy = IdentificationStrategy.Auto) =>
        new() { Strategy = strategy, WebsiteSpecificId = "123", PreferredWebsite = Website.Name, AutoAddToDatabase = false };

    private Task<TaskResult> RunAsync(string path, IdentificationOptions options) =>
        Root.GetRequiredService<UnifiedTaskService>().ExecuteTaskImmediatelyAsync(
            new SingleSourceIdentificationTask(Root.GetRequiredService<IServiceScopeFactory>(), path, options));

    private async Task<MediaDraft> StageAsync(string path)
    {
        var match = Assert.IsType<IdentificationOutcome.Matched>(
            await Files.RunAsync(s => s.IdentifyAsync(path, ById(IdentificationStrategy.ForceRefresh))));
        await Files.RunAsync(s => s.SavePendingAsync(match.Draft));
        return match.Draft;
    }

    [Theory]
    [InlineData("audio", "AudioMedia", TopCategory.Audio)]
    [InlineData("game", "GameMedia", TopCategory.Game)]
    [InlineData("video", "VideoMedia", TopCategory.Video)]
    [InlineData("picture", "PictureMedia", TopCategory.Picture)]
    [InlineData("text", "TextMedia", TopCategory.Text)]
    public async Task LegacyPending_UsesDiscriminatorWhenCategoryIsMissing(string kind, string name, TopCategory expected)
    {
        var source = Source("old");
        source.Identified = true;
        await Database.RunAsync(async db =>
        {
            db.PendingIdentifications.Add(new PendingIdentification
            {
                MediaSource = source, MediaTypeName = name,
                MediaBaseJson = $$"""{"$type":"{{kind}}","Title":"Legacy","Summary":"Original"}"""
            });
            await db.SaveChangesAsync();
        });
        var draft = Assert.Single(await Pending.RunAsync(s => s.GetDraftsAsync()));
        draft.Preview.Title = "Confirmed";
        var id = await Files.RunAsync(s => s.CommitAsync(draft));
        var current = (await Use<MediaService>().RunAsync(s => s.GetMediaAsync(id)))!;
        Assert.Equal(name, current.GetType().Name);
        Assert.Equal(expected, current.Category.TopCategory);
        Assert.Equal("Original", current.Summary);
        Assert.Equal("Confirmed", current.Title);
    }

    [Fact]
    public async Task ForceRefresh_DoesNotOverwriteManualTitleOrAllowAStalePreviewToCommit()
    {
        var original = Audio("existing.mp3", "Personal title", favorite: true);
        await SaveAsync(original);
        var options = ById(IdentificationStrategy.ForceRefresh);
        options.AutoAddToDatabase = true;
        var path = original.Source!.FullPath;
        var background = await RunAsync(path, options);
        Assert.Equal("Existing", background.ResultData!["outcome"]);
        Assert.Equal("Personal title", background.ResultData["title"]);
        var preview = Assert.IsType<IdentificationOutcome.Matched>(
            await Files.RunAsync(s => s.IdentifyAsync(path, options)));
        var edit = (await Use<MediaService>().LoadEditAsync(original.Id))!;
        edit.Draft.Title = "Manual change";
        await Use<MediaService>().SaveEditAsync(edit);
        await Assert.ThrowsAsync<MediaConflictException>(() => Files.RunAsync(s => s.CommitAsync(preview.Draft)));
        Assert.Equal("Manual change", await Database.RunAsync(db => db.Medias.Select(m => m.Title).SingleAsync()));
        Assert.Equal(original.Id, await Database.RunAsync(db => db.MediaFavorites.Select(m => m.MediaBaseId).SingleAsync()));
    }

    [Fact]
    public async Task EditingPreview_DoesNotOverrideTheSourceOrNetworkPolicy()
    {
        var path = Source("protected.mp3").FullPath;
        await Root.GetRequiredService<IdentificationCacheService>().SetAsync(Website.Name, "123", Audio("old.mp3", "Album"));
        var match = Assert.IsType<IdentificationOutcome.Matched>(
            await Files.RunAsync(s => s.IdentifyAsync(path, ById(IdentificationStrategy.CacheOnly))));
        match.Draft.Preview.Source = Source("different.mp3");
        await Files.RunAsync(s => s.SavePendingAsync(match.Draft));
        var staged = Assert.Single(await Pending.RunAsync(s => s.GetDraftsAsync()));
        Assert.Equal(path, staged.Source.FullPath);
        Assert.True(staged.CacheOnly);
        Assert.Equal(0, Website.Calls);
    }

    [Theory]
    [InlineData(TopCategory.Audio, "album.mp3")]
    [InlineData(TopCategory.Game, "game.exe")]
    [InlineData(TopCategory.Picture, "comic.jpg")]
    [InlineData(TopCategory.Text, "book.txt")]
    [InlineData(TopCategory.Video, "series.mp4")]
    public async Task WebsiteMatch_PreservesTypedFieldsThroughApprovalAndReopening(TopCategory type, string filename)
    {
        var path = Source(filename).FullPath;
        MediaBase metadata = type switch
        {
            TopCategory.Audio => new AudioMedia
            {
                Category = StaticCategories.Asmr, VoiceActors = [new Creator { Name = "Voice", Types = [] }]
            },
            TopCategory.Game => new GameMedia { Category = StaticCategories.RpgGame, Platforms = [Platform.Linux] },
            TopCategory.Picture => new PictureMedia { Category = StaticCategories.Manga, PageNum = 43 },
            TopCategory.Text => new TextMedia
            {
                Category = StaticCategories.Novel, Author = new Creator { Name = "Writer", Types = [] },
                BookNum = 3, WordCount = 12345
            },
            TopCategory.Video => new VideoMedia
            {
                Category = StaticCategories.OtherVideo, Episodes = 12, Makers = [new Circle { Name = "Studio" }]
            },
            _ => throw new ArgumentOutOfRangeException(nameof(type))
        };
        metadata.Title = "Website title";
        Website.RespondAsync = (source, _) =>
        {
            metadata.Source = source;
            return Task.FromResult<MediaBase?>(metadata);
        };

        void Check(MediaBase item, string title)
        {
            Assert.Equal(title, item.Title);
            Assert.Equal(type, item.Category.TopCategory);
            Assert.Equal(path, item.Source?.FullPath);
            switch (type)
            {
                case TopCategory.Audio:
                    Assert.Equal("Voice", Assert.Single(Assert.IsType<AudioMedia>(item).VoiceActors!).Name);
                    break;
                case TopCategory.Game:
                    Assert.Equal(Platform.Linux, Assert.Single(Assert.IsType<GameMedia>(item).Platforms!));
                    break;
                case TopCategory.Picture:
                    Assert.Equal(43, Assert.IsType<PictureMedia>(item).PageNum);
                    break;
                case TopCategory.Text:
                    var text = Assert.IsType<TextMedia>(item);
                    Assert.Equal(("Writer", 3, 12345), (text.Author?.Name, text.BookNum, text.WordCount));
                    break;
                case TopCategory.Video:
                    var video = Assert.IsType<VideoMedia>(item);
                    Assert.Equal(12, video.Episodes);
                    Assert.Equal("Studio", Assert.Single(video.Makers!).Name);
                    break;
            }
        }

        var result = await RunAsync(path, ById());
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal("Pending", result.ResultData!["outcome"]);
        var pending = Assert.Single(await Pending.RunAsync(s => s.GetDraftsAsync()));
        Check(pending.Preview, "Website title");
        pending.Preview.Title = "Approved";
        var id = await Files.RunAsync(s => s.CommitAsync(pending));
        var media = Use<MediaService>();
        var edit = (await media.LoadEditAsync(id))!;
        Check(edit.Draft, "Approved");
        edit.Draft.Title = "Edited";
        await media.SaveEditAsync(edit);
        Check((await media.LoadEditAsync(id))!.Draft, "Edited");
        Assert.Empty(await Pending.RunAsync(s => s.GetDraftsAsync()));
        Assert.Equal(1, Website.Calls);
    }

    [Fact]
    public async Task BackgroundAudio_PendingConfirmationAndFavoritesUseOneLookupAndOneMedia()
    {
        var path = Source("album.mp3").FullPath;
        var task = await RunAsync(path, ById());
        Assert.True(task.Success, task.ErrorMessage);
        Assert.Equal("Pending", task.ResultData!["outcome"]);
        Assert.False(await Database.RunAsync(db => db.Medias.AnyAsync()));
        var pending = Assert.Single(await Pending.RunAsync(s => s.GetDraftsAsync()));
        Assert.Equal(task.ResultData["sourceId"], pending.Source.Id);
        Assert.Equal("Actor", Assert.IsType<AudioMedia>(pending.Preview).VoiceActors!.Single().Name);
        pending.Preview.Title = "Confirmed";
        var id = await Files.RunAsync(s => s.CommitAsync(pending));
        Assert.True(id > 0);
        Assert.Equal(id, await Files.RunAsync(s => s.CommitAsync(pending)));
        Assert.Empty(await Pending.RunAsync(s => s.GetDraftsAsync()));

        await Use<FavoriteService>().RunAsync(s => s.AddMediaToDefaultFavoriteAsync(id));
        var found = Use<MediaService>().Run(s => s.GetPagedMediaList(new MediaQueryParameters
        {
            FavoriteNames = [StaticFavorites.DefaultFavorite.Name]
        }));
        Assert.Equal(id, Assert.Single(found).Id);
        var current = Assert.IsType<AudioMedia>(await Use<MediaService>().RunAsync(s => s.GetMediaAsync(id)));
        Assert.Equal("Confirmed", current.Title);
        Assert.Equal("Actor", Assert.Single(current.VoiceActors!).Name);
        Assert.Equal(path, current.Source!.FullPath);
        Assert.True(current.Source.InDatabase && current.Source.Identified);
        var rescan = await RunAsync(path, ById());
        Assert.Equal("Existing", rescan.ResultData!["outcome"]);
        Assert.Equal(id, rescan.ResultData["mediaId"]);
        Assert.Equal(1, Website.Calls);
    }

    [Fact]
    public async Task Lookup_IsReadOnlyAndDoesNotLeakNestedStateOrUserTitleIntoTheCache()
    {
        var original = Audio("site.mp3", "Original", favorite: true);
        original.VoiceActors = [new Creator { Name = "Voice", Types = [], AliasNames = ["Alias"] }];
        original.Tags = [new Tag { Name = "Tag" }];
        original.Poster = new Image([1, 2, 3]) { Media = original };
        Website.RespondAsync = (_, _) => Task.FromResult<MediaBase?>(original);
        var manual = IdentificationOptions.CreateManual(Website.Name, " 123 ", "Local title");
        var first = Assert.IsType<IdentificationOutcome.Matched>(
            await Files.RunAsync(s => s.IdentifyAsync(Source("one.mp3").FullPath, manual)));
        Assert.Equal("123", first.Metadata.ExternalId);
        Assert.Equal("Original", first.Metadata.Title);
        Assert.Equal("Local title", first.Draft.Preview.Title);
        Assert.Empty(first.Draft.Preview.Favorites);
        Assert.Equal("Voice", Assert.IsType<WorkDetails.Audio>(first.Metadata.Details).VoiceActors.Single().Name);
        original.Tags.Clear();
        original.Poster.Content![0] = 7;
        original.VoiceActors[0].AliasNames.Clear();
        first.Draft.Preview.Poster!.Content![0] = 9;
        first.Draft.Preview.Tags.Clear();
        Assert.IsType<AudioMedia>(first.Draft.Preview).VoiceActors![0].AliasNames.Clear();

        var paths = Enumerable.Range(0, 5).Select(i => Source($"copy{i}.mp3").FullPath).ToArray();
        var hits = await Task.WhenAll(paths.Select(path => Task.Run(() =>
            Files.RunAsync(s => s.IdentifyAsync(path, ById(IdentificationStrategy.CacheOnly))))));
        foreach (var (path, outcome) in paths.Zip(hits))
        {
            var match = Assert.IsType<IdentificationOutcome.Matched>(outcome);
            var media = Assert.IsType<AudioMedia>(match.Draft.Preview);
            Assert.Same(first.Metadata, match.Metadata);
            Assert.Equal(path, media.Source!.FullPath);
            Assert.Equal("Original", media.Title);
            Assert.Equal("Tag", Assert.Single(media.Tags).Name);
            Assert.Equal("Alias", Assert.Single(media.VoiceActors![0].AliasNames));
            Assert.Equal(1, media.Poster!.Content![0]);
            Assert.Null(media.Poster.Media);
            media.Tags.Clear();
        }
        Assert.Equal(1, Website.Calls);
        Assert.False(await Database.RunAsync(db => db.MediaSources.AnyAsync()));
    }

    [Fact]
    public async Task ConcurrentLookups_ShareNoMutablePreviewOrSourceOnColdCache()
    {
        var paths = new[] { Source("left.mp3").FullPath, Source("right.mp3").FullPath };
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Website.RespondAsync = async (source, ct) =>
        {
            if (Website.Calls == 2) bothStarted.TrySetResult();
            await bothStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            return new AudioMedia { Title = "Shared", Category = StaticCategories.OtherAudio, Source = source };
        };
        var results = await Task.WhenAll(paths.Select(path => Files.RunAsync(s => s.IdentifyAsync(path, ById()))));
        var first = Assert.IsType<IdentificationOutcome.Matched>(results[0]).Draft;
        var second = Assert.IsType<IdentificationOutcome.Matched>(results[1]).Draft;
        first.Preview.Title = "Edited";
        Assert.Equal("Shared", second.Preview.Title);
        Assert.Equal(paths[0], first.Source.FullPath);
        Assert.Equal(paths[1], second.Source.FullPath);
        var cached = Assert.IsType<IdentificationOutcome.Matched>(await Files.RunAsync(s =>
            s.IdentifyAsync(paths[0], ById(IdentificationStrategy.CacheOnly))));
        Assert.Equal("Shared", cached.Metadata.Title);
        Assert.Equal(paths[0], cached.Draft.Source.FullPath);
    }

    [Fact]
    public async Task ConcurrentApprovals_OnlyOneEditorCanConsumeAPendingVersion()
    {
        var first = await StageAsync(Source("race.mp3").FullPath);
        var second = (await Pending.RunAsync(s => s.LoadDraftAsync(first.Source.Id)))!;
        first.Preview.Title = "First";
        second.Preview.Title = "Second";
        async Task<string?> ApproveAsync(MediaDraft draft)
        {
            try
            {
                await Files.RunAsync(s => s.CommitAsync(draft));
                return draft.Preview.Title;
            }
            catch (MediaConflictException)
            {
                return null;
            }
        }

        var results = await Task.WhenAll(Task.Run(() => ApproveAsync(first)), Task.Run(() => ApproveAsync(second)));
        var winner = Assert.Single(results, title => title != null);
        Assert.Equal(winner, await Database.RunAsync(db => db.Medias.Select(m => m.Title).SingleAsync()));
        Assert.False(await Database.RunAsync(db => db.PendingIdentifications.AnyAsync()));
    }

    [Fact]
    public async Task InconsistentFlags_StopRecognitionBeforeContactingTheWebsite()
    {
        var original = Audio("inconsistent.mp3", "Saved");
        await SaveAsync(original);
        await Database.RunAsync(db => db.MediaSources.ExecuteUpdateAsync(set => set.SetProperty(s => s.InDatabase, false)));
        var result = await RunAsync(original.Source!.FullPath, ById(IdentificationStrategy.ForceRefresh));
        Assert.Equal("Unavailable", result.ResultData!["outcome"]);
        Assert.False(result.Retryable);
        Assert.Equal(0, Website.Calls);
        Assert.Equal("Saved", await Database.RunAsync(db => db.Medias.Select(m => m.Title).SingleAsync()));
        Assert.False(await Database.RunAsync(db => db.PendingIdentifications.AnyAsync()));
    }

    [Fact]
    public async Task ReplacedCandidate_RejectsStaleApprovalDiscardAndRetryEvenForSameTitle()
    {
        var path = Source("replace.mp3").FullPath;
        var first = await StageAsync(path);
        var stale = Assert.Single(await Pending.RunAsync(s => s.GetDraftsAsync()));
        var legacy = (await Pending.RunAsync(s => s.LoadAsync(first.Source.Id)))!;
        var newer = await StageAsync(path);
        Assert.Equal(first.Source.Id, newer.Source.Id);
        Assert.Equal(first.Preview.Title, newer.Preview.Title);
        stale.Preview.Title = "Old change";
        await Assert.ThrowsAsync<MediaConflictException>(() => Files.RunAsync(s => s.CommitAsync(stale)));
        await Assert.ThrowsAsync<MediaConflictException>(() => Files.RunAsync(s => s.SavePendingAsync(stale)));
        await Assert.ThrowsAsync<MediaConflictException>(() => Pending.RunAsync(s => s.DiscardAsync(stale)));
        await Assert.ThrowsAsync<MediaConflictException>(() => SaveAsync(legacy));
        Assert.False(await Database.RunAsync(db => db.Medias.AnyAsync()));
        var latest = Assert.Single(await Pending.RunAsync(s => s.GetDraftsAsync()));
        Assert.Equal("Online", latest.Preview.Title);
        await Pending.RunAsync(s => s.DiscardAsync(latest));
        await Assert.ThrowsAsync<MediaConflictException>(() => Files.RunAsync(s => s.CommitAsync(newer)));
        var source = await Database.RunAsync(db => db.MediaSources.SingleAsync());
        Assert.False(source.Identified || source.InDatabase);
        Assert.Equal(path, source.FullPath);
    }

    [Fact]
    public async Task BackgroundConflict_DoesNotRetryAgainstANewerCandidate()
    {
        var path = Source("delayed.mp3").FullPath;
        await StageAsync(path);
        Website.RespondAsync = async (source, _) =>
        {
            Website.RespondAsync = null;
            await StageAsync(path);
            return new AudioMedia { Title = "Late", Category = StaticCategories.OtherAudio, Source = source };
        };
        var options = ById(IdentificationStrategy.ForceRefresh);
        options.AutoAddToDatabase = true;
        var result = await RunAsync(path, options);
        Assert.False(result.Success);
        Assert.False(result.Retryable);
        Assert.Contains("已变更", result.ErrorMessage);
        Assert.Equal("Online", Assert.Single(await Pending.RunAsync(s => s.GetDraftsAsync())).Preview.Title);
        Assert.False(await Database.RunAsync(db => db.Medias.AnyAsync()));
    }

    [Fact]
    public async Task BackgroundManual_AlwaysRequiresConfirmationEvenWithAutoAddEnabled()
    {
        var options = IdentificationOptions.CreateManual(Website.Name, "123", "Manual title");
        options.AutoAddToDatabase = true;
        var result = await RunAsync(Source("manual.mp3").FullPath, options);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal("Pending", result.ResultData!["outcome"]);
        Assert.False(await Database.RunAsync(db => db.Medias.AnyAsync()));
        Assert.Equal("Manual title", Assert.Single(await Pending.RunAsync(s => s.GetDraftsAsync())).Preview.Title);
    }

    [Fact]
    public async Task MissAndUnavailableAreDifferent_OnlyGenuineNoMatchRegistersASource()
    {
        var path = Source("unknown.mp3").FullPath;
        var cached = await RunAsync(path, ById(IdentificationStrategy.CacheOnly));
        Assert.Equal("CacheMiss", cached.ResultData!["outcome"]);
        Assert.False(cached.Retryable);
        Assert.Equal(0, Website.Calls);

        Website.RespondAsync = (_, _) => throw new HttpRequestException("offline");
        var outage = await RunAsync(path, new IdentificationOptions { PreferredWebsite = Website.Name });
        Assert.Equal("Unavailable", outage.ResultData!["outcome"]);
        Assert.True(outage.Retryable);
        Assert.Equal(1, Website.Calls);
        Assert.False(await Database.RunAsync(db => db.MediaSources.AnyAsync()));

        Website.RespondAsync = (_, _) => Task.FromResult<MediaBase?>(null);
        Assert.IsType<IdentificationOutcome.NoMatch>(await Files.RunAsync(s => s.IdentifyAsync(path)));
        Assert.False(await Database.RunAsync(db => db.MediaSources.AnyAsync()));
        var miss = await RunAsync(path, new IdentificationOptions());
        Assert.Equal("NoMatch", miss.ResultData!["outcome"]);
        Assert.False(miss.Retryable);
        Assert.False((await Database.RunAsync(db => db.MediaSources.SingleAsync())).Identified);
    }

    [Fact]
    public async Task CancelledManualRequest_PropagatesCancellationAndPreservesPending()
    {
        var path = Source("cancel.mp3").FullPath;
        var saved = await StageAsync(path);
        using var stop = new CancellationTokenSource();
        Website.RespondAsync = (_, ct) =>
        {
            stop.Cancel();
            return Task.FromCanceled<MediaBase?>(ct);
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Files.RunAsync(s =>
            s.IdentifyAsync(path, IdentificationOptions.CreateManual(Website.Name, "123"), cancellationToken: stop.Token)));
        await Files.RunAsync(s => s.CommitAsync(saved));
        Assert.Equal("Online", await Database.RunAsync(db => db.Medias.Select(m => m.Title).SingleAsync()));
    }

    [Theory]
    [InlineData("{\"$type\":\"future\"}")]
    [InlineData("{\"$type\":\"video\",\"Title\":\"Wrong type\"}")]
    [InlineData("{\"$type\":\"audio\",\"Title\":null}")]
    [InlineData("{\"$type\":\"audio\",\"Title\":\"Mismatch\",\"Category\":{\"TopCategory\":2}}")]
    public async Task CorruptPending_CannotBeOverwrittenConsumedOrExpired(string raw)
    {
        var path = Source("broken.mp3").FullPath;
        var stale = await StageAsync(path);
        await Database.RunAsync(db => db.PendingIdentifications.ExecuteUpdateAsync(set =>
            set.SetProperty(p => p.MediaBaseJson, raw).SetProperty(p => p.IdentifiedAt, DateTime.UtcNow.AddYears(-1))));
        await Assert.ThrowsAsync<MediaConflictException>(() => Files.RunAsync(s => s.CommitAsync(stale)));
        var before = Website.Calls;
        var unavailable = Assert.IsType<IdentificationOutcome.Unavailable>(
            await Files.RunAsync(s => s.IdentifyAsync(path, ById(IdentificationStrategy.ForceRefresh))));
        Assert.False(unavailable.CanRetry);
        Assert.Equal(before, Website.Calls);
        await Assert.ThrowsAsync<MediaConflictException>(() => Files.RunAsync(s => s.SavePendingAsync(stale)));
        await Assert.ThrowsAsync<MediaConflictException>(() => SaveAsync(Audio("broken.mp3", "Replacement")));
        Assert.Equal(0, await Pending.RunAsync(s => s.CleanupExpiredAsync(1)));
        Assert.Equal(raw, await Database.RunAsync(db => db.PendingIdentifications.Select(p => p.MediaBaseJson).SingleAsync()));
    }

    [Fact]
    public void CacheKey_UsesSteamLocaleAndIgnoresPresentationTitles()
    {
        var cache = Root.GetRequiredService<IdentificationCacheService>();
        var config = Root.GetRequiredService<Config>();
        var key = cache.GenerateCacheKey("Steam", "730", null);
        Assert.Equal(key, cache.GenerateCacheKey(" steam ", " 730 ", new() { CustomIdentificationName = "Local" }));
        config.Website.Steam.Language = "english";
        Assert.NotEqual(key, cache.GenerateCacheKey("Steam", "730", null));
    }
}
