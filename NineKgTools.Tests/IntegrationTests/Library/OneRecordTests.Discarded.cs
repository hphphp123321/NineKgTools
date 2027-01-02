using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Source;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>识别期间用户移除、丢弃了的，结果不能又写回来，见 <see cref="SourceService.EnsureNotDismissed(Core.Models.Media.Source.MediaSource, bool)"/>。</summary>
public sealed partial class OneRecordTests
{
    private Task<int> CountMediasAsync() => Use<MediaDbContext>().RunAsync(db => db.Medias.CountAsync());

    /// <summary>只丢弃候选，来源留在待识别列表里。</summary>
    private async Task DiscardAsync(string path)
    {
        var id = await Use<MediaDbContext>().RunAsync(db => db.MediaSources.Where(s => s.FullPath == path).Select(s => s.Id).SingleAsync());
        await Use<PendingIdentificationService>().RunAsync(async s => { await s.DiscardAsync((await s.LoadDraftAsync(id))!); return true; });
    }

    /// <summary>问完了站点、看过没有移除，正等着写进去的时候，后台也识别了同一个，用户又丢弃了那个候选，来源留在待识别列表里。旧任务的结果不能写回来，也不能说存好了。</summary>
    /// <param name="isKnown">本来就在待识别列表里。</param>
    [Theory]
    [InlineData("matched", false)]
    [InlineData("matched", true)]
    [InlineData("imported", false)]
    [InlineData("imported", true)]
    public async Task CandidateDiscardedRightBeforeWriting_DoesNotComeBack(string answer, bool isKnown)
    {
        Write(At("A.mp3"), "作品");
        Website.RespondAsync = (_, _) => throw new TimeoutException();
        if (isKnown) await IdentifyAsync(At("A.mp3"), isScan: true);
        var (isElsewhere, id) = (false, 0);
        Website.RespondAsync = (_, _) =>
        {
            if (isElsewhere) return Task.FromResult(Answer("matched", "自动猜的"));
            _beforeWriting = async () =>
            {
                isElsewhere = true;
                await IdentifyAsync(At("A.mp3"), isScan: true);
                Assert.Equal(["A.mp3 = 自动猜的"], await RowsAsync());
                id = (await ReadRowAsync(At("A.mp3"))).Id;
                await DiscardAsync(At("A.mp3"));
            };
            return Task.FromResult(Answer("matched"));
        };
        var task = await SubmitAsync(At("A.mp3"), isImported: answer == "imported");
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Null(_beforeWriting);
        Assert.Equal(["A.mp3 = "], await RowsAsync());
        Assert.Equal((id, null), await ReadRowAsync(At("A.mp3")) is var row ? (row.Id, row.Pending) : default);
        Assert.Equal(0, await CountMediasAsync());
        Assert.False(Runner.GetExecutionHistory().Single(item => item.TaskId == task).Success);
    }

