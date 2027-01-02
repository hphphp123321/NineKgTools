using System.Collections.Concurrent;
using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Favorites;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Source;
using NineKgTools.Core.Services.Tasks;
using NineKgTools.Core.Services.Tasks.IdentificationTasks;
using Serilog;
using Xunit.Abstractions;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>在监视文件夹里登记好作品，再改名，看记录跟到了哪里。</summary>
/// <param name="patience">存储没有答复时等几秒。</param>
/// <param name="settle">等文件写完时，隔几秒看一次。</param>
/// <param name="check">隔几秒看一次监视着的文件夹还在不在。</param>
/// <param name="output">失败时附上日志，见 <see cref="TestLog"/>。</param>
public abstract class RenameFixture(double patience, double settle = 2, double check = 5, ITestOutputHelper? output = null) : LibraryFixture, IDisposable
{
    private protected TestLog? _log;
    protected static readonly bool IsMac = OperatingSystem.IsMacOS(); // 通知来得慢，挨得很近的几次改名还会合并成一条

    // 再看一次的间隔设得很长，测试里能跟过去就说明不是碰巧等到的
    private protected readonly HungStorage _storage = new() { Limit = TimeSpan.FromSeconds(1), PatientLimit = TimeSpan.FromSeconds(patience), RetryAfter = TimeSpan.FromMinutes(5), SettleInterval = TimeSpan.FromSeconds(settle), CheckInterval = TimeSpan.FromSeconds(check) };

    private protected ScopedOperation<T> Use<T>() where T : notnull => Root.GetRequiredService<ScopedOperation<T>>();
    private protected MonitorService Monitor => Root.GetRequiredService<MonitorService>();

    protected override void ConfigureServices(IServiceCollection services, Config config)
    {
        services.RemoveAll<StorageProbe>();
        services.AddSingleton<StorageProbe>(_storage);
        services.ConfigureDbContext<MediaDbContext>(options => options.AddInterceptors(new Writing(() => Interlocked.Exchange(ref _beforeWriting, null)?.Invoke() ?? Task.CompletedTask, () => Interlocked.Exchange(ref _beforeCommitting, null)?.Invoke())));
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(null);
        if (output != null) _log = new TestLog(Folder, output);
    }

    private protected Func<Task>? _beforeWriting; // 下一次写进库里之前做什么，只做一次
    private protected Action? _beforeCommitting; // 下一次提交之前做什么，只做一次

