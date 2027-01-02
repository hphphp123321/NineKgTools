using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Tasks;
using NineKgTools.Core.Services.Tasks.IdentificationTasks;
using Xunit.Abstractions;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>收下之后要再看十分钟，存储可能正好在这时断开、没有答复。这里的十分钟只有六秒多。</summary>
public sealed class LaterLookTests(ITestOutputHelper output) : RenameFixture(patience: IsMac ? 5 : 1, settle: 0.02, check: 1, output)
{
    private string[] QueuedAt(string path)
    {
        var tasks = Root.GetRequiredService<TaskMetadataStore>();
        return tasks.GetActiveTaskIds().Where(id => tasks.Find(id)?.Task is SingleSourceIdentificationTask task && task.SourcePath == path).ToArray();
    }

    private async Task RunQueuedAsync(string path)
    {
        foreach (var task in QueuedAt(path)) await Root.GetRequiredService<UnifiedTaskService>().ExecuteTaskAsync(task, null);
    }

    private Task<bool> IsRememberedAsync(string path) => Use<MediaDbContext>().RunAsync(async db =>
        SeenFile.HasSameContent((await db.MediaSources.AsNoTracking().SingleAsync(s => s.FullPath == path)).FileKey, path));

    /// <summary>监视收下写到一半的，入了库。</summary>
    private async Task<string> ImportHalfAsync(string name, string? song = null)
    {
        Write(At("说明.txt"), "x");
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        var path = At(name);
        Write(song == null ? path : At(name, song), "写了一半");
        _storage.Silent?.Create(name);
        await UntilAsync(() => QueuedAt(path).Length > 0);
        await ImportAsync(path, "作品");
        await RunQueuedAsync(path);
        return path;
    }