    /// <summary>同上，正要写进去的时候改了名，用户在新的名字上填好了，又只丢弃了候选。留下的还是他那一条。</summary>
    /// <param name="when">什么时候填的、丢弃的：before 是写进去之前，following 是写进去之后、正要跟到新的名字上。aligned 也是那时，监视、扫描又把旧任务写的那一条对到了新的名字上，用户那一条已经让开了。</param>
    [Theory]
    [InlineData("before", "matched", false)]
    [InlineData("before", "matched", true)]
    [InlineData("before", "imported", false)]
    [InlineData("before", "imported", true)]
    [InlineData("before", "unmatched", false)]
    [InlineData("before", "matched", false, "none")]
    [InlineData("before", "imported", true, "none")]
    [InlineData("following", "matched", false)]
    [InlineData("following", "imported", true)]
    [InlineData("following", "matched", false, "none")]
    [InlineData("aligned", "matched", false)]
    [InlineData("aligned", "matched", true)]
    [InlineData("aligned", "imported", false)]
    public async Task CandidateDiscardedUnderTheNewName_DoesNotComeBack(string when, string answer, bool isScan, string identities = "")
    {
        if (when == "aligned" && !CanProve) return;
        if (identities.Length > 0) Mount(identities);
        Write(At("A.mp3"), "作品");
        var id = 0;
        Website.RespondAsync = (_, _) =>
        {
            _beforeWriting = async () =>
            {
                MoveFolder(At("A.mp3"), At("B.mp3"));
                if (when == "before") await FillAndDiscardAsync();
                else _beforeWriting = FillAndDiscardAsync;
            };
            return Task.FromResult(Answer(answer));
        };
        var task = await SubmitAsync(At("A.mp3"), isScan, answer == "imported");
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Null(_beforeWriting);
        Assert.Equal(["B.mp3 = "], await RowsAsync());
        var row = await ReadRowAsync(At("B.mp3"));
        Assert.Null(row.Pending);
        if (when != "aligned") Assert.Equal(id, row.Id);
        Assert.Equal(0, await CountMediasAsync());
        if (!isScan) Assert.False(Runner.GetExecutionHistory().Single(item => item.TaskId == task).Success);

        async Task FillAndDiscardAsync()
        {
            await StageAsync(At("B.mp3"), "用户自己填的");
            id = (await ReadRowAsync(At("B.mp3"))).Id;
            await DiscardAsync(At("B.mp3"));
            if (when == "aligned") await Monitor.AlignAsync(Folder, again: true, default);
        }
    }

    /// <summary>
    /// 同上，来源选过播放器的，原来就有他填的候选的，不能整条撤掉。这次的结果照样不能写回来，也不能说成功了，他选的都还在。直接入了库的，只撤掉这次新建的那一部。
    /// </summary>
    /// <param name="isWritten">写进去之后、正要跟到新的名字上时才丢弃的，来源跟到新的名字上，他在那里留下的那一条让开。写进去之前丢弃的根本不写，他原来填的也还在。</param>
    [Theory]
    [InlineData("player", false, true)]
    [InlineData("player", true, true)]
    [InlineData("player", true, false)]
    [InlineData("candidate", false, true)]
    [InlineData("candidate", true, true)]
    [InlineData("candidate", true, false)]
    public async Task CandidateDiscardedUnderTheNewName_DoesNotComeBackWhateverTheSourceHad(string had, bool isImported, bool isWritten)
    {
        if (!isWritten && !CanProve) return;
        Write(At("A.mp3"), "作品");
        await IdentifyAsync(At("A.mp3"));
        var player = Write(Folder + "-播放器.exe", "播放器");
        if (had == "player") await ChooseAsync(1, player);
        else await StageAsync(At("A.mp3"), "原来填的");
        Website.RespondAsync = (_, _) =>
        {
            _beforeWriting = async () =>
            {
                MoveFolder(At("A.mp3"), At("B.mp3"));
                if (isWritten) _beforeWriting = FillAndDiscardAsync;
                else await FillAndDiscardAsync();
            };
            return Task.FromResult(Answer("matched"));
        };
        var before = await ReadChoiceAsync();
        var task = await SubmitAsync(At("A.mp3"), isImported: isImported);
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Null(_beforeWriting);
        Assert.Equal(isWritten ? ["B.mp3 = "] : [had == "candidate" ? "A.mp3 = 原来填的" : "A.mp3 = ", "B.mp3 = "], await RowsAsync());
        Assert.False(IsSuccessful(task));
        Assert.Equal(0, await CountMediasAsync());
        if (had == "player") Assert.Equal(before, await ReadChoiceAsync());
        if (had == "player") Assert.Equal((player, true), (before.Entry, before.EntryKey != null));

        async Task FillAndDiscardAsync()
        {
            await StageAsync(At("B.mp3"), "用户自己填的");
            await DiscardAsync(At("B.mp3"));
        }

        Task<(string? Entry, string? EntryKey)> ReadChoiceAsync() => Use<MediaDbContext>().RunAsync(async db =>
            await db.MediaSources.AsNoTracking().SingleAsync(s => s.Id == 1) is var source ? (source.EntryFilePath, source.EntryFileKey) : default);
    }

