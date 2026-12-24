using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Tasks;
using NineKgTools.Core.Services.Tasks.IdentificationTasks;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>监视收下之后，那个位置上又变了：接着写完了，或者换成了别的。</summary>
public sealed class PausedWriterTests() : RenameFixture(patience: IsMac ? 5 : 1, settle: 0.2, check: 1)
{
    private async Task StartAsync()
    {
        Write(At("说明.txt"), "x");
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
    }

    /// <summary>这个位置上还没有执行的识别任务。</summary>
    private string[] QueuedAt(string path)
    {
        var tasks = Root.GetRequiredService<TaskMetadataStore>();
        return tasks.GetActiveTaskIds().Where(id => tasks.Find(id)?.Task is SingleSourceIdentificationTask task && task.SourcePath == path).ToArray();
    }

    /// <summary>等它再提交一次识别，然后执行。</summary>
    private async Task IdentifyAgainAsync(string path, string[] before)
    {
        await UntilAsync(() => QueuedAt(path).Except(before).Any());
        await Root.GetRequiredService<UnifiedTaskService>().ExecuteTaskAsync(QueuedAt(path).Except(before).Single(), null);
    }

    private Task<MediaSource> FindAsync(string path) =>
        Use<MediaDbContext>().RunAsync(db => db.MediaSources.AsNoTracking().Include(s => s.MediaBase).SingleAsync(s => s.FullPath == path));

