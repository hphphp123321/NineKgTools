using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Source;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>
/// 作品换过名字，之后又各自改过内容、重新挂载过。打开哪一部都要说得出来，照说明把名字改回来之后，记录都要在原来的名字上。
/// 程序开着时正常地互换，记录照旧跟过去。只是拷贝的见 <see cref="FileOwnerTests"/>。
/// </summary>
public sealed class SwappedWorkTests() : RenameFixture(patience: IsMac ? 3 : 1)
{
    private static readonly DateTime Released = DateTime.UtcNow.AddDays(-400);
    private static readonly string[] Names = ["甲", "乙", "丙"];

    private static string Put(string path, int size)
    {
        File.SetLastWriteTimeUtc(Write(path, new string('x', size)), Released.AddMinutes(size));
        return path;
    }

    /// <summary>改名时动的是哪一个。</summary>
    private string UnitOf(string kind, string name) => At(kind == "file" ? name + ".mp3" : name);

    /// <summary>登记的是哪一个。song 是没有整张登记，只登记了里面的一首。</summary>
    private string SourceOf(string kind, string name) => kind == "song" ? At(name, "02.mp3") : UnitOf(kind, name);

    private async Task ImportAsync(string kind, int count)
    {
        for (var i = 0; i < count; i++)
        {
            var (name, size) = (Names[i], 1000 * (i + 1));
            if (kind == "file") Put(UnitOf(kind, name), size);
            else if (kind == "game") foreach (var (file, length) in new[] { ("Player.dll", 9000), ("game.data", size), ("Game.exe", 300 + i) }) Put(At(name, file), length);
            else foreach (var number in new[] { 1, 2, 3 }) Put(At(name, $"0{number}.mp3"), size - 100 * number);
            await ImportAsync(SourceOf(kind, name), name);
        }
        Put(At("别的.txt"), 1);
        MakeOld();
    }

    /// <summary>文件夹里最近都没有放进、拿走过东西。</summary>
    private void MakeOld()
    {
        foreach (var name in Names) if (Directory.Exists(At(name))) Directory.SetLastWriteTimeUtc(At(name), DateTime.UtcNow.AddHours(-1));
    }

    private async Task ChangeAsync(string change, string kind, int i)
    {
        var unit = UnitOf(kind, Names[i]);
        if (change == "old record") await ForgetRecordAsync(i + 1);
        else if (change == "retagged") foreach (var file in kind == "file" ? [unit] : Directory.GetFiles(unit)) Retag(file);
        else if (change == "updated") foreach (var file in new[] { "game.data", "Game.exe" }) Retag(Path.Combine(unit, file)); // 运行库没有变
        else if (change == "grown") foreach (var number in new[] { 4, 5, 6, 7 }) Put(Path.Combine(unit, $"0{number}.mp3"), 5000 * (i + 1) + 100 * number); // 只有开头几集时就入库了，之后每周加一集
        else if (change == "shrunk") foreach (var number in new[] { 1, 3 }) File.Delete(Path.Combine(unit, $"0{number}.mp3")); // 听完的删了
        MakeOld();
    }

    /// <param name="titles">甲、乙的位置上依次登记着谁。</param>
    private string[] RowsOf(string kind, params string[] titles) =>
        titles.Select((title, i) => $"{Path.GetRelativePath(Folder, SourceOf(kind, Names[i])).Replace('\\', '/')} = {title}").Order().ToArray();

    public static IEnumerable<object[]> Swaps() =>
        from kind in new[] { "file", "folder", "song" }
        from changed in Mounts
        from change in new[] { "nothing", "retagged", "old record", "grown", "shrunk" }
        where kind == "folder" || change is not ("grown" or "shrunk")
        select new object[] { kind, changed, change };

