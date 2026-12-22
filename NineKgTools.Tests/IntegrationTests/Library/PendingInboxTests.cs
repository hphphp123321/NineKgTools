using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Source;
using NineKgTools.Core.Services.Tasks;

namespace NineKgTools.Tests.IntegrationTests.Library;

public class PendingInboxTests : LibraryFixture
{
    private ScopedOperation<T> Use<T>() where T : notnull => Root.GetRequiredService<ScopedOperation<T>>();
    private ScopedOperation<MediaDbContext> Database => Use<MediaDbContext>();
    private ScopedOperation<PendingIdentificationService> Pending => Use<PendingIdentificationService>();
    private PendingBatchService Batch => Root.GetRequiredService<PendingBatchService>();
    private Task<PendingInbox> LoadAsync() => Pending.RunAsync(s => s.LoadInboxAsync());

    private async Task<MediaDraft> StageAsync(string name, string title)
    {
        var audio = Audio(name, title);
        await Use<FilesService>().RunAsync(s => s.SavePendingAsync(new MediaDraft(audio)));
        return (await Pending.RunAsync(s => s.LoadDraftAsync(audio.Source!.Id)))!;
    }

    [Fact]
    public async Task AllFlagAndLinkCombinations_ExposeExactlyThreeConsistentStates()
    {
        for (var mask = 0; mask < 16; mask++)
        {
            var media = Audio($"{mask}.mp3", $"Title {mask}");
            if ((mask & 4) != 0) await SaveAsync(media);
            await Database.RunAsync(async db =>
            {
                var source = media.Source!;
                if (source.Id == 0) db.MediaSources.Add(source);
                else source = await db.MediaSources.SingleAsync(s => s.Id == source.Id);
                source.Identified = (mask & 1) != 0;
                source.InDatabase = (mask & 2) != 0;
                if ((mask & 8) != 0)
                    db.PendingIdentifications.Add(new PendingIdentification
                    {
                        MediaSource = source, MediaTypeName = "AudioMedia",
                        MediaBaseJson = """{"$type":"audio","Title":"Candidate"}"""
                    });
                await db.SaveChangesAsync();
            });
        }

        var inbox = await LoadAsync();
        Assert.EndsWith("/0.mp3", Assert.Single(inbox.Unidentified).FullPath.Replace('\\', '/'));
        Assert.EndsWith("/9.mp3", Assert.Single(inbox.Drafts).Source.FullPath.Replace('\\', '/'));
        Assert.Equal(13, inbox.Issues.Count);
        Assert.DoesNotContain(inbox.Issues, i => Path.GetFileName(i.FullPath) == "7.mp3");
        Assert.Equal(13, inbox.Issues.Select(i => i.SourceId).Distinct().Count());
        Assert.Equal(4, inbox.Issues.Count(i => i.MediaId != null && i.PendingId != null));
        Assert.Equal(new InboxCounts(1, 1, 13, 0), await Pending.RunAsync(s => s.GetInboxCountsAsync()));
        Assert.Equal(1, await Pending.RunAsync(s => s.CountAsync()));
        var candidates = await Use<SourceService>().RunAsync(s => s.GetUnidentifiedAsync());
        Assert.Equal(inbox.Unidentified.Single().Id, Assert.Single(candidates).Id);
        foreach (var issue in inbox.Issues)
            await Assert.ThrowsAsync<MediaConflictException>(() =>
                Use<SourceService>().RunAsync(s => s.RemoveUnidentifiedAsync(issue.SourceId)));
        Assert.Equal(16, await Database.RunAsync(db => db.MediaSources.CountAsync()));
        Assert.Equal(8, await Database.RunAsync(db => db.PendingIdentifications.CountAsync()));
    }

