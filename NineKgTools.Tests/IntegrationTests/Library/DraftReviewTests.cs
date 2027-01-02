using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Source;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>核对过程的状态：改选失败时原来的预览还在，入库被挡住时说得清原因，也能接着处理。</summary>
public class DraftReviewTests : LibraryFixture
{
    private ScopedOperation<T> Use<T>() where T : notnull => Root.GetRequiredService<ScopedOperation<T>>();
    private Task CommitAsync(MediaDraft draft) => Use<FilesService>().RunAsync(s => s.CommitAsync(draft));

    private Task<DraftReview> OpenAsync() => OpenAsync(Source("作品.mp3").FullPath);

    private async Task<DraftReview> OpenAsync(string path)
    {
        var match = Assert.IsType<IdentificationOutcome.Matched>(await Use<FilesService>().RunAsync(s => s.IdentifyAsync(path)));
        var review = new DraftReview(match.Draft, Use<FilesService>(), Use<MediaService>(), Use<SourceService>());
        await review.CheckTitleAsync();
        return review;
    }

    private void Respond(params string[] titles) => Website.RespondAsync = (query, _) => query.ExternalId switch
    {
        null => Task.FromResult<WorkMetadata?>(AudioWork(titles[0], "1")),
        "坏" => throw new HttpRequestException("no route"),
        var id => Task.FromResult(int.Parse(id) <= titles.Length ? AudioWork(titles[int.Parse(id) - 1], id) : null)
    };

    private static WorkCandidate Candidate(string id) => new("Test", id, $"编号 {id}", null, 1);

    [Fact]
    public async Task FailedChoice_KeepsTheCurrentWork_AndASuccessfulOneIsAddedToTheList()
    {
        Respond("第一部", "第二部");
        var review = await OpenAsync();
        var changes = 0;
        review.Changed += () => changes++;
        foreach (var id in new[] { "3", "坏" })
        {
            await review.ChooseAsync(Candidate(id));
            Assert.NotNull(review.Error);
            Assert.Equal(("第一部", "第一部", false), (review.Work.Title, review.Title, review.IsBusy));
        }
        Assert.Contains("连不上 Test", review.Error);

        await review.ChooseAsync(Candidate("2"));
        Assert.Null(review.Error);
        Assert.Equal(("第二部", "第二部", "2"), (review.Work.Title, review.Title, review.Selected!.Id));
        // 按编号找到的，读到资料后换成真正的标题。
        Assert.Equal("第二部", Assert.Single(review.Candidates).Title);
        Assert.True(changes > 0);
        Assert.True(await review.ImportAsync(CommitAsync));
    }

    /// <summary>存储断开的时候照样可以改选别的作品，说的还是打开的时候看到的那个文件夹。接上之后就能入库，不能因为那时看不到就当成了文件。</summary>
    [Fact]
    public async Task WorkChosenWhileTheFolderIsAway_CanStillBeImported()
    {
        Respond("第一部", "第二部");
        var folder = Directory.CreateDirectory(Path.Combine(Folder, "专辑")).FullName;
        File.WriteAllText(Path.Combine(folder, "01.mp3"), "作品");
        var review = await OpenAsync(folder);
        Directory.Move(folder, folder + "-断开了");
        await review.ChooseAsync(Candidate("2"));
        Assert.Equal((null, "第二部"), (review.Error, review.Title));
        Assert.False(await review.ImportAsync(CommitAsync));
        Directory.Move(folder + "-断开了", folder);
        Assert.True(await review.ImportAsync(CommitAsync), review.Error);
    }

    /// <summary>已经入了库的草稿又提交一次，和存下的一样就是它，又改过的没有存，每次都要说明。退回了待入库的不算存过，改了什么都照常再入库。</summary>
    [Fact]
    public async Task DraftCommittedAgain_IsOnlyDoneWhenNothingWasChangedSince()
    {
        Respond("第一部");
        var draft = (await OpenAsync()).Draft;
        await CommitAsync(draft);
        await CommitAsync(draft);
        var summary = draft.Preview.Summary;
        draft.Preview.Summary = "后来写的简介";
        for (var tries = 0; tries < 2; tries++) Assert.Contains("后来又改过的没有存", (await Assert.ThrowsAsync<MediaConflictException>(() => CommitAsync(draft))).Message);
        draft.Preview.Summary = summary;
        await CommitAsync(draft);
        Assert.Equal((1, summary), await Use<MediaDbContext>().RunAsync(async db => (await db.Medias.CountAsync(), (await db.Medias.SingleAsync()).Summary)));

        draft.Return(draft.Source, seen: null);
        draft.Preview.Summary = "后来写的简介";
        draft.EnsureSaved(null);
    }