    /// <param name="changed">重新挂载之后标识里什么变了，见 <see cref="RenameFixture.Mount"/>。</param>
    /// <param name="change">甲入库之后，互换之前又怎么了。</param>
    [Theory]
    [MemberData(nameof(Swaps))]
    public async Task SwappedWorks_AreExplainedAndCanBeRenamedBack(string kind, string changed, string change)
    {
        Mount(changed);
        await ImportAsync(kind, 2);
        await ChangeAsync(change, kind, 0);
        var (first, second, away) = (UnitOf(kind, "甲"), UnitOf(kind, "乙"), At("临时" + (kind == "file" ? ".mp3" : "")));
        Mount(changed, again: true);
        foreach (var (one, other, isQuick) in new[] { (first, second, false), (second, first, false), (second, first, true) }) // 改回来时先动哪一个，三步改得快不快
        {
            Swap(first, second);
            Assert.Equal((null, new Occupant("乙").Describe()), await CheckEntryAsync(1));
            // 甲改过的，乙的位置上的和甲登记的不一样了，但是大小差不多，乙的那些又在甲的位置上。文件夹的标识没有变的，里面改过也认得出来。
            // 升级之前入库的甲没有记过是哪些文件，但是知道一共多大。真的在 FAT 和 exFAT 上跑时标识可能变也可能不变，没有变、登记的又一个不少的也认得出来
            var (occupant, isProof) = (await Use<SourceService>().RunAsync(s => s.FindOccupantAsync(2)), FileIdentity.IsProof(FileIdentity.Read(Folder)));
            var isKnown = change == "nothing" || (kind, changed) == ("folder", "") && change != "old record" && (isProof || change == "grown" && occupant?.Place == null);
            Assert.Equal(isKnown ? new Occupant("甲") : new Occupant("甲", Place: SourceOf(kind, "甲")), occupant);

            await RenameAsync(isQuick, (one, away), (other, one), (away, other));
            Assert.Equal(RowsOf(kind, "甲", "乙"), await RowsAsync());
            Assert.Equal((null, null), (await FindOccupantAsync(1), await FindOccupantAsync(2)));
        }
    }

    /// <summary>两部都是只有第一集时就入库了，之后各自加了很多集，现在比登记的大得多。</summary>
    [Theory]
    [InlineData("none")]
    [InlineData("creation time")]
    public async Task SeriesThatBothGrew_AreExplainedAndCanBeRenamedBack(string changed)
    {
        Mount(changed);
        await ImportAsync("folder", 3);
        foreach (var i in new[] { 0, 1 }) await ChangeAsync("grown", "folder", i);
        Assert.Equal((null, null), (await FindOccupantAsync(1), await FindOccupantAsync(2)));
        Mount(changed, again: true);
        Swap(At("甲"), At("乙"));
        MakeOld();
        Assert.Equal(("乙", "甲"), (await FindOccupantAsync(1), await FindOccupantAsync(2)));
        await RenameAsync(isQuick: false, (At("乙"), At("临时")), (At("甲"), At("乙")), (At("临时"), At("甲")));
        Assert.Equal(RowsOf("folder", "甲", "乙", "丙"), await RowsAsync());
        Assert.Equal((null, null), (await FindOccupantAsync(1), await FindOccupantAsync(2)));
    }

    /// <summary>三部差不多大的轮换过名字，内容都没有变。大小只差一点的不都是自己改过的，也可能是另一部的。</summary>
    [Theory]
    [InlineData("file")]
    [InlineData("folder")]
    public async Task RotatedWorksOfAboutTheSameSize_AreExplainedAndCanBeRenamedBack(string kind)
    {
        Mount("none");
        for (var i = 0; i < 3; i++)
        {
            var scale = 1 + 0.04 * i;
            if (kind == "file") Put(UnitOf(kind, Names[i]), (int)(1000 * scale));
            else foreach (var number in new[] { 1, 2, 3 }) Put(At(Names[i], $"0{number}.mp3"), (int)((1000 - 100 * number) * scale));
            await ImportAsync(UnitOf(kind, Names[i]), Names[i]);
        }
        MakeOld();
        var (units, away) = (Names.Select(name => UnitOf(kind, name)).ToArray(), At("临时" + (kind == "file" ? ".mp3" : "")));
        Move((units[0], away), (units[1], units[0]), (units[2], units[1]), (away, units[2]));
        Assert.Equal(("乙", "丙", "甲"), (await FindOccupantAsync(1), await FindOccupantAsync(2), await FindOccupantAsync(3)));
        await RenameAsync(isQuick: false, (units[2], away), (units[1], units[2]), (units[0], units[1]), (away, units[0]));
        Assert.Equal(RowsOf(kind, "甲", "乙", "丙"), await RowsAsync());
    }

    /// <summary>两部差不多大，甲又改过标签。乙的位置上放着的像谁，要看和哪一个更接近。</summary>
    [Theory]
    [InlineData("file")]
    [InlineData("folder")]
    public async Task SwappedWorksOfAboutTheSameSize_AreToldApart(string kind)
    {
        Mount("none");
        foreach (var (name, scale) in new[] { ("甲", 1), ("乙", 1.04) })
        {
            if (kind == "file") Put(UnitOf(kind, name), (int)(1000 * scale));
            else foreach (var number in new[] { 1, 2, 3 }) Put(At(name, $"0{number}.mp3"), (int)((1000 - 100 * number) * scale));
            await ImportAsync(UnitOf(kind, name), name);
        }
        await ChangeAsync("retagged", kind, 0);
        Swap(UnitOf(kind, "甲"), UnitOf(kind, "乙"));
        Assert.Equal(("乙", "甲"), (await FindOccupantAsync(1), await FindOccupantAsync(2)));
    }

