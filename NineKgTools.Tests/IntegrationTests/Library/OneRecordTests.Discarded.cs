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
    /// <param name="when">什么时候填的、丢弃的：before 是写进去之前，following 是写进去之后、正要跟到新的名字上。aligned 是写进去之前，之后监视、扫描又把旧任务写的那一条对到了新的名字上，用户那一条已经让开了。</param>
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
                if (when != "following") await FillAndDiscardAsync();
                if (when == "following") _beforeWriting = FillAndDiscardAsync;
                if (when == "aligned") _beforeWriting = () => Monitor.AlignAsync(Folder, again: true, default);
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
        }
    }

    /// <summary>同上，来源选过播放器的，原来就有他填的候选的，不能整条撤掉。这次的结果照样不能写回来，也不能说成功了，选的播放器还在。</summary>
    [Theory]
    [InlineData("player")]
    [InlineData("candidate")]
    public async Task CandidateDiscardedUnderTheNewName_DoesNotComeBackWhateverTheSourceHad(string had)
    {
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
                await StageAsync(At("B.mp3"), "用户自己填的");
                await DiscardAsync(At("B.mp3"));
            };
            return Task.FromResult(Answer("matched"));
        };
        var task = await SubmitAsync(At("A.mp3"));
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal(["A.mp3 = ", "B.mp3 = "], await RowsAsync());
        Assert.False(IsSuccessful(task));
        if (had == "player") Assert.Equal(player, await Use<MediaDbContext>().RunAsync(db => db.MediaSources.Where(s => s.Id == 1).Select(s => s.EntryFilePath).SingleAsync()));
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
            _beforeWriting = async () =>
            {
                MoveFolder(At("A.mp3"), At("B.mp3"));
                await StageAsync(At("B.mp3"), "用户自己填的");
                await DiscardAsync(At("B.mp3"));
                MoveFolder(At("B.mp3"), At("C.mp3"));
                await Monitor.AlignAsync(Folder, again: true, default);
                MoveFolder(At("C.mp3"), At("B.mp3"));
                if (isFilledIn) _beforeWriting = () => StageAsync(At("B.mp3"), "用户又填了一次");
            };
            return Task.FromResult(Answer("matched"));
        };
        await IdentifyAsync(At("A.mp3"));
        Assert.Null(_beforeWriting);
        Assert.Equal(isFilledIn ? ["B.mp3 = 用户又填了一次", "C.mp3 = "] : ["C.mp3 = "], await RowsAsync());
    }

    /// <summary>丢弃之后才改的名，结果也不能照新的名字又写回来：丢弃的时候叫的是这次识别用过的名字。</summary>
    /// <param name="when">asking 是问站点的时候丢弃的，writing 是照新的名字正要写进去的时候。</param>
    /// <param name="identities">none 是存储不提供标识，登记的那一条不会自己跟到新的名字上。</param>
    /// <param name="isScan">是后台自己识别的。</param>
    [Theory]
    [InlineData("asking", false, "")]
    [InlineData("asking", true, "")]
    [InlineData("asking", false, "none")]
    [InlineData("writing", false, "none")]
    [InlineData("asking", false, "", true)]
    public async Task CandidateDiscardedUnderTheOldName_DoesNotComeBackUnderTheNewOne(string when, bool isKnown, string identities, bool isScan = false)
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
                if (when == "writing") _beforeWriting = () => DiscardAsync(At("A.mp3"));
                return Answer("matched");
            }
            await StageAsync(At("A.mp3"), "用户自己填的");
            if (when == "asking") await DiscardAsync(At("A.mp3"));
            MoveFolder(At("A.mp3"), At("B.mp3"));
            return Answer("matched");
        };
        var task = isScan ? await SubmitDiscoveredAsync(At("A.mp3")) : await SubmitAsync(At("A.mp3"));
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Null(_beforeWriting);
        Assert.Equal([identities.Length > 0 ? "A.mp3 = " : "B.mp3 = "], await RowsAsync());
        Assert.False(IsSuccessful(task));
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
