using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>
/// 入库之前核对还是不是识别时的那一个，换成了另一个的先请用户核对。
/// </summary>
public sealed partial class OneRecordTests
{
    /// <summary>待入库列表里的，从库里读出来。</summary>
    private async Task<MediaDraft> LoadAsync(string path)
    {
        var id = (await ReadRowAsync(path)).Id;
        return (await Use<PendingIdentificationService>().RunAsync(s => s.LoadDraftAsync(id)))!;
    }

    /// <param name="how">dialog 是在对话框里刚识别出来的，form 是手动添加，别的是待入库列表里的。</param>
    private async Task<MediaDraft> OpenAsync(string how, string path)
    {
        if (how == "dialog") return Assert.IsType<IdentificationOutcome.Matched>((await Use<FilesService>().RunAsync(s => s.IdentifyForPreviewAsync(path, options: null))).Outcome).Draft;
        if (how == "form") return (await Use<FilesService>().RunAsync(s => s.BeginManualAddAsync(path))).CreateDraft("A", TopCategory.Audio);
        await IdentifyAsync(path);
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

    /// <summary>等着入库的时候换成了另一首，长度和时间碰巧都一样，标识说得清不是原来那一个。单独一部还是一批都要先核对，候选留着，同一批的别的照常入库。原来的放了回来，或者他核对过现在的这一首，才入库。</summary>
    /// <param name="how">怎样入库的：batch 是选了一批，single 是单独一部，accepted 是核对过现在的这一首，returned 是原来的放了回来。</param>
    [Theory]
    [InlineData("batch", false)]
    [InlineData("single", false)]
    [InlineData("accepted", false)]
    [InlineData("returned", false)]
    [InlineData("batch", true)]
    [InlineData("accepted", true)]
    public async Task CandidateWhoseFileWasReplaced_IsImportedOnlyAfterItIsChecked(string how, bool isFolder)
    {
        if (!CanProve) return;
        var (path, song, other) = (isFolder ? At("专辑") : At("A.mp3"), isFolder ? At("专辑", "01.mp3") : At("A.mp3"), At("后面.mp3"));
        Write(song, "作品");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        await IdentifyAsync(path);
        await StageAsync(Write(other, "同一批里的另一首"), "另一首");
        var (draft, away, notice) = (await LoadAsync(path), "", "");
        away = ReplaceWithLookAlike(song);
        if (how == "batch")
        {
            var items = (await Root.GetRequiredService<PendingBatchService>().ApproveAsync([draft, await LoadAsync(other)])).Items;
            Assert.Equal([false, true], items.Select(item => item.Success));
            notice = items[0].Message;
        }
        else notice = await CommitAsync(draft);
        Assert.Contains("不一样了，没有入库", notice);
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
        Assert.Null(await CommitAsync(await LoadAsync(path)));
        Assert.Equal(1, await CountMediasAsync());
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

    /// <summary>对话框、表单开着的时候，或者在列表里等着的时候变过，但还是那一部。直接入库。</summary>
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
