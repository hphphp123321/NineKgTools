using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Source;
using NineKgTools.Core.Services.Tasks;
using NineKgTools.Core.Services.Tasks.IdentificationTasks;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>没有在监听的时候改的名，系统不会再通知。之后要自己把记录对到现在的位置上，对不准的留在原处。</summary>
public sealed class UnnoticedRenameTests() : RenameFixture(patience: IsMac ? 3 : 1)
{
    [Theory]
    [InlineData("outage")] // 监视期间存储断开，在另一台电脑上换的
    [InlineData("restart")] // 程序没有运行的时候换的
    [InlineData("partly noticed")] // 刚开始换，存储就断开了，只收到了第一次改名
    public async Task FoldersSwappedWhileNotListening_KeepTheirOwnWorks(string when)
    {
        foreach (var name in new[] { "E", "F" })
        {
            Write(At(name, "01.mp3"), $"{name} 里的");
            await ImportAsync(At(name), $"专辑 {name}");
            if (name == "E") await ImportAsync(At(name, "01.mp3"), "E 里的单曲");
            else await StageAsync(At(name, "01.mp3"), "F 里待确认的"); // 改选过的候选也要留着
        }
        Write(At("E", "02.mp3"), "只有 E 里有");
        await ImportAsync(At("E", "02.mp3"), "E 里的另一首");
        await ChooseAsync(1, At("E", "02.mp3"));
        var links = await LinksAsync();
        (string, string)[] names = [(At("E"), At("临时")), (At("F"), At("E")), (At("临时"), At("F"))];
        if (when != "restart")
        {
            Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
            await Monitor.AlignAsync(Folder, again: false, default);
            _storage.Hang(Folder);
            if (when == "partly noticed") Move(names[0]);
            await UntilAsync(() => Monitor.GetStatus(Folder)!.IsRecovering);
            await Task.Delay(500); // 监听器已经释放
        }
        Move(when == "partly noticed" ? names[1..] : names);
        if (when == "restart") await StartUpAsync();
        else _storage.Recover();
        string[] rows = ["F = 专辑 E", "F/01.mp3 = E 里的单曲", "F/02.mp3 = E 里的另一首", "E = 专辑 F", "E/01.mp3 = F 里待确认的"];
        await UntilRowsAsync(rows);
        Assert.Equal(links.Select(link => link.Contains(" E/") ? link.Replace(" E/", " F/") : link.Replace(" F/", " E/")).Order(), await LinksAsync());

        // 再补扫、再扫描都不会又换回去
        await UntilAsync(() => !Monitor.GetStatus(Folder)!.IsRecovering);
        await Monitor.ReconcileAsync(Folder);
        await Monitor.AlignAsync(Folder, again: true, default);
        Assert.Equal(rows.Order(), await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    [Fact]
    public async Task ExitBeforeTheRetry_IsMadeUpForAtTheNextStart()
    {
        // 收到了通知，但是存储没有答复，等着再看的时候程序退出了。通知不会再来，下次启动时要自己对上
        foreach (var name in new[] { "E", "F" }) await ImportAsync(Write(At(name, "01.mp3"), $"{name} 里的"), $"{name} 里的单曲");
        Assert.True(await Monitor.StartAsync(Folder, "watch", null));
        await Monitor.AlignAsync(Folder, again: false, default);
        _storage.Hang(Folder);
        await RenameAsync(("E", "临时"), ("F", "E"), ("临时", "F"));
        await Task.Delay(IsMac ? 7000 : 2500); // 第一次看已经超时
        await Monitor.StopAsync(Folder);
        Assert.Equal(["E/01.mp3 = E 里的单曲", "F/01.mp3 = F 里的单曲"], await RowsAsync());
        _storage.Recover();
        await StartUpAsync();
        await UntilRowsAsync("E/01.mp3 = F 里的单曲", "F/01.mp3 = E 里的单曲");
        await Monitor.StopAsync(Folder);
    }

    [Theory]
    [InlineData("chain", "B = 作品 A", "C = 作品 B")] // A 用了 B 的名字，B 换成了没有登记过的名字
    [InlineData("renamed", "B = 作品 B", "C = 作品 A")]
    [InlineData("renamed, cover added", "B = 作品 B", "C = 作品 A")]
    [InlineData("renamed, replaced inside", "A = 作品 A", "B = 作品 B")] // 文件夹还是那一个，里面的全换了，说不清还是不是这部作品
    [InlineData("new album under the old name", "B = 作品 B", "C = 作品 A")] // 旧的一张改了名，原来的名字给了新的一张
    [InlineData("moved away", "A = 作品 A", "B = 作品 B")] // A 的内容拿走了，B 换成了 A 的名字：没有地方可去，都留在原处
    [InlineData("no identities", "A = 作品 A", "B = 作品 B")] // 文件系统不提供标识，认不准
    public async Task RenamesFoundLater_OnlyMoveWhatIsRecognised(string kind, params string[] expected)
    {
        if (kind == "no identities") _storage.Alter = (_, found) => found with { Identity = null };
        foreach (var name in new[] { "A", "B" })
        {
            Write(At(name, "01.mp3"), $"{name} 里的");
            await ImportAsync(At(name), $"作品 {name}");
        }
        if (kind == "chain") Move((At("B"), At("C")), (At("A"), At("B")));
        else if (kind == "moved away") Move((At("A"), Folder + "-拿走的"), (At("B"), At("A")));
        else if (kind == "no identities") Move((At("A"), At("临时")), (At("B"), At("A")), (At("临时"), At("B")));
        else Move((At("A"), At("C")));
        if (kind.StartsWith("new")) Write(At("A", "01.mp3"), "新的一张");
        if (kind.EndsWith("cover added")) Write(At("C", "cover.jpg"), "封面");
        if (kind.EndsWith("replaced inside"))
        {
            File.Move(At("C", "01.mp3"), At("拿走的.mp3"));
            Write(At("C", "另一首.mp3"), "完全不同的另一张专辑");
        }
        await Use<UnnoticedRenames>().RunAsync(s => s.FollowAsync(Folder, _ => false, default));
        Assert.Equal(expected, await RowsAsync());

        // 没能对过来的，打开的时候说得出这个位置上现在是谁
        var occupant = kind is "moved away" or "no identities" ? "作品 B" : null;
        Assert.Equal(occupant, await FindOccupantAsync(1));
        if (Directory.Exists(Folder + "-拿走的")) Directory.Delete(Folder + "-拿走的", true);
    }

    [Theory]
    [InlineData("backup", "作品.mp3 = 作品", "另一首.mp3 = 另一首")] // 改标签的软件把原文件改名留作备份，再把写好的改成原来的名字
    [InlineData("swapped", "作品.mp3 = 另一首", "另一首.mp3 = 作品")]
    [InlineData("two names", "作品.mp3 = 作品", "另一首.mp3 = 另一首")] // 同一个文件有两个名字（硬链接），认不准是哪一个
    public async Task SingleFiles_StayWhenTheirNameWasGivenToANewFile(string kind, params string[] expected)
    {
        var (path, other, away) = (Write(At("作品.mp3"), "原来的"), Write(At("另一首.mp3"), "另一首歌"), At("作品.mp3.old"));
        await ImportAsync(path, "作品");
        await ImportAsync(other, "另一首");
        File.Move(path, away);
        if (kind == "backup") Write(path, "改过标签的");
        else File.Move(other, path);
        if (kind == "swapped") File.Move(away, other);
        if (kind == "two names")
        {
            var (second, identity) = (Write(At("第二个名字.mp3"), "原来的"), FileIdentity.Read(away));
            _storage.Alter = (at, found) => at == second ? found with { Identity = identity } : found;
        }
        await Use<UnnoticedRenames>().RunAsync(s => s.FollowAsync(Folder, _ => false, default));
        Assert.Equal(expected.Order(), await RowsAsync());
    }

    [Fact]
    public async Task SwapWhileTheFolderCannotBeWatched_IsFollowedByTheScan()
    {
        // 系统的监听数量用完了（容器和 NAS 上常见），或者存储刚刚接上、监视还没有发现，这时没有通知，记录要靠扫描来对
        foreach (var name in new[] { "E", "F" }) await ImportAsync(Path.GetDirectoryName(Write(At(name, "01.mp3"), $"{name} 里的"))!, $"专辑 {name}");
        Move((At("E"), At("临时")), (At("F"), At("E")), (At("临时"), At("F")));
        _storage.Alter = (at, found) => at == Folder ? throw new IOException("The configured user limit (128) on the number of inotify instances has been reached") : found;
        await StartUpAsync();
        Assert.Contains("inotify", Monitor.GetStatus(Folder)!.Problem);
        var (tasks, metadata) = (Root.GetRequiredService<UnifiedTaskService>(), Root.GetRequiredService<TaskMetadataStore>());
        await tasks.ExecuteParentTaskAsync(Assert.Single(metadata.GetActiveTaskIds()), null);
        Assert.Equal(["E = 专辑 F", "F = 专辑 E"], await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    [Theory]
    [InlineData("number", false)] // 移动硬盘和有的网络盘没有固定的文件编号，重新挂载之后会变
    [InlineData("number", true)]
    [InlineData("creation time", false)] // Samba 没有真正的创建时间，播放一次、往文件夹里放张封面就变了
    [InlineData("creation time", true)]
    [InlineData("none", false)] // 完全不提供
    [InlineData("none", true)]
    public async Task SwapThatCannotBeFollowed_IsExplainedBeforeOpening(string changed, bool folder)
    {
        string[] names = folder ? ["A", "B"] : ["A.mp3", "B.mp3"];
        foreach (var name in names)
        {
            Write(folder ? At(name, "01.mp3") : At(name), new string('歌', name[0]));
            await ImportAsync(At(name), $"作品 {name[0]}");
        }
        Swap(At(names[0]), At(names[1]));
        ForgetIdentities(changed);
        await Use<UnnoticedRenames>().RunAsync(s => s.FollowAsync(Folder, _ => false, default));
        Assert.Equal([$"{names[0]} = 作品 A", $"{names[1]} = 作品 B"], await RowsAsync());
        Assert.Equal("作品 B", await FindOccupantAsync(1));
    }

    [Theory]
    [InlineData("none", "F 里的单曲", "01.mp3")] // 里面的也各自入了库
    [InlineData("number", "F 里的单曲", "01.mp3")]
    [InlineData("none", "专辑 F", "01.mp3")] // 只有 E 里的入了库，是 F 的一首歌
    [InlineData("none", "专辑 F", "歌词.txt")] // 只有从上级文件夹才看得出来
    [InlineData("number", "专辑 F", "歌词.txt")]
    public async Task WorksInsideSwappedFolders_AreExplainedBeforeOpeningToo(string changed, string owner, string name)
    {
        foreach (var album in new[] { "E", "F" })
        {
            Write(At(album, "01.mp3"), new string('歌', album[0]));
            Write(At(album, "02.mp3"), new string('歌', album[0] * 2));
            Write(At(album, "歌词.txt"), new string('词', album[0]));
            await ImportAsync(At(album), $"专辑 {album}");
        }
        await ImportAsync(At("E", name), "E 里的单曲");
        if (owner == "F 里的单曲") await ImportAsync(At("F", name), owner);
        Swap(At("E"), At("F"));
        ForgetIdentities(changed);
        await Use<UnnoticedRenames>().RunAsync(s => s.FollowAsync(Folder, _ => false, default));
        Assert.Equal(("专辑 F", owner), (await FindOccupantAsync(1), await FindOccupantAsync(3)));
        Assert.Equal((null, $"{new Occupant(owner, IsEntryOnly: false).Describe()}"), await CheckEntryAsync(3));

        Swap(At("E"), At("F")); // 改回来
        Assert.Equal((null, null), (await FindOccupantAsync(1), await FindOccupantAsync(3)));
        Assert.Equal((At("E", name), null), await CheckEntryAsync(3));
    }

    [Fact]
    public async Task FoldersWithTheSameNameInsideSwappedShelves_AreExplainedBeforeOpening()
    {
        // 换过的是按年份整理的架子，它们没有登记过。里面的名字一样，只和同一个文件夹里的比是看不出来的
        ForgetIdentities("none");
        foreach (var year in new[] { "2023", "2024" })
        {
            Write(At(year, "Disc 1", "01.mp3"), $"{year} 年的".PadRight(year[3]));
            await ImportAsync(At(year, "Disc 1"), $"{year} 年的专辑");
        }
        Swap(At("2023"), At("2024"));
        Assert.Equal(("2024 年的专辑", "2023 年的专辑"), (await FindOccupantAsync(1), await FindOccupantAsync(2)));
    }

    [Theory]
    [InlineData("")] // 标识都没有变，文件夹还是自己的
    [InlineData("number")]
    [InlineData("none")]
    public async Task EntriesSwappedBetweenTwoGames_AreNotStartedForEachOther(string changed)
    {
        var (first, second) = (At("游戏 A", "start.exe"), At("游戏 B", "start.exe"));
        foreach (var (id, game) in new[] { (1, "游戏 A"), (2, "游戏 B") })
        {
            Write(At(game, "game.data"), new string('x', game[^1] * 10));
            await ImportAsync(Path.GetDirectoryName(Write(At(game, "start.exe"), game.PadRight(game[^1])))!, game);
            await ChooseAsync(id, At(game, "start.exe"));
        }
        ForgetIdentities(changed);
        async Task AssertAsync(Occupant? one, Occupant? other) =>
            Assert.Equal((one, other), (await Use<SourceService>().RunAsync(s => s.FindOccupantAsync(1)), await Use<SourceService>().RunAsync(s => s.FindOccupantAsync(2))));
        await AssertAsync(null, null);

        Swap(first, second);
        await AssertAsync(new("游戏 B", IsEntryOnly: true), new("游戏 A", IsEntryOnly: true));
        Assert.Equal((null, new Occupant("游戏 B", IsEntryOnly: true).Describe()), await CheckEntryAsync(1));
        Swap(first, second); // 换回来
        await AssertAsync(null, null);
        Assert.Equal((first, null), await CheckEntryAsync(1));

        // 自己换上新版，或者从另一部拷一个过来，都照常打开
        File.Delete(first);
        Write(first, "新版的启动程序");
        await AssertAsync(null, null);
        File.Copy(second, first, overwrite: true);
        await AssertAsync(null, null);

        // 从另一部移过来的，说一声。确实要用它，重新选一次就行。同一个引擎的启动程序常常一模一样，认不准的不拦
        File.Move(second, first, overwrite: true);
        await AssertAsync(changed == "" ? new("游戏 B", IsEntryOnly: true) : null, null);
        await ChooseAsync(1, first);
        await AssertAsync(null, null);
    }

    /// <summary>几部的启动程序一样大，修改时间也一样，内容不同。大小和时间说明不了什么，标识说得清的要听它的。</summary>
    /// <param name="changed">标识后来怎么变了，变了的说不清，照常打开。</param>
    [Theory]
    [InlineData("")]
    [InlineData("number")]
    [InlineData("none")]
    public async Task EntriesOfTheSameSizeAndTime_AreToldApartByTheirIdentities(string changed)
    {
        var time = DateTime.UtcNow.AddDays(-1);
        string[] games = ["游戏 A", "游戏 B", "游戏 C"];
        var entries = games.Select(game => At(game, "start.exe")).ToArray();
        void Install(int game, string content)
        {
            File.Delete(entries[game]);
            File.SetLastWriteTimeUtc(Write(entries[game], content), time);
        }
        for (var i = 0; i < games.Length; i++)
        {
            Write(At(games[i], "game.data"), new string('x', 100 * (i + 1)));
            Install(i, $"启动程序 {i}");
            await ImportAsync(At(games[i]), games[i]);
            await ChooseAsync(i + 1, entries[i]);
        }
        ForgetIdentities(changed);
        async Task AssertAsync(params string?[] owners)
        {
            for (var i = 0; i < owners.Length; i++)
            {
                var owner = changed == "" && owners[i] is { } title ? new Occupant(title, IsEntryOnly: true) : null;
                Assert.Equal(owner == null ? (entries[i], null) : (null, owner.Describe()), await CheckEntryAsync(i + 1));
            }
        }
        await AssertAsync(null, null, null);

        Swap(entries[0], entries[1]);
        await AssertAsync("游戏 B", "游戏 A", null);
        Swap(entries[0], entries[1]); // 换回来
        await AssertAsync(null, null, null);

        Move((entries[0], At("临时")), (entries[1], entries[0]), (entries[2], entries[1]), (At("临时"), entries[2])); // 三部轮换
        await AssertAsync("游戏 B", "游戏 C", "游戏 A");
        Move((entries[2], At("临时")), (entries[1], entries[2]), (entries[0], entries[1]), (At("临时"), entries[0]));
        await AssertAsync(null, null, null);

        // 用户自己拷了另一部的过来，或者换上了新版
        File.Delete(entries[0]);
        File.Copy(entries[1], entries[0]);
        File.SetLastWriteTimeUtc(entries[0], time);
        await AssertAsync(null, null, null);
        Install(0, "新版程序 0");
        await AssertAsync(null, null, null);
        Install(1, "新版程序 1");
        await AssertAsync(null, null, null);

        // 移过来之后，又给那一部拷了一份回去
        File.Move(entries[2], entries[0], overwrite: true);
        File.Copy(entries[0], entries[2]);
        File.SetLastWriteTimeUtc(entries[2], time);
        await AssertAsync(null, null, null);
    }

    [Fact]
    public async Task LauncherSharedByTwoGames_CanBeUpdated()
    {
        // 两部作品用同一个模拟器打开。模拟器更新之后，只在其中一部里重新选过
        ForgetIdentities("");
        var launcher = Write(Path.Combine(Folder + "-程序", "emulator.exe"), "旧版");
        foreach (var (id, game) in new[] { (1, "游戏 A"), (2, "游戏 B") })
        {
            await ImportAsync(Path.GetDirectoryName(Write(At(game, "rom.zip"), game))!, game);
            await ChooseAsync(id, launcher);
        }
        // 换上的碰巧一样大，时间也一样
        var time = File.GetLastWriteTimeUtc(launcher);
        File.Delete(launcher);
        File.SetLastWriteTimeUtc(Write(launcher, "别版"), time);
        Assert.Equal(((launcher, null), (launcher, null)), (await CheckEntryAsync(1), await CheckEntryAsync(2)));
        File.Delete(launcher);
        Write(launcher, "新版的模拟器");
        await ChooseAsync(2, launcher);
        Assert.Equal(((launcher, null), (launcher, null)), (await CheckEntryAsync(1), await CheckEntryAsync(2)));
        Directory.Delete(At("游戏 B"), true); // 那一部的文件已经删了，还留在库里
        Assert.Equal((launcher, null), await CheckEntryAsync(1));
        Directory.Delete(Folder + "-程序", true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SameContentRegisteredTwice_CanBeOpenedAfterTheOtherOneIsUpdated(bool folder)
    {
        // 一样的内容放了两份，各自入了库。其中一份后来换了新版，另一份没有动过，不能说成是它的
        ForgetIdentities("none");
        var time = DateTime.UtcNow.AddDays(-1);
        foreach (var name in new[] { "一", "二" })
        {
            var path = folder ? At(name, "01.mp3") : At($"{name}.mp3");
            File.SetLastWriteTimeUtc(Write(path, "一样的内容"), time);
            await ImportAsync(folder ? At(name) : path, $"作品{name}");
        }
        Write(folder ? At("二", "01.mp3") : At("二.mp3"), "二换了新版");
        Assert.Equal((null, null), (await FindOccupantAsync(1), await FindOccupantAsync(2)));
    }

    [Theory]
    [InlineData("swapped", "小游戏")]
    [InlineData("copied", null)] // 拷过来的一份，另一部自己的还在
    public async Task GamesWithTheSameRuntime_AreToldApartByTheRest(string how, string? owner)
    {
        // 用同一个引擎做的两个游戏，最大的是一模一样的运行库，光看它分不出来
        ForgetIdentities("none");
        var time = DateTime.UtcNow.AddDays(-1);
        foreach (var (game, size) in new[] { ("大游戏", 500), ("小游戏", 100) })
        {
            foreach (var (file, length) in new[] { ("Player.dll", 1000), ("game.data", size) }) File.SetLastWriteTimeUtc(Write(At(game, file), new string('x', length)), time);
            await ImportAsync(At(game), game);
        }
        if (how == "swapped") Swap(At("大游戏"), At("小游戏"));
        else File.Copy(At("小游戏", "game.data"), At("大游戏", "game.data"), overwrite: true);
        Assert.Equal(owner, await FindOccupantAsync(1));
    }

    [Fact]
    public async Task PageLoadedBeforeTheRecordsWereMoved_DoesNotOpenTheOldPlace()
    {
        foreach (var name in new[] { "E", "F" })
        {
            await ImportAsync(Path.GetDirectoryName(Write(At(name, "start.exe"), name))!, $"游戏 {name}");
            await ChooseAsync(name == "E" ? 1 : 2, At(name, "start.exe"));
        }
        var shown = (await Use<SourceService>().RunAsync(s => s.GetDetailsAsync(1)))!; // 页面在这时打开
        Task<(string? Path, string? Problem)> CheckAsync() => Use<SourceService>().RunAsync(s => s.CheckEntryAsync(shown));
        Swap(At("E"), At("F"));
        Assert.Equal((null, new Occupant("游戏 F", IsEntryOnly: false).Describe()), await CheckAsync()); // 记录还没有对过来
        await Use<UnnoticedRenames>().RunAsync(s => s.FollowAsync(Folder, _ => false, default));
        Assert.Equal((null, "它的位置或者入口刚刚变过，这里已经换成现在的。请核对之后再打开一次"), await CheckAsync());
        Assert.Equal((At("F"), At("F", "start.exe")), (shown.FullPath, shown.EntryFilePath));
        Assert.Equal((At("F", "start.exe"), null), await CheckAsync());

        await ChooseAsync(1, Write(At("F", "另一个.exe"), "另一个")); // 在另一个窗口里换过入口
        Assert.Null((await CheckAsync()).Path);
        Assert.Equal((At("F", "另一个.exe"), null), await CheckAsync());
        await Use<NineKgTools.Core.DbContexts.MediaDbContext>().RunAsync(async db =>
        {
            db.MediaSources.Remove((await db.MediaSources.FindAsync(1))!);
            return await db.SaveChangesAsync();
        });
        Assert.Equal((null, "它已经不在库里了，请刷新"), await CheckAsync());
    }

    [Theory]
    [InlineData(true, true)] // 文件系统不提供标识
    [InlineData(true, false)]
    [InlineData(false, true)] // 重新挂载之后，文件编号都变了
    [InlineData(false, false)]
    public async Task RenamingBackAsTheExplanationAsks_PutsThingsRight(bool none, bool folder)
    {
        // 程序开着、监视也正常，用户照说明把名字改了回来。记录跟着通知再走一遍的话又错开了，改多少次都一样
        var isRemounted = false;
        _storage.Alter = (_, found) => found.Identity is { } identity ? found with
        {
            Identity = none ? null : Shift(identity, TimeSpan.FromHours(-1), (isRemounted ? "f" : "") + identity.Split(':')[2]) // 早就在那里了
        } : found;
        string[] names = folder ? ["E", "F"] : ["E.mp3", "F.mp3"];
        foreach (var name in names)
        {
            Write(folder ? At(name, "01.mp3") : At(name), new string('歌', name[0]));
            if (folder) Directory.SetLastWriteTimeUtc(At(name), DateTime.UtcNow.AddHours(-1));
            await ImportAsync(At(name), $"专辑 {name[0]}");
        }
        Swap(At(names[0]), At(names[1]));
        isRemounted = true;
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        string[] rows = [$"{names[0]} = 专辑 E", $"{names[1]} = 专辑 F"];
        Assert.Equal(rows, await RowsAsync());
        Assert.Equal("专辑 F", await FindOccupantAsync(1));

        var away = folder ? "临时" : "临时.mp3";
        await RenameAsync((names[0], away), (names[1], names[0]), (away, names[1]));
        await UntilAsync(() => Monitor.FindBeingRenamed().Count == 0);
        await Task.Delay(IsMac ? 7000 : 2000);
        Assert.Equal(rows, await RowsAsync());
        Assert.Null(await FindOccupantAsync(1));
        await Monitor.StopAsync(Folder);
    }

    [Fact]
    public async Task RenamingBackHalfway_LeavesTheRecordThatIsAlreadyRight()
    {
        // 前两步改得很快，处理第一条通知时 E 已经是它自己的了，F 的还放在临时的名字上。记录跟着第一条通知走的话，又指到了 F 的内容上
        ForgetIdentities("none");
        foreach (var name in new[] { "E", "F" })
        {
            Write(At(name, "01.mp3"), new string('歌', name[0]));
            Directory.SetLastWriteTimeUtc(At(name), DateTime.UtcNow.AddHours(-1));
            await ImportAsync(At(name), $"专辑 {name}");
        }
        Swap(At("E"), At("F"));
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        var (looking, go) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new ManualResetEventSlim());
        _storage.Failing = path =>
        {
            if (path == At("临时") && looking.TrySetResult()) go.Wait(TimeSpan.FromSeconds(10));
            return null;
        };
        await RenameAsync(("E", "临时"));
        await looking.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await RenameAsync(("F", "E"));
        go.Set();
        await UntilAsync(() => Monitor.FindBeingRenamed().Count == 0);
        await Task.Delay(IsMac ? 7000 : 2000);
        string[] rows = ["E = 专辑 E", "F = 专辑 F"];
        Assert.Equal(rows, await RowsAsync());
        await RenameAsync(("临时", "F"));
        await UntilAsync(() => Monitor.FindBeingRenamed().Count == 0);
        await Task.Delay(IsMac ? 7000 : 2000);
        Assert.Equal(rows, await RowsAsync());
        Assert.Equal((null, null), (await FindOccupantAsync(1), await FindOccupantAsync(2)));
        await Monitor.StopAsync(Folder);
    }

    [Theory]
    [InlineData("unidentified", false)] // 新版放进来之后自动登记了，还没有入库
    [InlineData("pending", true)]
    public async Task NewerVersionPutInPlaceByTheUser_CanStillBeOpened(string state, bool folder)
    {
        // 删掉旧的，把新版改成旧的名字。这里是用户自己换上来的，不能说成是另一部的文件，不让打开
        var (path, newer) = folder ? (At("作品"), At("作品 新版")) : (At("作品.mp3"), At("作品 新版.mp3"));
        await ImportAsync(folder ? Path.GetDirectoryName(Write(Path.Combine(path, "01.mp3"), "旧版"))! : Write(path, "旧版"), "作品");
        Write(folder ? Path.Combine(newer, "01.mp3") : newer, "音质更好的新版");
        if (state == "pending") await StageAsync(newer, "作品（新版）");
        else await Root.GetRequiredService<UnifiedTaskService>().ExecuteTaskImmediatelyAsync(new SingleSourceIdentificationTask(Root.GetRequiredService<IServiceScopeFactory>(), newer, new IdentificationOptions()));
        Assert.Equal(2, (await RowsAsync()).Length);
        Move((path, path + ".旧"), (newer, path));
        Assert.Null(await FindOccupantAsync(1));

        // 旧的放到了新版原来的位置上，是互换了名字，仍然要说
        Move((path + ".旧", newer));
        Assert.NotNull(await FindOccupantAsync(1));
    }

    [Fact]
    public async Task UpdatedGameWithTheSameRuntimeAsAnother_IsNotTakenForIt()
    {
        // 用同一个引擎做的两个游戏，带着一模一样的运行库。更新过的那个标识和内容都变了，不能因为运行库一样就说成是另一个
        var time = DateTime.UtcNow.AddDays(-1);
        void Put(string game, string file, int size) => File.SetLastWriteTimeUtc(Write(At(game, file), new string('x', size)), time);
        foreach (var (game, size) in new[] { ("大游戏", 5000), ("小游戏", 100) })
        {
            Put(game, "Player.dll", 1000);
            Put(game, "game.data", size);
            await ImportAsync(At(game), game);
        }
        Directory.Move(At("大游戏"), At("旧版"));
        Put("大游戏", "Player.dll", 1000);
        Put("大游戏", "game.data", 6000);
        Assert.Null(await FindOccupantAsync(1));
    }

    [Fact]
    public async Task UnidentifiedWorkRenamedWhileNotRunning_IsTriedAgainUnderItsNewName()
    {
        // 没有匹配上，用户趁程序没有运行时改了名。启动时的扫描不再查已经知道没有匹配的，但是名字变了值得再试
        var path = Path.GetDirectoryName(Write(At("认不出来的名字", "01.mp3"), "content"))!;
        await Root.GetRequiredService<UnifiedTaskService>().ExecuteTaskImmediatelyAsync(
            new SingleSourceIdentificationTask(Root.GetRequiredService<IServiceScopeFactory>(), path, new IdentificationOptions()));
        Assert.Equal(["认不出来的名字 = "], await RowsAsync());
        Move((path, At("正确的名字")));
        var asked = new System.Collections.Concurrent.ConcurrentBag<string>();
        Website.RespondAsync = (query, _) =>
        {
            asked.Add(query.Name);
            return Task.FromResult<WorkMetadata?>(null);
        };
        await StartUpAsync();
        await UntilRowsAsync("正确的名字 = ");
        var tasks = Root.GetRequiredService<TaskMetadataStore>();
        SingleSourceIdentificationTask[] Queued() => tasks.GetActiveTaskIds().Select(id => tasks.Find(id)!.Task).OfType<SingleSourceIdentificationTask>().ToArray();
        await UntilAsync(() => Queued().Length > 0);
        foreach (var task in Queued()) await Root.GetRequiredService<UnifiedTaskService>().ExecuteTaskAsync(task.TaskId, null);
        Assert.Contains("正确的名字", asked);
        await Monitor.StopAsync(Folder);
    }
}

/// <summary>正在把记录对到现在的位置上时，又有扫描和改名。</summary>
public sealed class RenamesDuringTheCheckTests() : RenameFixture(patience: 30)
{
    /// <summary>第一次看这个位置时停下来等着，不超过存储没有答复的时限。</summary>
    private (Task Looking, ManualResetEventSlim Go) PauseAt(string name)
    {
        var (looking, go) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new ManualResetEventSlim());
        _storage.Failing = path =>
        {
            if (path == At(name) && looking.TrySetResult()) go.Wait(TimeSpan.FromSeconds(10));
            return null;
        };
        return (looking.Task, go);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // 不在监视列表里，只扫描一次
    public async Task ScanWaitsUntilTheRecordsAreChecked(bool watched)
    {
        // 程序没有运行时改了名。扫描要等记录对到新的名字上，不然新的名字先被当成没见过的作品登记，原来的记录就跟不过去了
        Write(At("A", "01.mp3"), "A 里的");
        await ImportAsync(At("A"), "作品 A");
        Move((At("A"), At("C")));
        var (looking, go) = PauseAt("A");
        if (watched) await StartUpAsync().WaitAsync(TimeSpan.FromSeconds(8)); // 启动不用等它对完
        else
        {
            Root.GetRequiredService<Config>().Source.WatchFolders = [];
            await Use<FilesService>().RunAsync(s => s.IdentifyBatchMedia(Folder));
        }
        var (tasks, metadata) = (Root.GetRequiredService<UnifiedTaskService>(), Root.GetRequiredService<TaskMetadataStore>());
        T[] Queued<T>() => metadata.GetActiveTaskIds().Select(id => metadata.Find(id)!.Task).OfType<T>().ToArray();
        var scanning = tasks.ExecuteParentTaskAsync(Assert.Single(Queued<BatchSourceIdentificationTask>()).TaskId, null);
        await looking.WaitAsync(TimeSpan.FromSeconds(20));
        await Task.WhenAny(scanning, Task.Delay(500));
        Assert.False(scanning.IsCompleted);
        go.Set();
        await scanning;
        foreach (var task in Queued<SingleSourceIdentificationTask>()) await tasks.ExecuteTaskAsync(task.TaskId, null);
        Assert.Equal(["C = 作品 A"], await RowsAsync());
        if (watched) await Monitor.StopAsync(Folder);
    }

    [Theory]
    [InlineData("start")] // 刚开始监视，正在把记录对到现在的位置上
    [InlineData("rescan")] // 用户让它重新扫描，扫描之前也要对一遍
    public async Task RenamesMadeWhileTheRecordsAreBeingChecked_DoNotMixThemUp(string when)
    {
        // 对的时候看到的已经是改完名的样子，通知后来才处理。再照着通知改一遍的话，A 的记录会跟着 B 到 C 上去
        PretendTheyAreOld();
        Write(At("A", "01.mp3"), "A 里的");
        Write(At("B", "01.mp3"), "B 没有登记过");
        await ImportAsync(At("A"), "作品 A");
        if (when == "rescan")
        {
            Assert.True(await Monitor.StartAsync(Folder, "watch", null));
            await Monitor.AlignAsync(Folder, again: false, default);
        }
        var (looking, go) = PauseAt("A");
        var checking = when == "start" ? Monitor.StartAsync(Folder, "watch", null) : Monitor.AlignAsync(Folder, again: true, default);
        await looking.WaitAsync(TimeSpan.FromSeconds(20));
        await RenameAsync(("B", "C"), ("A", "B"));
        await Task.Delay(500);
        Assert.Equal(["A = 作品 A"], await RowsAsync()); // 通知等着
        go.Set();
        await checking;
        await Monitor.AlignAsync(Folder, again: false, default);
        await UntilRowsAsync("B = 作品 A");
        await Task.Delay(1500);
        Assert.Equal(["B = 作品 A"], await RowsAsync());
        await Monitor.StopAsync(Folder);
    }
}
