using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Source;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>看上去一样的不一定是同一个：硬链接、拷出来的一份、碰巧一样长的一首。证明不了的各留各的，见 <see cref="SourceService.SettleAsync"/>。</summary>
public sealed partial class OneRecordTests
{
    /// <summary>一条记录现在的样子，候选的内容、版本都在里面。</summary>
    private Task<(int Id, string Path, string? FileKey, int? Pending, DateTime? IdentifiedAt, string? Candidate)> ReadRowAsync(string path) => Use<MediaDbContext>().RunAsync(async db =>
    {
        var source = await db.MediaSources.AsNoTracking().SingleAsync(s => s.FullPath == path);
        var pending = await db.PendingIdentifications.AsNoTracking().SingleOrDefaultAsync(p => p.MediaSourceId == source.Id);
        return (source.Id, source.FullPath, source.FileKey, pending?.Id, pending?.IdentifiedAt, pending?.MediaBaseJson);
    });

    /// <summary>两首不一样的歌，长度和修改时间碰巧完全一样。</summary>
    private (string Song, string Other) WriteAlike(string song = "A.mp3", string other = "B.mp3")
    {
        var one = Write(At(song), "作品");
        Thread.Sleep(20); // 创建时间没有那么细，再快的话两个分不开
        var two = Write(At(other), "别的");
        File.SetLastWriteTimeUtc(two, File.GetLastWriteTimeUtc(one));
        Assert.Equal(FileStamp.Read(one), FileStamp.Read(two));
        return (one, two);
    }