    [Fact]
    public async Task SameTitleAppearingWhileReviewing_IsShownInsteadOfAPlainError()
    {
        Respond("同名");
        var review = await OpenAsync();
        Assert.Null(review.Conflict);
        await SaveAsync(Audio("先入库的.mp3", "同名"));
        Assert.False(await review.ImportAsync(CommitAsync));
        Assert.Equal(("同名", SourceLocation.Present, false), (review.Conflict!.Title, review.ConflictLocation, review.CanImport));
        Assert.Contains("请看下面的说明", review.Error);

        review.Title = " 同名（另一份） ";
        Assert.True(review.CanImport);
        Assert.True(await review.ImportAsync(CommitAsync));
        Assert.Equal(["同名", "同名（另一份）"], await Use<MediaDbContext>().RunAsync(db => db.Medias.Select(m => m.Title).OrderBy(t => t).ToArrayAsync()));
    }

    [Fact]
    public async Task SameFileOnAnUnreachableStorage_IsOnlySavedAgainAfterTheTitleChanges()
    {
        // 库里那一部改过名字，文件从断开的存储上移了过来。用户在核对窗口里先起了个名字，被拒绝之后连着点。
        var work = AudioWork("站点上的名字", "1") with { Links = [new("https://works.example/item/1")] };
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(work);
        var storage = Directory.CreateDirectory(Folder + "-offline").FullName;
        Root.GetRequiredService<Config>().Source.WatchFolders.Add(storage);
        var original = Audio("unused.mp3", "我起的名字");
        await File.WriteAllTextAsync(Path.Combine(storage, "作品.mp3"), "test");
        (original.Source, original.Links) = (new MediaSource(Path.Combine(storage, "作品.mp3")), [new("https://works.example/item/1")]);
        await SaveAsync(original);
        File.Move(original.Source.FullPath, Path.Combine(Folder, "作品.mp3"));

        var found = Assert.IsType<IdentificationOutcome.Matched>(await Use<FilesService>().RunAsync(s => s.IdentifyAsync(Path.Combine(Folder, "作品.mp3"))));
        var review = new DraftReview(found.Draft, Use<FilesService>(), Use<MediaService>(), Use<SourceService>()) { Title = "先起的名字" };
        for (var i = 0; i < 3; i++)
        {
            Assert.False(await review.ImportAsync(CommitAsync));
            Assert.Contains("登记的就是这个文件，但原位置暂不可访问", review.Error);
        }
        Assert.Equal(["我起的名字"], await Use<MediaDbContext>().RunAsync(db => db.Medias.Select(m => m.Title).ToArrayAsync()));
        review.Title = "另存的一份";
        Assert.True(await review.ImportAsync(CommitAsync));
        Assert.Equal(["另存的一份", "我起的名字"], await Use<MediaDbContext>().RunAsync(db => db.Medias.Select(m => m.Title).OrderBy(t => t).ToArrayAsync()));
    }

    [Fact]
    public async Task AlreadyImportedSource_OnlyFillsBlanksAndSkipsTheTitleCheck()
    {
        Respond("作品");
        Assert.True(await (await OpenAsync()).ImportAsync(CommitAsync));
        var again = await Use<FilesService>().RunAsync(s => s.IdentifyForPreviewAsync(Path.Combine(Folder, "作品.mp3"), IdentificationOptions.CreateManual("Test", "1")));
        var review = new DraftReview(again.Draft!, Use<FilesService>(), Use<MediaService>(), Use<SourceService>());
        await review.CheckTitleAsync();
        Assert.True(review.IsRefresh);
        Assert.Null(review.Conflict);
        Assert.Contains("只补空缺", review.Draft.RefreshNotice);
        Assert.True(review.CanImport);
        review.Title = " ";
        Assert.False(review.CanImport);
        Assert.False(await review.ImportAsync(_ => throw new InvalidOperationException("不应该写入")));
    }

    [Fact]
    public async Task UnexpectedFailure_DoesNotShowTechnicalDetailsAndCanBeRetried()
    {
        Respond("作品");
        var review = await OpenAsync();
        review.Title = "新标题";
        Assert.False(await review.ImportAsync(_ => throw new IOException("/内部/路径 is locked")));
        Assert.Equal("没有入库成功，请稍后重试。", review.Error);
        Assert.Equal(("作品", "新标题", true), (review.Work.Title, review.Title, review.CanImport));
        Assert.True(await review.ImportAsync(CommitAsync));
    }
}
