using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Source;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>入库没有成、没能退回去的时候，用户在对话框里看到的要是真正的原因，照着做得下去：再点一次、关掉再打开、改选别的，都不能丢了他填的，也不能说成存好了。</summary>
public sealed partial class OneRecordTests
{
    private static WorkMetadata Linked(string title) => AudioWork(title, "1") with { Links = [new Uri("https://example.com/work/1")] };

    /// <summary>核对的对话框。桌面端关掉它之后列表不刷新，再打开的还是同一份草稿。</summary>
    private async Task<DraftReview> OpenDialogAsync(MediaDraft draft)
    {
        var review = new DraftReview(draft, Use<FilesService>(), Use<MediaService>(), Use<SourceService>());
        await review.CheckTitleAsync();
        return review;
    }

    private Task<bool> SubmitDialogAsync(DraftReview review) => review.ImportAsync(draft => Use<FilesService>().RunAsync(s => s.CommitAsync(draft)));

    /// <summary>库里原来的那一部叫 A，没有在监听的时候挪到了 <paramref name="to"/>，在那里又识别出来，标题一样。</summary>
    /// <param name="song">是专辑的时候，里面的一首叫什么。</param>
    private async Task<MediaDraft> OpenFormerWorkAsync(string how, string from, string to, string song = "")
    {
        Write(Path.Combine(from, song), "作品");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(Linked("A"));
        await IdentifyAsync(from, isImported: true);
        MoveFolder(from, to);
        return await OpenAsync(how, to);
    }

    /// <summary>正要写进去的那一下换成了另一首，退回去的时候数据库又正好占着。</summary>
    /// <param name="replaced">原来的挪到了哪里。</param>
    private void ReplaceAndLock(string song, Action<string>? replaced = null) => _beforeWriting = () =>
    {
        var away = ReplaceWithLookAlike(song);
        replaced?.Invoke(away);
        _beforeWriting = () => throw DatabaseIsLocked();
        return Task.CompletedTask;
    };

    /// <summary>
    /// 库里原来的那一部和识别出来的标题一样，原来的位置上已经没有了，对话框里显示着同名的说明，照样可以入库。没有成功是因为别的原因的，要说那个原因，不能总说“库里已有同名作品”，让用户去改标题。
    /// </summary>
    /// <param name="why">in use 是写进去的那一下正被占着，stuck 是换成了另一首、又没能放回去，gone 是文件又移走了，followed 是对话框开着的时候后台扫描过、记录已经自己跟到了这里。</param>
    [Theory]
    [InlineData("in use", "内容读不到了")]
    [InlineData("stuck", "没能放回去")]
    [InlineData("gone", "找不到要入库的文件")]
    [InlineData("followed", "请刷新后重试")]
    public async Task FormerWorkWithTheSameTitleThatCannotFollow_TellsWhy(string why, string expected)
    {
        if (!CanProve) return;
        if (why == "in use") Mount("reused name");
        var (place, busy) = (At("B.mp3"), default(FileStream));
        var review = await OpenDialogAsync(await OpenFormerWorkAsync("dialog", At("A.mp3"), place));
        Assert.True(review is { CanImport: true, Conflict.Title: "A", ConflictLocation: SourceLocation.Missing });
        if (why == "gone") File.Move(place, Folder + "-别处.mp3");
        else if (why == "stuck") ReplaceAndLock(place);
        else if (why == "in use") _beforeWriting = () => { busy = Hold(place); return Task.CompletedTask; };
        else await Use<UnnoticedRenames>().RunAsync(s => s.FollowAsync(Folder, _ => false, default));
        Assert.False(await SubmitDialogAsync(review));
        busy?.Dispose();
        Assert.Contains(expected, review.Error);
    }

