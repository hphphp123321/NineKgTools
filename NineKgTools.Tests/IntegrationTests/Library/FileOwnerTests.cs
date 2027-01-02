using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Source;
using NineKgTools.Core.Services.Tasks;
using NineKgTools.Core.Services.Tasks.IdentificationTasks;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>
/// 登记的位置上现在是谁的文件。和另一部作品一模一样的，多半只是拷过来的，都要照常打开，改了名记录也要跟着。
/// 真的换过的才拦下来，见 <see cref="UnnoticedRenameTests"/>。
/// </summary>
public sealed class FileOwnerTests() : RenameFixture(patience: IsMac ? 3 : 1)
{
    private static readonly DateTime Released = DateTime.UtcNow.AddDays(-400);
    private string Disk => Folder + "-移动硬盘";

    public override async Task DisposeAsync()
    {
        _storage.Recover();
        foreach (var folder in new[] { Disk, Disk + "-拔掉了" }) if (Directory.Exists(folder)) DeleteFolder(folder);
        await base.DisposeAsync();
    }

    private static string Put(string path, char content, int size, DateTime? time = null)
    {
        File.SetLastWriteTimeUtc(Write(path, new string(content, size)), time ?? Released);
        return path;
    }

    /// <summary>和资源管理器、cp -p 一样，修改时间留着。</summary>
    private static void CopyOver(string from, string to)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        File.Delete(to);
        File.Copy(from, to);
        File.SetLastWriteTimeUtc(to, File.GetLastWriteTimeUtc(from));
    }

    private async Task ImportGameAsync(string folder, params (string Name, char Content, int Size)[] files)
    {
        foreach (var (name, content, size) in files) Put(Path.Combine(folder, name), content, size);
        await ImportAsync(folder, Path.GetFileName(folder));
        await ChooseAsync((await RowsAsync()).Length, Path.Combine(folder, "Game.exe"));
    }

    [Theory]
    [InlineData("linux:1:10:5f000000:1", "linux:1:10:5f000000:1", false)] // 同一个，换了地方
    [InlineData("linux:1:10:5f000000:1", "linux:2:10:5f000000:1", false)] // 重新挂载过
    [InlineData("linux:1:10:5f000000:1", "linux:1:11:5f000001:1", true)]
    [InlineData("linux:1:10:5f000000:1", "linux:1:11:5f000000:1", false)] // 没有固定编号的网络盘重新挂载过
    [InlineData("mac:1:10:5f000000:1", "mac:1:11:5f000000:1", true)] // 访达拷出来的会保留创建时间
    [InlineData("linux:1:10:5f000000:1", "linux:1:10:3e8:0", false)] // Samba 没有真正的创建时间，播放一次就变成了修改时间
    [InlineData("win:1:3c2a00020000:5f", "win:1:3c2b00050000:5f", true)] // NTFS
    [InlineData("win:1:17fa200000000000:5f", "win:1:17fa206000000000:5f", false)] // FAT 和 exFAT 的编号是目录项的位置，挪到别的文件夹里就变了
    [InlineData("win:1:17fa200000000000:5f", "win:1:17fa206000000000:60", false)] // 互换名字之后，创建时间也换成那个名字原来的
    [InlineData("linux:1:10:5f000000:1", null, false)]
    public void Identity_TellsCopiesApart(string recorded, string? now, bool copied) =>
        Assert.Equal(copied, FileIdentity.IsCopy(recorded, now));

    [Theory]
    [InlineData("linux:1:10:5f000000:1", "linux:1:11:5f000001:1", true)]
    [InlineData("linux:1:10:5f000000:1", "linux:1:10:5f000001:1", false)] // Samba 上播放过
    [InlineData("mac:1:10:5f000000:1", "mac:1:11:5f000000:1", false)] // 没有固定编号的网络盘重新挂载过
    [InlineData("win:1:3c2a00020000:5f", "win:1:3c2b00050000:5f", true)] // NTFS 上马上又用刚空出来的名字，沿用了原来的创建时间
    [InlineData("win:1:3c2a00020000:5f", "win:1:3c2a00020000:60", false)] // 换过名字，创建时间换成了那个名字原来的
    [InlineData("win:1:3c2a00020000:5f", "win:2:3c2b00050000:5f", false)] // 整个库搬到了新硬盘上
    [InlineData("win:1:17fa200000000000:5f", "win:1:17fa206000000000:5f", false)] // FAT 和 exFAT 上改名之后编号会变
    [InlineData(null, "linux:1:11:5f000001:1", false)]
    [InlineData("", "linux:1:11:5f000001:1", false)] // 那时没有读到
    public void Identity_TellsWhenItIsSurelyAnother(string? recorded, string now, bool isAnother) =>
        Assert.Equal(isAnother, FileIdentity.IsSurelyAnother(recorded, now));

    [Theory]
    [InlineData("win:1:17fa200000000000:5f", "win:1:17fa206000000000:5f", true)] // FAT 和 exFAT 上改了名，编号会变，创建时间不变
    [InlineData("win:1:3c2a00020000:5f", "win:1:3c2b00050000:5f", false)] // NTFS 上改名编号不变，这是沿用了创建时间的另一个
    [InlineData("linux:1:10:5f000000:1", "linux:1:11:5f000000:1", false)]
    [InlineData("mac:1:10:5f000000:1", "mac:1:11:5f000000:1", false)]
    public void Identity_TellsWhatMayHaveBeenRenamed(string recorded, string now, bool canBeRenamed) =>
        Assert.Equal(canBeRenamed, FileIdentity.CanBeRenamed(recorded, now));

    [Fact]
    public void Rebase_WorksFromTheRootOfADrive()
    {
        var root = Path.GetPathRoot(Folder)!;
        Assert.Equal(At("歌.mp3"), SourcePresence.Rebase(Path.Combine(root, "歌.mp3"), root, Folder));
    }

    public static IEnumerable<object[]> CopiedKinds() =>
        from kind in new[] { "better song", "song of an album", "original of a backup", "launcher of an old game", "runtime of an old game", "launcher of an updated game" }
        from what in new[] { "kept", "changed", "deleted", "silent", "unplugged" }
        select new object[] { kind, what };

    /// <param name="what">拷完之后，另一部自己又怎么了。都和这里的没有关系。</param>
    [Theory]
    [MemberData(nameof(CopiedKinds))]
    public async Task CopiesOfAnotherWork_AreOpenedWhateverHappensToIt(string kind, string what)
    {
        var (mine, other) = (At("歌.mp3"), Path.Combine(Disk, "更好的版本.mp3"));
        Put(Path.Combine(Disk, "别的.txt"), '别', 1);
        switch (kind)
        {
            case "better song": // 换成了另一部里音质更好的那一份
                await ImportAsync(Put(mine, '低', 100), "单曲");
                await ImportAsync(Put(other, '高', 900), "更好的单曲");
                CopyOver(other, mine);
                break;
            case "song of an album": // 同上，从整张入库的专辑里拷的，不是最大的那一首
                other = Path.Combine(Disk, "专辑", "02.mp3");
                await ImportAsync(Put(mine, '低', 100), "单曲");
                Put(other, '高', 800);
                await ImportAsync(Path.GetDirectoryName(Put(Path.Combine(Disk, "专辑", "01.mp3"), '另', 900))!, "专辑");
                CopyOver(other, mine);
                break;
            case "original of a backup": // 这里的才是原件，入库之后改过一次标签。另一部是从它拷过去的
                other = Path.Combine(Disk, "备份", "歌.mp3");
                await ImportAsync(Put(mine, '歌', 100), "歌");
                Retag(mine);
                CopyOver(mine, other);
                await ImportAsync(other, "歌（备份）");
                break;
            default: // 同一个引擎做的两个游戏，启动程序一模一样，小的那种连占了大半的运行库也一样
                mine = At("这个游戏", "Game.exe");
                other = Path.Combine(Disk, "另一个游戏", "Game.exe");
                var data = kind == "runtime of an old game" ? 100 : 5000;
                await ImportGameAsync(At("这个游戏"), ("nw.dll", 'x', 900), ("Game.exe", 'x', kind == "launcher of an updated game" ? 300 : 350), ("game.data", 'a', data));
                await ImportGameAsync(Path.GetDirectoryName(other)!, ("nw.dll", 'x', 900), ("Game.exe", 'x', 350), ("game.data", 'b', data + 50));
                if (kind != "launcher of an updated game")
                {
                    await ForgetRecordAsync(1);
                    break;
                }
                foreach (var (name, content, size) in new[] { ("Game.exe", 'x', 350), ("game.data", 'a', 5500) })
                {
                    File.Delete(At("这个游戏", name));
                    Put(At("这个游戏", name), content, size);
                }
                break;
        }
        if (what == "changed") Retag(other);
        else if (what == "deleted") File.Delete(other);
        else if (what == "silent") _storage.Hang(Disk);
        else if (what == "unplugged") Directory.Move(Disk, Disk + "-拔掉了");
        // 真的在 FAT 和 exFAT 上跑时，没有凭据说明这里的不是从那边挪过来的，只说看到了什么
        var isUnsure = (kind, what) == ("launcher of an updated game", "deleted") && !FileIdentity.IsProof(FileIdentity.Read(Folder));
        Assert.Equal(isUnsure ? (null, new Occupant("另一个游戏", IsEntryOnly: true, IsUnsure: true).Describe()) : (mine, null), await CheckEntryAsync(1));
        if (!isUnsure) return;
        await ChooseAsync(1, mine); // 用户照说明核对过，重新选一次就能打开
        Assert.Equal((mine, null), await CheckEntryAsync(1));
    }

    /// <summary>
    /// 系统说改了名，收藏和评分就要跟过去，只有这一次通知，错过了不会再来。监视期间换过内容的，凭标识和内容都认不出来了，
    /// 但是开始监视时还认得出来，监听又没有断过，就还是它。
    /// </summary>
    [Theory]
    [InlineData("original of a backup", "silent")]
    [InlineData("original of a backup", "unplugged")]
    [InlineData("album without identities", "unplugged")] // 改过其中一首的标签，再整张拷去备份
    [InlineData("album without identities", "deleted")]
    [InlineData("old game", "deleted")] // 没有记过是哪个文件，用同一个引擎做的另一个已经删掉了
    [InlineData("song without identities", "deleted")] // 换成了另一部里更好的那一份，那一部已经删掉了
    [InlineData("album replaced without identities", "deleted")]
    public async Task RenamedWork_IsFollowedEvenIfAnotherLooksTheSame(string kind, string what)
    {
        if (kind.EndsWith("without identities")) ForgetIdentities("none");
        else PretendTheyAreOld();
        var (from, to) = kind.Contains("album") || kind.StartsWith("old") ? ("原来的名字", "改过的名字") : ("原来的名字.mp3", "改过的名字.mp3");
        var (mine, other) = (At(from), Path.Combine(Disk, "备份", from));
        Put(Path.Combine(Disk, "备份", "别的.txt"), '别', 1);
        if (kind.StartsWith("album replaced"))
            foreach (var name in new[] { "01.mp3", "02.mp3" }) Put(Path.Combine(mine, name), '低', 100);
        else if (kind.StartsWith("album"))
            foreach (var (name, size) in new[] { ("01.mp3", 900), ("02.mp3", 500), ("03.mp3", 400) }) Put(Path.Combine(mine, name), '歌', size);
        else if (kind.StartsWith("old"))
            foreach (var (folder, size) in new[] { (mine, 100), (other, 200) })
                foreach (var (name, length) in new[] { ("nw.dll", 9000), ("Game.exe", 300), ("game.data", size) }) Put(Path.Combine(folder, name), 'x', length);
        else Put(mine, '低', 100);
        await ImportAsync(mine, "作品");
        if (kind.StartsWith("old")) await ForgetRecordAsync(1);
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);

        if (kind.StartsWith("album replaced"))
            foreach (var (name, size) in new[] { ("01.mp3", 900), ("02.mp3", 800) }) CopyOver(Put(Path.Combine(other, name), '高', size), Path.Combine(mine, name));
        else if (kind.StartsWith("album"))
        {
            Retag(Path.Combine(mine, "02.mp3"));
            foreach (var file in Directory.GetFiles(mine)) CopyOver(file, Path.Combine(other, Path.GetFileName(file)));
        }
        else if (kind.StartsWith("song")) CopyOver(Put(other, '高', 900), mine);
        else if (kind.StartsWith("original"))
        {
            Retag(mine);
            CopyOver(mine, other);
        }
        await ImportAsync(other, "另一部");
        if (Directory.Exists(mine)) Directory.SetLastWriteTimeUtc(mine, DateTime.UtcNow.AddHours(-1));
        await Monitor.AlignAsync(Folder, again: true, default); // 用户又扫描了一遍，监听没有断过
        if (what == "silent") _storage.Hang(Disk);
        else if (what == "unplugged") Directory.Move(Disk, Disk + "-拔掉了");
        else if (Directory.Exists(other)) DeleteFolder(other);
        else File.Delete(other);
        await RenameAsync((from, to));
        await UntilAsync(async () => (await RowsAsync()).Contains($"{to} = 作品"));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 程序没有运行时换过内容，标识和内容都认不出来了，之后才改的名。和挂载点里同名的分不清，记录留在原处，新的名字当作新放进来的，由用户核对。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)] // 登记在这里的别的都认得出来，也说明不了它
    public async Task WorkReplacedBeforeWatching_StaysWhenItIsRenamed(bool hasOthers)
    {
        ForgetIdentities("none");
        await ImportAsync(Put(At("原来的名字.mp3"), '低', 100), "作品");
        if (hasOthers) foreach (var name in new[] { "别的 1", "别的 2" }) await ImportAsync(Put(At(name + ".mp3"), '别', 200), name);
        Put(At("原来的名字.mp3"), '高', 900);
        var rows = await RowsAsync();
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        await RenameAsync(("原来的名字.mp3", "改过的名字.mp3"));
        await UntilAsync(() => QueuedNames().Contains("改过的名字.mp3"));
        Assert.Equal(rows, await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 下载好的新版是一个文件夹，自动登记了，还没有入库。用户把里面的文件剪切过来换掉旧的，那个文件夹里还剩下说明和封面。
    /// 就是登记过的那个文件，但是用户自己换上来的，照常打开。
    /// </summary>
    [Theory]
    [InlineData("歌.mp3")] // 库里的是单个文件
    [InlineData("作品")] // 库里的是文件夹，入口换成了新版的
    public async Task NewerVersionMovedOutOfItsDownloadFolder_CanStillBeOpened(string name)
    {
        var mine = Put(name == "作品" ? At(name, "歌.mp3") : At(name), '旧', 100);
        if (name == "作品") Put(At(name, "另一首.mp3"), '另', 700);
        await ImportAsync(At(name), "作品");
        if (name == "作品") await ChooseAsync(1, mine);
        var download = At("[社团] 作品 无损版");
        Put(Path.Combine(download, "歌.mp3"), '新', 900);
        Put(Path.Combine(download, "说明.txt"), '说', 1);
        await Root.GetRequiredService<UnifiedTaskService>().ExecuteTaskImmediatelyAsync(new SingleSourceIdentificationTask(Root.GetRequiredService<IServiceScopeFactory>(), download, new IdentificationOptions()));
        Assert.Equal(2, (await RowsAsync()).Length);
        File.Move(Path.Combine(download, "歌.mp3"), mine, overwrite: true);
        Assert.Equal((mine, null), await CheckEntryAsync(1));
    }

    /// <summary>
    /// 文件系统不提供标识，分不清这里的是拷过来的，还是另一部换了名字。这一部自己的已经不在了，另一部的整个都在这里、
    /// 它自己的位置上又没有了的，说一声，请用户核对。那边读不到，或者在另一块存储上的时候说不清，照常打开。
    /// </summary>
    [Theory]
    [InlineData("moved", true)] // 这一部拿走了，另一部改成了它的名字
    [InlineData("copied", false)]
    [InlineData("copied, then unplugged", false)]
    [InlineData("copied, then deleted", true)]
    [InlineData("copied from another disk, then deleted", false)]
    [InlineData("copied from another disk, then unplugged leaving a mark", false)] // 挂载点里还留着一个占位的文件，看上去像是读得到
    [InlineData("copied, then changed", false)] // 另一部还在，只是后来改过
    [InlineData("copied, then partly upgraded", false)] // 另一部里有一首换成了无损的，大了很多，其余的还在
    [InlineData("copied and retagged, then deleted", false)] // 拷过来之后改过，另一部的不全在这里
    [InlineData("copied over an old record, then deleted", false)] // 升级之前入库的，没有记过这里应该是哪个文件
    [InlineData("partly copied, then deleted", false)] // 这一部自己的大部分还在
    [InlineData("not imported", false)] // 另一部还没有入库，是用户拿来换掉这里的
    public async Task WithoutIdentities_AWorkThatIsGoneFromItsOwnPlaceIsPointedOut(string how, bool isPointedOut)
    {
        ForgetIdentities("none");
        foreach (var folder in new[] { true, false })
        {
            var shelf = how.Contains("disk") || how.EndsWith("unplugged") ? Disk : Folder;
            var (mine, other) = folder ? (At("作品"), Path.Combine(shelf, "另一部")) : (At("作品.mp3"), Path.Combine(shelf, "另一部.mp3"));
            var entry = folder ? Path.Combine(mine, "01.mp3") : mine;
            Put(Path.Combine(shelf, "别的.txt"), '别', 1);
            Put(entry, '原', 500);
            if (folder) Put(Path.Combine(mine, "02.mp3"), '原', 800);
            await ImportAsync(mine, folder ? "作品" : "作品（单曲）");
            Put(folder ? Path.Combine(other, "01.mp3") : other, '另', 600);
            if (folder) Put(Path.Combine(other, "02.mp3"), '另', 700);
            await (how == "not imported" ? StageAsync(other, "另一部") : ImportAsync(other, folder ? "另一部" : "另一部（单曲）"));
            var id = folder ? 1 : 3;
            if (folder) await ChooseAsync(id, entry);
            if (how.Contains("old record")) await ForgetRecordAsync(id);

            if (how is "moved" or "not imported") Move((mine, mine + ".拿走的"), (other, mine));
            else if (how.StartsWith("partly") && folder)
            {
                foreach (var name in new[] { "01.mp3", "02.mp3" }) CopyOver(Path.Combine(other, name), Path.Combine(mine, "另一部的", name));
                CopyOver(Path.Combine(other, "01.mp3"), entry);
            }
            else if (!how.StartsWith("partly"))
                foreach (var file in folder ? Directory.GetFiles(other) : [other]) CopyOver(file, folder ? Path.Combine(mine, Path.GetFileName(file)) : mine);
            if (how.Contains("and retagged")) Retag(entry);
            if (how.Contains("unplugged")) Directory.Move(Disk, Disk + "-拔掉了");
            if (how.EndsWith("mark")) Put(Path.Combine(Disk, ".未挂载"), '空', 1);
            else if (how.EndsWith("deleted") && folder) DeleteFolder(other);
            else if (how.EndsWith("deleted")) File.Delete(other);
            else if (how.EndsWith("changed")) Retag(folder ? Path.Combine(other, "02.mp3") : other);
            else if (how.EndsWith("upgraded") && folder) Put(Path.Combine(other, "01.mp3"), '损', 5000);
            Assert.Equal(isPointedOut ? folder ? "另一部" : "另一部（单曲）" : null, await FindOccupantAsync(id));
            if (!how.Contains("unplugged")) continue;
            if (how.EndsWith("mark")) DeleteFolder(Disk);
            Directory.Move(Disk + "-拔掉了", Disk);
        }
    }

    /// <summary>同样分不清，另一部也不是登记时的样子了，但是这一部自己的还在，照常打开。</summary>
    [Theory]
    [InlineData("album", "deleted")] // 改过其中一首的标签，再整张拷去备份
    [InlineData("album", "retagged")] // 备份里的那一首又改了一次，大小更接近最早的
    [InlineData("album", "reused")] // 放备份的地方改放了另一张专辑的备份
    [InlineData("game", "deleted")] // 更新了一版，新的运行库和另一个游戏的一模一样，占了大半
    public async Task WithoutIdentities_AWorkThatKeepsItsOwnFilesIsOpened(string kind, string what)
    {
        ForgetIdentities("none");
        var (mine, other) = (At("作品"), At("另一部"));
        Put(At("别的.txt"), '别', 1);
        foreach (var (name, size) in new[] { ("01.mp3", 900), ("02.mp3", 500), ("03.mp3", 400) }) Put(Path.Combine(mine, name), '原', size);
        await ImportAsync(mine, "作品");
        if (kind == "album")
        {
            Retag(Path.Combine(mine, "02.mp3"));
            foreach (var file in Directory.GetFiles(mine)) CopyOver(file, Path.Combine(other, Path.GetFileName(file)));
        }
        else
        {
            foreach (var (folder, content) in new[] { (mine, '新'), (other, '另') })
                foreach (var (name, shared, size) in new[] { ("01.mp3", true, 2000), ("02.mp3", false, 510), ("03.mp3", false, 410) })
                    Put(Path.Combine(folder, name), content, shared ? size : size + content % 7, shared ? null : DateTime.UtcNow);
        }
        await ImportAsync(other, "另一部");
        if (what == "retagged") Put(Path.Combine(other, "02.mp3"), '原', 501);
        else DeleteFolder(other);
        if (what == "reused")
        {
            foreach (var (name, size) in new[] { ("01.mp3", 3000), ("02.mp3", 2000) }) CopyOver(Put(At("第三部", name), '三', size), Path.Combine(other, name));
            await ImportAsync(At("第三部"), "第三部");
        }
        Assert.Null(await FindOccupantAsync(1));
    }

    /// <summary>升级之前入库的没有记过是哪个文件，但是标识说得清这里是另一部的。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OldRecordSwappedWithAnotherWork_IsRecognisedByTheIdentity(bool folder)
    {
        string Of(string name) => folder ? At(name) : At(name + ".mp3");
        foreach (var (name, size) in new[] { ("旧的", 100), ("新的", 200) })
        {
            Put(folder ? At(name, "01.mp3") : Of(name), '歌', size);
            await ImportAsync(Of(name), name);
        }
        await ForgetRecordAsync(1);
        Swap(Of("旧的"), Of("新的"));
        Assert.Equal("新的", await FindOccupantAsync(1));
        Swap(Of("旧的"), Of("新的"));
        Assert.Null(await FindOccupantAsync(1));
    }

    [Fact]
    public async Task EntrySwappedWithAGameWhoseEntryWasNeverChosen_IsNotStarted()
    {
        // 另一个游戏没有选过入口，但是记着它里面有哪些文件
        ForgetIdentities("none");
        foreach (var (game, size) in new[] { ("这个游戏", 300), ("另一个游戏", 350) })
        {
            Put(At(game, "Game.exe"), 'x', size);
            await ImportAsync(Path.GetDirectoryName(Put(At(game, "game.data"), 'x', size * 10))!, game);
        }
        await ChooseAsync(1, At("这个游戏", "Game.exe"));
        Swap(At("这个游戏", "Game.exe"), At("另一个游戏", "Game.exe"));
        Assert.Equal((null, new Occupant("另一个游戏", IsEntryOnly: true).Describe()), await CheckEntryAsync(1));
        Swap(At("这个游戏", "Game.exe"), At("另一个游戏", "Game.exe"));
        File.Copy(At("另一个游戏", "Game.exe"), At("这个游戏", "Game.exe"), overwrite: true); // 只是拷过来的
        Assert.Null((await CheckEntryAsync(1)).Problem);
    }

    private static void CopyFolder(string from, string to)
    {
        foreach (var file in Directory.GetFiles(from)) CopyOver(file, Path.Combine(to, Path.GetFileName(file)));
    }

    /// <summary>照常打开，改了名记录也跟过去。改名的可以是作品自己，也可以是它所在的文件夹。</summary>
    private async Task AssertOpenedAndFollowedAsync(int source, string title, params (string From, string To)[] renames)
    {
        Assert.Null((await CheckEntryAsync(source)).Problem);
        foreach (var (from, to) in renames)
        {
            foreach (var folder in Directory.GetDirectories(Folder, "*", SearchOption.AllDirectories))
            {
                if (OperatingSystem.IsWindows()) Directory.SetCreationTimeUtc(folder, DateTime.UtcNow.AddHours(-1)); // FAT 上分辨是不是刚放上去的，只能看它
                Directory.SetLastWriteTimeUtc(folder, DateTime.UtcNow.AddHours(-1));
            }
            await RenameAndFollowAsync(At(from.Split('/')), At(to.Split('/')));
            Assert.Contains((await RowsAsync()), row => row.StartsWith(to) && row.EndsWith($" = {title}"));
        }
    }

    /// <summary>出了新版，把旧版移进“旧版”文件夹里留着，新版放在原来的位置上。登记的那一个在旁边，但是没有和谁换过名字。</summary>
    [Theory]
    [InlineData("作品", "")]
    [InlineData("歌.mp3", "")]
    [InlineData("作品", "none")]
    [InlineData("歌.mp3", "none")]
    public async Task NewVersionInPlaceOfTheOldOneKeptElsewhere_IsOpened(string name, string changed)
    {
        Mount(changed);
        string FileOf(string folder) => name == "作品" ? At(folder, name, "01.mp3") : At(folder, name);
        Put(FileOf("社团甲"), 'a', 500);
        await ImportAsync(At("社团甲", name), "作品");
        Put(At("旧版", "别的", "01.mp3"), 'x', 5000);
        await StageAsync(At("旧版"), "旧版");
        Directory.Move(At("社团甲", name), At("旧版", name));
        Put(FileOf("社团甲"), 'b', 900);
        await AssertOpenedAndFollowedAsync(1, "作品", ($"社团甲/{name}", $"社团甲/新版的{name}"), ("社团甲", "社团 甲"));
    }

    /// <summary>拷了一份去备份之后，自己换了格式。备份没有动过，也没有单独登记。</summary>
    [Theory]
    [InlineData("")]
    [InlineData("none")]
    public async Task AlbumConvertedAfterABackup_IsOpened(string changed)
    {
        Mount(changed);
        foreach (var (name, size) in new[] { ("01.mp3", 900), ("02.mp3", 700) }) Put(At("音乐", "专辑", name), 'a', size);
        await ImportAsync(At("音乐", "专辑"), "专辑");
        CopyFolder(At("音乐", "专辑"), At("备份", "专辑"));
        Put(At("备份", "别的", "01.mp3"), 'x', 5000);
        await StageAsync(At("备份"), "备份");
        foreach (var name in new[] { "01", "02" })
        {
            Put(At("音乐", "专辑", name + ".flac"), 'f', 4000 + name[1]);
            File.Delete(At("音乐", "专辑", name + ".mp3"));
        }
        await AssertOpenedAndFollowedAsync(1, "专辑", ("音乐/专辑", "音乐/专辑 [FLAC]"), ("音乐", "我的音乐"));
    }

    /// <summary>喜欢的两首拷到了“精选”，其中一首在那里登记过，后来换成了无损的。原来的另一首改过标签，和“精选”没有关系。</summary>
    [Fact]
    public async Task WithoutIdentities_SongRetaggedAfterCopyingToFavourites_IsOpened()
    {
        Mount("none");
        foreach (var (name, size) in new[] { ("01.mp3", 900), ("02.mp3", 700), ("03.mp3", 5000) }) Put(At("专辑", name), 'a', size);
        await ImportAsync(At("专辑", "01.mp3"), "单曲");
        foreach (var name in new[] { "01.mp3", "02.mp3" }) CopyOver(At("专辑", name), At("精选", name));
        await ImportAsync(At("精选", "02.mp3"), "精选里的");
        Put(At("精选", "02.mp3"), '损', 9000);
        Retag(At("专辑", "01.mp3"));
        await AssertOpenedAndFollowedAsync(1, "单曲", ("专辑", "专辑 2024"));
    }

    /// <summary>两首差不多大的歌都重新处理过，大小碰巧更接近对方登记时的。都没有动过名字。</summary>
    [Fact]
    public async Task WithoutIdentities_TwoWorksBothEdited_AreNotTakenForEachOther()
    {
        Mount("none");
        foreach (var (name, size) in new[] { ("甲", 1000), ("乙", 1040) }) await ImportAsync(Put(At(name + ".mp3"), 'a', size), name);
        Put(At("甲.mp3"), 'b', 1036, DateTime.UtcNow.AddHours(-1));
        Put(At("乙.mp3"), 'b', 1004, DateTime.UtcNow.AddHours(-1));
        Assert.Equal((null, null), (await FindOccupantAsync(1), await FindOccupantAsync(2)));
        await AssertOpenedAndFollowedAsync(1, "甲", ("甲.mp3", "丙.mp3"));
    }

    /// <summary>升级之前入库的，从来没有动过。拷了一份出来，新入库的那一份改过，和它没有关系。</summary>
    [Theory]
    [InlineData("作品", "")]
    [InlineData("作品", "none")]
    [InlineData("歌.mp3", "none")]
    public async Task OldWorkWhoseCopyWasChanged_IsOpened(string name, string changed)
    {
        Mount(changed);
        string FileOf(string prefix) => name == "作品" ? At(prefix + name, "01.mp3") : At(prefix + name);
        Put(FileOf(""), 'a', 500);
        await ImportAsync(At(name), "原来的");
        await ForgetRecordAsync(1);
        CopyOver(FileOf(""), FileOf("拷出来的"));
        await ImportAsync(At("拷出来的" + name), "拷出来的");
        File.Delete(FileOf("拷出来的"));
        Put(FileOf("拷出来的"), 'c', 5000);
        await AssertOpenedAndFollowedAsync(1, "原来的", (name, "改过名的" + name));
    }

    /// <summary>换成了从另一部拷来的更好的一份，另一部后来又升级过一次。</summary>
    [Theory]
    [InlineData("作品", "")]
    [InlineData("作品", "none")]
    [InlineData("歌.mp3", "none")]
    public async Task CopyOfAWorkThatWasUpgradedLater_IsOpened(string name, string changed)
    {
        Mount(changed);
        string FileOf(string prefix) => name == "作品" ? At(prefix + name, "01.mp3") : At(prefix + name);
        await ImportAsync(name == "作品" ? Path.GetDirectoryName(Put(FileOf(""), 'l', 300))! : Put(FileOf(""), 'l', 300), "作品");
        await ImportAsync(name == "作品" ? Path.GetDirectoryName(Put(FileOf("另一部"), 'h', 900))! : Put(FileOf("另一部"), 'h', 900), "另一部");
        CopyOver(FileOf("另一部"), FileOf(""));
        File.Delete(FileOf("另一部"));
        Put(FileOf("另一部"), 'z', 4000);
        await AssertOpenedAndFollowedAsync(1, "作品", (name, "更好的" + name));
    }

    /// <summary>另一部里本来就有两份：单曲原来是低音质的那份拷出来的，后来换成了高音质的；游戏把汉化版的启动程序改成了默认的名字，它的备份没有动过。</summary>
    [Theory]
    [InlineData("song", "")]
    [InlineData("song", "none")]
    [InlineData("launcher", "")]
    [InlineData("launcher", "none")]
    public async Task ReplacedByAnotherFileTheOtherWorkAlsoHas_IsOpened(string kind, string changed)
    {
        Mount(changed);
        var (first, second) = kind == "song" ? ("歌.mp3", "歌 (高音质).mp3") : ("Game.exe", "Game_chs.exe");
        Put(At("作品", kind == "song" ? "别的.mp3" : "game.data"), 'd', 5000);
        Put(At("作品", first), 'a', 300);
        Put(At("作品", second), 'b', 900);
        if (kind == "song")
        {
            CopyOver(At("作品", first), At("歌.mp3"));
            await ImportAsync(At("歌.mp3"), "单曲");
            await ImportAsync(At("作品"), "专辑");
            CopyOver(At("作品", second), At("歌.mp3"));
            await AssertOpenedAndFollowedAsync(1, "单曲", ("歌.mp3", "歌 320k.mp3"));
            return;
        }
        await ImportAsync(At("作品"), "游戏");
        await ChooseAsync(1, At("作品", first));
        CopyFolder(At("作品"), At("作品 备份"));
        await ImportAsync(At("作品 备份"), "游戏 备份");
        Move((At("作品", first), At("作品", "Game_jp.exe")), (At("作品", second), At("作品", first)));
        await AssertOpenedAndFollowedAsync(1, "游戏", ("作品", "作品 v2"));
    }

    /// <summary>两个游戏用同一个引擎，引擎占了大半。这个更新之后，用的正好是另一个登记时的那一版，另一个后来也更新了引擎。</summary>
    [Theory]
    [InlineData("none")]
    [InlineData("creation time")]
    public async Task GameUpdatedToTheEngineAnotherOneUsed_IsOpened(string changed)
    {
        Mount(changed);
        void Install(string game, char engine, int data)
        {
            foreach (var (name, content, size) in new[] { ("nw.dll", engine, 1000 * engine), ("Game.exe", engine, 100 * engine), ("game.data", game[0], data) })
            {
                File.Delete(At(game, name));
                Put(At(game, name), content, size);
            }
        }
        foreach (var (game, engine) in new[] { ("这个游戏", '1'), ("另一个游戏", '2') })
        {
            Directory.CreateDirectory(At(game));
            Install(game, engine, 3000 * engine);
            await ImportAsync(At(game), game);
        }
        Install("这个游戏", '2', 160000);
        Install("另一个游戏", '3', 170000);
        Mount(changed, again: true);
        await AssertOpenedAndFollowedAsync(1, "这个游戏", ("这个游戏", "这个游戏 v2"));
    }

    /// <summary>
    /// 平常会做的一串操作：登记、拷一份、换成另一部的一份、改标签、换新版、删掉。从来没有把两部登记过的换过名字，最后剩下的都要照常打开，改了名也都要跟过去。
    /// 这些是随机操作时找出来的，每一串都曾经被说成是换过名字。
    /// </summary>
    /// <param name="changed">标识会怎么变，见 <see cref="RenameFixture.Mount"/>。</param>
    /// <param name="steps">
    /// 名字带扩展名的是单个文件，不然是一张有四首歌的专辑，add 后面带着数字的是用那一个引擎做的游戏，引擎占了一大半。
    /// copy 之后就登记，duplicate 的没有登记。forget 是当作 0.3.0 之前入库的。
    /// </param>
    [Theory]
    [InlineData("none", "add 甲, retag 甲, copy 甲 乙, delete 乙 04, retag 乙")] // 删掉一首之后，和哪一边比都差那么多
    [InlineData("none", "add 甲, retag 甲 01, copy 甲 乙, retag 乙 01")] // 最大的那一首两边都改过
    [InlineData("none", "add 甲, retag 甲, copy 甲 乙, forget 乙, retag 乙")] // 备份只知道一共多大，两边都只差一点
    [InlineData("none", "add 甲, retag 甲 03, copy 甲 乙, forget 乙, retag 乙 03")] // 原来的那一部现在正好和备份登记的一样大
    [InlineData("", "add 甲 1, add 乙 1, forget 甲, replace 乙 甲, delete 甲 03")] // 用同一个引擎的，里面有一大半一样
    [InlineData("none", "add 甲, copy 甲 乙, forget 甲, forget 乙, upgrade 甲 03")] // 备份正好和原来登记的一样大
    [InlineData("none", "add 丙, add 甲, replace 甲 丙, copy 丙 乙, remove 乙")] // 一样的有好几份，删掉了多余的
    [InlineData("none", "add 丙, add 甲, replace 甲 丙, retag 丙, copy 丙 乙, upgrade 乙")]
    [InlineData("reused place", "add 甲, upgrade 甲, copy 甲 乙, remove 乙")]
    [InlineData("none", "add 乙 1, add 丙 1, retag 乙 03, copy 乙 甲, replace 甲 丙")] // 用同一个引擎的
    [InlineData("none", "add 甲 1, add 乙 2, add 丙 1, replace 甲 乙, replace 乙 丙")]
    [InlineData("none", "add 甲 1, add 乙 2, add 丙 1, replace 甲 乙, replace 乙 丙, retag 丙")]
    [InlineData("reused name", "add 架子/A, add 架子/B, duplicate 架子/A 备份/A, copy 架子/B 备份/B, remount, upgrade 架子/A, upgrade 备份/B")] // 备份的架子里名字都一样
    [InlineData("none", "add 架子/A, add 架子/C, duplicate 架子/A 备份/A, add 备份/B, duplicate 备份/B 架子/B, upgrade 架子/A, upgrade 备份/B")]
    [InlineData("none", "add 架子/A.mp3, add 架子/B.mp3, duplicate 架子/A.mp3 备份/A.mp3, copy 架子/B.mp3 备份/B.mp3, retag 架子/B.mp3, retag 备份/B.mp3, upgrade 架子/A.mp3")]
    [InlineData("none", "add 甲, extend 甲, copy 甲 乙, shrink 乙")] // 登记之后又加了很多才拷的，备份只留了一首
    public async Task EverydayOperations_NeverLookLikeASwap(string changed, string steps)
    {
        Mount(changed);
        var works = new List<string>();
        string PathOf(string name) => At(name.Split('/'));
        string[] FilesOf(string name, string? only = null) => File.Exists(PathOf(name)) ? [PathOf(name)] : Directory.GetFiles(PathOf(name)).Where(file => only == null || Path.GetFileName(file).StartsWith(only)).ToArray();
        void Copy(string from, string to)
        {
            if (Directory.Exists(PathOf(to))) DeleteFolder(PathOf(to));
            if (Directory.Exists(PathOf(from))) CopyFolder(PathOf(from), PathOf(to));
            else CopyOver(PathOf(from), PathOf(to));
        }
        async Task RegisterAsync(string name)
        {
            await ImportAsync(PathOf(name), name);
            works.Add(name);
        }
        foreach (var step in steps.Split(", ").Select(step => step.Split(' ')))
        {
            var (name, more) = (step.ElementAtOrDefault(1) ?? "", step.ElementAtOrDefault(2));
            var size = 5000 + 1300 * works.Count;
            switch (step[0])
            {
                case "add":
                    if (name.EndsWith(".mp3")) Put(PathOf(name), (char)('a' + works.Count), size);
                    else for (var i = 1; i <= 4; i++) Put(Path.Combine(PathOf(name), $"0{i}" + (more == null ? ".mp3" : ".data")), (char)('a' + works.Count), size / i / (more == null ? 1 : 10));
                    if (more != null) Put(Path.Combine(PathOf(name), "nw.dll"), more[0], 8000 + more[0], DateTime.UtcNow.AddYears(-3).Date);
                    await RegisterAsync(name);
                    break;
                case "copy": Copy(name, more!); await RegisterAsync(more!); break;
                case "duplicate": Copy(name, more!); break;
                case "replace": Copy(more!, name); break;
                case "retag": foreach (var file in FilesOf(name, more)) Retag(file); break;
                case "upgrade": foreach (var file in FilesOf(name, more)) Put(file, 'z', (int)new FileInfo(file).Length * 3, DateTime.UtcNow.AddHours(-2)); break;
                case "delete": File.Delete(FilesOf(name, more).Single()); break;
                case "extend": for (var i = 5; i <= 8; i++) Put(Path.Combine(PathOf(name), $"0{i}.mp3"), (char)('0' + i), 1500 * i); break;
                case "shrink": foreach (var file in FilesOf(name).Where(file => !file.EndsWith("01.mp3"))) File.Delete(file); break;
                case "remove": DeleteFolder(PathOf(name)); works[works.IndexOf(name)] = ""; break;
                case "forget": await ForgetRecordAsync(works.IndexOf(name) + 1); break;
                default: Mount(changed, again: true); break;
            }
        }
        for (var i = 0; i < works.Count; i++) if (works[i].Length > 0) Assert.Equal((works[i], null), (works[i], await Use<SourceService>().RunAsync(s => s.FindOccupantAsync(i + 1))));
        for (var i = 0; i < works.Count; i++)
            if (works[i].Length > 0) await AssertOpenedAndFollowedAsync(i + 1, works[i], (works[i], Path.GetDirectoryName(works[i]) + (works[i].Contains('/') ? "/" : "") + "改过名的" + Path.GetFileName(works[i])));
    }

    /// <summary>拷过来的一份说不清是不是另一部换了地方，但是另一部自己的标识没有变，还在原来的位置上，只是内容换成了更好的版本。</summary>
    [Fact]
    public async Task CopyOfAWorkThatWasUpgradedInPlace_IsOpened()
    {
        var (mine, other) = (At("作品.mp3"), At("另一部.mp3"));
        await ImportAsync(Put(mine, '原', 500), "作品");
        await ImportAsync(Put(other, '另', 600), "另一部");
        var identity = FileIdentity.Read(other)!;
        CopyOver(other, mine);
        using (var file = File.Open(other, FileMode.Open)) file.SetLength(9000);
        _storage.Alter = (path, found) => path == mine ? found with { Identity = OperatingSystem.IsLinux() ? Shift(identity, TimeSpan.Zero, "f" + identity.Split(':')[2]) : null } : found;
        Assert.Null(await FindOccupantAsync(1));
    }

    /// <summary>三个游戏的启动程序轮换了，只有第一个选过入口。别的没有选过，但是记着里面有哪些文件。</summary>
    [Fact]
    public async Task EntryRotatedWithGamesWhoseEntriesWereNeverChosen_IsNotStarted()
    {
        string[] names = ["甲", "乙", "丙"];
        for (var i = 0; i < 3; i++)
        {
            Put(At(names[i], "Game.exe"), 'x', 300 + i);
            await ImportAsync(Path.GetDirectoryName(Put(At(names[i], "game.data"), 'x', 1000 * (i + 1)))!, names[i]);
        }
        string Of(int i) => At(names[i], "Game.exe");
        await ChooseAsync(1, Of(0));
        Move((Of(0), At("临时")), (Of(1), Of(0)), (Of(2), Of(1)), (At("临时"), Of(2)));
        Assert.Equal((null, new Occupant("乙", IsEntryOnly: true).Describe()), await CheckEntryAsync(1));
    }

    /// <summary>专辑没有整张登记，只登记了里面的一首。备份整张登记过，和专辑都在、都读得到。之后各自改过，都和对方没有关系。</summary>
    [Theory]
    [InlineData("deleted", true)]
    [InlineData("deleted", false)] // 备份是自动登记的，还没有入库
    [InlineData("retagged", true)]
    [InlineData("upgraded", true)] // 只有这一首的还是原来的，其余的都换成了无损的
    [InlineData("upgraded", true, "none")]
    [InlineData("long, upgraded", true)] // 专辑超过十首，备份的记录里没有最短的这一首
    [InlineData("long, upgraded", true, "none")]
    public async Task SongWhoseAlbumHasABackup_CanBeOpenedAfterBothChanged(string change, bool isImported, string changed = "")
    {
        Mount(changed);
        foreach (var (name, size) in new[] { ("01.mp3", 300), ("02.mp3", 900), ("03.mp3", 500) }) Put(At("专辑", name), 'a', size);
        for (var i = 4; change.StartsWith("long") && i <= 12; i++) Put(At("专辑", $"{i:00}.mp3"), 'a', 600 + i);
        var (song, backup) = (At("专辑", "01.mp3"), Path.Combine(Disk, "专辑"));
        await ImportAsync(song, "单曲");
        foreach (var file in Directory.GetFiles(At("专辑"))) CopyOver(file, Path.Combine(backup, Path.GetFileName(file)));
        await (isImported ? ImportAsync(backup, "专辑（备份）") : StageAsync(backup, "专辑（备份）"));
        Retag(song);
        if (change == "deleted") File.Delete(Path.Combine(backup, "03.mp3"));
        else if (change == "retagged") Retag(Path.Combine(backup, "03.mp3"));
        else foreach (var file in Directory.GetFiles(backup).Where(file => !file.EndsWith("01.mp3"))) Put(file, '损', 9000);
        Assert.Equal((song, null), await CheckEntryAsync(1));
    }

    /// <summary>两张专辑互换了名字，文件系统不提供标识。E 没有整张登记，只登记了里面的一首，要从它所在的文件夹才看得出来。</summary>
    [Theory]
    [InlineData("20.mp3", true)]
    [InlineData("01.mp3", true)] // F 里最短的一首，记录里只有最大的那几首，单看它看不出来是 F 的
    [InlineData("01.mp3", false)] // F 还没有入库
    [InlineData("特典.mp3", false)] // F 里没有这一首
    [InlineData("Disc 1/01.mp3", true)] // 隔着一级
    public async Task SongInAnUnregisteredAlbum_IsNotMistakenAfterASwap(string song, bool isImported)
    {
        ForgetIdentities("none");
        var disc = Path.GetDirectoryName(song)!;
        for (var i = 1; i <= 20; i++)
            foreach (var (album, content, size) in new[] { ("E", 'e', 1000 + i), ("F", 'f', 2000 + i) }) Put(At(album, disc, $"{i:00}.mp3"), content, size);
        Put(At("E", "特典.mp3"), 'e', 1000);
        await ImportAsync(At("E", Path.Combine(song.Split('/'))), "E 里的单曲");
        await (isImported ? ImportAsync(At("F"), "专辑 F") : StageAsync(At("F"), "专辑 F"));
        Swap(At("E"), At("F"));
        Assert.Equal(isImported ? "专辑 F" : "F", await FindOccupantAsync(1));
        Swap(At("E"), At("F"));
        Assert.Null(await FindOccupantAsync(1));
    }

    [Theory]
    [InlineData("folders", "")]
    [InlineData("folders", "none")]
    [InlineData("entries", "")]
    [InlineData("entries", "none")]
    [InlineData("files", "none")]
    [InlineData("albums", "none")] // 里面单独登记过的
    [InlineData("folders", "creation time")]
    [InlineData("entries", "creation time")]
    [InlineData("files", "creation time")]
    public async Task ThreeRotated_AreAllRecognised(string kind, string changed)
    {
        // 甲的位置上是乙的，乙的位置上是丙的，丙的位置上才是甲的。运行库一模一样，占了大半
        Mount(changed);
        string[] names = ["甲", "乙", "丙"];
        foreach (var (name, i) in names.Select((name, i) => (name, i + 1)))
        {
            if (kind is "files" or "albums")
            {
                Put(kind == "files" ? At(name + ".mp3") : At(name, "01.mp3"), '歌', 100 * i);
                await ImportAsync(kind == "files" ? At(name + ".mp3") : At(name, "01.mp3"), name);
            }
            else await ImportGameAsync(At(name), ("Player.dll", 'x', 9000), ("Game.exe", 'x', 100 + i), ("game.data", 'x', 1000 * i));
        }
        string Of(string name) => kind switch { "folders" or "albums" => At(name), "entries" => At(name, "Game.exe"), _ => At(name + ".mp3") };
        Move((Of("甲"), Of("甲") + "临时"), (Of("乙"), Of("甲")), (Of("丙"), Of("乙")), (Of("甲") + "临时", Of("丙")));
        Mount(changed, again: true);
        var occupants = new List<Occupant?>();
        for (var i = 1; i <= 3; i++) occupants.Add(await Use<SourceService>().RunAsync(s => s.FindOccupantAsync(i)));
        Assert.Equal(new[] { "乙", "丙", "甲" }.Select(name => new Occupant(name, IsEntryOnly: kind == "entries")), occupants);
    }

    /// <summary>
    /// 没有监视的时候，甲的文件夹改了名，又和乙互换了启动程序，再照新的名字识别一次，记录跟了过去。里面的启动程序是乙的，不能就此记成甲选的是它，打开之前照样要拦下来。没有换过的照常打开，换回来了、用户自己改选过的也是。
    /// </summary>
    /// <param name="what">identical 是两个的启动程序一模一样，只有标识分得清。</param>
    [Theory]
    [InlineData("swapped")]
    [InlineData("swapped, identical")]
    [InlineData("swapped back")]
    [InlineData("chosen again")]
    [InlineData("")]
    public async Task GameFollowedToItsNewName_StillKnowsWhichLauncherWasChosen(string what)
    {
        if (!FileIdentity.IsProof(FileIdentity.Read(Folder))) return;
        foreach (var (id, game, size) in new[] { (1, "甲", 300), (2, "乙", 350) })
        {
            Put(At(game, "Game.exe"), 'x', what.EndsWith("identical") ? 300 : size);
            File.SetLastWriteTimeUtc(At(game, "Game.exe"), new DateTime(2026, 1, what.EndsWith("identical") ? 1 : id, 0, 0, 0, DateTimeKind.Utc));
            Put(At(game, "game.data"), 'x', size * 10);
            await IdentifyAsync(At(game), game, id);
            await ChooseAsync(id, At(game, "Game.exe"));
        }
        MoveFolder(At("甲"), At("丙"));
        if (what != "") Swap(At("丙", "Game.exe"), At("乙", "Game.exe"));
        await IdentifyAsync(At("丙"), "甲", 1);
        Assert.Equal(["丙 = 甲", "乙 = 乙"], await RowsAsync());
        if (what != "") Assert.Equal((null, new Occupant("乙", IsEntryOnly: true).Describe()), await CheckEntryAsync(1));
        if (what == "swapped back") Swap(At("丙", "Game.exe"), At("乙", "Game.exe"));
        if (what == "chosen again") await ChooseAsync(1, At("丙", "game.data"));
        if (!what.StartsWith("swapped") || what == "swapped back") Assert.Equal((At("丙", what == "chosen again" ? "game.data" : "Game.exe"), null), await CheckEntryAsync(1));

        Task<int> IdentifyAsync(string path, string title, int work) => Use<FilesService>().RunAsync(async s =>
        {
            var draft = (await s.BeginManualAddAsync(path)).CreateDraft(title, TopCategory.Audio);
            draft.Preview.Links = [new Uri($"https://example.com/work/{work}")];
            return await s.CommitAsync(draft);
        });
    }

    /// <summary>
    /// 用同一个引擎的两个游戏，启动程序一模一样。FAT 上的编号是目录项的位置，挪开又挪回来，两边的标识可能正好对调，内容没有变的不能只听标识的。
    /// 没有变过的也不用去看别的游戏，库里用同一个引擎的可能有几百个。
    /// </summary>
    [Theory]
    [InlineData("win:1:1:5f", "win:1:2:5f", false)] // FAT、exFAT
    [InlineData("win:1:a0010000:5f", "win:1:b0010000:5f", true)] // NTFS 的说得准
    [InlineData("linux:1:a:5f000000:1", "linux:1:b:5f000001:1", true)]
    public async Task SameEngine_IsOnlyToldApartByIdentitiesThatProveIt(string mine, string its, bool isSwapped)
    {
        string[] entries = [At("甲", "Game.exe"), At("乙", "Game.exe")];
        void Give(params string[] identities) => _storage.Alter = (path, found) => found with { Identity = Array.IndexOf(entries, path) is >= 0 and var i ? identities[i] : null };
        Give(mine, its);
        foreach (var (game, size) in new[] { ("甲", 3000), ("乙", 3500) }) await ImportGameAsync(At(game), ("Game.exe", 'x', 300), ("game.data", 'x', size));
        var seen = new HashSet<string>();
        _storage.Failing = path =>
        {
            lock (seen) seen.Add(path);
            return null;
        };
        Assert.Null((await CheckEntryAsync(1)).Problem);
        if (mine.StartsWith("linux")) Give(mine.Replace(":1:a:", ":1:c:"), its.Replace(":1:b:", ":1:d:")); // 没有固定编号的网络盘重新挂载过
        Assert.Null((await CheckEntryAsync(1)).Problem);
        lock (seen) Assert.DoesNotContain(entries[1], seen);
        Give(its, mine);
        Assert.Equal((isSwapped, isSwapped), ((await CheckEntryAsync(1)).Problem != null, (await CheckEntryAsync(2)).Problem != null));
    }

    /// <summary>把乙的启动程序拿来换掉了甲的。乙的文件夹还在、启动程序却没有了，可能是互换到一半，要请用户看一下。整个都删掉了的，就是用户自己换的。</summary>
    [Fact]
    public async Task WithoutIdentities_LauncherTakenFromAGameDeletedSince_IsOpened()
    {
        Root.GetRequiredService<Config>().Source.WatchFolders.Add(Folder); // 看得出是删掉了，不是存储没有接上
        Mount("none");
        foreach (var (game, size) in new[] { ("甲", 300), ("乙", 350) }) await ImportGameAsync(At(game), ("Game.exe", 'x', size), ("game.data", 'x', size * 10));
        CopyOver(At("乙", "Game.exe"), At("甲", "Game.exe"));
        Assert.Null((await CheckEntryAsync(1)).Problem);
        File.Delete(At("乙", "Game.exe"));
        Assert.Equal(new Occupant("乙", IsEntryOnly: true, IsUnsure: true).Describe(), (await CheckEntryAsync(1)).Problem);
        DeleteFolder(At("乙"));
        Assert.Null((await CheckEntryAsync(1)).Problem);
    }

    /// <summary>另一个游戏的启动程序一会儿在这里，一会儿又不在。每次看的时候都不一样，最后一次看到的没有核对过，不能打开。</summary>
    [Fact]
    public async Task EntryThatComesAndGoes_IsNotOpened()
    {
        foreach (var (game, size) in new[] { ("甲", 300), ("乙", 350) }) await ImportGameAsync(At(game), ("Game.exe", 'x', size), ("game.data", 'x', size * 10));
        var (entry, away) = (At("甲", "Game.exe"), At("乙的"));
        File.Delete(entry);
        File.Move(At("乙", "Game.exe"), away);
        var states = new Queue<bool>([false, true, true, false, true]); // 中间那次是核对的时候看的
        _storage.Failing = path =>
        {
            if (path != entry || !states.TryDequeue(out var isHere) || isHere == File.Exists(entry)) return null;
            if (isHere) File.Move(away, entry); else File.Move(entry, away);
            return null;
        };
        var (opened, problem) = await CheckEntryAsync(1);
        Assert.Null(opened);
        Assert.NotNull(problem);
        Assert.True(File.Exists(entry));
    }

    /// <summary>
    /// 换成了另一个，大小和修改时间碰巧都一样，内容这时又读不了（没有权限，或者别的程序占着）。没有标识可以比的看不出换过没有，要说出来，不能照常打开。标识能证明就是它的不受影响。
    /// </summary>
    [Theory]
    [InlineData("none", true)]
    [InlineData("none", false)]
    [InlineData("", false)]
    public async Task EntryWhoseContentCannotBeRead_IsOnlyOpenedIfItIsProven(string changed, bool isReplaced)
    {
        Mount(changed);
        var (entry, isProven) = (At("甲", "Game.exe"), changed == "" && FileIdentity.IsProof(FileIdentity.Read(Folder)));
        await ImportGameAsync(At("甲"), ("Game.exe", 'x', 300), ("game.data", 'x', 3000));
        if (isReplaced) Put(entry, 'y', 300);
        using (new FileStream(entry, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var (opened, problem) = await CheckEntryAsync(1);
            Assert.Equal(isProven ? entry : null, opened);
            if (isProven) Assert.Null(problem); else Assert.StartsWith("读不了入口文件的内容", problem);
        }
        if (!isReplaced) Assert.Equal((entry, null), await CheckEntryAsync(1));
    }

    /// <summary>每一集都差不多大，没有标识。删掉了第一集，第二集改成了它的名字。和第二集登记的一点不差，不是第一集改过标签。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithoutIdentities_AnotherEpisodeOfAboutTheSameSize_IsNotTakenForAnEditedOne(bool isFolder)
    {
        Mount("none");
        string Of(string name) => isFolder ? At(name) : At(name + ".mp3");
        foreach (var (name, size) in new[] { ("第1话", 1000), ("第2话", 1010), ("第3话", 2500) })
        {
            Put(isFolder ? At(name, "正片.mp3") : Of(name), name[1], size);
            await ImportAsync(Of(name), name);
        }
        if (isFolder) DeleteFolder(Of("第1话")); else File.Delete(Of("第1话"));
        Directory.Move(Of("第2话"), Of("第1话"));
        Assert.Equal("第2话", await FindOccupantAsync(1));
    }

    /// <summary>还在下载、录制的，大小和修改时间一直在变。标识说明始终是那个文件，或者每次看都比上次大，照常打开。换上来的只会变一次。</summary>
    [Theory]
    [InlineData("")]
    [InlineData("none")]
    [InlineData("reused name")] // Samba、FAT、exFAT，标识说不准
    public async Task EntryThatIsStillBeingWritten_CanBeOpened(string changed)
    {
        Mount(changed);
        var path = Put(At("录像.mp4"), 'x', 1000);
        await ImportAsync(path, "录像");
        await using var writing = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        _storage.Failing = at =>
        {
            if (at == path) { writing.Write(new byte[100]); writing.Flush(); }
            return null;
        };
        Assert.Equal((path, null), await CheckEntryAsync(1));
    }
}
