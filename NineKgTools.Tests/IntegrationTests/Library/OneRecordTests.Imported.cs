using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>
/// 入库之前核对还是不是识别时的那一个，换成了另一个的先请用户核对。核对完了、正要写进库里的那一下又变了的，写进去之后马上再看一眼：
/// 换成了另一个的，入库的说的不是它，要退回去；重新存过、接着往里写的还是它。写进去以后再变的，是入了库以后的事。
/// </summary>
public sealed partial class OneRecordTests
{
    /// <summary>待入库列表里的，从库里读出来。</summary>
    private async Task<MediaDraft> LoadAsync(string path)
    {
        var id = (await ReadRowAsync(path)).Id;
        return (await Use<PendingIdentificationService>().RunAsync(s => s.LoadDraftAsync(id)))!;
    }

    /// <param name="how">dialog 是在对话框里刚识别出来的，form 是手动添加，别的是待入库列表里的：staged 是直接写进库里的一条，不问站点。</param>
    private async Task<MediaDraft> OpenAsync(string how, string path)
    {
        if (how == "dialog") return Assert.IsType<IdentificationOutcome.Matched>((await Use<FilesService>().RunAsync(s => s.IdentifyForPreviewAsync(path, options: null))).Outcome).Draft;
        if (how == "form") return (await Use<FilesService>().RunAsync(s => s.BeginManualAddAsync(path))).CreateDraft("A", TopCategory.Audio);
        if (how == "staged") await StageAsync(path, "A");
        else await IdentifyAsync(path);
        return await LoadAsync(path);
    }

    /// <param name="how">batch 是在列表里选了一批，别的是单独一部。</param>
    /// <returns>没有入库的原因，入了库的为空。</returns>
    private async Task<string?> CommitAsync(MediaDraft draft, string how = "")
    {
        if (how == "batch") return (await Root.GetRequiredService<PendingBatchService>().ApproveAsync([draft])).Items.Single() is { Success: false, Message: var why } ? why : null;
        try
        {
            await Use<FilesService>().RunAsync(s => s.CommitAsync(draft));
            return null;
        }
        catch (MediaConflictException ex) { return ex.Message; }
    }

    /// <summary>入库，正要写进去的那一下做些什么。</summary>
    /// <param name="how">scan 是后台识别的，task 是用户点的识别，都直接入库。accepted 是单个文件换成了另一个、用户已经核对过。别的见 <see cref="OpenAsync"/>。</param>
    /// <param name="isAfterwards">已经写进去了，正在存封面的时候才做。</param>
    private async Task ImportWhileAsync(string how, string path, Func<Task> change, bool isAfterwards = false)
    {
        var isTask = how is "scan" or "task";
        Website.RespondAsync = (_, _) =>
        {
            if (isTask) Prepare();
            return Task.FromResult<WorkMetadata?>(AudioWork("A", "1") with { Poster = new WorkImage("", null, [1, 2, 3], null, 0, 0) });
        };
        if (isTask) await IdentifyAsync(path, how == "scan", isImported: true);
        else
        {
            var draft = await OpenAsync(how == "accepted" ? "dialog" : how, path);
            if (how == "accepted")
            {
                ReplaceWithLookAlike(path);
                Assert.NotNull(await CommitAsync(draft));
                draft.IsFileAccepted = true;
            }
            Prepare();
            await CommitAsync(draft, how);
        }
        Assert.Null(_beforeWriting);

        void Prepare() => _beforeWriting = !isAfterwards ? change : () =>
        {
            _beforeWriting = async () =>
            {
                Assert.Equal(1, await CountMediasAsync());
                await change();
            };
            return Task.CompletedTask;
        };
    }

    /// <summary>等着入库的时候换成了另一首，长度和时间碰巧都一样，标识说得清不是原来那一个。单独一部还是一批都要先核对，候选留着，同一批的别的照常入库。原来的放了回来，或者他核对过现在的这一首，才入库。</summary>
    /// <param name="how">怎样入库的：batch 是选了一批，single 是单独一部，accepted 是核对过现在的这一首，returned 是原来的放了回来。</param>
    /// <param name="isWriting">入库之前核对的时候还没有换，正要写进库里的时候才换的。</param>
    [Theory]
    [InlineData("batch", false, true)]
    [InlineData("single", false, true)]
    [InlineData("accepted", false, true)]
    [InlineData("returned", true, true)]
    [InlineData("batch", false)]
    [InlineData("single", false)]
    [InlineData("accepted", false)]
    [InlineData("returned", false)]
    [InlineData("batch", true)]
    [InlineData("accepted", true)]
    public async Task CandidateWhoseFileWasReplaced_IsImportedOnlyAfterItIsChecked(string how, bool isFolder, bool isWriting = false)
    {
        if (!CanProve) return;
        var (path, song, other) = (isFolder ? At("专辑") : At("A.mp3"), isFolder ? At("专辑", "01.mp3") : At("A.mp3"), At("后面.mp3"));
        Write(song, "作品");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        await IdentifyAsync(path);
        await StageAsync(Write(other, "同一批里的另一首"), "另一首");
        var (draft, away, notice) = (await LoadAsync(path), "", "");
        if (isWriting) _beforeWriting = () => { away = ReplaceWithLookAlike(song); return Task.CompletedTask; };
        else away = ReplaceWithLookAlike(song);
        if (how == "batch")
        {
            var items = (await Root.GetRequiredService<PendingBatchService>().ApproveAsync([draft, await LoadAsync(other)])).Items;
            Assert.Equal([false, true], items.Select(item => item.Success));
            notice = items[0].Message;
        }
        else notice = await CommitAsync(draft);
        Assert.Contains(isWriting ? "换成了另一个，没有入库" : "不一样了，没有入库", notice);
        Assert.Contains($"{Path.GetFileName(path)} = A", await RowsAsync());
        Assert.Equal(how == "batch" ? 1 : 0, await CountMediasAsync());
        if (how is "batch" or "single") return;

        draft = await LoadAsync(path);
        if (how == "returned") File.Move(away, song, overwrite: true);
        else
        {
            Assert.NotNull(await CommitAsync(draft));
            draft.IsFileAccepted = true;
        }
        Assert.Null(await CommitAsync(draft));
        Assert.Equal(1, await CountMediasAsync());
        Assert.DoesNotContain("#", (await ReadSourcesAsync(1)).Single().Rest); // 核对清楚了，不用再记着换过
    }