    /// <summary>
    /// 对话框里改过标题再入库，没能退回去。照说明把原来的放了回来，再打开的时候标题是存下的那一个，再点一次就是入了库。又改过的要说没有存，照说明在那部作品里改好了的，再点一次也是入了库。
    /// </summary>
    [Theory]
    [InlineData("reopened")]
    [InlineData("edited there")]
    [InlineData("followed, reopened")]
    public async Task UnsettledImport_IsDoneOnceTheOriginalIsBack(string what)
    {
        if (!CanProve) return;
        var (isMoved, away) = (what.StartsWith("followed"), "");
        var song = isMoved ? At("B.mp3") : Write(At("A.mp3"), "作品");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = isMoved ? await OpenFormerWorkAsync("list", At("A.mp3"), song) : await OpenAsync("list", song);
        if (isMoved) await Use<MediaDbContext>().RunAsync(db => db.Medias.ExecuteUpdateAsync(set => set.SetProperty(m => m.Title, "库里的标题")));
        var review = await OpenDialogAsync(draft);
        if (what == "reopened") review.Title = "我起的名字";
        ReplaceAndLock(song, original => away = original);
        Assert.False(await SubmitDialogAsync(review));
        Assert.Contains("请打开这部作品核对文件", review.Error);
        File.Move(away, song, overwrite: true);
        if (what != "edited there") review = await OpenDialogAsync(draft);
        else
        {
            review.Title = "改正了的标题";
            for (var tries = 0; tries < 2; tries++)
            {
                Assert.False(await SubmitDialogAsync(review));
                Assert.Contains("请打开这部作品再改", review.Error);
            }
            await Use<MediaDbContext>().RunAsync(db => db.Medias.ExecuteUpdateAsync(set => set.SetProperty(m => m.Title, "改正了的标题")));
        }
        Assert.Equal(what switch { "reopened" => "我起的名字", "edited there" => "改正了的标题", _ => "库里的标题" }, review.Title);
        Assert.True(await SubmitDialogAsync(review), review.Error);
        Assert.Equal([$"{Path.GetFileName(song)} = {review.Title}"], await RowsAsync());
    }

    /// <summary>没能退回去的已经在库里。关掉对话框再打开、又检查一次同名作品，查到的就是它自己，不能说库里已有另一份、按钮点不了：那样既不能接着退，原来的放回来了也没有办法完成。</summary>
    /// <param name="isMoved">是库里原来的那一部跟了过来。</param>
    [Theory]
    [InlineData(false, "reopened")]
    [InlineData(true, "reopened")]
    [InlineData(true, "checked again")]
    public async Task UnsettledImport_DoesNotConflictWithItself(bool isMoved, string what)
    {
        if (!CanProve) return;
        var (song, away) = (isMoved ? At("B.mp3") : Write(At("A.mp3"), "作品"), "");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = isMoved ? await OpenFormerWorkAsync("list", At("A.mp3"), song) : await OpenAsync("list", song);
        var review = await OpenDialogAsync(draft);
        ReplaceAndLock(song, original => away = original);
        Assert.False(await SubmitDialogAsync(review));
        File.Move(away, song, overwrite: true);
        if (what == "reopened") review = await OpenDialogAsync(draft);
        else await review.CheckTitleAsync();
        Assert.True(review is { CanImport: true, Conflict: null });
        Assert.True(await SubmitDialogAsync(review), review.Error);
        Assert.Equal([$"{Path.GetFileName(song)} = A"], await RowsAsync());
    }

    /// <summary>没能退回去的时候在同一个对话框里改选另一部：要退回去的是刚才那一份，先说明，退回去了再选。不能就这样换掉，再点一次就说成功了，换上来的那一首却没有核对过。</summary>
    [Fact]
    public async Task UnsettledImport_IsTakenBackBeforeAnotherWorkIsChosen()
    {
        if (!CanProve) return;
        var song = Write(At("A.mp3"), "作品");
        Website.RespondAsync = (query, _) => Task.FromResult<WorkMetadata?>(query.ExternalId == "2" ? AudioWork("第二部", "2") : AudioWork("A", "1"));
        var review = await OpenDialogAsync(await OpenAsync("list", song));
        ReplaceAndLock(song);
        Assert.False(await SubmitDialogAsync(review));
        var other = new WorkCandidate("Test", "2", "第二部", null, 1);
        await review.ChooseAsync(other);
        Assert.Contains("还没能退回来", review.Error);
        Assert.Equal("A", review.Work.Title);
        Assert.False(await SubmitDialogAsync(review));
        Assert.Contains("换成了另一个，没有入库", review.Error);
        await review.ChooseAsync(other);
        Assert.Equal((null, "第二部"), (review.Error, review.Work.Title));
        Assert.Equal(0, await CountMediasAsync());
    }

