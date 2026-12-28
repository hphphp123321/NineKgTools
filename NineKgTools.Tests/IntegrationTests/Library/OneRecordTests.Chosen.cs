using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Source;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>用户给来源选过的播放器、改过的类型，不能随着用不着的候选一起去掉。</summary>
public sealed partial class OneRecordTests
{
    /// <summary>
    /// 自动入库的时候改了名，用户照新的名字又识别了一次，还给它选了播放器、改了类型。先入库的那一条用不着新的候选，可是他选的不能跟着丢掉，两条都留着。
    /// </summary>
    /// <param name="isLate">正要去掉的那一下才选的。</param>
    [Theory]
    [InlineData("player", false)]
    [InlineData("player", true)]
    [InlineData("type", false)]
    [InlineData("type", true)]
    public async Task WhatTheUserChoseForTheNewName_IsNotDroppedWithItsCandidate(string what, bool isLate)
    {
        var (a, b) = ("A.mp3", "B.mp3");
        Write(At(a), "作品");
        var (player, isElsewhere) = (Write(Folder + "-播放器.exe", "播放器"), false);
        var chosen = default((int, string?, string?, TopCategory));
        Website.RespondAsync = (_, _) =>
        {
            if (isElsewhere) return Task.FromResult(Answer("matched", "后来选的"));
            _beforeWriting = async () =>
            {
                MoveFolder(At(a), At(b));
                isElsewhere = true;
                await IdentifyAsync(At(b));
                isElsewhere = false;
                if (isLate) _beforeWriting = ChooseHereAsync;
                else await ChooseHereAsync();
            };
            return Task.FromResult(Answer("imported", "先入库的"));
        };
        await IdentifyAsync(At(a), isImported: true);
        Assert.Null(_beforeWriting);
        Assert.Equal([$"{a} = 先入库的", $"{b} = 后来选的"], await RowsAsync());
        Assert.Equal(chosen, await ReadChoiceAsync());

        async Task ChooseHereAsync()
        {
            var id = (await ReadRowAsync(At(b))).Id;
            if (what == "player") await ChooseAsync(id, player);
            else await Use<SourceService>().RunAsync(async s => { await s.SetCategoryAsync((await s.GetDetailsAsync(id))!, TopCategory.Game); return true; });
            chosen = await ReadChoiceAsync();
            Assert.Equal(what == "player" ? (player, true, TopCategory.Audio) : (At(b), false, TopCategory.Game), (chosen.Item2, chosen.Item3 != null, chosen.Item4));
        }

        Task<(int, string?, string?, TopCategory)> ReadChoiceAsync() => Use<MediaDbContext>().RunAsync(async db =>
            await db.MediaSources.AsNoTracking().SingleAsync(s => s.FullPath == At(b)) is var source ? (source.Id, source.EntryFilePath, source.EntryFileKey, source.PossibleTopCategory) : default);
    }

    /// <summary>同上，前一次的还没有入库，后一次先存好、又选过播放器的算。前一次的让给它，不用留两条。</summary>
    [Fact]
    public async Task CandidateTheUserChoseAPlayerFor_IsKeptInsteadOfTheEarlierClick()
    {
        Write(At("A.mp3"), "作品");
        var (player, isElsewhere) = (Write(Folder + "-播放器.exe", "播放器"), false);
        Website.RespondAsync = (_, _) =>
        {
            if (isElsewhere) return Task.FromResult(Answer("matched", "后来选的"));
            _beforeWriting = async () =>
            {
                MoveFolder(At("A.mp3"), At("B.mp3"));
                isElsewhere = true;
                await IdentifyAsync(At("B.mp3"));
                isElsewhere = false;
                await ChooseAsync((await ReadRowAsync(At("B.mp3"))).Id, player);
            };
            return Task.FromResult(Answer("matched", "先点的"));
        };
        await IdentifyAsync(At("A.mp3"));
        Assert.Equal(["B.mp3 = 后来选的"], await RowsAsync());
        Assert.Equal(player, await Use<MediaDbContext>().RunAsync(db => db.MediaSources.Select(s => s.EntryFilePath).SingleAsync()));
    }

    /// <summary>没有匹配上、选过播放器的，改名之后后台照新的名字识别出了候选。存储不提供标识，记录不会自己跟过去。两条都有用，都留着：没有结果的不能顶掉有结果的。</summary>
    [Fact]
    public async Task CandidateFoundUnderTheNewName_IsNotDroppedForAnUnmatchedOneWithAPlayer()
    {
        Mount("none");
        Write(At("A.mp3"), "作品");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(null);
        await IdentifyAsync(At("A.mp3"));
        await ChooseAsync(1, Write(Folder + "-播放器.exe", "播放器"));
        Website.RespondAsync = (_, _) =>
        {
            _beforeWriting = async () =>
            {
                MoveFolder(At("A.mp3"), At("B.mp3"));
                Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "B"));
                await IdentifyAsync(At("B.mp3"), isScan: true);
            };
            return Task.FromResult<WorkMetadata?>(null);
        };
        await IdentifyAsync(At("A.mp3"));
        Assert.Null(_beforeWriting);
        Assert.Equal(["A.mp3 = ", "B.mp3 = B"], await RowsAsync());
    }

    /// <summary>库里的作品挪了地方，在新的位置上又登记过一条，用户给它选了播放器。入库时原来的记录跟过来，用的是他刚选的那一个。</summary>
    [Fact]
    public async Task PlayerChosenAtTheNewPlace_IsKeptWhenTheOldRecordFollows()
    {
        if (!CanProve) return;
        var (before, player) = (Write(Path.Combine(Folder + "-原来的", "O.mp3"), "作品"), Write(Folder + "-播放器.exe", "播放器"));
        Write(Path.Combine(Folder + "-原来的", "说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("作品", "1") with { Links = [new Uri("https://example.invalid/works/1")] });
        await IdentifyAsync(before, isImported: true);
        MoveFolder(before, At("A.mp3"));
        await IdentifyAsync(At("A.mp3"), isScan: true);
        await ChooseAsync((await ReadRowAsync(At("A.mp3"))).Id, player);
        await IdentifyAsync(At("A.mp3"), isImported: true);
        Assert.Equal((1, true, player, true), await ReadEntryAsync(At("A.mp3")));
    }

    /// <summary>直接入库的时候刚刚选的播放器，是哪一个文件也要记着，以后换过了才看得出来。</summary>
    [Fact]
    public async Task PlayerChosenRightBeforeTheImport_IsStillRecognisable()
    {
        var player = Write(Folder + "-播放器.exe", "播放器");
        Write(At("A.mp3"), "作品");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(null);
        await IdentifyAsync(At("A.mp3"));
        Website.RespondAsync = (_, _) =>
        {
            _beforeWriting = () => ChooseAsync(1, player);
            return Task.FromResult(Answer("imported"));
        };
        await IdentifyAsync(At("A.mp3"), isImported: true);
        Assert.Equal((1, true, player, true), await ReadEntryAsync(At("A.mp3")));
    }

    private Task<(int Id, bool IsImported, string? Entry, bool HasEntryKey)> ReadEntryAsync(string path) => Use<MediaDbContext>().RunAsync(async db =>
        await db.MediaSources.AsNoTracking().Include(s => s.MediaBase).SingleAsync(s => s.FullPath == path) is var source ? (source.Id, source.MediaBase != null, source.EntryFilePath, source.EntryFileKey != null) : default);
}
