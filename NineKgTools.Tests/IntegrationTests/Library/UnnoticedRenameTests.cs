using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Source;
using NineKgTools.Core.Services.Tasks;
using NineKgTools.Core.Services.Tasks.IdentificationTasks;
using Xunit.Abstractions;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>没有在监听的时候改的名，系统不会再通知。之后要自己把记录对到现在的位置上，对不准的留在原处。</summary>
public sealed class UnnoticedRenameTests(ITestOutputHelper output) : RenameFixture(patience: IsMac ? 3 : 1, output: output)
{
    /// <summary>登记时记下的和现在磁盘上的都写到日志里。FAT32 和 exFAT 上靠它看出判断的依据，列出来的是哪种写法也在里面。</summary>
    private async Task ReportAsync(string when)
    {
        output.WriteLine($"{when}（{new DriveInfo(Folder).DriveFormat}）");
        foreach (var file in new DirectoryInfo(Folder).EnumerateFileSystemInfos("*", SearchOption.AllDirectories).OrderBy(file => file.FullName, StringComparer.Ordinal))
            output.WriteLine($"  磁盘上 {Path.GetRelativePath(Folder, file.FullName)}：{FileMark.Read(file.FullName, _storage.Inspect)}");
        foreach (var source in await Use<MediaDbContext>().RunAsync(db => db.MediaSources.AsNoTracking().Include(s => s.MediaBase).OrderBy(s => s.FullPath).ToListAsync()))
        {
            output.WriteLine($"  #{source.Id} {source.MediaBase?.Title ?? "待确认"}，{Path.GetRelativePath(Folder, source.FullPath)}：登记 {source.FileKey}，现在 {FileMark.Read(source.FullPath, _storage.Inspect)}");
            if (source.IsFolder && SeenFile.ReadLargest(source.FileKey) is var (name, _)) output.WriteLine($"    最大的 {name} 现在 {FileMark.Read(Path.Combine(source.FullPath, name), _storage.Inspect)}");
            if (source.EntryFilePath is { } entry && entry != source.FullPath) output.WriteLine($"    入口 {Path.GetFileName(entry)}：登记 {source.EntryFileKey}，现在 {FileMark.Read(entry, _storage.Inspect)?.TakePrint(entry)}");
        }
    }