    /// <summary>
    /// 第一次入库的，正要写进库里的那一下换成了另一个，存储又断开了。写进去之后核实不了，不能当作已经入了库：退回待入库，同一批的别的照常入库。接上之后换上来的要先核对，原来的放了回来、一直没有换过的再点一次就入库。
    /// </summary>
    /// <param name="by">怎样入库的，见 <see cref="OpenAsync"/>。batch 是和另一首一起选了一批，task 是用户点的识别、识别出来就直接入库。</param>
    /// <param name="how">怎样断开的：hang 是一直没有答复，error 是报错，gone 是只剩下空的挂载点。</param>
    [Theory]
    [InlineData("batch", "hang", false, true)]
    [InlineData("batch", "error", true, true)]
    [InlineData("batch", "hang", true, false)]
    [InlineData("list", "hang", true, true)]
    [InlineData("list", "error", false, true)]
    [InlineData("list", "gone", true, true)]
    [InlineData("list", "hang", false, false)]
    [InlineData("dialog", "error", true, true)]
    [InlineData("dialog", "gone", false, false)]
    [InlineData("form", "hang", false, true)]
    [InlineData("task", "hang", false, true)]
    [InlineData("task", "error", true, true)]
    [InlineData("task", "gone", true, false)]
    public async Task CandidateWhoseStorageIsLostWhileItIsWritten_GoesBackToPending(string by, string how, bool isFolder, bool isReplaced)
    {
        if (!CanProve) return;
        var (path, song, away, lost) = (isFolder ? At("专辑") : At("A.mp3"), isFolder ? At("专辑", "01.mp3") : At("A.mp3"), "", Folder + "-断开的");
        Write(song, "作品");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = by == "task" ? null : await OpenAsync(by, path);
        if (by == "batch") await StageAsync(Write(At("后面.mp3"), "同一批里的另一首"), "另一首");
        Task Disconnect()
        {
            if (isReplaced) away = ReplaceWithLookAlike(song);
            if (how == "hang") _storage.Hang(path);
            else if (how == "error") _storage.Failing = at => at == path ? new IOException("网络名不再可用。") : null;
            else
            {
                MoveFolder(Folder, lost);
                Directory.CreateDirectory(Folder);
            }
            return Task.CompletedTask;
        }
        if (by != "task") _beforeWriting = Disconnect;
        else Website.RespondAsync = (_, _) =>
        {
            _beforeWriting = Disconnect;
            return Task.FromResult(Answer("matched"));
        };
        var others = by == "batch" ? 1 : 0;
        if (by == "task")
        {
            var task = await SubmitAsync(path, isImported: true);
            await Runner.ExecuteTaskAsync(task, null);
            Assert.Contains("读不了它的内容，看不出换过没有，已放进待入库", ReadMessage(task));
        }
        else if (by == "batch")
        {
            var items = (await Root.GetRequiredService<PendingBatchService>().ApproveAsync([draft!, await LoadAsync(At("后面.mp3"))])).Items;
            Assert.Equal([false, true], items.Select(item => item.Success));
            Assert.Contains("没有入库", items[0].Message);
        }
        else Assert.Contains("没有入库", await CommitAsync(draft!));
        Assert.Equal(others, await CountMediasAsync());
        _storage.Recover();
        _storage.Failing = null;
        if (how == "gone")
        {
            Directory.Delete(Folder);
            MoveFolder(lost, Folder);
        }
        Assert.Contains($"{Path.GetFileName(path)} = A", await RowsAsync());
        if (isReplaced)
        {
            Assert.Contains("不一样了，没有入库", await CommitAsync(await LoadAsync(path)));
            Assert.Equal(others, await CountMediasAsync());
            File.Move(away, song, overwrite: true);
        }
        Assert.Null(await CommitAsync(await LoadAsync(path)));
        Assert.Equal(others + 1, await CountMediasAsync());
    }

