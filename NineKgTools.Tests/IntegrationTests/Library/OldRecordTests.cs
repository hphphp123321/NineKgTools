using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Favorites;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Audio;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Source;
using NineKgTools.Core.Services.Tasks;
using Serilog.Events;
using Xunit.Abstractions;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>升级之前登记的，没有记过是哪些文件。改名的时候要有它自己的凭据才跟过去：存储断开时，露出来的挂载点里可能有同名的另一部。</summary>
public sealed class OldRecordTests(ITestOutputHelper output) : MountFixture(output)
{
    /// <summary>改成升级之前入库的，没有记过是哪些文件。都收藏了。</summary>
    /// <param name="hasSize">知道入库时有多大。0.3.0 之前从 DLsite 入库的不知道，记的是作品页上写的容量。</param>
    private Task MakeOldRecordsAsync(Func<MediaBase, bool> hasSize) => Use<MediaDbContext>().RunAsync(async db =>
    {
        await db.MediaSources.ForEachAsync(source => source.FileKey = source.EntryFileKey = null);
        foreach (var media in await db.Medias.ToListAsync())
        {
            (media.Favorites, media.StoreDate) = ([new Favorite { Name = "收藏 " + media.Title }], DateTime.Now);
            if (!hasSize(media)) MakeUnknown(media);
        }
        foreach (var pending in await db.PendingIdentifications.ToListAsync())
        {
            var media = MediaBaseJsonSerializer.Deserialize(pending.MediaBaseJson)!;
            media.StoreDate = DateTime.Now;
            if (!hasSize(media)) MakeUnknown(media);
            pending.MediaBaseJson = MediaBaseJsonSerializer.Serialize(media);
        }
        await db.SaveChangesAsync();
        await Task.Delay(50); // 有的系统记创建时间没有那么细，隔开一点，之后放进来的才看得出是之后
        return true;

        static void MakeUnknown(MediaBase media) => (media.Size, media.Links) = (300_000_000, [new Uri("https://www.dlsite.com/maniax/work/=/product_id/RJ000000.html")]);
    });