    /// <summary>
    /// 写的一边停下来很久，流一直开着，之后又接着写完。Windows 上看得出还有程序开着写，写完才收。Linux 和 macOS 上看不出来，会先收下一半，
    /// 写完之后要再核对一次：没有匹配上的重新识别，已入库和等着确认的换成写完之后的大小和内容，不能一直记着一半的样子。
    /// </summary>
    [Theory]
    [InlineData("unidentified", "")]
    [InlineData("pending", "")]
    [InlineData("imported", "")]
    [InlineData("imported", "none")] // 存储不提供标识，靠收下之后一直看着
    public async Task FileWhoseWriterStopsForAWhile_IsCheckedAgainWhenItIsComplete(string state, string kind)
    {
        if (IsMac && kind == "none") return; // 接着写的时候系统会再说一次新增，盖上来的另一个也是这样，分不清
        if (kind == "none") Mount("none");
        await StartAsync();
        var path = At("作品.mp3");
        string[] queued = [];
        await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite))
        {
            await file.WriteAsync(new byte[1000]);
            await file.FlushAsync();
            if (OperatingSystem.IsWindows())
            {
                await Task.Delay(Settled * 2);
                Assert.Empty(QueuedNames());
            }
            else
            {
                await UntilAsync(() => QueuedAt(path).Length == 1);
                if (state == "imported") await ImportAsync(path, "作品");
                else if (state == "pending") await StageAsync(path, "候选");
                else await IdentifyAgainAsync(path, []);
                queued = QueuedAt(path);
            }
            await file.WriteAsync(new byte[5000]);
        }
        if (OperatingSystem.IsWindows())
        {
            await UntilAsync(() => QueuedAt(path).Length == 1);
            await Monitor.StopAsync(Folder);
            return;
        }
        await IdentifyAgainAsync(path, queued);
        var source = await FindAsync(path);
        Assert.True(SeenFile.HasSameContent(source.FileKey, path));
        Assert.Equal(state == "imported" ? 6000 : null, source.MediaBase?.Size);
        await Task.Delay(Settled);
        Assert.Equal(queued, QueuedAt(path)); // 之后没有再变，不用又来一次
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 登记过的位置上放进来了另一个同名的，写到一半停下来，之后又接着写完。存储不提供标识，证明不了还是登记的那一个，不能把它的记录换掉。
    /// </summary>
    [Fact]
    public async Task AnotherFileWrittenWithAPauseWhereOneWasRegistered_DoesNotTakeItsRecord()
    {
        if (OperatingSystem.IsWindows()) return; // 写完才收，不会先收下一半
        Mount("none");
        var path = Write(At("作品.mp3"), "登记的那一个");
        await ImportAsync(path, "作品");
        var before = (await FindAsync(path)).FileKey;
        await StartAsync();
        File.Delete(path);
        await Task.Delay(IsMac ? 1500 : 300);
        await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite))
        {
            await file.WriteAsync(new byte[1000]);
            await file.FlushAsync();
            await UntilAsync(() => QueuedAt(path).Length == 1);
            await IdentifyAgainAsync(path, []);
            await file.WriteAsync(new byte[5000]);
        }
        await IdentifyAgainAsync(path, []);
        Assert.Equal(before, (await FindAsync(path)).FileKey);
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// macOS 上文件接着写的时候，系统会再说一次新增。标识没有变，就是收下的那一个又写了些，记下的大小和内容要换成写完之后的。
    /// 标识变了的是盖上来的另一个，不能替用户认下来。这里从监视文件夹外面移进来盖住它，也只会收到新增的通知。
    /// </summary>
    [Theory]
    [InlineData("imported", true)]
    [InlineData("pending", true)]
    [InlineData("imported", false)]
    [InlineData("pending", false)]
    public async Task FileNoticedAgain_IsRememberedAsItIsNowOnlyIfItIsTheSameOne(string state, bool isSame)
    {
        if (OperatingSystem.IsWindows()) return; // 盖住之前会先通知原来的不在了
        await StartAsync();
        var path = Write(At("作品.mp3"), "写了一半");
        await UntilAsync(() => QueuedAt(path).Length == 1);
        if (state == "imported") await ImportAsync(path, "作品");
        else await StageAsync(path, "候选");
        var (before, identity) = ((await FindAsync(path)).FileKey, FileIdentity.Read(path));
        if (isSame) _storage.Alter = (place, found) => place == path ? found with { Identity = identity } : found;
        var queued = QueuedAt(path);
        File.Move(Write(Folder + "-另一边.mp3", "写了一半，又接着写完了"), path, overwrite: true);
        await IdentifyAgainAsync(path, queued);
        var source = await FindAsync(path);
        Assert.Equal(isSame, SeenFile.HasSameContent(source.FileKey, path));
        Assert.Equal(isSame, before != source.FileKey);
        if (state == "imported") Assert.Equal(isSame, source.MediaBase!.Size == new FileInfo(path).Length);
        await Monitor.StopAsync(Folder);
    }

    /// <summary>收下之后没有多久，里面的歌整个换成了别的。文件夹还是那一个，也没有它的通知，但这不是接着写完，入库时照样请用户核对。</summary>
    [Fact]
    public async Task SongsReplacedSoonAfterTheAlbumWasTaken_StillNeedToBeReviewed()
    {
        await StartAsync();
        Write(At("专辑", "01.mp3"), "专辑里的歌");
        await UntilAsync(() => QueuedAt(At("专辑")).Length == 1);
        await StageAsync(At("专辑"), "候选");
        var queued = QueuedAt(At("专辑"));
        File.Delete(At("专辑", "01.mp3"));
        Write(At("专辑", "别的歌.mp3"), "完全不相干的另一首");
        await IdentifyAgainAsync(At("专辑"), queued);
        var draft = (await Use<PendingIdentificationService>().RunAsync(s => s.LoadDraftAsync(1)))!;
        var problem = await Assert.ThrowsAsync<MediaConflictException>(() => Use<FilesService>().RunAsync(s => s.CommitAsync(draft)));
        Assert.Contains("01.mp3", problem.Message);
        await Monitor.StopAsync(Folder);
    }

    /// <summary>收下之后没有多久，启动程序和另一部的互换了，最大的数据文件没有换。再核对一次时不能把换过的入口记下来，打开时要说明它是哪一部的。</summary>
    [Fact]
    public async Task LauncherSwappedSoonAfterTheGameWasTaken_IsStillNoticed()
    {
        void WriteGame(string name)
        {
            Write(At(name, "数据.pak"), new string('数', 1000) + name);
            Write(At(name, "start.exe"), name + "的启动程序");
        }
        WriteGame("另一部");
        await ImportAsync(At("另一部"), "另一部");
        await ChooseAsync(1, At("另一部", "start.exe"));
        await StartAsync();
        WriteGame("作品");
        await UntilAsync(() => QueuedAt(At("作品")).Length == 1);
        await ImportAsync(At("作品"), "作品");
        await ChooseAsync(2, At("作品", "start.exe"));
        var queued = QueuedAt(At("作品"));
        Swap(At("作品", "start.exe"), At("另一部", "start.exe"));
        await IdentifyAgainAsync(At("作品"), queued);
        Assert.Contains("另一部", (await CheckEntryAsync(2)).Problem);
        await Monitor.StopAsync(Folder);
    }

    /// <summary>收下之后换成了另一个同名的。收到通知的那一边会识别它，原来那一个不用再看着，不能又提交一次。</summary>
    [Fact]
    public async Task FileReplacedAfterItWasTaken_IsIdentifiedOnceMore()
    {
        await StartAsync();
        Write(At("作品.mp3"), "旧版");
        await UntilAsync(() => QueuedNames().Contains("作品.mp3"));
        File.Delete(At("作品.mp3"));
        await Task.Delay(IsMac ? 1500 : 300);
        Write(At("作品.mp3"), "换上来的新版");
        await Task.Delay(TimeSpan.FromSeconds(IsMac ? 16 : 12)); // 收下之后又变过的，七八秒之后会再识别一次
        Assert.Equal(["作品.mp3", "作品.mp3"], QueuedNames().Where(name => name != "说明.txt"));
        await Monitor.StopAsync(Folder);
    }
}
