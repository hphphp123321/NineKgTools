using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Source;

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
    [Theory]
    [InlineData("", false, false)]
    [InlineData("", false, true)]
    [InlineData("", true, false)]
    [InlineData("none", false, false)]
    [InlineData("none", true, false)]
    [InlineData("", false, false, true)]
    public async Task FileReplacedMeanwhile_TheCandidateOfTheNewOneIsKept(string identities, bool isImported, bool isKnown, bool isForgotten = false)
    {
        if (identities.Length > 0) Mount(identities);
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
            Write(song, identities == "none" ? "别的" : "新放进来的，长得多");
            if (identities == "none") File.SetLastWriteTimeUtc(song, modified);
            else if (CanProve) Assert.True(FileIdentity.IsSurelyAnother(old, FileIdentity.Read(song)));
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
    /// <param name="identities">none 是存储不提供标识，reused name 是标识证明不了，network 是 Samba，往里写的时候创建时间也会变。都靠点识别的时候取的样本认。</param>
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
    public async Task WorkStillBeingCopied_TheUsersResultWins(string what, bool isMatched, string identities = "")
    {
        if (identities == "network" && OperatingSystem.IsWindows()) return; // 那里网络盘的标识另外算
        _storage.IsOnNetwork = identities == "network";
        if (identities.Length > 0) Mount(identities == "network" ? "" : identities);
        var (path, song) = what == "file" ? (At("A.mp3"), At("A.mp3")) : (At("专辑"), At("专辑", "01.mp3"));
        Write(song, "只拷了一点");
        for (var i = 2; what == "many" && i <= 12; i++) Write(At("专辑", $"{i:D2}.mp3"), new string('x', 20 + i));
        var isElsewhere = false;
        Website.RespondAsync = async (_, _) =>
        {
            if (isElsewhere) return Answer(isMatched ? "matched" : "unmatched", "自动猜的");
            isElsewhere = true;
            if (what is "growing" or "file") WriteMore(song, "，现在第一首拷完了");
            if (identities == "network") ForgetIdentities("creation time");
            if (what == "growing") Write(At("专辑", "02.mp3"), "第二首，比第一首长得多，长得多，长得多，长得多，长得多，长得多");
            if (what == "video") Write(At("专辑", "特典.mp4"), "花絮");
            for (var i = 13; what == "many" && i <= 24; i++) Write(At("专辑", $"{i:D2}.mp3"), new string('x', 20 + i));
            await IdentifyAsync(path, isScan: true);
            isElsewhere = false;
            return Answer("matched");
        };
        var task = await SubmitAsync(path);
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal([$"{Path.GetFileName(path)} = A"], await RowsAsync());
        Assert.True(IsSuccessful(task));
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
    public async Task AnotherSongPutAtTheOldName_TheResultFollowsTheFirst(string how, string when, bool isKnown = false)
    {
        if (!CanProve) return; // 标识说不清的，看上去像是改过标签
        var (song, other) = (Write(At("A.mp3"), "第一首"), At("B.mp3"));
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
        var task = await SubmitAsync(song, isScan: false);
        if (when == "queued") Change();
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal([how == "backup" ? "A.mp3 = A" : "B.mp3 = A"], await RowsAsync());
        var row = await ReadRowAsync(how == "backup" ? song : other);
        Assert.True(SeenFile.HasSameContent(row.FileKey, row.Path));

        void Change()
        {
            if (how == "swapped") Swap(song, other);
            else if (how == "renamed") MoveFolder(song, other);
            else
            {
                MoveFolder(song, how == "new" ? other : At("A.mp3.bak"));
                Write(song, how == "new" ? "第二首，后来放进来的" : "第一首，改过标签");
            }
        }
    }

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
        if (isWatched) Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions { AutoAddToDatabase = false }));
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

    /// <summary>FAT32 和 exFAT 在 Linux 上没有固定的编号，从缓存里清掉、重新接上之后就换了，创建时间还是原来的。文件一点没有变，用户选的照样算。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FileWhoseNumberChangedMeanwhile_TheUsersResultWins(bool isMatched)
    {
        if (!OperatingSystem.IsLinux()) return;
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