    /// <summary>
    /// 挂载点里留着存储上大部分作品的拷贝，大小和时间都一样，只有一部同名的内容是别的。启动时存储还没有接上，也没有标识可以比较。
    /// 别的都对得上，不管有多少部，都说明不了这一部：给它改名，存储上那一部的收藏、入口和候选都不能跟着走。接回来之后真的改名时照样跟过去。
    /// </summary>
    /// <param name="others">留着拷贝的有几部。</param>
    [Theory]
    [InlineData("imported")]
    [InlineData("pending")]
    [InlineData("old record")] // 升级之前入库的，只知道入库时有多大
    [InlineData("old record", 8)]
    [InlineData("old record", 9)]
    [InlineData("old record", 10)]
    public async Task FolderRenamedInAMountPointWithCopiesOfTheRest_DoesNotTakeTheRecord(string state, int others = 2)
    {
        Mount("none");
        var time = DateTime.UtcNow.AddDays(-3);
        void Put(string path, string content) => File.SetLastWriteTimeUtc(Write(path, content), time);
        var copied = Enumerable.Range(1, others).Select(i => (Name: $"X{i:00}", Content: "两边一模一样的 " + new string('一', i))).ToArray();
        Put(At("A", "01.mp3"), "存储上的那一部，比别的都长一些，挂载点里的那一首短一些");
        if (state == "pending") await StageAsync(At("A"), "候选");
        else await ImportAsync(At("A"), "作品 A");
        if (state != "pending") await ChooseAsync(1, At("A", "01.mp3"));
        foreach (var (name, content) in copied)
        {
            Put(At(name, "01.mp3"), content);
            await ImportAsync(At(name), "作品 " + name);
        }
        await FavoriteAllAsync();
        for (var id = 1; state == "old record" && id <= others + 1; id++) await ForgetRecordAsync(id);
        var (before, rows) = (await ReadSourcesAsync(others + 1), await RowsAsync());

        MoveFolder(Folder, Detached);
        foreach (var (name, content) in copied) Put(At(name, "01.mp3"), content);
        Write(At("A", "01.mp3"), "挂载点里的");
        await Task.Delay(IsMac ? 4000 : 1000); // 改名之前早就在那里了
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        MoveFolder(At("A"), At("B"));
        await UntilAsync(() => QueuedNames().Contains("B")); // 当作新放进来的
        Assert.Equal(before, await ReadSourcesAsync(others + 1));

        Attach();
        await WatchedAgainAsync();
        await Task.Delay(1000);
        Assert.Equal(before, await ReadSourcesAsync(others + 1));
        Assert.Equal(rows, await RowsAsync());
        MoveFolder(At("A"), At("C"));
        await UntilRowsAsync([state == "pending" ? "C = 候选" : "C = 作品 A", .. copied.Select(copy => $"{copy.Name} = 作品 {copy.Name}")]);
        if (state != "pending") Assert.Equal((At("C", "01.mp3"), null), await CheckEntryAsync(1));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 0.3.0 之前从 DLsite 入库的，没有记过是哪些文件，大小也是作品页上写的容量，没有凭据可以比。存储断开时，挂载点里同名的还有几个、别的作品是不是一模一样，都说明不了它。
    /// 给它改名，记录、入口和收藏都不能跟着走，新的名字当作新放进来的。接回来之后也还在原来的位置上。
    /// </summary>
    /// <param name="others">挂载点里还有哪几部同名的。</param>
    /// <param name="isOnlyOne">别的作品知道入库时有多大，挂载点里的是它们的拷贝。</param>
    /// <param name="isPending">还没有入库，等着用户确认。</param>
    /// <param name="to">改成什么名字。区分大小写的存储上，只有大小写不一样的也是另一个名字，和别的改名一样核对。不区分的还是那个位置，写法照改，凭据不动，接回来之后又改回来。</param>
    /// <param name="inside">登记的是改名的那个架子里面的这一部。</param>
    [Theory]
    [InlineData("")]
    [InlineData("X")]
    [InlineData("XY")]
    [InlineData("XY", true)]
    [InlineData("XY", true, true)]
    [InlineData("X", false, false, "a")]
    [InlineData("X", false, true, "a")]
    [InlineData("X", false, false, "a", "第一卷")]
    [InlineData("X", false, true, "a", "第一卷")]
    [InlineData("X", false, false, "B", "第一卷")]
    public async Task OldRecordWithoutASize_DoesNotFollowInAMountPoint(string others, bool isOnlyOne = false, bool isPending = false, string to = "B", string inside = "")
    {
        string Work(string name) => Path.TrimEndingDirectorySeparator(At(name, inside));
        foreach (var name in new[] { "A", "X", "Y" })
        {
            Write(Path.Combine(Work(name), "01.mp3"), "存储上的 " + name);
            await (isPending && name == "A" ? StageAsync(Work(name), "作品 A") : ImportAsync(Work(name), "作品 " + name));
        }
        if (!isPending) await ChooseAsync(1, Path.Combine(Work("A"), "01.mp3"));
        await MakeOldRecordsAsync(media => isOnlyOne && media.Title != "作品 A");
        var before = await ReadSourcesAsync(3);
        MoveFolder(Folder, Detached);
        foreach (var name in "A" + others) Write(Path.Combine(Work(name.ToString()), "01.mp3"), (isOnlyOne && name != 'A' ? "存储上的 " : "挂载点里的，不是同一部 ") + name);
        await Task.Delay(IsMac ? 4000 : 1000); // 改名之前早就在那里了
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        MoveFolder(At("A"), At(to));
        var isSamePlace = Path.Exists(At("A")); // 按原来的写法也找得到
        if (isSamePlace) await UntilAsync(async () => (await ReadSourcesAsync(1))[0].Path.StartsWith(to));
        else if (inside.Length == 0) await UntilAsync(() => QueuedNames().Contains(to));
        else await Task.Delay(Settled);
        Assert.Equal(isSamePlace ? [before[0] with { Path = to + before[0].Path[1..], Entry = before[0].Entry is { } entry ? to + entry[1..] : null }, before[1], before[2]] : before, await ReadSourcesAsync(3));
        Attach();
        await WatchedAgainAsync();
        await Task.Delay(1000);
        Assert.Equal(before, await ReadSourcesAsync(3));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 不知道大小的，要有它自己的凭据才跟着改名：升级之后在原来的存储上重新选过入口，入口还是那一个。之后又登记过几部，只能说明那几部自己在这里，说明不了它：
    /// 存储断开的时候登记的，就在露出来的挂载点里，那里同名的是另一部。
    /// </summary>
    /// <param name="isChosen">升级之后重新选过入口。</param>
    /// <param name="isAway">存储断开着，新的登记在挂载点里，改名的也是那里同名的。</param>
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task OldRecordWithoutASize_IsNotProvenByWorksAddedLater(bool isChosen, bool isAway, bool isPending = false)
    {
        Write(At("A", "01.mp3"), "存储上的 A");
        await (isPending ? StageAsync(At("A"), "作品 A") : ImportAsync(At("A"), "作品 A"));
        if (!isPending) await ChooseAsync(1, At("A", "01.mp3"));
        await MakeOldRecordsAsync(_ => false);
        if (isChosen) await ChooseAsync(1, At("A", "01.mp3"));
        var before = await ReadSourcesAsync(1);
        if (isAway)
        {
            MoveFolder(Folder, Detached);
            Write(At("A", "01.mp3"), "挂载点里的，不是同一部");
        }
        for (var i = 1; i <= 3; i++) await ImportAsync(Write(At($"新的 {i}.mp3"), "新的"), $"新的 {i}");
        await Task.Delay(IsMac ? 4000 : 1000); // 改名之前早就在那里了
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        MoveFolder(At("A"), At("B"));
        if (isChosen && !isAway)
        {
            await UntilAsync(async () => (await RowsAsync()).Contains("B = 作品 A"));
            var after = Assert.Single(await ReadSourcesAsync(1));
            Assert.Equal((1, "B", "B/01.mp3"), (after.Id, after.Path, after.Entry));
            Assert.Contains("作品 A 收藏 作品 A", after.Rest);
        }
        else
        {
            await UntilAsync(() => QueuedNames().Contains("B")); // 当作新放进来的
            Assert.Equal(before, await ReadSourcesAsync(1));
        }
        if (isAway)
        {
            Attach();
            await WatchedAgainAsync();
            await Task.Delay(1000);
            Assert.Equal(before, await ReadSourcesAsync(1));
        }
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 知道入库时有多大，升级之后又重新选过入口。挂载点里同名的那一部一样大、差不多大，入口却是另一个文件，就不是它：给它改名，原来的记录、入口、收藏，和里面等着确认的候选都不能跟着走，新的名字当作新放进来的。
    /// 接回来之后在原来的存储上真的改名，照样都跟过去。没有选过入口、差不多大的说不清，只改了大小写时还是那个位置，写法照改，凭据不动，接回来之后又改回来。
    /// </summary>
    /// <param name="size">挂载点里的那一首有多大，存储上的是 1000。</param>
    /// <param name="to">改成什么名字。只改大小写的那几条，改的时候没有在监视，重新开始时才核对：不区分大小写的系统上，按原来的写法也找得到。</param>
    /// <param name="isFolderOlder">挂载点里的那个文件夹入库之前就建好了，那时还是空的，里面的歌是后来才放进来的。</param>
    /// <param name="chosen">
    /// 入口是什么时候选的。before the upgrade 是升级之前，只记了是哪一个，没有记下它的样子，挂载点里又根本没有它。without an answer 是升级之后，可是那时存储没有答复，也没能记下。never 是没有选过。
    /// </param>
    [Theory]
    [InlineData(1000, "B")]
    [InlineData(1040, "B")]
    [InlineData(1000, "ALBUM")]
    [InlineData(1040, "ALBUM")]
    [InlineData(1000, "B", "before the upgrade")]
    [InlineData(1040, "B", "before the upgrade")]
    [InlineData(1000, "ALBUM", "before the upgrade")]
    [InlineData(1000, "B", "without an answer")]
    [InlineData(1040, "B", "never")]
    [InlineData(1040, "ALBUM", "never")]
    [InlineData(1040, "B", "never", true)]
    public async Task OldRecordWithAnotherEntryOfAboutTheSameSize_DoesNotFollow(int size, string to, string chosen = "after the upgrade", bool isFolderOlder = false)
    {
        var isWatched = to == "B";
        if (isFolderOlder) Directory.CreateDirectory(Folder + "-早就建好的");
        Write(At("Album", "01.mp3"), new string('a', 1000));
        Write(At("Album", "02.mp3"), "单独登记的一首，等着确认");
        await ImportAsync(At("Album"), "作品 A");
        await StageAsync(At("Album", "02.mp3"), "候选");
        if (chosen.StartsWith("before")) await ChooseAsync(1, At("Album", "01.mp3"));
        await MakeOldRecordsAsync(_ => true);
        if (chosen.StartsWith("without")) _storage.Hang(Folder);
        if (chosen.StartsWith("after") || chosen.StartsWith("without")) await ChooseAsync(1, At("Album", "01.mp3"));
        _storage.Recover();
        var before = await ReadSourcesAsync(2);
        Assert.Contains("作品 A 收藏 作品 A", before[0].Rest);
        Assert.Equal((chosen == "never" ? null : "Album/01.mp3", chosen.StartsWith("after")), (before[0].Entry, await Use<MediaDbContext>().RunAsync(db => db.MediaSources.AnyAsync(s => s.Id == 1 && s.EntryFileKey != null))));
        var single = new FileInfo(At("Album", "02.mp3")).Length;
        MoveFolder(Folder, Detached);
        Directory.CreateDirectory(Folder);
        if (isFolderOlder) MoveFolder(Folder + "-早就建好的", At("Album"));
        Write(At("Album", "02.mp3"), new string('b', (int)single)); // 单独登记的那一首也有同名的，还一样大：放着它的已经看出是另一部了，它不能自己跟过去
        Write(At("Album", chosen.StartsWith("after") || chosen == "never" ? "01.mp3" : "别的.mp3"), new string('b', size));
        if (!isWatched) MoveFolder(At("Album"), At(to));
        await Task.Delay(IsMac ? 4000 : 1000); // 改名之前早就在那里了
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        if (isWatched)
        {
            MoveFolder(At("Album"), At(to));
            await UntilAsync(() => QueuedNames().Contains(to)); // 当作新放进来的
        }
        var spelled = (size, chosen, isWatched) == (1040, "never", false) && Path.Exists(At("album")) ? before.Select(source => source with { Path = source.Path.Replace("Album", to), Entry = source.Entry?.Replace("Album", to) }) : before;
        Assert.Equal(spelled, await ReadSourcesAsync(2));
        await ScanOnceAsync();
        Assert.Equal(spelled, await ReadSourcesAsync(2));

        Attach();
        await WatchedAgainAsync();
        await Task.Delay(1000);
        Assert.Equal(before, await ReadSourcesAsync(2));
        Assert.Equal((chosen == "never" ? null : At("Album", "01.mp3"), null), await CheckEntryAsync(1));
        MoveFolder(At("Album"), At("C"));
        await UntilRowsAsync("C = 作品 A", "C/02.mp3 = 候选");
        var after = await ReadSourcesAsync(1);
        Assert.Equal((1, "C", chosen == "never" ? null : "C/01.mp3"), (after[0].Id, after[0].Path, after[0].Entry));
        Assert.Contains("作品 A 收藏 作品 A", after[0].Rest);
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 挂载点里同名的是另一部，比原来的大得多，里面却有一份说明正好和原来的作品一样大，修改时间也更早。入口那里也有一个同名的文件。只有几个文件加起来一样大说明不了什么，记录、入口和收藏都不能跟着走。
    /// </summary>
    /// <param name="isChosen">升级之前选过入口，只记了是哪一个。</param>
    /// <param name="identity">见 <see cref="RenameFixture.Mount"/>。none 是存储说不出是什么时候建的。</param>
    [Theory]
    [InlineData(true, "none")]
    [InlineData(false, "none")]
    [InlineData(true, "")]
    [InlineData(false, "")]
    public async Task NoteAsLargeAsTheAlbum_DoesNotProveTheAlbumNextToIt(bool isChosen, string identity)
    {
        Mount(identity);
        Write(At("A", "01.mp3"), new string('a', 1000));
        await ImportAsync(At("A"), "作品 A");
        if (isChosen) await ChooseAsync(1, At("A", "01.mp3"));
        await MakeOldRecordsAsync(_ => true);
        var before = await ReadSourcesAsync(1);
        MoveFolder(Folder, Detached);
        Write(At("A", "01.mp3"), new string('b', 100000));
        File.SetLastWriteTimeUtc(Write(At("A", "说明.txt"), new string('n', 1000)), DateTime.UtcNow.AddDays(-3));
        await Task.Delay(IsMac ? 4000 : 1000); // 改名之前早就在那里了
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        MoveFolder(At("A"), At("B"));
        await UntilAsync(() => QueuedNames().Contains("B")); // 当作新放进来的
        Assert.Equal(before, await ReadSourcesAsync(1));
        Attach();
        await WatchedAgainAsync();
        await Task.Delay(1000);
        Assert.Equal(before, await ReadSourcesAsync(1));
        Assert.Equal((isChosen ? At("A", "01.mp3") : null, null), await CheckEntryAsync(1));
        MoveFolder(At("A"), At("C"));
        await UntilRowsAsync("C = 作品 A");
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 升级之后重新选过入口，取过内容的样本。挂载点里同名的那一部，入口的大小和修改时间碰巧都一样，要看内容才分得清，可是现在读不了（没有权限，或者别的程序占着）。
    /// 看不出来的先不动，改了名的也先不当成新的作品，用户这时扫描也一样，读得了之后再核对：真的是拷过去的一份才跟着走。
    /// </summary>
    /// <param name="shelf">放在这个架子上，改名的是架子。直接放在监视文件夹里的为空。</param>
    [Theory]
    [InlineData(true, "")]
    [InlineData(false, "")]
    [InlineData(true, "架子")]
    [InlineData(false, "架子")]
    public async Task OldRecordWhoseEntryCannotBeRead_IsJudgedOnceItCan(bool isCopy, string shelf)
    {
        var time = DateTime.UtcNow.AddDays(-3);
        var (from, to, renamed) = shelf.Length > 0 ? (At(shelf, "专辑"), At("B", "专辑"), shelf) : (At("专辑"), At("B"), "专辑");
        var row = Path.GetRelativePath(Folder, to).Replace('\\', '/');
        File.SetLastWriteTimeUtc(Write(Path.Combine(from, "01.mp3"), new string('a', 1000)), time);
        await ImportAsync(from, "作品 A");
        await MakeOldRecordsAsync(_ => true);
        await ChooseAsync(1, Path.Combine(from, "01.mp3"));
        var before = await ReadSourcesAsync(1);
        MoveFolder(Folder, Detached);
        File.SetLastWriteTimeUtc(Write(Path.Combine(from, "01.mp3"), new string(isCopy ? 'a' : 'b', 1000)), time);
        for (var folder = from; folder != Folder; folder = Path.GetDirectoryName(folder)!) Directory.SetLastWriteTimeUtc(folder, time);
        await Task.Delay(IsMac ? 4000 : 1000); // 改名之前早就在那里了
        _storage.RetryAfter = TimeSpan.FromSeconds(1);
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);

        var looking = _storage.PauseAt(to);
        MoveFolder(At(renamed), At("B"));
        await looking.Reached;
        using (new FileStream(Path.Combine(to, "01.mp3"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            looking.Continue();
            var mark = FileMark.Read(Path.Combine(to, "01.mp3"), _storage.Inspect)!;
            Assert.Equal((new FileStamp(1000, time), null), (mark.Stamp!.Value with { Modified = time }, mark.TakePrint(Path.Combine(to, "01.mp3")).Print)); // 属性读得到，内容读不了
            await Task.Delay(3000); // 又看过几遍
            await ScanAllAsync(Path.GetDirectoryName(to));
            foreach (var add in new Func<Task>[] { () => Use<FilesService>().RunAsync(s => s.IdentifySingleMedia(to)), () => ImportAsync(to, "又一部") }) // 单独点它、手动添加也一样
                Assert.Contains("要等原来的记录跟过来", (await Assert.ThrowsAsync<MediaConflictException>(add)).Message);
            Assert.Equal([before[0].Path + " = 作品 A"], await RowsAsync());
            Assert.Equal(before, await ReadSourcesAsync(1));
            Assert.Contains(to, await FindBeingRenamedAsync());
            Assert.DoesNotContain("B", QueuedNames());
        }

        if (isCopy)
        {
            await UntilRowsAsync(row + " = 作品 A");
            var after = await ReadSourcesAsync(1);
            Assert.Equal((1, row + "/01.mp3"), (after[0].Id, after[0].Entry));
            Assert.Contains("作品 A 收藏 作品 A", after[0].Rest);
        }
        else
        {
            await UntilAsync(async () => (await FindBeingRenamedAsync()).Count == 0);
            if (shelf.Length == 0) await UntilAsync(() => QueuedNames().Contains("B")); // 是新的
            await ScanAllAsync(Path.GetDirectoryName(to));
            Assert.Equal([before[0].Path + " = 作品 A", row + " = "], (await RowsAsync()).OrderByDescending(name => name.EndsWith('A')));
            Assert.Equal(before, await ReadSourcesAsync(1));
            Attach();
            await WatchedAgainAsync();
            await Task.Delay(1000);
            Assert.Equal(before, await ReadSourcesAsync(1));
            Assert.Equal((Path.Combine(from, "01.mp3"), null), await CheckEntryAsync(1));
        }
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 同上，专辑里面单独登记过一首，和专辑一起等。等的时候扫描不收它们，用户单独点也不会又登记一条。期间又改了一次名、撤销了改名、监听断过、用户扫描时对过来了别的记录，都接着等，读得了之后都跟到最后的名字上。
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("renamed again")]
    [InlineData("undone")]
    [InlineData("interrupted")]
    [InlineData("another record aligned")]
    public async Task SourceInsideAFolderThatCannotBeCompared_WaitsWithIt(string meanwhile)
    {
        void Put()
        {
            var time = DateTime.UtcNow.Date.AddDays(-3);
            File.SetLastWriteTimeUtc(Write(At("专辑", "01.mp3"), new string('a', 1000)), time);
            File.SetLastWriteTimeUtc(Write(At("专辑", "02.mp3"), "里面的单曲"), time);
            Directory.SetLastWriteTimeUtc(At("专辑"), time);
        }
        Put();
        await ImportAsync(At("专辑"), "作品 A");
        await MakeOldRecordsAsync(_ => true);
        await ChooseAsync(1, At("专辑", "01.mp3"));
        MoveFolder(At("专辑"), Folder + "-旧硬盘"); // 整个库拷到了新硬盘，标识都变了
        Put();
        await ImportAsync(At("专辑", "02.mp3"), "单曲");
        await ImportAsync(Path.GetDirectoryName(Write(At("架子", "X", "01.mp3"), "架子上的"))!, "架子上的");
        await Task.Delay(IsMac ? 4000 : 1000); // 改名之前早就在那里了
        _storage.RetryAfter = TimeSpan.FromSeconds(1);
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        // Windows 上里面有文件开着时，文件夹改不了名，所以这里不能真的占着它
        _storage.Alter = (path, found) => path.EndsWith("01.mp3") && !path.Contains("架子") ? found with { State = PathState.Unknown } : found;
        await RenameAsync(("专辑", "B"));
        var last = meanwhile switch { "renamed again" => "C", "undone" => "专辑", _ => "B" };
        await UntilAsync(async () => (await FindBeingRenamedAsync()).Contains(At("B", "02.mp3")));
        if (last != "B") await RenameAsync(("B", last));
        else if (meanwhile == "interrupted")
        {
            MoveFolder(Folder, Folder + "-away");
            await UntilAsync(() => IsRecovering);
            MoveFolder(Folder + "-away", Folder);
            await UntilAsync(() => !IsRecovering);
        }
        else if (meanwhile == "another record aligned")
        {
            MoveFolder(At("架子", "X"), At("架子", "Y")); // 系统只通知第一层的，扫描时才对过来
            await Monitor.AlignAsync(Folder, again: true, default);
        }
        await Task.Delay(1500);
        if (last != "专辑")
        {
            Assert.Equal([At(last), At(last, "02.mp3")], (await FindBeingRenamedAsync()).Order());
            await Use<FilesService>().RunAsync(async s =>
            {
                Assert.Contains("要等原来的记录跟过来", (await s.IdentifyForPreviewAsync(At(last), new IdentificationOptions())).FailureMessage);
                Assert.Contains("要等原来的记录跟过来", (await s.IdentifyForPreviewAsync(At(last, "02.mp3"), new IdentificationOptions())).FailureMessage);
                await Assert.ThrowsAsync<MediaConflictException>(() => s.IdentifySingleMedia(At(last, "02.mp3")));
                return true;
            });
        }
        var shelf = meanwhile == "another record aligned" ? "架子/Y" : "架子/X";
        Assert.Equal(new[] { "专辑 = 作品 A", "专辑/02.mp3 = 单曲", shelf + " = 架子上的" }.Order(), await RowsAsync());
        _storage.Alter = null;
        await UntilRowsAsync(last + " = 作品 A", last + "/02.mp3 = 单曲", shelf + " = 架子上的");
        await UntilAsync(async () => (await FindBeingRenamedAsync()).Count == 0);
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 挂载点里同名的专辑改了名，已经看出是另一部。里面还有一首同名的，正好和单独登记过的一样大，那时读不到，读得到之后再看也是一样：放着它的不是原来的专辑，它也不能跟过去。
    /// </summary>
    [Fact]
    public async Task SourceInsideAnotherAlbum_DoesNotFollowWhenItCanBeReadLater()
    {
        Write(At("专辑", "01.mp3"), new string('a', 1000));
        Write(At("专辑", "02.mp3"), new string('a', 300));
        await ImportAsync(At("专辑"), "作品 A");
        await ImportAsync(At("专辑", "02.mp3"), "单曲");
        await MakeOldRecordsAsync(_ => true);
        await ChooseAsync(1, At("专辑", "01.mp3"));
        var before = await ReadSourcesAsync(2);
        MoveFolder(Folder, Detached);
        Write(At("专辑", "01.mp3"), new string('b', 1000));
        Write(At("专辑", "02.mp3"), new string('b', 300));
        Directory.SetLastWriteTimeUtc(At("专辑"), DateTime.UtcNow.AddDays(-3)); // 改名之前早就在那里了
        _storage.RetryAfter = TimeSpan.FromSeconds(1);
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        _storage.Alter = (path, found) => path == At("B", "02.mp3") ? found with { State = PathState.Unknown } : found;
        await RenameAsync(("专辑", "B"));
        await UntilAsync(() => QueuedNames().Contains("B")); // 专辑自己当作新放进来的
        Assert.Equal([At("B", "02.mp3")], await FindBeingRenamedAsync());
        _storage.Alter = null;
        await UntilAsync(async () => (await FindBeingRenamedAsync()).Count == 0);
        await Task.Delay(1000);
        Assert.Equal(before, await ReadSourcesAsync(2));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>旧记录改了名，现在看不出来，它原来的名字上又放进来另一部新的。等的时候记录还占着那个名字，扫描过一遍也当成登记过了。记录跟过去之后，新的那一部也要识别。</summary>
    /// <param name="isNoticed">放进来的时候正在监视，收得到通知。不然就是断开期间放进来的。</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NewWorkUnderTheNameOfAWaitingRecord_IsIdentifiedAfterwards(bool isNoticed)
    {
        await RenameUnreadableAlbumAsync();
        if (!isNoticed)
        {
            MoveFolder(Folder, Detached);
            await UntilAsync(() => IsRecovering);
        }
        Write(Path.Combine(isNoticed ? Folder : Detached, "专辑", "新的.mp3"), new string('n', 5000));
        if (!isNoticed)
        {
            Attach();
            await UntilAsync(() => !IsRecovering);
        }
        await Task.Delay(Settled);
        await ScanAllAsync();
        Assert.Equal(["专辑 = 作品 A"], await RowsAsync());
        _storage.Alter = null;
        await UntilRowsAsync("B = 作品 A");
        await UntilAsync(() => QueuedNames().Contains("专辑"));
        await ExecuteQueuedAsync();
        Assert.Equal(["B = 作品 A", "专辑 = "], await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 同上，改名之前系统又说了一次原来的新增（macOS 上会补发），那一边正等着它写完，看到的已经是后来放进来的，当作登记过的收下了。记录跟过去之后还要再识别一次，也只有一次。
    /// 收到的通知和补查都等着这次改名，谁先轮到不一定，后来的看到已经有一边在等它写完就不等了。前一半让先来的停一停，两种先后就都有了。
    /// </summary>
    [Fact]
    public async Task NewWorkTakenWhileTheRecordStillHoldsItsName_IsIdentifiedAgain()
    {
        var names = Enumerable.Range(1, 8).Select(i => $"专辑 {i}").ToArray();
        void Put(string name) => File.SetLastWriteTimeUtc(Write(At(name, "01.mp3"), new string('a', 1000) + name), DateTime.UtcNow.Date.AddDays(-3));
        foreach (var name in names)
        {
            Put(name);
            await ImportAsync(At(name), name);
        }
        await MakeOldRecordsAsync(_ => true);
        for (var i = 0; i < names.Length; i++)
        {
            await ChooseAsync(i + 1, At(names[i], "01.mp3"));
            MoveFolder(At(names[i]), $"{Folder}-旧硬盘 {i}"); // 整个库拷到了新硬盘，标识都变了
            Put(names[i]);
        }
        await Task.Delay(IsMac ? 4000 : 1000); // 改名之前早就在那里了
        _storage.RetryAfter = TimeSpan.FromSeconds(1);
        _storage.IsSilent = true;
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        _storage.Alter = (path, found) => path.Contains("改了名") && path.EndsWith("01.mp3") ? found with { State = PathState.Unknown } : found;
        foreach (var name in names)
        {
            _storage.Silent!.Create(name);
            MoveFolder(At(name), At("改了名 " + name));
            _storage.Silent.Rename(name, "改了名 " + name);
            Write(At(name, "新的.mp3"), new string('n', 5000) + name);
            _storage.Silent.Create(name);
        }
        await UntilAsync(() => names.All(QueuedNames().Contains)); // 记录还占着名字
        await ExecuteQueuedAsync();
        Assert.Equal(names.Select(name => $"{name} = {name}").Order(), await RowsAsync());
        var (firsts, seconds) = (new ConcurrentDictionary<string, bool>(), names.Take(4).ToDictionary(name => At(name), _ => new ManualResetEventSlim()));
        _log!.Written = entry =>
        {
            if (!entry.MessageTemplate.Text.StartsWith("检测到新文件") || entry.Properties["FilePath"] is not ScalarValue { Value: string path } || !seconds.TryGetValue(path, out var second)) return;
            if (!firsts.TryAdd(path, true)) second.Set();
            else if (second.Wait(TimeSpan.FromSeconds(3))) Thread.Sleep(50);
        };
        _storage.Alter = null;
        await UntilRowsAsync([.. names.Select(name => $"改了名 {name} = {name}")]);
        await UntilAsync(() => names.All(QueuedNames().Contains));
        Assert.All(seconds.Values, second => Assert.True(second.IsSet));
        await Task.Delay(Settled);
        Assert.Equal(names, QueuedNames().Order());
        await ExecuteQueuedAsync();
        Assert.Equal(names.SelectMany(name => new[] { $"改了名 {name} = {name}", $"{name} = " }).Order(), await RowsAsync());
        Assert.Equal(names.Select((name, i) => (i + 1, $"改了名 {name}", (string?)$"改了名 {name}/01.mp3")), (await ReadSourcesAsync(names.Length)).Select(source => (source.Id, source.Path, source.Entry)));

        // 用户这时移除的，不会又加回来
        var removed = await Use<MediaDbContext>().RunAsync(db => db.MediaSources.Where(s => s.FullPath == At(names[0])).Select(s => s.Id).SingleAsync());
        await Use<SourceService>().RunAsync(async s =>
        {
            await s.RemoveUnidentifiedAsync(removed);
            return true;
        });
        await Task.Delay(Settled);
        Assert.Empty(QueuedNames());
        Assert.DoesNotContain($"{names[0]} = ", await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>同上，改成原来那个名字的是整理用的架子。记录跟过去之后，架子不能当成一部作品识别。</summary>
    [Fact]
    public async Task ShelfRenamedToTheNameOfAWaitingRecord_IsNotAWork()
    {
        Write(At("架子", "X", "01.mp3"), "架子上的");
        await RenameUnreadableAlbumAsync();
        await RenameAsync(("架子", "专辑"));
        await Task.Delay(1000);
        _storage.Alter = null;
        await UntilRowsAsync("B = 作品 A");
        await Task.Delay(Settled);
        Assert.Empty(QueuedNames());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>同上，原来的名字上又放进来一张专辑，用户手动添加了里面的一首，和改了名的那一张里的同名。等完之后它还是它自己，不能跟着改到旧专辑里的那一首上。</summary>
    [Fact]
    public async Task SongAddedUnderTheNameOfAWaitingAlbum_StaysThere()
    {
        await RenameUnreadableAlbumAsync();
        await ImportAsync(Write(At("专辑", "01.mp3"), "新的专辑里的第一首，完全不同"), "新的单曲");
        await Task.Delay(2500); // 又看过几遍
        _storage.Alter = null;
        await UntilRowsAsync("B = 作品 A", "专辑/01.mp3 = 新的单曲");
        await UntilAsync(async () => (await FindBeingRenamedAsync()).Count == 0);
        await Task.Delay(1000);
        Assert.Equal(["B = 作品 A", "专辑/01.mp3 = 新的单曲"], await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>升级之后选过入口的旧记录，整个库又拷到了新硬盘上，入口的标识变了，要看内容才知道还是不是它。改成 B 之后正好读不了，记录等在原来的名字上。</summary>
    private async Task RenameUnreadableAlbumAsync()
    {
        void Put()
        {
            var time = DateTime.UtcNow.Date.AddDays(-3);
            File.SetLastWriteTimeUtc(Write(At("专辑", "01.mp3"), new string('a', 1000)), time);
            Directory.SetLastWriteTimeUtc(At("专辑"), time);
        }
        Put();
        await ImportAsync(At("专辑"), "作品 A");
        await MakeOldRecordsAsync(_ => true);
        await ChooseAsync(1, At("专辑", "01.mp3"));
        MoveFolder(At("专辑"), Folder + "-旧硬盘");
        Put();
        await Task.Delay(IsMac ? 4000 : 1000); // 改名之前早就在那里了
        _storage.RetryAfter = TimeSpan.FromSeconds(1);
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        _storage.Alter = (path, found) => path == At("B", "01.mp3") ? found with { State = PathState.Unknown } : found;
        await RenameAsync(("专辑", "B"));
        await UntilAsync(async () => (await FindBeingRenamedAsync()).Contains(At("B")));
    }

    /// <summary>
    /// 改名的通知还没有轮到处理，那一个就拿走了，同一个文件夹里另一部早就有的、差不多大的又改成了这个名字。不能确定那里的是谁，只差一点就不算，旧记录不能跟到别人的文件上。
    /// </summary>
    /// <param name="inside">改名的是架子，登记的是里面的这一部。直接放在监视文件夹里的为空。</param>
    [Theory]
    [InlineData("")]
    [InlineData("第一卷")]
    public async Task AnotherOneOfAboutTheSameSizeUnderTheNewName_DoesNotGetTheRecord(string inside)
    {
        string Work(string name) => Path.TrimEndingDirectorySeparator(At(name, inside));
        Write(Path.Combine(Work("A"), "01.mp3"), new string('a', 10000));
        Write(Path.Combine(Work("C"), "01.mp3"), new string('c', 10200));
        await ImportAsync(Work("A"), "作品 A");
        await ImportAsync(Work("C"), "作品 C");
        await MakeOldRecordsAsync(_ => true);
        await ImportAsync(Path.GetDirectoryName(Write(At("Z", "01.mp3"), "正在核对的"))!, "作品 Z");
        await Task.Delay(IsMac ? 4000 : 1000); // 改名之前早就在那里了
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        var looking = _storage.PauseAt(At("Z")); // 用户让它扫描，正在把登记过的对一遍。放在网络盘上时要好几分钟，改名都排在后面
        var aligning = Monitor.AlignAsync(Folder, again: true, default);
        await looking.Reached;
        foreach (var (from, to) in new[] { (At("A"), At("B")), (At("B"), Folder + "-拿走了"), (At("C"), At("B")) })
        {
            MoveFolder(from, to);
            await Task.Delay(300);
        }
        looking.Continue();
        await aligning;
        await Task.Delay(Settled);
        var rows = await RowsAsync();
        Assert.Contains(Path.GetRelativePath(Folder, Work("A")).Replace('\\', '/') + " = 作品 A", rows);
        Assert.Contains(rows, row => row.EndsWith(" = 作品 C"));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>旧记录改了名，现在看不出来，它原来的名字又给了另一部，或者两部互换了名字。等看得出来了，两部都对得上，不能留一条在别人的文件上。</summary>
    /// <param name="last">第一部最后叫什么。</param>
    [Theory]
    [InlineData("C")]
    [InlineData("B")]
    public async Task OldRecordWhoseNameIsTakenWhileItWaits_KeepsItsOwnWork(string last)
    {
        void Put(string name, char content, int size)
        {
            File.SetLastWriteTimeUtc(Write(At(name, "01.mp3"), new string(content, size)), DateTime.UtcNow.Date.AddDays(-3));
            Directory.SetLastWriteTimeUtc(At(name), DateTime.UtcNow.Date.AddDays(-3));
        }
        Put("A", 'a', 1000);
        await ImportAsync(At("A"), "作品 A");
        await MakeOldRecordsAsync(_ => true);
        await ChooseAsync(1, At("A", "01.mp3"));
        MoveFolder(At("A"), Folder + "-旧硬盘");
        Put("A", 'a', 1000);
        Put("B", 'b', 2000);
        await ImportAsync(At("B"), "作品 B");
        await Task.Delay(IsMac ? 4000 : 1000);
        _storage.RetryAfter = TimeSpan.FromSeconds(1);
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        var looking = _storage.PauseAt(At("C"));
        MoveFolder(At("A"), At("C"));
        await looking.Reached;
        using (new FileStream(At("C", "01.mp3"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            looking.Continue();
            await UntilAsync(async () => (await FindBeingRenamedAsync()).Contains(At("C")));
            await RenameAsync(("B", "A"));
            await Task.Delay(1500);
            Assert.Equal(["A = 作品 A", "B = 作品 B"], await RowsAsync());
        }
        if (last != "C") await RenameAsync(("C", last));
        await UntilRowsAsync("A = 作品 B", last + " = 作品 A");
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 没有记过是哪些文件的旧记录，选过入口的只看入口还是不是那一个。标识证明不了的，大小、时间和内容都没有变才算，整个库搬到新硬盘上就是这样。
    /// 没有记下入口的样子、没有选过入口的，要和入库时一样大，差一点的说不清。之后又放进去过别的，入库之前就有的那些加起来一样大，入口也在里面才算；存储说不出创建时间、不知道什么时候入库的说不清。
    /// 内容现在读不了的要说出来，不能当成是或者不是。
    /// </summary>
    /// <param name="now">那个位置上的现在怎样。another one 是另一个文件夹，后来才放进来的。</param>
    /// <param name="expected">unsure 是说不清，unreadable 是现在读不了，过一会儿再看。</param>
    /// <param name="chosen">
    /// 入口是怎样选的。not recorded 是没有记下它的样子，outside 是放在作品外面，说明不了这里。none 是没有选过，candidate 也是，而且还没有入库，是等着确认的候选。no size 也没有选过，还不知道入库时有多大。no date 是手动添加的，不知道什么时候入库的。
    /// </param>
    /// <param name="isLocked">属性读得到，内容读不了。</param>
    [Theory]
    [InlineData("the same", "yes")]
    [InlineData("replaced by a file", "no")]
    [InlineData("replaced by a file", "no", "none")]
    [InlineData("the same, rewritten", "yes")]
    [InlineData("a copy on a new disk", "yes")]
    [InlineData("another one of the same size", "no")]
    [InlineData("another one of the same size and time", "no")]
    [InlineData("another one, 4% larger", "no")]
    [InlineData("missing", "no")]
    [InlineData("a folder", "no")]
    [InlineData("the same, without identities", "yes")]
    [InlineData("the same, rewritten, without identities", "no")]
    [InlineData("unreadable", "unreadable")]
    [InlineData("the same", "yes", "inside", true)]
    [InlineData("a copy on a new disk", "unreadable", "inside", true)]
    [InlineData("another one of the same size and time", "unreadable", "inside", true)]
    [InlineData("another one, 4% larger", "no", "inside", true)]
    [InlineData("the same, without identities", "unreadable", "inside", true)]
    [InlineData("the same", "yes", "not recorded", true)]
    [InlineData("the same, rewritten", "unsure", "not recorded")]
    [InlineData("a copy on a new disk", "yes", "not recorded")]
    [InlineData("another one, 4% larger", "unsure", "not recorded")]
    [InlineData("missing", "no", "not recorded")]
    [InlineData("a folder", "no", "not recorded")]
    [InlineData("unreadable", "unreadable", "not recorded")]
    [InlineData("missing", "yes", "outside")]
    [InlineData("another one, 4% larger", "unsure", "outside")]
    [InlineData("the same", "yes", "none")]
    [InlineData("the same, with a new song", "yes", "none")]
    [InlineData("the same, with a new song", "yes", "not recorded")]
    [InlineData("the same, with a new song", "yes", "candidate")]
    [InlineData("the same, with a new song", "unsure", "no date")]
    [InlineData("the same, with a new song, without identities", "unsure", "none")]
    [InlineData("another one with a note of the same size", "no", "none")]
    [InlineData("another one with a note of the same size", "no", "not recorded")]
    [InlineData("another one with a note of the same size, without identities", "unsure", "not recorded")]
    [InlineData("another one next to an old note of the same size", "unsure", "not recorded")]
    [InlineData("the same, rewritten", "unsure", "none")]
    [InlineData("the same, twice as large", "no", "none")]
    [InlineData("the same, twice as large", "no", "no date")]
    [InlineData("the same, twice as large, without identities", "no", "none")]
    [InlineData("a copy on a new disk", "yes", "none")]
    [InlineData("another one, 4% larger", "unsure", "none")]
    [InlineData("the same", "yes", "candidate")]
    [InlineData("the same, rewritten", "unsure", "candidate")]
    [InlineData("another one, 4% larger", "unsure", "candidate")]
    [InlineData("the same", "unsure", "no size")]
    [InlineData("another one of the same size", "unsure", "no size")]
    public void OldRecord_IsProvenByItsOwnEvidence(string now, string expected, string chosen = "inside", bool isLocked = false)
    {
        var (place, song) = (At("作品"), At("作品", "01.mp3"));
        var time = DateTime.UtcNow.AddDays(-3);
        File.SetLastWriteTimeUtc(Write(song, new string('a', 1000)), time);
        var entry = chosen == "outside" ? Write(At("启动.exe"), "放在外面的") : chosen is "none" or "candidate" or "no size" or "no date" ? null : song;
        var (hasIdentity, isUnreadable) = (!now.Contains("without identities"), false);
        FoundFile Inspect(string path) => isUnreadable ? new(PathState.Unknown, false, null)
            : _storage.Inspect(path) is var found && hasIdentity ? found : found with { Identity = null };
        var mark = entry == null || chosen == "not recorded" ? null : FileMark.Read(entry, Inspect)!.TakePrint(entry).ToString();
        var note = now.Contains("old note") ? Write(At("早就有的说明.txt"), new string('n', 1000)) : null;
        Thread.Sleep(50); // 有的系统记创建时间没有那么细
        var (size, storedAt) = (chosen == "no size" ? 0 : 1000, chosen == "no date" ? (DateTime?)null : DateTime.Now);
        var draft = chosen == "candidate" ? MediaBaseJsonSerializer.Serialize(new AudioMedia { Title = "候选", Size = size, StoreDate = storedAt }) : null;
        var source = draft == null ? new SourceService.SeenSource(1, place, entry, mark, IsFolder: true, FileKey: null, IsImported: true, size, Links: null, storedAt, HasPending: false, draft)
            : new(1, place, entry, mark, IsFolder: true, FileKey: null, IsImported: false, Size: 0, Links: null, StoreDate: null, HasPending: true, draft);
        Thread.Sleep(50);
        if (now.StartsWith("the same, rewritten")) File.AppendAllText(song, "新的标签");
        else if (now.StartsWith("the same, twice as large")) File.AppendAllText(song, new string('b', 1000));
        else if (now.StartsWith("the same, with a new song")) Write(At("作品", "02.mp3"), "后来放进来的");
        else if (now is "missing" or "a folder")
        {
            File.Move(song, At("作品", "改了名的.mp3")); // 一共还是那么大
            if (now == "a folder") Directory.CreateDirectory(song);
        }
        else if (now == "replaced by a file")
        {
            Directory.Move(place, At("原来的"));
            Write(place, new string('a', 1000));
        }
        else if (now.StartsWith("a"))
        {
            Directory.Move(place, At("原来的")); // 留着，新的用不上它的编号
            Write(song, new string(now.StartsWith("a copy") ? 'a' : 'b', now.Contains("4% larger") ? 1040 : now.Contains("note") ? 100000 : 1000));
            if (note != null) File.Move(note, At("作品", "说明.txt")); // 移进来的，还是原来的创建时间
            else if (now.Contains("a note")) Write(At("作品", "说明.txt"), new string('n', 1000));
            if (now.Contains("note")) File.SetLastWriteTimeUtc(At("作品", "说明.txt"), time);
            if (now.StartsWith("a copy") || now.EndsWith("time")) File.SetLastWriteTimeUtc(song, time);
        }
        isUnreadable = now == "unreadable";
        using var locked = isLocked ? new FileStream(song, FileMode.Open, FileAccess.Read, FileShare.None) : null;
        if (expected == "unreadable") Assert.Throws<IOException>(() => source.IsAt(place, Inspect));
        else Assert.Equal(expected switch { "yes" => true, "no" => false, _ => (bool?)null }, source.IsAt(place, Inspect));
    }

    /// <summary>
    /// 升级之前入库的，之后改过一点：改过标签、存过档、删掉了说明、移进来一张早就有的封面。只看大小分不清是不是挂载点里的另一部，记录留在原处，新的名字当作新放进来的。
    /// 之前在原来的存储上认准过的照样跟过去：升级之后选过入口的看入口，已经跟着改过一次名的记下了是哪一个。
    /// </summary>
    /// <param name="confirmed">怎样认准过。没有认准过的为空。</param>
    [Theory]
    [InlineData("tag edited", "")]
    [InlineData("save game", "")]
    [InlineData("readme deleted", "")]
    [InlineData("older cover moved in", "")]
    [InlineData("cover added", "")]
    [InlineData("tag edited", "entry chosen")]
    [InlineData("save game", "entry chosen")]
    [InlineData("tag edited", "renamed before")]
    [InlineData("save game", "renamed before")]
    public async Task OldRecordChangedALittleSinceTheImport_FollowsOnceItWasConfirmed(string change, string confirmed)
    {
        var (time, name) = (DateTime.UtcNow.AddDays(-9), "游戏");
        void Put(string file, int size, int hours) => File.SetLastWriteTimeUtc(Write(At(name, file), new string('d', size)), time.AddHours(hours));
        for (var i = 1; i <= 5; i++) Put($"data{i}.mp3", 10000 + i, i);
        Put("Game.exe", 3000, 6);
        Put("说明.txt", 6, 7);
        var cover = Write(Path.Combine(Folder + "-outside", "cover.jpg"), new string('c', 100));
        await ImportAsync(At(name), "作品 A");
        await MakeOldRecordsAsync(_ => true);
        if (confirmed == "entry chosen") await ChooseAsync(1, At(name, "Game.exe"));
        await Task.Delay(IsMac ? 4000 : 1000); // 改名之前早就在那里了
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        if (confirmed == "renamed before")
        {
            MoveFolder(At(name), At(name = "改过一次名"));
            await UntilRowsAsync(name + " = 作品 A"); // 还是那么大
        }
        if (change == "tag edited") Retag(At(name, "data3.mp3"));
        else if (change == "save game") File.AppendAllText(At(name, "data1.mp3"), new string('s', 50));
        else if (change == "readme deleted") File.Delete(At(name, "说明.txt"));
        else if (change == "older cover moved in") File.Move(cover, At(name, "cover.jpg")); // 还是原来的创建时间
        else Write(At(name, "cover.jpg"), new string('c', 100));
        await Task.Delay(IsMac ? 4000 : 1000);
        MoveFolder(At(name), At("新的名字"));
        if (confirmed.Length > 0 || change == "cover added") await UntilRowsAsync("新的名字 = 作品 A"); // 看创建时间就知道，封面是入库之后才放进来的
        else
        {
            await UntilAsync(() => QueuedNames().Contains("新的名字")); // 当作新放进来的
            Assert.Equal(["游戏 = 作品 A"], await RowsAsync());
        }
        Assert.Contains("作品 A 收藏 作品 A", (await ReadSourcesAsync(1))[0].Rest);
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 只改了大小写，说不清还是不是它：0.3.0 之前从 DLsite 入库的不知道大小，别的之后存过档，大小差了一点。还是那个位置，记录和里面单独登记过的都照新的写法改，凭据不动，不能又登记一条。
    /// </summary>
    /// <param name="isWatched">正在监视的时候改的。不然是没有在监视，重新开始时才核对。</param>
    [Theory]
    [InlineData("unknown size", true)]
    [InlineData("unknown size", false)]
    [InlineData("changed a little", true)]
    [InlineData("changed a little", false)]
    public async Task OldRecordThatCannotBeToldApart_IsStillRespelled(string unclear, bool isWatched)
    {
        Write(At("Some game", "data1.mp3"), new string('d', 10000));
        Write(At("Some game", "data2.mp3"), new string('e', 5000));
        if (!Path.Exists(At("SOME GAME"))) return; // 区分大小写的，和别的改名一样
        await ImportAsync(At("Some game"), "作品 A");
        await ImportAsync(At("Some game", "data2.mp3"), "单曲");
        await MakeOldRecordsAsync(_ => unclear != "unknown size");
        foreach (var name in new[] { "data1.mp3", "data2.mp3" }) File.AppendAllText(At("Some game", name), new string('s', 50));
        await Task.Delay(IsMac ? 4000 : 1000); // 改名之前早就在那里了
        async Task WatchAsync()
        {
            Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
            await Monitor.AlignAsync(Folder, again: false, default);
        }
        if (isWatched) await WatchAsync();
        MoveFolder(At("Some game"), At("SOME GAME"));
        if (!isWatched) await WatchAsync();
        await Task.Delay(Settled);
        await ExecuteQueuedAsync(); // 排到就执行，不等下次扫描
        Assert.Equal(["SOME GAME = 作品 A", "SOME GAME/data2.mp3 = 单曲"], await RowsAsync());
        await ScanAllAsync();
        Assert.Equal(["SOME GAME = 作品 A", "SOME GAME/data2.mp3 = 单曲"], await RowsAsync());
        Assert.False(await Use<MediaDbContext>().RunAsync(db => db.MediaSources.AnyAsync(s => s.FileKey != null))); // 没有记成那里现在的那一个
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 挂载点里同名的另一部先只改了大小写，说不清，记录跟着改写法、凭据不动。接着又改了名：还是说不清，不能因为写法刚跟着改过就当成认得出来。
    /// </summary>
    [Fact]
    public async Task OldRecordThatWasOnlyRespelled_StillNeedsEvidence()
    {
        Write(At("Album", "01.mp3"), new string('a', 1000));
        if (!Path.Exists(At("ALBUM"))) return;
        await ImportAsync(At("Album"), "作品 A");
        await MakeOldRecordsAsync(_ => true);
        var before = await ReadSourcesAsync(1);
        MoveFolder(Folder, Detached);
        Write(At("Album", "01.mp3"), new string('b', 1040));
        await Task.Delay(IsMac ? 4000 : 1000); // 改名之前早就在那里了
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        MoveFolder(At("Album"), At("ALBUM"));
        await UntilRowsAsync(SourcePresence.FindSpelling(At("Album")) == At("ALBUM") ? "ALBUM = 作品 A" : "Album = 作品 A"); // FAT 上直接只改大小写不起作用
        await UntilAsync(async () => (await FindBeingRenamedAsync()).Count == 0);
        MoveFolder(At("ALBUM"), At("Other"));
        await UntilAsync(() => QueuedNames().Contains("Other")); // 当作新放进来的
        Assert.DoesNotContain("Other = 作品 A", await RowsAsync());
        Attach();
        await WatchedAgainAsync();
        await UntilRowsAsync("Album = 作品 A");
        Assert.Equal(before, await ReadSourcesAsync(1));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 入口放在作品外面的：别处的启动器，视频旁边的字幕。它不跟着作品走，还在原处只能说明它自己，不能证明挂载点里同名的就是原来的作品。
    /// </summary>
    [Theory]
    [InlineData("A", "B")]
    [InlineData("A.mp3", "B.mp3")]
    public async Task OldRecordWithAnEntryElsewhere_IsNotProvenByIt(string from, string to)
    {
        string Main(string name) => name.EndsWith(".mp3") ? At(name) : At(name, "01.mp3");
        Write(Main(from), "存储上的 A");
        await ImportAsync(At(from), "作品 A");
        await MakeOldRecordsAsync(_ => false);
        await ChooseAsync(1, Write(Path.Combine(Folder + "-tools", "启动.exe"), "放在别处的启动器"));
        var before = await ReadSourcesAsync(1);
        MoveFolder(Folder, Detached);
        Write(Main(from), "挂载点里的，不是同一部");
        Write(At("别的.txt"), "x");
        await Task.Delay(IsMac ? 4000 : 1000); // 改名之前早就在那里了
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        MoveFolder(At(from), At(to));
        await UntilAsync(() => QueuedNames().Contains(to)); // 当作新放进来的
        Assert.Equal(before, await ReadSourcesAsync(1));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 升级之前入库的番剧，没有记过是哪些文件，之后又放进去过几集，大小也对不上了。最早的那几集加起来还是入库时那么大的，改名要跟过去。
    /// 以前的那几集也换过的，别的还在的再多、升级之后又加过几部，都说明不了它，挂载点里可能也是那样：记录留在原处，新的名字当作新放进来的。
    /// </summary>
    /// <param name="newer">以前的那几集换没换过，升级之后又加了几部，现在怎么样了。</param>
    [Theory]
    [InlineData(12, "")]
    [InlineData(12, "replaced")]
    [InlineData(12, "replaced, others added")]
    [InlineData(12, "many deleted")]
    [InlineData(2, "")]
    [InlineData(1, "")]
    [InlineData(1, "replaced, others added")]
    public async Task OldSeriesWithMoreEpisodesSince_AreFollowedWhenTheyAreRenamed(int count, string newer)
    {
        PretendTheyAreOld();
        for (var i = 1; count == 1 && i <= 5; i++) // 以前的只剩一部，别的都看完就删了
        {
            await ImportAsync(Write(At($"看完删掉的 {i}.mp3"), "看完"), $"看完删掉的 {i}");
            await ForgetRecordAsync(i);
            File.Delete(At($"看完删掉的 {i}.mp3"));
        }
        var deleted = (await RowsAsync()).Length;
        for (var i = 1; i <= count; i++)
        {
            Write(At($"番剧 {i:00}", "01.mp3"), new string('一', 100 + i));
            await ImportAsync(At($"番剧 {i:00}"), $"番剧 {i:00}");
        }
        for (var i = 1; i <= count; i++) await ForgetRecordAsync(deleted + i);
        await Use<MediaDbContext>().RunAsync(db => db.Medias.ExecuteUpdateAsync(set => set.SetProperty(m => m.StoreDate, DateTime.Now.AddHours(-1)))); // 上面当作文件都是一小时以前建的，入库也跟着算早一小时
        await Task.Delay(50); // 有的系统记创建时间没有那么细
        for (var i = 1; i <= count; i++)
        {
            if (newer.StartsWith("replaced")) Write(At($"番剧 {i:00}", "01.mp3"), new string('改', 50)); // 第一集还换过
            for (var n = 2; n <= 4; n++) Write(At($"番剧 {i:00}", $"0{n}.mp3"), new string('二', 100 + n));
        }
        for (var i = 1; i <= (newer == "many deleted" ? 15 : newer.EndsWith("others added") ? 3 : 0); i++)
        {
            await ImportAsync(Write(At($"新番 {i}.mp3"), "新番"), $"新番 {i}");
            if (newer != "many deleted") continue;
            await ForgetRecordAsync(count + i);
            File.Delete(At($"新番 {i}.mp3"));
        }
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        var looked = new ConcurrentBag<string>();
        _storage.Failing = path =>
        {
            if (path.StartsWith(At("番剧"))) looked.Add(path);
            return null;
        };
        await Monitor.AlignAsync(Folder, again: true, default);
        var isFollowed = !newer.StartsWith("replaced");
        Assert.Empty(looked); // 改名的时候才看，不用每次核对都看一遍
        MoveFolder(At("番剧 01"), At("番剧 01 改名"));
        if (!isFollowed) await UntilAsync(() => QueuedNames().Contains("番剧 01 改名"));
        await UntilAsync(async () => (await RowsAsync()).Contains((isFollowed ? "番剧 01 改名" : "番剧 01") + " = 番剧 01"));
        await Monitor.StopAsync(Folder);
    }
}