    /// <summary>同上，库里原来就有的那一部，只是挪了地方、跟了过来。撤回的只能是这次新建的，它要留着，跟到新的名字上。</summary>
    [Fact]
    public async Task CandidateDiscardedUnderTheNewName_DoesNotRemoveTheWorkThatWasAlreadyInTheLibrary()
    {
        if (!CanProve) return;
        var before = Write(Path.Combine(Folder + "-原来的", "O.mp3"), "作品");
        Write(Path.Combine(Folder + "-原来的", "说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("作品", "1") with { Links = [new Uri("https://example.invalid/works/1")] });
        await IdentifyAsync(before, isImported: true);
        MoveFolder(before, At("A.mp3"));
        var task = await SubmitAsync(At("A.mp3"), isImported: true);
        _beforeWriting = async () =>
        {
            MoveFolder(At("A.mp3"), At("B.mp3"));
            await StageAsync(At("B.mp3"), "用户自己填的");
            await DiscardAsync(At("B.mp3"));
        };
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Null(_beforeWriting);
        Assert.Equal(["B.mp3 = 作品"], await RowsAsync());
        Assert.Equal((1, 1), (await CountMediasAsync(), (await ReadRowAsync(At("B.mp3"))).Id));
    }

    /// <summary>
    /// 用户在新的名字上丢弃过候选，来源又跟到了别的名字上，文件再改回来。撤回这次的结果时，那一条还在列表里，不能另外再加一条。
    /// </summary>
    /// <param name="isFilledIn">正要撤回的那一下，用户又照这个名字填好了。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiscardedSourceThatFollowedElsewhere_IsNotRegisteredAgain(bool isFilledIn)
    {
        if (!CanProve) return; // 没有收到通知的，要能证明是同一个，记录才会跟过去
        Write(At("A.mp3"), "作品");
        Website.RespondAsync = (_, _) =>
        {
            _beforeWriting = () =>
            {
                MoveFolder(At("A.mp3"), At("B.mp3"));
                _beforeWriting = async () => // 已经写进去了，正要跟过去
                {
                    await StageAsync(At("B.mp3"), "用户自己填的");
                    await DiscardAsync(At("B.mp3"));
                    await RenameAndFollowAsync(At("B.mp3"), At("C.mp3"));
                    MoveFolder(At("C.mp3"), At("B.mp3"));
                    if (isFilledIn) _beforeWriting = () => StageAsync(At("B.mp3"), "用户又填了一次");
                };
                return Task.CompletedTask;
            };
            return Task.FromResult(Answer("matched"));
        };
        await IdentifyAsync(At("A.mp3"));
        Assert.Null(_beforeWriting);
        Assert.Equal(isFilledIn ? ["B.mp3 = 用户又填了一次", "C.mp3 = "] : ["C.mp3 = "], await RowsAsync());
    }

    /// <summary>丢弃之后才改的名，结果也不能照新的名字又写回来：丢弃的时候叫的是这次识别用过的名字。</summary>
    /// <param name="when">asking 是问站点的时候丢弃的，again 是照新的名字又问一遍的时候，writing 是照新的名字正要写进去的时候。</param>
    /// <param name="identities">none 是存储不提供标识，登记的那一条不会自己跟到新的名字上。</param>
    /// <param name="isScan">是后台自己识别的。</param>
    /// <param name="isRemoved">连来源一起移除的，不只是丢弃候选。</param>
    [Theory]
    [InlineData("asking", false, "")]
    [InlineData("asking", true, "")]
    [InlineData("asking", false, "none")]
    [InlineData("again", false, "none")]
    [InlineData("writing", false, "none")]
    [InlineData("asking", false, "", true)]
    [InlineData("again", false, "none", true)]
    [InlineData("writing", false, "none", true)]
    [InlineData("asking", false, "none", false, true)]
    [InlineData("again", false, "none", false, true)]
    [InlineData("again", false, "none", true, true)]
    [InlineData("writing", false, "none", false, true)]
    public async Task CandidateDiscardedUnderTheOldName_DoesNotComeBackUnderTheNewOne(string when, bool isKnown, string identities, bool isScan = false, bool isRemoved = false)
    {
        if (identities.Length > 0) Mount(identities);
        else if (!CanProve) return;
        Write(At("A.mp3"), "作品");
        Website.RespondAsync = (_, _) => throw new TimeoutException();
        if (isKnown) await IdentifyAsync(At("A.mp3"), isScan: true);
        Website.RespondAsync = async (_, _) =>
        {
            if (!File.Exists(At("A.mp3")))
            {
                if (when == "writing") _beforeWriting = DismissAsync;
                if (when == "again") await DismissAsync();
                return Answer("matched");
            }
            await StageAsync(At("A.mp3"), "用户自己填的");
            if (when == "asking") await DismissAsync();
            MoveFolder(At("A.mp3"), At("B.mp3"));
            return Answer("matched");
        };
        var task = isScan ? await SubmitDiscoveredAsync(At("A.mp3")) : await SubmitAsync(At("A.mp3"));
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Null(_beforeWriting);
        Assert.Equal(isRemoved ? [] : [identities.Length > 0 ? "A.mp3 = " : "B.mp3 = "], await RowsAsync());
        Assert.False(IsSuccessful(task));

        Task DismissAsync() => isRemoved ? RemoveAsync(At("A.mp3")) : DiscardAsync(At("A.mp3"));
    }

    /// <summary>识别期间挪到了别的文件夹，在那里登记过、又移除或者丢弃了。原来的位置上已经没有它了，结果不能还留在那里。</summary>
    /// <param name="when">asking 是问站点的时候，writing 是正要写进去的时候。</param>
    /// <param name="identities">none 是存储不提供标识，看内容是不是一样。</param>
    /// <param name="hadCandidate">原来的位置上有他以前填的候选。这次的结果不要了，那一条还在。</param>
    [Theory]
    [InlineData("asking", "", false)]
    [InlineData("asking", "", true)]
    [InlineData("asking", "none", false)]
    [InlineData("asking", "none", true)]
    [InlineData("asking", "none", false, true)]
    [InlineData("writing", "", false)]
    [InlineData("writing", "", true)]
    [InlineData("writing", "none", false)]
    [InlineData("writing", "none", true)]
    public async Task CandidateDiscardedInAnotherFolder_DoesNotStayAtTheOldPlace(string when, string identities, bool isRemoved, bool hadCandidate = false)
    {
        if (identities.Length > 0) Mount(identities);
        else if (!CanProve) return;
        var (song, moved) = (Write(At("A.mp3"), "作品"), At("子", "B.mp3"));
        Write(At("说明.txt"), "这里还有别的");
        Write(At("子", "说明.txt"), "这里也有别的");
        if (hadCandidate) await StageAsync(song, "以前填的");
        Website.RespondAsync = async (_, _) =>
        {
            if (when == "asking") await ElsewhereAsync();
            else _beforeWriting = ElsewhereAsync;
            return Answer("matched");
        };
        var task = await SubmitAsync(song);
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Null(_beforeWriting);
        Assert.Equal(isRemoved ? [] : hadCandidate ? ["A.mp3 = 以前填的", "子/B.mp3 = "] : ["子/B.mp3 = "], await RowsAsync());
        Assert.False(IsSuccessful(task));

        async Task ElsewhereAsync()
        {
            MoveFolder(song, moved);
            await StageAsync(moved, "用户自己填的");
            await (isRemoved ? RemoveAsync(moved) : DiscardAsync(moved));
        }
    }

    /// <summary>用户丢弃了认错的候选，或者移除了来源、作品，再给文件改个名、挪个地方，重新扫描。移除是扫描之前的事，照样要识别。</summary>
    [Theory]
    [InlineData("discarded", "B.mp3")]
    [InlineData("discarded", "B.mp3", "none")]
    [InlineData("removed", "B.mp3")]
    [InlineData("removed", "子/A.mp3")]
    [InlineData("removed import", "B.mp3")]
    [InlineData("removed import", "子/A.mp3")]
    public async Task RenamedAfterItWasRemoved_ALaterScanFindsItAgain(string what, string name, string identities = "")
    {
        if (identities.Length > 0) Mount(identities);
        var (song, now) = (Write(At("A.mp3"), "作品"), At(name.Split('/')));
        Write(At("说明.txt"), "这里还有别的");
        Write(At("子", "说明.txt"), "这里也有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "认错了的"));
        await IdentifyAsync(song, isImported: what == "removed import");
        await (what == "discarded" ? DiscardAsync(song) : RemoveAsync(song));
        MoveFolder(song, now);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "认对了的"));
        await Runner.ExecuteTaskAsync(await ScanOnceAsync(now, Path.GetDirectoryName(now)), null);
        Assert.Contains($"{name} = 认对了的", await RowsAsync());
    }

    /// <summary>
    /// 登记在别处的一条，用户点识别之前就已经用不着了：文件早就挪了地方、改了名，或者同一个共享从两个位置都看得到，重复登记过。识别期间他把那一条清理掉，说的不是现在的这一个，结果照样记下来。
    /// </summary>
    /// <param name="how">moved 是挪到了别的文件夹，renamed 是改了名，shared 是从另一个位置看到的同一个文件。</param>
    /// <param name="who">谁识别的，见 <see cref="SubmitAsync"/>。import 是匹配上就直接入库。</param>
    [Theory]
    [InlineData("moved", "user", "asking")]
    [InlineData("moved", "user", "queued")]
    [InlineData("moved", "scan", "asking")]
    [InlineData("moved", "import", "asking")]
    [InlineData("renamed", "user", "asking")]
    [InlineData("renamed", "user", "queued")]
    [InlineData("shared", "user", "asking")]
    public async Task OutdatedRecordRemovedMeanwhile_DoesNotStopTheResult(string how, string who, string when)
    {
        if (!CanProve || how == "shared" && OperatingSystem.IsWindows()) return; // 那里建链接要管理员权限
        var old = Write(At("旧", "A.mp3"), "作品");
        foreach (var folder in new[] { "旧", "新" }) Write(At(folder, "说明.txt"), "这里还有别的");
        var now = how switch { "moved" => At("新", "A.mp3"), "renamed" => At("旧", "B.mp3"), _ => old };
        if (how == "shared") Directory.CreateSymbolicLink(At("另一个位置"), At("旧"));
        if (how == "shared") old = At("另一个位置", "A.mp3");
        await StageAsync(old, "旧的");
        if (how != "shared") MoveFolder(old, now);
        Website.RespondAsync = async (_, _) =>
        {
            if (when == "asking") await RemoveAsync(old);
            return Answer("matched", "新的");
        };
        var task = who == "scan" ? await SubmitDiscoveredAsync(now) : await SubmitAsync(now, isImported: who == "import");
        if (when == "queued") await RemoveAsync(old);
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal([$"{Path.GetRelativePath(Folder, now).Replace('\\', '/')} = 新的"], await RowsAsync());
        Assert.True(IsSuccessful(task));
    }

    /// <summary>识别期间改过两次名，用户在中间的名字上登记过、又移除或者丢弃了。旧任务没有见过那个名字，也要认得出说的就是它，结果不能写回来。</summary>
    /// <param name="how">link 是下载文件夹里还有它的一个硬链接，不只有这一个名字。none 是存储不提供标识。</param>
    /// <param name="isScan">是后台自己识别的，没有取内容的样本。</param>
    [Theory]
    [InlineData("link", false, "removed", "writing")]
    [InlineData("link", true, "removed", "writing")]
    [InlineData("link", false, "discarded", "writing")]
    [InlineData("link", false, "removed", "asking")]
    [InlineData("none", false, "removed", "writing")]
    [InlineData("none", true, "removed", "writing")]
    [InlineData("none", true, "discarded", "writing")]
    public async Task RemovedUnderANameInBetween_DoesNotComeBack(string how, bool isScan, string what, string when)
    {
        if (how == "none") Mount("none");
        var song = Write(At("A.mp3"), "作品");
        Write(At("说明.txt"), "这里还有别的");
        if (how == "link" && !HardLink(song, Folder + "-下载.mp3")) return;
        Website.RespondAsync = async (_, _) =>
        {
            if (File.Exists(song))
            {
                if (when == "asking") await ElsewhereAsync();
                else _beforeWriting = ElsewhereAsync;
            }
            return Answer("matched");
        };
        await Runner.ExecuteTaskAsync(isScan ? await SubmitDiscoveredAsync(song) : await SubmitAsync(song), null);
        Assert.DoesNotContain(await RowsAsync(), row => row.EndsWith("= A"));

        async Task ElsewhereAsync()
        {
            MoveFolder(song, At("B.mp3"));
            await StageAsync(At("B.mp3"), "用户自己填的");
            await (what == "removed" ? RemoveAsync(At("B.mp3")) : DiscardAsync(At("B.mp3")));
            MoveFolder(At("B.mp3"), At("C.mp3"));
        }
    }

    /// <summary>写进去之后，用户在新的名字上填好、又只丢弃了候选，扫描把旧任务写的那一条对了过去，文件接着又改了名。只撤回结果，来源还要留在待识别列表里。</summary>
    /// <param name="isAlignedAgain">又改名之后，扫描又对了一遍。</param>
    [Theory]
    [InlineData("matched", false)]
    [InlineData("matched", true)]
    [InlineData("imported", false)]
    public async Task DiscardedAndRenamedAgain_TheSourceStaysInTheList(string answer, bool isAlignedAgain)
    {
        if (!CanProve) return;
        var task = await RunAsync(answer, At("A.mp3"), async () =>
        {
            await StageAsync(At("B.mp3"), "用户自己填的");
            await DiscardAsync(At("B.mp3"));
            await Monitor.AlignAsync(Folder, again: true, default);
            MoveFolder(At("B.mp3"), At("C.mp3"));
            if (isAlignedAgain) await Monitor.AlignAsync(Folder, again: true, default);
        });
        Assert.Equal(["C.mp3 = "], await RowsAsync());
        Assert.False(IsSuccessful(task));
    }

    /// <summary>反过来，写进去之后用户在新的名字上移除了来源，文件又改了名。那个名字不管以前是谁的，移除的都不能回来。</summary>
    /// <param name="final">
    /// discarded before 是很久以前用过这个名字，在这里丢弃过候选，说的不是这一次。taken 是这里登记着已经删掉的另一首，旧任务写的那一条过不去。
    /// </param>
    [Theory]
    [InlineData("discarded before", "matched")]
    [InlineData("taken", "matched")]
    [InlineData("taken", "imported")]
    public async Task RemovedAndRenamedAgain_DoesNotComeBack(string final, string answer)
    {
        if (!CanProve) return;
        if (final == "taken")
        {
            await StageAsync(Write(At("C.mp3"), "另一首，早就在这里了"), "另一首");
            File.Delete(At("C.mp3"));
        }
        else
        {
            await StageAsync(Write(At("C.mp3"), "作品"), "很久以前的");
            await DiscardAsync(At("C.mp3"));
            await RenameAndFollowAsync(At("C.mp3"), At("A.mp3"));
        }
        var task = await RunAsync(answer, At("A.mp3"), async () =>
        {
            await StageAsync(At("B.mp3"), "用户自己填的");
            await RemoveAsync(At("B.mp3"));
            MoveFolder(At("B.mp3"), At("C.mp3"));
        });
        Assert.Equal(final == "taken" ? ["C.mp3 = 另一首"] : [], await RowsAsync());
        Assert.False(IsSuccessful(task));
    }

    // 正要写进去的时候改成了 B，写进去之后、正要跟过去的时候再做别的
    private async Task<string> RunAsync(string answer, string song, Func<Task> elsewhere)
    {
        if (!File.Exists(song)) Write(song, "作品");
        Website.RespondAsync = (_, _) =>
        {
            _beforeWriting = () =>
            {
                MoveFolder(song, At("B.mp3"));
                _beforeWriting = elsewhere;
                return Task.CompletedTask;
            };
            return Task.FromResult(Answer(answer));
        };
        var task = await SubmitAsync(song, isImported: answer == "imported");
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Null(_beforeWriting);
        return task;
    }

    /// <summary>来源上原来就有用户填的候选，他又点了识别，这期间改了名，在新的名字上另外填了一份、又丢弃或者移除了。不要的是那一份和这次的结果，原来的那一份没有动过，还要在。</summary>
    /// <param name="how">link 是下载文件夹里还有它的一个硬链接。none 是存储不提供标识，reused name 是标识证明不了。</param>
    [Theory]
    [InlineData("none", "matched", "discarded")]
    [InlineData("none", "unmatched", "discarded")]
    [InlineData("reused name", "matched", "discarded")]
    [InlineData("link", "matched", "discarded")]
    [InlineData("link", "unmatched", "removed")]
    public async Task EarlierCandidateOfTheUser_SurvivesWhatWasDiscardedUnderTheNewName(string how, string answer, string what)
    {
        if (how != "link") Mount(how);
        var song = Write(At("A.mp3"), "作品");
        Write(At("说明.txt"), "这里还有别的");
        if (how == "link" && !HardLink(song, Folder + "-下载.mp3")) return;
        await StageAsync(song, "原来填的");
        Website.RespondAsync = async (_, _) =>
        {
            if (File.Exists(song))
            {
                MoveFolder(song, At("B.mp3"));
                await StageAsync(At("B.mp3"), "用户自己填的");
                await (what == "removed" ? RemoveAsync(At("B.mp3")) : DiscardAsync(At("B.mp3")));
            }
            return Answer(answer);
        };
        await IdentifyAsync(song);
        Assert.Contains(await RowsAsync(), row => row.EndsWith("= 原来填的"));
        Assert.DoesNotContain(await RowsAsync(), row => row.EndsWith("= A"));
    }

    /// <summary>结果刚存好，用户就丢弃了。不能再拿它去顶掉后台照新的名字识别出来的，不然两个都没有了。</summary>
    [Fact]
    public async Task ResultDiscardedRightAfterItIsSaved_DoesNotPushOutTheOtherOne()
    {
        if (!CanProve) return;
        Write(At("A.mp3"), "作品");
        Website.RespondAsync = (_, _) =>
        {
            _beforeWriting = async () => // 存的时候改了名，后台识别了新的名字，等着核对的时候用户丢弃了刚存的
            {
                MoveFolder(At("A.mp3"), At("B.mp3"));
                Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "B"));
                await IdentifyAsync(At("B.mp3"), isScan: true);
                _beforeWriting = () => DiscardAsync(At("A.mp3"));
            };
            return Task.FromResult(Answer("matched"));
        };
        await IdentifyAsync(At("A.mp3"));
        Assert.Null(_beforeWriting);
        Assert.Equal(["A.mp3 = ", "B.mp3 = B"], await RowsAsync());
    }
}