    /// <summary>同上，是后台扫描到、自动入库的。整个撤回来，留在待识别里说明存储读不到，不能在库里留下没有核实过的。接上之后再扫描一次，识别的是现在在那里的，照常入库。</summary>
    [Theory]
    [InlineData("hang", true)]
    [InlineData("gone", false)]
    public async Task ScannedWorkWhoseStorageIsLostWhileItIsWritten_IsIdentifiedAgain(string how, bool isReplaced)
    {
        if (!CanProve) return;
        var (song, lost) = (Write(At("A.mp3"), "作品"), Folder + "-断开的");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (query, _) => Task.FromResult(query.FileName.Contains("说明") ? null : Answer("matched"));
        var task = await SubmitAsync(song, isScan: true, isImported: true);
        _beforeWriting = () =>
        {
            if (isReplaced) ReplaceWithLookAlike(song);
            if (how == "hang") _storage.Hang(song);
            else
            {
                MoveFolder(Folder, lost);
                Directory.CreateDirectory(Folder);
            }
            return Task.CompletedTask;
        };
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Contains("所在的存储读不到", ReadMessage(task));
        Assert.Equal(["A.mp3 = "], await WorksAsync());
        Assert.Equal(0, await CountMediasAsync());
        _storage.Recover();
        if (how == "gone")
        {
            Directory.Delete(Folder);
            MoveFolder(lost, Folder);
        }
        await IdentifyAsync(song, isScan: true, isImported: true);
        Assert.Equal(["A.mp3 = A"], await WorksAsync());
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>
    /// 入库的时候看出换成了另一个，退回来的候选刷新页面、重新启动之后，还是要先核对。存储不提供标识，换上来的一样长、时间也一样，只有内容的样本分得清，它要跟着候选一起保存。
    /// 单独一部、选了一批都一样，同一批别的照常入库。原来的放了回来，或者他核对过现在的这一个，才入库。
    /// </summary>
    /// <param name="how">见 <see cref="CandidateWhoseFileWasReplaced_IsImportedOnlyAfterItIsChecked"/>。</param>
    /// <param name="identities">reused place 是换上来的那一个用了空出来的编号和创建时间，标识看上去一点没有变。</param>
    [Theory]
    [InlineData("single", false)]
    [InlineData("single", true)]
    [InlineData("batch", false)]
    [InlineData("batch", true)]
    [InlineData("accepted", false)]
    [InlineData("accepted", true)]
    [InlineData("accepted", false, "reused place")]
    [InlineData("accepted", true, "reused place")]
    [InlineData("returned", false)]
    [InlineData("returned", true)]
    [InlineData("returned", false, "reused place")]
    [InlineData("returned", true, "reused place")]
    public async Task ReturnedCandidate_StillHasToBeCheckedAfterItIsReloaded(string how, bool isFolder, string identities = "none")
    {
        Mount(identities);
        var (path, song, other, away) = (isFolder ? At("专辑") : At("A.mp3"), isFolder ? At("专辑", "01.mp3") : At("A.mp3"), At("后面.mp3"), "");
        Write(song, "作品");
        await ImportWhileAsync("task", path, () => { away = ReplaceWithLookAlike(song); return Task.CompletedTask; });
        await StageAsync(Write(other, "同一批里的另一首"), "另一首");
        var before = await ReadRowAsync(path);
        for (var tries = 0; tries < 2; tries++)
        {
            var draft = await LoadAsync(path);
            if (how != "batch") Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
            else if (tries == 0) Assert.Equal([false, true], (await Root.GetRequiredService<PendingBatchService>().ApproveAsync([draft, await LoadAsync(other)])).Items.Select(item => item.Success));
            Assert.Equal(before, await ReadRowAsync(path));
            Assert.Equal(how == "batch" ? 1 : 0, await CountMediasAsync());
            if (how == "accepted")
            {
                draft.IsFileAccepted = true;
                Assert.Null(await CommitAsync(draft));
                Assert.Equal(1, await CountMediasAsync());
                return;
            }
        }
        if (how != "returned") return;
        File.Move(away, song, overwrite: true);
        Assert.Null(await CommitAsync(await LoadAsync(path)));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>重新启动、换了一个 USB 口之后，整块盘的设备号变了，文件的编号和创建时间没有变。换上来的另一首照样看得出来，没有换的照常入库。</summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task DeviceNumberThatChanged_DoesNotHideWhatWasReplaced(bool isFolder, bool isReplaced)
    {
        if (!OperatingSystem.IsLinux() || !CanProve) return;
        var device = "811";
        _storage.Alter = (_, found) => found.Identity?.Split(':', 4) is [var system, _, var index, var created] ? found with { Identity = $"{system}:{device}:{index}:{created}" } : found;
        var (path, song) = isFolder ? (At("专辑"), At("专辑", "01.mp3")) : (At("A.mp3"), At("A.mp3"));
        Write(song, "作品");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", path);
        if (isReplaced) ReplaceWithLookAlike(song);
        device = "821";
        Assert.Equal(isReplaced, await CommitAsync(draft) != null);
        Assert.Equal(isReplaced ? 0 : 1, await CountMediasAsync());
    }

    /// <summary>整个库拷到了新硬盘上，接在原来的位置。标识全都变了，放着它的文件夹也不是原来的那一个，内容没有变，等着入库的照常入库，不用一个个核对。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CandidateCopiedToANewDiskWithTheWholeLibrary_IsImportedWithoutAsking(bool isFolder)
    {
        var path = isFolder ? At("专辑") : At("A.mp3");
        Write(isFolder ? At("专辑", "01.mp3") : path, "作品");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        await IdentifyAsync(path);
        await CopyToANewDiskAsync();
        Assert.Null(await CommitAsync(await LoadAsync(path)));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>整个库拷到新硬盘上，接在原来的位置。标识全都变了，修改时间没有变。</summary>
    private async Task CopyToANewDiskAsync()
    {
        await Task.Delay(20);
        var (disk, old) = (Folder + "-新硬盘", Folder + "-旧硬盘");
        foreach (var file in Directory.GetFiles(Folder, "*", SearchOption.AllDirectories))
        {
            var copy = Path.Combine(disk, Path.GetRelativePath(Folder, file));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(file, copy);
            File.SetLastWriteTimeUtc(copy, File.GetLastWriteTimeUtc(file));
        }
        MoveFolder(Folder, old);
        MoveFolder(disk, Folder);
    }

    /// <summary>识别的时候存储不提供标识，后来有了：拷到了本机的磁盘上，或者系统升级过。没有东西可以比，不能说它换过，不用请用户核对。</summary>
    /// <param name="isPartly">只是那时读不到最大的那一首的标识，别的都有。</param>
    [Theory]
    [InlineData(true, "list")]
    [InlineData(true, "batch")]
    [InlineData(false, "list")]
    [InlineData(true, "list", true)]
    [InlineData(false, "dialog", true)]
    public async Task CandidateOfAStorageWithoutIdentities_IsImportedOnceItHasThem(bool isFolder, string how, bool isPartly = false)
    {
        var path = isFolder ? At("专辑") : At("A.mp3");
        var song = Write(isFolder ? At("专辑", "01.mp3") : path, "最长的一首，比别的都长，长得多");
        if (isPartly) _storage.Alter = (place, found) => place == song ? found with { Identity = null } : found;
        else Mount("none");
        if (isFolder) Write(At("专辑", "02.mp3"), "短的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync(how, path);
        _storage.Alter = null;
        Assert.Null(await CommitAsync(draft, how));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>对话框、表单开着的时候，或者在列表里等着的时候变过，但还是那一部。直接入库，写进去之后再看的那一眼也不能改主意。</summary>
    /// <param name="what">
    /// nested 是解压出来多了一层，把里面的一层挪了出来，外面的只剩说明；nested, empty 是外面的删掉了。flattened 是文件都拿出来，重新建了文件夹再放回去。
    /// largest 是最大的一首重新存过，edited file 是网络盘上的一首在原处改了标签，大小和时间都没有变。linked 是整个文件夹链接到别处。remounted 是网络盘重新接上之后，编号和创建时间都变了，remounted file 是单个文件。
    /// </param>
    [Theory]
    [InlineData("nested", "list")]
    [InlineData("nested", "dialog")]
    [InlineData("nested", "form")]
    [InlineData("nested, empty", "list")]
    [InlineData("nested, empty", "dialog")]
    [InlineData("nested, empty", "form")]
    [InlineData("flattened", "list")]
    [InlineData("flattened", "dialog")]
    [InlineData("flattened", "form")]
    [InlineData("largest", "list")]
    [InlineData("largest", "dialog")]
    [InlineData("largest", "form")]
    [InlineData("edited file", "dialog")]
    [InlineData("edited file", "form")]
    [InlineData("linked", "dialog")]
    [InlineData("remounted", "list")]
    [InlineData("remounted", "dialog")]
    [InlineData("remounted", "form")]
    [InlineData("remounted file", "list")]
    [InlineData("remounted file", "dialog")]
    [InlineData("remounted file", "form")]
    public async Task ChangedWorkThatIsStillTheSame_IsImportedWithoutAsking(string what, string how)
    {
        if (what == "linked" && !OperatingSystem.IsLinux() || !CanProve) return;
        var (path, outer, isRemounted) = (what.EndsWith("file") ? At("A.mp3") : At("A"), Folder + "-外面的一层", false);
        _storage.IsOnNetwork = what == "edited file";
        if (what.StartsWith("remounted"))
        {
            _storage.IsOnNetwork = true;
            _storage.Alter = (place, found) => isRemounted && SourcePresence.IsInside(path, place) && found.Identity is { } identity ? found with { Identity = Shift(identity, TimeSpan.FromHours(-1), "f" + identity.Split(':')[2]) } : found;
        }
        if (what.EndsWith("file")) Write(path, "旧的标签，后面都一样");
        else foreach (var name in new[] { "01.mp3", "02.mp3", "03.mp3" })
                Write(Path.Combine(what == "linked" ? outer : what.StartsWith("nested") ? At("A", "A") : path, name), $"{name}，第一张" + (name == "01.mp3" ? "，最长" : ""));
        if (what == "linked") Directory.CreateSymbolicLink(path, outer);
        if (what == "nested") Write(At("A", "解压说明.txt"), "空的");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync(how, path);
        await Task.Delay(20);
        if (what.StartsWith("nested"))
        {
            outer = At("外面的一层");
            Move((path, outer), (Path.Combine(outer, "A"), path));
            if (what == "nested, empty") Directory.Delete(outer);
        }
        if (what == "flattened")
        {
            MoveFolder(path, outer);
            Directory.CreateDirectory(path);
            foreach (var file in Directory.GetFiles(outer)) File.Move(file, Path.Combine(path, Path.GetFileName(file)));
        }
        if (what == "largest") Retag(At("A", "01.mp3"));
        if (what == "edited file")
        {
            var modified = File.GetLastWriteTimeUtc(path);
            await using (var file = new FileStream(path, FileMode.Open, FileAccess.Write)) file.Write("新"u8);
            File.SetLastWriteTimeUtc(path, modified);
        }
        isRemounted = true;
        Assert.Null(await CommitAsync(draft));
        Assert.Equal([$"{Path.GetFileName(path)} = A"], await RowsAsync());
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>
    /// 正要写进去的那一下，或者刚写进去的时候，改标签的软件重新存过，原来的留作了备份。作品还是原来的名字上的这一个，不能跟着备份走。换成说不清的名字的，不知道哪个才是，请用户核对，候选也留在原来的名字上。
    /// </summary>
    /// <param name="identities">见 <see cref="RenameFixture.Mount"/>，都是证明不了的。刚识别的记着那时旁边有什么，从待入库列表里点的、核对过换上来的那一个的不知道，备份也可能早就在那里、现在的是换上来的另一首，请用户核对。</param>
    [Theory]
    [InlineData("A.mp3.bak", "list", false)]
    [InlineData("A.mp3.bak", "batch", false)]
    [InlineData("A.mp3.bak", "accepted", false)]
    [InlineData("A.mp3.bak", "scan", false)]
    [InlineData("A.mp3.bak", "list", true)]
    [InlineData("A.mp3.bak", "batch", true)]
    [InlineData("B.bak", "list", false)]
    [InlineData("A.mp3.bak", "dialog", false, "none")]
    [InlineData("A.mp3.bak", "task", false, "reused place")]
    [InlineData("A.mp3.bak", "list", false, "none")]
    [InlineData("A.bak", "batch", false, "reused place")]
    [InlineData("A.mp3.bak", "accepted", false, "none")]
    [InlineData("B.bak", "list", false, "reused name")]
    public async Task SongSavedWithABackupWhileItIsImported_KeepsItsRecord(string backup, string how, bool isAfterwards, string identities = "")
    {
        if (identities.Length > 0) Mount(identities);
        else if (!CanProve) return;
        var song = Write(At("A.mp3"), "第一首");
        Write(At("说明.txt"), "这里还有别的");
        await ImportWhileAsync(how, song, async () =>
        {
            MoveFolder(song, At(backup));
            await Task.Delay(20);
            Write(song, "改过标签的第一首");
        }, isAfterwards);
        Assert.Equal(["A.mp3 = A"], await RowsAsync());
        Assert.Equal(backup == "B.bak" || identities.Length > 0 && how is not ("dialog" or "task") ? 0 : 1, await CountMediasAsync());
    }

    /// <summary>正要写进去的那一下，原来的那一个改了名，原来的名字上又放进来另一个。作品跟着原来的那一个走，不用退回去，改名之后又改过标签的也一样。用户核对过换上来的那一个的，跟着他核对的那一个。</summary>
    [Theory]
    [InlineData("list", false)]
    [InlineData("list", false, true)]
    [InlineData("batch", false, true)]
    [InlineData("list", true)]
    [InlineData("batch", false)]
    [InlineData("dialog", false)]
    [InlineData("dialog", true)]
    [InlineData("form", false)]
    [InlineData("accepted", false)]
    [InlineData("task", false)]
    [InlineData("scan", true)]
    public async Task OriginalRenamedWhileItIsImported_KeepsItsWork(string how, bool isFolder, bool isTagged = false)
    {
        if (!CanProve) return;
        var (path, song, other) = isFolder ? (At("A"), At("A", "01.mp3"), At("B")) : (At("A.mp3"), At("A.mp3"), At("B.mp3"));
        Write(song, "作品");
        Write(At("说明.txt"), "这里还有别的");
        await ImportWhileAsync(how, path, async () =>
        {
            MoveFolder(path, other);
            if (isTagged) await File.AppendAllTextAsync(other, "，改过标签");
            await Task.Delay(20);
            Write(song, "另一首，后来放进来的");
        });
        Assert.Equal([$"{Path.GetFileName(other)} = A"], await RowsAsync());
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>
    /// 识别的那一首改了名，换上来的这一首用户核对过，正要写进去的那一下又换掉了。要找的是他核对过的这一首，不是识别时的那一首。没有标识的存储上看样本，最容易认错。
    /// </summary>
    /// <param name="hasBackup">换上来的那一首旁边还有它的一份备份，和它一起放进来的。识别的时候那里没有它，也不能当成是正要写的那一下改标签的软件留的：现在的不是改过标签的那一首。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AcceptedFileReplacedWhileItIsImported_DoesNotGoBackToTheFormerOne(bool hasBackup)
    {
        Mount("none");
        var song = Write(At("A.mp3"), "作品");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("dialog", song);
        MoveFolder(song, At("B.mp3"));
        Write(song, "换上来的更好的版本，长得多");
        if (hasBackup) File.Copy(song, song + ".bak");
        Assert.NotNull(await CommitAsync(draft));
        draft.IsFileAccepted = true;
        _beforeWriting = () => { Write(song, "和这部作品没有关系的另一首，更长，长得多"); return Task.CompletedTask; };
        Assert.Contains("没有入库", await CommitAsync(draft));
        Assert.Equal(["A.mp3 = A"], await RowsAsync());
        Assert.Equal(0, await CountMediasAsync());
    }

    /// <summary>换上来的、用户核对过的这一首，识别的时候就在旁边，叫别的名字。正要写进去的那一下它又改回了原来的名字，照样跟着它：识别时旁边有些什么，说的不是它。</summary>
    [Fact]
    public async Task AcceptedFileThatTakesItsOldNameBackWhileItIsImported_KeepsItsWork()
    {
        Mount("none");
        var (song, beside) = (Write(At("A.mp3"), "作品"), Write(At("B.mp3"), "更好的版本，长得多"));
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", song);
        MoveFolder(song, Folder + "-原来的.mp3");
        MoveFolder(beside, song);
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        draft.IsFileAccepted = true;
        _beforeWriting = () =>
        {
            MoveFolder(song, beside);
            Write(song, "和这部作品没有关系的另一首，更长，长得多");
            return Task.CompletedTask;
        };
        Assert.Null(await CommitAsync(draft));
        Assert.Equal(["B.mp3 = A"], await RowsAsync());
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>已经写进去了，正在存封面的时候每一首都改了标签，或者还在往里拷。那是入了库以后的事，不能又退回去。</summary>
    /// <param name="identities">network 是 Samba 的样子：每写一次，它给的创建时间就变。</param>
    [Theory]
    [InlineData("task", "", true)]
    [InlineData("scan", "", true)]
    [InlineData("list", "", true)]
    [InlineData("task", "", false)]
    [InlineData("scan", "", false)]
    [InlineData("batch", "none", true)]
    [InlineData("task", "none", true)]
    [InlineData("scan", "none", true)]
    [InlineData("task", "none", false)]
    [InlineData("scan", "none", false)]
    [InlineData("list", "network", true)]
    [InlineData("scan", "network", true)]
    public async Task WorkThatChangesOnceItIsImported_StaysInTheLibrary(string how, string identities, bool isFolder)
    {
        if (identities == "none") Mount("none");
        else if (!CanProve) return;
        _storage.IsOnNetwork = identities == "network";
        var path = isFolder ? At("专辑") : At("A.mp3");
        string[] songs = isFolder ? [At("专辑", "01.mp3"), At("专辑", "02.mp3"), At("专辑", "03.mp3")] : [path];
        foreach (var song in songs) Write(song, $"{Path.GetFileName(song)}，第一张");
        Write(At("说明.txt"), "这里还有别的");
        await ImportWhileAsync(how, path, () =>
        {
            foreach (var song in songs)
                if (identities.Length == 0) Retag(song);
                else WriteMore(song, "，又拷进来了一些，比原来的还要长");
            if (identities == "network") ForgetIdentities("creation time");
            return Task.CompletedTask;
        }, isAfterwards: true);
        Assert.Equal([$"{Path.GetFileName(path)} = A"], await RowsAsync());
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>
    /// 换成了另一首，正要退回去的时候数据库出错，或者用户取消了任务。撤回和存成候选是一起的，不会只做一半：没能退回的还在库里，告诉用户去核对。取消了的照样退回。
    /// 任务出错了会自己再试一次，那时它已经在库里，不能因此说成已入库。
    /// </summary>
    /// <param name="how">form 和 list 是用户入库，task 和 scan 是任务自动入库。cancelled 是取消，别的是出错。</param>
    [Theory]
    [InlineData("form")]
    [InlineData("list")]
    [InlineData("task")]
    [InlineData("scan")]
    [InlineData("cancelled")]
    public async Task ImportThatCannotBeTakenBack_IsNotLost(string how)
    {
        if (!CanProve) return;
        Root.GetRequiredService<Config>().Tasks.RetryCount = 3;
        var (song, task, isTask) = (Write(At("A.mp3"), "作品"), "", how is "task" or "scan" or "cancelled");
        Website.RespondAsync = (_, _) =>
        {
            if (isTask) _beforeWriting = ReplaceAsync;
            return Task.FromResult(Answer("matched"));
        };
        if (isTask)
        {
            await Runner.ExecuteTaskAsync(task = await SubmitAsync(song, how == "scan", isImported: true), null);
            var last = Runner.GetExecutionHistory().Single(item => item.TaskId == task); // 没有的话是还要再试
            if (how != "cancelled") Assert.Equal((false, true), (last.Success, last.Message!.Contains("已经入库了，可是")));
        }
        else
        {
            var draft = await OpenAsync(how, song);
            _beforeWriting = ReplaceAsync;
            Assert.Contains("已经入库了", await CommitAsync(draft));
        }
        Assert.Null(_beforeWriting);
        Assert.Equal(["A.mp3 = A"], await RowsAsync());
        Assert.Equal(how == "cancelled" ? 0 : 1, await CountMediasAsync());

        Task ReplaceAsync()
        {
            ReplaceWithLookAlike(song);
            _beforeWriting = () => how == "cancelled" ? Runner.CancelByIdAsync(task) : throw new InvalidOperationException("SQLite Error 5: 'database is locked'.");
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// 监视着，正要写进去的那一下换成了另一首。还没有来得及退回去，换上来的那一首又改了名，标识证明不了的存储上记录照通知跟着它走了。到了新的名字上也还不是原来那一首，照样要退回去。
    /// </summary>
    [Theory]
    [InlineData("list", "none")]
    [InlineData("task", "reused name")]
    public async Task NewFileThatIsRenamedBeforeTheImportIsTakenBack_DoesNotKeepIt(string how, string identities)
    {
        if (IsMac) return; // 挨得这么近的几次改名会合并成一条通知，记录留在原处，不会被带走
        Mount(identities);
        var song = Write(At("A.mp3"), "作品");
        Write(At("说明.txt"), "这里还有别的");
        await WatchAsync();
        await ImportWhileAsync(how, song, async () =>
        {
            File.Move(song, Folder + "-别处.mp3");
            await Task.Delay(20);
            Write(song, "另一首，后来放进来的，和这部作品没有关系");
            _beforeWriting = async () =>
            {
                MoveFolder(song, At("C.mp3"));
                await UntilAsync(async () => (await RowsAsync()).Contains("C.mp3 = A"));
            };
        });
        await Monitor.StopAsync(Folder);
        Assert.Equal(["C.mp3 = A"], await WorksAsync());
        Assert.Equal(0, await CountMediasAsync());
    }

    /// <summary>监视着，正要写进去的那一下原来的那一张专辑改了名，又放进来另一张。记录由监视还是由入库的这一边跟过去都行，作品都要在原来那一张上，另一张单独识别。</summary>
    [Theory]
    [InlineData("dialog")]
    [InlineData("task")]
    public async Task AlbumRenamedInAWatchedFolderWhileItIsImported_KeepsItsWork(string how)
    {
        if (!CanProve) return;
        Write(At("A", "01.mp3"), "作品");
        Write(At("说明.txt"), "这里还有别的");
        await WatchAsync();
        await ImportWhileAsync(how, At("A"), async () =>
        {
            MoveFolder(At("A"), At("B"));
            await Task.Delay(20);
            Write(At("A", "01.mp3"), "另一张，后来放进来的");
        });
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "另一张"));
        await Task.Delay(Settled);
        await ExecuteQueuedAsync();
        await Monitor.StopAsync(Folder);
        await ScanAllAsync();
        Assert.Equal(["A = 另一张", "B = A"], await WorksAsync());
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>
    /// 库里原来的那一部换了位置，在新的位置上又识别了一次，收藏和资料正要跟过来的那一下，这里换成了另一首。不能留在换上来的这一首上：放回原来的位置，新的位置上留成候选请用户核对。
    /// 没有核对之前再点几次也不能说成入了库。原来的那一首放回来之后，照常跟过来。
    /// </summary>
    /// <param name="isBack">原来的那一首又改回了原来的名字，不然是移到了别处。</param>
    [Theory]
    [InlineData("dialog", false)]
    [InlineData("dialog", true)]
    [InlineData("list", false)]
    [InlineData("list", true)]
    [InlineData("batch", false)]
    [InlineData("batch", true)]
    public async Task FormerWorkWhoseNewPlaceIsTakenWhileItFollows_StaysWhereItWas(string how, bool isBack)
    {
        if (!CanProve) return;
        var (song, other, away) = (Write(At("A.mp3"), "作品"), At("B.mp3"), Folder + "-别处.mp3");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("A", "1") with { Links = [new Uri("https://example.com/work/1")] });
        await IdentifyAsync(song, isImported: true);
        await FavoriteAllAsync();
        var before = (await ReadSourcesAsync(1)).Single();
        MoveFolder(song, other);
        var draft = await OpenAsync(how, other);
        _beforeWriting = () =>
        {
            ReplaceWithLookAlike(other);
            if (isBack) File.Move(away, song);
            return Task.CompletedTask;
        };
        for (var tries = 0; tries < 3; tries++) Assert.Contains("没有入库", await CommitAsync(draft, how));
        Assert.Contains("没有入库", await CommitAsync(await LoadAsync(other), how));
        Assert.Equal(before, (await ReadSourcesAsync(1)).Single());
        Assert.Equal(["A.mp3 = A", "B.mp3 = A"], await RowsAsync());
        Assert.Equal(1, await CountMediasAsync());

        File.Move(isBack ? song : away, other, overwrite: true);
        Assert.Null(await CommitAsync(draft, how));
        Assert.Equal(["B.mp3 = A"], await RowsAsync());
        Assert.Equal(["A #1 B.mp3"], await LinksAsync());
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>
    /// 库里的是单独的一首，用户把它整理进了文件夹，旁边还有更长的一首。收藏正要跟过来的那一下，它又移走了，文件夹里最长的那一首没有动。认出来靠的是它在这里，没有它的文件夹不能带着收藏：放回原来的位置，新的位置上留一个候选。
    /// 它放了回来就跟过来，一直都在的照常跟，选了外面的播放器的也一样。
    /// </summary>
    /// <param name="what">taken 是移走了，replaced 是它的名字又给了另一首。</param>
    [Theory]
    [InlineData("taken", false)]
    [InlineData("taken", true)]
    [InlineData("replaced", false)]
    [InlineData("replaced", true)]
    [InlineData("", false)]
    [InlineData("", true)]
    public async Task SongTakenOutOfItsNewFolderWhileItFollows_TakesItsRecordBack(string what, bool hasPlayer)
    {
        if (!CanProve) return;
        var (song, album, player) = (Write(At("A.mp3"), "作品"), At("专辑"), Write(At("播放器.exe"), "播放器"));
        var (inside, away) = (Path.Combine(album, "A.mp3"), Folder + "-移走的.mp3");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(Linked("A"));
        await IdentifyAsync(song, isImported: true);
        await FavoriteAllAsync();
        if (hasPlayer) await ChooseAsync(1, player);
        var before = (await ReadSourcesAsync(1)).Single();
        Directory.CreateDirectory(album);
        File.Move(song, inside);
        Write(Path.Combine(album, "B.mp3"), "旁边的另一首，比它长得多");
        var draft = await OpenAsync("list", album);
        _beforeWriting = () =>
        {
            if (what != "") File.Move(inside, away);
            if (what == "replaced") Write(inside, "短的");
            return Task.CompletedTask;
        };
        var result = await CommitAsync(draft);
        if (what != "")
        {
            Assert.Contains("没有入库", result);
            for (var tries = 0; tries < 2; tries++)
            {
                Assert.Equal(before, (await ReadSourcesAsync(1)).Single());
                Assert.Equal(["A.mp3 = A", "专辑 = A"], await RowsAsync());
                Assert.NotNull(await CommitAsync(await LoadAsync(album)));
            }
            File.Move(away, inside, overwrite: true);
            result = await CommitAsync(await LoadAsync(album));
        }
        Assert.Null(result);
        Assert.Equal([$"A #1 {(hasPlayer ? "播放器.exe" : "专辑/A.mp3")}"], await LinksAsync());
        Assert.Equal([(1, 1)], await FavoritesAsync());
    }

    /// <summary>同上，移走的时候库又锁着，没能放回去。再点一次接着放，不能因为文件夹里最长的那一首还在就说成已经跟过来了。</summary>
    [Fact]
    public async Task SongTakenOutWhileTheLibraryIsLocked_IsPutBackOnTheNextTry()
    {
        if (!CanProve) return;
        var (song, album) = (Write(At("A.mp3"), "作品"), At("专辑"));
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(Linked("A"));
        await IdentifyAsync(song, isImported: true);
        await FavoriteAllAsync();
        Directory.CreateDirectory(album);
        File.Move(song, Path.Combine(album, "A.mp3"));
        Write(Path.Combine(album, "B.mp3"), "旁边的另一首，比它长得多");
        Write(At("说明.txt"), "这里还有别的");
        var draft = await OpenAsync("list", album);
        _beforeWriting = () =>
        {
            File.Move(Path.Combine(album, "A.mp3"), Folder + "-移走的.mp3");
            _beforeWriting = () => throw DatabaseIsLocked();
            return Task.CompletedTask;
        };
        Assert.Contains("没能放回去", await CommitAsync(draft));
        Assert.Contains("没有入库", await CommitAsync(draft));
        Assert.Equal(["A.mp3 = A", "专辑 = A"], await WorksAsync());
        Assert.Equal([(1, 1)], await FavoritesAsync());
    }

    /// <summary>换成了另一首，去找原来那一首的时候等了很久。要等有了结论再告诉用户入没入库，不能先说入了库，过一会儿又没有了。</summary>
    [Theory]
    [InlineData("list")]
    [InlineData("batch")]
    public async Task ImportThatTakesLongToCheck_IsNotReportedAsDone(string how)
    {
        if (!CanProve) return;
        var song = Write(At("A.mp3"), "作品");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync(how, song);
        var looking = _storage.PauseWhen("FindNewNameAsync", At("说明.txt"));
        _beforeWriting = () => { ReplaceWithLookAlike(song); return Task.CompletedTask; };
        var importing = Task.Run(() => CommitAsync(draft, how));
        await looking.Reached;
        await Task.WhenAny(importing, Task.Delay(TimeSpan.FromSeconds(3)));
        Assert.False(importing.IsCompleted);
        looking.Continue();
        Assert.Contains("没有入库", await importing);
        Assert.Equal(0, await CountMediasAsync());
    }

    /// <summary>
    /// 正要写进去的那一下，原来的那一首改了名，又放进来另一首。找得到它，可是那个名字上用户已经填好了资料，或者早就有另一部，记录过不去。不能留在换上来的这一首上，
    /// 用户入库的退回去请他核对，任务识别出来的让给他自己填的，后台新发现的不留。
    /// </summary>
    /// <param name="isTaken">那个名字上早就有另一部已经入了库的，它自己不在了。不然是用户刚刚照新的名字填好的。</param>
    [Theory]
    [InlineData("dialog", false)]
    [InlineData("form", false)]
    [InlineData("list", false)]
    [InlineData("task", false)]
    [InlineData("list", true)]
    [InlineData("task", true)]
    [InlineData("scan", true)]
    public async Task OriginalWhoseNewNameIsTaken_TheImportIsTakenBack(string how, bool isTaken)
    {
        if (!CanProve) return;
        var other = At("B.mp3");
        if (isTaken) await ImportAsync(Write(other, "另一部，早就在这里了"), "另一部");
        await Task.Delay(20);
        var song = Write(At("A.mp3"), "作品");
        Write(At("说明.txt"), "这里还有别的");
        await ImportWhileAsync(how, song, async () =>
        {
            File.Delete(other);
            MoveFolder(song, other);
            if (!isTaken) await StageAsync(other, "用户自己填的");
            await Task.Delay(20);
            Write(song, "第三首，后来放进来的，和这部作品没有关系");
        });
        var there = isTaken ? "B.mp3 = 另一部" : "B.mp3 = 用户自己填的";
        Assert.Equal(how == "scan" || how == "task" && !isTaken ? [there] : ["A.mp3 = A", there], await RowsAsync());
        Assert.Equal(isTaken ? 1 : 0, await CountMediasAsync());
    }

    /// <summary>早就入了库，之后换上了更好的一份，同一个窗口里又点了一次入库。没有又写一遍，以前入库的那一部不能撤回。</summary>
    /// <param name="isResaved">入库的那一下改标签的软件重新存过，那时留着备份，后来备份删掉了。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkCommittedAgainAfterItsFileWasReplaced_StaysInTheLibrary(bool isResaved)
    {
        if (!CanProve) return;
        var (song, backup) = (Write(At("A.mp3"), "作品"), At("A.mp3.bak"));
        Write(At("说明.txt"), "这里还有别的");
        var draft = (await Use<FilesService>().RunAsync(s => s.BeginManualAddAsync(song))).CreateDraft("我填的", TopCategory.Audio);
        if (isResaved) _beforeWriting = async () =>
        {
            File.Move(song, backup);
            await Task.Delay(20);
            Write(song, "改过标签的作品");
        };
        var id = await Use<FilesService>().RunAsync(s => s.CommitAsync(draft));
        if (isResaved) File.Delete(backup);
        else ReplaceWithLookAlike(song);
        Assert.Equal(id, await Use<FilesService>().RunAsync(s => s.CommitAsync(draft)));
        Assert.Equal(["A.mp3 = 我填的"], await RowsAsync());
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>手动添加的，填好了正要写进库里的时候换成了另一首。填的内容留成候选，看过说明之后在同一个表单里可以再提交，用的还是那一条。</summary>
    [Fact]
    public async Task ManuallyAddedFileReplacedRightBeforeWriting_CanBeSubmittedAgain()
    {
        if (!CanProve) return;
        var song = Write(At("A.mp3"), "作品");
        var form = await Use<FilesService>().RunAsync(s => s.BeginManualAddAsync(song));
        _beforeWriting = () => { ReplaceWithLookAlike(song); return Task.CompletedTask; };
        var refused = await Assert.ThrowsAsync<MediaConflictException>(() => SubmitFormAsync("我填的"));
        Assert.Contains("换成了另一个，没有入库", refused.Message);
        Assert.Equal(["A.mp3 = 我填的"], await RowsAsync());
        Assert.Equal(0, await CountMediasAsync());

        await Task.Delay(1100); // 双击的第二下不算看过说明
        await SubmitFormAsync("还是我填的");
        Assert.Equal(["A.mp3 = 还是我填的"], await RowsAsync());
        Assert.Equal(1, await CountMediasAsync());

        Task<int> SubmitFormAsync(string title) => Use<FilesService>().RunAsync(s => s.CommitAsync(form.CreateDraft(title, TopCategory.Audio)));
    }

    /// <summary>
    /// 核对的时候刚刚看完它，就换成了长度和时间都一样的另一首，存储又接着断开，只剩下空的挂载点。没有入库，接上之后再点一次也看得出换过：放着它的不能记成挂载点，不然标识不一样会当作是重新编过号。
    /// </summary>
    /// <param name="look">提交的时候第几次看它。</param>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task SongReplacedBeforeItsStorageVanishes_HasToBeCheckedOnceItIsBack(int look)
    {
        if (!CanProve) return;
        var (song, looks) = (Write(At("A.mp3"), "作品"), 0);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", song);
        _storage.Alter = (path, found) =>
        {
            if (path != song || Interlocked.Increment(ref looks) != look) return found;
            ReplaceWithLookAlike(song);
            MoveFolder(Folder, Folder + "-detached");
            Directory.CreateDirectory(Folder);
            return found;
        };
        Assert.Contains("找不到要入库的文件，没有入库", await CommitAsync(draft));
        _storage.Alter = null;
        MoveFolder(Folder, Folder + "-mount");
        MoveFolder(Folder + "-detached", Folder);
        Assert.Contains("不一样了，没有入库。请核对", await CommitAsync(await LoadAsync(song)));
        Assert.Equal(0, await CountMediasAsync());
    }

    /// <summary>同上，文件没有换，存储断开了一下马上又接上，照常入库。放着它的还记着原来的文件夹，不能记成那一下看到的挂载点，不然以后换掉了、改了名就认不准。</summary>
    [Fact]
    public async Task SongImportedWhileItsStorageIsLostForAMoment_StillKnowsItsFolder()
    {
        if (!CanProve) return;
        var (song, looks) = (Write(At("A.mp3"), "作品"), 0);
        var home = FileIdentity.Read(Folder);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", song);
        _storage.Alter = (path, found) =>
        {
            if (path != song || Interlocked.Increment(ref looks) != 2) return found;
            MoveFolder(Folder, Folder + "-detached");
            Directory.CreateDirectory(Folder);
            return found;
        };
        _beforeWriting = () =>
        {
            MoveFolder(Folder, Folder + "-mount");
            MoveFolder(Folder + "-detached", Folder);
            return Task.CompletedTask;
        };
        Assert.Null(await CommitAsync(draft));
        Assert.Equal(home, SeenFile.ReadHome((await ReadRowAsync(song)).FileKey));
    }

    /// <summary>刚刚入了库，存储就没有答复了。核实不了的退回待入库，也不能让用户一直等着。接上之后再点一次就入库。</summary>
    /// <param name="how">dialog 是刚刚在对话框里识别的，还记得放着它的文件夹那时是哪些，退回去之前要去看它们还在不在。</param>
    [Theory]
    [InlineData("list")]
    [InlineData("dialog")]
    public async Task StorageGoneRightAfterTheImport_DoesNotKeepTheUserWaiting(string how)
    {
        var song = Write(At("A.mp3"), "作品");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync(how, song);
        _storage.PatientLimit = TimeSpan.FromSeconds(20); // 别处有耐心等的，这里已经知道它没有答复了，不能又从头等一遍
        _beforeCommitting = () => _storage.Hang(Folder);
        var startedAt = Stopwatch.GetTimestamp();
        Assert.Contains("内容读不到了", await CommitAsync(draft));
        var elapsed = Stopwatch.GetElapsedTime(startedAt);
        _storage.Recover();
        Assert.Equal(0, await CountMediasAsync());
        Assert.Equal(["A.mp3 = A"], await RowsAsync());
        Assert.True(elapsed < TimeSpan.FromSeconds(15), $"等了 {elapsed}");
        Assert.Null(await CommitAsync(draft));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>
    /// 识别之后最长的那一首另存过一遍（改标签的软件就是这样），别的都还在，不算换过。正要写的那一下别的几首又换过了，写进去之后不能只看最长的那个名字上的没有变就算数：它本来就不是识别时的那一个。
    /// </summary>
    /// <param name="isAlike">最长的那一首不是另存过，是换成了长度和时间都一样的另一首。</param>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task AlbumRecognisedByItsOtherSongs_IsStillComparedAfterItIsWritten(bool isReplaced, bool isAlike)
    {
        if (!CanProve) return;
        var album = At("专辑");
        WriteAlbum(album);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", album);
        var longest = Path.Combine(album, Longest);
        if (isAlike) ReplaceAccepted(album, [Longest]);
        else
        {
            File.Move(longest, AcceptedAt(Longest));
            Write(longest, "另存过的，" + File.ReadAllText(AcceptedAt(Longest)));
        }
        if (isReplaced) _beforeWriting = () => { ReplaceAccepted(album); return Task.CompletedTask; };
        var result = await CommitAsync(draft, "batch");
        if (isReplaced) Assert.Contains("没有入库。请核对", result);
        else Assert.Null(result);
        Assert.Equal(isReplaced ? 0 : 1, await CountMediasAsync());
    }

    /// <summary>
    /// 存储一直有答复，只是慢，看一眼要的时间比平时等的长、比要入库时等的短。写之前看得清，写了之后也要等得到，不能每次都退回来。
    /// </summary>
    [Fact]
    public async Task SlowStorageThatStillAnswers_CanBeImportedFrom()
    {
        var song = Write(At("A.mp3"), "作品");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", song);
        (_storage.Limit, _storage.PatientLimit) = (TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(20));
        _storage.Failing = at =>
        {
            if (at == song) Thread.Sleep(400);
            return null;
        };
        Assert.Null(await CommitAsync(draft));
        _storage.Failing = null;
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>
    /// 第一次入库的，正要写的那一下换成了另一首，长度和时间都一样，偏偏又读不到标识了。最后一次核对的时候还读得到，现在核实不了，和存储没有答复一样退回待入库，不能报成功。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CandidateWhoseIdentityIsLostWhileItIsWritten_GoesBackToPending(bool isFolder)
    {
        if (!CanProve) return;
        var path = isFolder ? At("专辑") : At("A.mp3");
        if (isFolder) WriteAlbum(path);
        else Write(path, "作品，第一张");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", path);
        _beforeWriting = () =>
        {
            ReplaceAccepted(isFolder ? path : Folder, isFolder ? [Longest, .. Others] : ["A.mp3"]);
            _storage.Alter = (at, found) => at == Folder || at == path && isFolder ? found : found with { Identity = null };
            return Task.CompletedTask;
        };
        Assert.Contains("内容读不到了", await CommitAsync(draft, "batch"));
        Assert.Equal(0, await CountMediasAsync());
        _storage.Alter = null;
        Assert.Contains("不一样了，没有入库", await CommitAsync(await LoadAsync(path)));
        Assert.Equal(0, await CountMediasAsync());
    }

    /// <summary>同上，后台识别的，没有取过内容的样本，存储也不提供标识。只是那一下没有答复，没有看出换过，接上之后大小和时间都没有变的照常入库，不用核对。</summary>
    [Fact]
    public async Task CandidateThatCouldNotBeVerified_IsNotTakenForAReplacedOne()
    {
        Mount("none");
        var song = Write(At("A.mp3"), "作品");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        await IdentifyAsync(song, isScan: true);
        _beforeWriting = () => { _storage.Hang(song); return Task.CompletedTask; };
        Assert.Contains("内容读不到了", await CommitAsync(await LoadAsync(song)));
        Assert.Equal(0, await CountMediasAsync());
        _storage.Recover();
        Assert.Null(await CommitAsync(await LoadAsync(song), "batch"));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>文件夹在本机的磁盘上，里面的歌是链接，指向网络盘。网络盘重新接上之后，那边的标识会变，文件夹的不会。不能因为文件夹的标识靠得住，就把里面的都当成换过。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AlbumOfLinksToANetworkDrive_IsTheSameAfterItIsRemounted(bool isQueued)
    {
        if (!OperatingSystem.IsLinux() || !CanProve) return;
        var isRemounted = false;
        _storage.Alter = (path, found) => Path.GetDirectoryName(path) == At("专辑") && found.Identity?.Split(':', 4) is [var system, _, var index, var created]
            ? found with { Identity = Shift($"{system}:2f:{index}:{created}", isRemounted ? TimeSpan.FromHours(-2) : TimeSpan.Zero) } : found;
        foreach (var name in new[] { "01.mp3", "02.mp3" }) Write(At("专辑", name), $"{name}，第一张");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var task = isQueued ? await SubmitAsync(At("专辑"), options: PickNumber()) : "";
        var draft = isQueued ? null : await OpenAsync("list", At("专辑"));
        isRemounted = true;
        if (isQueued) await Runner.ExecuteTaskAsync(task, null);
        else Assert.Null(await CommitAsync(draft!));
        Assert.Equal(["专辑 = A"], await RowsAsync());
    }
}
