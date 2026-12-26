using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Source;
using NineKgTools.Core.Services.Tasks;
using Xunit.Abstractions;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>
/// 只有大小写不一样的两种写法，是不是同一个位置，要到磁盘上看：Windows 和 macOS 默认不区分，Linux 区分，Windows 上还能单独给一个文件夹启用区分。
/// 同一个的用登记过的写法，不是同一个的各有各的记录，现在看不出来的说明原因，不能当作新的登记。
/// </summary>
public sealed class SpellingTests(ITestOutputHelper output) : RenameFixture(patience: 2, settle: 0.4, check: 1, output)
{
    private WatchFolderService WatchFolders => Root.GetRequiredService<WatchFolderService>();
    private Config Settings => Root.GetRequiredService<Config>();

    /// <summary>这个文件夹的另一种写法。</summary>
    private static string Flip(string folder) => Path.Combine(Path.GetDirectoryName(folder)!, SourcePresence.FlipCase(Path.GetFileName(folder)));

    private string ConfigPath => Root.GetRequiredService<ConfigStore>().ConfigPath;

    /// <summary>列表要写进配置文件。</summary>
    private void ClearWatchFolders()
    {
        Settings.Source.WatchFolders = [];
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
    }

    /// <summary>给一个空的文件夹启用区分大小写。Linux 上本来就区分，Windows 上可以单独设置，macOS 上不行。</summary>
    /// <returns>现在区分大小写。</returns>
    private async Task<bool> DistinguishCaseAsync(string folder)
    {
        Directory.CreateDirectory(folder);
        if (OperatingSystem.IsWindows())
        {
            using var tool = Process.Start(new ProcessStartInfo("fsutil", ["file", "setCaseSensitiveInfo", folder, "enable"]) { RedirectStandardOutput = true })!;
            output.WriteLine($"启用区分大小写：{(await tool.StandardOutput.ReadToEndAsync()).Trim()}");
            await tool.WaitForExitAsync();
        }
        var file = Write(Path.Combine(folder, "a"), "");
        var isDistinguished = !File.Exists(Path.Combine(folder, "A"));
        File.Delete(file);
        output.WriteLine(isDistinguished ? "区分大小写" : "不区分大小写，没有测");
        return isDistinguished;
    }

    /// <summary>
    /// 区分大小写的文件夹里有两个只有大小写不一样的架子，登记过其中一个里面的。扫描、监视的是用户选的那一个，不能换成登记过的。
    /// </summary>
    /// <param name="how">scan 是只扫描一次，不改监视列表。watch 是加入监视，both 是两个都监视。</param>
    [Theory]
    [InlineData("scan")]
    [InlineData("watch")]
    [InlineData("both")]
    public async Task ShelfNextToOneWithTheCaseChanged_IsTheOneThatWasPicked(string how)
    {
        ClearWatchFolders();
        var (one, other) = (At("区分", "Shelf"), At("区分", "shelf"));
        if (!await DistinguishCaseAsync(At("区分"))) return;
        await ImportAsync(Write(Path.Combine(one, "A.mp3"), "一"), "一");
        Write(Path.Combine(other, "B.mp3"), "二");
        Assert.Equal(2, Directory.GetDirectories(At("区分")).Length);
        if (how == "scan")
        {
            await ScanAllAsync(other);
            Assert.Empty(Settings.Source.WatchFolders);
        }
        else
        {
            foreach (var folder in how == "both" ? new[] { one, other } : [other])
            {
                Assert.False(WatchFolders.Contains(folder));
                Assert.Equal(folder, await WatchFolders.AddAsync(folder));
                await Root.GetRequiredService<UnifiedTaskService>().ExecuteParentTaskAsync(await Use<FilesService>().RunAsync(s => s.IdentifyBatchMedia(folder)), null);
            }
            Assert.Equal(how == "both" ? [one, other] : [other], Settings.Source.WatchFolders);
            Assert.Equal((how == "both", true), (Monitor.GetStatus(one) != null, Monitor.GetStatus(other) != null));
            await ExecuteQueuedAsync();
            Write(Path.Combine(other, "C.mp3"), "后来放进来的");
            await UntilAsync(() => QueuedNames().Contains("C.mp3"));
            await ExecuteQueuedAsync();
        }
        Assert.Equal(new[] { "区分/Shelf/A.mp3 = 一", "区分/shelf/B.mp3 = " }.Concat(how == "scan" ? [] : ["区分/shelf/C.mp3 = "]).Order(), await RowsAsync());
        if (how != "both") return;
        await WatchFolders.RemoveAsync(one); // 移除的也只是那一个
        Assert.Equal([other], Settings.Source.WatchFolders);
        Assert.Equal((false, true), (Monitor.GetStatus(one) != null, Monitor.GetStatus(other) != null));
        await WatchFolders.RemoveAsync(other);
    }

