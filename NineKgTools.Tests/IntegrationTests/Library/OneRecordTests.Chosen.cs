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

    /// <summary>同上，在新的位置上选播放器的时候，它所在的盘没有答复。入库的时候读得到了，记下的是刚选的那一个。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlayerChosenAtTheNewPlaceWhileItsDiskWasSilent_IsRememberedWhenTheOldRecordFollows(bool isStillSilent)
    {
        if (!CanProve) return;
        var disk = Folder + "-另一块盘";
        var (before, player) = (Write(Path.Combine(Folder + "-原来的", "O.mp3"), "作品"), Write(Path.Combine(disk, "播放器.exe"), "播放器"));
        Write(Path.Combine(Folder + "-原来的", "说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("作品", "1") with { Links = [new Uri("https://example.invalid/works/1")] });
        await IdentifyAsync(before, isImported: true);
        MoveFolder(before, At("A.mp3"));
        await IdentifyAsync(At("A.mp3"), isScan: true);
        _storage.Hang(disk);
        await ChooseAsync((await ReadRowAsync(At("A.mp3"))).Id, player);
        if (!isStillSilent) _storage.Recover();
        await IdentifyAsync(At("A.mp3"), isImported: true);
        Assert.Equal((1, true, player, !isStillSilent), await ReadEntryAsync(At("A.mp3")));
    }

    /// <summary>入库之前给单个文件选过播放器的，是哪一个文件也要记着，以后换过了才看得出来。</summary>
    /// <param name="when">什么时候选的：queued 是提交识别之前，writing 是直接入库、正要写进去的时候，pending 是有了候选、还没有确认的时候。</param>
    [Theory]
    [InlineData("queued")]
    [InlineData("writing")]
    [InlineData("pending")]
    public async Task PlayerChosenBeforeTheImport_IsStillRecognisable(string when)
    {
        var player = Write(Folder + "-播放器.exe", "播放器");
        Write(At("A.mp3"), "作品");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(null);
        await IdentifyAsync(At("A.mp3"));
        if (when == "queued") await ChooseAsync(1, player);
        Website.RespondAsync = (_, _) =>
        {
            if (when == "writing") _beforeWriting = () => ChooseAsync(1, player);
            return Task.FromResult(Answer("imported"));
        };
        await IdentifyAsync(At("A.mp3"), isImported: when != "pending");
        if (when == "pending")
        {
            await ChooseAsync(1, player);
            var draft = (await Use<PendingIdentificationService>().RunAsync(s => s.LoadDraftAsync(1)))!;
            await Use<FilesService>().RunAsync(s => s.CommitAsync(draft));
        }
        Assert.Equal((1, true, player, true), await ReadEntryAsync(At("A.mp3")));
    }

    /// <summary>选在外面的播放器，入库的时候那块盘没有接上，或者换成了别的、已经删掉了，都不妨碍入库。记着的还是选的时候的那一个，以后才看得出来换过。</summary>
    /// <param name="what">silent 是那块盘没有答复。</param>
    [Theory]
    [InlineData("silent", false)]
    [InlineData("silent", true)]
    [InlineData("replaced", false)]
    [InlineData("replaced", true)]
    [InlineData("gone", false)]
    [InlineData("gone", true)]
    public async Task PlayerThatIsNotThereAnyMore_StaysAsTheUserChoseIt(string what, bool isFolder)
    {
        var (work, disk) = (isFolder ? At("专辑") : At("A.mp3"), Folder + "-另一块盘");
        Write(isFolder ? At("专辑", "01.mp3") : work, "作品");
        var player = Write(Path.Combine(disk, "播放器.exe"), "播放器");
        await IdentifyAsync(work);
        await ChooseAsync(1, player);
        var before = await ReadKeyAsync();
        Assert.NotNull(before);
        if (what == "silent") _storage.Hang(disk);
        else File.Delete(player);
        if (what == "replaced") Write(player, "另一个播放器，长得多");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("imported"));
        await IdentifyAsync(work, isImported: true);
        Assert.Equal((1, true, player, true), await ReadEntryAsync(work));
        Assert.Equal(before, await ReadKeyAsync());

        Task<string?> ReadKeyAsync() => Use<MediaDbContext>().RunAsync(db => db.MediaSources.Select(s => s.EntryFileKey).SingleAsync());
    }

    /// <summary>选播放器的时候那块盘没有答复，没能记下是哪一个文件。入库的时候读得到了就记下来，还是读不到的不能因为它入不了库。</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PlayerChosenWhileItsDiskWasSilent_IsRememberedAtTheImport(bool isFolder, bool isStillSilent)
    {
        var (work, disk) = (isFolder ? At("专辑") : At("A.mp3"), Folder + "-另一块盘");
        Write(isFolder ? At("专辑", "01.mp3") : work, "作品");
        var player = Write(Path.Combine(disk, "播放器.exe"), "播放器");
        await IdentifyAsync(work);
        _storage.Hang(disk);
        await ChooseAsync(1, player);
        Assert.False((await ReadEntryAsync(work)).HasEntryKey);
        if (!isStillSilent) _storage.Recover();
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("imported"));
        await IdentifyAsync(work, isImported: true);
        Assert.Equal((1, true, player, !isStillSilent), await ReadEntryAsync(work));
    }

    /// <summary>选了文件夹里面的播放列表，之后接着写完了的，记成写完的样子。换成了另一个的，还照选的时候记下的。</summary>
    [Theory]
    [InlineData("grown")]
    [InlineData("replaced")]
    [InlineData("gone")]
    public async Task PlaylistInsideTheWork_IsOnlyRememberedAnewIfItIsStillTheSame(string what)
    {
        Write(At("作品", "01.mp3"), "最大的那一个，不变，所以还是这部作品");
        var playlist = Write(At("作品", "播放.m3u8"), "只写了一点");
        await IdentifyAsync(At("作品"));
        await ChooseAsync(1, playlist);
        var before = await ReadMarkAsync();
        if (what == "grown") WriteMore(playlist, "，写完了");
        else File.Move(playlist, Folder + "-别处.m3u8");
        if (what == "replaced") Write(playlist, "另一个列表");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("imported"));
        await IdentifyAsync(At("作品"), isImported: true);
        Assert.Equal((1, true, playlist, true), await ReadEntryAsync(At("作品")));
        var after = await ReadMarkAsync();
        if (what != "grown" || !CanProve) Assert.Equal(before, after);
        else Assert.True(after!.HasSameContent(FileMark.Read(playlist, _storage.Inspect)!.TakePrint(playlist)));

        Task<FileMark?> ReadMarkAsync() => Use<MediaDbContext>().RunAsync(async db => FileMark.Parse(await db.MediaSources.Select(s => s.EntryFileKey).SingleAsync()));
    }

    private Task<(int Id, bool IsImported, string? Entry, bool HasEntryKey)> ReadEntryAsync(string path) => Use<MediaDbContext>().RunAsync(async db =>
        await db.MediaSources.AsNoTracking().Include(s => s.MediaBase).SingleAsync(s => s.FullPath == path) is var source ? (source.Id, source.MediaBase != null, source.EntryFilePath, source.EntryFileKey != null) : default);
}