    [Theory]
    [InlineData("outage")] // 监视期间存储断开，在另一台电脑上换的
    [InlineData("restart")] // 程序没有运行的时候换的
    [InlineData("partly noticed")] // 刚开始换，存储就断开了，只收到了第一次改名
    [InlineData("restart", "renumbered folders")] // FAT32 上文件夹改了名，自己的编号可能会变，里面的文件不会。专辑要和里面单独登记的一起走
    [InlineData("outage", "renumbered folders")]
    public async Task FoldersSwappedWhileNotListening_KeepTheirOwnWorks(string when, string changed = "")
    {
        if (changed.Length > 0) Mount(changed);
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
        await ReportAsync("互换之前");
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
        if (_storage.Waiting == 0) await ReportAsync("互换之后");
        if (when == "restart") await StartUpAsync();
        else _storage.Recover();
        string[] rows = ["F = 专辑 E", "F/01.mp3 = E 里的单曲", "F/02.mp3 = E 里的另一首", "E = 专辑 F", "E/01.mp3 = F 里待确认的"];
        try { await UntilRowsAsync(rows); }
        finally { await ReportAsync("对过来之后"); }
        Assert.Equal(links.Select(link => link.Contains(" E/") ? link.Replace(" E/", " F/") : link.Replace(" F/", " E/")).Order(), await LinksAsync());

        // 再补扫、再扫描都不会又换回去
        await UntilAsync(() => !Monitor.GetStatus(Folder)!.IsRecovering);
        await Monitor.ReconcileAsync(Folder);
        await Monitor.AlignAsync(Folder, again: true, default);
        Assert.Equal(rows.Order(), await RowsAsync());
        for (var id = 1; id <= rows.Length; id++) Assert.Null(await FindOccupantAsync(id));
        Assert.Equal((At("F", "02.mp3"), null), await CheckEntryAsync(1));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// FAT32 上文件夹自己的编号变了，里面最大的那首又改过标签，证明不了专辑搬到了哪里。专辑留在原处，打开时说明。里面单独登记的没有变，照样跟过去。
    /// 用户照说明把名字改回来之后，全部回到原来的样子。
    /// </summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task AlbumThatCannotBeProven_StaysAndIsExplained(bool isRunning, bool isQuick)
    {
        Mount("renumbered folders");
        foreach (var (name, id) in new[] { ("E", 1), ("F", 3) })
        {
            foreach (var number in new[] { 1, 2, 3 }) Write(At(name, $"0{number}.mp3"), new string(name[0], 1000 * id - 100 * number));
            await ImportAsync(At(name), $"专辑 {name}");
            await ImportAsync(At(name, "02.mp3"), $"{name} 里的单曲");
        }
        string[] rows = ["E = 专辑 E", "E/02.mp3 = E 里的单曲", "F = 专辑 F", "F/02.mp3 = F 里的单曲"];
        Retag(At("E", "01.mp3"));
        Swap(At("E"), At("F"));
        await StartUpAsync();
        await UntilRowsAsync("E = 专辑 E", "E/02.mp3 = F 里的单曲", "F = 专辑 F", "F/02.mp3 = E 里的单曲");
        await ReportAsync("对过来之后");
        Assert.Equal(("专辑 F", null, "专辑 E", null), (await FindOccupantAsync(1), await FindOccupantAsync(2), await FindOccupantAsync(3), await FindOccupantAsync(4)));

        if (!isRunning) await Monitor.StopAsync(Folder);
        if (isQuick) Swap(At("E"), At("F"));
        else await RenameAsync(("E", "临时"), ("F", "E"), ("临时", "F"));
        if (!isRunning) await StartUpAsync();
        await UntilRowsAsync(rows);
        for (var id = 1; id <= rows.Length; id++) Assert.Null(await FindOccupantAsync(id));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// Windows 上看 Samba 共享，往专辑里放张封面，文件夹报出来的创建时间就变了，像是换过。旁边有一份用硬链接做的副本（做种的常这样），里面就是同样的那几首，文件夹还留着原来的时间。
    /// 原来的位置上里面最大的那一首还是它的，没有挪过，记录不能跑到副本上。
    /// </summary>
    /// <param name="what">one gone 是原来的那一张里删掉了一首，副本里还有。in use 是最大的那一首正被别的程序占着，比不了内容。</param>
    [Theory]
    [InlineData("")]
    [InlineData("one gone")]
    [InlineData("in use")]
    public async Task AlbumStillInItsPlace_DoesNotGoToItsHardLinkedCopy(string what)
    {
        Mount("renumbered folders");
        var (album, copy) = (At("专辑"), At("副本"));
        foreach (var number in new[] { 1, 2, 3 }) Write(Path.Combine(album, $"0{number}.mp3"), new string('歌', 1000 - 100 * number));
        await ImportAsync(album, "收藏的");
        var seen = (await Use<MediaDbContext>().RunAsync(db => db.MediaSources.Select(s => s.FileKey).SingleAsync()))!;
        output.WriteLine($"登记 {seen}");
        var (created, mount) = (SeenFile.ReadIdentity(seen)!.Split(':')[3], _storage.Alter!);
        Directory.CreateDirectory(copy);
        foreach (var song in Directory.GetFiles(album)) File.Copy(song, Path.Combine(copy, Path.GetFileName(song)));
        _storage.Alter = (path, found) =>
        {
            if (Path.GetDirectoryName(path) == copy && File.Exists(Path.Combine(album, Path.GetFileName(path)))) found = found with { Identity = FileIdentity.Read(Path.Combine(album, Path.GetFileName(path))) };
            var now = mount(path, found);
            return path == album ? now with { Identity = Shift(now.Identity!, TimeSpan.FromMinutes(5)) } : path == copy ? now with { Identity = $"{now.Identity![..now.Identity!.LastIndexOf(':')]}:{created}" } : now;
        };
        if (what == "one gone") File.Delete(Path.Combine(album, "03.mp3"));
        await ReportAsync("放进来封面之后");
        using (what == "in use" ? new FileStream(Path.Combine(album, "01.mp3"), FileMode.Open, FileAccess.Read, FileShare.None) : null) await FollowAsync();
        Assert.Equal(["专辑 = 收藏的"], await RowsAsync());
    }

    /// <summary>FAT32 上没有在监听的时候，两张专辑互换了名字，最大的那一首长度和时间碰巧都一样，后台识别的又没有取过样本。看那一首的标识才知道原来的位置上已经不是它了。</summary>
    [Fact]
    public async Task AlbumsOfTheSameLengthSwappedWhileNotListening_KeepTheirOwnWorks()
    {
        Mount("renumbered folders");
        foreach (var name in new[] { "E", "F" })
        {
            foreach (var (song, length) in new[] { ("01.mp3", 1000), ("02.mp3", name == "E" ? 500 : 600) })
                File.SetLastWriteTimeUtc(Write(At(name, song), new string(name[0], length)), new DateTime(2024, 5, 6, 7, 8, 10, DateTimeKind.Utc));
            await ImportAsync(At(name), $"专辑 {name}");
        }
        await Use<MediaDbContext>().RunAsync(async db =>
        {
            foreach (var source in await db.MediaSources.ToListAsync()) source.FileKey = Regex.Replace(source.FileKey!, "#[^|]*", "");
            return await db.SaveChangesAsync();
        });
        Swap(At("E"), At("F"));
        await ReportAsync("互换之后");
        await FollowAsync();
        Assert.Equal(["E = 专辑 F", "F = 专辑 E"], await RowsAsync());
    }

    /// <summary>
    /// 同上，用户改回来的时候，第一次改名正核对到一半，后面的也改了，通知还没有到。新的名字和另一部那里是先后看的，不是同一时刻的，对不到一起，要重新看。
    /// </summary>
    /// <param name="step">第几次去看另一部那里的时候改的。</param>
    /// <param name="isInTime">后面两次都改完了。没有的话是正在读的那一部改了名，读到一半出错。</param>
    [Theory]
    [InlineData(1, true)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(4, false)]
    public async Task NamesPutBackWhileTheFirstOneIsChecked_AreLookedAtAgain(int step, bool isInTime)
    {
        Mount("renumbered folders");
        foreach (var (name, id) in new[] { ("E", 1), ("F", 2) })
        {
            foreach (var number in new[] { 1, 2, 3 }) Write(At(name, $"0{number}.mp3"), new string(name[0], 1000 * id - 100 * number));
            await ImportAsync(At(name), $"专辑 {name}");
        }
        Retag(At("E", "01.mp3"));
        Swap(At("E"), At("F"));
        _storage.IsSilent = true;
        await StartUpAsync();
        await Monitor.AlignAsync(Folder, again: false, default);
        Assert.Equal(["E = 专辑 E", "F = 专辑 F"], await RowsAsync()); // 证明不了搬到了哪里
        await Task.Delay(IsMac ? 4000 : 1000);

        var (isPutBack, looked) = (false, 0);
        _storage.Failing = path =>
        {
            if (path != At("F") || isPutBack || Interlocked.Increment(ref looked) < step) return null;
            isPutBack = true; // 看过新的名字了，正在看另一部那里
            MoveFolder(At("F"), At("E"));
            if (isInTime) MoveFolder(At("临时"), At("F"));
            return isInTime ? null : new DirectoryNotFoundException("读到一半改了名");
        };
        MoveFolder(At("E"), At("临时"));
        _storage.Silent!.Rename("E", "临时");
        await UntilAsync(() => isPutBack);
        if (isInTime) await Task.Delay(200);
        _storage.Silent.Rename("F", "E");
        if (!isInTime)
        {
            await UntilAsync(async () => (await FindBeingRenamedAsync()).Count == 0);
            MoveFolder(At("临时"), At("F"));
        }
        _storage.Silent.Rename("临时", "F");
        await UntilAsync(async () => (await FindBeingRenamedAsync()).Count == 0);
        Assert.Equal(["E = 专辑 E", "F = 专辑 F"], await RowsAsync());
        for (var id = 1; id <= 2; id++) Assert.Null(await FindOccupantAsync(id));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 没有在监听的时候改了名，那块存储又重新挂载过，标识只剩编号或者创建时间对得上。原来的名字没有了，内容一点没有变，又只有一处对得上的就是它，
    /// 专辑和里面单独登记的歌一起跟过去。差一样都留在原处。再重新挂载一次，也不会又跑到别处。
    /// </summary>
    [Theory]
    [InlineData("number", "")]
    [InlineData("creation time", "")]
    [InlineData("creation time", "changed")] // 里面最大的那首换过了
    [InlineData("creation time", "one gone")] // 少了一首
    [InlineData("creation time", "old name taken")] // 原来的名字上又有了别的
    [InlineData("number", "two alike")] // 旁边有一份连创建时间都一样的
    [InlineData("none", "")] // 文件系统不提供标识，没有凭据
    public async Task RenamedAndRemountedWhileNotListening_IsOnlyFollowedWithAllTheEvidence(string changed, string obstacle)
    {
        if (IsMac && changed == "number") return; // 编号变了的当作拷出来的另一份
        void Put(params string[] parts) => File.SetLastWriteTimeUtc(Write(At(parts[..^1]), parts[^1]), new DateTime(2024, 5, 6, 7, 8, 10, DateTimeKind.Utc));
        Mount(changed);
        Put("旧名字", "01.mp3", "最大的那一首");
        Put("旧名字", "02.mp3", "单独登记的");
        Put("旧歌.mp3", "一首歌");
        await ImportAsync(At("旧名字"), "专辑");
        await ImportAsync(At("旧名字", "02.mp3"), "单曲");
        await StageAsync(At("旧歌.mp3"), "候选");
        var isProof = FileIdentity.IsProof(_storage.Identify(At("旧名字"))); // Windows 上会变的只有 FAT 和 exFAT，它们的编号和创建时间会给别的文件用，凭一半认不出来
        MoveFolder(At("旧名字"), At("新名字"));
        File.Move(At("旧歌.mp3"), At("新歌.mp3"));
        if (obstacle == "changed") Write(At("新名字", "01.mp3"), "换成了别的，更大的一首");
        if (obstacle == "one gone") File.Delete(At("新名字", "02.mp3"));
        if (obstacle == "old name taken") Put("旧名字", "01.mp3", "后来放进来的");
        foreach (var again in new[] { true, !isProof || obstacle.Length > 0 }) // 跟过去的又重新挂载一次，标识再变一次。没有跟过去的再核对一遍
        {
            Mount(changed, again);
            if (obstacle == "two alike")
            {
                foreach (var (name, content) in new[] { ("01.mp3", "最大的那一首"), ("02.mp3", "单独登记的") }) Put("另一份", name, content);
                var alter = _storage.Alter!;
                _storage.Alter = (at, found) => alter(at, found) is { Identity: { } identity } now && at.StartsWith(At("另一份"))
                    ? now with { Identity = string.Join(':', identity.Split(':', 4)[..3]) + ":" + alter(at.Replace(At("另一份"), At("新名字")), found with { Identity = FileIdentity.Read(at.Replace(At("另一份"), At("新名字"))) }).Identity!.Split(':', 4)[3] } : alter(at, found);
            }
            await Use<UnnoticedRenames>().RunAsync(s => s.FollowAsync(Folder, _ => false, default));
            var album = isProof && obstacle == "" ? "新名字" : "旧名字";
            Assert.Equal(new[] { $"{album} = 专辑", $"{album}/02.mp3 = 单曲", (isProof ? "新歌.mp3" : "旧歌.mp3") + " = 候选" }.Order(), await RowsAsync());
        }
    }

    /// <summary>
    /// FAT32 上两张专辑都不见了，剩下的一张和它们都对得上：创建时间一样，里面最大的那首标识和内容也一样。分不清是哪一张，两条都留在原处。
    /// 认得准的那一张照样跟过去，不能因为这两条就整批都不核对了。两张登记时标识就一样的，另一张还在也分不清。
    /// </summary>
    [Theory]
    [InlineData("110", true)]
    [InlineData("100", true)]
    [InlineData("100", false)]
    public async Task TwoAlbumsThatLookLikeTheSameOne_BothStayAndOthersAreFollowed(string number, bool areBothGone)
    {
        var numbers = new Dictionary<string, string> { ["A"] = "100", ["B"] = number, ["C"] = "120", ["D"] = "300", ["E"] = "320" };
        _storage.Alter = (at, found) => found.Identity != null && Path.GetRelativePath(Folder, at).Split(Path.DirectorySeparatorChar) is [var album, ..] parts && numbers.TryGetValue(album, out var number)
            ? found with { Identity = $"win:1:{(parts.Length == 1 ? number : album is "D" or "E" ? "310" : "200")}00000000:{(album is "D" or "E" ? "60" : "5f")}" } : found;
        void Put(string album, string content)
        {
            Write(At(album, "01.mp3"), content);
            File.SetLastWriteTimeUtc(At(album, "01.mp3"), new DateTime(2024, 5, 6, 7, 8, 10, DateTimeKind.Utc));
        }
        foreach (var album in new[] { "A", "B", "D" }) Put(album, album == "D" ? "另一张" : "一样的");
        await ImportAsync(At("A"), "专辑 A");
        await StageAsync(At("B"), "专辑 B 的候选");
        await ImportAsync(At("D"), "专辑 D");
        DeleteFolder(At("A"));
        if (areBothGone) DeleteFolder(At("B"));
        Put("C", "一样的");
        MoveFolder(At("D"), At("E"));
        for (var i = 0; i < 2; i++) // 再核对一遍也一样
        {
            await Use<UnnoticedRenames>().RunAsync(s => s.FollowAsync(Folder, _ => false, default));
            Assert.Equal(["A = 专辑 A", "B = 专辑 B 的候选", "E = 专辑 D"], await RowsAsync());
        }
    }

    /// <summary>FAT 和 exFAT 上，文件删掉之后，另一个文件可能用上它的编号和创建时间。内容不一样的不是它，收藏和候选都不能跟过去。</summary>
    [Theory]
    [InlineData("another file", false)]
    [InlineData("another file", true)]
    [InlineData("renamed", false)]
    [InlineData("renamed", true)]
    public async Task FileUnderTheSameWeakIdentity_IsOnlyFollowedWithTheSameContent(string what, bool isPending)
    {
        var (mine, other) = (At("甲.mp3"), At("乙.mp3"));
        _storage.Alter = (at, found) => found.State == PathState.Present && (at == mine || at == other) ? found with { Identity = File.Exists(at) ? "win:1:80706000000000:1dd937ed7c8b400" : null } : found;
        await (isPending ? StageAsync(Write(mine, "甲"), "甲的资料") : ImportAsync(Write(mine, "甲"), "甲的资料"));
        if (what == "renamed") File.Move(mine, other);
        else
        {
            File.Delete(mine);
            Write(other, "没有登记过的另一个");
        }
        await Use<UnnoticedRenames>().RunAsync(s => s.FollowAsync(Folder, _ => false, default));
        Assert.Equal([what == "renamed" ? "乙.mp3 = 甲的资料" : "甲.mp3 = 甲的资料"], await RowsAsync());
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
    [InlineData("no identities, looks the same", "A = 作品 A", "B = 作品 B")] // 大小和时间也都一样，什么都说明不了，照常打开
    public async Task RenamesFoundLater_OnlyMoveWhatIsRecognised(string kind, params string[] expected)
    {
        var hasNoIdentities = kind.StartsWith("no identities");
        if (hasNoIdentities) _storage.Alter = (_, found) => found with { Identity = null };
        foreach (var name in new[] { "A", "B" })
        {
            Write(At(name, "01.mp3"), $"{name} 里的".PadRight(name[0])); // 大小不一样，有的文件系统时间不够细，分不出先后
            if (kind.EndsWith("looks the same")) File.SetLastWriteTimeUtc(Write(At(name, "01.mp3"), $"{name} 里的"), new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            await ImportAsync(At(name), $"作品 {name}");
        }
        await ReportAsync("登记之后");
        if (kind == "chain") Move((At("B"), At("C")), (At("A"), At("B")));
        else if (kind == "moved away") Move((At("A"), Folder + "-拿走的"), (At("B"), At("A")));
        else if (hasNoIdentities) Move((At("A"), At("临时")), (At("B"), At("A")), (At("临时"), At("B")));
        else Move((At("A"), At("C")));
        if (kind.StartsWith("new")) Write(At("A", "01.mp3"), "新的一张");
        if (kind.EndsWith("cover added")) Write(At("C", "cover.jpg"), "封面");
        if (kind.EndsWith("replaced inside"))
        {
            File.Move(At("C", "01.mp3"), At("拿走的.mp3"));
            Write(At("C", "另一首.mp3"), "完全不同的另一张专辑");
        }
        await Use<UnnoticedRenames>().RunAsync(s => s.FollowAsync(Folder, _ => false, default));
        await ReportAsync("对过来之后");
        Assert.Equal(expected, await RowsAsync());

        // 没能对过来的，打开的时候说得出这个位置上现在是谁
        var occupant = kind is "moved away" or "no identities" ? "作品 B" : null;
        Assert.Equal(occupant, await FindOccupantAsync(1));
        if (hasNoIdentities) Assert.Equal(occupant == null ? null : "作品 A", await FindOccupantAsync(2));
        if (Directory.Exists(Folder + "-拿走的")) DeleteFolder(Folder + "-拿走的");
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

    /// <summary>
    /// 程序没有运行时换过内容的，放着它的还是登记时的那个文件夹，就还认得出来，之后改名照样跟。库里只有这一部也一样。
    /// 原来的文件还在、只是叫别的名字的说不清，可能是改标签的软件留的备份，也可能是用户拿别的换了进来，不能只听改名的通知。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplacedFile_IsRecognisedOnItsStorageUnlessTheOriginalIsStillThere(bool isStillThere)
    {
        await ImportAsync(Write(At("作品.mp3"), "作品"), "作品");
        if (isStillThere) File.Move(At("作品.mp3"), At("原来的.mp3"));
        else File.Delete(At("作品.mp3"));
        Write(At("作品.mp3"), "换上来的");
        var isProven = FileIdentity.IsProof(FileIdentity.Read(At("作品.mp3")));
        var found = await Use<UnnoticedRenames>().RunAsync(s => s.FollowAsync(Folder, _ => false, default, isDoubtful: _ => true));
        if (isProven || !isStillThere) Assert.Equal(isStillThere ? [At("作品.mp3")] : [], found.Strangers); // FAT 和 exFAT 上改名之后编号会变，看不出原来的还在
        Assert.Equal(["作品.mp3 = 作品"], await RowsAsync());
    }

    /// <summary>
    /// 改成了没有匹配上的那一个的名字，那一条让开了。那里现在的就是改名的这一个，不能当成认不出来的，不然之后给它改名的通知就不算数了。
    /// </summary>
    /// <param name="isStillThere">没有匹配上的那一个不是删掉了，是改成了另一部作品的名字，那一部删掉了，记录还占着。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkRenamedToTheNameOfAnUnmatchedOne_IsRecognisedThere(bool isStillThere)
    {
        var (unmatched, work, gone) = (Write(At("A.mp3"), "没有匹配上的"), Write(At("B.mp3"), "作品"), At("C.mp3"));
        if (!FileIdentity.IsProof(FileIdentity.Read(work))) return; // FAT 和 exFAT 上编号会给别的文件用，看不出是谁
        await Use<FilesService>().RunAsync(s => s.IdentifyForPreviewAsync(unmatched, options: null));
        await ImportAsync(work, "作品");
        if (isStillThere)
        {
            await ImportAsync(Write(gone, "删掉了的"), "删掉了的");
            Write(At("占着编号的.txt"), "有的系统马上又会用到删掉的那一个的编号");
            File.Delete(gone);
            File.Move(unmatched, gone);
        }
        else File.Delete(unmatched);
        File.Move(work, unmatched);
        var found = await FollowAsync();
        Assert.Equal(isStillThere ? ["A.mp3 = 作品", "C.mp3 = 删掉了的"] : ["A.mp3 = 作品"], await RowsAsync());
        Assert.Empty(found.Strangers.Concat(found.Replaced));
    }

    /// <summary>
    /// 没有在监视，改了名，还没有扫描，用户就照新的名字识别过，没有匹配上，登记成了另一条。那一条记着的只有一个名字，让开，原来的跟过去。有结果的、用户改过类型的认不准该留哪一条，都不动。
    /// </summary>
    /// <param name="again">照新的名字登记的那一条：没有匹配上，改过类型，还是有候选。</param>
    /// <param name="isRenamedAgain">之后又改了一次名，两条都不在原处了。</param>
    /// <param name="storage">reused name 是 exFAT、Windows 上看到的 Samba，标识证明不了是同一个。number 是改了名之后重新挂载过、编号全变了的网络盘，只剩创建时间对得上。见 <see cref="RenameFixture.Mount"/>。</param>
    [Theory]
    [InlineData("unmatched", false)]
    [InlineData("unmatched", true)]
    [InlineData("changed", false)]
    [InlineData("matched", false)]
    [InlineData("unmatched", false, "reused name")]
    [InlineData("changed", false, "reused name")]
    [InlineData("matched", false, "reused name")]
    [InlineData("unmatched", true, "reused name")]
    [InlineData("unmatched", false, "number")]
    [InlineData("unmatched", true, "number")]
    [InlineData("matched", false, "number")]
    public async Task WorkIdentifiedByItsNewNameBeforeTheScan_TheRecordFollows(string again, bool isRenamedAgain, string storage = "")
    {
        var (work, renamed, last) = (Write(At("A.mp3"), "作品"), At("B.mp3"), At("C.mp3"));
        if (!FileIdentity.IsProof(FileIdentity.Read(work)) || IsMac && storage.Length > 0 || storage == "number" && OperatingSystem.IsWindows()) return; // 要能证明是同一个文件，另外几种存储是模拟的
        if (storage.Length > 0) Mount(storage);
        await ImportAsync(work, "收藏的");
        File.Move(work, renamed);
        if (storage == "number") Mount(storage, again: true);
        if (again == "matched") await StageAsync(renamed, "又填了一遍的");
        else await Use<FilesService>().RunAsync(s => s.IdentifyForPreviewAsync(renamed, options: null));
        if (again == "changed") await Use<SourceService>().RunAsync(async s => { await s.SetCategoryAsync((await s.GetUnidentifiedAsync()).Single(), TopCategory.Game); return true; });
        var second = again == "matched" ? "B.mp3 = 又填了一遍的" : "B.mp3 = ";
        Assert.Equal(["A.mp3 = 收藏的", second], await RowsAsync());
        if (isRenamedAgain) File.Move(renamed, last);
        await ScanAllAsync();
        Assert.Equal(again != "unmatched" ? ["A.mp3 = 收藏的", second] : isRenamedAgain ? ["B.mp3 = ", "C.mp3 = 收藏的"] : ["B.mp3 = 收藏的"], await RowsAsync());
    }

    /// <summary>升级之前登记的，没有记过是哪个文件。之后在同一个文件夹里又登记过几部，只能说明那几部自己在这里，说明不了它。</summary>
    [Theory]
    [InlineData("")]
    [InlineData("书架")]
    public async Task OldWork_IsNotProvenByWorksAddedLater(string shelf)
    {
        var work = Write(At(shelf, "旧作品.mp3"), "旧作品");
        await ImportAsync(work, "旧作品");
        await ForgetRecordAsync(1);
        for (var i = 1; i <= 3; i++) await ImportAsync(Write(At(shelf, $"新作品 {i}.mp3"), $"新作品 {i}"), $"新作品 {i}");
        Assert.Equal([work], (await FollowAsync()).Strangers);
    }

    private Task<UnnoticedRenames.Result> FollowAsync() => Use<UnnoticedRenames>().RunAsync(s => s.FollowAsync(Folder, _ => false, default, isDoubtful: _ => true));

    /// <summary>
    /// 只改了大小写。不区分大小写的系统上，按登记的写法也找得到，标识也对，看不出来改过。记录不跟过去，扫描时就会登记成第二条。编号、入口、收藏和候选都不变。
    /// </summary>
    /// <param name="identity">升级之前登记的没有记过是哪个文件，看还是不是那么大。有的存储不提供标识，Windows 上的 FAT 和 exFAT 有标识也证明不了，看内容变没变。</param>
    [Theory]
    [InlineData("")]
    [InlineData("old record")]
    [InlineData("none")]
    [InlineData("reused place")]
    public async Task NamesChangedInCaseOnlyWhileNotRunning_AreFollowed(string identity)
    {
        var isCaseBlind = await ImportNamesAsync(identity);
        if (identity.Length > 0 && !isCaseBlind) return; // 区分大小写的，和别的改名一样，没有凭据就不跟
        var before = await ReadSourcesAsync(3);
        // 先改成别的名字再改回来。FAT32 和 exFAT 上直接只改大小写，磁盘上的写法可能不变
        void Respell(string from, string to) => Move((At(from.Split('/')), At("临时")), (At("临时"), At(to.Split('/'))));
        Respell("Some song.mp3", "SOME SONG.mp3");
        Respell("Some album", "SOME ALBUM");
        if (isCaseBlind) Respell("Some shelf", "SOME SHELF"); // 没有登记过的架子和里面的一起改了
        if (isCaseBlind) Respell("SOME SHELF/Some album", "SOME SHELF/SOME ALBUM");
        await ReportAsync("只改了大小写之后");
        if (FileIdentity.IsProof(FileIdentity.Read(At("SOME SONG.mp3")))) Assert.Equal("SOME SONG.mp3", Listed("SOME SONG.mp3"));
        await StartUpAsync();
        var (tasks, metadata) = (Root.GetRequiredService<UnifiedTaskService>(), Root.GetRequiredService<TaskMetadataStore>());
        await tasks.ExecuteParentTaskAsync(Assert.Single(metadata.GetActiveTaskIds()), null);
        foreach (var id in metadata.GetActiveTaskIds().Where(id => metadata.Find(id)?.Task is SingleSourceIdentificationTask).ToArray()) await tasks.ExecuteTaskAsync(id, null);
        var (song, album) = (Listed("SOME SONG.mp3"), Listed("SOME ALBUM"));
        Registered[] expected = [before[0] with { Path = song, Entry = song }, before[1] with { Path = album, Entry = album + "/01.mp3" }, before[2] with { Path = Listed(isCaseBlind ? "SOME SHELF/SOME ALBUM" : "Some shelf/Some album") }];
        await UntilRowsAsync($"{song} = 单曲", $"{album} = 专辑", $"{expected[2].Path} = 架子上的");
        Assert.Equal(expected, await ReadSourcesAsync(4));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 存储断开了，露出来的挂载点里有一个只有大小写不一样的。或者删掉之后又放进来一个。不区分大小写时按原来的写法也找得到，可是内容是别的：原来的位置、入口、收藏和候选都不动，新的自己登记。
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("old record")]
    [InlineData("none")]
    [InlineData("reused place")]
    public async Task AnotherWithTheCaseChanged_DoesNotTakeTheRecord(string identity)
    {
        if (!await ImportNamesAsync(identity)) return;
        var before = await ReadSourcesAsync(3);
        void Put()
        {
            Write(At("SOME SONG.mp3"), "完全不一样的另一首，比原来的长得多");
            Write(At("SOME ALBUM", "01.mp3"), "另一张专辑里的，也长得多");
            Write(At("SOME SHELF", "SOME ALBUM", "01.mp3"), "另一个架子上的，也长得多");
        }
        MoveFolder(Folder, Folder + "-detached");
        Put();
        await FollowAsync();
        Assert.Equal(before, await ReadSourcesAsync(3));
        MoveFolder(Folder, Folder + "-mount");
        MoveFolder(Folder + "-detached", Folder);
        await FollowAsync();
        Assert.Equal(before, await ReadSourcesAsync(3));

        Write(At("占着编号的.txt"), "有的系统马上又会用到删掉的那一个的编号"); // 先建好，编号就不会用到删掉的那一个的
        DeleteFolder(At("Some album"));
        DeleteFolder(At("Some shelf"));
        File.Delete(At("Some song.mp3"));
        Put();
        await ReportAsync("换成只有大小写不一样的另一个之后");
        await FollowAsync();
        Assert.Equal(before, await ReadSourcesAsync(3));
        await Use<FilesService>().RunAsync(s => s.IdentifyDiscoveredAsync(At("SOME SONG.mp3"), new IdentificationOptions(), 0));
        await ExecuteQueuedAsync();
        Assert.Equal(before, await ReadSourcesAsync(3));
        Assert.Equal(["SOME SONG.mp3 = ", "Some album = 专辑", "Some shelf/Some album = 架子上的", "Some song.mp3 = 单曲"], (await RowsAsync()).Order(StringComparer.Ordinal));
    }

    /// <summary>同上，FAT32 上改一次名，文件夹自己的编号就变，只能靠里面的认。之后又改了一次名的，没有匹配上的那一条和原来的都像是到了最后的名字上，跟过去的是原来的，不能当作分不清。</summary>
    [Fact]
    public async Task AlbumIdentifiedByItsNewNameAndRenamedAgain_TheRecordFollows()
    {
        var song = Write(At("A", "01.mp3"), "作品");
        if (!FileIdentity.IsProof(FileIdentity.Read(song)) || IsMac) return;
        Mount("renumbered folders");
        await ImportAsync(At("A"), "收藏的");
        MoveFolder(At("A"), At("B"));
        await Use<FilesService>().RunAsync(s => s.IdentifyForPreviewAsync(At("B"), options: null));
        Assert.Equal(["A = 收藏的", "B = "], await RowsAsync());
        MoveFolder(At("B"), At("C"));
        await ScanAllAsync();
        Assert.Equal(["B = ", "C = 收藏的"], await RowsAsync());
    }

    /// <summary>原来的删掉了，又放进来只有大小写不一样的另一个，没有匹配上。核对的时候正好看不出还是不是原来的，不能把后来的这一条去掉。</summary>
    [Fact]
    public async Task SourceThatCannotBeCompared_DoesNotReplaceTheUnmatchedOne()
    {
        await ImportAsync(Write(At("Some song.mp3"), "原来的"), "单曲");
        if (!Path.Exists(At("SOME SONG.mp3"))) return;
        Write(At("占着编号的.txt"), "有的系统马上又会用到删掉的那一个的编号");
        File.Delete(At("Some song.mp3"));
        Write(At("SOME SONG.mp3"), "后来放进来的另一首，没有匹配上");
        await Use<FilesService>().RunAsync(s => s.IdentifyDiscoveredAsync(At("SOME SONG.mp3"), new IdentificationOptions(), 0));
        await ExecuteQueuedAsync();
        string[] rows = ["SOME SONG.mp3 = ", "Some song.mp3 = 单曲"];
        Assert.Equal(rows, (await RowsAsync()).Order(StringComparer.Ordinal));
        _storage.Alter = (path, found) => string.Equals(path, At("Some song.mp3"), StringComparison.OrdinalIgnoreCase) ? found with { State = PathState.Unknown, Identity = null } : found;
        await FollowAsync();
        _storage.Alter = null;
        await FollowAsync();
        Assert.Equal(rows, (await RowsAsync()).Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// 只改了大小写，核对的时候正好看不出还是不是它：读不到、读不到标识，或者升级之前的旧记录要比入口的内容，别的程序又占着。还是那个位置，记录照新的写法改过来，凭据不动。
    /// 不改的话，扫描会当成新的作品又登记一条，之后再改名，记录也跟不过去。
    /// </summary>
    /// <param name="when">什么时候改的：开始监视之前，正在监视，或者没有在监视、用户只扫描一次。</param>
    [Theory]
    [InlineData("Some album", "SOME ALBUM", "no identity", "before watching")]
    [InlineData("Some song.mp3", "SOME SONG.mp3", "no identity", "not watched")]
    [InlineData("Some album", "SOME ALBUM", "unreadable", "before watching")]
    [InlineData("Some song.mp3", "SOME SONG.mp3", "unreadable", "not watched")]
    [InlineData("Some album", "SOME ALBUM", "old record", "before watching")]
    [InlineData("Some album", "SOME ALBUM", "old record", "not watched")]
    [InlineData("Some album", "SOME ALBUM", "old record", "watched")]
    public async Task SourceRespelledWhileItCannotBeCompared_IsFollowed(string from, string to, string why, string when)
    {
        var (time, song) = (DateTime.UtcNow.AddDays(-3), from.EndsWith(".mp3") ? "" : "01.mp3");
        string Main(string name) => At(name, song).TrimEnd(Path.DirectorySeparatorChar);
        File.SetLastWriteTimeUtc(Write(Main(from), "作品里的"), time);
        if (!Path.Exists(At(to)) || when == "watched" && !CanRespell()) return; // 区分大小写的，和别的改名一样
        await ImportAsync(At(from), "作品");
        await FavoriteAllAsync();
        if (why == "old record") await ForgetRecordAsync(1);
        await ChooseAsync(1, Main(from));
        if (why == "old record")
        {
            MoveFolder(At(from), Folder + "-旧硬盘"); // 整个库拷到了新硬盘，标识都变了
            File.SetLastWriteTimeUtc(Write(Main(from), "作品里的"), time);
        }
        var before = (await ReadSourcesAsync(1))[0];
        Registered At1(string name) => before with { Path = name, Entry = $"{name}/{song}".TrimEnd('/') };
        if (when == "watched")
        {
            Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
            await Monitor.AlignAsync(Folder, again: false, default);
        }
        var looking = when == "watched" ? _storage.PauseAt(At(to)) : null;
        if (looking == null) Move((At(from), At("临时")), (At("临时"), At(to))); else MoveFolder(At(from), At(to));
        if (looking != null) await looking.Reached;
        if (why != "old record") _storage.Alter = (path, found) => !string.Equals(path, At(from), StringComparison.OrdinalIgnoreCase) ? found
            : why == "unreadable" ? found with { State = PathState.Unknown, Identity = null } : found with { Identity = null };
        using (why == "old record" ? new FileStream(Main(to), FileMode.Open, FileAccess.Read, FileShare.None) : null)
        {
            looking?.Continue();
            if (when == "before watching") Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
            await (when == "watched" ? UntilRowsAsync(to + " = 作品") : ScanAllAsync());
            Assert.Equal([At1(to)], await ReadSourcesAsync(2));
            Assert.Empty(await FindBeingRenamedAsync());
        }
        _storage.Alter = null;
        await ScanAllAsync();
        Assert.Equal([At1(to)], await ReadSourcesAsync(2));
        if (when == "not watched") return;
        await RenameAsync((to, "新的名字"));
        await UntilRowsAsync("新的名字 = 作品");
        Assert.Equal([At1("新的名字")], (await ReadSourcesAsync(2)).Select(source => source with { Rest = before.Rest })); // 旧记录这时认准了，会记下是哪一个
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 直接只改大小写，没有经过别的名字。FAT 和 exFAT 上这样改不起作用，磁盘上还是原来的写法，系统说不说改了都有可能。不管改没改成、有没有通知，都只有原来的那一条，写法和磁盘上的一样，编号、入口和收藏不变。
    /// </summary>
    /// <param name="notice">real 是系统自己说。told in vain 是说改了，磁盘上却没有变。untold 是改了没有说。not watched 是没有在监视。</param>
    [Theory]
    [InlineData("Some album", "SOME ALBUM", "real")]
    [InlineData("Some album", "SOME ALBUM", "told in vain")]
    [InlineData("Some album", "SOME ALBUM", "untold")]
    [InlineData("Some album", "SOME ALBUM", "not watched")]
    [InlineData("Écho.mp3", "écho.mp3", "real")]
    [InlineData("Écho.mp3", "écho.mp3", "told in vain")]
    [InlineData("Écho.mp3", "écho.mp3", "untold")]
    [InlineData("Écho.mp3", "écho.mp3", "not watched")]
    public async Task SourceRespelledDirectly_KeepsItsOnlyRecord(string from, string to, string notice)
    {
        var song = from.EndsWith(".mp3") ? At(from) : At(from, "01.mp3");
        Write(song, "作品里的");
        if (!Path.Exists(At(to))) return; // 区分大小写的，和别的改名一样
        await ImportAsync(At(from), "作品");
        await ChooseAsync(1, song);
        await FavoriteAllAsync();
        var before = (await ReadSourcesAsync(1))[0];
        _storage.IsSilent = notice is "told in vain" or "untold";
        if (notice != "not watched")
        {
            Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
            await Monitor.AlignAsync(Folder, again: false, default);
        }
        if (notice == "told in vain") _storage.Silent!.Rename(from, to);
        else MoveFolder(At(from), At(to));
        await Task.Delay(Settled);
        await ExecuteQueuedAsync();
        if (notice == "told in vain") Assert.Equal([before], await ReadSourcesAsync(2)); // 不能改成磁盘上没有的写法
        await ReportAsync("直接只改了大小写之后");
        await ScanAllAsync();
        Assert.Equal([before with { Path = Listed(to), Entry = before.Entry!.Replace(from, Listed(to)) }], await ReadSourcesAsync(2));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 没有在监视的文件夹里，登记过的只改了大小写，用户又单独点了它。先把记录对过来，不能登记成第二条。改了写法的也可能是上面的架子，也不只是英文字母才分大小写。
    /// FAT32 上改成符合 8.3 的名字（SONG.mp3），系统可能还原成以前的长文件名，磁盘上还是原来的写法，说的也是同一个。
    /// </summary>
    [Theory]
    [InlineData("Some song.mp3", "SOME SONG.mp3", "queue")]
    [InlineData("Some song.mp3", "SOME SONG.mp3", "preview")]
    [InlineData("Some song.mp3", "SOME SONG.mp3", "manual")]
    [InlineData("Some shelf/Song.mp3", "SOME SHELF/Song.mp3", "queue")]
    [InlineData("Some shelf/2026/Some song.mp3", "SOME SHELF/2026/SOME SONG.mp3", "preview")]
    [InlineData("Some shelf/Song.mp3", "SOME SHELF/Song.mp3", "manual")]
    [InlineData("Some shelf/2026/Song.mp3", "SOME SHELF/2026/SONG.mp3", "queue")]
    [InlineData("Some shelf/2026/Song.mp3", "SOME SHELF/2026/SONG.mp3", "preview")]
    [InlineData("Some shelf/2026/Song.mp3", "SOME SHELF/2026/SONG.mp3", "manual")]
    [InlineData("Écho.mp3", "écho.mp3", "queue")]
    [InlineData("Écho.mp3", "écho.mp3", "preview")]
    [InlineData("Écho.mp3", "écho.mp3", "manual")]
    [InlineData("Ёлка/Песня.mp3", "ЁЛКА/Песня.mp3", "preview")]
    [InlineData("Some µ song.mp3", "SOME µ SONG.mp3", "preview")]
    public async Task RespelledSourceThatIsPicked_IsNotRegisteredTwice(string from, string to, string how)
    {
        string At1(string name) => At(name.Split('/'));
        await ImportAsync(Write(At1(from), "一首歌"), "单曲");
        // 区分大小写的，和别的改名一样：有标识才认得出来，也只在原来的那个文件夹里找
        if (!File.Exists(At1(to)) && !(FileIdentity.IsProof(FileIdentity.Read(At1(from))) && Path.GetDirectoryName(from) == Path.GetDirectoryName(to))) return;
        await FavoriteAllAsync();
        var before = (await ReadSourcesAsync(1))[0];
        for (var (old, name) = (from, to); name.Length > 0; (old, name) = (Path.GetDirectoryName(old)!, Path.GetDirectoryName(name)!)) // 从里往外，一级一级地改
        {
            var place = Path.Combine(Path.GetDirectoryName(At1(old))!, Path.GetFileName(name));
            if (Path.GetFileName(old) != Path.GetFileName(name)) Move((At1(old), At("临时")), (At("临时"), place));
        }
        await ReportAsync("改了写法之后，磁盘上实际是 " + Listed(to));
        await Use<FilesService>().RunAsync(async s =>
        {
            if (how == "queue") await s.IdentifySingleMedia(At1(to));
            else if (how == "preview") Assert.Equal(("单曲", null), await PreviewAsync(s, At1(to)));
            else Assert.Equal(1, (await s.BeginManualAddAsync(At1(to))).ExistingMediaId);
            return true;
        });
        await ExecuteQueuedAsync();
        Assert.Equal([before with { Path = Listed(to), Entry = Listed(to) }], await ReadSourcesAsync(2));
    }

    /// <returns>已经入库的标题，或者没有识别成的原因。</returns>
    private static async Task<(string? Title, string? Failure)> PreviewAsync(FilesService files, string path) =>
        await files.IdentifyForPreviewAsync(path, new IdentificationOptions()) is var preview ? (preview.Media?.Title, preview.FailureMessage) : default;

    /// <summary>
    /// 没有在监视的时候专辑改了名，里面单独登记过一首。旁边早就有另一个文件，和它在同一个瞬间建好，一样大，修改时间也一样，标识有一半对得上。
    /// 改了名的专辑里对应的那一首证明得了，先用它，不能让旁边碰巧像它的抢先。
    /// </summary>
    [Fact]
    public async Task SongInARenamedAlbum_IsProvenBeforeWeakerEvidenceIsTried()
    {
        _storage.Alter = (_, found) => found.Identity?.Split(':', 4) is { } parts ? found with { Identity = $"{parts[0]}:{parts[1]}:{parts[2]}:5f000000:0" } : found;
        var time = DateTime.UtcNow.AddDays(-9);
        File.SetLastWriteTimeUtc(Write(At("专辑", "01.mp3"), "专辑里的，长一些"), time);
        File.SetLastWriteTimeUtc(Write(At("专辑", "02.mp3"), "登记过的"), time);
        File.SetLastWriteTimeUtc(Write(At("别的.mp3"), "不相干的"), time);
        await ImportAsync(At("专辑"), "专辑");
        await ImportAsync(At("专辑", "02.mp3"), "单曲");
        MoveFolder(At("专辑"), At("B"));
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        Assert.Equal(["B = 专辑", "B/02.mp3 = 单曲"], await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    private Task RemoveFromListAsync()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Root.GetRequiredService<ConfigStore>().ConfigPath)!); // 列表要写进配置文件
        return Root.GetRequiredService<WatchFolderService>().RemoveAsync(Folder);
    }

    /// <summary>
    /// 扫描的文件夹给成了另一种写法：监视的那一个从上一级点进来，盘符或者名字的大小写不一样，或者是里面登记过的架子。用的还是登记的写法，不能把里面的全部又登记一遍。
    /// </summary>
    /// <param name="shelf">扫描的是监视文件夹里的这个架子。为空时是监视文件夹自己。</param>
    [Theory]
    [InlineData("", true)]
    [InlineData("", false)]
    [InlineData("Some shelf", true)]
    public async Task FolderScannedInAnotherSpelling_IsNotRegisteredAgain(string shelf, bool isWatched)
    {
        var folder = Path.TrimEndingDirectorySeparator(At(shelf));
        await ImportAsync(Path.GetDirectoryName(Write(Path.Combine(folder, "Show", "01.mp3"), "一"))!, "专辑");
        await ImportAsync(Write(Path.Combine(folder, "Song.mp3"), "二"), "单曲");
        Write(Path.Combine(folder, "New.mp3"), "没有登记过的");
        var other = Path.Combine(Path.GetDirectoryName(folder)!, SourcePresence.FlipCase(Path.GetFileName(folder)));
        if (!Directory.Exists(other)) return;
        if (!isWatched) await RemoveFromListAsync();
        await ScanAllAsync(other);
        var prefix = shelf.Length > 0 ? shelf + "/" : "";
        Assert.Equal(new[] { prefix + "New.mp3 = ", prefix + "Show = 专辑", prefix + "Song.mp3 = 单曲" }.Order(), await RowsAsync());
    }

    /// <summary>
    /// 监视列表里外面那一层是另一种写法，里面的架子以前照磁盘上的写法扫描过，都登记好了。给的就是登记的写法，不能换成外面那一层的，不然全部又登记一遍。
    /// </summary>
    /// <param name="how">scan 是再扫描一次，watch 是加进监视列表，song 是架子自己也在监视，添加里面的一首。</param>
    [Theory]
    [InlineData("scan")]
    [InlineData("watch")]
    [InlineData("song")]
    public async Task SpellingAlreadyInUse_IsKept(string how)
    {
        var (config, other) = (Root.GetRequiredService<Config>(), Path.Combine(Path.GetDirectoryName(Folder)!, SourcePresence.FlipCase(Path.GetFileName(Folder))));
        if (!Directory.Exists(other)) return;
        config.Source.WatchFolders = how == "song" ? [other, At("Shelf")] : [];
        if (how != "song") await ImportAsync(Path.GetDirectoryName(Write(At("Shelf", "Show", "01.mp3"), "一"))!, "专辑");
        await ImportAsync(Write(At("Shelf", "Song.mp3"), "二"), "单曲");
        if (how != "song") config.Source.WatchFolders = [other];
        Directory.CreateDirectory(Path.GetDirectoryName(Root.GetRequiredService<ConfigStore>().ConfigPath)!);
        if (how == "watch") Assert.Equal(At("Shelf"), await Root.GetRequiredService<WatchFolderService>().AddAsync(At("Shelf")));
        await ScanAllAsync(At("Shelf"));
        Assert.Equal(how == "song" ? ["Shelf/Song.mp3 = 单曲"] : ["Shelf/Show = 专辑", "Shelf/Song.mp3 = 单曲"], await RowsAsync());
    }

    /// <summary>没有在监视。架子扫描过，之后从另一种写法的架子里添加新的一首，再扫描一次，不能有两条。</summary>
    [Fact]
    public async Task SongAddedThroughAnotherSpellingOfTheShelf_IsRegisteredOnce()
    {
        Root.GetRequiredService<Config>().Source.WatchFolders = [];
        await ImportAsync(Write(At("Some shelf", "Song.mp3"), "一"), "单曲");
        Write(At("Some shelf", "New.mp3"), "二");
        if (!Directory.Exists(At("SOME SHELF"))) return;
        await StageAsync(At("SOME SHELF", "New.mp3"), "新的");
        await ScanAllAsync(At("Some shelf"));
        Assert.Equal(["Some shelf/New.mp3 = 新的", "Some shelf/Song.mp3 = 单曲"], await RowsAsync());
    }

    /// <summary>同上，移出监视列表之后，又用另一种写法加了回来。写进配置的还是登记的写法，里面的改名照样跟得上，也不会又登记一遍。区分大小写的系统上是另一个文件夹，不换。</summary>
    [Fact]
    public async Task WatchFolderAddedAgainInAnotherSpelling_KeepsTheRegisteredOne()
    {
        await ImportAsync(Path.GetDirectoryName(Write(At("专辑", "01.mp3"), "专辑里的"))!, "专辑");
        var (folders, other) = (Root.GetRequiredService<WatchFolderService>(), Path.Combine(Path.GetDirectoryName(Folder)!, SourcePresence.FlipCase(Path.GetFileName(Folder))));
        var isSamePlace = Directory.Exists(other);
        if (!isSamePlace) Directory.CreateDirectory(other);
        await RemoveFromListAsync();
        var added = await folders.AddAsync(other);
        Assert.Equal(isSamePlace ? Folder : other, added);
        if (!isSamePlace) return;
        Assert.True(await Monitor.StartAsync(added, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(added, again: false, default);
        await RenameAsync(("专辑", "B"));
        await UntilRowsAsync("B = 专辑");
        await StageAsync(Path.Combine(other, Path.GetFileName(Write(At("新的.mp3"), "新放进来的"))), "新的"); // 单独添加的也照监视文件夹的写法登记
        Assert.Equal(["B = 专辑", "新的.mp3 = 新的"], await RowsAsync());
        await Monitor.StopAsync(added);
    }

    /// <summary>磁盘上没有改过，登记的是等着确认的候选，用户又用另一种写法添加了一次。换的是原来那一条上的候选，没有多出来一条。</summary>
    /// <param name="identity">存储的标识，见 <see cref="RenameFixture.Mount"/>。</param>
    [Theory]
    [InlineData("")]
    [InlineData("none")]
    [InlineData("reused name")]
    public async Task CandidateAddedAgainInAnotherSpelling_IsReplaced(string identity)
    {
        Mount(identity);
        await StageAsync(Write(At("Some song.mp3"), "一首歌"), "旧候选");
        if (!File.Exists(At("SOME SONG.mp3"))) return;
        await StageAsync(At("SOME SONG.mp3"), "新候选");
        Assert.Equal((1, "Some song.mp3"), Assert.Single((await ReadSourcesAsync(9)).Select(source => (source.Id, source.Path))));
        Assert.Equal(["Some song.mp3 = 新候选"], await RowsAsync());
    }

    /// <summary>登记过的和用户给的只有大小写不一样，现在读不到，看不出是不是同一个。不能就当作新的登记，说明原因。读得到之后，同一个位置的用原来那一条，区分大小写的系统上另一个文件自己登记。</summary>
    /// <param name="isAway">存储没有接上，露出来的挂载点里什么都没有，系统说的是没有这个名字。不然是读的时候报错。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SourcePickedInAnotherSpelling_IsNotRegisteredUntilItCanBeRead(bool isAway)
    {
        await ImportAsync(Write(At("Écho.mp3"), "一首歌"), "单曲");
        var isSamePlace = File.Exists(At("écho.mp3"));
        if (!isSamePlace)
        {
            File.Move(At("Écho.mp3"), Folder + "-拿走的.mp3"); // 两个都列得出来的，不用看就知道不是同一个
            Write(At("écho.mp3"), "另一首歌");
        }
        if (isAway)
        {
            MoveFolder(Folder, Folder + "-detached");
            Directory.CreateDirectory(Folder);
        }
        else _storage.Failing = path => path == At("écho.mp3") ? new IOException("网络断了一下") : null;
        await Use<FilesService>().RunAsync(async s =>
        {
            Assert.Contains("看不出是不是同一个", (await PreviewAsync(s, At("écho.mp3"))).Failure);
            Assert.Contains("看不出是不是同一个", (await Assert.ThrowsAsync<MediaConflictException>(() => s.IdentifySingleMedia(At("écho.mp3")))).Message);
            Assert.Contains("看不出是不是同一个", (await Assert.ThrowsAsync<MediaConflictException>(() => s.BeginManualAddAsync(At("écho.mp3")))).Message);
            return true;
        });
        Assert.Equal(["Écho.mp3 = 单曲"], await RowsAsync());
        _storage.Failing = null;
        if (isAway) Move((Folder, Folder + "-mount"), (Folder + "-detached", Folder));
        Assert.Equal(isSamePlace ? 1 : null, (await Use<FilesService>().RunAsync(s => s.BeginManualAddAsync(At("écho.mp3")))).ExistingMediaId);
    }

    /// <summary>
    /// 区分大小写的系统上，没有登记过的架子改成了只有大小写不一样的名字，没有在监视。那是另一个位置：用户点里面的歌时，没有动过的先跟过去，找得到它的资料；
    /// 换过内容、认不出来的按现在的位置识别，不能去找登记的那个已经没有了的位置。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SongInAShelfThatIsRespelledOnACaseSensitiveStorage_IsFoundWhereItIs(bool isReplaced)
    {
        var song = Write(At("Some shelf", "Song.mp3"), "一首歌");
        await ImportAsync(song, "单曲");
        if (Path.Exists(At("SOME SHELF"))) return;
        if (isReplaced) Retag(song);
        MoveFolder(At("Some shelf"), At("SOME SHELF"));
        var (title, failure) = await Use<FilesService>().RunAsync(s => PreviewAsync(s, At("SOME SHELF", "Song.mp3")));
        if (isReplaced) Assert.Null(title);
        else Assert.Equal("单曲", title);
        Assert.DoesNotContain("找不到", failure ?? "");
        Assert.Equal(isReplaced ? ["SOME SHELF/Song.mp3 = ", "Some shelf/Song.mp3 = 单曲"] : ["SOME SHELF/Song.mp3 = 单曲"], (await RowsAsync()).Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// 区分大小写的系统上，同一个文件夹里正好有两个只有大小写不一样的，不能当成不区分。旧记录的名字没有了，旁边有一个只有大小写不一样的、现在读不到，那是另一个名字，不能照着改写法。
    /// </summary>
    [Fact]
    public async Task FolderWithBothSpellings_IsCaseSensitive()
    {
        await ImportAsync(Path.GetDirectoryName(Write(At("Album", "01.mp3"), "专辑"))!, "专辑");
        await ForgetRecordAsync(1);
        await ImportAsync(Write(At("X.mp3"), "大写的"), "大写");
        if (File.Exists(At("x.MP3"))) return;
        Write(At("x.MP3"), "小写的");
        var before = await ReadSourcesAsync(2);
        MoveFolder(At("Album"), At("album"));
        _storage.Alter = (path, found) => path == At("album") ? new(PathState.Unknown, IsFolder: true, Identity: null) : found;
        await FollowAsync();
        Assert.Equal(before, await ReadSourcesAsync(2));
    }

    /// <summary>区分大小写的系统上，只有大小写不一样的是两个文件。登记过一个，再添加另一个，各有各的记录。</summary>
    [Theory]
    [InlineData("Écho.mp3", "écho.mp3")]
    [InlineData("Song.mp3", "SONG.mp3")]
    [InlineData("Some shelf/Song.mp3", "SOME SHELF/Song.mp3")]
    public async Task AnotherFileWithTheCaseChanged_IsRegisteredOnItsOwn(string registered, string other)
    {
        string At1(string name) => At(name.Split('/'));
        await ImportAsync(Write(At1(registered), "一首歌"), "单曲");
        if (File.Exists(At1(other))) return;
        Write(At1(other), "另一首歌");
        Assert.Null((await Use<FilesService>().RunAsync(s => s.IdentifyForPreviewAsync(At1(other), new IdentificationOptions()))).Media);
        await ImportAsync(At1(other), "另一首");
        Assert.Equal(new[] { registered + " = 单曲", other + " = 另一首" }.Order(), await RowsAsync());
    }

    /// <summary>
    /// 磁盘上没有改过，用户给的是另一种写法。或者改了写法的是监视文件夹自己，用户从上一级点进来。登记的写法都不用改，说的就是登记过的那一个，不能又登记一条。
    /// FAT32 上改成符合 8.3 的名字，系统可能还原成以前的长文件名，看上去改过，磁盘上还是原来的写法。
    /// </summary>
    /// <param name="changed">存储的标识，见 <see cref="RenameFixture.Mount"/>。reused name 是 FAT 那样证明不了的，none 是没有标识。</param>
    /// <param name="since">登记之后：retagged 是改过标签，标识证明不了时看不出还是不是它。old record 是升级之前登记的，没有记过是哪个文件。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(false, "reused name")]
    [InlineData(false, "none")]
    [InlineData(false, "", "retagged")]
    [InlineData(false, "reused name", "retagged")]
    [InlineData(false, "none", "retagged")]
    [InlineData(false, "", "old record")]
    [InlineData(false, "", "old record, retagged")]
    [InlineData(true, "", "retagged")]
    [InlineData(true, "", "old record")]
    public async Task RegisteredSourcePickedInAnotherSpelling_IsTheSameOne(bool isWatchedFolder, string changed = "", string since = "")
    {
        Mount(changed);
        await ImportAsync(Write(At("Some song.mp3"), "一首歌"), "单曲");
        if (!File.Exists(At("SOME SONG.mp3")) || isWatchedFolder && !CanRespell()) return;
        if (since.Contains("old record")) await ForgetRecordAsync(1);
        if (since.Contains("retagged")) Retag(At("Some song.mp3"));
        var picked = At("SOME SONG.mp3");
        if (isWatchedFolder)
        {
            Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
            var respelled = Path.Combine(Path.GetDirectoryName(Folder)!, Path.GetFileName(Folder).ToUpperInvariant());
            MoveFolder(Folder, respelled);
            picked = Path.Combine(respelled, "Some song.mp3");
        }
        await Use<FilesService>().RunAsync(async s =>
        {
            await s.IdentifySingleMedia(picked);
            Assert.Equal(("单曲", null), await PreviewAsync(s, picked));
            Assert.Equal(1, (await s.BeginManualAddAsync(picked)).ExistingMediaId);
            return true;
        });
        await ExecuteQueuedAsync();
        Assert.Equal(["Some song.mp3 = 单曲"], await RowsAsync());
        if (isWatchedFolder) await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 原来的专辑删掉了，记录还在。又建了一个只有大小写不一样的文件夹，还没有往里放东西。空着的不是它，不能把记录改过去，不然放进来的另一部就算在原来的收藏上了。
    /// </summary>
    /// <param name="when">空着的时候怎样看到它的。filled just now 是开始监视、正在核对的时候放进来的。</param>
    /// <param name="isOld">升级之前入库的旧记录。</param>
    [Theory]
    [InlineData("scanned", false)]
    [InlineData("scanned", true)]
    [InlineData("watching starts", false)]
    [InlineData("watching starts", true)]
    [InlineData("filled just now", false)]
    [InlineData("filled just now", true)]
    [InlineData("noticed", false)]
    [InlineData("noticed", true)]
    public async Task EmptyFolderWithAnotherSpelling_IsNotTheAlbumThatIsGone(string when, bool isOld)
    {
        Write(At("Some album", "01.mp3"), "作品里的");
        if (!Path.Exists(At("SOME ALBUM"))) return;
        Write(At("说明.log"), "x"); // 监视文件夹空着的，当作存储没有接上
        await ImportAsync(At("Some album"), "作品");
        await FavoriteAllAsync();
        if (isOld) await ForgetRecordAsync(1);
        var before = await ReadSourcesAsync(1);
        MoveFolder(At("Some album"), Folder + "-删掉的");
        var isStarting = when is "watching starts" or "filled just now";
        if (!isStarting) Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        Directory.CreateDirectory(At("SOME ALBUM"));
        var look = when == "filled just now" ? _storage.PauseWhen(found => found.State == PathState.Unknown, At("SOME ALBUM")) : null; // 看到它空着、还没有决定跟不跟的时候
        if (isStarting) Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        else if (when == "scanned") await ScanAllAsync();
        else await Task.Delay(Settled);
        if (look != null)
        {
            await look.Reached;
            Write(At("SOME ALBUM", "另一部.mp3"), new string('z', 4321));
            look.Continue();
        }
        if (isStarting) await Monitor.AlignAsync(Folder, again: false, default);
        await ExecuteQueuedAsync();
        Assert.Equal(before, (await ReadSourcesAsync(look == null ? 1 : 2)).Where(source => source.Id == 1));
        Write(At("SOME ALBUM", "另一部.mp3"), new string('z', 4321));
        await Task.Delay(Settled);
        await ScanAllAsync();
        Assert.Equal(before, (await ReadSourcesAsync(2)).Where(source => source.Id == 1));
        Assert.Equal(["SOME ALBUM = ", "Some album = 作品"], (await RowsAsync()).Order(StringComparer.Ordinal));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>入库之后存过档、改过标签，又只改了大小写。还是同一个文件夹，记录改成新的写法，不能又登记一条。</summary>
    /// <param name="isOld">升级之前入库的旧记录，只知道入库时有多大。</param>
    /// <param name="identity">存储提不提供标识。</param>
    [Theory]
    [InlineData(true, "")]
    [InlineData(true, "none")]
    [InlineData(false, "")]
    [InlineData(false, "none")]
    public async Task SourceChangedALittleThenRespelled_IsNotRegisteredTwice(bool isOld, string identity)
    {
        if (identity == "none") _storage.Alter = (_, found) => found with { Identity = null };
        var time = DateTime.UtcNow.AddDays(-9);
        for (var i = 1; i <= 5; i++) File.SetLastWriteTimeUtc(Write(At("Some game", $"data{i}.mp3"), new string('d', 10000 + i)), time.AddHours(i));
        if (!Path.Exists(At("SOME GAME"))) return;
        await ImportAsync(At("Some game"), "作品");
        await FavoriteAllAsync();
        if (isOld) await ForgetRecordAsync(1);
        File.AppendAllText(At("Some game", "data1.mp3"), new string('s', 50));
        File.AppendAllText(At("Some game", "data3.mp3"), "新的标签");
        Move((At("Some game"), At("临时")), (At("临时"), At("SOME GAME")));
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await ScanAllAsync();
        Assert.Equal(["SOME GAME = 作品"], await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 没有在监视的时候，没有登记过的架子只改了大小写，里面的歌又被改标签的软件换过一份，标识也变了。它自己的名字没有变，放着它的还是登记时的那个文件夹，记录跟着改写法，不能又登记一条。
    /// </summary>
    [Fact]
    public async Task RetaggedSongInARespelledShelf_IsStillTheSame()
    {
        Write(At("Some shelf", "Song.mp3"), "一首歌");
        if (!Path.Exists(At("SOME SHELF"))) return;
        await ImportAsync(At("Some shelf", "Song.mp3"), "单曲");
        await FavoriteAllAsync();
        var before = await ReadSourcesAsync(1);
        Retag(At("Some shelf", "Song.mp3"));
        Move((At("Some shelf"), At("临时")), (At("临时"), At("SOME SHELF")));
        await FollowAsync();
        Assert.Equal([before[0] with { Path = "SOME SHELF/Song.mp3", Entry = "SOME SHELF/Song.mp3" }], await ReadSourcesAsync(1));
    }

    /// <summary>专辑删掉了，又放进来一张只有大小写不一样的，里面有一首和单独登记过的同名，内容是别的。它的名字没有变，放着它的却是另一张专辑，记录不能跟着改过去。</summary>
    /// <param name="identity">old record 是单曲在升级之前就登记了，没有记过是哪个文件，换上来的又正好一样大。</param>
    [Theory]
    [InlineData("")]
    [InlineData("none")]
    [InlineData("reused place")]
    [InlineData("reused name")]
    [InlineData("old record")]
    public async Task SongInsideAnotherAlbumWithTheCaseChanged_DoesNotFollow(string identity)
    {
        var isOld = identity == "old record";
        if (!isOld) Mount(identity);
        Write(At("Some album", "01.mp3"), "专辑里的");
        if (!Path.Exists(At("SOME ALBUM"))) return;
        await ImportAsync(At("Some album"), "专辑");
        await ImportAsync(At("Some album", "01.mp3"), "单曲");
        await FavoriteAllAsync();
        if (isOld) await ForgetRecordAsync(2);
        if (isOld && !FileIdentity.IsProof(FileIdentity.Read(At("Some album")))) return; // 专辑自己也认不出来的，只能看大小
        var before = await ReadSourcesAsync(2);
        MoveFolder(At("Some album"), Folder + "-拿走的");
        Write(At("SOME ALBUM", "01.mp3"), isOld ? "别张上的" : "另一张专辑里的，完全不一样，也长得多");
        await FollowAsync();
        Assert.Equal(before, await ReadSourcesAsync(2));
    }

    /// <summary>
    /// 核对的那一下读不到标识，或者正好不在，接着列文件夹的时候又在原处了：别的程序占了一下，改了名又马上撤销。没有换过名字，记录不动，也不能一直停在那里：扫描和之后的改名都等着它。
    /// </summary>
    /// <param name="how">第一次看的时候怎样。</param>
    [Theory]
    [InlineData("专辑", "unreadable")]
    [InlineData("歌.mp3", "unreadable")]
    [InlineData("专辑", "away")]
    [InlineData("歌.mp3", "away")]
    public async Task SourceThatIsBackWhenItsFolderIsListed_HasNotMoved(string name, string how)
    {
        Write(At(name, name.EndsWith(".mp3") ? "" : "01.mp3").TrimEnd(Path.DirectorySeparatorChar), "作品");
        await ImportAsync(At(name), "作品");
        Write(At("说明.txt"), "x");
        var isSeen = false;
        if (how == "away") MoveFolder(At(name), Folder + "-拿走了");
        _storage.Failing = path =>
        {
            if (isSeen && path == Folder && !Path.Exists(At(name))) MoveFolder(Folder + "-拿走了", At(name));
            isSeen |= how == "away" && path == At(name);
            return null;
        };
        _storage.Alter = (path, found) =>
        {
            if (how == "away" || isSeen || path != At(name)) return found;
            isSeen = true;
            return found with { Identity = null };
        };
        var result = await Task.Run(FollowAsync).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(isSeen && Path.Exists(At(name)));
        Assert.Empty(result.Moved);
        Assert.Equal([name + " = 作品"], await RowsAsync());
    }

    /// <summary>登记一首歌、一张专辑和架子上的一张。前两个入了库、收藏了，专辑选过入口，最后一个等着确认。</summary>
    /// <returns>不区分大小写。</returns>
    private async Task<bool> ImportNamesAsync(string identity)
    {
        if (identity is "none" or "reused place") Mount(identity);
        await ImportAsync(Write(At("Some song.mp3"), "一首歌"), "单曲");
        await ImportAsync(Path.GetDirectoryName(Write(At("Some album", "01.mp3"), "专辑里的"))!, "专辑");
        await StageAsync(Path.GetDirectoryName(Write(At("Some shelf", "Some album", "01.mp3"), "架子上的"))!, "架子上的");
        await ChooseAsync(2, At("Some album", "01.mp3"));
        await FavoriteAllAsync();
        for (var id = 1; identity == "old record" && id <= 3; id++) await ForgetRecordAsync(id);
        return File.Exists(At("SOME SONG.MP3"));
    }

    /// <summary>按这个写法找得到的，磁盘上现在是什么写法。</summary>
    private string Listed(string path)
    {
        var at = Folder;
        foreach (var name in path.Split('/'))
            at = Directory.EnumerateFileSystemEntries(at).Where(entry => string.Equals(Path.GetFileName(entry), name, StringComparison.OrdinalIgnoreCase)).MaxBy(entry => Path.GetFileName(entry) == name)!;
        return Path.GetRelativePath(Folder, at).Replace('\\', '/');
    }

    /// <summary>
    /// 程序没有运行的时候换过名字，换成的名字只有大小写和别的登记过的不一样。认准了是哪一个的，照它现在的写法跟过去。看得出是另一个的，不当作原来那一个改了写法。
    /// FAT32 上换过名字的认不准，记录留在原处，打开的时候要说得出是谁的。
    /// </summary>
    [Fact]
    public async Task NamesSwappedWithTheCaseChanged_AreFollowed()
    {
        string[] names = ["Some song.mp3", "Some tune.mp3", "Some other.mp3", "Some gone.mp3"];
        string Content(string name) => $"{name} 里的" + new string('。', Array.IndexOf(names, name) * 100);
        foreach (var name in names) await ImportAsync(Write(At(name), Content(name)), name);
        Move((At("Some song.mp3"), At("临时")), (At("Some tune.mp3"), At("SOME SONG.mp3")), (At("临时"), At("SOME TUNE.mp3")), (At("Some other.mp3"), At("换了名字.mp3")));
        Write(At("后来的"), "后来放进来的另一个"); // 先建好，编号就不会用到删掉的那一个的
        File.Delete(At("Some gone.mp3"));
        MoveFolder(At("后来的"), At("SOME GONE.mp3"));
        await ReportAsync("换过名字之后");
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        var sources = await ReadSourcesAsync(4);
        if (FileIdentity.IsProof(FileIdentity.Read(At("SOME SONG.mp3")))) Assert.Equal(["SOME TUNE.mp3", "SOME SONG.mp3", "换了名字.mp3", "Some gone.mp3"], sources.Select(source => source.Path));
        else Assert.Equal("Some gone.mp3", sources[3].Path);
        foreach (var source in sources.Take(3))
        {
            var path = At(source.Path);
            if (!File.Exists(path) || File.ReadAllText(path) == Content(names[source.Id - 1])) continue;
            output.WriteLine($"第 {source.Id} 条留在 {source.Path}，那里是另一个");
            Assert.NotNull(await FindOccupantAsync(source.Id));
        }
        await Monitor.StopAsync(Folder);
    }

    /// <summary>区分大小写的系统上，只有大小写不一样的是两个文件。登记过的删掉了，记录不能改到另一个上，别的名字两种写法都有也一样。</summary>
    [Fact]
    public async Task NamesDifferingInCaseOnly_AreDifferentWorks()
    {
        await ImportAsync(Write(At("Song.mp3"), "一首歌"), "还在的");
        await ImportAsync(Write(At("Gone.mp3"), "另一首歌"), "删掉的");
        if (File.Exists(At("GONE.mp3"))) return;
        await ForgetRecordAsync(2);
        File.Delete(At("Gone.mp3"));
        foreach (var name in new[] { SourcePresence.FlipCase("Song.mp3"), "GONE.mp3" }) Write(At(name), $"{name} 是别的");
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        Assert.Equal(["Gone.mp3 = 删掉的", "Song.mp3 = 还在的"], await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 升级之前入库的没有记过是哪些文件。开始监视的时候不去把它们里面都列一遍，作品多、放在网络盘上时要好几分钟，这期间改名和扫描都要等。改了名的时候再看，还和入库时一样大的跟过去。
    /// </summary>
    [Fact]
    public async Task OldLibrary_IsNotListedWhenTheWatchStarts()
    {
        for (var i = 1; i <= 60; i++)
        {
            await ImportAsync(Path.GetDirectoryName(Write(At($"作品 {i}", "01.mp3"), $"作品 {i} 里的歌"))!, $"作品 {i}");
            await ForgetRecordAsync(i);
        }
        if (IsMac) await Task.Delay(2000); // 刚建好的，开始监听之后也会补发通知，等它过去
        var looks = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>(SourceDiscovery.PathComparer);
        _storage.Failing = path =>
        {
            if (path != Folder && SourcePresence.IsInside(Folder, path)) looks[path] = 0;
            return null;
        };
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        Assert.Empty(looks);
        MoveFolder(At("作品 1"), At("改过的名字"));
        await UntilAsync(async () => (await RowsAsync()).Contains("改过的名字 = 作品 1"));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>升级之前登记的候选，资料已经读不出来了，不知道识别时有多大，留在原处。和它放在一起的照常跟过去。</summary>
    [Fact]
    public async Task OldCandidateThatCannotBeRead_StaysWhereItWas()
    {
        foreach (var (name, id) in new[] { ("读不出来的", 1), ("好的", 2) })
        {
            await StageAsync(Path.GetDirectoryName(Write(At("架子", name, "01.mp3"), name))!, name);
            await ForgetRecordAsync(id);
        }
        await Use<MediaDbContext>().RunAsync(db => db.PendingIdentifications.Where(p => p.MediaSourceId == 1).ExecuteUpdateAsync(set => set.SetProperty(p => p.MediaBaseJson, "{")));
        Directory.SetLastWriteTimeUtc(At("架子"), DateTime.UtcNow.AddHours(-1)); // 改名之前早就在里面了
        if (IsMac) await Task.Delay(2000); // 刚建好的，开始监听之后也会补发通知，等它过去
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        MoveFolder(At("架子"), At("改过的架子"));
        await UntilAsync(async () => (await Use<MediaDbContext>().RunAsync(db => db.MediaSources.OrderBy(s => s.Id).Select(s => s.FullPath).ToListAsync()))
            .SequenceEqual([At("架子", "读不出来的"), At("改过的架子", "好的")]));
        await Monitor.StopAsync(Folder);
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

    public static IEnumerable<object[]> MountKinds() => Mounts.Select(changed => new object[] { changed });

    /// <param name="changed">启动程序换过之后标识怎么样，见 <see cref="RenameFixture.Mount"/>。文件夹还是自己的。</param>
    [Theory]
    [MemberData(nameof(MountKinds))]
    public async Task EntriesSwappedBetweenTwoGames_AreNotStartedForEachOther(string changed)
    {
        Mount(changed);
        var (first, second) = (At("游戏 A", "start.exe"), At("游戏 B", "start.exe"));
        foreach (var (id, game) in new[] { (1, "游戏 A"), (2, "游戏 B") })
        {
            Write(At(game, "game.data"), new string('x', game[^1] * 10));
            await ImportAsync(Path.GetDirectoryName(Write(At(game, "start.exe"), game.PadRight(game[^1])))!, game);
            await ChooseAsync(id, At(game, "start.exe"));
        }
        Mount(changed, again: true);
        async Task AssertAsync(Occupant? one, Occupant? other)
        {
            await ReportAsync("现在");
            Assert.Equal((one, other), (await Use<SourceService>().RunAsync(s => s.FindOccupantAsync(1)), await Use<SourceService>().RunAsync(s => s.FindOccupantAsync(2))));
        }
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

        // 从另一部移过来的，说一声。确实要用它，重新选一次就行。标识证明不了的，不说一定是那一部的
        File.Move(second, first, overwrite: true);
        await AssertAsync(new("游戏 B", IsEntryOnly: true, IsUnsure: changed != "" || !FileIdentity.IsProof(FileIdentity.Read(Folder))), null);
        await ChooseAsync(1, first);
        await AssertAsync(null, null);
    }

    public static IEnumerable<object[]> EntryKinds() => from identities in Mounts.Append("fixed") from isSameContent in new[] { false, true } select new object[] { identities, isSameContent };

    /// <summary>几部的启动程序一样大，修改时间也一样。先听标识的，标识说不清的看内容。两样都分不出来的，打开哪一个都一样。</summary>
    /// <param name="identities">fixed 是各有各的编号，创建时间却都一样，跟着文件走。别的见 <see cref="RenameFixture.Mount"/>。</param>
    [Theory]
    [MemberData(nameof(EntryKinds))]
    public async Task EntriesOfTheSameSizeAndTime_AreToldApart(string identities, bool isSameContent)
    {
        var isProven = identities == "fixed" || identities == "" && FileIdentity.IsProof(FileIdentity.Read(Folder)); // FAT32 和 exFAT 的标识跟着位置走，证明不了什么
        var isTold = isProven || !isSameContent;
        var time = DateTime.UtcNow.AddDays(-1);
        string[] games = ["游戏 A", "游戏 B", "游戏 C"];
        var entries = games.Select(game => At(game, "start.exe")).ToArray();
        var numbers = new Dictionary<string, int>();
        var count = 0;
        if (identities != "fixed") Mount(identities);
        else _storage.Alter = (path, found) => numbers.TryGetValue(path, out var number) ? found with { Identity = $"linux:1:{number:x}:5f000000:1" } : found;
        void Install(int game, string content)
        {
            File.Delete(entries[game]);
            File.SetLastWriteTimeUtc(Write(entries[game], content), time);
            numbers[entries[game]] = ++count;
        }
        void MoveEntries(params (string From, string To)[] steps)
        {
            foreach (var (from, to) in steps)
            {
                File.Move(from, to, overwrite: true);
                numbers.Remove(from, out var number);
                numbers[to] = number;
            }
        }
        void CopyEntry(int from, int to)
        {
            File.Delete(entries[to]);
            File.Copy(entries[from], entries[to]);
            File.SetLastWriteTimeUtc(entries[to], time);
            numbers[entries[to]] = ++count;
        }
        for (var i = 0; i < games.Length; i++)
        {
            Write(At(games[i], "game.data"), new string('x', 100 * (i + 1)));
            Install(i, $"启动程序 {(isSameContent ? 0 : i)}");
            await ImportAsync(At(games[i]), games[i]);
            await ChooseAsync(i + 1, entries[i]);
        }
        if (identities != "fixed") Mount(identities, again: true);
        async Task AssertAsync(string when, params string?[] owners)
        {
            await ReportAsync(when);
            for (var i = 0; i < owners.Length; i++)
                Assert.Equal(owners[i] is { } title ? (null, new Occupant(title, IsEntryOnly: true, IsUnsure: !isProven && when == "移过来之后").Describe()) : (entries[i], null), await CheckEntryAsync(i + 1));
        }
        string? Told(string title) => isTold ? title : null;
        await AssertAsync("登记之后", null, null, null);

        (string, string)[] swap = [(entries[0], At("临时")), (entries[1], entries[0]), (At("临时"), entries[1])];
        MoveEntries(swap);
        await AssertAsync("互换之后", Told("游戏 B"), Told("游戏 A"), null);
        MoveEntries(swap);
        await AssertAsync("换回来之后", null, null, null);

        MoveEntries((entries[0], At("临时")), (entries[1], entries[0]), (entries[2], entries[1]), (At("临时"), entries[2]));
        await AssertAsync("三部轮换之后", Told("游戏 B"), Told("游戏 C"), Told("游戏 A"));
        MoveEntries((entries[2], At("临时")), (entries[1], entries[2]), (entries[0], entries[1]), (At("临时"), entries[0]));
        await AssertAsync("轮换回来之后", null, null, null);

        // 用户自己拷了另一部的过来，或者换上了新版
        CopyEntry(1, 0);
        await AssertAsync("拷过来一份之后", null, null, null);
        Install(0, "新版程序 0");
        await AssertAsync("换上新版之后", null, null, null);
        Install(1, "新版程序 1");
        await AssertAsync("都换上新版之后", null, null, null);

        // 从另一部移过来的，那里没有了。内容和自己登记的一样时，打开哪一个都没有区别。之后又给它拷了一份回去的，就是用户自己要用
        MoveEntries((entries[2], entries[0]));
        await AssertAsync("移过来之后", isSameContent ? null : "游戏 C", null);
        CopyEntry(0, 2);
        await AssertAsync("又拷了一份回去之后", null, null, null);
    }

    /// <summary>
    /// 两个游戏的启动程序互换，其中一个在互换之前或者之后又升级过，这里的谁都不认识。登记的那一个标识能证明成了另一部的入口，也要说明。
    /// 只是各自升级过，或者去重的软件把一样的合成了一个，照常打开。
    /// </summary>
    [Theory]
    [InlineData("updated, then swapped", true)]
    [InlineData("swapped, then updated", true)]
    [InlineData("updated", false)]
    [InlineData("merged, then updated", false)]
    public async Task EntrySwappedWithOneThatWasUpdated_IsPointedOut(string how, bool isPointedOut)
    {
        if (!FileIdentity.IsProof(FileIdentity.Read(Folder))) return; // FAT 上证明不了
        var (mine, its) = (At("游戏 A", "start.exe"), At("游戏 B", "start.exe"));
        foreach (var (id, entry) in new[] { (1, mine), (2, its) })
        {
            Write(At(Path.GetDirectoryName(entry)!, "game.data"), new string('x', 100 * id));
            await ImportAsync(Path.GetDirectoryName(Write(entry, how.StartsWith("merged") ? "一样的引擎" : new string('x', 10 * id)))!, id == 1 ? "游戏 A" : "游戏 B");
            if (how.StartsWith("merged")) File.SetLastWriteTimeUtc(entry, DateTime.UtcNow.Date);
            await ChooseAsync(id, entry);
        }
        void Update(string entry)
        {
            Write(entry + ".new", new string('新', 50));
            File.Move(entry + ".new", entry, overwrite: true);
        }
        if (how.StartsWith("merged"))
        {
            File.Delete(its); // 去重之后两边是同一个文件。这里用改名代替，甲再升级，换成新的
            File.Move(mine, its);
            Update(mine);
        }
        if (how.StartsWith("updated")) Update(its);
        Assert.Equal((its, null), await CheckEntryAsync(2));
        if (how.Contains("swapped")) Swap(mine, its);
        if (how.EndsWith("then updated") && how.StartsWith("swapped")) Update(mine);
        Assert.Equal(isPointedOut ? (null, new Occupant("游戏 B", IsEntryOnly: true, Place: its).Describe()) : (mine, null), await CheckEntryAsync(1));
        if (!isPointedOut) return;
        await ChooseAsync(1, mine); // 核对过，确实要用现在的这个
        Assert.Equal((mine, null), await CheckEntryAsync(1));
    }

    /// <summary>点打开的时候入口不在，核对到一半才出现，却是另一部的。不管是在哪一步，都不能打开它。</summary>
    [Fact]
    public async Task EntryThatAppearsDuringTheCheck_IsCheckedToo()
    {
        var (mine, its, away) = (At("游戏 A", "start.exe"), At("游戏 B", "start.exe"), At("挪开的.exe"));
        foreach (var (id, entry) in new[] { (1, mine), (2, its) })
        {
            Write(At(Path.GetDirectoryName(entry)!, "game.data"), new string('x', 100 * id));
            await ImportAsync(Path.GetDirectoryName(Write(entry, new string('x', 10 * id)))!, id == 1 ? "游戏 A" : "游戏 B");
            await ChooseAsync(id, entry);
        }
        for (var step = 1; ; step++)
        {
            File.Move(mine, away);
            var visits = 0;
            _storage.Failing = at =>
            {
                if (at == mine && ++visits == step) File.Move(its, mine);
                return null;
            };
            var (path, problem) = await CheckEntryAsync(1);
            _storage.Failing = null;
            Assert.Null(path);
            if (visits < step) // 核对完了都没有出现
            {
                Assert.StartsWith("找不到入口文件", problem);
                Assert.True(step > 2);
                return;
            }
            var isProven = FileIdentity.IsProof(FileIdentity.Read(Folder));
            var expected = new Occupant("游戏 B", IsEntryOnly: true, IsUnsure: !isProven).Describe();
            Assert.Equal(expected, problem); // 出现之后再核对了一遍，说得出是谁的
            Assert.Equal((null, expected), await CheckEntryAsync(1)); // 再点一次也一样
            File.Move(mine, its);
            File.Move(away, mine);
            Assert.Equal((mine, null), await CheckEntryAsync(1)); // 放回来就能打开了
        }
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
        DeleteFolder(At("游戏 B")); // 那一部的文件已经删了，还留在库里
        Assert.Equal((launcher, null), await CheckEntryAsync(1));
        DeleteFolder(Folder + "-程序");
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
            await ImportAsync(Path.GetDirectoryName(Write(At(name, "start.exe"), name.PadRight(name[0])))!, $"游戏 {name}");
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
        await Use<MediaDbContext>().RunAsync(async db =>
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
        await UntilAsync(async () => (await FindBeingRenamedAsync()).Count == 0);
        await Task.Delay(IsMac ? 7000 : 2000);
        Assert.Equal(rows, await RowsAsync());
        Assert.Null(await FindOccupantAsync(1));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 前两步改得很快，处理第一条通知时 E 已经是它自己的了，F 的还放在临时的名字上。记录跟着第一条通知走的话，又指到了 F 的内容上。
    /// 中途 E 的记录在 E，打得开。F 的留在原处，那里没有东西，说明原因；跟到了临时的名字上的也对，那里正是它自己的，也打得开。改完之后两条都回到自己的名字上。
    /// </summary>
    /// <param name="isMerged">macOS 会把改过名的两个再配成一次改名，晚一点又报一遍，说的是 F 改成了临时的名字。这里直接交给它去处理。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RenamingBackHalfway_LeavesTheRecordThatIsAlreadyRight(bool isMerged)
    {
        ForgetIdentities("none");
        foreach (var name in new[] { "E", "F" })
        {
            Write(At(name, "01.mp3"), new string('歌', name[0]));
            Directory.SetLastWriteTimeUtc(At(name), DateTime.UtcNow.AddHours(-1));
            await ImportAsync(At(name), $"专辑 {name}");
        }
        for (var id = 1; id <= 2; id++) await ChooseAsync(id, At(id == 1 ? "E" : "F", "01.mp3"));
        Swap(At("E"), At("F"));
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        var (looking, go) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new ManualResetEventSlim());
        _storage.Failing = path =>
        {
            if (path == At("临时") && looking.TrySetResult()) go.Wait(TimeSpan.FromSeconds(10));
            return null;
        };
        // 出了问题时要看得出系统是怎么通知的，每一步记录在哪里、打开的是什么
        var steps = new ConcurrentQueue<string>();
        using var watcher = new FileSystemWatcher(Folder) { NotifyFilter = NotifyFilters.DirectoryName };
        watcher.Created += (_, e) => steps.Enqueue($"新增 {e.Name}");
        watcher.Deleted += (_, e) => steps.Enqueue($"删除 {e.Name}");
        watcher.Renamed += (_, e) => steps.Enqueue($"{e.OldName} 改成 {e.Name}");
        watcher.EnableRaisingEvents = true;
        async Task<(string, string?, string?)[]> SettleAsync()
        {
            await UntilAsync(async () => (await FindBeingRenamedAsync()).Count == 0);
            await Task.Delay(IsMac ? 7000 : 2000);
            var paths = await Use<MediaDbContext>().RunAsync(db => db.MediaSources.OrderBy(s => s.Id).Select(s => s.FullPath).ToArrayAsync());
            var opened = new[] { await CheckEntryAsync(1), await CheckEntryAsync(2) };
            var state = paths.Zip(opened, (path, entry) => (path, entry.Path, entry.Problem)).ToArray();
            steps.Enqueue(string.Join("；", state));
            return state;
        }

        await RenameAsync(("E", "临时"));
        await looking.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await RenameAsync(("F", "E"));
        go.Set();
        if (isMerged) await UntilAsync(async () => (await FindBeingRenamedAsync()).Count == 0);
        if (isMerged) await Use<SourceService>().RunAsync(s => s.MoveAsync(At("F"), At("临时"), default));
        var halfway = await SettleAsync();
        await RenameAsync(("临时", "F"));
        var last = await SettleAsync();
        var log = string.Join(Environment.NewLine, steps);
        Assert.True(last.SequenceEqual([(At("E"), At("E", "01.mp3"), null), (At("F"), At("F", "01.mp3"), null)]), log);
        Assert.True(halfway[0] == (At("E"), At("E", "01.mp3"), null), log);
        if (isMerged || IsMac && halfway[1].Item1 == At("临时")) Assert.True(halfway[1] == (At("临时"), At("临时", "01.mp3"), null), log);
        else Assert.True(halfway[1] is (var path, null, not null) && path == At("F"), log);
        Assert.Equal(["E = 专辑 E", "F = 专辑 F"], await RowsAsync());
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
        Task checking = when == "start" ? Monitor.StartAsync(Folder, "watch", null) : Monitor.AlignAsync(Folder, again: true, default);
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

    /// <summary>
    /// 刚开始监视，正在把记录对到现在的位置上，作品和架子互换了名字，通知也到了。记录对过去之后，作品原来的名字上现在是架子。
    /// 它是改名改过去的，不是后来放进来的，不能当成作品。
    /// </summary>
    [Fact]
    public async Task ShelfSwappedWithAWorkWhileTheRecordsAreBeingChecked_IsStillAShelf()
    {
        PretendTheyAreOld();
        Write(At("按年份整理", "2024", "某张专辑", "01.mp3"), "架子上的");
        Write(At("作品", "01.mp3"), "作品里的");
        await ImportAsync(At("作品"), "作品");
        var (looking, go) = PauseAt("作品");
        var checking = Monitor.StartAsync(Folder, "watch", null);
        await looking.WaitAsync(TimeSpan.FromSeconds(20));
        await RenameAsync(("作品", "临时"), ("按年份整理", "作品"), ("临时", "按年份整理"));
        await Task.Delay(500);
        go.Set();
        await checking;
        await UntilRowsAsync("按年份整理 = 作品");
        await Task.Delay(Settled);
        Assert.DoesNotContain("作品", QueuedNames());
        Assert.Equal(["按年份整理 = 作品"], await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 作品移到了外面，架子改成了作品的名字（都有通知），作品又以架子原来的名字放了回来。记录要到下次核对才跟过去，那时作品原来的名字上是架子，它还是架子。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)] // 不是扫描，是里面有变化没有通知，重新监听了
    public async Task ShelfThatTookTheNameOfAWork_IsStillAShelfAfterTheNextCheck(bool isWatchedAgain)
    {
        PretendTheyAreOld();
        Write(At("按年份整理", "2024", "某张专辑", "01.mp3"), "架子上的");
        Write(At("作品", "01.mp3"), "作品里的");
        await ImportAsync(At("作品"), "作品");
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        var outside = Folder + "-outside";
        foreach (var (from, to) in new[] { (At("作品"), outside), (At("按年份整理"), At("作品")), (outside, At("按年份整理")) })
        {
            MoveFolder(from, to);
            await Task.Delay(IsMac ? 2000 : 300);
        }
        await Task.Delay(Settled);
        if (isWatchedAgain) Directory.SetLastWriteTimeUtc(Folder, DateTime.UtcNow.AddMinutes(-1));
        else await Monitor.AlignAsync(Folder, again: true, default);
        await UntilRowsAsync("按年份整理 = 作品");
        await Monitor.ReconcileAsync(Folder);
        await Task.Delay(Settled);
        Assert.DoesNotContain("作品", QueuedNames());
        await Monitor.StopAsync(Folder);
    }
}
