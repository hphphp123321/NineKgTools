using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Source;
using NineKgTools.Core.Services.Tasks;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>监视文件夹里改名。系统的通知只有一次，处理却可能晚一点，这期间又有别的变化时，记录要跟到对的文件上，跟不准的留在原处。</summary>
public sealed class WatchedRenameTests : LibraryFixture, IDisposable
{
    private static readonly bool IsMac = OperatingSystem.IsMacOS(); // 通知来得慢，挨得很近的几次改名还会合并成一条

    // 再看一次的间隔设得很长，测试里能跟过去就说明不是碰巧等到的
    private readonly HungStorage _storage = new() { Limit = TimeSpan.FromSeconds(1), PatientLimit = TimeSpan.FromSeconds(IsMac ? 3 : 1), RetryAfter = TimeSpan.FromMinutes(5) };

    private ScopedOperation<T> Use<T>() where T : notnull => Root.GetRequiredService<ScopedOperation<T>>();
    private MonitorService Monitor => Root.GetRequiredService<MonitorService>();

    protected override void ConfigureServices(IServiceCollection services, Config config)
    {
        services.RemoveAll<StorageProbe>();
        services.AddSingleton<StorageProbe>(_storage);
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(null);
    }

    public void Dispose() => _storage.Recover();

    private string At(params string[] parts) => Path.Combine([Folder, .. parts]);

    private static string Write(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private async Task ImportAsync(string path, string title) =>
        await Use<FilesService>().RunAsync(async s => await s.CommitAsync((await s.BeginManualAddAsync(path)).CreateDraft(title, TopCategory.Audio)));

    private async Task StageAsync(string path, string title) =>
        await Use<FilesService>().RunAsync(async s => await s.SavePendingAsync((await s.BeginManualAddAsync(path)).CreateDraft(title, TopCategory.Audio)));

    /// <summary>登记的位置和标题，待入库的候选也算。</summary>
    private Task<string[]> RowsAsync() => Use<MediaDbContext>().RunAsync(async db =>
    {
        var pending = (await db.PendingIdentifications.AsNoTracking().ToListAsync()).ToDictionary(p => p.MediaSourceId, p => JsonDocument.Parse(p.MediaBaseJson).RootElement.GetProperty("Title").GetString());
        return (await db.MediaSources.AsNoTracking().Include(s => s.MediaBase).ToListAsync())
            .Select(s => $"{Path.GetRelativePath(Folder, s.FullPath).Replace('\\', '/')} = {s.MediaBase?.Title ?? pending.GetValueOrDefault(s.Id)}").Order().ToArray();
    });

    private static async Task UntilAsync(Func<Task<bool>> condition, int seconds = 30)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        while (!await condition()) await Task.Delay(50, timeout.Token);
    }

    private Task UntilAsync(Func<bool> condition) => UntilAsync(() => Task.FromResult(condition()));

    private async Task UntilRowsAsync(params string[] rows)
    {
        try { await UntilAsync(async () => (await RowsAsync()).SequenceEqual(rows.Order())); }
        catch (OperationCanceledException) { Assert.Equal(rows.Order(), await RowsAsync()); }
    }

    /// <summary>测试里的文件都是刚建好的，当作一小时以前就有了。刚建好的和改名之后才换上的分不清。</summary>
    private void PretendTheyAreOld() =>
        _storage.Alter = (_, found) => found.Identity is { } identity ? found with { Identity = Shift(identity, TimeSpan.FromHours(-1)) } : found;

    /// <summary>一个接一个地改名。macOS 上等通知到了再改下一个，已经处理完的看不到，等一秒。</summary>
    private async Task RenameAsync(params (string From, string To)[] names)
    {
        foreach (var (from, to) in names)
        {
            Directory.Move(At(from), At(to));
            for (var i = 0; IsMac && i < 20 && !Monitor.FindBeingRenamed().Contains(At(to)); i++) await Task.Delay(50);
        }
    }

    private static string Shift(string identity, TimeSpan by, string? index = null)
    {
        var parts = identity.Split(':');
        parts[2] = index ?? parts[2];
        parts[3] = (Convert.ToInt64(parts[3], 16) + (parts[0] == "win" ? by.Ticks : (long)by.TotalSeconds)).ToString("x");
        return string.Join(':', parts);
    }