    /// <summary>写完之后再核对，轮到的那一刻存储正好读不出来。之后要再对一遍，还是读不出来的过一会儿再试，不能一直记着一半的样子。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordThatCouldNotBeUpdated_IsUpdatedAfterwards(bool isFolder)
    {
        var (path, tries) = (isFolder ? await ImportHalfAsync("专辑", "01.mp3") : await ImportHalfAsync("作品.mp3"), 0);
        File.AppendAllText(isFolder ? Path.Combine(path, "01.mp3") : path, "，又接着写完了");
        await UntilAsync(() => QueuedAt(path).Length > 0);
        if (isFolder) _storage.Alter = (at, found) => at == path && ++tries <= 2 ? new FoundFile(PathState.Unknown, IsFolder: false, null) : found;
        else _storage.AlterListing = source => ++tries <= 2 ? throw new IOException("网络断了一下") : source;
        await RunQueuedAsync(path);
        Assert.False(await IsRememberedAsync(path));
        await UntilAsync(() => IsRememberedAsync(path));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>写完了，正要再识别一次的那一刻，存储断开了，露出来的是挂载点。接回来之后再看，不能就这样不管了，一直记着一半的样子。</summary>
    [Fact]
    public async Task StorageLostOnceItIsWritten_DoesNotEndTheLook()
    {
        var (isSeen, lost, path) = (false, 0, await ImportHalfAsync("作品.mp3"));
        _storage.Alter = (at, found) =>
        {
            if (at == path && Environment.StackTrace.Contains("SeeAsync")) isSeen = true;
            return found;
        };
        _storage.Failing = at =>
        {
            if (!isSeen || at != path || Interlocked.Exchange(ref lost, 1) == 1) return null;
            MoveFolder(Folder, Folder + "-detached");
            Write(At("挂载点.txt"), "x");
            return null;
        };
        File.AppendAllText(path, "，又接着写完了");
        bool IsRecovering() => Monitor.GetStatus(Folder)!.IsRecovering;
        await UntilAsync(() => Volatile.Read(ref lost) == 1 && IsRecovering());
        await UntilAsync(() => !IsRecovering());
        MoveFolder(Folder, Folder + "-mount");
        MoveFolder(Folder + "-detached", Folder);
        await UntilAsync(IsRecovering);
        await UntilAsync(() => !IsRecovering());
        await UntilAsync(async () =>
        {
            await RunQueuedAsync(path);
            return await IsRememberedAsync(path);
        });
        await Monitor.StopAsync(Folder);
    }

    /// <summary>收下写到一半的，接着只改了大小写，再写完。到新的名字上接着看，不能一直记着一半的样子。</summary>
    /// <param name="isGoneFirst">NTFS 上先说原来的名字没有了，再说改了名。没有了的就是改名的这一个。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HalfWrittenWorkRespelled_IsUpdatedAfterwards(bool isGoneFirst)
    {
        _storage.IsSilent = true; // 由测试来说，在每个系统上都一样
        var (path, respelled) = (await ImportHalfAsync("Song.mp3"), At("SONG.mp3"));
        MoveFolder(path, respelled);
        _storage.Silent!.Rename("Song.mp3", "SONG.mp3", isGoneFirst);
        await UntilRowsAsync("SONG.mp3 = 作品");
        File.AppendAllText(respelled, "，又接着写完了");
        await UntilAsync(async () =>
        {
            await RunQueuedAsync(respelled);
            return await IsRememberedAsync(respelled);
        });
        await Monitor.StopAsync(Folder);
    }

    /// <summary>同上，存储断开的时候改了大小写，又接着写完了，都没有通知。接回来之后，看着它的那一边先发现写法变了，不能就当作看完了：记录对过来之后，要按现在的写法接着看。</summary>
    [Fact]
    public async Task HalfWrittenWorkRespelledDuringAnOutage_IsUpdatedAfterwards()
    {
        var (path, respelled) = (await ImportHalfAsync("Song.mp3"), At("SONG.mp3"));
        _storage.Failing = at => at == Folder || SourcePresence.IsInside(Folder, at) ? new IOException("网络断了一下") : null;
        await UntilAsync(() => Monitor.GetStatus(Folder)!.IsRecovering);
        MoveFolder(path, respelled);
        File.AppendAllText(respelled, "，又接着写完了");
        await Task.Delay(1500); // 隔一秒再试过一次，下一次要再等两秒
        _storage.Failing = null;
        await UntilRowsAsync("SONG.mp3 = 作品");
        await UntilAsync(async () =>
        {
            await RunQueuedAsync(respelled);
            return await IsRememberedAsync(respelled);
        });
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 收下之后接着写，又只改了大小写，改名没有通知。按原来的写法也看得到变化，可是已经没有这个名字了，不能再按它提交：Windows 上那样就算收下过了，现在的名字来的时候不会再识别。
    /// </summary>
    [Fact]
    public async Task WorkRespelledWithoutANotice_IsNotSubmittedByItsFormerName()
    {
        _storage.IsSilent = true;
        Write(At("说明.txt"), "x");
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        Write(At("Song.mp3"), "写了一半");
        _storage.Silent!.Create("Song.mp3");
        await UntilAsync(() => QueuedAt(At("Song.mp3")).Length > 0);
        await RunQueuedAsync(At("Song.mp3"));
        MoveFolder(At("Song.mp3"), At("SONG.mp3"));
        File.AppendAllText(At("SONG.mp3"), "，又接着写完了");
        await Task.Delay(3000); // 一直看着的那一边，安静半秒多就会当作写完了
        Assert.Empty(QueuedAt(At("Song.mp3")));
        _storage.Silent.Create("SONG.mp3");
        await UntilAsync(() => QueuedAt(At("SONG.mp3")).Length > 0);
        await Monitor.StopAsync(Folder);
    }

    /// <summary>
    /// 正在等写完的时候用户自己添加了它，接着存储断开了，期间只改了大小写。存储刚刚接回来、监视还没有重新开始的时候，记录还在原来的写法上，要等对过来之后再看，不能把现在的写法登记成另一条。
    /// </summary>
    [Fact]
    public async Task RegisteredArrivalRespelledDuringAnOutage_IsNotRegisteredAgain()
    {
        Write(At("说明.txt"), "x");
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        var (path, isWriting, fails) = (Write(At("Song.mp3"), "写"), true, 0);
        var writing = Task.Run(async () =>
        {
            for (; Volatile.Read(ref isWriting); await Task.Delay(10)) WriteMore(path, "写");
        });
        await StageAsync(path, "候选");
        _storage.Failing = at => at == Folder && Interlocked.Increment(ref fails) > 0 ? new IOException("网络断了一下") : null;
        await UntilAsync(() => Monitor.GetStatus(Folder)!.IsRecovering);
        Volatile.Write(ref isWriting, false);
        await writing;
        MoveFolder(path, At("SONG.mp3"));
        await Task.Delay(1500); // 隔一秒再试过一次，下一次要再等两秒
        _storage.Failing = null;
        await UntilAsync(async () =>
        {
            await RunQueuedAsync(At("SONG.mp3"));
            return !Monitor.GetStatus(Folder)!.IsRecovering;
        });
        await Task.Delay(Settled);
        await RunQueuedAsync(At("SONG.mp3"));
        Assert.Equal(["SONG.mp3 = 候选"], (await RowsAsync()).Where(row => row.StartsWith("song", StringComparison.OrdinalIgnoreCase)));
        await Monitor.StopAsync(Folder);
    }

    /// <summary>收下一半之后存储断开了很久，比要看的时间还长，另一台电脑接着写完了。接回来之后还要看，断开的时间不算在里面。</summary>
    [Fact]
    public async Task StorageThatIsAwayForLong_DoesNotUseUpTheTime()
    {
        var path = await ImportHalfAsync("作品.mp3");
        MoveFolder(Folder, Folder + "-detached");
        Write(At("残留的.txt"), "残留的");
        await Task.Delay(8000);
        File.AppendAllText(Path.Combine(Folder + "-detached", "作品.mp3"), "，又接着写完了");
        MoveFolder(Folder, Folder + "-mount");
        MoveFolder(Folder + "-detached", Folder);
        await UntilAsync(async () =>
        {
            await RunQueuedAsync(path);
            return await IsRememberedAsync(path);
        });
        await Monitor.StopAsync(Folder);
    }
}