    /// <summary>
    /// 存储不提供标识，两首歌的长度和修改时间碰巧一样。用户点了识别其中一首，还没有轮到，后台识别了另一首，留着候选，之后那一首挪走了。这一首没有改过名，那一首的候选要留着，挪回来还能用。
    /// </summary>
    [Theory]
    [InlineData("none", false)]
    [InlineData("none", true)]
    [InlineData("reused name", false)]
    [InlineData("reused place", false)]
    public async Task AnotherSongOfTheSameLengthAndTime_KeepsItsCandidateWhenItIsMovedAway(string identities, bool isImported)
    {
        Mount(identities);
        var ((song, other), away) = (WriteAlike(), Path.Combine(Folder + "-别处", "B.mp3"));
        Directory.CreateDirectory(Path.GetDirectoryName(away)!);
        var task = await SubmitAsync(song, isImported: isImported);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "B"));
        await Runner.ExecuteTaskAsync(await ScanOnceAsync(other), null);
        var before = await ReadRowAsync(other);
        Assert.NotNull(before.Candidate);
        File.Move(other, away);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal(["A.mp3 = A", "B.mp3 = B"], await RowsAsync());
        Assert.Equal(before, await ReadRowAsync(other));
        File.Move(away, other);
        await ScanAllAsync();
        Assert.Equal(["A.mp3 = A", "B.mp3 = B"], await RowsAsync());
        Assert.Equal(before, await ReadRowAsync(other));
    }

    /// <summary>
    /// 同上，点了识别，这一首正好暂时挪走了，后台这时识别了另一首，看上去像是这一首改的名。之后挪了回来，另一首又挪走了。取过样本就看得出是两首。
    /// </summary>
    /// <param name="isRenamed">这一首还改成了另一首的名字。</param>
    /// <param name="isAsking">是问站点的时候挪走的，用户又点了一次，还排着队。不然是第一次点的还没有轮到。</param>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AnotherSongIdentifiedWhileThisOneWasAway_KeepsItsCandidate(bool isRenamed, bool isAsking)
    {
        Mount("none");
        var ((song, other), away) = (WriteAlike(), Folder + "-别处.mp3");
        Write(At("说明.txt"), "这里还有别的");
        var (task, before) = (await SubmitAsync(song), default((int, string, string?, int?, DateTime?, string?)));
        if (!isAsking) await ElsewhereAsync();
        Website.RespondAsync = async (_, _) =>
        {
            if (isAsking) await SubmitAsync(song);
            if (isAsking) await ElsewhereAsync();
            _beforeWriting = () =>
            {
                File.Move(other, away);
                if (isRenamed) MoveFolder(song, other);
                return Task.CompletedTask;
            };
            return Answer("matched");
        };
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal(["A.mp3 = A", "B.mp3 = B"], await RowsAsync());
        Assert.Equal(before, await ReadRowAsync(other));

        async Task ElsewhereAsync()
        {
            File.Move(song, away);
            Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "B"));
            await Runner.ExecuteTaskAsync(await ScanOnceAsync(other), null);
            before = await ReadRowAsync(other);
            File.Move(away, song);
        }
    }

    /// <summary>
    /// 同上，标识说得清的也一样：同一个文件从另一个位置也看得到（硬链接，或者同一块网络盘接了两个盘符），后台识别了那一个，之后那个位置暂时没有接上。看不出是移走了还是断开了，那里的候选留着，接上之后还能用。
    /// </summary>
    /// <param name="left">断开之后那里是什么样：nothing 是整个没有了，empty 是空的挂载点，other 是挂载点里还放着别的。</param>
    /// <param name="isSameShare">同一块网络盘接了两处，用文件夹的链接模拟：文件只有一个名字，标识也证明是同一个。不然是硬链接。</param>
    [Theory]
    [InlineData("nothing")]
    [InlineData("empty")]
    [InlineData("other")]
    [InlineData("empty", true)]
    [InlineData("other", true)]
    public async Task SameFileSeenElsewhere_KeepsItsCandidateWhileThatStorageIsAway(string left, bool isSameShare = false)
    {
        var (song, other) = (Write(At("库", "A.mp3"), "作品"), At("另一个盘符", "A.mp3"));
        try { _ = isSameShare ? Directory.CreateSymbolicLink(At("另一个盘符"), At("库")) : Directory.CreateDirectory(At("另一个盘符")); }
        catch (IOException) { return; } // Windows 上没有权限建链接
        if (!isSameShare && !HardLink(song, other)) return;
        var task = await SubmitAsync(song);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "B"));
        await Runner.ExecuteTaskAsync(await ScanOnceAsync(other, At("另一个盘符")), null);
        var before = await ReadRowAsync(other);
        MoveFolder(At("另一个盘符"), Folder + "-断开");
        if (left != "nothing") Directory.CreateDirectory(At("另一个盘符"));
        if (left == "other") Write(At("另一个盘符", "说明.txt"), "挂载点里原来就有的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal(["另一个盘符/A.mp3 = B", "库/A.mp3 = A"], await RowsAsync());
        if (left != "nothing") MoveFolder(At("另一个盘符"), Folder + "-挂载点");
        MoveFolder(Folder + "-断开", At("另一个盘符"));
        await ScanAllAsync(At("另一个盘符"));
        Assert.Equal(["另一个盘符/A.mp3 = B", "库/A.mp3 = A"], await RowsAsync());
        Assert.Equal(before, await ReadRowAsync(other));
    }

    /// <summary>
    /// 同上，看得出那一个就是从这里挪过去的，之后这里又有了它（做了一个硬链接），那个位置却断开了，露出来的是空的挂载点。里面没有，不等于已经移走，核对不了的不能删。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)] // 挂载点里还放着别的
    public async Task CandidateOfAFileMovedToAStorageThatIsAway_IsKept(bool hasLeftovers)
    {
        var (song, other) = (Write(At("库", "A.mp3"), "作品"), At("另一个盘符", "A.mp3"));
        Directory.CreateDirectory(At("另一个盘符"));
        Write(At("库", "说明.txt"), "这里还有别的");
        if (!CanProve) return;
        var (isSupported, before) = (true, default((int, string, string?, int?, DateTime?, string?)));
        Website.RespondAsync = (_, _) =>
        {
            _beforeWriting = async () =>
            {
                MoveFolder(song, other);
                Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "B"));
                await Runner.ExecuteTaskAsync(await ScanOnceAsync(other, At("另一个盘符")), null);
                before = await ReadRowAsync(other);
                isSupported = HardLink(other, song);
                MoveFolder(At("另一个盘符"), Folder + "-断开");
                Directory.CreateDirectory(At("另一个盘符"));
                if (hasLeftovers) Write(At("另一个盘符", "说明.txt"), "挂载点里原来就有的");
            };
            return Task.FromResult(Answer("matched"));
        };
        await Runner.ExecuteTaskAsync(await SubmitAsync(song), null);
        if (!isSupported) return;
        Assert.Equal(["另一个盘符/A.mp3 = B", "库/A.mp3 = A"], await RowsAsync());
        Assert.Equal(before, await ReadRowAsync(other));
    }

    /// <summary>反过来，正在识别的这一首不见了，另一首还在。只是一样长，不能当成是这一首改的名，把结果写到那一首上。后台识别的找不到新的名字就不登记。</summary>
    /// <param name="how">away 是挪到了别处，there 是另一首先挪走了、这一首改成了它的名字，renamed 是另一首挪走了、这一首改成了别的名字。</param>
    [Theory]
    [InlineData("away", "none", false)]
    [InlineData("away", "none", true)]
    [InlineData("away", "reused name", false)]
    [InlineData("there", "none", false)]
    [InlineData("there", "none", true)]
    [InlineData("there", "", false)]
    [InlineData("there", "", true)]
    [InlineData("renamed", "none", false)]
    [InlineData("renamed", "none", true)]
    [InlineData("renamed", "", false)]
    [InlineData("there", "", false, "unmatched")]
    public async Task SongIsGone_AnotherOfTheSameLengthAndTimeIsNotTakenForIt(string how, string identities, bool isScan, string answer = "matched")
    {
        if (identities.Length == 0 && !CanProve) return;
        if (identities.Length > 0) Mount(identities);
        var ((song, other), away) = (WriteAlike(), Path.Combine(Folder + "-别处", "别处.mp3"));
        Directory.CreateDirectory(Path.GetDirectoryName(away)!);
        Write(At("说明.txt"), "这里还有别的");
        var (task, isElsewhere) = (isScan ? await ScanOnceAsync(song) : await SubmitAsync(song), false);
        var before = default((int, string, string?, int?, DateTime?, string?));
        Website.RespondAsync = (_, _) =>
        {
            if (isElsewhere) return Task.FromResult(Answer("matched", "B"));
            _beforeWriting = async () =>
            {
                isElsewhere = true;
                await IdentifyAsync(other, isScan: !isScan);
                isElsewhere = false;
                before = await ReadRowAsync(other);
                File.Move(how == "away" ? song : other, away);
                if (how != "away") MoveFolder(song, how == "there" ? other : At("C.mp3"));
            };
            return Task.FromResult(Answer(answer));
        };
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Null(_beforeWriting);
        Assert.Equal(isScan && (how == "away" || identities == "none") ? ["B.mp3 = B"] : how == "renamed" ? ["B.mp3 = B", "C.mp3 = A"] : [answer == "matched" ? "A.mp3 = A" : "A.mp3 = ", "B.mp3 = B"], await RowsAsync());
        Assert.Equal(before, await ReadRowAsync(other));
    }

    /// <summary>存储不提供标识，内容这时又读不了（别的程序占着），取不到样本。长度、时间一样的另一首说明不了什么，用户这次选的留在原处。</summary>
    [Fact]
    public async Task SongThatCannotBeRead_IsNotTakenForAnotherOfTheSameLengthAndTime()
    {
        Mount("none");
        var (song, other) = WriteAlike();
        Write(At("说明.txt"), "这里还有别的");
        var share = OperatingSystem.IsWindows() ? FileShare.Delete : FileShare.None; // 占着的时候也要能挪走
        using var one = new FileStream(song, FileMode.Open, FileAccess.Read, share);
        using var two = new FileStream(other, FileMode.Open, FileAccess.Read, share);
        Assert.Null(ContentPrint.Read(song));
        Website.RespondAsync = (_, _) =>
        {
            _beforeWriting = () =>
            {
                File.Move(song, Folder + "-别处.mp3");
                return Task.CompletedTask;
            };
            return Task.FromResult(Answer("matched"));
        };
        await IdentifyAsync(song);
        Assert.Equal(["A.mp3 = A"], await RowsAsync());
    }

    /// <summary>挂载在 Linux 和 macOS 上的网络盘，标识自己会变，改了名的靠内容的样本认出来。编号和创建时间都不一样的是拷出来的一份，不是改了名，用户这次选的留在原处。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FileOnANetworkDrive_IsRecognisedByItsContentUnlessItIsACopy(bool isCopy)
    {
        if (OperatingSystem.IsWindows()) return; // 那里网络盘的标识另外算
        _storage.IsOnNetwork = true;
        Write(At("A.mp3"), "作品");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) =>
        {
            _beforeWriting = () =>
            {
                if (isCopy)
                {
                    Thread.Sleep(20); // 创建时间没有那么细
                    File.Copy(At("A.mp3"), At("B.mp3"));
                    File.SetLastWriteTimeUtc(At("B.mp3"), File.GetLastWriteTimeUtc(At("A.mp3")));
                    File.Delete(At("A.mp3"));
                }
                else
                {
                    MoveFolder(At("A.mp3"), At("B.mp3"));
                    ForgetIdentities("creation time");
                }
                return Task.CompletedTask;
            };
            return Task.FromResult(Answer("matched"));
        };
        await IdentifyAsync(At("A.mp3"));
        Assert.Equal([isCopy ? "A.mp3 = A" : "B.mp3 = A"], await RowsAsync());
    }

    /// <summary>
    /// 区分大小写的文件夹里有两个硬链接，正在识别 A 的时候后台识别了 B，又把 B 改成了小写的 a。两个名字都还在，说的不是同一个，B 的候选不能当成多余的去掉。
    /// </summary>
    /// <param name="newName">B 改成的名字。</param>
    /// <param name="isOwnGone">A 自己也不见了，剩下的那个链接说的还是 B 的。</param>
    /// <param name="isAsking">是问站点的时候发生的，还没有要写。</param>
    /// <param name="isScan">A 也是扫描时发现的，不见了就不登记。</param>
    [Theory]
    [InlineData("a.mp3", false)]
    [InlineData("C.mp3", false)]
    [InlineData("a.mp3", true)]
    [InlineData("B.mp3", true)]
    [InlineData("B.mp3", true, true)]
    [InlineData("B.mp3", true, false, true)]
    [InlineData("B.mp3", true, true, true)]
    public async Task OtherHardLinkIdentifiedMeanwhile_KeepsItsCandidate(string newName, bool isOwnGone, bool isAsking = false, bool isScan = false)
    {
        var (song, other) = (Write(At("A.mp3"), "作品"), At("B.mp3"));
        if (newName == "a.mp3" && File.Exists(At("a.mp3")) || !HardLink(song, other)) return; // 不区分大小写的系统上放不下两首
        var (task, before) = (isScan ? await ScanOnceAsync(song) : await SubmitAsync(song), default((int Id, string, string?, int?, DateTime?, string? Candidate)));
        Website.RespondAsync = async (_, _) =>
        {
            if (isAsking) await ElsewhereAsync();
            else _beforeWriting = ElsewhereAsync;
            return Answer("matched");

            async Task ElsewhereAsync()
            {
                Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "B"));
                await IdentifyAsync(other, !isScan);
                before = await ReadRowAsync(other);
                if (newName != "B.mp3") MoveFolder(other, At(newName));
                if (isOwnGone) File.Move(song, Folder + "-别处.mp3");
                else Assert.Equal(2, Directory.GetFiles(Folder, "*.mp3").Length);
            }
        };
        await Runner.ExecuteTaskAsync(task, null);
        // 两个名字都没有了，剩下的这一个原来是哪个分不出来，算这一次识别的
        Assert.Equal(isScan ? ["B.mp3 = B"] : [isOwnGone && newName == "a.mp3" ? "a.mp3 = A" : "A.mp3 = A", "B.mp3 = B"], await RowsAsync());
        Assert.Equal(before, await ReadRowAsync(other));
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("unmatched"));
        await ScanAllAsync();
        var now = await Use<MediaDbContext>().RunAsync(db => db.PendingIdentifications.AsNoTracking().SingleAsync(p => p.MediaSourceId == before.Id));
        Assert.Equal((before.Candidate, "B"), (now.MediaBaseJson, JsonDocument.Parse(now.MediaBaseJson).RootElement.GetProperty("Title").GetString()));
    }

    /// <summary>同上，正在识别的这一个没有匹配上，自己又不见了。只剩一个名字，让给另一个的结果，不用留着。用户给它选过播放器的不能让，另一个的候选也不能去掉。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OtherHardLinkIdentifiedMeanwhile_TakesThePlaceOfAnUnmatchedOneThatIsGone(bool hasChoice)
    {
        var (song, other) = (Write(At("A.mp3"), "作品"), At("B.mp3"));
        if (!HardLink(song, other)) return;
        if (hasChoice) await IdentifyAsync(song);
        if (hasChoice) await ChooseAsync(1, Write(Folder + "-播放器.exe", "播放器"));
        var (task, before) = (await SubmitAsync(song), default((int, string, string?, int?, DateTime?, string?)));
        Website.RespondAsync = (_, _) =>
        {
            _beforeWriting = async () =>
            {
                Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "B"));
                await IdentifyAsync(other, isScan: true);
                before = await ReadRowAsync(other);
                File.Move(song, Folder + "-别处.mp3");
            };
            return Task.FromResult(Answer("unmatched"));
        };
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal(hasChoice ? ["A.mp3 = ", "B.mp3 = B"] : ["B.mp3 = B"], await RowsAsync());
        Assert.Equal(before, await ReadRowAsync(other));
    }

    /// <summary>同上，另一个硬链接在别的文件夹里，正在识别的这一个被下载工具删掉了。那里的候选是它自己的，用户这次选的留在原处。</summary>
    /// <param name="isGoneFirst">删掉之后才识别的另一个，那时它已经只有一个名字了。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OtherHardLinkInAnotherFolder_KeepsItsCandidateWhenThisOneIsGone(bool isGoneFirst)
    {
        var (kept, link) = (Write(At("库", "作品.mp3"), "作品"), At("下载", "作品.mp3"));
        Write(At("下载", "说明.txt"), "这里还有别的");
        if (!HardLink(kept, link)) return;
        var (task, before) = (await SubmitAsync(link), default((int, string, string?, int?, DateTime?, string?)));
        Website.RespondAsync = (_, _) =>
        {
            _beforeWriting = async () =>
            {
                if (isGoneFirst) File.Delete(link);
                Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "B"));
                await Runner.ExecuteTaskAsync(await ScanOnceAsync(kept, At("库")), null);
                before = await ReadRowAsync(kept);
                File.Delete(link);
            };
            return Task.FromResult(Answer("matched"));
        };
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal(["下载/作品.mp3 = A", "库/作品.mp3 = B"], await RowsAsync());
        Assert.Equal(before, await ReadRowAsync(kept));
    }

    /// <summary>同上，识别另一个的时候，正在识别的这一个正好暂时挪走了，看上去像是改成了那个名字。它又挪了回来，另一个改成了别的名字，两个都还在，说的不是同一个。</summary>
    /// <param name="newName">另一个改成的名字。</param>
    /// <param name="identities">none 是存储不提供标识，另一个是拷出来的一份。不然是硬链接。</param>
    [Theory]
    [InlineData("C.mp3")]
    [InlineData("a.mp3")]
    [InlineData("C.mp3", "none")]
    public async Task OtherOneIdentifiedWhileThisOneWasAway_KeepsItsCandidate(string newName, string identities = "")
    {
        var (song, other, away) = (Write(At("A.mp3"), "作品"), At("B.mp3"), Folder + "-别处.mp3");
        if (newName == "a.mp3" && File.Exists(At("a.mp3"))) return; // 不区分大小写的系统上放不下两首
        if (identities.Length > 0)
        {
            Mount(identities);
            File.Copy(song, other);
            File.SetLastWriteTimeUtc(other, File.GetLastWriteTimeUtc(song));
        }
        else if (!HardLink(song, other)) return;
        var before = default((int, string, string?, int?, DateTime?, string?));
        Website.RespondAsync = (_, _) =>
        {
            _beforeWriting = async () =>
            {
                File.Move(song, away);
                Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "B"));
                await IdentifyAsync(other, isScan: true);
                before = await ReadRowAsync(other);
                MoveFolder(other, At(newName));
                File.Move(away, song);
            };
            return Task.FromResult(Answer("matched"));
        };
        await Runner.ExecuteTaskAsync(await SubmitAsync(song), null);
        Assert.Equal(["A.mp3 = A", "B.mp3 = B"], await RowsAsync());
        Assert.Equal(before, await ReadRowAsync(other));
    }

    /// <summary>
    /// 问站点的时候，它在别的窗口里、由后台登记过，之后又改了名，没有收到通知：没有监视着，或者在监视文件夹更里面。照新的名字再识别一次之后，要认得出前面登记的那一条，
    /// 不然用户填好的留在已经没有了的名字上，新的名字上又多出一条。
    /// </summary>
    /// <param name="steps">问站点的时候做了什么：fill 填写，import 入库，scan 后台识别，其余的是改名。</param>
    /// <param name="identities">none 是存储不提供标识。</param>
    /// <param name="isScan">是后台自己识别的。</param>
    [Theory]
    [InlineData("import A; A C", "C.mp3 = 用户自己填的", "none")]
    [InlineData("fill A; A C", "C.mp3 = 用户自己填的", "none")]
    [InlineData("scan A; A C", "C.mp3 = A", "none")]
    [InlineData("A B; import B; B C", "C.mp3 = 用户自己填的", "none")]
    [InlineData("A B; fill B; B C", "C.mp3 = 用户自己填的", "none")]
    [InlineData("A B; fill B; B C", "C.mp3 = 用户自己填的", "none", true)]
    [InlineData("A 子/B; import 子/B; 子/B C", "C.mp3 = 用户自己填的", "")]
    [InlineData("A 子/B; fill 子/B; 子/B C", "C.mp3 = 用户自己填的", "")]
    [InlineData("A 子/B; fill 子/B; 子/B C", "C.mp3 = 用户自己填的", "", true)]
    public async Task WorkRegisteredUnderAFormerName_IsStillRecognised(string steps, string expected, string identities, bool isScan = false)
    {
        if (identities.Length > 0) Mount(identities);
        else if (!CanProve) return;
        Write(At("A.mp3"), "作品");
        Write(At("子", "说明.txt"), "这里还有别的");
        var (isElsewhere, isDone) = (false, false);
        Website.RespondAsync = async (_, _) =>
        {
            if (isElsewhere || isDone) return Answer("matched", isElsewhere ? "自动猜的" : "A");
            (isDone, isElsewhere) = (true, true);
            foreach (var step in steps.Split("; ").Select(step => step.Split(' ')))
                if (step[0] == "scan") await Runner.ExecuteTaskAsync(await SubmitDiscoveredAsync(Place(step[1])), null);
                else if (step[0] == "fill") await StageAsync(Place(step[1]), "用户自己填的");
                else if (step[0] == "import") await ImportAsync(Place(step[1]), "用户自己填的");
                else MoveFolder(Place(step[0]), Place(step[1]));
            isElsewhere = false;
            return Answer("matched");
        };
        await Runner.ExecuteTaskAsync(isScan ? await SubmitDiscoveredAsync(At("A.mp3")) : await SubmitAsync(At("A.mp3")), null);
        Assert.Equal([expected], await RowsAsync());

        string Place(string name) => At($"{name}.mp3".Split('/'));
    }

    /// <summary>
    /// 还排着队就改了名，用户照新的名字填好、入了库，又改了回来。排队的时候就看过旁边有哪些名字，那时还没有新的名字，所以看得出是同一个，只留用户的那一条。
    /// </summary>
    /// <param name="name">歌，或者一张专辑：文件夹没有大小和时间可以记。</param>
    /// <param name="isScan">是扫描排的，不然是用户点的。</param>
    [Theory]
    [InlineData("A.mp3", true, false, "")]
    [InlineData("A.mp3", true, true, "")]
    [InlineData("A.mp3", true, false, "none")]
    [InlineData("A.mp3", false, false, "none")]
    [InlineData("A", true, false, "")]
    [InlineData("A", true, false, "none")]
    [InlineData("A", false, false, "none")]
    public async Task WorkRegisteredUnderAnotherNameWhileQueued_IsRegisteredOnce(string name, bool isScan, bool isImported, string identities)
    {
        if (identities.Length > 0) Mount(identities);
        else if (!CanProve) return;
        var (work, renamed) = (At(name), At(name.Replace('A', 'B')));
        Write(name == "A" ? At(name, "01.mp3") : work, "作品");
        var task = await SubmitAsync(work, isScan);
        MoveFolder(work, renamed);
        if (isImported) await ImportAsync(renamed, "用户自己填的");
        else await StageAsync(renamed, "用户自己填的");
        MoveFolder(renamed, work);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal([$"{name} = 用户自己填的"], await RowsAsync());
    }

    /// <summary>
    /// 旁边那一首登记过，它挪走了，问站点的时候这一首改成了它的名字。那里登记的是另一首，它的候选、入了库的、选过的播放器都不能给这一首用。这次的结果也不能丢，记在原来的名字上。
    /// </summary>
    /// <param name="what">那一条是什么：automatic 是后台识别的候选，imported 是入了库的，staged 是用户填的，player 是没有匹配上、选过播放器的。</param>
    /// <param name="how">user 是用户点的，imported 是他点的、直接入库，watched 是监视着的时候点的，background 是后台自己识别的。</param>
    [Theory]
    [InlineData("automatic", "user")]
    [InlineData("automatic", "imported")]
    [InlineData("automatic", "watched")]
    [InlineData("imported", "user")]
    [InlineData("staged", "user")]
    [InlineData("player", "user")]
    [InlineData("player", "background")]
    public async Task NameOfAnotherWorkTakenMeanwhile_KeepsWhatWasRegisteredThere(string what, string how)
    {
        if (!CanProve) return; // 看上去像是那一首改过标签
        var (song, other) = (At("A.mp3"), Write(At("B.mp3"), "另一首，早就在这里了"));
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer(what == "player" ? "unmatched" : "matched", "另一首"));
        if (what == "imported") await ImportAsync(other, "另一首");
        else if (what == "staged") await StageAsync(other, "另一首");
        else await IdentifyAsync(other, isScan: what == "automatic");
        if (what == "player") await ChooseAsync(1, Write(Folder + "-播放器.exe", "播放器"));
        var before = (await ReadRowAsync(other), await ReadSourcesAsync(1));
        Write(song, "作品");
        if (how == "watched") await WatchAsync();
        var task = how == "background" ? await SubmitDiscoveredAsync(song) : await SubmitAsync(song, isImported: how == "imported");
        Website.RespondAsync = async (_, _) =>
        {
            if (!File.Exists(song)) return Answer("matched");
            Move((other, Folder + "-别处.mp3"), (song, other));
            if (how == "watched") await UntilAsync(() => QueuedNames().Contains("B.mp3"));
            return Answer("matched");
        };
        await Runner.ExecuteTaskAsync(task, null);
        Assert.True(IsSuccessful(task));
        if (how == "watched") await Monitor.StopAsync(Folder);
        Assert.Equal(["A.mp3 = A", $"B.mp3 = {(what == "player" ? "" : "另一首")}"], await RowsAsync());
        Assert.Equal(before.Item1, await ReadRowAsync(other));
        Assert.Equal(before.Item2, (await ReadSourcesAsync(2)).Where(source => source.Path == "B.mp3"));
    }

    /// <summary>同上，旁边那一首是请求识别之后才放进来的，后台识别了，又挪走了。那时还没有这个名字，说明不了它是这一首改的名，要看是不是同一个文件。</summary>
    /// <param name="identities">none 是存储不提供标识，两首一样长，时间也一样。后台识别的没有取内容的样本，分不清的两条都留着。</param>
    /// <param name="isRenamed">这一首改成了它的名字，不然是暂时挪走了又挪回来。</param>
    /// <param name="isAsking">是问站点的时候发生的，还没有要写。</param>
    [Theory]
    [InlineData("", true)]
    [InlineData("none", false)]
    [InlineData("none", true)]
    [InlineData("none", true, true)]
    [InlineData("reused place", true, true)]
    public async Task AnotherSongPutBesideItMeanwhile_KeepsItsCandidate(string identities, bool isRenamed, bool isAsking = false)
    {
        if (identities.Length > 0) Mount(identities);
        else if (!CanProve) return;
        var (song, other, away) = (Write(At("A.mp3"), "作品"), At("B.mp3"), Folder + "-别处");
        Write(At("说明.txt"), "这里还有别的");
        Directory.CreateDirectory(away);
        var before = default((int, string, string?, int?, DateTime?, string?));
        Website.RespondAsync = async (_, _) =>
        {
            if (isAsking) await ElsewhereAsync();
            else _beforeWriting = ElsewhereAsync;
            return Answer("matched");

            async Task ElsewhereAsync()
            {
                File.Move(song, Path.Combine(away, "A.mp3"));
                Write(other, "别的");
                File.SetLastWriteTimeUtc(other, File.GetLastWriteTimeUtc(Path.Combine(away, "A.mp3")));
                Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "B"));
                await IdentifyAsync(other, isScan: true);
                before = await ReadRowAsync(other);
                File.Move(other, Path.Combine(away, "B.mp3"));
                File.Move(Path.Combine(away, "A.mp3"), isRenamed ? other : song);
                Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
            }
        };
        await IdentifyAsync(song);
        Assert.Equal(["A.mp3 = A", "B.mp3 = B"], await RowsAsync());
        Assert.Equal(before, await ReadRowAsync(other));
    }

    /// <summary>同上，用户给放进来的那一首也点了识别，那时这一首暂时不在，看不出两首同时在过。一样长，时间也一样，内容的样本却不一样。这一首直接入了库，那一首的候选不能当成多余的去掉。</summary>
    [Fact]
    public async Task AnotherSongTheUserPickedMeanwhile_KeepsItsCandidateWhenThisOneIsImported()
    {
        Mount("none");
        var (song, other) = (Write(At("A.mp3"), "作品"), At("B.mp3"));
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) =>
        {
            _beforeWriting = async () =>
            {
                File.Move(song, Folder + "-别处.mp3");
                File.SetLastWriteTimeUtc(Write(other, "别的"), File.GetLastWriteTimeUtc(Folder + "-别处.mp3"));
                Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "B"));
                await IdentifyAsync(other);
                Move((other, Folder + "-又挪走了.mp3"), (Folder + "-别处.mp3", song));
            };
            return Task.FromResult(Answer("imported"));
        };
        await IdentifyAsync(song, isImported: true);
        Assert.Equal(["A.mp3 = A", "B.mp3 = B"], await RowsAsync());
    }

    /// <summary>
    /// 没有标识的存储上，正要写进去的时候改了名，照新的名字拷出来一份，时间也一样。那一份另外识别过、填好过，又拷到了别的盘上。看那一份的时候，改了名的就在旁边，明明是两个，它的候选留着。
    /// </summary>
    /// <param name="who">那一份是谁识别的：scan 是后台，user 是用户点的，filled in 是他填好的。</param>
    [Theory]
    [InlineData("none", "scan", "matched")]
    [InlineData("none", "user", "imported")]
    [InlineData("none", "filled in", "matched")]
    [InlineData("reused place", "scan", "matched")]
    [InlineData("none", "scan", "unmatched")]
    public async Task CopyMadeAfterTheRename_KeepsItsCandidateWhenItIsMovedAway(string identities, string who, string answer)
    {
        Mount(identities);
        var (song, copy) = (Write(At("A.mp3"), "作品"), At("C.mp3"));
        Write(At("说明.txt"), "这里还有别的");
        var before = default((int, string, string?, int?, DateTime?, string?));
        Website.RespondAsync = (_, _) =>
        {
            _beforeWriting = async () =>
            {
                MoveFolder(song, At("B.mp3"));
                File.Copy(At("B.mp3"), copy);
                File.SetLastWriteTimeUtc(copy, File.GetLastWriteTimeUtc(At("B.mp3")));
                Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "拷贝的"));
                if (who == "filled in") await StageAsync(copy, "拷贝的");
                else await Runner.ExecuteTaskAsync(who == "scan" ? await SubmitDiscoveredAsync(copy) : await SubmitAsync(copy), null);
                before = await ReadRowAsync(copy);
                File.Move(copy, Folder + "-另一块盘.mp3");
            };
            return Task.FromResult(Answer(answer));
        };
        await IdentifyAsync(song, isImported: answer == "imported");
        Assert.Equal([answer == "unmatched" ? "B.mp3 = " : "B.mp3 = A", "C.mp3 = 拷贝的"], await RowsAsync());
        Assert.Equal(before, await ReadRowAsync(copy));
    }

    /// <summary>
    /// 待识别列表里的一首，排队的时候和另一首互换了名字，两首的大小和时间都一样，存储又不提供标识。记录正要跟过去的那一下，用户给换到原来名字上的那一首填好了资料，用的就是这一条。
    /// 填的是那一首的，不能跟着这一首挪走。
    /// </summary>
    [Fact]
    public async Task DataFilledInForTheOneAtTheOldName_DoesNotFollowTheRename()
    {
        Mount("none");
        var (song, other) = (Write(At("A.mp3"), "作品"), Write(At("B.mp3"), "别的"));
        File.SetLastWriteTimeUtc(other, File.GetLastWriteTimeUtc(song));
        await IdentifyAsync(song);
        var task = await SubmitAsync(song, options: PickNumber());
        Swap(song, other);
        _beforeWriting = () => StageAsync(song, "用户填的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "用户选的"));
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Null(_beforeWriting);
        Assert.Equal(["A.mp3 = 用户填的", "B.mp3 = 用户选的"], await RowsAsync());
    }

    /// <summary>
    /// 没有标识的存储上，后台识别了两次，中间改过两次名。后一次的时候旁边有用户刚点过的，取了内容的样本，确定现在的就是它。先识别的那一次没有取，说不准，让给它，不留两条。
    /// </summary>
    /// <param name="hasPlayer">先识别的那一条选过播放器，去掉不得，也不能跟到现在的名字上：那个名字是另一条的。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScanThatTookNoSample_GivesWayToTheOneThatDid(bool hasPlayer)
    {
        Mount("none");
        var song = Write(At("A.mp3"), "作品");
        if (hasPlayer) await IdentifyAsync(song, isScan: true);
        if (hasPlayer) await ChooseAsync(1, Write(Folder + "-播放器.exe", "播放器"));
        Write(At("D.mp3"), "旁边的一首，长一些");
        Website.RespondAsync = (_, _) =>
        {
            _beforeWriting = async () =>
            {
                MoveFolder(song, At("B.mp3"));
                Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "旁边的"));
                await IdentifyAsync(At("D.mp3"));
                Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "后一次的"));
                await IdentifyAsync(At("B.mp3"), isScan: true);
                MoveFolder(At("B.mp3"), At("C.mp3"));
            };
            return Task.FromResult(Answer("matched"));
        };
        await IdentifyAsync(song, isScan: true);
        Assert.Equal(hasPlayer ? ["A.mp3 = A", "B.mp3 = 后一次的", "D.mp3 = 旁边的"] : ["C.mp3 = 后一次的", "D.mp3 = 旁边的"], await RowsAsync());
    }

    /// <summary>两个链接一直都在同一个文件夹里，正在识别的改了名，之后后台才识别另一个。请求的时候就在旁边的那一个不是它改的名，它的候选不动；这次的结果跟到真正的新名字上。</summary>
    /// <param name="how">link 是硬链接，symlink 是两个都是指向同一个文件的链接，copy 是没有标识的存储上拷出来的一份。</param>
    [Theory]
    [InlineData("link", "asking", false)]
    [InlineData("link", "writing", false)]
    [InlineData("link", "writing", true)]
    [InlineData("symlink", "writing", false)]
    [InlineData("copy", "asking", false)]
    [InlineData("copy", "writing", true)]
    public async Task OtherLinkInTheSameFolder_IsNotTakenForTheRenamedOne(string how, string when, bool isScan)
    {
        var (song, other) = (Write(At("A.mp3"), "作品"), At("B.mp3"));
        if (!Duplicate(song, other, how)) return;
        var (task, before, isElsewhere) = (await SubmitAsync(song, isScan), default((int, string, string?, int?, DateTime?, string?)), false);
        Website.RespondAsync = async (_, _) =>
        {
            if (isElsewhere) return Answer("matched", "B");
            if (when == "writing") _beforeWriting = ElsewhereAsync;
            else if (File.Exists(song)) await ElsewhereAsync();
            return Answer("matched");
        };
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal(["B.mp3 = B", "C.mp3 = A"], await RowsAsync());
        Assert.Equal(before, await ReadRowAsync(other));

        async Task ElsewhereAsync()
        {
            MoveFolder(song, At("C.mp3"));
            isElsewhere = true;
            await IdentifyAsync(other, isScan: true);
            isElsewhere = false;
            before = await ReadRowAsync(other);
        }
    }

    /// <summary>下载文件夹里还留着做种的硬链接。库里的这一个整理进了子文件夹，之后后台识别了、用户填好了下载文件夹里的那一个。那是它自己的，这次的结果留在原处。</summary>
    [Theory]
    [InlineData("asking", false)]
    [InlineData("writing", false)]
    [InlineData("writing", true)]
    public async Task LinkInTheDownloadFolder_KeepsItsRecordWhenThisOneIsTidiedAway(string when, bool isFilledIn)
    {
        var (song, other) = (Write(At("库", "A.mp3"), "作品"), Path.Combine(Directory.CreateDirectory(At("下载")).FullName, "A.mp3"));
        Write(At("库", "说明.txt"), "这里还有别的");
        if (!Duplicate(song, other, "link")) return;
        var (task, before, isElsewhere) = (await SubmitAsync(song), default((int, string, string?, int?, DateTime?, string?)), false);
        Website.RespondAsync = async (_, _) =>
        {
            if (isElsewhere) return Answer("matched", "下载的");
            if (when == "writing") _beforeWriting = ElsewhereAsync;
            else if (File.Exists(song)) await ElsewhereAsync();
            return Answer("matched");
        };
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal([$"下载/A.mp3 = {(isFilledIn ? "用户自己填的" : "下载的")}", "库/A.mp3 = A"], await RowsAsync());
        Assert.Equal(before, await ReadRowAsync(other));

        async Task ElsewhereAsync()
        {
            Directory.CreateDirectory(At("库", "整理过的"));
            MoveFolder(song, At("库", "整理过的", "A.mp3"));
            isElsewhere = true;
            if (isFilledIn) await StageAsync(other, "用户自己填的");
            else await Runner.ExecuteTaskAsync(await ScanOnceAsync(other, At("下载")), null);
            isElsewhere = false;
            before = await ReadRowAsync(other);
        }
    }

    /// <summary>后台识别另一个的时候，正在识别的已经改了名、挪走了，另一个看上去就像是它改的名。之后另一个又暂时挪走了。请求的时候两个就都在，它的候选留着。</summary>
    /// <param name="when">writing 是正要写进去的时候，back 是写进去之前这一个又改了回来，dialog 是手动添加的窗口开着的时候，挪走了又挪回来，queued、scanned 是还排着队的时候，是用户点的、扫描排的。</param>
    [Theory]
    [InlineData("link", "writing")]
    [InlineData("copy", "writing")]
    [InlineData("link", "back")]
    [InlineData("copy", "back")]
    [InlineData("link", "dialog")]
    [InlineData("copy", "dialog")]
    [InlineData("link", "queued")]
    [InlineData("copy", "queued")]
    [InlineData("link", "scanned")]
    [InlineData("copy", "scanned")]
    public async Task OtherOneIdentifiedAndThenMovedAway_KeepsItsCandidate(string how, string when)
    {
        var (song, other, away) = (Write(At("A.mp3"), "作品"), At("B.mp3"), Folder + "-别处");
        Write(At("说明.txt"), "这里还有别的");
        if (!Duplicate(song, other, how)) return;
        Directory.CreateDirectory(away);
        var before = default((int, string, string?, int?, DateTime?, string?));
        if (when == "dialog")
            await Use<FilesService>().RunAsync(async s =>
            {
                var form = await s.BeginManualAddAsync(song);
                await ElsewhereAsync(Path.Combine(away, "A.mp3"), isBack: true);
                return await s.CommitAsync(form.CreateDraft("A", TopCategory.Audio));
            });
        else if (when is "queued" or "scanned")
        {
            var task = await SubmitAsync(song, isScan: when == "scanned");
            await ElsewhereAsync(Path.Combine(away, "A.mp3"), isBack: true);
            Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
            await Runner.ExecuteTaskAsync(task, null);
        }
        else
        {
            Website.RespondAsync = (_, _) =>
            {
                _beforeWriting = () => ElsewhereAsync(At("C.mp3"), isBack: when == "back");
                return Task.FromResult(Answer("matched"));
            };
            await IdentifyAsync(song);
        }
        Assert.Equal(when == "writing" ? ["B.mp3 = B", "C.mp3 = A"] : ["A.mp3 = A", "B.mp3 = B"], await RowsAsync());
        Assert.Equal(before, await ReadRowAsync(other));

        async Task ElsewhereAsync(string to, bool isBack)
        {
            MoveFolder(song, to);
            Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "B"));
            await IdentifyAsync(other, isScan: true);
            before = await ReadRowAsync(other);
            File.Move(other, Path.Combine(away, "B.mp3"));
            if (isBack) MoveFolder(to, song);
        }
    }

    /// <summary>看的时候只有一个名字，之后才建的硬链接，后台识别了，又暂时挪走了。两个同时在过，它的候选留着。</summary>
    /// <param name="isCopied">挪到了另一块盘上：拷过去，再删掉这个链接，剩下的又只有一个名字了。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LinkMadeMeanwhile_KeepsItsCandidateWhenItIsMovedAway(bool isCopied)
    {
        var (song, other) = (Write(At("A.mp3"), "作品"), At("B.mp3"));
        Write(At("说明.txt"), "这里还有别的");
        if (!CanProve) return;
        var (isSupported, before) = (true, default((int, string, string?, int?, DateTime?, string?)));
        Website.RespondAsync = (_, _) =>
        {
            _beforeWriting = async () =>
            {
                if (!(isSupported = HardLink(song, other))) return;
                Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "B"));
                await IdentifyAsync(other, isScan: true);
                before = await ReadRowAsync(other);
                if (isCopied) File.Copy(other, Folder + "-别处.mp3");
                if (isCopied) File.Delete(other);
                else File.Move(other, Folder + "-别处.mp3");
            };
            return Task.FromResult(Answer("matched"));
        };
        await IdentifyAsync(song);
        if (!isSupported) return;
        Assert.Equal(["A.mp3 = A", "B.mp3 = B"], await RowsAsync());
        Assert.Equal(before, await ReadRowAsync(other));
    }

    /// <summary>正在识别的挪到了别的文件夹，后台识别了留在原来文件夹里的那一份。它一直都在，不是这一个改的名，它的候选不能换成这次的结果。</summary>
    /// <param name="how">later copy 是请求识别之后才拷出来的，后台识别它的时候这一个还在。</param>
    /// <param name="when">asking 是问站点的时候，writing 是正要写进去的时候，preview 是在对话框里识别好了、正要入库的时候。</param>
    [Theory]
    [InlineData("copy", "asking")]
    [InlineData("copy", "writing")]
    [InlineData("link", "asking")]
    [InlineData("link", "writing")]
    [InlineData("later copy", "asking")]
    [InlineData("later copy", "writing")]
    [InlineData("copy", "preview")]
    public async Task CopyThatStaysBehind_KeepsItsCandidateWhenThisOneIsMovedAway(string how, string when)
    {
        var (song, other) = (Write(At("A.mp3"), "作品"), At("B.mp3"));
        Write(At("说明.txt"), "这里还有别的");
        if (how == "later copy") Mount("none");
        else if (!Duplicate(song, other, how)) return;
        var (before, isElsewhere) = (default((int, string, string?, int?, DateTime?, string?)), false);
        Website.RespondAsync = async (_, _) =>
        {
            if (isElsewhere) return Answer("matched", "B");
            if (when != "asking") _beforeWriting = ElsewhereAsync;
            else if (File.Exists(song)) await ElsewhereAsync();
            return Answer("matched");
        };
        if (when == "preview")
        {
            var preview = await Use<FilesService>().RunAsync(s => s.IdentifyForPreviewAsync(song, options: null));
            await Use<FilesService>().RunAsync(s => s.CommitAsync(Assert.IsType<IdentificationOutcome.Matched>(preview.Outcome).Draft));
        }
        else await IdentifyAsync(song);
        Assert.Equal(["A.mp3 = A", "B.mp3 = B"], await RowsAsync());
        Assert.Equal(before, await ReadRowAsync(other));

        async Task ElsewhereAsync()
        {
            if (how == "later copy") Duplicate(song, other, "copy");
            else File.Move(song, Folder + "-别处.mp3");
            isElsewhere = true;
            await IdentifyAsync(other, isScan: true);
            isElsewhere = false;
            before = await ReadRowAsync(other);
            if (how == "later copy") File.Move(song, Folder + "-别处.mp3");
        }
    }

    /// <summary>识别期间它删掉了，旁边早就有一份一模一样的，还没有登记过。结果记到那一份上，不留在没有了的名字上。只是一样长、时间也一样的另一首不行。</summary>
    /// <param name="how">link 是硬链接，copy 是存储不提供标识时拷出来的一份，other 是另一首。</param>
    [Theory]
    [InlineData("link", false)]
    [InlineData("copy", false)]
    [InlineData("other", false)]
    [InlineData("other", true)]
    public async Task OnlyTheOneBesideItIsLeft_TheResultGoesToIt(string how, bool isScan)
    {
        if (how == "other") Mount("none");
        var (song, other) = how == "other" ? WriteAlike() : (Write(At("A.mp3"), "作品"), At("B.mp3"));
        Write(At("说明.txt"), "这里还有别的");
        if (how != "other" && !Duplicate(song, other, how)) return;
        Website.RespondAsync = (_, _) =>
        {
            File.Delete(song);
            return Task.FromResult(Answer("matched"));
        };
        await Runner.ExecuteTaskAsync(isScan ? await SubmitDiscoveredAsync(song) : await SubmitAsync(song), null);
        Assert.Equal(how != "other" ? ["B.mp3 = A"] : isScan ? [] : ["A.mp3 = A"], await RowsAsync());
    }

    /// <summary>两个硬链接一直在一起。正在识别的 A 挪走了，另一个改成了 C，后台这时才识别到 C。后来才有的名字不一定是 A 改的，C 的候选留着，用户这次选的留在原处。</summary>
    /// <param name="how">copy 是存储不提供标识时拷出来的一份。</param>
    /// <param name="what">renamed 是 A 没有走远，改成了 E，两个新的名字分不出哪一个是它的。linked 是 A 改成了 E，C 是给它新建的硬链接，原来那个链接没有动。</param>
    [Theory]
    [InlineData("link", "asking")]
    [InlineData("link", "writing")]
    [InlineData("link", "writing", "renamed")]
    [InlineData("link", "writing", "linked")]
    [InlineData("copy", "asking")]
    [InlineData("copy", "writing")]
    public async Task OtherLinkIsRenamedAfterThisOneLeft_KeepsItsCandidate(string how, string when, string what = "gone")
    {
        var (song, other) = (Write(At("A.mp3"), "作品"), At("B.mp3"));
        Write(At("说明.txt"), "这里还有别的");
        if (!Duplicate(song, other, how)) return;
        var (task, before, isElsewhere) = (await SubmitAsync(song), default((int, string, string?, int?, DateTime?, string?)), false);
        Website.RespondAsync = async (_, _) =>
        {
            if (isElsewhere) return Answer("matched", "B");
            if (when == "writing") _beforeWriting = ElsewhereAsync;
            else if (File.Exists(song)) await ElsewhereAsync();
            return Answer("matched");
        };
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal(["A.mp3 = A", "C.mp3 = B"], await RowsAsync());
        Assert.Equal(before, await ReadRowAsync(At("C.mp3")));

        async Task ElsewhereAsync()
        {
            MoveFolder(song, what == "gone" ? Folder + "-别处.mp3" : At("E.mp3"));
            if (what == "linked") Assert.True(HardLink(At("E.mp3"), At("C.mp3")));
            else MoveFolder(other, At("C.mp3"));
            isElsewhere = true;
            await IdentifyAsync(At("C.mp3"), isScan: true);
            isElsewhere = false;
            before = await ReadRowAsync(At("C.mp3"));
        }
    }

    /// <summary>
    /// 存储不提供标识，扫描发现了两首一样长、时间也一样的。识别其中一首的时候它挪走了，另一首改了名。后台没有取内容的样本，分不清改了名的是哪一首，不能把结果记到另一首上。
    /// </summary>
    [Fact]
    public async Task AnotherSongOfTheSameLengthIsRenamed_TheScanDoesNotTakeItForThisOne()
    {
        Mount("none");
        var (song, other) = WriteAlike();
        Write(At("架子", "说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) =>
        {
            if (File.Exists(song)) Move((song, Folder + "-别处.mp3"), (other, At("C.mp3")));
            return Task.FromResult(Answer("matched"));
        };
        await Runner.ExecuteTaskAsync(await SubmitDiscoveredAsync(song), null);
        Assert.Empty(await RowsAsync());
    }

    /// <summary>同上，是一张专辑，旁边还有别的。文件夹看里面有哪些文件就分得清，照样跟到新的名字上。</summary>
    [Fact]
    public async Task AlbumBesideAnotherIsRenamed_TheScanFollowsIt()
    {
        Mount("none");
        Write(At("专辑", "01.mp3"), "作品");
        Write(At("另一张", "01.mp3"), "别的歌");
        Website.RespondAsync = (_, _) =>
        {
            if (Directory.Exists(At("专辑"))) MoveFolder(At("专辑"), At("社团 - 专辑"));
            return Task.FromResult(Answer("matched"));
        };
        await Runner.ExecuteTaskAsync(await SubmitDiscoveredAsync(At("专辑")), null);
        Assert.Equal(["社团 - 专辑 = A"], await RowsAsync());
    }

    /// <summary>
    /// 程序重新启动之前照 B 登记过，之后改成 A 没有跟上。用户识别 A，问站点的时候又改回了 B。没有记着那时旁边有哪些名字，标识证明是它、又只有一个名字的，照样认得出来，不会再多一条。
    /// </summary>
    [Fact]
    public async Task WorkRegisteredUnderItsFormerNameBeforeTheRestart_IsStillRecognised()
    {
        if (!CanProve) return;
        Write(At("B.mp3"), "作品");
        await StageBeforeTheRestartAsync(At("B.mp3"), "上次识别的");
        MoveFolder(At("B.mp3"), At("A.mp3"));
        Website.RespondAsync = (_, _) =>
        {
            if (File.Exists(At("A.mp3"))) MoveFolder(At("A.mp3"), At("B.mp3"));
            return Task.FromResult(Answer("matched"));
        };
        var task = await SubmitAsync(At("A.mp3"));
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal(["B.mp3 = 上次识别的"], await RowsAsync());
        Assert.Contains("保留现在的", ReadMessage(task));
    }

    /// <summary>旁边的硬链接是升级之前登记的，没有记过是哪个文件。扫描发现了另一个链接，问站点的时候下载工具把它删掉了。不能因为说不清旁边那一条是谁的，就给已经没有了的这一个留下一个候选。</summary>
    [Fact]
    public async Task LinkDeletedNextToOneRegisteredBeforeTheUpgrade_IsNotRegistered()
    {
        var (song, other) = (Write(At("A.mp3"), "作品"), At("B.mp3"));
        Write(At("说明.txt"), "这里还有别的");
        if (!HardLink(song, other)) return;
        await StageBeforeTheRestartAsync(other, "上次识别的");
        await ForgetRecordAsync(1);
        Website.RespondAsync = (_, _) =>
        {
            File.Delete(song);
            return Task.FromResult(Answer("matched"));
        };
        await Runner.ExecuteTaskAsync(await ScanOnceAsync(song), null);
        Assert.Equal(["B.mp3 = 上次识别的"], await RowsAsync());
    }

    /// <summary>程序上一次运行的时候留下的候选。这一次运行里没有记着登记的时候看到了什么。</summary>
    private async Task StageBeforeTheRestartAsync(string path, string title)
    {
        using var scope = Root.CreateScope();
        var draft = (await scope.ServiceProvider.GetRequiredService<FilesService>().BeginManualAddAsync(path)).CreateDraft(title, TopCategory.Audio);
        await ActivatorUtilities.CreateInstance<PendingIdentificationService>(scope.ServiceProvider, new SourceDiscovery()).SaveCandidateAsync(draft, default);
    }

    /// <summary>
    /// 在待识别列表里的，改名之后后台照新的名字识别出了候选。这次也问到了结果，要等它存好了，才能去掉后台的那一个，不然中间出了岔子，两个结果都没有了。
    /// </summary>
    /// <param name="why">照新的名字再问一次的时候：timeout 是站点没有答复，unmatched 是没有匹配上。discarded 是用户这期间丢弃了原来填的候选，任务不再继续。</param>
    [Theory]
    [InlineData("timeout", false)]
    [InlineData("timeout", true)]
    [InlineData("unmatched", false)]
    [InlineData("discarded", false)]
    public async Task ResultUnderTheNewName_IsKeptUntilThisOneIsStored(string why, bool isScan)
    {
        Mount("none");
        Write(At("A.mp3"), "作品");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(null);
        await IdentifyAsync(At("A.mp3"));
        if (why == "discarded") await StageAsync(At("A.mp3"), "原来填的");
        var isElsewhere = false;
        Website.RespondAsync = async (_, _) =>
        {
            if (isElsewhere) return Answer("matched", "B");
            if (!File.Exists(At("A.mp3"))) return why == "timeout" ? throw new TimeoutException() : null;
            MoveFolder(At("A.mp3"), At("B.mp3"));
            isElsewhere = true;
            await Runner.ExecuteTaskAsync(await ScanOnceAsync(At("B.mp3")), null);
            if (why == "discarded") await Use<PendingIdentificationService>().RunAsync(async s => { await s.DiscardAsync((await s.LoadDraftAsync(1))!); return true; });
            isElsewhere = false;
            return Answer("matched");
        };
        await IdentifyAsync(At("A.mp3"), isScan);
        Assert.Equal(why == "discarded" ? ["A.mp3 = ", "B.mp3 = B"] : [isScan ? "B.mp3 = B" : "B.mp3 = A"], await RowsAsync());
    }

    /// <summary>正要写进去的时候改走了，原来的名字上又换进来了另一首。存好之后再看一眼，看到的是那一首，它自己的那一条不能当成多余的去掉。</summary>
    [Theory]
    [InlineData("")]
    [InlineData("none")]
    public async Task AnotherSongMovedToTheOldName_KeepsItsOwnRecord(string identities)
    {
        if (identities.Length > 0) Mount(identities);
        else if (!CanProve) return;
        var (song, other) = (Write(At("A.mp3"), "作品"), Write(At("C.mp3"), "另一首，长得多"));
        var before = default((int, string, string?, int?, DateTime?, string?));
        Website.RespondAsync = (_, _) =>
        {
            _beforeWriting = async () =>
            {
                MoveFolder(song, At("B.mp3"));
                Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "C"));
                await IdentifyAsync(other);
                before = await ReadRowAsync(other);
                MoveFolder(other, song);
            };
            return Task.FromResult(Answer("imported"));
        };
        await IdentifyAsync(song, isImported: true);
        Assert.Contains("C.mp3 = C", await RowsAsync());
        Assert.Equal(before, await ReadRowAsync(other));
    }

    /// <summary>重新识别的时候没有匹配上，用户原来的结果还在。这期间挪到了别的文件夹里，后台在那里又识别了一遍：跟过去的是用户的那一条，后台的用不着了。</summary>
    [Fact]
    public async Task EarlierResult_StillFollowsWhenNothingIsFoundThisTime()
    {
        if (!CanProve) return;
        Write(At("A.mp3"), "作品");
        Write(At("子", "说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "用户选的"));
        await IdentifyAsync(At("A.mp3"));
        Website.RespondAsync = async (_, _) =>
        {
            Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "自动猜的"));
            MoveFolder(At("A.mp3"), At("子", "A.mp3"));
            await Runner.ExecuteTaskAsync(await SubmitDiscoveredAsync(At("子", "A.mp3")), null);
            return null;
        };
        await IdentifyAsync(At("A.mp3"));
        Assert.Equal(["子/A.mp3 = 用户选的"], await RowsAsync());
    }

    /// <summary>
    /// 用更好的版本换掉旧的：识别 A 的时候把旧的 B 删掉，A 改成了它的名字。B 这个名字早就在那里，那时却是旧的那一个，看得出是 A 改了名，用户选的跟过去，不能留在没有了的名字上。
    /// </summary>
    /// <param name="how">link 是下载文件夹里还有它的硬链接，symlink 是指到别处的链接，none 是存储不提供标识。都不能只靠标识证明。</param>
    /// <param name="isKnown">旧的那一个识别过，没有匹配上。</param>
    /// <param name="isWatched">监视着，新的名字后台也会识别。</param>
    [Theory]
    [InlineData("link", false, false)]
    [InlineData("link", true, false)]
    [InlineData("link", true, true)]
    [InlineData("symlink", false, false)]
    [InlineData("none", false, false)]
    [InlineData("none", false, true)]
    public async Task RenamedToTheNameOfTheVersionItReplaces_LeavesOneRecord(string how, bool isKnown, bool isWatched)
    {
        var (song, other, away) = (Write(At("A.mp3"), "新的更好的版本"), Write(At("B.mp3"), "旧的"), Folder + "-下载.mp3");
        Write(At("说明.txt"), "这里还有别的");
        if (how == "none") Mount("none");
        else if (how == "link" && !HardLink(song, away) || how == "symlink" && OperatingSystem.IsWindows()) return;
        if (how == "symlink")
        {
            File.Move(song, away);
            File.CreateSymbolicLink(song, away);
        }
        if (isKnown) await IdentifyAsync(other);
        if (isWatched) await WatchAsync();
        var isUsers = false;
        Website.RespondAsync = async (_, _) =>
        {
            if (!File.Exists(song)) return Answer("matched", isUsers ? "A" : "自动猜的");
            Move((other, Folder + "-旧的.mp3"), (song, other));
            if (isWatched) await UntilAsync(() => QueuedNames().Contains("B.mp3"));
            if (isWatched) await ExecuteQueuedAsync();
            isUsers = true;
            return Answer("matched");
        };
        await IdentifyAsync(song);
        if (isWatched) await Monitor.StopAsync(Folder);
        Assert.Equal(["B.mp3 = A"], await RowsAsync());
    }

    /// <summary>存储不提供标识，扫描发现了一张专辑，问站点的时候文件夹改了名。扫描的时候旁边还没有这个名字，看得出是它改的名，照新的名字登记。</summary>
    [Fact]
    public async Task AlbumFoundByTheScan_RenamedWhileIdentified_IsRegisteredWithoutIdentities()
    {
        Mount("none");
        Write(At("专辑", "01.mp3"), "第一首");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) =>
        {
            if (Directory.Exists(At("专辑"))) MoveFolder(At("专辑"), At("改了名的专辑"));
            return Task.FromResult(Answer("matched"));
        };
        var task = await ScanOnceAsync(At("专辑"));
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Equal(["改了名的专辑 = A"], await RowsAsync());
        Assert.True(IsSuccessful(task));
    }

    /// <summary>靠请求的时候旁边有些什么，分清是改了名，还是另一个。</summary>
    /// <param name="places">这次识别里叫过的名字，第一个是请求的时候给的。</param>
    /// <param name="beside">请求的时候这个文件夹里有哪些名字，后面带着冒号的大小不一样，带着问号的说不清是什么样，带着星号的是文件夹。为空时是不知道。</param>
    /// <param name="now">现在有哪些名字。</param>
    [Theory]
    [InlineData("A", "A", "B", "B", "B", true)] // 那时还没有 B
    [InlineData("A", "A B", "B", "B", "B", false)] // 早就在旁边
    [InlineData("A", "A", "B", "A B", "B", false)] // 登记 B 的时候 A 还在，是后来拷出来的一份
    [InlineData("A", "A L", "B", "B L", "B L", true)] // 旁边一样的那一个还在原处
    [InlineData("A", "A L", "B", "B", "B", false)] // 也不在了，B 可能是它改的名
    [InlineData("A", "A L", "B", "B L", "B L:", false)]
    [InlineData("A", "A L:", "B", "B", "B", true)] // 走了的那一个本来就不一样
    [InlineData("A", "A", "B", "B L", "B", false)] // 登记 B 的时候还有一个，A 可能改成了那一个
    [InlineData("A*", "A* L*", "B*", "B*", "B*", true)] // 是文件夹，别的走了说明不了它
    [InlineData("A", "", "B", "B", "B", false)] // 不知道那时旁边有什么
    [InlineData("A", "A", "B", "", "B", false)]
    [InlineData("A", "A", "B", "B", "", false)] // 不知道现在有什么
    [InlineData("A C", "A", "A", "", "", true)] // 自己也叫过 A，不用再看旁边的
    [InlineData("A C", "", "A", "", "", true)]
    [InlineData("A C", "A", "B", "B", "B", true)]
    [InlineData("A C", "A B", "B C", "", "", false)] // 那一个原来叫 B，后来才改成现在的名字
    [InlineData("A", "A", "子/B", "子/B", "子/B", false)] // 别的文件夹里的不知道
    [InlineData("A", "A", "a", "a", "a", true)] // 只改了大小写
    [InlineData("A", "A a", "a", "a", "a", false)] // 区分大小写的文件夹里，两个都在
    [InlineData("A", "A a", "B", "B", "B", false)] // 一个改成了 B，另一个也不在了
    [InlineData("A", "A a", "B", "B a", "B a", false)] // 只差大小写的，看不出登记 B 的时候还在的是哪一个
    [InlineData("A", "A B:", "B", "B", "B", true)] // 旁边的 B 那时是旧版本，后来换成了它
    [InlineData("A", "A a:", "a", "a", "a", false)] // 只差大小写的，分不出哪一个是它自己
    [InlineData("A", "A B?", "B", "B", "B", false)]
    [InlineData("A", "B:", "B", "B", "B", false)] // 没有列到它自己，不知道一样不一样
    public void NamesBesideIt_TellARenameFromAnotherFile(string places, string beside, string itsPlaces, string itsBeside, string now, bool expected)
    {
        Trail Read(string names, string all) => new([.. names.Split(' ').Select(Place)], List(all), 0);
        Assert.Equal(expected, Read(places, beside).IsOne(Read(itsPlaces, itsBeside), List(now)));
        Assert.Equal(expected, Read(itsPlaces, itsBeside).IsOne(Read(places, beside), List(now)));

        Names? List(string all) => all.Length == 0 ? null : new(all.Split(' ').Select(entry => (Place(entry),
            entry.EndsWith('?') ? default(FileStamp?) : entry.EndsWith('*') ? Names.Folder : new FileStamp(entry.EndsWith(':') ? 2 : 1, DateTime.UnixEpoch))));
        string Place(string name) => At(name.TrimEnd(':', '?', '*').Split('/'));
    }

    /// <summary>
    /// 一次从网络盘上拖进来很多个，每一个都要看旁边有哪些名字。文件夹没有变过的只列一遍，不然几千个文件要列几千遍。文件特别多、列得很慢的，还在往下列就接着等，不能当成存储没有答复。
    /// </summary>
    [Fact]
    public async Task ManyFilesSubmittedAtOnce_TheFolderIsListedOnlyWhenItHasChanged()
    {
        Mount("none");
        var isKept = _storage.HasFolderTimes(Folder); // Windows 上的 FAT32 和 exFAT 每次都要重新列，少放几个
        var files = Enumerable.Range(1, isKept ? 6 : 2).Select(i => Write(At($"{i}.mp3"), $"第 {i} 首")).ToArray();
        var (count, wait) = (0, TimeSpan.FromSeconds(1)); // 列完要六秒，比等一次答复的五秒长
        _storage.AlterInfos = (folder, entries) =>
        {
            if (folder == Folder) count++;
            return entries.Select(entry => { Thread.Sleep(wait); return entry; });
        };
        foreach (var file in files) await SubmitAsync(file);
        Assert.Equal(isKept ? 1 : files.Length, count);
        (wait, count) = (TimeSpan.Zero, 0);
        var names = (await _storage.ListNamesAsync(Folder, default))!; // 要看现在有哪些的时候，刚列过的不算
        Assert.Equal((1, files.Length), (count, files.Sum(file => names.CountAlike(file, file))));
    }

    /// <summary>刚列过一遍，里面又有了变化的，不能接着用：以为原来的名字还在的话，就分不清后来才有的是不是它改的名，同一个文件会留下两条。</summary>
    /// <param name="what">
    /// added 是又放进来了一个。renamed 是它改了名，文件夹的修改时间却没有变，Windows 上的 FAT32 和 exFAT 就是这样。no times 是这样的存储上，看不出有没有变过。
    /// </param>
    [Theory]
    [InlineData("nothing")]
    [InlineData("added")]
    [InlineData("renamed")]
    [InlineData("no times")]
    public async Task ListingOfAMomentAgo_IsNotUsedOnceTheFolderMayHaveChanged(string what)
    {
        Mount("none");
        _storage.HasNoFolderTimes = what == "no times";
        var (song, count) = (Write(At("A.mp3"), "作品"), 0);
        await _storage.ListNamesAsync(Folder, default, song);
        _storage.AlterInfos = (folder, entries) =>
        {
            if (folder == Folder) count++;
            return entries;
        };
        var time = Directory.GetLastWriteTimeUtc(Folder);
        await Task.Delay(20); // 修改时间没有那么细
        if (what == "added") Write(At("后来放的.mp3"), "后来放的");
        if (what == "renamed")
        {
            MoveFolder(At("A.mp3"), song = At("B.mp3"));
            Directory.SetLastWriteTimeUtc(Folder, time);
        }
        var names = (await _storage.ListNamesAsync(Folder, default, song))!;
        Assert.Equal((what == "nothing" && _storage.HasFolderTimes(Folder) ? 0 : 1, 1), (count, names.CountAlike(song, song)));
    }

    /// <summary>再来一个一模一样的。</summary>
    /// <returns>这里做不到时为 false。</returns>
    private bool Duplicate(string song, string other, string how)
    {
        if (how == "link") return HardLink(song, other);
        if (how == "copy")
        {
            Mount("none");
            Thread.Sleep(20);
            File.Copy(song, other);
            File.SetLastWriteTimeUtc(other, File.GetLastWriteTimeUtc(song));
            return true;
        }
        if (OperatingSystem.IsWindows()) return false; // 建链接要管理员权限
        var original = Folder + "-原件.mp3";
        File.Move(song, original);
        foreach (var link in new[] { song, other }) File.CreateSymbolicLink(link, original);
        return true;
    }

    /// <summary>后台识别一个文件，和监视发现的一样。</summary>
    private async Task<string> SubmitDiscoveredAsync(string path)
    {
        var now = Root.GetRequiredService<SourceDiscovery>().Now;
        return (await Use<FilesService>().RunAsync(s => s.IdentifyDiscoveredAsync(path, new IdentificationOptions { AutoAddToDatabase = false }, now, foundAt: now)))!;
    }
}
