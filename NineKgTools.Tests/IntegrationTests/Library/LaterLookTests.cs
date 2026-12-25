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