    /// <summary>
    /// 用户自己填好的候选，又照站点识别了一次，在对话框里点了入库，没有成：写之前就看出换过的，他填的一直都在。写进去之后才退回来的也要照原样放回去，这一次的还在对话框里，关掉也不会丢了他填的。
    /// 从列表里打开的就是他填的那一份，改过的标题和它一起留着。后台自动识别的没有什么可丢，换成用户这一次选的。
    /// </summary>
    /// <param name="when">before 是写之前就换掉了，writing 是写的那一下，in use 是写的那一下别的程序占着，followed 是同时库里原来的那一部跟了过来，又放了回去。</param>
    /// <param name="kind">filled in 是他自己填的，stored 是从列表里打开的那一份，automatic 是后台识别的。</param>
    [Theory]
    [InlineData("before", "filled in")]
    [InlineData("writing", "filled in")]
    [InlineData("in use", "filled in")]
    [InlineData("followed", "filled in")]
    [InlineData("writing", "stored")]
    [InlineData("writing", "automatic")]
    [InlineData("in use", "stored")]
    public async Task CandidateUsedByAnImportThatIsTakenBack_IsPutBack(string when, string kind)
    {
        if (when == "in use") Mount("none");
        else if (!CanProve) return;
        var (song, busy) = (when == "followed" ? At("B.mp3") : Write(At("A.mp3"), "作品"), default(FileStream));
        if (when == "followed") await OpenFormerWorkAsync("form", At("A.mp3"), song);
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(Linked("自动猜的"));
        if (kind == "automatic") await IdentifyAsync(song, isScan: true);
        else await Use<FilesService>().RunAsync(async s => await s.SavePendingAsync((await s.BeginManualAddAsync(song)).CreateDraft("我填的", TopCategory.Audio, summary: "写了很久")));
        var (before, stored, moment) = (await ReadRowAsync(song), await LoadAsync(song), Root.GetRequiredService<SourceDiscovery>().Tick());
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(Linked("A"));
        var review = await OpenDialogAsync(kind == "stored" ? await LoadAsync(song) : await OpenAsync("dialog", song));
        if (kind == "stored") review.Title = "改过的标题";
        if (when == "before") ReplaceWithLookAlike(song);
        else _beforeWriting = () =>
        {
            if (when == "in use") busy = Hold(song);
            else ReplaceWithLookAlike(song);
            return Task.CompletedTask;
        };
        Assert.False(await SubmitDialogAsync(review));
        busy?.Dispose();
        Assert.Contains("没有入库", review.Error);
        var after = await LoadAsync(song);
        Assert.Equal((kind switch { "stored" => "改过的标题", "automatic" => "A", _ => "我填的" }, kind == "automatic" ? "" : "写了很久"), (after.Preview.Title, after.Preview.Summary));
        if (kind == "filled in")
        {
            Assert.Equal(before.Candidate, (await ReadRowAsync(song)).Candidate);
            if (when != "followed") Assert.True(stored.IsSameVersion(after)); // 别的窗口里打开着的还是它。跟过来的那时候让开过，编号变了
            Assert.False(Root.GetRequiredService<SourceDiscovery>().IsSavedSince(after.Source.Id, moment)); // 不算又填过一次
        }
        if (when != "in use") return;
        Assert.True(await SubmitDialogAsync(review), review.Error); // 这一次的还在对话框里，读得了就能入库
        Assert.Equal([$"A.mp3 = {review.Title}"], await RowsAsync());
    }

    /// <summary>
    /// 入库没有成、退回成了候选，再打开同一份草稿，标题要和存下的一样：第一次没能退回去、再点一次才退回来的，是候选自己的，不是库里那一部的；对话框里改过标题、写进去之后才退回来的，是改过的那一个。
    /// </summary>
    [Theory]
    [InlineData("on the second click")]
    [InlineData("with another title")]
    public async Task CandidateThatIsTakenBack_IsShownAsItIsStored(string how)
    {
        if (!CanProve) return;
        var place = At("B.mp3");
        var draft = await OpenFormerWorkAsync("list", At("A.mp3"), place);
        await Use<MediaDbContext>().RunAsync(db => db.Medias.ExecuteUpdateAsync(set => set.SetProperty(m => m.Title, "库里的标题")));
        var review = await OpenDialogAsync(draft);
        if (how == "on the second click")
        {
            ReplaceAndLock(place);
            Assert.False(await SubmitDialogAsync(review));
            Assert.Contains("没能放回去", review.Error);
        }
        else
        {
            review.Title = "改过的标题";
            _beforeWriting = () => { ReplaceWithLookAlike(place); return Task.CompletedTask; };
        }
        Assert.False(await SubmitDialogAsync(review));
        Assert.Contains("换成了另一个，没有入库", review.Error);
        var stored = (await LoadAsync(place)).Preview.Title;
        Assert.Equal(how == "on the second click" ? "A" : "改过的标题", stored);
        Assert.Equal(["A.mp3 = 库里的标题", $"B.mp3 = {stored}"], await RowsAsync());
        review = await OpenDialogAsync(draft);
        Assert.Equal((stored, null), (review.Title, review.Conflict));
    }

