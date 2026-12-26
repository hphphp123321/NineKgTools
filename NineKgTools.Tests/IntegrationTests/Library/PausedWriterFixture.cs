using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Source;
using NineKgTools.Core.Services.Tasks;
using NineKgTools.Core.Services.Tasks.IdentificationTasks;
using Serilog;
using Xunit.Abstractions;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>往监视文件夹里放一个，在拷完之前、拷完之后做各种事。</summary>
public abstract class PausedWriterFixture(ITestOutputHelper output) : RenameFixture(patience: IsMac ? 5 : 1, settle: 0.2, check: 1, output)
{
    private protected async Task StartAsync(IdentificationOptions? options = null)
    {
        Write(At("说明.txt"), "x");
        Assert.True(await Monitor.StartAsync(Folder, "watch", options ?? new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
    }

    /// <summary>这个位置上还没有执行的识别任务。</summary>
    private protected string[] QueuedAt(string path)
    {
        var tasks = Root.GetRequiredService<TaskMetadataStore>();
        return tasks.GetActiveTaskIds().Where(id => tasks.Find(id)?.Task is SingleSourceIdentificationTask task && task.SourcePath == path).ToArray();
    }

    private protected Task UntilTakenAsync(string path) => UntilAsync(() => QueuedAt(path).Length == 1);

    /// <summary>等它再提交一次识别。</summary>
    private protected async Task<string> UntilQueuedAgainAsync(string path, string[] before)
    {
        await UntilAsync(() => QueuedAt(path).Except(before).Any());
        return QueuedAt(path).Except(before).Single();
    }

    private protected Task IdentifyAsync(string task) => Root.GetRequiredService<UnifiedTaskService>().ExecuteTaskAsync(task, null);

    private protected async Task IdentifyAgainAsync(string path, string[] before) => await IdentifyAsync(await UntilQueuedAgainAsync(path, before));

    private protected Task<MediaSource> FindAsync(string path) =>
        Use<MediaDbContext>().RunAsync(db => db.MediaSources.AsNoTracking().Include(s => s.MediaBase).SingleAsync(s => s.FullPath == path));

    /// <summary>打开待入库的候选。</summary>
    private protected async Task<MediaDraft> OpenAsync(string path)
    {
        var id = (await FindAsync(path)).Id;
        return (await Use<PendingIdentificationService>().RunAsync(s => s.LoadDraftAsync(id)))!;
    }

    /// <summary>重新打开待入库的候选，直接入库。换过的要先请用户核对，这时返回说明。</summary>
    private protected async Task<string?> CommitAsync(string path) => await CommitAsync(await OpenAsync(path));

    private protected async Task<string?> CommitAsync(MediaDraft draft)
    {
        try
        {
            await Use<FilesService>().RunAsync(s => s.CommitAsync(draft));
            return null;
        }
        catch (MediaConflictException ex) { return ex.Message; }
    }

    /// <summary>从监视文件夹外面移进来，盖住原来的。Windows 上监视可能刚好开着它，和用户一样再试一次。</summary>
    private protected void Cover(string path, string content)
    {
        var other = Write($"{Folder}-外面的{++_covers}", content);
        for (var i = 0; ; i++)
            try
            {
                Log.Debug("测试：盖住 {Path}", path);
                File.Move(other, path, overwrite: true);
                return;
            }
            catch (Exception ex) when (OperatingSystem.IsWindows() && i < 100 && ex is IOException or UnauthorizedAccessException) { Thread.Sleep(10); }
    }

    private int _covers;

    /// <summary>这个位置上排着队的识别都执行了。</summary>
    private protected async Task ExecuteAsync(string path) { foreach (var task in QueuedAt(path)) await IdentifyAsync(task); }

    /// <summary>等到记下的是现在的全部内容。</summary>
    private protected Task UntilWholeAsync(string path) => UntilAsync(async () =>
    {
        await ExecuteAsync(path);
        return SeenFile.HasWholeContent((await FindAsync(path)).FileKey, path, Directory.Exists(path));
    });

    /// <summary>存储断开了，监视知道了。</summary>
    private protected async Task DisconnectAsync()
    {
        _storage.Failing = place => place == Folder ? new IOException("网络断了一下") : null;
        await UntilAsync(() => Monitor.GetStatus(Folder)!.IsRecovering);
    }

    /// <summary>接上了，补扫找到了断开期间放进来的，正在等它写完。</summary>
    private protected async Task ReconnectAsync()
    {
        _storage.Failing = null;
        await UntilAsync(() => !Monitor.GetStatus(Folder)!.IsRecovering);
        await Task.Delay(500);
    }

    /// <summary>用户从待识别列表里移除。</summary>
    private protected async Task RemoveAsync(string path)
    {
        var id = (await FindAsync(path)).Id;
        await Use<SourceService>().RunAsync(s => s.RemoveUnidentifiedAsync(id));
    }

    /// <summary>用户把作品移出媒体库。</summary>
    private protected async Task RemoveFromLibraryAsync(string path)
    {
        var id = (await FindAsync(path)).MediaBase!.Id;
        await Use<MediaService>().RunAsync(async s =>
        {
            await s.RemoveMediaAsync(id);
            return true;
        });
    }

    /// <summary>用户丢弃候选，来源留在待识别列表里。</summary>
    private protected async Task DiscardAsync(string path)
    {
        var draft = await OpenAsync(path);
        await Use<PendingIdentificationService>().RunAsync(s => s.DiscardAsync(draft));
    }

    /// <summary>扫描一遍，识别的任务排着队。</summary>
    private protected async Task ScanAsync(IdentificationOptions? options = null) => await Root.GetRequiredService<UnifiedTaskService>().ExecuteParentTaskAsync(
        await Use<FilesService>().RunAsync(s => s.IdentifyBatchMedia(Folder, options ?? new IdentificationOptions(), startMonitoring: false)), null);

    /// <summary>扫描不等写完。扫描的时候一直在往里写，监视不会抢在它前面。</summary>
    /// <param name="path">正在写的那一个。</param>
    private protected Task ScanWhileWritingAsync(string path, bool autoAdd, Func<Task>? before = null) => WhileWritingAsync(path, async () =>
    {
        if (before != null) await before();
        await ScanAsync(new() { AutoAddToDatabase = autoAdd });
    });

    /// <summary>期间一直在往里写，监视等不到它写完。</summary>
    private protected static async Task WhileWritingAsync(string path, Func<Task> act)
    {
        using var done = new CancellationTokenSource();
        var writing = Task.Run(async () =>
        {
            for (; !done.IsCancellationRequested; await Task.Delay(50)) File.AppendAllText(path, "写");
        });
        try { await act(); }
        finally
        {
            await done.CancelAsync();
            await writing;
        }
    }
}
