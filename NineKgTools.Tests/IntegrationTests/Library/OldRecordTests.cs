using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Favorites;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Source;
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
            media.Favorites = [new Favorite { Name = "收藏 " + media.Title }];
            if (!hasSize(media)) MakeUnknown(media);
        }
        foreach (var pending in await db.PendingIdentifications.ToListAsync())
        {
            var media = MediaBaseJsonSerializer.Deserialize(pending.MediaBaseJson)!;
            if (hasSize(media)) continue;
            MakeUnknown(media);
            pending.MediaBaseJson = MediaBaseJsonSerializer.Serialize(media);
        }
        return await db.SaveChangesAsync();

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
    [Theory]
    [InlineData("")]
    [InlineData("X")]
    [InlineData("XY")]
    [InlineData("XY", true)]
    [InlineData("XY", true, true)]
    public async Task OldRecordWithoutASize_DoesNotFollowInAMountPoint(string others, bool isOnlyOne = false, bool isPending = false)
    {
        foreach (var name in new[] { "A", "X", "Y" })
        {
            Write(At(name, "01.mp3"), "存储上的 " + name);
            await (isPending && name == "A" ? StageAsync(At(name), "作品 A") : ImportAsync(At(name), "作品 " + name));
        }
        if (!isPending) await ChooseAsync(1, At("A", "01.mp3"));
        await MakeOldRecordsAsync(media => isOnlyOne && media.Title != "作品 A");
        var before = await ReadSourcesAsync(3);
        MoveFolder(Folder, Detached);
        foreach (var name in "A" + others) Write(At(name.ToString(), "01.mp3"), (isOnlyOne && name != 'A' ? "存储上的 " : "挂载点里的，不是同一部 ") + name);
        await Task.Delay(IsMac ? 4000 : 1000); // 改名之前早就在那里了
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        MoveFolder(At("A"), At("B"));
        await UntilAsync(() => QueuedNames().Contains("B"));
        Assert.Equal(before, await ReadSourcesAsync(3));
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
    /// 接回来之后在原来的存储上真的改名，照样都跟过去。
    /// </summary>
    /// <param name="size">挂载点里的那一首有多大，存储上的是 1000。</param>
    /// <param name="to">改成什么名字。只改大小写的那几条，改的时候没有在监视，重新开始时才核对：不区分大小写的系统上，按原来的写法也找得到。</param>
    [Theory]
    [InlineData(1000, "B")]
    [InlineData(1040, "B")]
    [InlineData(1000, "ALBUM")]
    [InlineData(1040, "ALBUM")]
    public async Task OldRecordWithAnotherEntryOfAboutTheSameSize_DoesNotFollow(int size, string to)
    {
        var isWatched = to == "B";
        Write(At("Album", "01.mp3"), new string('a', 1000));
        Write(At("Album", "02.mp3"), "单独登记的一首，等着确认");
        await ImportAsync(At("Album"), "作品 A");
        await StageAsync(At("Album", "02.mp3"), "候选");
        await MakeOldRecordsAsync(_ => true);
        await ChooseAsync(1, At("Album", "01.mp3"));
        var before = await ReadSourcesAsync(2);
        Assert.Contains("作品 A 收藏 作品 A", before[0].Rest);
        MoveFolder(Folder, Detached);
        Write(At("Album", "01.mp3"), new string('b', size));
        Write(At("Album", "02.mp3"), "挂载点里的");
        if (!isWatched) MoveFolder(At("Album"), At(to));
        await Task.Delay(IsMac ? 4000 : 1000); // 改名之前早就在那里了
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        if (isWatched)
        {
            MoveFolder(At("Album"), At(to));
            await UntilAsync(() => QueuedNames().Contains(to)); // 当作新放进来的
        }
        Assert.Equal(before, await ReadSourcesAsync(2));
        await ScanOnceAsync();
        Assert.Equal(before, await ReadSourcesAsync(2));

        Attach();
        await WatchedAgainAsync();
        await Task.Delay(1000);
        Assert.Equal(before, await ReadSourcesAsync(2));
        Assert.Equal((At("Album", "01.mp3"), null), await CheckEntryAsync(1));
        MoveFolder(At("Album"), At("C"));
        await UntilRowsAsync("C = 作品 A", "C/02.mp3 = 候选");
        var after = await ReadSourcesAsync(1);
        Assert.Equal((1, "C", "C/01.mp3"), (after[0].Id, after[0].Path, after[0].Entry));
        Assert.Contains("作品 A 收藏 作品 A", after[0].Rest);
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 没有记过是哪些文件的旧记录，选过入口的只看入口还是不是那一个。标识证明不了的，大小、时间和内容都没有变才算，整个库搬到新硬盘上就是这样。入口说不清的时候，一共有多大也不能替它作证。
    /// </summary>
    /// <param name="now">那个位置上的入口现在怎样。</param>
    /// <param name="chosen">选的是哪一个，没有选过的为空。</param>
    [Theory]
    [InlineData("the same", true)]
    [InlineData("the same, rewritten", true)]
    [InlineData("a copy on a new disk", true)]
    [InlineData("another one of the same size", false)]
    [InlineData("another one of the same size and time", false)]
    [InlineData("another one, 4% larger", false)]
    [InlineData("missing", false)]
    [InlineData("the same, without identities", true)]
    [InlineData("the same, rewritten, without identities", false)]
    [InlineData("unreadable", null)]
    [InlineData("another one, 4% larger", true, "outside")] // 放在外面的说明不了这里，和没有选过一样，只看一共有多大
    [InlineData("another one, 4% larger", true, "none")]
    [InlineData("another one, twice as large", false, "none")]
    public void OldRecord_IsProvenByTheEntryIfThereIsOne(string now, bool? expected, string chosen = "inside")
    {
        var (place, song) = (At("作品"), At("作品", "01.mp3"));
        var time = DateTime.UtcNow.AddDays(-3);
        File.SetLastWriteTimeUtc(Write(song, new string('a', 1000)), time);
        var entry = chosen == "outside" ? Write(At("启动.exe"), "放在外面的") : song;
        var (hasIdentity, isUnreadable) = (!now.Contains("without identities"), false);
        FoundFile Inspect(string path) => isUnreadable ? new(PathState.Unknown, false, null)
            : _storage.Inspect(path) is var found && hasIdentity ? found : found with { Identity = null };
        var mark = FileMark.Read(entry, Inspect)!.TakePrint(entry).ToString();
        var source = new SourceService.SeenSource(1, place, chosen == "none" ? null : entry, chosen == "none" ? null : mark, IsFolder: true, FileKey: null, IsImported: true, Size: 1000, Links: null, Draft: null);
        if (now.StartsWith("the same, rewritten")) File.AppendAllText(song, "新的标签");
        else if (now == "missing") File.Move(song, At("作品", "改了名的.mp3"));
        else if (now.StartsWith("a"))
        {
            File.Move(song, At("原来的.mp3")); // 留着，新的用不上它的编号
            Write(song, new string(now.StartsWith("a copy") ? 'a' : 'b', now.EndsWith("4% larger") ? 1040 : now.EndsWith("twice as large") ? 2000 : 1000));
            if (now.StartsWith("a copy") || now.EndsWith("time")) File.SetLastWriteTimeUtc(song, time);
        }
        isUnreadable = now == "unreadable";
        if (expected == null) Assert.Throws<IOException>(() => source.IsAt(place, Inspect));
        else Assert.Equal(expected, source.IsAt(place, Inspect));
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