    /// <summary>同上，监视着外面那一层，其中一个架子改了名。旁边只有大小写不一样的那一个里面的不跟着走，是一模一样的一份、存储又不提供标识时也不会。</summary>
    /// <param name="isRegistered">改名的架子里的也登记过。</param>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task ShelfRenamedNextToOneWithTheCaseChanged_DoesNotTakeItsSongs(bool isCopy, bool isRegistered)
    {
        var root = At("区分");
        if (!await DistinguishCaseAsync(root)) return;
        if (isCopy) Mount("none");
        foreach (var (shelf, title) in new[] { ("shelf", "旁边的"), ("Shelf", "改名的") })
        {
            var song = Write(Path.Combine(root, shelf, "01.mp3"), isCopy ? "一样的" : title);
            if (isCopy) File.SetLastWriteTimeUtc(song, DateTime.UtcNow.Date.AddDays(-3));
            if (isRegistered || shelf == "shelf") await ImportAsync(song, title);
        }
        Assert.True(await Monitor.StartAsync(root, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(root, again: false, default);
        MoveFolder(Path.Combine(root, "Shelf"), Path.Combine(root, "X"));
        if (isRegistered) await UntilRowsAsync("区分/X/01.mp3 = 改名的", "区分/shelf/01.mp3 = 旁边的");
        else
        {
            await UntilAsync(() => QueuedNames().Contains("X")); // 架子自己当作新放进来的
            Assert.Equal(["区分/shelf/01.mp3 = 旁边的"], await RowsAsync());
        }
        await Monitor.StopAsync(root);
    }

    /// <summary>
    /// 监视着两个只有大小写不一样的架子，其中一个改了名，另一个这时已经不在原处、正好读不到，或者也接着改了名。各跟各的，查库时虽然一起取了出来，通知说的只是其中一个。
    /// </summary>
    /// <param name="how">both 是两个接着改名，away 是另一个先拿走了，unreadable 是看另一个的时候出错。</param>
    [Theory]
    [InlineData("both")]
    [InlineData("away")]
    [InlineData("unreadable")]
    public async Task ShelvesThatDifferOnlyInCase_KeepTheirOwnSongs(string how)
    {
        var root = At("区分");
        if (!await DistinguishCaseAsync(root)) return;
        string In(string name) => Path.Combine(root, name);
        foreach (var name in new[] { "Abba", "ABBA" }) await ImportAsync(Write(Path.Combine(In(name), "01.mp3"), $"{name} 的一首" + new string('x', name[1])), name);
        Assert.True(await Monitor.StartAsync(root, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(root, again: false, default);
        await Task.Delay(IsMac ? 6000 : 4000); // 改名之前早就在那里了
        if (how == "away") MoveFolder(In("Abba"), Folder + "-拿走的");
        if (how == "unreadable") _storage.Failing = path => path == In("Abba") ? new IOException("网络断了一下") : null;
        MoveFolder(In("ABBA"), In("甲"));
        if (how == "both") MoveFolder(In("Abba"), In("乙"));
        string[] expected = ["区分/甲/01.mp3 = ABBA", $"区分/{(how == "both" ? "乙" : "Abba")}/01.mp3 = Abba"];
        await UntilRowsAsync(expected);
        await Task.Delay(Settled);
        Assert.Equal(expected.Order(), await RowsAsync());
        await Monitor.StopAsync(root);
    }

    /// <summary>不区分大小写的也一样：原来的专辑拿走了，又放进来只有大小写不一样的另一张，它再改名的时候，跟着走的是它自己的歌，不是原来那一张的。</summary>
    [Fact]
    public async Task AlbumThatReplacedOneInAnotherSpelling_TakesItsOwnSongAlong()
    {
        await ImportAsync(Write(At("Some album", "01.mp3"), "旧的一首"), "旧单曲");
        if (!Path.Exists(At("SOME ALBUM"))) return;
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        MoveFolder(At("Some album"), Folder + "-拿走的");
        await Task.Delay(IsMac ? 4000 : 500);
        await StageAsync(Write(At("SOME ALBUM", "01.mp3"), "另一张专辑里的，完全不一样，也长得多"), "新单曲");
        await Task.Delay(IsMac ? 6000 : 4000); // 改名之前早就在那里了
        MoveFolder(At("SOME ALBUM"), At("X"));
        await UntilRowsAsync("Some album/01.mp3 = 旧单曲", "X/01.mp3 = 新单曲");
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 反过来，磁盘上只有一个架子，以前用两种写法登记过里面的。架子改名之后两边的都跟过去，改标签的软件换过一份的也一样，放着它的还是登记时的那个文件夹。文件夹的标识证明不了的存储上，换过一份的留在原处。
    /// </summary>
    [Fact]
    public async Task ShelfRegisteredInTwoSpellings_IsFollowedAsOne()
    {
        await ImportAsync(Write(At("Some shelf", "01.mp3"), "一"), "一");
        await ImportAsync(Write(At("Some shelf", "02.mp3"), "二"), "二");
        await ImportAsync(Write(At("Some shelf", "03.mp3"), "三"), "三");
        if (!Path.Exists(At("SOME SHELF"))) return;
        var isProof = FileIdentity.IsProof(FileIdentity.Read(At("Some shelf")));
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        foreach (var (id, path) in new[] { (2, At("SOME SHELF", "02.mp3")), (3, At("SOME SHELF", "03.mp3")) })
            await Use<MediaDbContext>().RunAsync(db => db.MediaSources.Where(s => s.Id == id).ExecuteUpdateAsync(set => set.SetProperty(s => s.FullPath, path).SetProperty(s => s.EntryFilePath, path)));
        Retag(At("Some shelf", "03.mp3"));
        MoveFolder(At("Some shelf"), At("X"));
        await UntilRowsAsync("X/01.mp3 = 一", "X/02.mp3 = 二", isProof ? "X/03.mp3 = 三" : "SOME SHELF/03.mp3 = 三");
        await Monitor.StopAsync(Folder);
    }
}