    [Fact]
    public async Task DamagedAndOrphanedRows_AreReportedWithoutRawJsonOrChanges()
    {
        var good = await StageAsync("good.mp3", "Good");
        var corrupt = await StageAsync("corrupt.mp3", "Corrupt");
        const string raw = "{\"$type\":\"future\",\"Title\":\"PRIVATE\"}";
        await Database.RunAsync(async db =>
        {
            await db.PendingIdentifications.Where(p => p.MediaSourceId == corrupt.Source.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(p => p.MediaBaseJson, raw));
            await db.Database.OpenConnectionAsync();
            try
            {
                await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF");
                db.PendingIdentifications.Add(new PendingIdentification { MediaSourceId = 8888, MediaBaseJson = raw });
                await db.SaveChangesAsync();
            }
            finally
            {
                await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = ON");
            }
        });
        var inbox = await LoadAsync();
        Assert.Equal(good.Source.Id, Assert.Single(inbox.Drafts).Source.Id);
        Assert.Equal(new InboxCounts(0, 1, 2, 0), await Pending.RunAsync(s => s.GetInboxCountsAsync()));
        Assert.Equal(2, inbox.Issues.Count);
        Assert.Null(Assert.Single(inbox.Issues, i => i.SourceId == 8888).FullPath);
        Assert.All(inbox.Issues, issue =>
        {
            Assert.NotNull(issue.PendingId);
            Assert.DoesNotContain("PRIVATE", issue.ToString());
        });
        Assert.Equal(2, await Database.RunAsync(db => db.PendingIdentifications.CountAsync(p => p.MediaBaseJson == raw)));
    }