    [Theory]
    [InlineData(true)] // 手动添加的作品，没有作品页，补扫时认不出来
    [InlineData(false)] // 用户自己改选过的候选
    public async Task RenamedDuringAnOutage_KeepsItsRecordWhenTheStorageIsBack(bool imported)
    {
        var path = At("RJ123456");
        Write(Path.Combine(path, "01.mp3"), "01");
        await (imported ? ImportAsync(path, "用户自己填的") : StageAsync(path, "用户自己填的"));
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions { AutoAddToDatabase = true }));
        _storage.Hang(Folder);
        Directory.Move(path, At("社团 - 专辑 RJ123456"));
        await UntilAsync(() => Monitor.GetStatus(Folder)!.IsRecovering);
        _storage.Recover();
        await UntilRowsAsync("社团 - 专辑 RJ123456 = 用户自己填的");
        await UntilAsync(() => !Monitor.GetStatus(Folder)!.IsRecovering);
        await Task.Delay(1000);
        Assert.Empty(Root.GetRequiredService<TaskMetadataStore>().GetActiveTaskIds()); // 没有当成新的作品再识别一遍
        await Monitor.StopAsync(Folder);
    }

    [Theory]
    [InlineData(false)] // 批量改名的工具接连改的
    [InlineData(true)] // 存储断开了，恢复之后才核对
    public async Task FoldersThatChangeNamesInARow_KeepTheirOwnWorks(bool outage)
    {
        PretendTheyAreOld();
        foreach (var name in new[] { "A", "D", "E", "F" })
        {
            Write(At(name, "01.mp3"), $"{name} 里的");
            Directory.SetLastWriteTimeUtc(At(name), DateTime.UtcNow.AddHours(-1));
        }
        await ImportAsync(At("A"), "专辑 A");
        foreach (var name in new[] { "A", "E", "F" }) await ImportAsync(At(name, "01.mp3"), $"{name} 里的单曲");
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        if (outage) _storage.Hang(Folder);
        // A 改了两次，D 用了它中间的名字。E 和 F 互换了名字
        await RenameAsync(("A", "B"), ("B", "C"), ("D", "B"), ("E", "临时"), ("F", "E"), ("临时", "F"));
        if (outage)
        {
            await UntilAsync(() => Monitor.GetStatus(Folder)!.IsRecovering);
            _storage.Recover();
        }
        await UntilRowsAsync("C = 专辑 A", "C/01.mp3 = A 里的单曲", "E/01.mp3 = F 里的单曲", "F/01.mp3 = E 里的单曲");
        await Monitor.StopAsync(Folder);
    }

    [Fact]
    public async Task NewNameTakenByAnotherFolderWhileNotListening_DoesNotGetTheRecords()
    {
        // 改名之后存储断开，不再收得到通知。这期间改名的被拿走了，很久以前就有的另一个文件夹用了这个名字
        PretendTheyAreOld();
        foreach (var name in new[] { "A", "D" })
        {
            Write(At(name, "01.mp3"), $"{name} 里的");
            Directory.SetLastWriteTimeUtc(At(name), DateTime.UtcNow.AddHours(-1));
        }
        await ImportAsync(At("A"), "专辑 A");
        await ImportAsync(At("A", "01.mp3"), "A 里的单曲");
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        _storage.Hang(Folder);
        Directory.Move(At("A"), At("B"));
        await UntilAsync(() => Monitor.GetStatus(Folder)!.IsRecovering);
        await Task.Delay(500); // 监听器已经释放
        Directory.Move(At("B"), Folder + "-taken");
        Directory.Move(At("D"), At("B"));
        _storage.Recover();
        await UntilAsync(() => !Monitor.GetStatus(Folder)!.IsRecovering);
        await Task.Delay(500);
        Assert.Equal(["A = 专辑 A", "A/01.mp3 = A 里的单曲"], await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    [Fact]
    public async Task FileSavedByWayOfABackup_KeepsItsRecordInPlace()
    {
        // 不少软件这样保存：原文件改名留作备份，写好的临时文件再改成原来的名字
        var path = Write(At("作品.mp3"), "content");
        await ImportAsync(path, "作品");
        Assert.True(await Monitor.StartAsync(Folder, "watch", null));
        Write(At("作品.mp3.new"), "content with new tags");
        _storage.Hang(Folder);
        File.Move(path, At("作品.mp3.old"));
        File.Move(At("作品.mp3.new"), path);
        await Task.Delay(300);
        _storage.Recover();
        await Task.Delay(1500);
        Assert.Equal(["作品.mp3 = 作品"], await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    [Theory]
    [InlineData("silent")] // 没有答复
    [InlineData("mount point")] // 没有接上，挂载点是空的
    [InlineData("link")] // 没有接上，链接指向的位置不在了
    public async Task WorksOnAnotherStorageInside_FollowOnceItIsBack(string kind)
    {
        // 文件夹里单独接入了一块存储，改名时恰好没有接上。系统对它上面的文件回答的可能是“没有这个名字”，不是“读不到”。
        if (kind == "link" && OperatingSystem.IsWindows()) return; // 建目录链接要额外的权限
        var (before, remote, detached) = (At("影视"), Folder + "-remote", Folder + "-detached");
        var mount = Path.Combine(before, "网盘");
        Write(Path.Combine(before, "说明.txt"), "x");
        if (kind == "link") Directory.CreateSymbolicLink(mount, Directory.CreateDirectory(remote).FullName);
        await ImportAsync(Write(Path.Combine(mount, "作品.mp3"), "content"), "网盘上的");
        // 它是另一块存储：设备号不一样
        await Use<MediaDbContext>().RunAsync(async db =>
        {
            var source = await db.MediaSources.SingleAsync();
            source.FileKey = string.Join(':', source.FileKey!.Split(':').Select((part, i) => i == 1 ? "7f" : part));
            await db.SaveChangesAsync();
        });
        await ImportAsync(Write(Path.Combine(before, "换掉了.mp3"), "content"), "本地的");
        File.Delete(Path.Combine(before, "换掉了.mp3"));
        Write(Path.Combine(before, "换掉了.mp3"), "完全不同的另一个文件");
        if (kind == "link") Directory.Move(remote, detached);
        if (kind == "mount point") { Directory.Move(mount, detached); Directory.CreateDirectory(mount); }

        Assert.True(await Monitor.StartAsync(Folder, "watch", null));
        if (kind == "silent") _storage.Hang(At("影视 (2024)", "网盘"));
        Directory.Move(before, At("影视 (2024)"));
        await Task.Delay(2500);
        // 等着的时候又改了一次名
        Directory.Move(At("影视 (2024)"), At("影视 [2024]"));
        await Task.Delay(500);
        mount = At("影视 [2024]", "网盘");
        if (kind == "link") Directory.Move(detached, remote);
        if (kind == "mount point") { Directory.Delete(mount); Directory.Move(detached, mount); }
        _storage.Recover();
        Directory.SetLastWriteTimeUtc(Folder, DateTime.UtcNow.AddMinutes(20)); // 过了很久。第一次看就知道换掉了的，之后也不能跟过去
        await Monitor.ReconcileAsync(Folder);
        await UntilRowsAsync("影视 [2024]/网盘/作品.mp3 = 网盘上的", "影视/换掉了.mp3 = 本地的");
        await Monitor.StopAsync(Folder);
        if (kind == "link") Directory.Delete(remote, true);
    }

    [Fact]
    public async Task RenamesWaitingForEachOtherAtExit_AreAllFinished()
    {
        // 退出之后再也收不到这些通知。两个文件夹互换名字，退出时第一次改名正在核对，后面两次在等它
        foreach (var name in new[] { "E", "F" }) await ImportAsync(Write(At(name, "01.mp3"), $"{name} 里的"), $"{name} 里的单曲");
        Assert.True(await Monitor.StartAsync(Folder, "watch", null));
        var looking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _storage.Failing = path =>
        {
            if (Path.GetDirectoryName(path) == Folder && looking.TrySetResult()) Thread.Sleep(IsMac ? 2500 : 800);
            return null;
        };
        await RenameAsync(("E", "临时"), ("F", "E"), ("临时", "F"));
        await looking.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await Task.Delay(300);
        await Monitor.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(["E/01.mp3 = F 里的单曲", "F/01.mp3 = E 里的单曲"], await RowsAsync());
    }

    [Theory]
    [InlineData("replaced", true)] // 换过更好的版本，后来才改名
    [InlineData("fat", true)] // Windows 上的 FAT、exFAT：名字变长时文件编号就变了，改名也不更新上一级的修改时间
    [InlineData("fat", false)]
    [InlineData("copy", true)] // macOS 拷文件时保留创建时间，那是另一份，不能接管原来的记录
    public async Task RenamedFile_IsRecognised(string kind, bool imported)
    {
        var (path, renamed) = (Write(At("作品.mp3"), "content"), At("一个长得多的新名字.mp3"));
        var index = "a";
        if (kind == "fat") _storage.Alter = (_, found) => found.Identity == null ? found : found with { Identity = $"win:1:{index}:1d9000000000000" };
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (kind == "copy") _storage.Alter = (_, found) => found.Identity == null ? found : found with { Identity = $"mac:1:{index}:{now:x}:0" };
        await (imported ? ImportAsync(path, "作品") : StageAsync(path, "作品"));
        File.Move(path, renamed);
        if (kind == "replaced")
        {
            File.WriteAllText(renamed, "a better version");
            _storage.Alter = (_, found) => found.Identity is { } identity ? found with { Identity = Shift(identity, TimeSpan.FromHours(-1), index: "7f") } : found;
        }
        index = "b";
        if (kind == "fat") Directory.SetLastWriteTimeUtc(Folder, DateTime.UtcNow.AddYears(-1));
        await Use<SourceService>().RunAsync(s => s.MoveAsync(path, renamed, default));
        Assert.Equal([(kind == "copy" ? "作品.mp3" : "一个长得多的新名字.mp3") + " = 作品"], await RowsAsync());
    }
}
