using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Tasks;
using NineKgTools.Core.Services.Tasks.IdentificationTasks;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>等文件写完的时候、扫描到一半的时候，监视着的恰好换成了另一个文件夹：存储刚刚接上，或者断开之后又接上。整理用的文件夹早就在那里，不能当成刚放进来的作品。</summary>
public sealed class StorageSwitchTests() : RenameFixture(patience: 30)
{
    private string Detached => Folder + "-detached";
    private bool IsRecovering => Monitor.GetStatus(Folder)!.IsRecovering;

    private string[] QueuedNames()
    {
        var tasks = Root.GetRequiredService<TaskMetadataStore>();
        return tasks.GetActiveTaskIds().Select(id => tasks.Find(id)?.Task).OfType<SingleSourceIdentificationTask>().Select(task => task.TaskName).Order().ToArray();
    }

    /// <summary>存储接上了。挂载点里原来放着的被盖在下面，不会收到删除的通知。</summary>
    private void Attach()
    {
        if (Directory.Exists(Folder)) Directory.Move(Folder, Folder + "-leftovers");
        Directory.Move(Detached, Folder);
    }

    [Fact]
    public async Task FolderCreatedInTheMountPoint_IsNotTakenForTheShelfOnTheStorage()
    {
        // 存储还没有接上，别的程序往挂载点里建了一个文件夹。等它写完的时候存储接上了，里面有一个同名的架子
        var shelf = At("按年份整理");
        Write(At("按年份整理", "2024", "某张专辑", "01.mp3"), "架子上的");
        Write(At("别的作品.mp3"), "别的");
        Directory.Move(Folder, Detached);
        Write(At("残留的单曲.mp3"), "残留的");
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        var checking = _storage.PauseAt(shelf);
        Directory.CreateDirectory(shelf);
        await checking.Reached;
        Attach();
        checking.Continue();
        await UntilAsync(() => QueuedNames().Contains("识别: 别的作品.mp3"));
        await Task.Delay(5000);
        Assert.Equal(["识别: 别的作品.mp3"], QueuedNames());
    }

    /// <summary>断开之后露出来的是空的挂载点，监视改为看着它。接回来之后要和原来那块盘上的比，不能和空的比：早就在那里的整理用的文件夹会全成了刚放进来的。</summary>
    [Theory]
    [InlineData("none", false)] // 文件系统不提供标识
    [InlineData("none", true)] // 断开期间大部分都拿走了，和原来的对不太上
    [InlineData("number", false)] // 重新挂载之后编号会变
    [InlineData("", false)]
    public async Task EmptyMountPoint_DoesNotReplaceWhatWasSeenOnTheStorage(string changed, bool isMostlyGone)
    {
        Write(At("按年份整理", "2024", "某张专辑", "01.mp3"), "架子上的");
        Write(At("别的作品.mp3"), "别的");
        string[] gone = isMostlyGone ? ["一", "二", "三", "四"] : [];
        foreach (var name in gone) Write(At(name, "01.mp3"), name);
        Mount(changed);
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);

        Directory.Move(Folder, Detached);
        Directory.CreateDirectory(Folder);
        await UntilAsync(() => IsRecovering);
        await UntilAsync(() => !IsRecovering); // 看着空的挂载点
        Write(Path.Combine(Detached, "两碟专辑", "Disc 1", "01.mp3"), "第一碟");
        Write(Path.Combine(Detached, "两碟专辑", "Disc 2", "01.mp3"), "第二碟");
        foreach (var name in gone) DeleteFolder(Path.Combine(Detached, name));
        Directory.Delete(Folder);
        Directory.Move(Detached, Folder);
        if (changed == "number") Mount(changed, again: true);
        await UntilAsync(() => QueuedNames().Contains("识别: 两碟专辑"));
        await UntilAsync(() => !IsRecovering);
        await Task.Delay(9000); // 等文件写完
        Assert.Equal(["识别: 两碟专辑"], QueuedNames().Where(name => name != "识别: 别的作品.mp3"));
    }

    [Theory]
    [InlineData("before", true)] // 存储接上了，监视还没有发现
    [InlineData("during", true)] // 正在重新监听
    [InlineData("after", true)] // 刚刚重新监听
    [InlineData("after", false)] // 断开的时候文件夹不见了，不是露出了挂载点
    public async Task ScanWhileTheStorageIsReattached_TakesOnlyWhatWasPutInMeanwhile(string moment, bool hasMountPoint)
    {
        var shelf = At("按年份整理");
        Write(At("按年份整理", "2024", "某张专辑", "01.mp3"), "架子上的");
        Write(At("别的作品.mp3"), "别的");
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));

        // 断开期间放进来一张分成两碟的专辑
        Directory.Move(Folder, Detached);
        if (hasMountPoint) Write(At("残留的单曲.mp3"), "残留的");
        await UntilAsync(() => IsRecovering);
        if (hasMountPoint) await UntilAsync(() => !IsRecovering);
        Write(Path.Combine(Detached, "两碟专辑", "Disc 1", "01.mp3"), "第一碟");
        Attach();

        // 扫描列到架子时停下，到了那个时候再继续
        var listing = _storage.PauseAt(shelf);
        var scan = await Use<FilesService>().RunAsync(s => s.IdentifyBatchMedia(Folder, new IdentificationOptions(), startMonitoring: false));
        var scanning = Root.GetRequiredService<UnifiedTaskService>().ExecuteParentTaskAsync(scan, null);
        await listing.Reached;
        var (switching, proceed) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new ManualResetEventSlim(moment != "during"));
        if (moment == "during")
        {
            _storage.Alter = (path, found) =>
            {
                if (path == Folder && switching.TrySetResult()) proceed.Wait();
                return found;
            };
            await switching.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        if (moment == "after")
        {
            await UntilAsync(() => IsRecovering);
            await UntilAsync(() => !IsRecovering);
        }
        listing.Continue();
        await scanning;
        proceed.Set();

        await UntilAsync(() => QueuedNames().Contains("识别: 两碟专辑"));
        await UntilAsync(() => !IsRecovering);
        await Task.Delay(9000); // 重新监听之后还要等文件写完
        Assert.Equal(["识别: 两碟专辑"], QueuedNames().Where(name => name != "识别: 别的作品.mp3"));
    }
}