    [Fact]
    public async Task Approval_ReportsConflictAndDatabaseFailureThenCommitsRemainingItems()
    {
        await SaveAsync(Audio("original.mp3", "Duplicate"));
        var duplicate = await StageAsync("duplicate.mp3", "Duplicate");
        var rejected = await StageAsync("rejected.mp3", "Trigger");
        var good = await StageAsync("good.mp3", "Good");
        await Database.RunAsync(db => db.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER reject BEFORE INSERT ON Medias WHEN NEW.Title = 'Trigger' BEGIN SELECT RAISE(ABORT, 'internal details'); END"));

        var result = await Batch.ApproveAsync([duplicate, rejected, good]);
        Assert.Equal(1, result.Succeeded);
        Assert.Equal(2, result.Failed);
        Assert.Equal([duplicate.Source.Id, rejected.Source.Id, good.Source.Id], result.Items.Select(i => i.SourceId));
        Assert.Contains("标题", result.Items[0].Message);
        Assert.DoesNotContain("internal details", result.Items[1].Message);
        Assert.Contains("日志", result.Items[1].Message);
        Assert.True(result.Items[2].Success);
        Assert.Equal(2, (await LoadAsync()).Drafts.Count);
        Assert.Equal(["Duplicate", "Good"], await Database.RunAsync(db =>
            db.Medias.OrderBy(m => m.Title).Select(m => m.Title).ToListAsync()));
    }

    [Theory]
    [InlineData("present", "它的文件还在原位置", "请改一下入库标题")]
    [InlineData("offline", "原位置暂不可访问，已保留原关联和候选", "先不要改标题")]
    [InlineData("missing", "原位置已经找不到它的文件", "请先看看原来的存储有没有接上")]
    public async Task SameTitle_SaysWhetherTheOriginalIsReachable(string state, string fact, string advice)
    {
        // 原作品在另一个监控目录里。清空它就和断开的网络盘一样，只剩一个空的挂载点。
        var storage = Directory.CreateDirectory(Folder + "-nas").FullName;
        try
        {
            Root.GetRequiredService<Config>().Source.WatchFolders.Add(storage);
            var original = Audio("original.mp3", "同名作品");
            original.Source = new MediaSource(Path.Combine(storage, "original.mp3"));
            await File.WriteAllTextAsync(original.Source.FullPath, "test");
            await SaveAsync(original);
            if (state == "missing") await File.WriteAllTextAsync(Path.Combine(storage, "别的文件.mp3"), "test");
            if (state != "present") File.Delete(original.Source.FullPath);

            var draft = await StageAsync("copy.mp3", "同名作品");
            Assert.Contains("同名作品", (await LoadAsync()).TakenTitles);
            var failed = Assert.Single((await Batch.ApproveAsync([draft])).Items);
            Assert.False(failed.Success);
            Assert.Contains(fact, failed.Message);
            Assert.Contains(advice, failed.Message);

            // 不管哪种情况，两边都原样保留，改了标题才会存成另一部。
            Assert.Equal(original.Source.FullPath, await Database.RunAsync(db => db.Medias.Select(m => m.Source!.FullPath).SingleAsync()));
            draft = Assert.Single((await LoadAsync()).Drafts);
            if (state == "offline")
            {
                // 恢复连接后看到的是真实状态：原来那份还在，这一份仍然等用户核对。
                await File.WriteAllTextAsync(original.Source.FullPath, "test");
                Assert.Contains("它的文件还在原位置", Assert.Single((await Batch.ApproveAsync([draft])).Items).Message);
                draft = Assert.Single((await LoadAsync()).Drafts);
            }
            draft.Preview.Title = "同名作品（另一份）";
            Assert.Equal(1, (await Batch.ApproveAsync([draft])).Succeeded);
            Assert.Equal(2, await Database.RunAsync(db => db.Medias.CountAsync()));
        }
        finally
        {
            Directory.Delete(storage, recursive: true);
        }
    }

    private sealed class HungStorage(MediaDbContext db, Config config, TaskCompletionSource<SourceLocation> answer) : SourceService(db, config)
    {
        protected override SourceLocation ProbeLocation(string path) => answer.Task.GetAwaiter().GetResult();
    }

    [Fact]
    public async Task StorageThatNeverAnswers_CountsAsUnavailable()
    {
        var answer = new TaskCompletionSource<SourceLocation>();
        try
        {
            await Database.RunAsync(async db =>
            {
                var sources = new HungStorage(db, Root.GetRequiredService<Config>(), answer);
                Assert.Equal(SourceLocation.Unavailable, await sources.CheckLocationAsync("/nas/作品.mp3").WaitAsync(TimeSpan.FromSeconds(20)));
            });
        }
        finally
        {
            answer.SetResult(SourceLocation.Present);
        }
    }

    [Fact]
    public async Task DiscardAndRemove_UseIndependentChecksAndPreserveNewerCandidates()
    {
        var stale = await StageAsync("changed.mp3", "Before");
        var current = await StageAsync("removed.mp3", "Candidate");
        var another = await StageAsync("queued.mp3", "Candidate");
        var replacement = (await Pending.RunAsync(s => s.LoadDraftAsync(stale.Source.Id)))!;
        replacement.Preview.Title = "After";
        await Use<FilesService>().RunAsync(s => s.SavePendingAsync(replacement));
        var discarded = await Batch.DiscardAsync([stale, current, another]);
        Assert.Equal(2, discarded.Succeeded);
        Assert.False(discarded.Items[0].Success);
        Assert.Contains("已变更", discarded.Items[0].Message);

        var sources = (await LoadAsync()).Unidentified;
        var first = sources.Single(s => s.Id == current.Source.Id);
        var second = sources.Single(s => s.Id == another.Source.Id);
        await StageAsync("queued.mp3", "New");
        var queued = await Batch.QueueAsync([second, first]);
        Assert.False(queued.Items[0].Success);
        Assert.True(queued.Items[1].Success);
        Assert.Single(Root.GetRequiredService<TaskMetadataStore>().GetActiveTaskIds());
        var removed = await Batch.RemoveAsync([second, first]);
        Assert.Equal(1, removed.Succeeded);
        Assert.Equal(1, removed.Failed);
        Assert.True(File.Exists(first.FullPath));
        var inbox = await LoadAsync();
        Assert.Empty(inbox.Unidentified);
        Assert.Empty(inbox.Issues);
        Assert.Equal("After", Assert.Single(inbox.Drafts, d => d.Source.Id == replacement.Source.Id).Preview.Title);
        Assert.Equal(2, inbox.Drafts.Count);
    }

    [Theory]
    [InlineData("removed")]
    [InlineData("replaced")]
    [InlineData("unchanged")]
    public async Task QueuedIdentification_RechecksUnidentifiedStatusBeforeContactingTheSite(string change)
    {
        Root.GetRequiredService<Config>().Identification.AutoAddToDatabase = false;
        var source = Source("queued.mp3");
        await Use<SourceService>().RunAsync(s => s.AddMediaSourceAsync(source));
        Assert.Equal(1, (await Batch.QueueAsync([source])).Succeeded);
        var metadata = Root.GetRequiredService<TaskMetadataStore>();
        var id = Assert.Single(metadata.GetActiveTaskIds());
        if (change == "removed") await Batch.RemoveAsync([source]);
        if (change == "replaced") await StageAsync("queued.mp3", "Personal choice");

        await Root.GetRequiredService<UnifiedTaskService>().ExecuteTaskAsync(id, null);
        Assert.Empty(metadata.GetActiveTaskIds());
        Assert.Equal(change == "unchanged" ? 1 : 0, Website.Calls);
        var inbox = await LoadAsync();
        Assert.Empty(inbox.Issues);
        Assert.Empty(inbox.Unidentified);
        if (change == "removed") Assert.Empty(inbox.Drafts);
        else Assert.Equal(change == "replaced" ? "Personal choice" : "Online", Assert.Single(inbox.Drafts).Preview.Title);
        Assert.False(await Database.RunAsync(db => db.Medias.AnyAsync()));
    }

    [Fact]
    public async Task UnmatchedResponse_AfterRemovalCannotRecreateTheSource()
    {
        var source = Source("late-response.mp3");
        await Use<SourceService>().RunAsync(s => s.AddMediaSourceAsync(source));
        await Batch.QueueAsync([source]);
        var id = Assert.Single(Root.GetRequiredService<TaskMetadataStore>().GetActiveTaskIds());
        Website.RespondAsync = async (_, ct) =>
        {
            await Use<SourceService>().RunAsync(s => s.RemoveUnidentifiedAsync(source.Id, ct));
            return null;
        };
        await Root.GetRequiredService<UnifiedTaskService>().ExecuteTaskAsync(id, null);
        Assert.Equal(1, Website.Calls);
        Assert.False(await Database.RunAsync(db => db.MediaSources.AnyAsync()));
        Assert.True(File.Exists(source.FullPath));
    }

    [Fact]
    public async Task ExpirationAndApproval_CannotBothConsumeOneVersion()
    {
        await StageAsync("race.mp3", "Old");
        await Database.RunAsync(db => db.PendingIdentifications.ExecuteUpdateAsync(set =>
            set.SetProperty(p => p.IdentifiedAt, DateTime.UtcNow.AddYears(-1))));
        var draft = Assert.Single((await LoadAsync()).Drafts);
        var expire = Task.Run(() => Pending.RunAsync(s => s.CleanupExpiredAsync(7)));
        var approve = Task.Run(() => Batch.ApproveAsync([draft]));
        await Task.WhenAll(expire, approve);

        var expired = await expire;
        var approved = await approve;
        Assert.Equal(1, expired + approved.Succeeded);
        var inbox = await LoadAsync();
        Assert.Empty(inbox.Issues);
        Assert.Empty(inbox.Drafts);
        Assert.Equal(expired, inbox.Unidentified.Count);
        Assert.Equal(approved.Succeeded, await Database.RunAsync(db => db.Medias.CountAsync()));
    }

    [Fact]
    public async Task ZeroRetentionAndCancellation_LeaveOriginalDraftAvailable()
    {
        var item = await StageAsync("old.mp3", "Original");
        await Database.RunAsync(db => db.PendingIdentifications.ExecuteUpdateAsync(set =>
            set.SetProperty(p => p.IdentifiedAt, DateTime.UtcNow.AddYears(-1))));
        Assert.Equal(0, await Pending.RunAsync(s => s.CleanupExpiredAsync(0)));
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Batch.DiscardAsync([item], stop.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Pending.RunAsync(s => s.LoadInboxAsync(stop.Token)));
        Assert.Equal("Original", Assert.Single((await LoadAsync()).Drafts).Preview.Title);
    }
}