    /// <param name="isQuick">几步都做完了，才处理第一条通知。不然每一步都等记录跟完。</param>
    private async Task RenameAsync(bool isQuick, params (string From, string To)[] steps)
    {
        if (!isQuick)
        {
            foreach (var (from, to) in steps) await RenameAndFollowAsync(from, to);
            return;
        }
        var renamings = new List<Renaming>();
        foreach (var (from, to) in steps)
        {
            Directory.Move(from, to);
            foreach (var earlier in renamings) earlier.Note(from, to);
            renamings.Add(new Renaming(from, to));
        }
        foreach (var renaming in renamings) await Use<SourceService>().RunAsync(s => s.MoveAsync(renaming.OldPath, renaming.NewPath, default, renaming.LookNow()));
    }

    /// <summary>记录都是对的，程序开着时互换。系统说改了名，收藏和评分就要跟过去。</summary>
    [Theory]
    [InlineData("folder", "none", "retagged", true)]
    [InlineData("folder", "none", "retagged", false)]
    [InlineData("folder", "none", "old record", true)]
    [InlineData("song", "none", "retagged", true)]
    [InlineData("file", "none", "old record", false)]
    [InlineData("file", "", "retagged", false)]
    [InlineData("game", "", "old record", true)] // 两个游戏用同一个引擎，运行库占了大半。没有记过的那个改成了另一个原来的名字，不能说它就是另一个
    [InlineData("game", "none", "old record", true)]
    [InlineData("game", "none", "old record", false)]
    public async Task WorksSwappedWhileRunning_KeepTheirRecords(string kind, string changed, string change, bool isQuick)
    {
        Mount(changed);
        await ImportAsync(kind, 2);
        await ChangeAsync(change, kind, 0);
        var (first, second, away) = (UnitOf(kind, "甲"), UnitOf(kind, "乙"), At("临时" + (kind == "file" ? ".mp3" : "")));
        await RenameAsync(isQuick, (first, away), (second, first), (away, second));
        Assert.Equal(RowsOf(kind, "乙", "甲"), await RowsAsync());
    }

