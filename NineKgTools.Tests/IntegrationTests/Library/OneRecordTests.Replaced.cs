using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Source;
using NineKgTools.Core.Services.Tasks;
using NineKgTools.Core.Services.Tasks.IdentificationTasks;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>识别期间原来的位置上换了文件，用户给原来那一个选的结果不能盖掉新的这一个的，见 <see cref="SourceService.ValidateSnapshot"/>。</summary>
public sealed partial class OneRecordTests
{
    /// <summary>
    /// 用户照编号识别，问站点的时候原来的文件挪走了，在同样的位置上又放进来另一首，后台识别了新的这一首。旧任务的结果说的不是它，不能盖掉它的候选，请用户核对之后再识别一次。
    /// </summary>
    /// <param name="identities">none 是存储不提供标识，新的这一首和原来的一样长、时间也一样。</param>
    /// <param name="isKnown">本来就在待识别列表里。</param>
    /// <param name="isForgotten">没有记着后台识别的是哪个文件，核实不了，同样不能盖掉。</param>
    /// <param name="isAlike">标识说得清是另一个，长度和时间却碰巧一样。</param>
    [Theory]
    [InlineData("", false, false)]
    [InlineData("", false, false, false, true)]
    [InlineData("", true, false, false, true)]
    [InlineData("", false, true)]
    [InlineData("", true, false)]
    [InlineData("none", false, false)]
    [InlineData("none", true, false)]
    [InlineData("", false, false, true)]
    public async Task FileReplacedMeanwhile_TheCandidateOfTheNewOneIsKept(string identities, bool isImported, bool isKnown, bool isForgotten = false, bool isAlike = false)
    {
        if (identities.Length > 0) Mount(identities);
        else if (isAlike && !CanProve) return;
        isAlike |= identities == "none";
        var (song, away) = (Write(At("A.mp3"), "作品"), Path.Combine(Folder + "-别处", "A.mp3"));
        Directory.CreateDirectory(Path.GetDirectoryName(away)!);
        if (isKnown) await IdentifyAsync(song);
        var (isElsewhere, before) = (false, default((int, string, string?, int? Pending, DateTime?, string?)));
        Website.RespondAsync = async (_, _) =>
        {
            if (isElsewhere) return AudioWork("新放进来的", "2");
            isElsewhere = true;
            var (old, modified) = (FileIdentity.Read(song), File.GetLastWriteTimeUtc(song));
            File.Move(song, away);
            Write(song, isAlike ? "别的" : "新放进来的，长得多");
            if (isAlike) File.SetLastWriteTimeUtc(song, modified);
            if (identities.Length == 0 && CanProve) Assert.True(FileIdentity.IsSurelyAnother(old, FileIdentity.Read(song)));
            if (isKnown) await Use<MediaDbContext>().RunAsync(db => db.MediaSources.ExecuteUpdateAsync(set => set.SetProperty(s => s.SiteFailures, new List<SiteFailure> { SiteFailure.Storage })));
            await IdentifyAsync(song, isScan: true);
            if (isForgotten) await Use<MediaDbContext>().RunAsync(db => db.MediaSources.ExecuteUpdateAsync(set => set.SetProperty(s => s.FileKey, (string?)null)));
            before = await ReadRowAsync(song);
            Assert.NotNull(before.Pending);
            isElsewhere = false;
            return AudioWork("用户选的", "1");
        };
        var options = IdentificationOptions.CreateManual(Website.Definition.Name, "1");
        options.AutoAddToDatabase = isImported;
        var task = await SubmitAsync(song, options: options);
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal(["A.mp3 = 新放进来的"], await RowsAsync());
        Assert.Equal(before, await ReadRowAsync(song));
        Assert.False(Runner.GetExecutionHistory().Single(item => item.TaskId == task).Success);
    }

    /// <summary>挪走，在同样的位置上放进来另一首，长度和修改时间都和原来的一样。</summary>
    /// <returns>原来的挪到了哪里。</returns>
    private string ReplaceWithLookAlike(string song)
    {
        var (away, modified) = (Folder + "-别处.mp3", File.GetLastWriteTimeUtc(song));
        File.Move(song, away);
        Thread.Sleep(20); // 创建时间没有那么细，再快的话标识说不清是不是同一个
        File.SetLastWriteTimeUtc(Write(song, "别的"), modified);
        return away;
    }

    /// <summary>同上，后台没有识别过新的这一首，它和原来的一样长、时间也一样，只看这两样看不出换过。用户开着自动入库，也不能把结果直接记到它头上，留成候选请他核对。</summary>
    /// <param name="isWriting">核对完了、正要写进库里的时候换的，写进去之后才看得出来。只撤回刚刚入库的那一部。</param>
    /// <param name="had">known 是本来就在待识别列表里，player 是还给它选过播放器，来源和他选的都要留着。scan 是后台自己识别的，没有登记过，不留说旧文件的候选，下次扫描识别换上来的这一首。</param>
    [Theory]
    [InlineData(false, "")]
    [InlineData(true, "")]
    [InlineData(true, "known")]
    [InlineData(true, "player")]
    [InlineData(true, "", "none")]
    [InlineData(true, "", "", true)]
    [InlineData(true, "", "none", true)]
    [InlineData(true, "scan")]
    [InlineData(true, "", "", false, "长得多的另一首")]
    [InlineData(true, "", "none", false, "长得多的另一首")]
    [InlineData(true, "", "reused place", false, "长得多的另一首")]
    [InlineData(true, "scan", "none", false, "长得多的另一首")]
    [InlineData(true, "scan", "reused place", false, "长得多的另一首")]
    [InlineData(false, "", "none")]
    [InlineData(false, "", "none", true)]
    public async Task FileReplacedMeanwhile_IsNotImportedWithoutAsking(bool isWriting, string had, string identities = "", bool isFolder = false, string? longer = null)
    {
        if (identities.Length > 0) Mount(identities);
        else if (!CanProve) return;
        var (path, song) = isFolder ? (At("专辑"), At("专辑", "01.mp3")) : (At("A.mp3"), At("A.mp3"));
        var player = Write(Folder + "-播放器.exe", "播放器");
        Write(song, "作品");
        if (had is "known" or "player") await IdentifyAsync(path);
        if (had == "player") await ChooseAsync(1, player);
        Website.RespondAsync = (_, _) =>
        {
            if (isWriting) _beforeWriting = () => { Replace(); return Task.CompletedTask; };
            else Replace();
            return Task.FromResult(Answer("imported"));
        };
        var task = await SubmitAsync(path, isScan: had == "scan", isImported: true);
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Null(_beforeWriting);
        Assert.Equal(had == "scan" ? [] : [$"{Path.GetFileName(path)} = A"], await RowsAsync());
        Assert.Equal(0, await CountMediasAsync());
        Assert.DoesNotContain("已入库", ReadMessage(task));
        if (had == "player") Assert.Equal((1, false, player, true), await ReadEntryAsync(path));

        void Replace()
        {
            ReplaceWithLookAlike(song);
            if (longer != null) Write(song, longer);
        }
    }

