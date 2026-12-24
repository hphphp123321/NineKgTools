using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Identification;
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
        foreach (var folder in new[] { Disk, Disk + "-拔掉了" }) if (Directory.Exists(folder)) Directory.Delete(folder, true);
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
    [InlineData("win:1:10:5f", "win:1:11:5f", false)] // FAT 和 exFAT 改名之后编号会变
    [InlineData("win:1:10:5f", "win:1:11:60", true)]
    [InlineData("linux:1:10:5f000000:1", null, false)]
    public void Identity_TellsCopiesApart(string recorded, string? now, bool copied) =>
        Assert.Equal(copied, FileIdentity.IsCopy(recorded, now));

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
        Assert.Equal((mine, null), await CheckEntryAsync(1));
    }

    /// <summary>系统说改了名，收藏和评分就要跟过去。只有这一次通知，错过了不会再来。</summary>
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
        {
            foreach (var name in new[] { "01.mp3", "02.mp3" }) Put(Path.Combine(mine, name), '低', 100);
            await ImportAsync(mine, "作品");
            foreach (var (name, size) in new[] { ("01.mp3", 900), ("02.mp3", 800) }) CopyOver(Put(Path.Combine(other, name), '高', size), Path.Combine(mine, name));
        }
        else if (kind.StartsWith("album"))
        {
            foreach (var (name, size) in new[] { ("01.mp3", 900), ("02.mp3", 500), ("03.mp3", 400) }) Put(Path.Combine(mine, name), '歌', size);
            await ImportAsync(mine, "作品");
            Retag(Path.Combine(mine, "02.mp3"));
            foreach (var file in Directory.GetFiles(mine)) CopyOver(file, Path.Combine(other, Path.GetFileName(file)));
        }
        else if (kind.StartsWith("old"))
        {
            foreach (var (folder, size) in new[] { (mine, 100), (other, 200) })
                foreach (var (name, length) in new[] { ("nw.dll", 9000), ("Game.exe", 300), ("game.data", size) }) Put(Path.Combine(folder, name), 'x', length);
            await ImportAsync(mine, "作品");
            await ForgetRecordAsync(1);
        }
        else if (kind.StartsWith("song"))
        {
            await ImportAsync(Put(mine, '低', 100), "作品");
            CopyOver(Put(other, '高', 900), mine);
        }
        else
        {
            await ImportAsync(Put(mine, '歌', 100), "作品");
            Retag(mine);
            CopyOver(mine, other);
        }
        await ImportAsync(other, "另一部");
        if (Directory.Exists(mine)) Directory.SetLastWriteTimeUtc(mine, DateTime.UtcNow.AddHours(-1));
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        if (what == "silent") _storage.Hang(Disk);
        else if (what == "unplugged") Directory.Move(Disk, Disk + "-拔掉了");
        else if (Directory.Exists(other)) Directory.Delete(other, true);
        else File.Delete(other);
        await RenameAsync((from, to));
        await UntilAsync(async () => (await RowsAsync()).Contains($"{to} = 作品"));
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
            else if (how.EndsWith("deleted") && folder) Directory.Delete(other, true);
            else if (how.EndsWith("deleted")) File.Delete(other);
            else if (how.EndsWith("changed")) Retag(folder ? Path.Combine(other, "02.mp3") : other);
            else if (how.EndsWith("upgraded") && folder) Put(Path.Combine(other, "01.mp3"), '损', 5000);
            Assert.Equal(isPointedOut ? folder ? "另一部" : "另一部（单曲）" : null, await FindOccupantAsync(id));
            if (!how.Contains("unplugged")) continue;
            if (how.EndsWith("mark")) Directory.Delete(Disk, true);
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
        else Directory.Delete(other, true);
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
    public async Task SongWhoseAlbumHasABackup_CanBeOpenedAfterBothChanged(string change, bool isImported)
    {
        foreach (var (name, size) in new[] { ("01.mp3", 300), ("02.mp3", 900), ("03.mp3", 500) }) Put(At("专辑", name), 'a', size);
        var (song, backup) = (At("专辑", "01.mp3"), Path.Combine(Disk, "专辑"));
        await ImportAsync(song, "单曲");
        foreach (var file in Directory.GetFiles(At("专辑"))) CopyOver(file, Path.Combine(backup, Path.GetFileName(file)));
        await (isImported ? ImportAsync(backup, "专辑（备份）") : StageAsync(backup, "专辑（备份）"));
        Retag(song);
        if (change == "deleted") File.Delete(Path.Combine(backup, "03.mp3"));
        else if (change == "retagged") Retag(Path.Combine(backup, "03.mp3"));
        else foreach (var name in new[] { "02.mp3", "03.mp3" }) Put(Path.Combine(backup, name), '损', 9000);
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
}