    /// <summary>
    /// 按年份放着作品的文件夹，里面有两部换过名字，还没有改回来。这时整个文件夹改了名，里面的记录都要跟过去：换没换过都在里面，不跟的话就全找不到了。
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("none")]
    [InlineData("creation time")]
    public async Task ShelfRenamedAfterASwapInside_KeepsAllTheRecords(string changed)
    {
        Mount(changed);
        foreach (var (name, size) in new[] { ("甲", 1000), ("乙", 2000) })
        {
            foreach (var number in new[] { 1, 2 }) Put(At("2024", name, $"0{number}.mp3"), size - 100 * number);
            await ImportAsync(At("2024", name), name);
        }
        Swap(At("2024", "甲"), At("2024", "乙"));
        Directory.SetLastWriteTimeUtc(At("2024"), DateTime.UtcNow.AddHours(-1));
        Mount(changed, again: true);
        Assert.Equal("乙", await FindOccupantAsync(1));
        await RenameAndFollowAsync(At("2024"), At("2024 年"));
        Assert.Equal(new[] { "2024 年/甲 = 甲", "2024 年/乙 = 乙" }.Order(), await RowsAsync());
        Assert.Equal(("乙", "甲"), (await FindOccupantAsync(1), await FindOccupantAsync(2)));
    }

    /// <summary>里面只有一部和外面的换过名字，别的是升级之前入库的，认不出来。改了名的就是这个文件夹，都要跟过去。</summary>
    [Fact]
    public async Task ShelfRenamedAfterOneInsideWasSwapped_KeepsAllTheRecords()
    {
        Mount("");
        foreach (var (name, size) in new[] { ("2024/一", 1000), ("2024/二", 2000), ("2024/三", 3000), ("外面的", 4000) })
            await ImportAsync(Put(At(name + ".mp3"), size), name);
        foreach (var old in new[] { 2, 3 }) await ForgetRecordAsync(old);
        Swap(At("2024", "一.mp3"), At("外面的.mp3"));
        Directory.SetLastWriteTimeUtc(At("2024"), DateTime.UtcNow.AddHours(-1));
        await RenameAndFollowAsync(At("2024"), At("2024 年"));
        Assert.Equal(new[] { "2024 年/一.mp3 = 2024/一", "2024 年/二.mp3 = 2024/二", "2024 年/三.mp3 = 2024/三", "外面的.mp3 = 外面的" }.Order(), await RowsAsync());
        Assert.Equal("外面的", await FindOccupantAsync(1));
    }

    /// <summary>两张专辑都没有整张登记，各自登记的不是同一首。照说明改回来，一步一步改，或者三步一口气改完。</summary>
    [Theory]
    [InlineData("", "nothing")]
    [InlineData("none", "nothing")]
    [InlineData("none", "retagged")]
    [InlineData("creation time", "retagged")]
    public async Task DifferentSongsInSwappedAlbums_AreExplainedAndCanBeRenamedBack(string changed, string change)
    {
        Mount(changed);
        foreach (var (album, size) in new[] { ("甲", 1000), ("乙", 2000) })
        {
            foreach (var number in new[] { 1, 2, 3 }) Put(At(album, $"0{number}.mp3"), size - 100 * number);
            await ImportAsync(At(album, album == "甲" ? "01.mp3" : "03.mp3"), album);
        }
        await ChangeAsync(change, "song", 0);
        Mount(changed, again: true);
        foreach (var (one, other, isQuick) in new[] { ("甲", "乙", false), ("乙", "甲", false), ("乙", "甲", true) })
        {
            Swap(At("甲"), At("乙"));
            MakeOld();
            Assert.Equal((new Occupant("乙", Place: At("乙", "01.mp3")), new Occupant("甲", Place: At("甲", "03.mp3"))),
                (await Use<SourceService>().RunAsync(s => s.FindOccupantAsync(1)), await Use<SourceService>().RunAsync(s => s.FindOccupantAsync(2))));
            await RenameAsync(isQuick, (At(one), At("临时")), (At(other), At(one)), (At("临时"), At(other)));
            Assert.Equal(new[] { "甲/01.mp3 = 甲", "乙/03.mp3 = 乙" }.Order(), await RowsAsync());
            Assert.Equal((null, null), (await FindOccupantAsync(1), await FindOccupantAsync(2)));
        }
    }

    /// <summary>甲是没有整张登记的专辑里的一首，乙是整张登记的。换过名字之后照说明改回来，三步改得很快。</summary>
    [Theory]
    [InlineData("nothing")]
    [InlineData("retagged")]
    public async Task SongAndAlbumRenamedBackAtOnce_KeepTheirRecords(string change)
    {
        Mount("none");
        foreach (var (name, size) in new[] { ("甲", 1000), ("乙", 2000) })
        {
            foreach (var number in new[] { 1, 2, 3 }) Put(At(name, $"0{number}.mp3"), size - 100 * number);
            await ImportAsync(name == "甲" ? At(name, "02.mp3") : At(name), name);
        }
        await ChangeAsync(change, "song", 0);
        Swap(At("甲"), At("乙"));
        Assert.Equal(("乙", "甲"), (await FindOccupantAsync(1), await FindOccupantAsync(2)));
        await RenameAsync(isQuick: true, (At("甲"), At("临时")), (At("乙"), At("甲")), (At("临时"), At("乙")));
        Assert.Equal(new[] { "甲/02.mp3 = 甲", "乙 = 乙" }.Order(), await RowsAsync());
        Assert.Equal((null, null), (await FindOccupantAsync(1), await FindOccupantAsync(2)));
    }

    /// <summary>两个游戏用同一个引擎，最大的都是一模一样的运行库。</summary>
    [Theory]
    [InlineData("", "old record")]
    [InlineData("none", "old record")] // 没有标识，打开乙时只看得出运行库没有变。改回来的时候不能只看它
    [InlineData("none", "updated")]
    public async Task GamesWithTheSameRuntime_AreExplainedAndCanBeRenamedBack(string changed, string change)
    {
        Mount(changed);
        await ImportAsync("game", 2);
        await ChangeAsync(change, "game", 0);
        Swap(At("甲"), At("乙"));
        Assert.Equal((null, new Occupant("乙").Describe()), await CheckEntryAsync(1));
        var isProof = changed.Length == 0 && FileIdentity.IsProof(FileIdentity.Read(Folder));
        Assert.Equal(isProof ? new Occupant("甲", Place: At("甲")).Describe() : null, (await CheckEntryAsync(2)).Problem);
        await RenameAsync(isQuick: false, (At("乙"), At("临时")), (At("甲"), At("乙")), (At("临时"), At("甲")));
        Assert.Equal(RowsOf("game", "甲", "乙"), await RowsAsync());
        Assert.Equal((null, null), (await FindOccupantAsync(1), await FindOccupantAsync(2)));
    }

    /// <summary>删掉了第一部，后面的依次往前改了名。最后一部自己的位置空着，中间的放着后一部的。</summary>
    [Theory]
    [InlineData("file", "none", "丙")]
    [InlineData("folder", "none", "丙")]
    [InlineData("folder", "creation time", "丙")]
    [InlineData("song", "none", "丙")]
    [InlineData("game", "none", null)] // 运行库占了大半，丙又已经没有了，说不清是不是丙
    public async Task WorksRenumberedAfterDeletingTheFirst_AreAllExplained(string kind, string changed, string? second)
    {
        Mount(changed);
        await ImportAsync(kind, 3);
        await ChangeAsync("retagged", kind, 0);
        if (kind == "file") File.Delete(UnitOf(kind, "甲"));
        else DeleteFolder(UnitOf(kind, "甲"));
        Move((UnitOf(kind, "乙"), UnitOf(kind, "甲")), (UnitOf(kind, "丙"), UnitOf(kind, "乙")));
        Mount(changed, again: true);
        Assert.Equal(("乙", second), (await FindOccupantAsync(1), await FindOccupantAsync(2)));
    }

    /// <summary>甲没有整张登记，只登记了里面的一首。甲删掉了，后面两张整张登记的依次往前改了名。</summary>
    [Theory]
    [InlineData("none")]
    [InlineData("creation time")]
    public async Task SongWhoseAlbumNameWasTakenByTheNextOne_IsExplained(string changed)
    {
        Mount(changed);
        foreach (var (name, size) in new[] { ("甲", 1000), ("乙", 2000), ("丙", 3000) })
        {
            foreach (var number in new[] { 1, 2, 3 }) Put(At(name, $"0{number}.mp3"), size - 100 * number);
            await ImportAsync(name == "甲" ? At(name, "02.mp3") : At(name), name);
        }
        DeleteFolder(At("甲"));
        Move((At("乙"), At("甲")), (At("丙"), At("乙")));
        Mount(changed, again: true);
        Assert.Equal(("乙", "丙"), (await FindOccupantAsync(1), await FindOccupantAsync(2)));
    }

    /// <summary>轮换之后，其中一部又只改过一点，放着的就不完全和登记的一样了。</summary>
    [Fact]
    public async Task RotatedWorkThatWasPartlyChanged_IsStillRecognised()
    {
        Mount("none");
        await ImportAsync("folder", 3);
        Retag(At("乙", "03.mp3"));
        Move((At("甲"), At("临时")), (At("乙"), At("甲")), (At("丙"), At("乙")), (At("临时"), At("丙")));
        Assert.Equal(("乙", "丙", "甲"), (await FindOccupantAsync(1), await FindOccupantAsync(2), await FindOccupantAsync(3)));
    }

    /// <summary>两个文件夹互换过名字，都没有整张登记，只各自登记了里面的一首。用户照说明把文件夹的名字改了回来，监视正常地开着。</summary>
    [Theory]
    [InlineData(true)] // 三步改得很快
    [InlineData(false)]
    public async Task FoldersRenamedBackAsTheExplanationAsks_KeepTheSongsRegisteredInside(bool isQuick)
    {
        Mount("none");
        await ImportAsync("song", 2);
        Swap(At("甲"), At("乙"));
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        Assert.Equal((null, new Occupant("乙").Describe()), await CheckEntryAsync(1));
        foreach (var (from, to) in new[] { ("甲", "临时"), ("乙", "甲"), ("临时", "乙") })
        {
            await RenameAsync((from, to));
            if (!isQuick) await UntilAsync(async () => (await FindBeingRenamedAsync()).Count == 0);
        }
        await UntilAsync(async () => (await FindBeingRenamedAsync()).Count == 0);
        await Task.Delay(IsMac ? 7000 : 2000);
        Assert.Equal(RowsOf("song", "甲", "乙"), await RowsAsync());
        Assert.Equal((null, null), (await FindOccupantAsync(1), await FindOccupantAsync(2)));
        await Monitor.StopAsync(Folder);
    }
}