    /// <summary>用户对自己填好的那一个又点了识别，要直接入库，结果本来就是要换掉它的。写进去的那一下换成了另一首、退了回来，留下的候选是这一次的结果。</summary>
    [Fact]
    public async Task CandidateIdentifiedAgainByTheUser_IsReplacedEvenIfTheImportIsTakenBack()
    {
        if (!CanProve) return;
        var song = Write(At("A.mp3"), "作品");
        await Use<FilesService>().RunAsync(async s => await s.SavePendingAsync((await s.BeginManualAddAsync(song)).CreateDraft("我填的", TopCategory.Audio)));
        Website.RespondAsync = (_, _) =>
        {
            _beforeWriting = () => { ReplaceWithLookAlike(song); return Task.CompletedTask; };
            return Task.FromResult<WorkMetadata?>(AudioWork("用户选的", "1"));
        };
        var task = await SubmitAsync(song, options: PickNumber(isImported: true));
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal(["A.mp3 = 用户选的"], await RowsAsync());
        Assert.Equal(0, await CountMediasAsync());
    }

    /// <summary>
    /// 库里原来的那一张跟了过来，这里又换成了另一张，没能放回去。用户把原来的改回了原来的名字，后台把记录对了回去。再点一次，这里的候选要重新登记，给它选过的播放器也还在，不能说一句“请刷新后重试”，刷新之后却哪里都找不到。
    /// </summary>
    [Theory]
    [InlineData("dialog")]
    [InlineData("list")]
    public async Task FormerWorkThatWentBackBeforeTheRetry_LeavesTheCandidateHere(string how)
    {
        if (!CanProve) return;
        var (home, place, away, player) = (At("A"), At("B"), Folder + "-别处", Write(Folder + "-播放器.exe", "播放器"));
        Write(At("A", "01.mp3"), "作品");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(Linked("A"));
        await IdentifyAsync(home, isImported: true);
        MoveFolder(home, place);
        var draft = await OpenAsync(how, place);
        if (how == "list") await ChooseAsync(draft.Source.Id, player);
        _beforeWriting = () =>
        {
            MoveFolder(place, away);
            Write(At("B", "01.mp3"), "换上来的另一张");
            _beforeWriting = () => throw DatabaseIsLocked();
            return Task.CompletedTask;
        };
        Assert.Contains("没能放回去", await CommitAsync(draft, how));
        MoveFolder(away, home);
        await Use<UnnoticedRenames>().RunAsync(s => s.FollowAsync(Folder, _ => false, default));
        Assert.Equal(["A = A"], await RowsAsync());
        Assert.Contains("没有入库", await CommitAsync(draft, how));
        Assert.Equal(["A = A", "B = A"], await RowsAsync());
        Assert.Equal(how == "list" ? player : null, await Use<MediaDbContext>().RunAsync(db => db.MediaSources.Where(s => s.FullPath == place).Select(s => s.EntryFilePath).SingleAsync()));
    }

    /// <summary>同上，再点一次之前后台已经给换上来的那一张登记好了，这一份没有地方可放。已经不在库里了，没有什么要接着退的，不能还说要先再点一次“入库”才能改选。</summary>
    [Fact]
    public async Task FormerWorkThatWentBackBeforeTheRetry_DoesNotLeaveTheDialogStuck()
    {
        if (!CanProve) return;
        var (home, place, away) = (At("A"), At("B"), Folder + "-别处");
        var review = await OpenDialogAsync(await OpenFormerWorkAsync("list", home, place, "01.mp3"));
        _beforeWriting = () =>
        {
            MoveFolder(place, away);
            Write(At("B", "01.mp3"), "换上来的另一张");
            _beforeWriting = () => throw DatabaseIsLocked();
            return Task.CompletedTask;
        };
        Assert.False(await SubmitDialogAsync(review));
        MoveFolder(away, home);
        await Use<UnnoticedRenames>().RunAsync(s => s.FollowAsync(Folder, _ => false, default));
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("第二部", "2"));
        await IdentifyAsync(place, isScan: true);
        Assert.False(await SubmitDialogAsync(review));
        Assert.Contains("已经另外登记了，没有入库", review.Error);
        await review.ChooseAsync(new WorkCandidate("Test", "2", "第二部", null, 1));
        Assert.Contains("请刷新后重试", review.Error);
        Assert.False(await SubmitDialogAsync(review));
        Assert.Contains("请刷新后重试", review.Error);
        Assert.Equal(["A = A", "B = 第二部"], await RowsAsync());
    }
}
