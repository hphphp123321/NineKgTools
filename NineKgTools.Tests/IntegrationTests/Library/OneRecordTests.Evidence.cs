using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Source;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>
/// 登记的时候看到的是哪个文件，要一直跟着记录走：改了名、挪了位置、刷新了页面、重新启动之后，换上来的另一个就算名字、大小和时间都一样，也认得出来。
/// 反过来，标识自己变了的（整个库拷到新硬盘上）不能当成换过。
/// </summary>
public sealed partial class OneRecordTests
{
    /// <summary>里面的每一首都换成另一首，名字、长度和时间都一样，内容不一样。</summary>
    /// <param name="rename">换成什么名字，默认不变。</param>
    /// <returns>原来的挪到了哪里。</returns>
    private static async Task<string> RefillWithLookAlikesAsync(string album, Func<string, string>? rename = null)
    {
        var away = album + "-原来的";
        Directory.CreateDirectory(away);
        foreach (var file in Directory.GetFiles(album)) File.Move(file, Path.Combine(away, Path.GetFileName(file)));
        await Task.Delay(20); // 创建时间没有那么细，再快的话标识说不清是不是同一个
        foreach (var file in Directory.GetFiles(away))
        {
            var name = Path.GetFileName(file);
            File.SetLastWriteTimeUtc(Write(Path.Combine(album, rename?.Invoke(name) ?? name), File.ReadAllText(file).Replace("第一张", "第二张")), File.GetLastWriteTimeUtc(file));
        }
        return away;
    }

    private static void PutBack(string album, string away)
    {
        foreach (var file in Directory.GetFiles(album)) File.Delete(file);
        foreach (var file in Directory.GetFiles(away)) File.Move(file, Path.Combine(album, Path.GetFileName(file)));
        Directory.Delete(away);
    }