    private sealed class Writing(Func<Task> starting, Action committing) : DbTransactionInterceptor
    {
        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken ct = default)
        {
            committing();
            return base.TransactionCommittingAsync(transaction, eventData, result, ct);
        }

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result, CancellationToken ct = default)
        {
            await starting();
            return await base.TransactionStartingAsync(connection, eventData, result, ct);
        }
    }

    public void Dispose()
    {
        _storage.Recover();
        _log?.Dispose();
    }

    private protected string At(params string[] parts) => Path.Combine([Folder, .. parts]);

    private protected static string Write(string path, string content)
    {
        Log.Debug("测试：写入 {Path}", path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private protected Task ImportAsync(string path, string title) =>
        PrepareAsync(async s => await s.CommitAsync((await s.BeginManualAddAsync(path)).CreateDraft(title, TopCategory.Audio)));

    private protected Task StageAsync(string path, string title) =>
        PrepareAsync(async s => await s.SavePendingAsync((await s.BeginManualAddAsync(path)).CreateDraft(title, TopCategory.Audio)));

    // 忙着的机器上偶尔赶不上很短的时限，准备数据的时候多试几次
    private async Task PrepareAsync(Func<FilesService, Task> add)
    {
        for (var left = 3; ; left--)
            try
            {
                await Use<FilesService>().RunAsync(add);
                return;
            }
            catch (MediaConflictException ex) when (left > 1 && ex.Message.Contains("没有答复")) { await Task.Delay(500); }
    }

    /// <summary>登记的位置和标题，待入库的候选也算。</summary>
    private protected Task<string[]> RowsAsync() => Use<MediaDbContext>().RunAsync(async db =>
    {
        var pending = (await db.PendingIdentifications.AsNoTracking().ToListAsync()).ToDictionary(p => p.MediaSourceId, p => JsonDocument.Parse(p.MediaBaseJson).RootElement.GetProperty("Title").GetString());
        return (await db.MediaSources.AsNoTracking().Include(s => s.MediaBase).ToListAsync())
            .Select(s => $"{Path.GetRelativePath(Folder, s.FullPath).Replace('\\', '/')} = {s.MediaBase?.Title ?? pending.GetValueOrDefault(s.Id)}").Order().ToArray();
    });

    /// <summary>同上，不算“说明.txt”。开始监视之前刚写好的，macOS 可能补发一条通知，它就当成刚放进来的识别了。</summary>
    private protected async Task<string[]> WorksAsync() => [.. (await RowsAsync()).Where(row => row != "说明.txt = ")];

    /// <summary>收到通知、等到写完、提交识别，一共要多久。</summary>
    private protected TimeSpan Settled { get; } = TimeSpan.FromSeconds(settle * 4.5 + (IsMac ? 4 : 1.5));

    /// <summary>监视提交了哪些识别任务。扫描自己的不算。</summary>
    private protected string[] QueuedNames()
    {
        var tasks = Root.GetRequiredService<TaskMetadataStore>();
        return tasks.GetActiveTaskIds().Select(id => tasks.Find(id)?.Task).OfType<SingleSourceIdentificationTask>().Where(task => task.ParentTaskId == null).Select(task => task.TaskName["识别: ".Length..]).Order().ToArray();
    }

    /// <summary>执行排着队的识别。</summary>
    private protected async Task ExecuteQueuedAsync()
    {
        var tasks = Root.GetRequiredService<TaskMetadataStore>();
        foreach (var id in tasks.GetActiveTaskIds().Where(id => tasks.Find(id)?.Task is SingleSourceIdentificationTask).ToArray()) await Root.GetRequiredService<UnifiedTaskService>().ExecuteTaskAsync(id, null);
    }

    /// <summary>扫描一次，不监视。</summary>
    /// <param name="path">要哪一个的，里面只有一个时不用说。</param>
    /// <param name="folder">扫描哪个文件夹，默认是监视文件夹。</param>
    /// <param name="isImported">名字对得上的自动入库。</param>
    /// <returns>识别它的任务，还排着队。扫描之前就在排队的不算。</returns>
    private protected async Task<string> ScanOnceAsync(string? path = null, string? folder = null, bool isImported = false)
    {
        var tasks = Root.GetRequiredService<TaskMetadataStore>();
        var before = tasks.GetActiveTaskIds();
        await Root.GetRequiredService<UnifiedTaskService>().ExecuteParentTaskAsync(
            await Use<FilesService>().RunAsync(s => s.IdentifyBatchMedia(folder ?? Folder, new IdentificationOptions { AutoAddToDatabase = isImported }, startMonitoring: false)), null);
        return tasks.GetActiveTaskIds().Except(before).Single(id => tasks.Find(id)?.Task is SingleSourceIdentificationTask task && (path == null || task.SourcePath == path));
    }

    /// <summary>扫描一遍，不监视，再执行排着队的识别。</summary>
    /// <param name="folder">扫描哪个文件夹，默认是监视文件夹。</param>
    private protected async Task ScanAllAsync(string? folder = null)
    {
        await Root.GetRequiredService<UnifiedTaskService>().ExecuteParentTaskAsync(
            await Use<FilesService>().RunAsync(s => s.IdentifyBatchMedia(folder ?? Folder, new IdentificationOptions { AutoAddToDatabase = false }, startMonitoring: false)), null);
        await ExecuteQueuedAsync();
    }

    private protected static async Task UntilAsync(Func<Task<bool>> condition, int seconds = 30)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        while (!await condition()) await Task.Delay(50, timeout.Token);
    }

    private protected Task UntilAsync(Func<bool> condition) => UntilAsync(() => Task.FromResult(condition()));

    private protected async Task UntilRowsAsync(params string[] rows)
    {
        try { await UntilAsync(async () => (await RowsAsync()).SequenceEqual(rows.Order())); }
        catch (OperationCanceledException) { Assert.Equal(rows.Order(), await RowsAsync()); }
    }

    /// <summary>测试里的文件都是刚建好的，当作一小时以前就有了。刚建好的和改名之后才换上的分不清。</summary>
    private protected void PretendTheyAreOld() =>
        _storage.Alter = (_, found) => found.Identity is { } identity ? found with { Identity = Shift(identity, TimeSpan.FromHours(-1)) } : found;

    /// <summary>一个接一个地改名。macOS 上等通知到了再改下一个，已经处理完的看不到，等一秒。</summary>
    private protected async Task RenameAsync(params (string From, string To)[] names)
    {
        foreach (var (from, to) in names)
        {
            MoveFolder(At(from), At(to));
            for (var i = 0; IsMac && i < 20 && !(await FindBeingRenamedAsync()).Contains(At(to)); i++) await Task.Delay(50);
        }
    }

    private protected static string Shift(string identity, TimeSpan by, string? index = null)
    {
        var parts = identity.Split(':');
        parts[2] = index ?? parts[2];
        parts[3] = (Convert.ToInt64(parts[3], 16) + (parts[0] == "win" ? by.Ticks : (long)by.TotalSeconds)).ToString("x");
        return string.Join(':', parts);
    }

    /// <summary>从现在起，存储不再给出原来的标识。</summary>
    /// <param name="changed">什么变了。为空时没有变。</param>
    private protected void ForgetIdentities(string changed) => _storage.Alter = (_, found) => changed.Length > 0 && found.Identity is { } identity ? found with
    {
        Identity = changed switch
        {
            "number" => Shift(identity, TimeSpan.Zero, "f" + identity.Split(':')[2]),
            "creation time" => Shift(identity, TimeSpan.FromMinutes(-5), OperatingSystem.IsWindows() ? "f" + identity.Split(':')[2] : null), // NTFS 上只变了创建时间的认得出来
            _ => null
        }
    } : found;

    private readonly ConcurrentDictionary<string, (int Index, string Created)> _seen = []; // 第一次看到一个文件、一个位置时的编号和创建时间

    /// <summary>
    /// 文件都是早就有的，之后重新挂载了那块存储。和 <see cref="ForgetIdentities"/> 不同，登记的时候就已经是没有固定标识的文件系统了。
    /// Windows 上会变的只有 FAT 和 exFAT，不变的就是 NTFS。
    /// </summary>
    /// <param name="changed">
    /// 重新挂载之后标识里什么会变。为空时不变，none 是从来没有标识。另外三种是 Windows 上的 FAT 和 exFAT，别的系统上也照样模拟：
    /// reused name 是在一个文件夹里互换，编号跟着文件走，创建时间却成了那个名字原来的。reused place 是在两个文件夹之间互换，编号也成了那个位置原来的，标识看上去一点没有变。
    /// renumbered folders 是文件夹改了名，新名字占的目录项不一样多，挪了地方，编号就变了，创建时间不变，里面的文件也不变。
    /// </param>
    private protected void Mount(string changed, bool again = false) => _storage.Alter = (path, found) =>
    {
        if (found.Identity is not { } identity || changed == "none") return found with { Identity = null };
        var (parts, fat) = (identity.Split(':', 4), changed.StartsWith("reused") || changed.StartsWith("renumbered"));
        if (fat || changed.Length > 0 && OperatingSystem.IsWindows())
        {
            // 每个文件编一个号，里面没有用过几次的那一段。Windows 上互换名字时创建时间真的会换过来，只模拟别的变了的，要记着文件原来的
            var time = OperatingSystem.IsWindows() ? parts[3] : DateTime.UnixEpoch.AddSeconds(Convert.ToInt64(parts[3].Split(':')[0], 16)).AddTicks(Convert.ToInt64(parts[3].Split(':')[1], 16) / 100).ToFileTimeUtc().ToString("x");
            // 真的在 FAT 上跑时，编号会给别的文件用，要连创建时间一起看
            var file = _seen.GetOrAdd(OperatingSystem.IsWindows() && FileIdentity.IsProof(identity) ? parts[2] : identity, _ => (Interlocked.Increment(ref _count), time));
            var place = changed switch
            {
                "reused place" => path, // 一个位置一个编号，同时在的不会有一样的
                "renumbered folders" when Directory.Exists(path) => $"{path}|{file.Index}",
                "renumbered files" => $"{path}|{file.Index}",
                _ => null
            };
            var index = place == null ? file.Index : _seen.GetOrAdd("编号 " + place, _ => (Interlocked.Increment(ref _count), "")).Index;
            var created = changed.StartsWith("reused") ? _seen.GetOrAdd(path, file).Created : file.Created;
            parts = ["win", "1", index.ToString("x"), created];
        }
        if (again && changed == "number") parts[2] = "f" + parts[2];
        return found with { Identity = Shift(string.Join(':', parts), TimeSpan.FromHours(again && changed == "creation time" ? -2 : -1)) };
    };

    private int _count;

    /// <summary><see cref="Mount"/> 的各种情况。macOS 上编号变了的当作拷出来的另一份，访达拷出来的会保留创建时间，所以没有 number。</summary>
    public static IEnumerable<string> Mounts { get; } = new[] { "", "none", "creation time", "number", "reused name", "reused place" }.Where(changed => changed != "number" || !IsMac);

    /// <summary>删掉整个文件夹。Directory.Delete 在 FAT32 上删中文名字的文件夹时，不是中文的 Windows 会报编码错误，所以一个个删。</summary>
    private protected static void DeleteFolder(string path)
    {
        foreach (var file in Directory.GetFiles(path)) File.Delete(file);
        foreach (var folder in Directory.GetDirectories(path)) DeleteFolder(folder);
        Directory.Delete(path);
    }

    /// <summary>改了名、记录还没有跟过来的位置，改名的那一个自己没有登记过的也算。见 <see cref="SourceService.FindBeingRenamedAsync(IEnumerable{string}, CancellationToken)"/>。</summary>
    private protected Task<HashSet<string>> FindBeingRenamedAsync() => Use<MediaDbContext>().RunAsync(async db =>
    {
        var places = new HashSet<string>(SourceDiscovery.PathComparer);
        foreach (var renaming in Root.GetRequiredService<SourceDiscovery>().FindRenamings().Where(renaming => !renaming.IsFinished))
        {
            if (renaming.IsOpen) places.Add(renaming.Path);
            foreach (var source in (await SourceService.Inside(db, renaming.OldPath).AsNoTracking().ToListAsync()).Where(source => renaming.IsLeft(source.Id)))
                places.Add(SourcePresence.Rebase(source.FullPath, renaming.OldPath, renaming.Path)!);
        }
        return places;
    });

    /// <summary>不动内容，只改一下属性。通知不太准的系统上会再说一次新增，说的还是原来那一个。</summary>
    private protected static void Touch(string path)
    {
        Log.Debug("测试：改属性 {Path}", path);
        if (OperatingSystem.IsWindows()) File.SetAttributes(path, File.GetAttributes(path) ^ FileAttributes.Archive);
        else File.SetUnixFileMode(path, File.GetUnixFileMode(path) ^ UnixFileMode.UserExecute);
    }

    /// <summary>接着往后写，还是原来那一个文件。</summary>
    private protected static void WriteMore(string path, string content)
    {
        Log.Debug("测试：接着写 {Path}", path);
        File.AppendAllText(path, content);
    }

    /// <summary>改标签的软件另写一份再替换。</summary>
    private protected static void Retag(string path)
    {
        File.WriteAllText(path + ".tmp", File.ReadAllText(path) + "新标签");
        File.Move(path + ".tmp", path, overwrite: true);
    }

    /// <summary>0.3.0 之前入库的，升级之后没有记过是哪个文件。从站点识别的都有入库日期。</summary>
    private protected Task ForgetRecordAsync(int source) => Use<MediaDbContext>().RunAsync(async db =>
    {
        await db.Medias.Where(m => m.Source!.Id == source).ExecuteUpdateAsync(set => set.SetProperty(m => m.StoreDate, DateTime.Now));
        return await db.MediaSources.Where(s => s.Id == source).ExecuteUpdateAsync(set => set.SetProperty(s => s.FileKey, (string?)null).SetProperty(s => s.EntryFileKey, (string?)null));
    });

    /// <summary>给文件夹改名。Windows 上里面有文件正开着时改不了，监视可能刚好在看，和用户一样再试一次。</summary>
    private protected static void MoveFolder(string from, string to)
    {
        for (var i = 0; ; i++)
            try
            {
                Directory.Move(from, to);
                return;
            }
            catch (IOException) when (OperatingSystem.IsWindows() && i < 100 && Path.Exists(from) && (!Path.Exists(to) || from.Equals(to, StringComparison.OrdinalIgnoreCase))) { Thread.Sleep(10); }
    }

    /// <summary>直接只改大小写，列出来的就是新的写法。FAT 和 exFAT 上不起作用，要先改成别的名字再改回来，那是两次改名。</summary>
    private protected bool CanRespell()
    {
        var (name, other) = (Path.Combine(Path.GetDirectoryName(Folder)!, "Respelled"), Path.Combine(Path.GetDirectoryName(Folder)!, "RESPELLED"));
        Directory.CreateDirectory(name);
        MoveFolder(name, other);
        var can = SourcePresence.FindSpelling(other) == other;
        Directory.Delete(other);
        return can;
    }

    /// <summary>程序开着时改一次名，等记录跟完。</summary>
    private protected async Task RenameAndFollowAsync(string from, string to)
    {
        MoveFolder(from, to);
        await Use<SourceService>().RunAsync(s => s.MoveAsync(from, to, default));
    }

    private protected static void Swap(string one, string other) => Move((one, one + ".临时"), (other, one), (one + ".临时", other));

    private protected async Task<string?> FindOccupantAsync(int source) => (await Use<SourceService>().RunAsync(s => s.FindOccupantAsync(source)))?.Title;

    /// <summary>打开作品之前的核对。</summary>
    private protected Task<(string? Path, string? Problem)> CheckEntryAsync(int source) =>
        Use<SourceService>().RunAsync(async s => await s.CheckEntryAsync((await s.GetDetailsAsync(source))!));

    /// <summary>选择入口文件。</summary>
    private protected Task ChooseAsync(int source, string path) => Use<SourceService>().RunAsync(async s =>
    {
        await s.SetEntryFileAsync((await s.GetDetailsAsync(source))!, path);
        return true;
    });

    private protected Task StartUpAsync() => Use<FilesService>().RunAsync(s => s.StartProcessConfiguredFolders());

    private protected static void Move(params (string From, string To)[] names)
    {
        foreach (var (from, to) in names) MoveFolder(from, to);
    }

    /// <summary>登记的一条，位置和入口都从监视文件夹算起。</summary>
    /// <param name="Rest">凭据、标题、收藏和候选。</param>
    private protected sealed record Registered(int Id, string Path, string? Entry, string Rest);

    /// <summary>最先登记的几条，记录没有动过的话全部都一样。</summary>
    private protected Task<Registered[]> ReadSourcesAsync(int count) => Use<MediaDbContext>().RunAsync(async db =>
    {
        var pending = (await db.PendingIdentifications.AsNoTracking().ToListAsync()).ToDictionary(p => p.MediaSourceId, p => p.MediaBaseJson);
        string Name(string path) => Path.GetRelativePath(Folder, path).Replace('\\', '/');
        return (await db.MediaSources.AsNoTracking().Include(s => s.MediaBase!.Favorites).Where(s => s.Id <= count).OrderBy(s => s.Id).ToListAsync())
            .Select(s => new Registered(s.Id, Name(s.FullPath), s.EntryFilePath == null ? null : Name(s.EntryFilePath),
                string.Join(' ', [s.FileKey, s.EntryFileKey, s.MediaBase?.Title, .. s.MediaBase?.Favorites.Select(favorite => favorite.Name) ?? [], pending.GetValueOrDefault(s.Id)]))).ToArray();
    });

    /// <summary>入了库的都收藏。</summary>
    private protected Task FavoriteAllAsync() => Use<MediaDbContext>().RunAsync(async db =>
    {
        foreach (var media in await db.Medias.ToListAsync()) media.Favorites = [new Favorite { Name = "收藏 " + media.Title }];
        return await db.SaveChangesAsync();
    });

    /// <summary>作品、它的来源编号和入口文件。编号不变，收藏、评分和相关作品就都还在。</summary>
    private protected Task<string[]> LinksAsync() => Use<MediaDbContext>().RunAsync(async db =>
        (await db.MediaSources.AsNoTracking().Include(s => s.MediaBase).Where(s => s.MediaBase != null).ToListAsync())
            .Select(s => $"{s.MediaBase!.Title} #{s.Id} {(s.EntryFilePath == null ? "" : Path.GetRelativePath(Folder, s.EntryFilePath).Replace('\\', '/'))}").Order().ToArray());
}