    /// <summary>
    /// 还在排队的时候就换了，原来的那一首不在这个文件夹里了。用户选的编号说的不是新放进来的这一首，不能用在它上面，后台给它识别出来的候选也不能盖掉。请用户核对之后再识别一次。
    /// </summary>
    /// <param name="identities">none 是存储不提供标识，reused place 是 exFAT 的样子，标识说不清，大小变了的也不能当作还是那一首。</param>
    /// <param name="isManual">用户指定了编号。没有指定的照名字找，新的这一首还没有识别过的话，就识别它。</param>
    /// <param name="isScanned">后台已经识别了新的这一首。</param>
    [Theory]
    [InlineData("", true, true)]
    [InlineData("", true, false)]
    [InlineData("", false, true)]
    [InlineData("", false, false)]
    [InlineData("none", true, true)]
    [InlineData("reused place", true, true)]
    [InlineData("reused place", true, false)]
    public async Task FileReplacedWhileQueued_TheNumberIsNotUsedForTheNewOne(string identities, bool isManual, bool isScanned)
    {
        if (identities.Length > 0) Mount(identities);
        var song = Write(At("A.mp3"), "作品");
        Write(At("说明.txt"), "这里还有别的");
        var task = await SubmitAsync(song, options: isManual ? PickNumber() : null);
        File.Move(song, Folder + "-别处.mp3");
        await Task.Delay(20); // 创建时间没有那么细，再快的话标识说不清是不是同一个
        Write(song, "新放进来的，长得多");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("新放进来的", "2"));
        if (isScanned) await IdentifyAsync(song, isScan: true);
        var before = isScanned ? await ReadRowAsync(song) : default;
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("用户选的", "1"));
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal(isScanned ? ["A.mp3 = 新放进来的"] : isManual ? [] : ["A.mp3 = 用户选的"], await RowsAsync());
        if (isScanned) Assert.Equal(before, await ReadRowAsync(song));
        Assert.Equal(!isManual && !isScanned, IsSuccessful(task));
    }

    /// <summary>
    /// 用户点了识别的那一首暂时挪走，原来的位置上放进来过另一首，后台识别了。那一首又挪走，用户的放了回来。候选说的是那一首，不能换成用户的，请他核对之后再识别一次。
    /// </summary>
    /// <param name="when">queued 是还没有轮到的时候，asking 是问站点的时候，writing 是正要写进去的时候。</param>
    /// <param name="identities">none 是存储不提供标识，reused place 是标识看上去一点没有变。旁边有用户刚点过的，后台识别的也取了样本，分得清。</param>
    [Theory]
    [InlineData("queued", "")]
    [InlineData("asking", "")]
    [InlineData("writing", "")]
    [InlineData("queued", "none")]
    [InlineData("asking", "none")]
    [InlineData("writing", "none")]
    [InlineData("asking", "reused place")]
    public async Task AnotherSongPutInItsPlaceForAWhile_KeepsItsCandidate(string when, string identities)
    {
        if (identities.Length > 0) Mount(identities);
        else if (!CanProve) return;
        var (song, away) = (Write(At("A.mp3"), "作品"), Folder + "-别处");
        Directory.CreateDirectory(away);
        var before = default((int, string, string?, int?, DateTime?, string?));
        Website.RespondAsync = async (_, _) =>
        {
            if (when == "asking") await ElsewhereAsync();
            else if (when == "writing") _beforeWriting = ElsewhereAsync;
            return AudioWork("用户选的", "1");
        };
        var task = await SubmitAsync(song);
        if (when == "queued") await ElsewhereAsync();
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal(["A.mp3 = 另一首"], await RowsAsync());
        await AssertOnlyDoubtedAsync(before, song);
        Assert.False(IsSuccessful(task));

        async Task ElsewhereAsync()
        {
            var modified = File.GetLastWriteTimeUtc(song);
            File.Move(song, Path.Combine(away, "A.mp3"));
            Write(song, "别的");
            File.SetLastWriteTimeUtc(song, modified);
            var respond = Website.RespondAsync;
            Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("另一首", "2"));
            await IdentifyAsync(song, isScan: true);
            Website.RespondAsync = respond;
            before = await ReadRowAsync(song);
            File.Move(song, Path.Combine(away, "B.mp3"));
            File.Move(Path.Combine(away, "A.mp3"), song);
        }
    }

    /// <summary>候选一点不动，只记下它说的那一个已经换掉了，见 <see cref="SeenFile.Distrust"/>。</summary>
    private async Task AssertOnlyDoubtedAsync((int Id, string Path, string? FileKey, int? Pending, DateTime? IdentifiedAt, string? Candidate) before, string path)
    {
        var now = await ReadRowAsync(path);
        Assert.True(SeenFile.HasToBeWhole(now.FileKey));
        now.FileKey = SeenFile.Trust(now.FileKey);
        Assert.Equal(before, now);
    }

    /// <summary>
    /// 两张专辑最大的那一首是同一首，拷出来的，一模一样。问站点的时候里面换成了另一张，后台识别了。只看最大的那一首会认错，用户的结果不能盖掉新的这一张的。
    /// </summary>
    /// <param name="identities">none 是存储不提供标识。network 是 Linux、macOS 上挂载的网络盘，标识证明得了，也取内容的样本，最大的那一首样本都一样。</param>
    /// <param name="isFolder">连文件夹一起换的，不然只换了里面的。</param>
    [Theory]
    [InlineData("", true)]
    [InlineData("", false)]
    [InlineData("none", true)]
    [InlineData("none", false)]
    [InlineData("network", true)]
    [InlineData("network", false)]
    public async Task AlbumWithTheSameLargestSongPutThereMeanwhile_KeepsItsCandidate(string identities, bool isFolder)
    {
        _storage.IsOnNetwork = identities == "network";
        if (identities == "none") Mount(identities);
        else if (!CanProve) return;
        var (album, away) = (At("专辑"), Folder + "-别处");
        Write(At("专辑", "01.mp3"), "主打歌，每一张精选集里都有，最长");
        foreach (var name in new[] { "02.mp3", "03.mp3" }) Write(At("专辑", name), $"{name}，第一张里的，没有主打歌长");
        var (isElsewhere, before) = (false, default((int, string, string?, int?, DateTime?, string?)));
        Website.RespondAsync = async (_, _) =>
        {
            if (isElsewhere) return AudioWork("第二张", "2");
            isElsewhere = true;
            if (isFolder) MoveFolder(album, away);
            else foreach (var file in Directory.GetFiles(album)) File.Move(file, Path.Combine(Directory.CreateDirectory(away).FullName, Path.GetFileName(file)));
            Directory.CreateDirectory(album);
            File.Copy(Path.Combine(away, "01.mp3"), At("专辑", "01.mp3"));
            File.SetLastWriteTimeUtc(At("专辑", "01.mp3"), File.GetLastWriteTimeUtc(Path.Combine(away, "01.mp3")));
            foreach (var name in new[] { "04.mp3", "05.mp3" }) Write(At("专辑", name), $"{name}，第二张里的，也短一点");
            await IdentifyAsync(album, isScan: true);
            before = await ReadRowAsync(album);
            isElsewhere = false;
            return AudioWork("第一张", "1");
        };
        var task = await SubmitAsync(album);
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal(["专辑 = 第二张"], await RowsAsync());
        Assert.Equal(before, await ReadRowAsync(album));
        Assert.False(IsSuccessful(task));
    }

    /// <summary>轮到的时候那一首不在了，问站点的时候又放进来另一首，后台识别了。用户选的编号说的不是它，不能盖掉它的候选。</summary>
    /// <param name="isDisconnected">那一首所在的盘断开了，之后接上的是另一块，同样的位置上有另一首。不知道它是不是真的不在了，照样识别，结果不能记到另一首头上。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FileMissingWhenItsTurnComes_TheNumberIsNotUsedForWhatIsPutThereLater(bool isDisconnected)
    {
        if (!CanProve) return;
        var (song, disk) = (Write(At("盘", "A.mp3"), "作品"), At("盘"));
        Write(At("盘", "说明.txt"), "这里还有别的");
        var task = await SubmitAsync(song, options: PickNumber());
        if (isDisconnected)
        {
            MoveFolder(disk, Folder + "-断开的盘");
            Directory.CreateDirectory(disk);
        }
        else File.Move(song, Folder + "-别处.mp3");
        var (isAsked, before) = (false, default((int, string, string?, int?, DateTime?, string?)));
        Website.RespondAsync = async (_, _) =>
        {
            if (isAsked) return AudioWork("另一首", "2");
            isAsked = true;
            Write(song, "另一块盘上的");
            await Runner.ExecuteTaskAsync(await ScanOnceAsync(song, folder: disk), null);
            before = await ReadRowAsync(song);
            return AudioWork("用户选的", "1");
        };
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal(isDisconnected, isAsked);
        Assert.Equal(isDisconnected ? ["盘/A.mp3 = 另一首"] : [], await RowsAsync());
        if (isDisconnected) Assert.Equal(before, await ReadRowAsync(song));
        Assert.False(IsSuccessful(task));
    }

    /// <summary>还在排队的时候，文件夹换成了另一张专辑，或者里面换了。用户选的编号说的是原来那一张，不能用。里面只是又放进来几首、改过标签的照样算。</summary>
    /// <param name="how">folder 是文件夹整个换掉了，alike 也是，里面的文件大小和时间还碰巧都一样。refilled 是只换了里面的，renamed 也是，三首换成了另外三首，大小和时间碰巧都一样，叫别的名字。restocked 同上，名字也一样。retagged 是重新保存过一首，patched 是换掉了不是最大的一首，grown 是又放进来一首。</param>
    /// <param name="identities">same moment 是差不多同时创建的，创建时间一点不差，只有编号不一样。</param>
    /// <param name="isScanned">后台已经识别了现在的这一张。</param>
    [Theory]
    [InlineData("folder", "", false)]
    [InlineData("folder", "", true)]
    [InlineData("folder", "none", false)]
    [InlineData("folder", "none", true)]
    [InlineData("folder", "reused place", false)]
    [InlineData("alike", "none", false)]
    [InlineData("alike", "none", true)]
    [InlineData("alike", "reused place", true)]
    [InlineData("refilled", "", false)]
    [InlineData("refilled", "", true)]
    [InlineData("refilled", "none", false)]
    [InlineData("renamed", "", false)]
    [InlineData("renamed", "", true)]
    [InlineData("renamed", "none", true)]
    [InlineData("restocked", "", false)]
    [InlineData("restocked", "", true)]
    [InlineData("restocked", "same moment", true)]
    [InlineData("retagged", "", false)]
    [InlineData("retagged", "", true)]
    [InlineData("retagged", "none", false)]
    [InlineData("patched", "none", false)]
    [InlineData("grown", "", true)]
    [InlineData("grown", "none", true)]
    public async Task AlbumChangedWhileQueued_TheNumberIsUsedOnlyIfItIsStillTheSame(string how, string identities, bool isScanned)
    {
        if (identities == "same moment") CreateAtTheSameMoment();
        else if (identities.Length > 0) Mount(identities);
        if (identities is "" or "same moment" && !CanProve) return;
        var (album, away, isReplaced) = (At("专辑"), Folder + "-别处", how is "folder" or "alike" or "refilled" or "renamed" or "restocked");
        foreach (var name in new[] { "01.mp3", "02.mp3", "03.mp3" }) Write(At("专辑", name), $"{name}，第一张");
        Write(At("说明.txt"), "这里还有别的");
        var task = await SubmitAsync(album, options: PickNumber());
        if (how is "folder" or "alike") MoveFolder(album, away);
        if (how is "refilled" or "renamed" or "restocked") foreach (var file in Directory.GetFiles(album)) File.Move(file, Path.Combine(Directory.CreateDirectory(away).FullName, Path.GetFileName(file)));
        await Task.Delay(20);
        if (how is "alike" or "renamed" or "restocked")
            foreach (var file in Directory.GetFiles(away)) File.SetLastWriteTimeUtc(Write(At("专辑", (how == "renamed" ? "新" : "") + Path.GetFileName(file)), $"{Path.GetFileName(file)}，第二张"), File.GetLastWriteTimeUtc(file));
        else if (isReplaced) Write(At("专辑", "01.mp3"), "另一张，只有这一首，长得多，长得多");
        if (how == "retagged") Retag(At("专辑", "01.mp3"));
        if (how == "patched") Write(At("专辑", "03.mp3"), "音质更好的一首");
        if (how == "grown") Write(At("专辑", "04.mp3"), "后来放进来的一首，长一些");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("自动猜的", "2"));
        if (isScanned) await IdentifyAsync(album, isScan: true);
        var before = isScanned ? await ReadRowAsync(album) : default;
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("用户选的", "1"));
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal(!isReplaced ? ["专辑 = 用户选的"] : isScanned ? ["专辑 = 自动猜的"] : [], await RowsAsync());
        if (isReplaced && isScanned) Assert.Equal(before, await ReadRowAsync(album));
        Assert.Equal(!isReplaced, IsSuccessful(task));
    }

    /// <summary>里面改了一大半，还是那一部：每一首都重新存过，或者 WAV、MP3 两种都有的，删掉了大的那一种。用户选的照样算。</summary>
    /// <param name="how">retagged 是每一首都重新存过，文件的标识都换了。trimmed 是删掉了大的那一种，剩下的原来就有。</param>
    /// <param name="isQueued">还没有轮到的时候改的，用户指定了编号。不然是问站点的时候改的，后台也识别过。</param>
    [Theory]
    [InlineData("retagged", "", true)]
    [InlineData("retagged", "", false)]
    [InlineData("trimmed", "", true)]
    [InlineData("trimmed", "", false)]
    [InlineData("trimmed", "none", true)]
    [InlineData("trimmed", "none", false)]
    public async Task AlbumMostlyChanged_IsStillTheOneTheUserClicked(string how, string identities, bool isQueued)
    {
        if (identities.Length > 0) Mount(identities);
        else if (!CanProve) return;
        for (var i = 1; i <= 3; i++)
        {
            Write(At("专辑", $"0{i}.mp3"), new string((char)('a' + i), 1000 + i));
            if (how == "trimmed") Write(At("专辑", $"0{i}.wav"), new string((char)('A' + i), 9000 + i));
        }
        Write(At("说明.txt"), "这里还有别的");
        var isElsewhere = false;
        Website.RespondAsync = async (_, _) =>
        {
            if (isElsewhere) return AudioWork("自动猜的", "2");
            if (!isQueued) await ChangeAsync();
            return AudioWork("用户选的", "1");
        };
        var task = await SubmitAsync(At("专辑"), options: isQueued ? PickNumber() : null);
        if (isQueued) await ChangeAsync();
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal(["专辑 = 用户选的"], await RowsAsync());
        Assert.True(IsSuccessful(task));

        async Task ChangeAsync()
        {
            await Task.Delay(20);
            foreach (var file in Directory.GetFiles(At("专辑"), how == "trimmed" ? "*.wav" : "*.mp3"))
                if (how == "trimmed") File.Delete(file);
                else File.Move(Write(file + ".tmp", "新的标签" + File.ReadAllText(file)), file, overwrite: true);
            isElsewhere = true;
            await IdentifyAsync(At("专辑"), isScan: true);
            isElsewhere = false;
        }
    }

    /// <summary>文件夹还是那一个，里面暂时换成了另一张专辑，后台识别了，用户的又放了回来。候选说的是另一张，只看文件夹是不是那一个会认错。</summary>
    /// <param name="isAlike">另一张的每一首都叫一样的名字，长度和时间也碰巧一样，只看这些也会认错。</param>
    /// <param name="identities">none 是存储不提供标识，network 是网络盘，标识证明得了，也取内容的样本。</param>
    [Theory]
    [InlineData("queued")]
    [InlineData("asking")]
    [InlineData("writing")]
    [InlineData("queued", true)]
    [InlineData("asking", true)]
    [InlineData("writing", true)]
    [InlineData("asking", true, "none")]
    [InlineData("writing", true, "none")]
    [InlineData("asking", true, "network")]
    [InlineData("writing", true, "network")]
    public async Task AnotherAlbumPutInTheFolderForAWhile_KeepsItsCandidate(string when, bool isAlike = false, string identities = "")
    {
        _storage.IsOnNetwork = identities == "network";
        if (identities == "none") Mount(identities);
        else if (!CanProve) return;
        var (album, away) = (At("专辑"), Folder + "-第一张");
        foreach (var name in new[] { "01.mp3", "02.mp3" }) Write(At("专辑", name), $"{name}，第一张");
        Write(At("说明.txt"), "这里还有别的");
        var before = default((int, string, string?, int?, DateTime?, string?));
        Website.RespondAsync = async (_, _) =>
        {
            if (when == "asking") await ElsewhereAsync();
            else if (when == "writing") _beforeWriting = ElsewhereAsync;
            return AudioWork("用户选的", "1");
        };
        var task = await SubmitAsync(album);
        if (when == "queued") await ElsewhereAsync();
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal(["专辑 = 第二张"], await RowsAsync());
        await AssertOnlyDoubtedAsync(before, album);
        Assert.False(IsSuccessful(task));

        async Task ElsewhereAsync()
        {
            MoveInside(album, away);
            await Task.Delay(20); // 创建时间没有那么细，再快的话标识说不清是不是同一个
            if (isAlike) foreach (var file in Directory.GetFiles(away)) File.SetLastWriteTimeUtc(Write(At("专辑", Path.GetFileName(file)), File.ReadAllText(file).Replace("第一张", "第二张")), File.GetLastWriteTimeUtc(file));
            else foreach (var name in new[] { "11.mp3", "12.mp3" }) Write(At("专辑", name), $"{name}，第二张里的，完全不一样，长得多");
            var respond = Website.RespondAsync;
            Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("第二张", "2"));
            await IdentifyAsync(album, isScan: true);
            Website.RespondAsync = respond;
            before = await ReadRowAsync(album);
            MoveInside(album, Folder + "-第二张");
            MoveInside(away, album);
        }

        static void MoveInside(string from, string to)
        {
            Directory.CreateDirectory(to);
            foreach (var file in Directory.GetFiles(from)) File.Move(file, Path.Combine(to, Path.GetFileName(file)));
        }
    }

    /// <summary>往网络盘上拷的时候，常常先占好全部的地方再写，大小一直不变，还没有写到的地方都是 0。用户这时就点了识别，拷完了还是那一个。</summary>
    /// <param name="identities">见 <see cref="WorkStillBeingCopied_TheUsersResultWins"/>。</param>
    /// <param name="isQueued">还没有轮到的时候拷完的，用户指定了编号。</param>
    [Theory]
    [InlineData("none", true)]
    [InlineData("none", false)]
    [InlineData("none", true, true)]
    [InlineData("reused name", true)]
    [InlineData("network", true)]
    [InlineData("network", false, true)]
    public async Task WorkWhoseSpaceWasReservedFirst_IsStillTheSameOnceItIsWritten(string identities, bool isQueued, bool isFolder = false)
    {
        if (identities == "network" && HasWindowsIdentities) return;
        _storage.IsOnNetwork = identities == "network";
        Mount(identities == "network" ? "" : identities);
        var (path, song) = isFolder ? (At("专辑"), At("专辑", "01.mp3")) : (At("A.mp3"), At("A.mp3"));
        var content = new byte[100_000];
        new Random(1).NextBytes(content);
        Write(song, "");
        File.WriteAllBytes(song, [.. content[..40_000], .. new byte[60_000]]);
        var isElsewhere = false;
        Website.RespondAsync = async (_, _) =>
        {
            if (isElsewhere) return Answer("matched", "自动猜的");
            if (!isQueued) await FinishAsync();
            return Answer("matched", "用户选的");
        };
        var task = await SubmitAsync(path, options: isQueued ? PickNumber() : null);
        if (isQueued) await FinishAsync();
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal([$"{Path.GetFileName(path)} = 用户选的"], await RowsAsync());

        async Task FinishAsync()
        {
            await Task.Delay(20);
            using (var file = new FileStream(song, FileMode.Open, FileAccess.Write))
            {
                file.Position = 40_000;
                file.Write(content, 40_000, 60_000);
            }
            if (identities == "network") ForgetIdentities("creation time");
            isElsewhere = true;
            await IdentifyAsync(path, isScan: true);
            isElsewhere = false;
        }
    }

    /// <summary>后台识别的就是用户点的这一个，结果正等着写的时候它又变了：改了名，或者重新存过标签。标识证明不了的存储上，再到磁盘上核对已经看不出来了，可是两边那时看到的一模一样，照样以用户选的为准。</summary>
    [Theory]
    [InlineData("renamed", "none")]
    [InlineData("renamed", "none", true)]
    [InlineData("renamed", "reused name")]
    [InlineData("retagged", "none")]
    [InlineData("retagged", "reused name")]
    public async Task SameFileScannedAndThenChanged_TheUsersResultWins(string how, string identities, bool isFolder = false)
    {
        Mount(identities);
        var (path, song) = isFolder ? (At("A"), At("A", "01.mp3")) : (At("A.mp3"), At("A.mp3"));
        Write(song, "作品");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) =>
        {
            _beforeWriting = async () =>
            {
                Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "自动猜的"));
                await IdentifyAsync(path, isScan: true);
                if (how == "renamed") MoveFolder(path, isFolder ? At("B") : At("B.mp3"));
                else File.WriteAllText(song, "改过标签的作品");
            };
            return Task.FromResult(Answer("matched", "用户选的"));
        };
        var task = await SubmitAsync(path);
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal([$"{(how == "retagged" ? "A.mp3" : isFolder ? "B" : "B.mp3")} = 用户选的"], await RowsAsync());
        Assert.True(IsSuccessful(task));
    }

    /// <summary>问站点的时候两首互换了名字，用户把换上来的那一首入了库，用的就是原来登记的那一条。旧任务的结果说的不是它，不能说成“已入库”。能找到点的那一首的，照新的名字记。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(true, "none")]
    public async Task AnotherSongImportedOnTheSameRecord_IsNotReportedAsTheResult(bool isThere, string identities = "")
    {
        if (identities.Length > 0) Mount(identities);
        else if (!CanProve) return;
        var (song, other) = (Write(At("A.mp3"), "第一首"), At("B.mp3"));
        Write(At("说明.txt"), "这里还有别的");
        await Task.Delay(20);
        Write(other, "第二首，早就在这里了");
        await IdentifyAsync(song);
        Website.RespondAsync = async (_, _) =>
        {
            if (File.ReadAllText(song) == "第一首")
            {
                Swap(song, other);
                await ImportAsync(song, "第二首");
                if (!isThere) File.Move(other, Folder + "-别处.mp3");
            }
            return Answer("matched", "用户选的");
        };
        var task = await SubmitAsync(song);
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal(isThere ? ["A.mp3 = 第二首", "B.mp3 = 用户选的"] : ["A.mp3 = 第二首"], await RowsAsync());
        Assert.Equal(isThere, IsSuccessful(task));
    }

    /// <summary>同上，文件夹没有换，用户把里面现在的入了库。换成了另一张的，不能说成这次识别的已经入了库，只看文件夹是不是那一个、每一首有多长会认错。只有一首重新存过的还是那一张。</summary>
    /// <param name="what">other 是完全不一样的一张，alike 是每一首都一样长、时间也一样的一张，retagged 是还是那一张。</param>
    [Theory]
    [InlineData("other", "")]
    [InlineData("alike", "")]
    [InlineData("alike", "none")]
    [InlineData("retagged", "")]
    [InlineData("retagged", "none")]
    public async Task AlbumImportedInTheSameFolderMeanwhile_IsTheResultOnlyIfItIsTheSame(string what, string identities)
    {
        if (identities.Length > 0) Mount(identities);
        else if (!CanProve) return;
        foreach (var name in new[] { "01.mp3", "02.mp3", "03.mp3" }) Write(At("专辑", name), $"{name}，第一张");
        Website.RespondAsync = async (_, _) =>
        {
            await Task.Delay(20);
            if (what == "retagged") Retag(At("专辑", "03.mp3"));
            else
                foreach (var file in Directory.GetFiles(At("专辑")))
                {
                    var modified = File.GetLastWriteTimeUtc(file);
                    File.Delete(file);
                    if (what == "alike") File.SetLastWriteTimeUtc(Write(file, $"{Path.GetFileName(file)}，第二张"), modified);
                }
            if (what == "other") Write(At("专辑", "11.mp3"), "第二张里的，完全不一样，长得多");
            await ImportAsync(At("专辑"), "用户填的");
            return Answer("matched", "用户选的");
        };
        var task = await SubmitAsync(At("专辑"));
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal(["专辑 = 用户填的"], await RowsAsync());
        Assert.Equal(what == "retagged", IsSuccessful(task));
    }

    /// <summary>里面文件特别多的，提交的时候等不到列完，在后台接着看。轮到的时候照样和那时看到的比，里面换过的不能用他选的编号。</summary>
    [Fact]
    public async Task AlbumThatTakesLongToList_IsStillComparedWithWhatTheUserClicked()
    {
        foreach (var name in new[] { "01.mp3", "02.mp3" }) Write(At("专辑", name), $"{name}，第一张");
        using var isListed = new ManualResetEventSlim();
        _storage.AlterListing = source =>
        {
            isListed.Wait(TimeSpan.FromSeconds(30));
            return source;
        };
        var task = await SubmitAsync(At("专辑"), options: IdentificationOptions.CreateManual(Website.Definition.Name, "1")).WaitAsync(TimeSpan.FromSeconds(20)); // 没有等它列完
        var seeing = Assert.IsType<SingleSourceIdentificationTask>(Root.GetRequiredService<TaskMetadataStore>().Find(task)!.Task).Trail!.Asked!;
        Assert.False(seeing.IsCompleted);
        isListed.Set();
        await seeing;
        _storage.AlterListing = null;
        foreach (var file in Directory.GetFiles(At("专辑"))) File.Delete(file);
        Write(At("专辑", "01.mp3"), "另一张，只有这一首，长得多，长得多");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Empty(await RowsAsync());
        Assert.False(IsSuccessful(task));
    }

    /// <summary>同上，后台识别新的这一首没有匹配上，看上去和以前一样，还是待识别列表里的那一条。旧任务的结果说的也不是它，记着的文件也还是新的这一首。</summary>
    /// <param name="answer">旧任务的结果，见 <see cref="Answer"/>。</param>
    [Theory]
    [InlineData("matched")]
    [InlineData("imported")]
    [InlineData("unmatched")]
    public async Task FileReplacedMeanwhile_TheUnmatchedNewOneIsNotTakenForTheOld(string answer)
    {
        var (song, away) = (Write(At("A.mp3"), "作品"), Path.Combine(Folder + "-别处", "A.mp3"));
        Directory.CreateDirectory(Path.GetDirectoryName(away)!);
        await IdentifyAsync(song);
        var (isElsewhere, before) = (false, default((int, string, string? FileKey, int?, DateTime?, string?)));
        Website.RespondAsync = async (_, _) =>
        {
            if (isElsewhere) return null;
            isElsewhere = true;
            File.Move(song, away);
            Write(song, "新放进来的，长得多");
            await Use<MediaDbContext>().RunAsync(db => db.MediaSources.ExecuteUpdateAsync(set => set.SetProperty(s => s.SiteFailures, new List<SiteFailure> { SiteFailure.Storage })));
            await IdentifyAsync(song, isScan: true);
            before = await ReadRowAsync(song);
            Assert.True(SeenFile.HasSameContent(before.FileKey, song));
            isElsewhere = false;
            return Answer(answer);
        };
        await IdentifyAsync(song, isImported: answer == "imported");
        Assert.Equal(["A.mp3 = "], await RowsAsync());
        Assert.Equal(before, await ReadRowAsync(song));
    }

    /// <summary>用户在对话框里核对过，认定换上来的这一个还是这部作品。后台这期间也看过它、没有匹配上，不能因此一直入不了库。</summary>
    [Fact]
    public async Task ReplacedFileTheUserAccepts_IsImportedAlthoughTheScanSawItLater()
    {
        var song = Write(At("A.mp3"), "作品");
        await IdentifyAsync(song);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = Assert.IsType<IdentificationOutcome.Matched>((await Use<FilesService>().RunAsync(s => s.IdentifyForPreviewAsync(song, options: null))).Outcome).Draft;
        File.Move(Write(Folder + "-新的.mp3", "换上来的更好的版本，长得多"), song, overwrite: true);
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(null);
        await Use<MediaDbContext>().RunAsync(db => db.MediaSources.ExecuteUpdateAsync(set => set.SetProperty(s => s.SiteFailures, new List<SiteFailure> { SiteFailure.Storage })));
        await IdentifyAsync(song, isScan: true);
        Assert.True(SeenFile.HasSameContent((await ReadRowAsync(song)).FileKey, song));
        Assert.True((await Assert.ThrowsAsync<MediaConflictException>(() => Use<FilesService>().RunAsync(s => s.CommitAsync(draft)))).IsFileReplaced);
        draft.IsFileAccepted = true;
        await Use<FilesService>().RunAsync(s => s.CommitAsync(draft));
        Assert.Equal(["A.mp3 = A"], await RowsAsync());
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>专辑的文件夹还是那一个，里面的可能都换过了，也可能只是又放进来几首、改过标签。换过了的才不能盖掉。</summary>
    /// <param name="what">这期间里面怎么变的：refilled 是换成了另一张，grown 是又放进来几首，retagged 是重新保存过最大的那一首，edited 是在原处改了它。</param>
    [Theory]
    [InlineData("refilled")]
    [InlineData("grown")]
    [InlineData("retagged")]
    [InlineData("edited")]
    public async Task AlbumChangedMeanwhile_TheUsersResultWinsOnlyIfItIsStillTheSame(string what)
    {
        foreach (var (name, content) in new[] { ("01.mp3", "最长的一首，比后面两首都长，可是没有它们合起来长"), ("02.mp3", "第二首，短一些，和第三首合起来就长了"), ("03.mp3", "第三首，也短一些，合起来更长") }) Write(At("专辑", name), content);
        if (what == "retagged" && !CanProve) return; // 编号会给别的文件用的，分不出是不是换过
        var (isElsewhere, before) = (false, default((int, string, string?, int?, DateTime?, string?)));
        Website.RespondAsync = async (_, _) =>
        {
            if (isElsewhere) return AudioWork("自动猜的", "2");
            isElsewhere = true;
            if (what == "refilled")
            {
                foreach (var file in Directory.GetFiles(At("专辑"))) File.Delete(file);
                Write(At("专辑", "01.mp3"), "另一张专辑，里面的完全不一样，也长得多，长得多");
            }
            else if (what == "grown") Write(At("专辑", "00.mp3"), "后来放进来的一首，比原来的几首都长，可是没有它们加起来长");
            else if (what == "retagged") Retag(At("专辑", "01.mp3"));
            else WriteMore(At("专辑", "01.mp3"), "，接着写的");
            await IdentifyAsync(At("专辑"), isScan: true);
            before = await ReadRowAsync(At("专辑"));
            Assert.NotNull(before.Item4);
            isElsewhere = false;
            return AudioWork("用户选的", "1");
        };
        await IdentifyAsync(At("专辑"));
        Assert.Equal([what == "refilled" ? "专辑 = 自动猜的" : "专辑 = 用户选的"], await RowsAsync());
        if (what == "refilled") Assert.Equal(before, await ReadRowAsync(At("专辑")));
    }

    /// <summary>反过来，还是同一个文件，存储不提供标识、或者标识证明不了的，内容的样本也看得出来，照样以用户选的为准。</summary>
    [Theory]
    [InlineData("none", true)]
    [InlineData("none", false)]
    [InlineData("reused name", true)]
    public async Task WorkTheUserPicked_ReplacesTheAutomaticCandidateWithoutIdentities(string identities, bool isMatched)
    {
        Mount(identities);
        Write(At("A.mp3"), "作品");
        var isElsewhere = false;
        Website.RespondAsync = async (_, _) =>
        {
            if (isElsewhere) return isMatched ? AudioWork("自动猜的", "2") : null;
            isElsewhere = true;
            await IdentifyAsync(At("A.mp3"), isScan: true);
            isElsewhere = false;
            return AudioWork("用户选的", "1");
        };
        var task = await SubmitAsync(At("A.mp3"));
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal(["A.mp3 = 用户选的"], await RowsAsync());
        Assert.True(Runner.GetExecutionHistory().Single(item => item.TaskId == task).Success);
    }

    /// <summary>还在往里拷，用户就点了识别，扫描也看过它。里面的都还是原来那些，只是写长了、又放进来了别的，用户选的照样算。</summary>
    /// <param name="what">
    /// growing 是第一首写长了、又来了更大的第二首。many 是又来了十几首更大的，记着的十首一首都不剩。video 是最后来的是一段视频，整部按视频算，记着的只有视频了。file 是单个文件写长了。
    /// </param>
    /// <param name="isMatched">扫描识别出了候选，不然是没有匹配上。</param>
    /// <param name="identities">
    /// none 是存储不提供标识，reused name 是标识证明不了，network 是 Samba，往里写的时候创建时间也会变。renumbered 是 Linux、macOS 上的 FAT32、exFAT，编号过一会儿就变。都靠点识别的时候取的样本认。
    /// </param>
    /// <param name="isQueued">还没有轮到的时候写长的，用户指定了编号。</param>
    [Theory]
    [InlineData("growing", true)]
    [InlineData("growing", false)]
    [InlineData("growing", true, "none")]
    [InlineData("growing", false, "reused name")]
    [InlineData("many", true)]
    [InlineData("many", false)]
    [InlineData("many", true, "none")]
    [InlineData("video", true)]
    [InlineData("video", false)]
    [InlineData("file", true)]
    [InlineData("file", true, "none")]
    [InlineData("file", true, "reused name")]
    [InlineData("file", true, "network")]
    [InlineData("growing", true, "", true)]
    [InlineData("growing", false, "none", true)]
    [InlineData("many", true, "none", true)]
    [InlineData("video", true, "", true)]
    [InlineData("file", true, "", true)]
    [InlineData("file", true, "none", true)]
    [InlineData("file", false, "reused name", true)]
    [InlineData("file", true, "network", true)]
    [InlineData("file", true, "renumbered", true)]
    [InlineData("growing", true, "renumbered", true)]
    [InlineData("growing", true, "renumbered")]
    public async Task WorkStillBeingCopied_TheUsersResultWins(string what, bool isMatched, string identities = "", bool isQueued = false)
    {
        if (identities is "network" or "renumbered" && HasWindowsIdentities) return; // 那里网络盘、FAT32 的标识另外算
        (_storage.IsOnNetwork, _storage.IsRenumbering) = (identities == "network", identities == "renumbered");
        if (identities is not ("" or "renumbered")) Mount(identities == "network" ? "" : identities);
        var (path, song) = what == "file" ? (At("A.mp3"), At("A.mp3")) : (At("专辑"), At("专辑", "01.mp3"));
        Write(song, "只拷了一点");
        for (var i = 2; what == "many" && i <= 12; i++) Write(At("专辑", $"{i:D2}.mp3"), new string('x', 20 + i));
        var isElsewhere = false;
        Website.RespondAsync = async (_, _) =>
        {
            if (isElsewhere) return Answer(isMatched ? "matched" : "unmatched", "自动猜的");
            if (!isQueued) await GrowAsync();
            return Answer("matched");
        };
        var task = await SubmitAsync(path, options: isQueued ? PickNumber() : null);
        if (isQueued) await GrowAsync();
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal([$"{Path.GetFileName(path)} = A"], await RowsAsync());
        Assert.True(IsSuccessful(task));

        async Task GrowAsync()
        {
            isElsewhere = true;
            if (what is "growing" or "file") WriteMore(song, "，现在第一首拷完了");
            if (identities == "network") ForgetIdentities("creation time");
            if (identities == "renumbered") ForgetIdentities("number");
            if (what == "growing") Write(At("专辑", "02.mp3"), "第二首，比第一首长得多，长得多，长得多，长得多，长得多，长得多");
            if (what == "video") Write(At("专辑", "特典.mp4"), "花絮");
            for (var i = 13; what == "many" && i <= 24; i++) Write(At("专辑", $"{i:D2}.mp3"), new string('x', 20 + i));
            await IdentifyAsync(path, isScan: true);
            isElsewhere = false;
        }
    }

    /// <summary>同上，核对过还是它，正要写的那一下里面又换成了另一张，后台也识别了。核对的不是这一张，不能盖掉。</summary>
    [Fact]
    public async Task AlbumReplacedRightAfterItWasChecked_KeepsItsCandidate()
    {
        Write(At("专辑", "01.mp3"), "第一首");
        var (isElsewhere, before) = (false, default((int, string, string?, int?, DateTime?, string?)));
        Website.RespondAsync = async (_, _) =>
        {
            if (isElsewhere) return Answer("matched", "自动猜的");
            await ElsewhereAsync(() => Write(At("专辑", "02.mp3"), "第二首，比第一首长得多，长得多"));
            _beforeWriting = () =>
            {
                _beforeWriting = () => ElsewhereAsync(() =>
                {
                    foreach (var file in Directory.GetFiles(At("专辑"))) File.Delete(file);
                    Write(At("专辑", "01.mp3"), "另一张专辑，里面的完全不一样");
                });
                return Task.CompletedTask;
            };
            return Answer("matched");
        };
        await IdentifyAsync(At("专辑"));
        Assert.Null(_beforeWriting);
        Assert.Equal(["专辑 = 自动猜的"], await RowsAsync());
        Assert.Equal(before, await ReadRowAsync(At("专辑")));

        async Task ElsewhereAsync(Action change)
        {
            isElsewhere = true;
            change();
            await RemoveAutomaticAsync();
            await IdentifyAsync(At("专辑"), isScan: true);
            isElsewhere = false;
            before = await ReadRowAsync(At("专辑"));
        }

        // 有了候选的扫描不再看，去掉了才会重新识别
        Task RemoveAutomaticAsync() => Use<MediaDbContext>().RunAsync(async db =>
        {
            await db.PendingIdentifications.ExecuteDeleteAsync();
            return await db.MediaSources.ExecuteUpdateAsync(set => set.SetProperty(s => s.Identified, false));
        });
    }

    /// <summary>还在写的时候用户就点了识别，写完了扫描也看过，两边都没有匹配上。记着的是后来看到的，不能换回写了一半的。</summary>
    [Fact]
    public async Task FileSeenLaterByTheScan_StaysAsTheScanSawIt()
    {
        var song = Write(At("A.mp3"), "只拷了一点");
        var isElsewhere = false;
        Website.RespondAsync = async (_, _) =>
        {
            if (isElsewhere) return null;
            isElsewhere = true;
            WriteMore(song, "，现在拷完了");
            await IdentifyAsync(song, isScan: true);
            return null;
        };
        await IdentifyAsync(song);
        Assert.Equal(["A.mp3 = "], await RowsAsync());
        Assert.True(SeenFile.HasSameContent((await ReadRowAsync(song)).FileKey, song));
    }

    /// <summary>
    /// 问站点的时候这一首改了名，原来的名字上又放进来另一首：重新编了号，或者两首互换了名字。结果跟着这一首走，不能记到换上来的那一首头上。
    /// </summary>
    /// <param name="how">new 是刚放进来的，swapped 是互换了名字。backup 是改标签的软件，原来的留作备份，写好的放回原来的名字上，这时结果留在原来的名字上，记着的是写好的那一个。</param>
    /// <param name="when">queued 是还没有轮到的时候，asking 是问站点的时候，writing 是正要写进去的时候。</param>
    /// <param name="isKnown">本来就在待识别列表里。</param>
    /// <param name="identities">none 是存储不提供标识，靠点识别时取的样本认。</param>
    /// <param name="isManual">用户指定了编号。</param>
    [Theory]
    [InlineData("new", "asking")]
    [InlineData("new", "asking", true)]
    [InlineData("new", "writing")]
    [InlineData("new", "queued")]
    [InlineData("new", "queued", true)]
    [InlineData("swapped", "asking")]
    [InlineData("swapped", "writing", true)]
    [InlineData("swapped", "queued")]
    [InlineData("backup", "asking")]
    [InlineData("backup", "queued")]
    [InlineData("renamed", "queued")]
    [InlineData("renamed", "queued", true)]
    [InlineData("new", "queued", false, "none")]
    [InlineData("swapped", "queued", false, "none")]
    [InlineData("backup", "queued", false, "none")]
    [InlineData("renamed", "queued", false, "none")]
    [InlineData("new", "asking", false, "none")]
    [InlineData("new", "writing", true, "none")]
    [InlineData("swapped", "asking", true, "none")]
    [InlineData("swapped", "writing", false, "none")]
    [InlineData("backup", "asking", false, "none")]
    [InlineData("new", "queued", false, "", true)]
    [InlineData("swapped", "queued", true, "", true)]
    [InlineData("backup", "queued", false, "", true)]
    [InlineData("backup", "queued", false, "none", true)]
    [InlineData("renamed", "queued", true, "", true)]
    [InlineData("renamed", "queued", false, "none", true)]
    [InlineData("B.flac", "queued", false, "", true)]
    [InlineData("A.flac", "queued", false, "", true)]
    [InlineData("B.flac", "queued", true, "none", true)]
    [InlineData("B.flac", "asking")]
    [InlineData("B.flac", "writing")]
    [InlineData("new", "writing", false, "", false, true)]
    [InlineData("swapped", "writing", true, "", false, true)]
    [InlineData("backup", "writing", false, "", false, true)]
    public async Task AnotherSongPutAtTheOldName_TheResultFollowsTheFirst(string how, string when, bool isKnown = false, string identities = "", bool isManual = false, bool isImported = false)
    {
        if (identities.Length > 0) Mount(identities);
        else if (!CanProve) return; // 标识说不清的，看上去像是改过标签
        var (song, other) = (Write(At("A.mp3"), "第一首"), At(how.EndsWith(".flac") ? how : "B.mp3"));
        Write(At("说明.txt"), "这里还有别的");
        if (how == "swapped") Write(other, "第二首，早就在这里了");
        if (isKnown) await IdentifyAsync(song);
        var isDone = false;
        Website.RespondAsync = (_, _) =>
        {
            if (!isDone && when == "writing") _beforeWriting = () => { Change(); return Task.CompletedTask; };
            else if (!isDone && when == "asking") Change();
            isDone = true;
            return Task.FromResult(Answer("matched"));
        };
        var task = await SubmitAsync(song, options: isManual ? PickNumber() : null, isImported: isImported);
        if (when == "queued") Change();
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal([$"{(how == "backup" ? "A.mp3" : Path.GetFileName(other))} = A"], await RowsAsync());
        var row = await ReadRowAsync(how == "backup" ? song : other);
        Assert.True(SeenFile.HasSameContent(row.FileKey, row.Path) || isImported && how == "backup");
        Assert.Equal(isImported ? 1 : 0, await CountMediasAsync());

        void Change()
        {
            if (how == "swapped") Swap(song, other);
            else if (how == "renamed") MoveFolder(song, other);
            else
            {
                MoveFolder(song, how == "backup" ? At("A.mp3.bak") : other);
                Write(song, how == "backup" ? "改过标签的第一首" : "第二首，后来放进来的"); // 标签在开头
            }
        }
    }

    /// <summary>原来的那一个还在，原来的名字上又有了一个。看它现在叫什么，分清是改标签的软件留的备份、写好的放了回来，还是用户改了名、又放进来另一首。叫的名字说不清的，编号不能用。</summary>
    /// <param name="expected">编号记在哪一个上，说不清的为空。</param>
    [Theory]
    [InlineData("A.mp3.bak", "A.mp3")]
    [InlineData("A.mp3_original", "A.mp3")]
    [InlineData("A.mp3~", "A.mp3")]
    [InlineData("a.old", "A.mp3")]
    [InlineData("A.m4a", "A.m4a")]
    [InlineData("A.bak.mp3", "A.bak.mp3")]
    [InlineData("A.opus", null)]
    [InlineData("B.bak", null)]
    [InlineData("AB.bak", null)]
    [InlineData("A2.old", null)]
    public async Task OriginalKeptUnderAnotherName_IsABackupOnlyIfItIsCalledLikeOne(string name, string? expected)
    {
        if (!CanProve) return;
        var song = Write(At("A.mp3"), "第一首");
        Write(At("说明.txt"), "这里还有别的");
        var task = await SubmitAsync(song, options: PickNumber());
        MoveFolder(song, At(name));
        await Task.Delay(20);
        Write(song, "改过标签的第一首，或者另一首");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal(expected == null ? [] : [$"{expected} = A"], await RowsAsync());
        Assert.Equal(expected != null, IsSuccessful(task));
    }

    /// <summary>旁边早就有一份扩展名不一样的硬链接、拷出来的一份，不是改标签的软件留的备份。原来的名字上换成了另一首，用户选的编号不能用在它上面，记在一模一样的那一份上。</summary>
    [Theory]
    [InlineData("link", "")]
    [InlineData("copy", "none")]
    public async Task CopyThatWasAlwaysBesideIt_IsNotTakenForABackup(string kind, string identities)
    {
        if (identities.Length > 0) Mount(identities);
        else if (!CanProve) return;
        var (song, other) = (Write(At("A.mp3"), "第一首"), At("A.old"));
        if (kind == "link" && !HardLink(song, other)) return;
        if (kind == "copy") File.Copy(song, other);
        File.SetLastWriteTimeUtc(other, File.GetLastWriteTimeUtc(song));
        var task = await SubmitAsync(song, options: IdentificationOptions.CreateManual(Website.Definition.Name, "1"));
        File.Move(song, Folder + "-别处.mp3");
        Write(song, "第二首，后来放进来的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal(["A.old = A"], await RowsAsync());
    }

    /// <summary>改标签的软件把原来的留作备份，写好的放了回来，旁边又早就有一份一模一样的。备份不是它改的名，结果留在写好的那一个上。</summary>
    [Theory]
    [InlineData("link", "", "queued")]
    [InlineData("link", "", "asking")]
    [InlineData("copy", "none", "queued")]
    [InlineData("copy", "none", "asking")]
    public async Task BackupBesideAnIdenticalCopy_TheResultStaysOnTheSong(string kind, string identities, string when)
    {
        if (identities.Length > 0) Mount(identities);
        else if (!CanProve) return;
        var (song, copy) = (Write(At("A.mp3"), "第一首"), At("B.mp3"));
        if (kind == "link" && !HardLink(song, copy)) return;
        if (kind == "copy") File.Copy(song, copy);
        File.SetLastWriteTimeUtc(copy, File.GetLastWriteTimeUtc(song));
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) =>
        {
            if (when == "asking" && !File.Exists(song + ".bak")) Resave();
            return Task.FromResult(Answer("matched"));
        };
        var task = await SubmitAsync(song);
        if (when == "queued") Resave();
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal(["A.mp3 = A"], await RowsAsync());

        void Resave()
        {
            MoveFolder(song, song + ".bak");
            Write(song, "改过标签的第一首");
        }
    }

    /// <summary>
    /// 本机的磁盘上，差不多同时创建的两首，创建时间可能一点不差，标识只有编号不一样。大小和修改时间也碰巧都一样，互换了名字还是分得清：编号自己不会变。
    /// </summary>
    [Theory]
    [InlineData("queued")]
    [InlineData("asking")]
    [InlineData("writing")]
    public async Task SongsCreatedAtTheSameMoment_AreStillTwo(string when)
    {
        if (!OperatingSystem.IsLinux()) return;
        CreateAtTheSameMoment();
        var (song, other, isDone) = (Write(At("A.mp3"), "第一首"), Write(At("B.mp3"), "第二首"), false);
        File.SetLastWriteTimeUtc(other, File.GetLastWriteTimeUtc(song));
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) =>
        {
            if (!isDone && when == "asking") Swap(song, other);
            if (!isDone && when == "writing") _beforeWriting = () => { Swap(song, other); return Task.CompletedTask; };
            isDone = true;
            return Task.FromResult(Answer("matched"));
        };
        var task = await SubmitAsync(song, options: PickNumber());
        if (when == "queued") Swap(song, other);
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal(["B.mp3 = A"], await RowsAsync());
    }

    private void CreateAtTheSameMoment() => _storage.Alter = (_, found) => found.Identity?.Split(':', 4) is ["linux", var device, var index, _] ? found with { Identity = $"linux:{device}:{index}:1:0" } : found;

    /// <summary>同上，用户识别、又丢弃了新放进来的那一首的候选。说的不是它，这一首的结果照样记在新的名字上。</summary>
    [Fact]
    public async Task AnotherSongDiscardedUnderTheOldName_DoesNotStopTheResult()
    {
        if (!CanProve) return;
        Write(At("A.mp3"), "作品");
        Website.RespondAsync = async (_, _) =>
        {
            if (File.Exists(At("B.mp3"))) return Answer("matched");
            MoveFolder(At("A.mp3"), At("B.mp3"));
            Write(At("A.mp3"), "另一首，后来放进来的");
            await StageAsync(At("A.mp3"), "另一首");
            await DiscardAsync(At("A.mp3"));
            return Answer("matched");
        };
        await IdentifyAsync(At("A.mp3"));
        Assert.Equal(["A.mp3 = ", "B.mp3 = A"], await RowsAsync());
    }

    /// <summary>还没有轮到就改成了删掉的另一首用过的名字。那里的记录是另一首的，不能盖掉，结果也不能算到换上来的那一首头上。</summary>
    [Fact]
    public async Task SongRenamedWhileQueued_ToTheNameOfAnother_IsNotIdentified()
    {
        if (!CanProve) return;
        var (song, other) = (Write(At("A.mp3"), "第一首"), Write(At("B.mp3"), "以前的另一首"));
        await StageAsync(other, "另一首");
        File.Delete(other);
        var task = await SubmitAsync(song);
        MoveFolder(song, other);
        Write(song, "第二首，后来放进来的");
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal(["B.mp3 = 另一首"], await RowsAsync());
        Assert.Contains("那里登记的是另一个文件", ReadMessage(task));
    }

    /// <summary>同上，是后台自己识别的，原来那一首挪走了找不到。识别现在的这一首，不留下原来那一首的结果。</summary>
    /// <param name="isWatched">监视着，可是系统没有通知，例如是网络盘上别的电脑换的。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnotherSongPutAtTheOldName_TheScanIdentifiesTheNewOne(bool isWatched)
    {
        if (!CanProve) return;
        var song = Write(At("A.mp3"), "第一首");
        _storage.IsSilent = isWatched;
        if (isWatched) await WatchAsync();
        var asked = 0;
        Website.RespondAsync = (_, _) =>
        {
            if (asked++ > 0) return Task.FromResult(Answer("matched", "第二首"));
            File.Move(song, Folder + "-别处.mp3");
            Write(song, "第二首，后来放进来的");
            return Task.FromResult(Answer("matched", "第一首"));
        };
        await Runner.ExecuteTaskAsync(await SubmitDiscoveredAsync(song), null);
        if (isWatched) await Monitor.StopAsync(Folder);
        Assert.Equal(["A.mp3 = 第二首"], await RowsAsync());
        Assert.True(SeenFile.HasSameContent((await ReadRowAsync(song)).FileKey, song));
    }

    /// <summary>标识证明不了的存储上，用户点了识别才取一点内容，存的时候好核对。扫描不取：挂载的云盘上，几千部作品每一部都要多花好几秒。</summary>
    [Fact]
    public async Task ContentIsOnlySampledWhenTheUserAsks()
    {
        Mount("none");
        Write(At("A.mp3"), "作品");
        await IdentifyAsync(At("A.mp3"), isScan: true);
        Assert.Null(FindPrint());
        await IdentifyAsync(At("A.mp3"));
        Assert.NotEqual("", FindPrint());
        Assert.NotNull(FindPrint());

        string? FindPrint() => Root.GetRequiredService<SourceDiscovery>().FindSight(1)!.Print;
    }

    /// <summary>FAT32 和 exFAT 在 Linux、macOS 上没有固定的编号，从缓存里清掉、重新接上之后就换了，创建时间还是原来的。文件一点没有变，用户选的照样算。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FileWhoseNumberChangedMeanwhile_TheUsersResultWins(bool isMatched)
    {
        if (HasWindowsIdentities) return;
        _storage.IsRenumbering = true;
        Write(At("A.mp3"), "作品");
        var isElsewhere = false;
        Website.RespondAsync = async (_, _) =>
        {
            if (isElsewhere) return Answer(isMatched ? "matched" : "unmatched", "自动猜的");
            isElsewhere = true;
            ForgetIdentities("number");
            await IdentifyAsync(At("A.mp3"), isScan: true);
            isElsewhere = false;
            return Answer("matched");
        };
        await IdentifyAsync(At("A.mp3"));
        Assert.Equal(["A.mp3 = A"], await RowsAsync());
    }

    /// <summary>站点没有答复新放进来的这一个，下次还要再试。旧任务的“没有匹配”说的是原来那一个，不能记到它头上，不然以后就不再试了。</summary>
    [Fact]
    public async Task NoMatchForTheOldFile_DoesNotStopTheNewOneFromBeingRetried()
    {
        var (song, isElsewhere) = (Write(At("A.mp3"), "作品"), false);
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(null);
        await IdentifyAsync(song);
        Website.RespondAsync = async (_, _) =>
        {
            if (isElsewhere) throw new TimeoutException();
            isElsewhere = true;
            File.Move(song, Folder + "-别处.mp3");
            Write(song, "新放进来的，长得多");
            await IdentifyAsync(song, isScan: true);
            isElsewhere = false;
            return null;
        };
        await IdentifyAsync(song);
        Assert.Equal(1, (await Use<SourceService>().RunAsync(s => s.GetFailedAsync(default))).Single().Id);
    }
}