    /// <summary>等着入库的改了名、挪到了别的文件夹里，记录跟了过去。在这之前或者之后换成了另一个，名字、长度和时间都一样，标识说得清不是原来那一个。入库的时候照样要先核对，原来的放回来就好了。</summary>
    /// <param name="name">改成什么名字。专辑/ 开头的，改名的是放着它的文件夹，它自己单独登记过。</param>
    /// <param name="isFirst">先换掉，再改的名。</param>
    /// <param name="isNoticed">改名的时候收到了通知，不然是之后核对的时候才对过来的。</param>
    /// <param name="isShared">网络盘上标识自己也会变，靠内容的样本分清。文件夹连同里面的整个换掉。</param>
    [Theory]
    [InlineData("B", false, false, true, true)]
    [InlineData("B", false, true, true, true)]
    [InlineData("B", false, false, false, true)]
    [InlineData("子/B", true, false, true, true)]
    [InlineData("B", true, true, true, true)]
    [InlineData("专辑/A", false, true, true, true)]
    [InlineData("B", false, false, true)]
    [InlineData("B", false, true, true)]
    [InlineData("子/B", false, false, true)]
    [InlineData("子/B", false, true, true)]
    [InlineData("B", false, false, false)]
    [InlineData("B", true, false, false)]
    [InlineData("B", true, false, true)]
    [InlineData("B", true, true, true)]
    [InlineData("子/B", true, false, true)]
    [InlineData("子/B", true, true, true)]
    [InlineData("专辑/A", false, false, true)]
    [InlineData("专辑/A", false, true, true)]
    [InlineData("专辑/A", true, false, true)]
    public async Task LookAlikeThatTookThePlaceOfACandidateThatMoved_HasToBeChecked(string name, bool isFolder, bool isFirst, bool isNoticed, bool isShared = false)
    {
        if (!CanProve) return;
        _storage.IsOnNetwork = isShared;
        var isInside = name.StartsWith("专辑/");
        string[] from = isInside ? ["旧名字", "A"] : ["A"], to = name.Split('/');
        var (path, moved) = isFolder ? (At(from), At(to)) : (At(from) + ".mp3", At(to) + ".mp3");
        if (isFolder) foreach (var song in new[] { "01.mp3", "02.mp3", "03.mp3" }) Write(Path.Combine(path, song), $"{song}，第一张");
        else Write(path, "作品");
        Write(At("子", "说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        await IdentifyAsync(path);
        var away = isFirst ? await ReplaceAsync(path) : "";
        if (isInside) await RenameAndFollowAsync(At("旧名字"), At("专辑"));
        else if (isNoticed) await RenameAndFollowAsync(path, moved);
        else
        {
            MoveFolder(path, moved);
            await Use<UnnoticedRenames>().RunAsync(s => s.FollowAsync(Folder, _ => false, default));
        }
        var row = Path.GetRelativePath(Folder, moved).Replace('\\', '/') + " = A";
        Assert.Equal([row], await RowsAsync());
        if (!isFirst) away = await ReplaceAsync(moved);
        Assert.Contains("不一样了，没有入库", await CommitAsync(await LoadAsync(moved)));
        Assert.Equal([row], await RowsAsync());
        Assert.Equal(0, await CountMediasAsync());

        if (isFolder && isShared)
        {
            DeleteFolder(moved);
            MoveFolder(away, moved);
        }
        else if (isFolder) PutBack(moved, away);
        else File.Move(away, moved, overwrite: true);
        Assert.Null(await CommitAsync(await LoadAsync(moved)));
        Assert.Equal(1, await CountMediasAsync());

        async Task<string> ReplaceAsync(string place)
        {
            if (!isFolder) return ReplaceWithLookAlike(place);
            var album = await RefillWithLookAlikesAsync(place);
            if (!isShared) return album;
            // 原来的放回原来的文件夹里，换上来的放进新的
            var (other, original) = (Folder + "-另一张", Folder + "-原来的那一张");
            MoveFolder(place, original);
            foreach (var file in Directory.GetFiles(original)) File.SetLastWriteTimeUtc(Write(Path.Combine(other, Path.GetFileName(file)), File.ReadAllText(file)), File.GetLastWriteTimeUtc(file));
            PutBack(original, album);
            MoveFolder(other, place);
            return original;
        }
    }

    /// <summary>网络盘上，等着入库的换成了另一首，又改了名，记录跟过去的时候别的程序正占着它，读不了内容，说不清是不是原来那一首。不能记成它，不然以后就再也看不出来了。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LookAlikeThatIsInUseWhileTheRecordFollows_IsStillChecked(bool isInUse)
    {
        if (!CanProve) return;
        _storage.IsOnNetwork = true;
        PretendTheyAreOld();
        var (song, other) = (Write(At("A.mp3"), "作品"), At("B.mp3"));
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        await IdentifyAsync(song);
        var away = ReplaceWithLookAlike(song);
        MoveFolder(song, other);
        using (isInUse ? new FileStream(other, FileMode.Open, FileAccess.Read, FileShare.None) : null) await Use<SourceService>().RunAsync(s => s.MoveAsync(song, other, default));
        Assert.Equal(["B.mp3 = A"], await RowsAsync());
        Assert.Contains("不一样了，没有入库", await CommitAsync(await LoadAsync(other)));
        File.Move(away, other, overwrite: true);
        Assert.Null(await CommitAsync(await LoadAsync(other)));
    }

    /// <summary>
    /// 等着入库的挪到了别的文件夹里，原来的文件夹删掉了。问站点的时候才挪的，写进去的是问之前看到的，也要记下它现在在哪个文件夹里，不然之后换成了另一首就看不出来。
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CandidateMovedToAnotherFolderWhileAsking_IsStillChecked(bool isWhileAsking)
    {
        if (!CanProve) return;
        var (song, moved) = (Write(At("旧", "A.mp3"), "作品"), At("新", "B.mp3"));
        Write(At("新", "说明.txt"), "这里也有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        await IdentifyAsync(song);
        Website.RespondAsync = (_, _) =>
        {
            if (isWhileAsking) _beforeWriting = () => RenameAndFollowAsync(song, moved);
            return Task.FromResult(Answer("matched"));
        };
        await IdentifyAsync(song);
        if (!isWhileAsking) await RenameAndFollowAsync(song, moved);
        Directory.Delete(At("旧"));
        Assert.Equal(["新/B.mp3 = A"], await RowsAsync());
        var away = ReplaceWithLookAlike(moved);
        Assert.Contains("不一样了，没有入库", await CommitAsync(await LoadAsync(moved)));
        File.Move(away, moved, overwrite: true);
        Assert.Null(await CommitAsync(await LoadAsync(moved)));
    }

    /// <summary>
    /// 专辑里最长的那一首在没有权限的文件夹里，连多大都看不到，不知道它变过没有。专辑自己、放着它的架子改了名，记录照样马上跟过去，不用等看得出来。以前记着的它是哪一个、取过的样本都留着。
    /// </summary>
    /// <param name="isShelf">改名的是放着它的架子。</param>
    [Theory]
    [InlineData("", false, true)]
    [InlineData("", false, false)]
    [InlineData("", true, true)]
    [InlineData("", true, false)]
    [InlineData("none", false, true)]
    [InlineData("none", false, false)]
    [InlineData("reused place", false, true)]
    [InlineData("number", true, true)]
    public async Task AlbumWhoseLongestSongCannotBeLookedAt_StillFollows(string identities, bool isShelf, bool isImported)
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess || identities != "none" && !CanProve) return; // 管理员什么都读得到
        if (identities.Length > 0) Mount(identities);
        else PretendTheyAreOld();
        var (from, to) = isShelf ? (At("架子"), At("新架子")) : (At("架子", "专辑"), At("架子", "新名字"));
        string Album(string at) => isShelf ? Path.Combine(at, "专辑") : at;
        Write(Path.Combine(Album(from), "01.mp3"), "一首歌");
        Write(Path.Combine(Album(from), "没有权限", "02.mp3"), "最长的那一首歌");
        if (isImported) await ImportAsync(Album(from), "第一张");
        else await StageAsync(Album(from), "第一张");
        await FavoriteAllAsync();
        var (before, works) = ((await ReadRowAsync(Album(from))).FileKey, await ReadWorksAsync());
        File.SetUnixFileMode(Path.Combine(Album(from), "没有权限"), UnixFileMode.None);
        try
        {
            await RenameAndFollowAsync(from, to);
            Assert.Equal([isShelf ? "新架子/专辑 = 第一张" : "架子/新名字 = 第一张"], await RowsAsync());
            Assert.Equal(works, await ReadWorksAsync());
            var after = await ReadRowAsync(isShelf ? Path.Combine(to, "专辑") : to);
            Assert.Equal((1, SeenFile.ReadLargest(before), SeenFile.ReadSample(before)), (after.Id, SeenFile.ReadLargest(after.FileKey), SeenFile.ReadSample(after.FileKey)));
        }
        finally { File.SetUnixFileMode(Path.Combine(Album(Path.Exists(to) ? to : from), "没有权限"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }

        Task<string[]> ReadWorksAsync() => Use<MediaDbContext>().RunAsync(async db => (await db.Medias.AsNoTracking().Include(m => m.Source).Include(m => m.Favorites).ToListAsync())
            .Select(m => $"{m.Id} {m.Title} #{m.Source!.Id} {string.Join('、', m.Favorites.Select(favorite => favorite.Name))}").ToArray());
    }

    /// <summary>链接到另一块磁盘上的，放着它的文件夹说明不了那一块磁盘换过没有。那一块上的标识也靠得住，但是以后看不出来，所以取内容的样本，一样长的另一首认得出来。</summary>
    /// <param name="what">file 是单个文件，folder 是整个文件夹，song 是文件夹就在本机的磁盘上、只有里面的那一首是链接。song, none 是链接到的存储不提供标识。</param>
    [Theory]
    [InlineData("file", "list")]
    [InlineData("folder", "list")]
    [InlineData("song", "list")]
    [InlineData("song", "batch")]
    [InlineData("song, none", "list")]
    public async Task LinkedCandidateReplacedByALookAlike_HasToBeChecked(string what, string how)
    {
        if (!OperatingSystem.IsLinux() || !CanProve) return;
        var (path, song) = what == "file" ? (At("A.mp3"), At("A.mp3")) : (At("专辑"), At("专辑", "01.mp3"));
        // 链接到的在另一块磁盘上，设备号不一样
        _storage.Alter = (place, found) => (what.StartsWith("song") ? place == song : place != Folder) && found.Identity?.Split(':', 4) is [var system, _, var index, var created]
            ? found with { Identity = what.EndsWith("none") ? null : $"{system}:811:{index}:{created}" } : found;
        Write(song, "作品");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        await IdentifyAsync(path);
        var away = ReplaceWithLookAlike(song);
        if (what == "folder")
        {
            var other = Folder + "-另一张";
            Write(Path.Combine(other, "01.mp3"), "");
            File.Move(song, Path.Combine(other, "01.mp3"), overwrite: true);
            Directory.Delete(path);
            MoveFolder(other, path);
        }
        Assert.Contains("不一样了，没有入库", await CommitAsync(await LoadAsync(path), how));
        Assert.Equal(0, await CountMediasAsync());
        File.Move(away, song, overwrite: true);
        Assert.Null(await CommitAsync(await LoadAsync(path), how));
    }

    /// <summary>同上，真的链接到另一块存储上，不用模拟。</summary>
    [Fact]
    public async Task SongReallyLinkedToAnotherDisk_HasToBeCheckedOnceItIsReplaced()
    {
        if (!OperatingSystem.IsLinux() || !CanProve || !Directory.Exists("/dev/shm")) return;
        var elsewhere = Directory.CreateDirectory($"/dev/shm/{Path.GetFileName(Path.GetDirectoryName(Folder))}").FullName;
        try
        {
            var (song, target, away) = (At("专辑", "01.mp3"), Path.Combine(elsewhere, "01.mp3"), Path.Combine(elsewhere, "原来的.mp3"));
            Write(target, "作品");
            Directory.CreateDirectory(At("专辑"));
            File.CreateSymbolicLink(song, target);
            if (!FileIdentity.IsOnAnotherDevice(FileIdentity.Read(At("专辑")), FileIdentity.Read(song))) return;
            Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
            await IdentifyAsync(At("专辑"));
            var modified = File.GetLastWriteTimeUtc(target);
            File.Move(target, away);
            File.SetLastWriteTimeUtc(Write(target, "别的"), modified);
            Assert.Contains("不一样了，没有入库", await CommitAsync(await LoadAsync(At("专辑"))));
            Assert.Equal(0, await CountMediasAsync());
            File.Move(away, target, overwrite: true);
            Assert.Null(await CommitAsync(await LoadAsync(At("专辑"))));
        }
        finally { Directory.Delete(elsewhere, recursive: true); }
    }

    /// <summary>同上，没有换过，只是链接到的那一块盘重新接了一次，设备号和文件的编号都变了。说明不了换过，直接入库。</summary>
    [Theory]
    [InlineData("list")]
    [InlineData("batch")]
    public async Task LinkedSongOnADiskThatWasRemounted_IsImportedWithoutAsking(string how)
    {
        if (!OperatingSystem.IsLinux() || !CanProve) return;
        var (song, isAgain) = (At("专辑", "01.mp3"), false);
        _storage.Alter = (place, found) => place == song && found.Identity?.Split(':', 4) is [var system, _, var index, var created] ? found with { Identity = $"{system}:{(isAgain ? "821:f" : "811:")}{index}:{created}" } : found;
        Write(song, "作品");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        await IdentifyAsync(At("专辑"));
        isAgain = true;
        Assert.Null(await CommitAsync(await LoadAsync(At("专辑")), how));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>没有在运行的时候，库里的一张专辑改了名，里面又换成了另一张，每一首的名字、长度和时间都一样。文件夹还是那一个，收藏也不能不声不响地跟到另一张上。原来的放回来之后照常跟过去。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AlbumRenamedAndRefilledWithLookAlikesWhileNotRunning_IsNotFollowed(bool isImported)
    {
        if (!CanProve) return;
        var (album, moved) = (At("A"), At("B"));
        foreach (var song in new[] { "01.mp3", "02.mp3", "03.mp3" }) Write(Path.Combine(album, song), $"{song}，第一张");
        Write(At("说明.txt"), "这里还有别的");
        if (isImported) await ImportAsync(album, "第一张");
        else await StageAsync(album, "第一张");
        await FavoriteAllAsync();
        var before = await ReadSourcesAsync(1);
        MoveFolder(album, moved);
        var away = await RefillWithLookAlikesAsync(moved);
        await FollowAsync();
        Assert.Equal(before, await ReadSourcesAsync(1));

        PutBack(moved, away);
        await FollowAsync();
        Assert.Equal(["B = 第一张"], await RowsAsync());

        Task FollowAsync() => Use<UnnoticedRenames>().RunAsync(s => s.FollowAsync(Folder, _ => false, default));
    }

    /// <summary>整个库拷到了新硬盘上，接在原来的位置，标识全都变了。之后专辑改过名、记录跟了过去，没在运行的时候又改了一次。里面的标识和以前记的都对不上，那是换了硬盘，不能当成里面都换过了。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AlbumRenamedAfterTheLibraryWasCopiedToANewDisk_IsStillFollowed(bool isImported)
    {
        if (!CanProve) return;
        PretendTheyAreOld(); // 刚拷出来的和改名之后才放进去的分不清
        foreach (var song in new[] { "01.mp3", "02.mp3", "03.mp3" }) Write(At("A", song), $"{song}，第一张");
        Write(At("说明.txt"), "这里还有别的");
        if (isImported) await ImportAsync(At("A"), "第一张");
        else await StageAsync(At("A"), "第一张");
        await CopyToANewDiskAsync();
        await RenameAndFollowAsync(At("A"), At("B"));
        Assert.Equal(["B = 第一张"], await RowsAsync());
        MoveFolder(At("B"), At("C"));
        await Use<UnnoticedRenames>().RunAsync(s => s.FollowAsync(Folder, _ => false, default));
        Assert.Equal(["C = 第一张"], await RowsAsync());
        if (isImported) return;
        // 跟过去的时候只记下了最大的那一首现在的标识，它是另一首的话，别的一样长也说明不了什么
        var away = await RefillWithLookAlikesAsync(At("C"));
        Assert.Contains("不一样了，没有入库", await CommitAsync(await LoadAsync(At("C"))));
        PutBack(At("C"), away);
        Assert.Null(await CommitAsync(await LoadAsync(At("C"))));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>
    /// 存储不提供标识，等着入库的时候整张换成了另一张，叫别的名字，每一首的长度和时间却都一样。取过样本的那一首找不到了，别的光是一样长说明不了什么，要先核对。
    /// 只是删掉了第一首、改过它的标签、把名字都改整齐了的，还是原来那一张，直接入库。
    /// </summary>
    /// <param name="what">other 是换成了另一张，fewer 是另一张还少几首。lead 是另一张里只有第一首叫别的名字，uneven 还是每一首的长度都不一样，第一首最长，covered 还有一张和第一首一样大、时间也一样的封面。</param>
    /// <param name="count">原来有几首。超过十首的，记下的不是全部。</param>
    [Theory]
    [InlineData("lead", "dialog", 3)]
    [InlineData("lead", "list", 14)]
    [InlineData("lead, uneven", "batch", 3)]
    [InlineData("lead, uneven, covered", "dialog", 3)]
    [InlineData("other", "dialog", 3)]
    [InlineData("other", "list", 3)]
    [InlineData("other", "batch", 14)]
    [InlineData("fewer", "dialog", 14)]
    [InlineData("fewer", "list", 14)]
    [InlineData("deleted", "list", 3)]
    [InlineData("deleted", "batch", 14)]
    [InlineData("tagged", "dialog", 14)]
    [InlineData("tagged", "list", 3)]
    [InlineData("tidied", "dialog", 3)]
    [InlineData("tidied", "list", 14)]
    public async Task CandidateAlbumWithoutIdentities_IsCheckedWhenAllOfItIsReplaced(string what, string how, int count)
    {
        Mount("none");
        var (time, first, isAnother) = (DateTime.UtcNow.AddDays(-1), At("专辑", "01.wav"), what is "other" or "fewer" || what.StartsWith("lead"));
        for (var i = 1; i <= count; i++) File.SetLastWriteTimeUtc(Write(At("专辑", $"{i:D2}.wav"), $"第 {i:D2} 首，一样长，第一张" + new string('。', what.Contains("uneven") ? count - i : 0)), time);
        if (what.EndsWith("covered")) File.SetLastWriteTimeUtc(Write(At("专辑", "cover.jpg"), File.ReadAllText(first)), time);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync(how, At("专辑"));
        if (isAnother) await RefillWithLookAlikesAsync(At("专辑"), name => what.StartsWith("lead") && name != "01.wav" ? name : "新 " + name);
        if (what == "fewer") foreach (var i in new[] { 1, 2, 3 }) File.Delete(At("专辑", $"新 {i:D2}.wav"));
        if (what == "tagged") Write(first, "新的标签，" + File.ReadAllText(first));
        if (what == "deleted") File.Delete(first);
        if (what == "tidied") for (var i = 1; i <= count; i++) File.Move(At("专辑", $"{i:D2}.wav"), At("专辑", $"第一张 - {i:D2}.wav"));
        var why = await CommitAsync(draft, how);
        if (isAnother) Assert.Contains("没有入库", why);
        else Assert.Null(why);
        Assert.Equal(isAnother && how == "dialog" ? [] : ["专辑 = A"], await RowsAsync()); // 对话框里识别的还没有存过
        Assert.Equal(isAnother ? 0 : 1, await CountMediasAsync());
    }

    /// <summary>
    /// 等着入库的专辑只是整理过：删掉了第一首、改过它的标签、把名字都改整齐了、挪进了子文件夹。标识自己变了的说明不了什么：网络盘重新接上之后全都变了，exFAT 上改了名、挪了位置编号就变。直接入库，不用核对。
    /// </summary>
    /// <param name="what">
    /// swapped 是第一首和第二首换了名字，renumbered 是前面空出来一个，每一首都往后排，第一首叫的是别的曲子用过的名字。restyled 是全都换成了另一种名字，看不出是从哪一首改过来的。
    /// tagged, subfolder 是改过第一首的标签，又都挪进了子文件夹，名字没有变，deleted, subfolder 也是。deleted, closed 是第一首删掉了，后面的都往前排，每一首的长度都不一样，不看名字也认得出来。
    /// </param>
    /// <param name="how">queued 是还在排队，用户填了编号。</param>
    /// <param name="count">60 首的每一首都一样长、时间也一样，记下的只有十首，对不上是哪十首的也一样。</param>
    [Theory]
    [InlineData("none", "swapped", "list", 4)]
    [InlineData("none", "swapped", "form", 4)]
    [InlineData("none", "renumbered", "batch", 4)]
    [InlineData("none", "renumbered", "list", 14)]
    [InlineData("exFAT", "swapped", "list", 4)]
    [InlineData("exFAT", "renumbered", "form", 4)]
    [InlineData("remounted", "swapped", "list", 4)]
    [InlineData("none", "deleted, closed", "list", 4)]
    [InlineData("exFAT", "deleted, closed", "form", 14)]
    [InlineData("none", "deleted, closed", "queued", 4)]
    [InlineData("none", "renumbered", "queued", 4)]
    [InlineData("none", "tagged, tidied", "queued", 4)]
    [InlineData("none", "tagged, subfolder", "list", 4)]
    [InlineData("exFAT", "tagged, subfolder", "form", 4)]
    [InlineData("none", "deleted, subfolder", "batch", 60)]
    [InlineData("none", "restyled", "list", 60)]
    [InlineData("none", "restyled", "form", 60)]
    [InlineData("remounted", "deleted", "list", 3)]
    [InlineData("remounted", "deleted", "batch", 14)]
    [InlineData("remounted", "tagged", "form", 3)]
    [InlineData("exFAT", "tidied", "list", 4)]
    [InlineData("exFAT", "tidied", "form", 4)]
    [InlineData("exFAT", "subfolder", "batch", 4)]
    [InlineData("none", "deleted", "list", 60)]
    [InlineData("none", "tidied", "form", 60)]
    [InlineData("none", "subfolder", "batch", 60)]
    [InlineData("", "tidied", "list", 60)]
    public async Task CandidateAlbumThatWasTidied_IsImportedWithoutAsking(string storage, string what, string how, int count)
    {
        if (storage != "none" && !CanProve) return;
        var isRemounted = false;
        _storage.IsOnNetwork = storage == "remounted";
        if (storage == "none") Mount(storage);
        if (storage == "remounted") _storage.Alter = (_, found) => isRemounted && found.Identity is { } identity ? found with { Identity = Shift(identity, TimeSpan.FromHours(-1), "f" + identity.Split(':')[2]) } : found;
        // 编号是目录项的位置，创建时间跟着文件走
        var (numbers, last) = (new ConcurrentDictionary<string, int>(), 0);
        int NumberOf(string key) => numbers.GetOrAdd(key, _ => Interlocked.Increment(ref last));
        if (storage == "exFAT") _storage.Alter = (path, found) => found.Identity is not { } identity ? found : found with { Identity = $"win:1:{NumberOf(path):x}:1dc0a7b2{NumberOf(identity):x7}" };
        string NameOf(int i) => $"{i:D2}.mp3";
        for (var i = 1; i <= count; i++) File.SetLastWriteTimeUtc(Write(At("专辑", NameOf(i)), $"第 {i:D2} 首，第一张" + new string('。', count == 60 ? 0 : count - i)), DateTime.UtcNow.Date.AddDays(-1).AddMinutes(count == 60 ? 0 : i));
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var task = how == "queued" ? await SubmitAsync(At("专辑"), options: PickNumber()) : null;
        var draft = task == null ? await OpenAsync(how, At("专辑")) : null;
        isRemounted = true;
        var first = At("专辑", NameOf(1));
        if (what.StartsWith("deleted")) File.Delete(first);
        if (what.StartsWith("tagged")) Write(first, "新的标签，" + File.ReadAllText(first));
        if (what == "swapped") Swap(first, At("专辑", NameOf(2)));
        var isInside = what.EndsWith("subfolder");
        if (isInside) Directory.CreateDirectory(At("专辑", "CD1"));
        if (what == "deleted, closed") for (var i = 2; i <= count; i++) File.Move(At("专辑", NameOf(i)), At("专辑", NameOf(i - 1)));
        else if (isInside || what.EndsWith("tidied") || what is "renumbered" or "restyled")
            for (var i = count; i >= 1; i--)
                if (File.Exists(At("专辑", NameOf(i)))) File.Move(At("专辑", NameOf(i)), what switch
                {
                    "renumbered" => At("专辑", NameOf(i + 1)),
                    "restyled" => At("专辑", $"曲目 {100 - i}.mp3"),
                    _ => isInside ? At("专辑", "CD1", NameOf(i)) : At("专辑", $"第一张 - {NameOf(i)}")
                });
        if (task != null)
        {
            await Runner.ExecuteTaskAsync(task, null);
            Assert.True(IsSuccessful(task), ReadMessage(task));
            Assert.Equal(["专辑 = A"], await RowsAsync());
            return;
        }
        Assert.Null(await CommitAsync(draft!, how));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>
    /// 改标签的软件可以保留文件的修改时间，新的标签又正好放得进原来的位置，大小也不变，只有开头不一样了。标识说不清的存储上看内容的样本，中间的都没有变就还是它，不用核对。换成另一首的，中间也不一样。
    /// </summary>
    [Theory]
    [InlineData("none", "list", false)]
    [InlineData("none", "form", true)]
    [InlineData("reused place", "batch", true)]
    [InlineData("none", "list", false, true)]
    [InlineData("none", "batch", true, true)]
    public async Task CandidateTaggedWithItsTimeKept_IsImportedWithoutAsking(string storage, string how, bool isFolder, bool isAnother = false)
    {
        Mount(storage);
        var path = isFolder ? At("专辑") : At("A.mp3");
        var song = Write(isFolder ? At("专辑", "01.mp3") : path, SongOf(1));
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync(how, path);
        var modified = File.GetLastWriteTimeUtc(song);
        await using (var file = new FileStream(song, FileMode.Open, FileAccess.Write)) file.Write(System.Text.Encoding.UTF8.GetBytes(isAnother ? SongOf(2) : "新的标签"));
        File.SetLastWriteTimeUtc(song, modified);
        var why = await CommitAsync(draft, how);
        if (isAnother) Assert.Contains("不一样了，没有入库", why);
        else Assert.Null(why);

        // 比取样的几段加起来还长，每一段都不一样
        static string SongOf(int number) => string.Concat(Enumerable.Range(0, 4000).Select(i => $"{number}-{i:D6}"));
    }

    /// <summary>
    /// 网络盘上，文件夹还是那一个，里面的每一首都换成了另一首，名字、长度和时间都一样，第一首又改过标签。取过样本的那一首对不上了，看上去像是只改过它。文件夹自己的标识没有变，别的几首的标识却都不一样，就是换过了。
    /// </summary>
    /// <param name="isReplaced">没有换过、只改了第一首的标签的照常入库。</param>
    [Theory]
    [InlineData("list", 3, true)]
    [InlineData("batch", 14, true)]
    [InlineData("list", 3, false)]
    [InlineData("batch", 14, false)]
    public async Task SharedAlbumRefilledWithLookAlikesAndTagged_HasToBeChecked(string how, int count, bool isReplaced)
    {
        if (!CanProve) return;
        _storage.IsOnNetwork = true;
        var time = DateTime.UtcNow.AddDays(-1);
        for (var i = 1; i <= count; i++) File.SetLastWriteTimeUtc(Write(At("专辑", $"{i:D2}.wav"), $"第 {i:D2} 首，一样长，第一张"), time);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync(how, At("专辑"));
        if (isReplaced) await RefillWithLookAlikesAsync(At("专辑"));
        Write(At("专辑", "01.wav"), "新的标签，" + File.ReadAllText(At("专辑", "01.wav")));
        if (isReplaced) Assert.Contains("不一样了，没有入库", await CommitAsync(draft, how));
        else Assert.Null(await CommitAsync(draft, how));
    }

    /// <summary>存储不提供标识，等着入库的都取过样本。给放着它们的文件夹改名、打开入了库的，都不用读内容：没有标识可以记，挂载的云盘上一首首都读一遍要很久。</summary>
    [Theory]
    [InlineData("rename")]
    [InlineData("open")]
    public async Task ShelfWithoutIdentities_IsRenamedAndOpenedWithoutReadingItsFiles(string what)
    {
        if (!OperatingSystem.IsLinux()) return; // 从访问时间看得出读过哪些，别的系统上不更新
        Mount("none");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        foreach (var name in new[] { "01.mp3", "02.mp3", "03.mp3" }) await IdentifyAsync(Write(At("架子", name), $"{name}，第一张"), isImported: what == "open" && name == "01.mp3");
        Write(At("架子", "说明.txt"), "这里还有别的");
        var old = DateTime.UtcNow.AddDays(-30);
        foreach (var file in Directory.GetFiles(At("架子"))) File.SetLastAccessTimeUtc(file, old);
        if (what == "rename") await RenameAndFollowAsync(At("架子"), At("新架子"));
        else await CheckEntryAsync(1);
        var shelf = what == "rename" ? "新架子" : "架子";
        Assert.Equal(new[] { "01", "02", "03" }.Select(name => $"{shelf}/{name}.mp3 = A"), await RowsAsync());
        Assert.DoesNotContain(Directory.GetFiles(At(shelf)), file => File.GetLastAccessTimeUtc(file) > old.AddDays(1));
    }

    /// <summary>每一首都一样长、时间也一样的有几十首，第一首删掉了。别的名字都没有变，不用把它们一首首读一遍，看是不是它改了名：挂载的云盘上读一次就要一两秒。</summary>
    [Fact]
    public async Task DeletedSongOfALargeEvenAlbum_IsNotLookedForInAllTheOthers()
    {
        if (!OperatingSystem.IsLinux()) return; // 从访问时间看得出读过哪些，别的系统上不更新
        Mount("none");
        var time = DateTime.UtcNow.AddDays(-1);
        for (var i = 1; i <= 60; i++) File.SetLastWriteTimeUtc(Write(At("专辑", $"{i:D2}.mp3"), $"第 {i:D2} 首"), time);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        await IdentifyAsync(At("专辑"));
        var draft = await LoadAsync(At("专辑"));
        File.Delete(At("专辑", "01.mp3"));
        var left = Directory.GetFiles(At("专辑"));
        foreach (var file in left) File.SetLastAccessTimeUtc(file, time.AddDays(-3));
        Assert.Null(await CommitAsync(draft));
        Assert.DoesNotContain(left, file => File.GetLastAccessTimeUtc(file) > time);
    }

    /// <summary>
    /// 后台识别的，存储不提供标识，没有取过样本。入库的那一下换成了另一首，退了回来。之后那里又换成了一首，大小和时间正好和原来的一样：可能是原来的放了回来，也可能是又一首，说不清。
    /// 已经看出换过一次了，刷新、重新启动之后也要用户核对过才能入库。
    /// </summary>
    /// <param name="content">后来在那里的。全是 0 的取不出样本，也要能核对。</param>
    [Theory]
    [InlineData("list", "别的")]
    [InlineData("batch", "别的")]
    [InlineData("list", "\0\0\0\0\0\0")]
    public async Task CandidateReturnedWithoutASample_IsNotTrustedAgainOnItsSizeAlone(string how, string content)
    {
        Mount("none");
        var song = Write(At("A.mp3"), "作品");
        var modified = File.GetLastWriteTimeUtc(song);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        await IdentifyAsync(song, isScan: true);
        var draft = await LoadAsync(song);
        _beforeWriting = () => { Write(song, "换上来的另一首，长得多"); return Task.CompletedTask; };
        Assert.Contains("没有入库", await CommitAsync(draft, how));
        File.SetLastWriteTimeUtc(Write(song, content), modified);
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft = await LoadAsync(song), how));
        Assert.Equal(["A.mp3 = A"], await RowsAsync());
        Assert.Equal(0, await CountMediasAsync());
        draft.IsFileAccepted = true;
        Assert.Null(await CommitAsync(draft));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>
    /// 后台识别的，存储不提供标识，没有取过样本。问站点的时候它改了名，那个名字上登记的是另一部，过不去，结果留在原来的名字上请用户核对。之后那里又有了一首，大小和时间正好一样，说不清是不是它，不能直接入库。
    /// </summary>
    [Fact]
    public async Task CandidateWhoseFileLeft_IsNotTrustedAgainOnItsSizeAlone()
    {
        Mount("none");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("另一部", "2"));
        await IdentifyAsync(Write(At("B.mp3"), "另一部，早就在这里了"), isScan: true, isImported: true); // 旁边有用户刚点过的，后台也会取样本
        var song = Write(At("A.mp3"), "作品");
        Write(At("说明.txt"), "这里还有别的");
        var modified = File.GetLastWriteTimeUtc(song);
        Website.RespondAsync = (_, _) =>
        {
            File.Move(song, At("B.mp3"), overwrite: true);
            return Task.FromResult(Answer("matched"));
        };
        var task = await SubmitAsync(song, isScan: true);
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Contains("等你核对", ReadMessage(task));
        Assert.Equal(["A.mp3 = A", "B.mp3 = 另一部"], await RowsAsync());
        File.SetLastWriteTimeUtc(Write(song, "别的"), modified);
        Assert.Contains("不一样了，没有入库", await CommitAsync(await LoadAsync(song)));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>用户点识别的时候专辑还没有拷完，之后监视看到写完了，换成了写完之后的记录。取过的样本不能就这样丢了，整张换成另一张的时候还要靠它。</summary>
    /// <param name="last">后来拷进来的一首，比别的都大的话，样本就是它的了。</param>
    [Theory]
    [InlineData("短的")]
    [InlineData("后来才拷进来的一首，比别的都长，长得多")]
    public async Task AlbumThatGrewAfterItWasIdentified_KeepsASample(string last)
    {
        Mount("none");
        foreach (var name in new[] { "01.mp3", "02.mp3" }) Write(At("专辑", name), $"{name}，第一张");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        await IdentifyAsync(At("专辑"));
        Write(At("专辑", "03.mp3"), last + "，第一张");
        var before = (await ReadRowAsync(At("专辑"))).FileKey;
        // 别的程序正占着，读不了内容，过一会儿再来
        var busy = Directory.GetFiles(At("专辑")).Select(file => new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None)).ToList();
        Assert.False(await RefreshAsync());
        Assert.Equal(before, (await ReadRowAsync(At("专辑"))).FileKey);
        busy.ForEach(file => file.Dispose());
        Assert.True(await RefreshAsync());
        Assert.NotEqual(before, (await ReadRowAsync(At("专辑"))).FileKey);
        var away = await RefillWithLookAlikesAsync(At("专辑"));
        Assert.Contains("不一样了，没有入库", await CommitAsync(await LoadAsync(At("专辑"))));
        PutBack(At("专辑"), away);
        Assert.Null(await CommitAsync(await LoadAsync(At("专辑"))));

        Task<bool> RefreshAsync() => Use<SourceService>().RunAsync(s => s.RefreshSeenAsync(At("专辑"), default));
    }

    /// <summary>后台识别的时候专辑还没有拷完，页面打开之后监视看到写完了，来源上记着的换成了写完之后的。从页面上照旧入库，存下的大小和有哪些歌也要是写完之后的。</summary>
    [Theory]
    [InlineData("")]
    [InlineData("none")]
    [InlineData("reused name")]
    [InlineData("reused place")]
    public async Task AlbumThatIsCompleteAfterThePageWasOpened_IsRecordedAsItIsNow(string identities)
    {
        Mount(identities);
        var album = At("专辑");
        foreach (var name in new[] { "01，最长的一首.mp3", "02.mp3" }) Write(Path.Combine(album, name), $"{name}，第一张");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        await IdentifyAsync(album, isScan: true);
        var draft = await LoadAsync(album);
        Write(Path.Combine(album, "03.mp3"), "后来才拷完的一首");
        Assert.True(await Use<SourceService>().RunAsync(s => s.RefreshSeenAsync(album, default)));
        var size = Directory.GetFiles(album).Sum(file => new FileInfo(file).Length);
        Assert.Null(await CommitAsync(draft));
        Assert.Equal((size, size), (await Use<MediaDbContext>().RunAsync(db => db.Medias.Select(m => m.Size).SingleAsync()), SeenFile.ReadSize((await ReadRowAsync(album)).FileKey)));
    }

    /// <summary>
    /// exFAT 上，库里的那一首删掉之后，空出来的编号给了新放进来的另一首，创建时间也沿用了，长度和修改时间又碰巧一样。识别出来的是同一部作品，可是内容和以前取的样本不一样，库里的记录和收藏不能不声不响地跟过来。
    /// 也可能就是原来那一首在原处改过标签，所以用户核对之后说是的，照样跟过来。
    /// </summary>
    /// <param name="isFolder">新放进来的在一个文件夹里。</param>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AnotherFileThatGotTheNumberOfAnImportedOne_DoesNotTakeItsRecord(bool isFolder, bool isSame)
    {
        _storage.Alter = (path, found) => found with { Identity = found.Identity == null ? null : Path.GetExtension(path) == ".mp3" ? "win:1:2:1dc0a7b20000000" : $"win:1:{(path == Folder ? 3 : 4)}:1dc0a7b20000000" };
        var (song, path) = (Write(At("A.mp3"), "作品"), isFolder ? At("B") : At("B.mp3"));
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("A", "1") with { Links = [new Uri("https://example.com/work/1")] });
        await IdentifyAsync(song, isImported: true);
        await FavoriteAllAsync();
        var modified = File.GetLastWriteTimeUtc(song);
        File.Delete(song);
        File.SetLastWriteTimeUtc(Write(isFolder ? At("B", "A.mp3") : path, isSame ? "作品" : "别的"), modified);
        var draft = await OpenAsync("dialog", path);
        Assert.Equal(isSame, await CommitAsync(draft) == null);
        Assert.Equal([$"{(isSame ? Path.GetFileName(path) : "A.mp3")} = A"], await RowsAsync());
        if (isFolder || isSame) return;
        Assert.Contains("库里的“A”移到了这里，但是", draft.ReplacedNotice);
        draft.IsFileAccepted = true;
        Assert.Null(await CommitAsync(draft));
        Assert.Equal(["A #1 B.mp3"], await LinksAsync());
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>存储不提供标识，要看内容的样本才知道还是不是它，这时别的程序正占着，读不了。看不出来的先不入库，也不说它换过，读得了的时候再试。</summary>
    /// <param name="isRenamed">专辑里的那一首还改了名。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(true, true)]
    public async Task CandidateWhoseContentCannotBeRead_IsImportedOnceItCan(bool isFolder, bool isRenamed = false)
    {
        Mount("none");
        var path = isFolder ? At("专辑") : At("A.mp3");
        var song = Write(isFolder ? At("专辑", "01.mp3") : path, "作品");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", path);
        if (isRenamed) File.Move(song, song = At("专辑", "第一张 - 01.mp3"));
        using (new FileStream(song, FileMode.Open, FileAccess.Read, FileShare.None)) Assert.Contains("暂时读不到", await CommitAsync(draft));
        Assert.Equal(0, await CountMediasAsync());
        Assert.Null(await CommitAsync(draft));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>取过样本的，后来在那里的一样大、时间也一样，里面却全是 0：多半是先占好了地方，还没有拷完。不能当成读不了，说它和识别时不一样，用户才能核对。</summary>
    [Fact]
    public async Task CandidateReplacedByAFileWithoutContent_HasToBeChecked()
    {
        Mount("none");
        var song = Write(At("A.mp3"), "作品");
        var modified = File.GetLastWriteTimeUtc(song);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", song);
        File.SetLastWriteTimeUtc(Write(song, "\0\0\0\0\0\0"), modified);
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        draft.IsFileAccepted = true;
        Assert.Null(await CommitAsync(draft));
    }

    /// <summary>用户核对过换上来的这一首，还没有入库又换了一次，长度和时间都一样。存储不提供标识，说明的时候也取了样本，看得出不是他点头的那一首。</summary>
    [Fact]
    public async Task FileReplacedAgainAfterItWasAccepted_HasToBeCheckedAgain()
    {
        Mount("none");
        var song = Write(At("A.mp3"), "作品");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", song);
        ReplaceWithLookAlike(song);
        Assert.NotNull(await CommitAsync(draft));
        var modified = File.GetLastWriteTimeUtc(song);
        File.SetLastWriteTimeUtc(Write(song, "又换"), modified);
        draft.IsFileAccepted = true;
        Assert.Contains("你核对之后", await CommitAsync(draft));
        Assert.Equal(0, await CountMediasAsync());
        draft.IsFileAccepted = true;
        Assert.Null(await CommitAsync(draft));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>用户核对过换上来的这一张专辑，还没有入库，除了最长的那一首，别的又都换过了，名字、长度和时间都一样。标识说得清不是他点头的那几首，要再核对一次。</summary>
    [Theory]
    [InlineData("list")]
    [InlineData("dialog")]
    public async Task AlbumWhoseOtherSongsAreReplacedAfterItWasAccepted_HasToBeCheckedAgain(string how)
    {
        if (!CanProve) return;
        var album = At("专辑");
        foreach (var name in new[] { "01，最长的一首.mp3", "02.mp3", "03.mp3" }) Write(Path.Combine(album, name), $"{name}，第一张");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync(how, album);
        await RefillWithLookAlikesAsync(album);
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        foreach (var name in new[] { "02.mp3", "03.mp3" })
        {
            var (song, away) = (Path.Combine(album, name), $"{Folder}-核对过的 {name}");
            File.Move(song, away);
            File.SetLastWriteTimeUtc(Write(song, File.ReadAllText(away).Replace("第二张", "第三张")), File.GetLastWriteTimeUtc(away));
        }
        draft.IsFileAccepted = true;
        Assert.Contains("你核对之后", await CommitAsync(draft));
        Assert.Equal(0, await CountMediasAsync());
        draft.IsFileAccepted = true;
        Assert.Null(await CommitAsync(draft));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>歌都是同时拷过来的，创建时间一点不差。</summary>
    private void UseOneCreationTime() => _storage.Alter = (path, found) => Path.GetExtension(path) == ".mp3" && found.Identity?.Split(':') is [var system, var device, var index, ..]
        ? found with { Identity = $"{system}:{device}:{index}:{(system == "win" ? "1dc0a7b20000000" : "6b000000:0")}" } : found;

    /// <summary>同上，单独的一首又换成了第三首，和他点头的那一首是同时拷过来的，创建时间一点不差。本机的磁盘上编号不一样就是另一个。</summary>
    [Fact]
    public async Task AcceptedFileReplacedByOneCreatedAtTheSameTime_HasToBeCheckedAgain()
    {
        if (!CanProve) return;
        UseOneCreationTime();
        var song = Write(At("A.mp3"), "作品");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", song);
        ReplaceWithLookAlike(song);
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        var modified = File.GetLastWriteTimeUtc(song);
        File.Move(song, Folder + "-核对过的.mp3");
        File.SetLastWriteTimeUtc(Write(song, "又换"), modified);
        draft.IsFileAccepted = true;
        Assert.Contains("你核对之后", await CommitAsync(draft));
        Assert.Equal(0, await CountMediasAsync());
        draft.IsFileAccepted = true;
        Assert.Null(await CommitAsync(draft));
    }

    /// <summary>
    /// 入了库才看出换成了另一首，又没能退回去：数据库正好占着，或者别的窗口刚刚改过它。再点几次也不能说成已经入了库。数据库好了的退回待入库，别人改过的留着、改的内容都在。原来的那一首放回来了，就是入了库。
    /// </summary>
    /// <param name="why">returned 是数据库占着，没有再点之前原来的那一首就放回来了，renamed 是换了个名字放回来。corrected 还改正了标题，改正的没有存，不能说成存好了。</param>
    /// <param name="how">form 是手动添加的表单，每点一次都是一份新的草稿。</param>
    [Theory]
    [InlineData("list", "returned")]
    [InlineData("batch", "returned")]
    [InlineData("form", "returned")]
    [InlineData("list", "renamed")]
    [InlineData("form", "renamed")]
    [InlineData("form", "renamed, corrected")]
    [InlineData("list", "corrected")]
    [InlineData("batch", "corrected")]
    [InlineData("form", "corrected")]
    [InlineData("list", "locked")]
    [InlineData("batch", "locked")]
    [InlineData("form", "locked")]
    [InlineData("list", "edited")]
    [InlineData("batch", "edited")]
    [InlineData("form", "edited")]
    public async Task ImportThatCouldNotBeTakenBack_IsNotReportedAsDoneWhenItIsRepeated(string how, string why)
    {
        if (!CanProve) return;
        var (song, away) = (Write(At("A.mp3"), "作品"), "");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var form = how == "form" ? await Use<FilesService>().RunAsync(s => s.BeginManualAddAsync(song)) : null;
        var draft = form == null ? await OpenAsync(how, song) : null;
        _beforeWriting = () =>
        {
            away = ReplaceWithLookAlike(song);
            _beforeWriting = LoseAsync;
            return Task.CompletedTask;
        };
        Assert.Contains("已经入库了，可是", await SubmitAgainAsync());
        if (why is not ("locked" or "edited"))
        {
            File.Move(away, why.StartsWith("renamed") ? At("C.mp3") : song, overwrite: true);
            if (!why.EndsWith("corrected")) Assert.True(await Use<FilesService>().RunAsync(s => s.CommitAsync(draft ?? form!.CreateDraft("A", TopCategory.Audio))) > 0);
            else
            {
                // 说明过一次之后再点几次也一样，别的窗口刚刚改过的也不动。改回第一次提交的样子，就是已经入了库的那一部
                for (var tries = 0; tries < 3; tries++)
                {
                    if (draft != null) draft.Preview.Title = "改正了的标题";
                    Assert.Contains("第一次提交的资料已经入库", draft != null ? await SubmitAgainAsync() : await CommitAsync(form!.CreateDraft("改正了的标题", TopCategory.Audio)));
                    Assert.Equal(["A"], await Use<MediaDbContext>().RunAsync(db => db.Medias.Select(m => m.Title).ToArrayAsync()));
                }
                if (draft != null) draft.Preview.Title = "A";
                Assert.Null(await SubmitAgainAsync());
            }
            Assert.Equal([why.StartsWith("renamed") ? "C.mp3 = A" : "A.mp3 = A"], await RowsAsync());
            Assert.Equal(1, await CountMediasAsync());
            return;
        }
        if (why == "locked") _beforeWriting = LoseAsync; // 第二次也没能退回去
        Assert.Contains("已经入库了，可是", await SubmitAgainAsync());
        Assert.Equal(1, await CountMediasAsync());
        if (why == "edited")
        {
            Assert.Contains("已经入库了，可是", await SubmitAgainAsync());
            Assert.Equal(["A.mp3 = 别人改的"], await RowsAsync());
            Assert.Equal(1, await CountMediasAsync());
            File.Move(away, song, overwrite: true);
            Assert.Null(await SubmitAgainAsync());
            Assert.Equal(["A.mp3 = 别人改的"], await RowsAsync());
            Assert.Equal(1, await CountMediasAsync());
            return;
        }
        Assert.Contains("没有入库", await SubmitAgainAsync());
        Assert.Equal(["A.mp3 = A"], await RowsAsync());
        Assert.Equal(0, await CountMediasAsync());
        if (form != null) await Task.Delay(1100); // 表单看过说明再提交一次，就是核对过了。双击的第二下不算
        else
        {
            Assert.Contains("没有入库", await SubmitAgainAsync());
            File.Move(away, song, overwrite: true);
        }
        Assert.Null(await SubmitAgainAsync());
        Assert.Equal(["A.mp3 = A"], await RowsAsync());
        Assert.Equal(1, await CountMediasAsync());

        Task<string?> SubmitAgainAsync() => CommitAsync(draft ?? form!.CreateDraft("A", TopCategory.Audio), how);

        // 正要退回去的时候数据库出错，或者别的窗口刚刚改过它
        async Task LoseAsync()
        {
            if (why != "edited") throw new InvalidOperationException("SQLite Error 5: 'database is locked'.");
            await Use<MediaDbContext>().RunAsync(db => db.Medias.ExecuteUpdateAsync(set => set.SetProperty(m => m.Title, "别人改的")));
        }
    }

    /// <summary>同上，原来的放了回来，已经说明过第一次提交的入了库、后来改的没有存。之后那里又换成了另一首，是入了库以后的事：再点一次还是这样说明，不能把库里的退掉。</summary>
    [Fact]
    public async Task ImportThatIsSettled_IsNotTakenBackWhenTheFileIsReplacedLater()
    {
        if (!CanProve) return;
        var (song, away) = (Write(At("A.mp3"), "作品"), "");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", song);
        draft.Preview.Poster = new Image(new FileInfo(Write(Folder + "-封面.jpg", "用户自己放的封面"))); // 改没改过和图片没有关系，比的时候不能因为它出错
        _beforeWriting = () =>
        {
            away = ReplaceWithLookAlike(song);
            _beforeWriting = () => throw new InvalidOperationException("SQLite Error 5: 'database is locked'.");
            return Task.CompletedTask;
        };
        Assert.Contains("已经入库了，可是", await CommitAsync(draft));
        File.Move(away, song, overwrite: true);
        draft.Preview.Title = "改正了的标题";
        Assert.Contains("第一次提交的资料已经入库", await CommitAsync(draft));
        ReplaceWithLookAlike(song);
        Assert.Contains("第一次提交的资料已经入库", await CommitAsync(draft));
        draft.Preview.Title = "A";
        Assert.Null(await CommitAsync(draft));
        Assert.Equal(["A.mp3 = A"], await RowsAsync());
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>同上，换掉的是专辑里面的歌，文件夹还是那一个。原来的都放了回来，就是入了库，不用退回待入库再来一次，别的窗口改过的也留着。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AlbumThatCouldNotBeTakenBack_IsImportedOnceItsSongsAreBack(bool isEdited)
    {
        if (!CanProve) return;
        var (album, away) = (At("专辑"), "");
        foreach (var name in new[] { "01.mp3", "02.mp3", "03.mp3" }) Write(Path.Combine(album, name), $"{name}，第一张");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        var draft = await OpenAsync("list", album);
        _beforeWriting = async () =>
        {
            away = await RefillWithLookAlikesAsync(album);
            _beforeWriting = () => !isEdited ? throw new InvalidOperationException("SQLite Error 5: 'database is locked'.")
                : Use<MediaDbContext>().RunAsync(db => db.Medias.ExecuteUpdateAsync(set => set.SetProperty(m => m.Title, "别人改的")));
        };
        Assert.Contains("已经入库了，可是", await CommitAsync(draft));
        PutBack(album, away);
        Assert.Null(await CommitAsync(draft));
        Assert.Equal([isEdited ? "专辑 = 别人改的" : "专辑 = A"], await RowsAsync());
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>同上，后台识别的，存储不提供标识，没有取过样本。没能退回去之后，那里又换成了一首，大小和时间正好和原来的一样，说不清是不是它，不能说成入了库。</summary>
    [Fact]
    public async Task ImportThatCouldNotBeTakenBack_IsNotTrustedAgainOnItsSizeAlone()
    {
        Mount("none");
        var song = Write(At("A.mp3"), "作品");
        var modified = File.GetLastWriteTimeUtc(song);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        await IdentifyAsync(song, isScan: true);
        var draft = await LoadAsync(song);
        _beforeWriting = () =>
        {
            Write(song, "换上来的另一首，长得多");
            _beforeWriting = () => throw new InvalidOperationException("SQLite Error 5: 'database is locked'.");
            return Task.CompletedTask;
        };
        Assert.Contains("已经入库了，可是", await CommitAsync(draft));
        File.SetLastWriteTimeUtc(Write(song, "别的"), modified);
        Assert.Contains("没有入库", await CommitAsync(draft));
        Assert.Equal(["A.mp3 = A"], await RowsAsync());
        Assert.Equal(0, await CountMediasAsync());
        draft.IsFileAccepted = true;
        Assert.Null(await CommitAsync(draft));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>
    /// 正要入库的那一下换成了另一首，退回去之前它又改了名，监视已经把来源带到了它的名字上。退回来的候选说的还是原来那一首，不能记成它，以后也要核对过才能入库。
    /// </summary>
    /// <param name="how">task 是识别任务自动入库。</param>
    /// <param name="isLate">第一次没能退回去，再点一次之前才改的名。</param>
    [Theory]
    [InlineData("list", false)]
    [InlineData("batch", false)]
    [InlineData("task", false)]
    [InlineData("list", true)]
    [InlineData("batch", true)]
    public async Task ImportTakenBackAfterTheNewFileWasRenamed_StillHasToBeChecked(string how, bool isLate)
    {
        if (!CanProve) return;
        PretendTheyAreOld();
        var (song, other, away) = (Write(At("A.mp3"), "作品"), At("C.mp3"), "");
        Write(At("说明.txt"), "这里还有别的");
        if (how == "task") await ImportWhileAsync("task", song, ReplaceAsync);
        else
        {
            Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
            var draft = await OpenAsync("list", song);
            _beforeWriting = ReplaceAsync;
            if (isLate)
            {
                Assert.Contains("已经入库了，可是", await CommitAsync(draft, how));
                await RenameAndFollowAsync(song, other);
            }
            Assert.Contains("没有入库", await CommitAsync(draft, how));
        }
        Assert.Equal(["C.mp3 = A"], await RowsAsync());
        Assert.Equal(0, await CountMediasAsync());
        Assert.Contains("不一样了，没有入库", await CommitAsync(await LoadAsync(other), how));
        File.Move(away, other, overwrite: true);
        Assert.Null(await CommitAsync(await LoadAsync(other), how));

        Task ReplaceAsync()
        {
            away = ReplaceWithLookAlike(song);
            File.WriteAllText(song, "和这部作品没有关系的另一首，长得多");
            _beforeWriting = isLate ? () => throw new InvalidOperationException("SQLite Error 5: 'database is locked'.") : () => RenameAndFollowAsync(song, other);
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// 库里原来的那一部跟到新的位置上的那一下，这里换成了另一首，原来的位置上又登记了别的，或者用户刚好在别的窗口里给它选了播放器，放不回去。没有核对之前再点几次也不能说成入了库，库里的都不动。原来的那一首放回来了，就是跟过来了。
    /// </summary>
    [Theory]
    [InlineData("dialog", "taken")]
    [InlineData("batch", "taken")]
    [InlineData("dialog", "player")]
    [InlineData("batch", "player")]
    public async Task FormerWorkThatCannotGoBack_IsNotReportedAsMovedWhenItIsRepeated(string how, string why)
    {
        if (!CanProve) return;
        var (song, other, away, player) = (Write(At("A.mp3"), "作品"), At("B.mp3"), "", Write(At("播放器.exe"), "播放器"));
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("A", "1") with { Links = [new Uri("https://example.com/work/1")] });
        await IdentifyAsync(song, isImported: true);
        await FavoriteAllAsync();
        MoveFolder(song, other);
        var draft = await OpenAsync(how, other);
        _beforeWriting = () =>
        {
            away = ReplaceWithLookAlike(other);
            _beforeWriting = () => why == "player" ? ChooseAsync(1, player) : StageAsync(Write(song, "原来的名字上又放进来的"), "新填的");
            return Task.CompletedTask;
        };
        string[] rows = why == "player" ? ["B.mp3 = A"] : ["A.mp3 = 新填的", "B.mp3 = A"], links = [why == "player" ? "A #1 播放器.exe" : "A #1 B.mp3"];
        for (var tries = 0; tries < 3; tries++) Assert.Contains("没能放回去", await CommitAsync(draft, how));
        Assert.Equal(rows, await RowsAsync());
        Assert.Equal(links, await LinksAsync());
        Assert.Equal(1, await CountMediasAsync());
        File.Move(away, other, overwrite: true);
        Assert.Null(await CommitAsync(draft, how));
        Assert.Equal(rows, await RowsAsync());
        Assert.Equal(links, await LinksAsync());
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>
    /// 同上，在对话框里点的入库，数据库正好占着，没能放回去。原来的放回来之后再点一次就是跟过来了：库里的那一部用户另外起过名字，和这次识别的标题不一样，不能当成他改过没有存。
    /// 真的改过标题的，说明没有存，再点几次也一样，改回来就好了。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FormerWorkFollowedInTheDialog_IsDoneOnceItsFileIsBack(bool isCorrected)
    {
        if (!CanProve) return;
        var (song, other, away) = (Write(At("A.mp3"), "作品"), At("B.mp3"), "");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("A", "1") with { Links = [new Uri("https://example.com/work/1")] });
        await IdentifyAsync(song, isImported: true);
        await Use<MediaDbContext>().RunAsync(db => db.Medias.ExecuteUpdateAsync(set => set.SetProperty(m => m.Title, "我起的名字")));
        MoveFolder(song, other);
        var review = new DraftReview(await OpenAsync("dialog", other), Use<FilesService>(), Use<MediaService>(), Use<SourceService>());
        _beforeWriting = () =>
        {
            away = ReplaceWithLookAlike(other);
            _beforeWriting = () => throw new InvalidOperationException("SQLite Error 5: 'database is locked'.");
            return Task.CompletedTask;
        };
        Assert.False(await SubmitAgainAsync());
        Assert.Contains("没能放回去", review.Error);
        File.Move(away, other, overwrite: true);
        if (isCorrected)
        {
            review.Title = "改正了的标题";
            for (var tries = 0; tries < 3; tries++)
            {
                Assert.False(await SubmitAgainAsync());
                Assert.Contains("后来又改过的没有存", review.Error);
            }
            review.Title = "A";
        }
        Assert.True(await SubmitAgainAsync(), review.Error);
        Assert.Equal("我起的名字", review.Work.Title);
        Assert.Equal(["B.mp3 = 我起的名字"], await RowsAsync());
        Assert.Equal(1, await CountMediasAsync());

        Task<bool> SubmitAgainAsync() => review.ImportAsync(draft => Use<FilesService>().RunAsync(s => s.CommitAsync(draft)));
    }

    /// <summary>
    /// 库里原来的那一部跟到新的位置上的那一下，这里换成了另一首，要放回去。用户正好在别的窗口里换了一个同名的播放器，又选了一次：记的是他刚选的那一个，不能换回以前的。
    /// 播放器在外面的，放回去也不影响它。在专辑里面、选的就是换上来的这一张里的，放不回去。
    /// </summary>
    [Theory]
    [InlineData("dialog", false)]
    [InlineData("batch", false)]
    [InlineData("dialog", true)]
    [InlineData("batch", true)]
    public async Task FormerWorkWhosePlayerIsChosenAgainWhileItFollows_KeepsTheNewOne(string how, bool isInside)
    {
        if (!CanProve) return;
        var (from, to) = isInside ? (At("A"), At("B")) : (At("A.mp3"), At("B.mp3"));
        Write(isInside ? At("A", "01.mp3") : from, "作品");
        var player = Write(isInside ? At("A", "播放器.bat") : At("播放器.bat"), "播放器");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("A", "1") with { Links = [new Uri("https://example.com/work/1")] });
        await IdentifyAsync(from, isImported: true);
        await FavoriteAllAsync();
        await ChooseAsync(1, player);
        MoveFolder(from, to);
        if (isInside) player = At("B", "播放器.bat");
        var (draft, chosen) = (await OpenAsync(how, to), "");
        _beforeWriting = () =>
        {
            ReplaceWithLookAlike(isInside ? At("B", "01.mp3") : to);
            _beforeWriting = async () =>
            {
                File.Move(Write(player + ".新的", "新的播放器"), player, overwrite: true);
                await ChooseAsync(1, player);
                chosen = await ReadPlayerAsync();
            };
            return Task.CompletedTask;
        };
        Assert.Contains(isInside ? "没能放回去" : "没有入库", await CommitAsync(draft, how));
        Assert.Equal(isInside ? ["B = A"] : ["A.mp3 = A", "B.mp3 = A"], await RowsAsync());
        Assert.Equal([$"A #1 {Path.GetRelativePath(Folder, player).Replace('\\', '/')}"], await LinksAsync());
        Assert.Equal(chosen, await ReadPlayerAsync());
        Assert.Equal(1, await CountMediasAsync());

        Task<string> ReadPlayerAsync() => Use<MediaDbContext>().RunAsync(db => db.MediaSources.Where(s => s.Id == 1).Select(s => s.EntryFileKey!).SingleAsync());
    }

    /// <summary>
    /// 播放器是升级之前选的，或者选的时候那块盘没有答复，没有记下是哪一个文件。库里的那一部跟过来的时候才记下，用户在别的窗口里又选了一次同一个，看不出选过。放回去的时候也不能忘了它是哪一个。
    /// </summary>
    [Theory]
    [InlineData("dialog")]
    [InlineData("batch")]
    public async Task PlayerThatWasNotRememberedBefore_IsStillKnownAfterMovingBack(string how)
    {
        if (!CanProve) return;
        var (home, place, player, chosen) = (At("A.mp3"), At("B.mp3"), Write(At("播放器.bat"), "播放器"), default(string));
        Write(home, "作品");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("A", "1") with { Links = [new Uri("https://example.com/work/1")] });
        await IdentifyAsync(home, isImported: true);
        await ChooseAsync(1, player);
        await Use<MediaDbContext>().RunAsync(db => db.MediaSources.ExecuteUpdateAsync(set => set.SetProperty(s => s.EntryFileKey, (string?)null)));
        MoveFolder(home, place);
        var draft = await OpenAsync(how, place);
        _beforeWriting = () =>
        {
            ReplaceWithLookAlike(place);
            _beforeWriting = async () =>
            {
                await ChooseAsync(1, player);
                chosen = await ReadPlayerAsync();
            };
            return Task.CompletedTask;
        };
        Assert.Contains("没有入库", await CommitAsync(draft, how));
        Assert.NotNull(chosen);
        Assert.Equal(chosen, await ReadPlayerAsync());

        Task<string?> ReadPlayerAsync() => Use<MediaDbContext>().RunAsync(db => db.MediaSources.Where(s => s.Id == 1).Select(s => s.EntryFileKey).SingleAsync());
    }

    /// <summary>
    /// 库里原来的那一张专辑跟到新的位置上的那一下，又换过了。原来的那一张又改了名的，记录和收藏接着跟过去，不用退回去。只换了里面的，文件夹还是那一个，也不能留在换上来的这一张上。
    /// </summary>
    /// <param name="what">renamed 是又改了名，原来的名字上放进来另一张。refilled 是文件夹没有动，里面换成了另一张，名字、长度和时间都一样。</param>
    [Theory]
    [InlineData("renamed", "dialog")]
    [InlineData("renamed", "batch")]
    [InlineData("refilled", "dialog")]
    [InlineData("refilled", "batch")]
    public async Task FormerAlbumThatIsReplacedWhileItFollows_KeepsItsWork(string what, string how)
    {
        if (!CanProve) return;
        foreach (var name in new[] { "01.mp3", "02.mp3", "03.mp3" }) Write(At("A", name), $"{name}，第一张");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("A", "1") with { Links = [new Uri("https://example.com/work/1")] });
        await IdentifyAsync(At("A"), isImported: true);
        await FavoriteAllAsync();
        await Use<MediaDbContext>().RunAsync(db => db.Medias.ExecuteUpdateAsync(set => set.SetProperty(m => m.Title, "我起的名字")));
        var (before, size, away) = ((await ReadSourcesAsync(1)).Single(), await ReadSizeAsync(), "");
        MoveFolder(At("A"), At("B"));
        Write(At("B", "cover.jpg"), "挪过去之后才放进来的封面，也算大小");
        var draft = await OpenAsync(how, At("B"));
        _beforeWriting = async () =>
        {
            if (what == "refilled") away = await RefillWithLookAlikesAsync(At("B"));
            else
            {
                MoveFolder(At("B"), At("C"));
                await Task.Delay(20);
                Write(At("B", "01.mp3"), "另一张，后来放进来的");
            }
        };
        var why = await CommitAsync(draft, how);
        Assert.Equal(1, await CountMediasAsync());
        if (what == "renamed")
        {
            Assert.Null(why);
            Assert.Equal(["C = 我起的名字"], await RowsAsync());
            Assert.Equal(["我起的名字 #1 "], await LinksAsync());
            Assert.NotEqual(size, await ReadSizeAsync());
            return;
        }
        Assert.Contains("没有入库", why);
        Assert.Equal(("A", null), (draft.Preview.Title, draft.MovedFrom));
        Assert.Equal(["A = 我起的名字", "B = A"], await RowsAsync());
        Assert.Equal((before, size), ((await ReadSourcesAsync(1)).Single(), await ReadSizeAsync()));
        PutBack(At("B"), away);
        Assert.Null(await CommitAsync(await LoadAsync(At("B")), how));
        Assert.Equal(["B = 我起的名字"], await RowsAsync());
        Assert.Equal(["我起的名字 #1 "], await LinksAsync());

        Task<long> ReadSizeAsync() => Use<MediaDbContext>().RunAsync(db => db.Medias.Select(m => m.Size).SingleAsync());
    }

    /// <summary>
    /// 库里原来的那一部跟到新的位置上的那一下，用户改回了原来的名字，新的位置上又放进来另一首。监视先一步把记录带了回去，新的位置上照样留成候选请用户核对，不能说成跟过来了。
    /// 换上来的那一首已经自己登记了的，不动它，也不能说成入了库。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FormerWorkThatTheWatcherTookBack_IsNotReportedAsMoved(bool isRegistered)
    {
        if (!CanProve || HasWindowsIdentities) return; // NTFS 上换上来的沿用原来的创建时间，和改标签的软件放回来的分不清，监视不会把记录带走
        PretendTheyAreOld();
        var (song, other) = (Write(At("A.mp3"), "作品"), At("B.mp3"));
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("A", "1") with { Links = [new Uri("https://example.com/work/1")] });
        await IdentifyAsync(song, isImported: true);
        await FavoriteAllAsync();
        var before = (await ReadSourcesAsync(1)).Single();
        MoveFolder(song, other);
        var draft = await OpenAsync("dialog", other);
        _beforeWriting = () =>
        {
            File.Move(ReplaceWithLookAlike(other), song);
            _beforeWriting = async () =>
            {
                await Use<SourceService>().RunAsync(s => s.MoveAsync(other, song, default));
                Assert.Equal(["A #1 A.mp3"], await LinksAsync());
                if (isRegistered) await StageAsync(other, "换上来的");
            };
            return Task.CompletedTask;
        };
        Assert.Contains("没有入库", await CommitAsync(draft));
        Assert.Null(_beforeWriting);
        Assert.NotNull(await CommitAsync(draft));
        Assert.Equal(before, (await ReadSourcesAsync(1)).Single());
        Assert.Equal(["A.mp3 = A", isRegistered ? "B.mp3 = 换上来的" : "B.mp3 = A"], await RowsAsync());
    }

    /// <summary>同上，换上来的那一首又改了名，监视把记录带到了它的名字上。库里的那一部照样放回原来的位置，候选留在换上来的那一首上，原来的名字上又登记了别的也不影响。</summary>
    [Fact]
    public async Task FormerWorkThatFollowedTheNewFile_GoesBack()
    {
        if (!CanProve) return;
        PretendTheyAreOld();
        var (song, other, third) = (Write(At("A.mp3"), "作品"), At("B.mp3"), At("C.mp3"));
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("A", "1") with { Links = [new Uri("https://example.com/work/1")] });
        await IdentifyAsync(song, isImported: true);
        await FavoriteAllAsync();
        var before = (await ReadSourcesAsync(1)).Single();
        MoveFolder(song, other);
        var draft = await OpenAsync("dialog", other);
        _beforeWriting = () =>
        {
            ReplaceWithLookAlike(other);
            _beforeWriting = async () =>
            {
                await RenameAndFollowAsync(other, third);
                Assert.Equal(["A #1 C.mp3"], await LinksAsync());
                await StageAsync(Write(other, "又放进来的"), "新填的");
            };
            return Task.CompletedTask;
        };
        Assert.Contains("没有入库", await CommitAsync(draft));
        Assert.Contains("没有入库", await CommitAsync(await LoadAsync(third)));
        Assert.Equal(before, (await ReadSourcesAsync(1)).Single());
        Assert.Equal(["A.mp3 = A", "B.mp3 = 新填的", "C.mp3 = A"], await RowsAsync());
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>候选的页面开着的时候，用户在别的窗口里给它选了播放器。入库的时候库里原来的那一部跟了过来，又放了回去，新的位置上重新登记的那一条还带着他刚选的。</summary>
    [Fact]
    public async Task PlayerChosenForTheNewPlace_IsKeptWhenTheFormerWorkGoesBack()
    {
        if (!CanProve) return;
        var (song, other, player) = (Write(At("A.mp3"), "作品"), At("B.mp3"), Write(Folder + "-播放器.exe", "播放器"));
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("A", "1") with { Links = [new Uri("https://example.com/work/1")] });
        await IdentifyAsync(song, isImported: true);
        MoveFolder(song, other);
        var draft = await OpenAsync("list", other);
        await ChooseAsync(draft.Source.Id, player);
        _beforeWriting = () => { ReplaceWithLookAlike(other); return Task.CompletedTask; };
        Assert.Contains("没有入库", await CommitAsync(draft));
        Assert.Equal((player, true), await Use<MediaDbContext>().RunAsync(async db => await db.MediaSources.AsNoTracking().SingleAsync(s => s.FullPath == other) is var row ? (row.EntryFilePath!, row.EntryFileKey != null) : default));
        Assert.Equal(["A #1 A.mp3"], await LinksAsync());
    }

    /// <summary>同 <see cref="FormerWorkWhoseNewPlaceIsTakenWhileItFollows_StaysWhereItWas"/>，用户点的、扫描发现的识别自动入库的时候。用户点的留成候选请他核对，后台自己发现的不留说旧文件的候选。</summary>
    /// <param name="had">新的位置上原来登记过：选过播放器的，来源和他选的都要留着。</param>
    [Theory]
    [InlineData(false, "")]
    [InlineData(true, "")]
    [InlineData(false, "player")]
    [InlineData(true, "player")]
    public async Task FormerWorkWhoseNewPlaceIsTakenDuringATask_StaysWhereItWas(bool isScan, string had)
    {
        if (!CanProve) return;
        var (song, other, player) = (Write(Path.Combine(Folder + "-原来的文件夹", "A.mp3"), "作品"), At("B.mp3"), Write(Folder + "-播放器.exe", "播放器"));
        Write(Path.Combine(Folder + "-原来的文件夹", "说明.txt"), "这里还有别的");
        var found = Answer("matched")! with { Links = [new Uri("https://example.com/work/1")] };
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(found);
        await IdentifyAsync(song, isImported: true);
        await FavoriteAllAsync();
        var before = (await ReadSourcesAsync(1)).Single();
        MoveFolder(song, other);
        if (had == "player")
        {
            Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(null);
            await Use<FilesService>().RunAsync(s => s.IdentifyForPreviewAsync(other, options: null));
            await ChooseAsync((await ReadRowAsync(other)).Id, player);
        }
        Website.RespondAsync = (_, _) =>
        {
            _beforeWriting = () =>
            {
                ReplaceWithLookAlike(other);
                Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(null); // 换上来的这一首没有匹配上
                return Task.CompletedTask;
            };
            return Task.FromResult<WorkMetadata?>(found);
        };
        var task = await SubmitAsync(other, isScan, isImported: true);
        await Runner.ExecuteTaskAsync(task, null);
        Assert.Null(_beforeWriting);
        Assert.Equal(before, (await ReadSourcesAsync(1)).Single());
        Assert.Equal(isScan && had == "" ? "B.mp3 = " : "B.mp3 = A", (await RowsAsync()).Single(row => !row.Contains("..")));
        Assert.Equal(1, await CountMediasAsync());
        Assert.DoesNotContain("已入库", ReadMessage(task));
        Assert.DoesNotContain("跟随到新路径", ReadMessage(task));
        if (had == "player") Assert.Equal(player, (await Use<MediaDbContext>().RunAsync(db => db.MediaSources.AsNoTracking().SingleAsync(s => s.FullPath == other))).EntryFilePath);
    }
}
