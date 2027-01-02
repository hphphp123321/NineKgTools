using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Favorites;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Models.Tasks;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Progress;
using NineKgTools.Core.Services.Source;
using NineKgTools.Core.Services.Tasks;
using NineKgTools.Core.Services.Tasks.IdentificationTasks;
using NineKgTools.Core.Services.Tasks.ScheduledTasks;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>模拟断开的网络盘：指定目录下的访问一直不返回。恢复之后读到的是磁盘上真实的文件。</summary>
internal sealed class HungStorage : StorageProbe
{
    // 测试里的文件都是刚刚写的，开始监视时就在那里的当作早就写好了。要测还在写的，另外设置
    public HungStorage() => WritingLimit = TimeSpan.Zero;

    private readonly ManualResetEventSlim _answer = new();
    private volatile string? _folder;
    private int _waiting;

    /// <summary>卡住没有返回的访问有几个。</summary>
    public int Waiting => Volatile.Read(ref _waiting);

    /// <summary>访问一个位置时直接报错，为空时正常。</summary>
    public Func<string, Exception?>? Failing { get; set; }

    /// <summary>第一次访问一个位置时停下，等着继续。</summary>
    public Pause PauseAt(string path) => new(this, path);

    public sealed class Pause
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _continue = new();
        private static readonly TimeSpan Limit = TimeSpan.FromMinutes(1); // 测试没有走到继续就失败了，也不会一直停着。比测试里别的等待都长

        internal Pause(HungStorage storage, string path) => storage.Failing = at =>
        {
            if (at == path && _reached.TrySetResult()) _continue.Wait(Limit);
            return null;
        };

        /// <param name="isIt">看到什么样的时候停下。</param>
        internal Pause(HungStorage storage, string path, Func<FoundFile, bool> isIt) => storage.Alter = (at, found) =>
        {
            if (at == path && isIt(found) && _reached.TrySetResult()) _continue.Wait(Limit);
            return found;
        };

        public Task Reached => _reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
        public void Continue() => _continue.Set();
    }

    /// <summary>第一次在这个方法里看这个位置的标识时停下，等着继续。</summary>
    /// <param name="look">看调用栈里有没有它，所以测试项目里关掉了会把它内联掉的优化，见 NineKgTools.Tests.csproj。</param>
    public Pause PauseWhen(string look, string path) => new(this, path, _ => Environment.StackTrace.Contains(look));

    /// <summary>第一次看到这个位置是这个样子的时候停下，等着继续。</summary>
    public Pause PauseWhen(Func<FoundFile, bool> isIt, string path) => new(this, path, isIt);

    /// <summary>改写读到的结果，模拟系统报错、文件系统不提供标识。</summary>
    public Func<string, FoundFile, FoundFile>? Alter { get; set; }

    internal override FoundFile Inspect(string path)
    {
        var found = Alter?.Invoke(path, base.Inspect(path)) ?? base.Inspect(path);
        return IsNested(path) ? found with { Identity = Separate(found.Identity) } : found;
    }

    internal override string? Identify(string folder)
    {
        var identity = folder == ReusedRoot ? Reused + ":1dc0a7b20000000" : Alter == null ? base.Identify(folder) : Alter(folder, new FoundFile(PathState.Present, IsFolder: true, base.Identify(folder))).Identity;
        return IsNested(folder) ? Separate(identity) : identity;
    }

    /// <summary>单独挂载在作品里面的另一块存储。断开之后露出来的挂载点和外面的在一起，那时为空。</summary>
    public string? Nested { get; set; }

    /// <summary>也在那一块上的，一个个链接过去的文件、文件夹。指着的那个文件夹也在那一块上。</summary>
    public string[] Linked { get; set; } = [];

    /// <summary>那一块最上面的一层在哪里，链接指着的都在它里面。不设置的，各自指着的那个文件夹就是。</summary>
    public string? Mounted { get; set; }

    /// <summary>它的设备号。重新启动、重新挂载之后可能会变。</summary>
    public string NestedDevice { get; set; } = "77";

    private bool IsNested(string path) => Nested is { } folder && SourcePresence.IsInside(folder, path) || Mounted is { } top && SourcePresence.IsInside(top, path) || Linked.Any(link => SourcePresence.IsInside(link, path) || FindLinked(link) is { } away && SourcePresence.IsInside(away, path));

    // 链接指着的文件夹，链接到一个文件的是放着它的那一个
    private static string? FindLinked(string link)
    {
        if (new FileInfo(link).LinkTarget is not { } text) return null;
        var target = Path.GetFullPath(text, Path.GetDirectoryName(link)!);
        var away = Directory.Exists(target) ? target : Path.GetDirectoryName(target)!;
        return SourcePresence.IsInside(away, link) ? null : away;
    }

    private string? Separate(string? identity) => identity?.Split(':') is [var system, _, .. var rest] ? string.Join(':', [system, NestedDevice, .. rest]) : null;

    // 照改写过的标识说。不提供标识的也说得出来，NFS 就是这样
    internal override string? ReadDevice(string path)
    {
        var device = (Alter == null ? null : FileIdentity.GetDevice(Alter(path, new FoundFile(PathState.Present, Directory.Exists(path), FileIdentity.Read(path))).Identity)) ?? base.ReadDevice(path);
        return IsNested(path) ? Separate(device) : device;
    }

    /// <summary>
    /// 这个监视文件夹照 Windows 上 exFAT 的样子编号：编号就是位置，移走之后在原处新建的用同一个，创建时间也沿用刚空出来的名字的。一直开着的那一个移走之后，自己的编号就变了。
    /// </summary>
    public string? ReusedRoot { get; set; }
    private const string Reused = "win:1:2";

    /// <summary>系统说不出监视的是哪个文件夹，旧的内核、受限的容器里没有 statx 时就是这样。</summary>
    public bool HasNoRoots { get; set; }

    /// <summary>看过几次监视的还是不是那个文件夹。开始监视的时候看一次，之后隔 <see cref="StorageProbe.CheckInterval"/> 一次，看完就看里面变过没有。</summary>
    public int Checks => Volatile.Read(ref _checks);
    private int _checks;

    internal override WatchRoot? ReadRoot(string folder) => Interlocked.Increment(ref _checks) > 0 && base.ReadRoot(folder) is { } root ? HasNoRoots ? default(WatchRoot) : folder == ReusedRoot ? new(0, 0, 0, Reused) : root : null;

    internal override HeldFolder? Hold(string folder) => folder == ReusedRoot ? Held = new(folder, base.Hold(folder)) : base.Hold(folder);

    /// <summary><see cref="ReusedRoot"/> 最近一次开着的。</summary>
    public HeldRoot? Held { get; private set; }

    /// <param name="real">在 FAT32 和 exFAT 上跑的时候，编号真的会一样，那里的还是不是它要靠真的开着的那一个来看。</param>
    public sealed class HeldRoot(string folder, HeldFolder? real) : HeldFolder
    {
        private readonly WatchRoot? _root = WatchRoot.Read(folder);
        public bool IsReleased { get; private set; }
        public override string? ReadKey() => IsReleased || _root == null ? null : WatchRoot.Read(folder) is { } now && now == _root && (real == null || real.ReadKey() == now.Key) ? Reused : "win:1:3";

        public override void Dispose()
        {
            IsReleased = true;
            real?.Dispose();
        }
    }

    /// <summary>改写文件夹第一层有什么，模拟别的电脑放进来的，系统不会通知。</summary>
    public Func<string, IEnumerable<string>, IEnumerable<string>>? AlterEntries { get; set; }

    /// <summary>照 Windows 上 FAT32 和 exFAT 的样子，往里放东西，文件夹的修改时间不变。</summary>
    public bool HasNoFolderTimes { get; set; }

    internal override bool HasFolderTimes(string folder) => !HasNoFolderTimes && base.HasFolderTimes(folder);

    /// <summary>当作网络盘，别的电脑也会改。</summary>
    public bool IsOnNetwork { get; set; }

    internal override bool IsShared(string folder) => IsOnNetwork;

    /// <summary>改名、挪动不记在变更时间里，macOS 上的 exFAT 就是这样。</summary>
    public bool LeavesNoTrace { get; set; }
    internal override bool RecordsRenames(string folder) => !LeavesNoTrace && base.RecordsRenames(folder);

    /// <summary>编号过一会儿就会变，见 <see cref="StorageProbe.HasFixedNumbers"/>。</summary>
    public bool IsRenumbering { get; set; }

    internal override bool HasFixedNumbers(string folder) => !IsRenumbering && base.HasFixedNumbers(folder);

    /// <summary>系统什么都不通知，别的电脑放进网络盘里的就是这样。要说什么由测试来说，见 <see cref="Silent"/>。</summary>
    public bool IsSilent { get; set; }

    /// <summary><see cref="IsSilent"/> 时现在的这一次监听。</summary>
    public SilentWatcher? Silent { get; private set; }

    public sealed class SilentWatcher(string folder) : FileSystemWatcher(folder, "没有叫这个名字的")
    {
        /// <summary>说一个文件出现了。</summary>
        public void Create(string name) => OnCreated(new(WatcherChangeTypes.Created, Path, name));

        /// <summary>说一个文件没有了。</summary>
        public void Delete(string name) => OnDeleted(new(WatcherChangeTypes.Deleted, Path, name));

        /// <summary>说改了名。</summary>
        /// <param name="isGoneFirst">先说原来的名字没有了，NTFS 上只改大小写时就是这样。</param>
        public void Rename(string from, string to, bool isGoneFirst = false)
        {
            if (isGoneFirst) Delete(from);
            OnRenamed(new(WatcherChangeTypes.Renamed, Path, to, from));
        }

        /// <summary>说监听断了，Windows 上监视的文件夹删掉时就是这样。</summary>
        public void Fail() => OnError(new(new IOException("拒绝访问。")));
    }

    /// <summary>正要建立监听的时候。</summary>
    public Action? Subscribing { get; set; }

    /// <summary>照 macOS 的样子通知，见 <see cref="LooseWatcher"/>。在 macOS 上默认用真的，要指定它怎样说时也用这个。</summary>
    public bool IsLooseNoticeSimulated { get; set; } = !OperatingSystem.IsMacOS();

    /// <summary>现在的这一次监听。</summary>
    public LooseWatcher? Watcher { get; private set; }

    internal override FileSystemWatcher Watch(string folder)
    {
        Subscribing?.Invoke();
        return IsSilent ? Silent = new(folder) : HasLooseNotices && IsLooseNoticeSimulated ? Watcher = new LooseWatcher(folder) : base.Watch(folder);
    }

    internal override IEnumerable<string> List(string folder) => AlterEntries?.Invoke(folder, base.List(folder)) ?? base.List(folder);

    /// <summary>看旁边有些什么、扫描时列出一个文件夹。</summary>
    public Func<string, IEnumerable<FileSystemInfo>, IEnumerable<FileSystemInfo>>? AlterInfos { get; set; }

    internal override IEnumerable<FileSystemInfo> ListEntries(string folder) => AlterInfos?.Invoke(folder, base.ListEntries(folder)) ?? base.ListEntries(folder);

    /// <summary>改写列出来的内容，模拟列到一半出错。</summary>
    public Func<MediaSource, MediaSource>? AlterListing { get; set; }

    internal override MediaSource Describe(string path) => AlterListing?.Invoke(base.Describe(path)) ?? base.Describe(path);

    public void Hang(string folder)
    {
        _answer.Reset();
        _folder = Path.GetFullPath(folder); // 访问时用的都是完整的路径，逐字比较
    }

    /// <summary>强制卸载后重新挂载：新的访问正常，已经卡住的仍然不返回。</summary>
    public void Remount() => _folder = null;

    /// <summary>恢复连接，等卡住的访问都返回。</summary>
    public void Recover()
    {
        var folder = _folder;
        _folder = null;
        _answer.Set();
        SpinWait.SpinUntil(() => Waiting == 0 && (folder == null || !IsStuck(folder)), TimeSpan.FromSeconds(10));
    }

    protected override void Touch(string path)
    {
        if (_folder is { } folder && SourcePresence.IsInside(folder, path))
        {
            Interlocked.Increment(ref _waiting);
            _answer.Wait();
            Interlocked.Decrement(ref _waiting);
        }
        if (Failing?.Invoke(path) is { } error) throw error;
        base.Touch(path);
    }
}

/// <summary>网络盘断开后文件系统可能一直没有答复。入库只等几秒，核实不了的留着，其余照常处理。</summary>
public sealed class HungStorageTests : LibraryFixture, IDisposable
{
    private static readonly Uri Page = new("https://works.example/item/1");
    private readonly HungStorage _storage = new() { Limit = TimeSpan.FromSeconds(1), PatientLimit = TimeSpan.FromSeconds(1) };

    private ScopedOperation<T> Use<T>() where T : notnull => Root.GetRequiredService<ScopedOperation<T>>();
    private ScopedOperation<MediaDbContext> Database => Use<MediaDbContext>();
    private ScopedOperation<PendingIdentificationService> Pending => Use<PendingIdentificationService>();
    private PendingBatchService Batch => Root.GetRequiredService<PendingBatchService>();
    private string Nas => Folder + "-nas";

    protected override void ConfigureServices(IServiceCollection services, Config config)
    {
        services.RemoveAll<StorageProbe>();
        services.AddSingleton<StorageProbe>(_storage);
        config.Source.WatchFolders.Add(Directory.CreateDirectory(Nas).FullName);
        File.WriteAllText(Path.Combine(Nas, "别的作品.mp3"), "test"); // 目录里还有内容，才看得出文件是不是真的不在了
    }

    public void Dispose() => _storage.Recover();

    /// <summary>网络盘上已经入库的一部作品。</summary>
    private async Task<string> ImportOnNasAsync(string name, string title, Uri page)
    {
        var path = Path.Combine(Nas, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, title);
        var original = Audio("unused.mp3", title);
        (original.Source, original.Links) = (new MediaSource(path), [page]);
        await SaveAsync(original);
        Assert.NotNull(await Database.RunAsync(db => db.MediaSources.Where(s => s.FullPath == path).Select(s => s.FileKey).SingleAsync()));
        return path;
    }

    /// <param name="old">较早的版本留下的候选，没有记录匹配信息。</param>
    private async Task<MediaDraft> StageAsync(string path, string title, Uri page, bool old = false)
    {
        var audio = Audio("unused.mp3", title);
        (audio.Source, audio.Links) = (new MediaSource(path), [page]);
        var match = old ? null : WorkMatch.ById("Test", "1") with { Title = title };
        await Use<FilesService>().RunAsync(s => s.SavePendingAsync(new MediaDraft(audio, match)));
        return (await Pending.RunAsync(s => s.LoadDraftAsync(audio.Source.Id)))!;
    }

    private Task<string[]> PathsAsync() => Database.RunAsync(db =>
        db.Medias.OrderBy(m => m.Id).Select(m => m.Source!.FullPath).ToArrayAsync());

    [Theory]
    [InlineData("copy", "同名作品", "原位置暂不可访问，已保留原关联和候选")] // 另一份拷贝
    [InlineData("moved", "同名作品", "原位置暂不可访问，已保留原关联和候选")] // 就是原来那个文件，从网络盘上移了过来
    [InlineData("moved", "我起的名字", "登记的就是这个文件，但原位置暂不可访问")] // 同上，库里那一部改过名字，没有标题冲突
    public async Task BatchImport_KeepsWhatCannotBeVerifiedAndDecidesOnceTheStorageAnswers(string kind, string title, string reason)
    {
        var original = await ImportOnNasAsync("原作.mp3", title, Page);
        var target = Path.Combine(Folder, "新位置.mp3");
        if (kind == "copy") File.Copy(original, target);
        else File.Move(original, target);
        var first = await StageAsync(target, "同名作品", Page);
        var second = await StageAsync(Source("普通.mp3").FullPath, "另一部", new("https://works.example/item/2"));

        _storage.Hang(Nas);
        var elapsed = Stopwatch.StartNew();
        var result = await Batch.ApproveAsync([first, second]).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.InRange(elapsed.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(10));
        Assert.Equal([false, true], result.Items.Select(i => i.Success));
        Assert.Contains(reason, result.Items[0].Message);
        Assert.Equal([original, second.Source.FullPath], await PathsAsync());
        var kept = Assert.Single((await Pending.RunAsync(s => s.LoadInboxAsync())).Drafts);
        Assert.Equal((target, (string?)null), (kept.Source.FullPath, first.MovedFrom));

        // 恢复之后重新核对，按真实情况处理。
        _storage.Recover();
        var again = Assert.Single((await Batch.ApproveAsync([kept])).Items);
        if (kind == "copy")
        {
            Assert.False(again.Success);
            Assert.Contains("它的文件还在原位置", again.Message);
            Assert.Equal([original, second.Source.FullPath], await PathsAsync());
            Assert.Single((await Pending.RunAsync(s => s.LoadInboxAsync())).Drafts);
            return;
        }
        Assert.True(again.Success, again.Message);
        Assert.Equal(original, kept.MovedFrom);
        Assert.Equal([target, second.Source.FullPath], await PathsAsync());
        Assert.Equal([title, "另一部"], await Database.RunAsync(db => db.Medias.OrderBy(m => m.Id).Select(m => m.Title).ToArrayAsync()));
        Assert.Empty((await Pending.RunAsync(s => s.LoadInboxAsync())).Drafts);
    }

    [Theory]
    [InlineData(false)] // 先被告知冲突，再改标题
    [InlineData(true)] // 先自己起了个名字，那时还不知道库里有这个文件
    public async Task SavingTheSameFileAgain_NeedsAChangedTitleAfterBeingTold(bool renamedFirst)
    {
        // 原来的存储可能永远不会恢复，所以用户明确要求时可以另存一份。
        var original = await ImportOnNasAsync("原作.mp3", "我起的名字", Page);
        var target = Path.Combine(Folder, "新位置.mp3");
        File.Move(original, target);
        var draft = await StageAsync(target, "站点上的名字", Page);
        _storage.Hang(Nas);
        if (renamedFirst) draft.Preview.Title = "自己起的名字";
        for (var i = 0; i < 3; i++) // 知道冲突之后没有再改标题，原样点多少次都不会另存
        {
            var refused = Assert.Single((await Batch.ApproveAsync([draft]).WaitAsync(TimeSpan.FromSeconds(30))).Items);
            Assert.Contains("“我起的名字”登记的就是这个文件，但原位置暂不可访问", refused.Message);
            Assert.Equal([original], await PathsAsync());
        }
        draft.Preview.Title = "另存的一份";
        var again = Assert.Single((await Batch.ApproveAsync([draft]).WaitAsync(TimeSpan.FromSeconds(30))).Items);
        Assert.True(again.Success, again.Message);
        Assert.Null(draft.MovedFrom);
        Assert.Equal([original, target], await PathsAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OldCandidateWithoutMatchInfo_WaitsUntilTheMoveCanBeConfirmed(bool batch)
    {
        var original = await ImportOnNasAsync("原作.mp3", "我起的名字", Page);
        var id = await Database.RunAsync(db => db.Medias.Select(m => m.Id).SingleAsync());
        var target = Path.Combine(Folder, "新位置.mp3");
        File.Move(original, target);
        var draft = await StageAsync(target, "站点上的名字", Page, old: true);
        Assert.Null(draft.Match);
        async Task<string?> ApproveAsync()
        {
            if (batch) return Assert.Single((await Batch.ApproveAsync([draft]).WaitAsync(TimeSpan.FromSeconds(30))).Items) is { Success: false } item ? item.Message : null;
            try { await Use<FilesService>().RunAsync(s => s.CommitAsync(draft)).WaitAsync(TimeSpan.FromSeconds(30)); return null; }
            catch (MediaConflictException ex) { return ex.Message; }
        }

        _storage.Hang(Nas);
        Assert.Contains("“我起的名字”登记的就是这个文件，但原位置暂不可访问", await ApproveAsync());
        Assert.Equal([original], await PathsAsync());
        draft = Assert.Single((await Pending.RunAsync(s => s.LoadInboxAsync())).Drafts);

        _storage.Recover();
        Assert.Null(await ApproveAsync());
        Assert.Equal((original, id), (draft.MovedFrom, draft.Preview.Id));
        Assert.Equal([target], await PathsAsync());
        Assert.Empty((await Pending.RunAsync(s => s.LoadInboxAsync())).Drafts);
    }

    /// <summary>
    /// 原来的文件没有了，别的位置上又识别出同一部作品。FAT 和 exFAT 上，编号和创建时间一样的不一定就是它，内容也没有变才算移到了那里。
    /// 不是的另外登记，原来的记录和收藏留在原处。
    /// </summary>
    [Theory]
    [InlineData("file to file", true)]
    [InlineData("file to file", false)]
    [InlineData("file to folder", true)]
    [InlineData("file to folder", false)]
    [InlineData("folder to file", true)]
    [InlineData("folder to file", false)]
    public async Task WorkFoundElsewhereUnderTheSameWeakIdentity_IsOnlyMovedWithTheSameContent(string kind, bool isSame)
    {
        var (original, target) = (Path.Combine(Nas, "原作"), Path.Combine(Folder, "新位置"));
        var (file, moved) = (original, target);
        if (kind == "file to folder") moved = Path.Combine(target, "原作");
        if (kind == "folder to file") file = Path.Combine(original, "01.mp3");
        _storage.Alter = (at, found) => found.State == PathState.Present && (at == file || at == moved) ? found with { Identity = "win:1:80706000000000:1dd937ed7c8b400" } : found;
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
        await File.WriteAllTextAsync(file, "原来的那一份");
        var work = Audio("unused.mp3", "我起的名字");
        (work.Source, work.Links) = (new MediaSource(original), [Page]);
        if (kind == "folder to file") work.Source.EntryFilePath = file;
        await SaveAsync(work);
        if (isSame) File.Move(file, moved);
        else
        {
            File.Delete(file);
            await File.WriteAllTextAsync(moved, "另外下载的一份");
            File.SetLastWriteTimeUtc(moved, DateTime.UtcNow.AddDays(-3));
        }
        if (kind == "folder to file") Directory.Delete(original);

        var draft = await StageAsync(target, "站点上的名字", Page);
        await Use<FilesService>().RunAsync(s => s.CommitAsync(draft));
        Assert.Equal(isSame ? original : null, draft.MovedFrom);
        Assert.Equal(isSame ? [target] : [original, target], await PathsAsync());
    }

    [Theory]
    [InlineData("empty", "找不到要入库的文件")] // 断开之后只剩一个空的挂载点，系统马上回答找不到
    [InlineData("gone", "找不到要入库的文件")] // 连挂载点都没有了
    [InlineData("error", "暂时读不到要入库的文件")] // 系统马上返回错误
    [InlineData("link", "暂时读不到要入库的文件")] // 来源是链接，指向的存储断开了
    [InlineData("folder", "这个位置识别时是文件，现在是文件夹")]
    public async Task BatchImport_FileThatIsNotThere_StaysPendingUntilItIsBack(string kind, string reason)
    {
        if (kind == "link" && OperatingSystem.IsWindows()) return; // 创建符号链接可能需要管理员权限
        var file = Path.Combine(Nas, "新作品.mp3");
        await File.WriteAllTextAsync(file, "test");
        var path = kind == "link" ? File.CreateSymbolicLink(Path.Combine(Folder, "链接.mp3"), file).FullName : file;
        var first = await StageAsync(path, "新作品", Page);
        var second = await StageAsync(Source("普通.mp3").FullPath, "另一部", new("https://works.example/item/2"));

        var detached = Nas + "-detached";
        if (kind == "error") _storage.Alter = (at, found) => at == path ? new FoundFile(PathState.Unknown, false, null) : found;
        else if (kind == "folder") { File.Move(file, detached); await File.WriteAllTextAsync(Path.Combine(Directory.CreateDirectory(file).FullName, "a.mp3"), "test"); }
        else Directory.Move(Nas, detached);
        if (kind == "empty") Directory.CreateDirectory(Nas);

        var result = await Batch.ApproveAsync([first, second]);
        Assert.Equal([false, true], result.Items.Select(i => i.Success));
        Assert.Contains(reason, result.Items[0].Message);
        Assert.Equal([second.Source.FullPath], await PathsAsync());
        var kept = Assert.Single((await Pending.RunAsync(s => s.LoadInboxAsync())).Drafts);
        Assert.Equal(path, kept.Source.FullPath);

        if (kind == "error") _storage.Alter = null;
        else if (kind == "folder") { Directory.Delete(file, true); File.Move(detached, file); }
        else { if (kind == "empty") Directory.Delete(Nas); Directory.Move(detached, Nas); }
        Assert.Equal(1, (await Batch.ApproveAsync([kept])).Succeeded);
        Assert.Equal([second.Source.FullPath, path], await PathsAsync());
    }

    [Theory]
    [InlineData(false, "identify")]
    [InlineData(true, "identify")]
    [InlineData(true, "put back")]
    public async Task AnotherFileAtTheSamePath_IsNotImportedWithTheOldCandidate(bool batch, string then)
    {
        // 同名、同类型，但已经是另一个文件。候选说的是原来那个。
        var path = Path.Combine(Nas, "新作品.mp3");
        await File.WriteAllTextAsync(path, "A");
        await StageAsync(path, "A 的资料", Page);
        var second = await StageAsync(Source("普通.mp3").FullPath, "另一部", new("https://works.example/item/2"));
        File.Move(path, path + ".原来的");
        await File.WriteAllTextAsync(path, "B");
        async Task<MediaDraft> ReloadAsync() => (await Pending.RunAsync(s => s.LoadInboxAsync())).Drafts.Single(d => d.Source.FullPath == path);

        var draft = await ReloadAsync(); // 重启之后重新读出来的
        const string reason = "这个位置的文件和识别时不一样了，没有入库。请核对还是不是这部作品。";
        if (batch)
        {
            var result = await Batch.ApproveAsync([draft, second]);
            Assert.Equal([(false, reason), (true, "已入库")], result.Items.Select(i => (i.Success, i.Message)));
        }
        else Assert.Equal(reason, (await Assert.ThrowsAsync<MediaConflictException>(() => Use<FilesService>().RunAsync(s => s.CommitAsync(draft)))).Message);
        Assert.Equal(batch ? [second.Source.FullPath] : [], await PathsAsync());
        Assert.Equal("A 的资料", (await ReloadAsync()).Preview.Title);

        if (then == "put back") File.Move(path + ".原来的", path, overwrite: true);
        else
        {
            Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("B 的资料", "2"));
            await Root.GetRequiredService<UnifiedTaskService>().ExecuteTaskImmediatelyAsync(new SingleSourceIdentificationTask(
                Root.GetRequiredService<IServiceScopeFactory>(), path, new IdentificationOptions { AutoAddToDatabase = false }));
        }
        await Use<FilesService>().RunAsync(async s => await s.CommitAsync(await ReloadAsync()));
        Assert.Equal(then == "put back" ? "A 的资料" : "B 的资料",
            await Database.RunAsync(db => db.Medias.Where(m => m.Source!.FullPath == path).Select(m => m.Title).SingleAsync()));
    }

    /// <summary>FAT 和 exFAT 上，同一个名字换成另一个文件，编号和创建时间都可能和原来的一样。标识没有变证明不了什么，内容变了就要请用户核对。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)] // 文件夹里只有这一首
    public async Task AnotherFileUnderTheSameWeakIdentity_IsNotImportedWithTheOldCandidate(bool isFolder)
    {
        var path = Path.Combine(Nas, isFolder ? "新专辑" : "新作品.mp3");
        var file = isFolder ? Path.Combine(path, "01.mp3") : path;
        _storage.Alter = (at, found) => found.State == PathState.Present && (at == path || at == file) ? found with { Identity = $"win:1:{(at == path ? 2 : 3):x}000000000:1dd937ed7c8b400" } : found;
        async Task PutAsync(string content, int day)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            await File.WriteAllTextAsync(file, content);
            File.SetLastWriteTimeUtc(file, new DateTime(2024, 1, day, 0, 0, 0, DateTimeKind.Utc));
        }
        await PutAsync("A", 1);
        await StageAsync(path, "A 的资料", Page);
        var second = await StageAsync(Source("普通.mp3").FullPath, "另一部", new("https://works.example/item/2"));
        File.Delete(file);
        await PutAsync("完全不同的 B", 2);
        async Task<MediaDraft> ReloadAsync() => (await Pending.RunAsync(s => s.LoadInboxAsync())).Drafts.Single(d => d.Source.FullPath == path);

        var result = await Batch.ApproveAsync([await ReloadAsync(), second]);
        Assert.Equal([false, true], result.Items.Select(i => i.Success));
        Assert.Contains("时不一样了，没有入库。请核对还是不是这部作品。", result.Items[0].Message);
        Assert.Equal([second.Source.FullPath], await PathsAsync());
        Assert.Equal("A 的资料", (await ReloadAsync()).Preview.Title); // 候选还在

        // 用户看过现在的这个，说还是这部作品
        var draft = await ReloadAsync();
        Task ImportAsync() => Use<FilesService>().RunAsync(s => s.CommitAsync(draft));
        Assert.True((await Assert.ThrowsAsync<MediaConflictException>(ImportAsync)).IsFileReplaced);
        draft.IsFileAccepted = true;
        await ImportAsync();
        Assert.Equal("A 的资料", await Database.RunAsync(db => db.Medias.Where(m => m.Source!.FullPath == path).Select(m => m.Title).SingleAsync()));
    }

    [Theory]
    [InlineData("linux:1:2:a:b", "linux:1:2:a:b", true)]
    [InlineData("linux:1:2:a:b", "linux:1:2:a:c", false)]
    [InlineData("linux:1:2:a:b", "linux:9:2:a:b", true)] // 重新挂载之后，设备号会变
    [InlineData("win:1:2:a", "win:9:2:a", true)]
    [InlineData("win:1:2:a", "win:1:3:a", false)] // 刚删掉的名字马上再用，新文件沿用原来的创建时间
    [InlineData("win:1:2:a", "win:1:2:b", false)] // FAT 的编号是目录项的位置，会给别的文件用
    [InlineData("win:1:1a2b00050000:a", "win:1:1a2b00050000:b", true)] // NTFS 的编号带着第几次使用（这里是 5）。互换名字时，创建时间是那个名字原来的
    [InlineData("win:1:1a2b00050000:a", "win:1:1a2b00060000:a", false)]
    [InlineData("win:1:1a2b00050000:a", "win:2:1a2b00050000:b", false)] // 另一个卷上也有一样的编号，例如根目录
    [InlineData("win:1:ffffffffffffffff:a", "win:1:ffffffffffffffff:b", false)] // 系统给不出编号
    [InlineData("win:1:9d1b77c3a4e25f81:a", "win:1:9d1b77c3a4e25f81:b", false)] // 有的网络盘拿路径算出来的散列当编号，看上去也像用过几次
    [InlineData("mac:1:2:a:b", "mac:1:3:a:b", false)] // 访达拷出来的另一份也沿用原来的创建时间
    [InlineData("win:1:2:a", "linux:1:2:a", false)] // 数据库换了系统，没法比
    [InlineData(null, "linux:1:2:a:b", false)]
    [InlineData("无效", "无效", false)]
    public void SameFile_IsRecognizedByItsNumberAndCreationTime(string? before, string? now, bool same) => Assert.Equal(same, FileIdentity.IsSame(before, now));

    [Theory]
    [InlineData("linux:1:2:a:b", "linux:9:2:a:b", true)]
    [InlineData("win:1:1a2b00050000:a", "win:1:1a2b00050000:b", true)]
    [InlineData("win:1:2:a", "win:1:2:b", false)]
    [InlineData("linux:1:2:a:b", "linux:1:3:a:b", false)]
    public void Key_IsTheSameForTheSameFile(string before, string now, bool same) => Assert.Equal(same, FileIdentity.GetKey(before) == FileIdentity.GetKey(now));

    [Theory]
    [InlineData("linux:1:2:64:0", "linux:1:3:65:0", true)]
    [InlineData("linux:1:2:64:0", "linux:1:2:65:0", true)] // 编号空出来之后，给了新的文件
    [InlineData("linux:1:2:64:0", "linux:1:2:3e8:5", false)] // Samba 上播放过，报出来的创建时间变成了修改时间
    [InlineData("linux:1:2:64:0", "linux:9:2:64:0", false)] // 重新挂载过
    [InlineData("linux:1:2:64:0", "linux:9:3:64:0", false)] // 网络盘没有固定的编号，重新挂载之后又变了
    [InlineData("win:1:2:64", "win:1:3:64", true)] // 刚空出来的名字马上再用，新文件沿用原来的创建时间
    [InlineData("linux:1:2:64:0", null, false)]
    [InlineData(null, "linux:1:2:64:0", false)]
    public void ReplacedFileThatLooksTheSame_IsOnlyClaimedWhenItIsCertain(string? before, string? now, bool another) =>
        Assert.Equal(another, FileIdentity.IsAnother(before, now, DateTime.UnixEpoch.AddSeconds(1000.5)));

    [Theory]
    [InlineData("remounted")] // 网络盘重新挂载之后，设备号和文件编号都可能变，创建时间不变
    [InlineData("copied to a new disk")] // 创建时间也变了，大小和修改时间不变。Samba 上播放过之后也是这样
    [InlineData("edited")] // 大小和修改时间变了，创建时间不变
    [InlineData("no longer provided")]
    [InlineData("never provided")]
    public async Task SameFile_IsImportedEvenWhenItsIdentityChanged(string kind)
    {
        if (kind == "never provided") _storage.Alter = (_, found) => found with { Identity = null };
        var path = Source("作品.mp3").FullPath;
        var draft = await StageAsync(path, "作品", Page);
        Assert.Equal(kind == "never provided", SeenFile.ReadIdentity(draft.Source.FileKey) == null);
        if (kind == "edited") await File.WriteAllTextAsync(path, "改过标签");
        else _storage.Alter = (_, found) => found with { Identity = kind is "remounted" or "copied to a new disk" ? Change(found.Identity!, created: kind != "remounted") : null };
        await Use<FilesService>().RunAsync(s => s.CommitAsync(draft));
        Assert.Equal([path], await PathsAsync());
    }

    // 换一个设备号和文件编号，created 为真时创建时间也换掉
    private static string Change(string identity, bool created) =>
        string.Join(':', identity.Split(':').Select((part, i) => i is 1 or 2 || created && i == 3 ? "7f" : part));

    [Theory]
    [InlineData(true)] // 目标换成了另一个文件
    [InlineData(false)] // 目标没有变，链接重新建过
    public async Task SourceThatIsALink_IsJudgedByWhatItPointsTo(bool replaced)
    {
        // 媒体文件夹里放的是链接，指向下载目录里的文件。链接自己的大小和修改时间说明不了什么。
        var real = Path.Combine(Nas, "作品.mp3");
        await File.WriteAllTextAsync(real, "A");
        var link = File.CreateSymbolicLink(Path.Combine(Folder, "作品.mp3"), real).FullName;
        var draft = await StageAsync(link, "作品", Page);
        Assert.Equal(1, SourceContent.Read(link, isFolder: false).Size);
        if (replaced)
        {
            File.Move(real, real + ".原来的");
            await File.WriteAllTextAsync(real, "另一部作品");
        }
        else
        {
            File.Delete(link);
            File.CreateSymbolicLink(link, real);
        }
        _storage.Alter = (_, found) => found with { Identity = Change(found.Identity!, created: true) };
        Assert.Equal(!replaced, Assert.Single((await Batch.ApproveAsync([draft])).Items).Success);
    }

    [Fact]
    public async Task FolderWithACoverAdded_IsStillTheSameWork()
    {
        // Samba 把文件夹的修改时间当作创建时间报出来，往里面放一张封面就变了。最大的那个文件没有变，还是原来的作品。
        var album = Directory.CreateDirectory(Path.Combine(Folder, "专辑")).FullName;
        await File.WriteAllTextAsync(Path.Combine(album, "01.mp3"), "很长的一段音频");
        var drafts = new[] { await StageAsync(album, "专辑", Page), await StageAsync(album + "2", "另一张", new("https://works.example/item/2")) };
        await File.WriteAllTextAsync(Path.Combine(album, "cover.jpg"), "封面");
        _storage.Alter = (_, found) => found with { Identity = Change(found.Identity!, created: true) };
        await Use<FilesService>().RunAsync(s => s.CommitAsync(drafts[0]));
        Assert.Equal([album], await PathsAsync());
    }

    [Theory]
    // 识别出来的那张专辑已经不在里面了
    [InlineData("only the cover is left", "文件夹里的“01.mp3”在识别之后不见了，没有入库。请核对还是不是这部作品。")]
    [InlineData("another track", "文件夹里的“01.mp3”在识别之后不见了，没有入库。请核对还是不是这部作品。")]
    [InlineData("another track with the same name", "文件夹里的“01.mp3”和识别时不一样了，没有入库。请核对还是不是这部作品。")]
    // 还是那张专辑
    [InlineData("cover added", null)]
    [InlineData("tags edited", null)]
    [InlineData("renamed", null)]
    [InlineData("renamed and tags edited", null)]
    [InlineData("moved into a subfolder", null)]
    [InlineData("moved out of a subfolder", null)]
    [InlineData("gone and back", null)]
    public async Task FolderWithOtherContent_IsNotImportedAsTheOldWork(string change, string? reason)
    {
        // 文件夹自己一直没有动过，只是里面的内容变了。封面比音轨还大，不能拿它当作代表。
        var album = Directory.CreateDirectory(Path.Combine(Folder, "专辑")).FullName;
        var (track, cover, away) = (Path.Combine(album, "01.mp3"), Path.Combine(album, "cover.jpg"), Path.Combine(Folder, "移走的.mp3"));
        await File.WriteAllTextAsync(track, "第一张专辑");
        await File.WriteAllTextAsync(cover, new string('封', 100));
        if (change == "moved out of a subfolder") // 这张专辑里最大的在子文件夹里
            await File.WriteAllTextAsync(Path.Combine(Directory.CreateDirectory(Path.Combine(album, "Disc 1")).FullName, "02.mp3"), "最长的一首在第二张碟里");
        var next = Source("普通.mp3").FullPath;
        var drafts = new[] { await StageAsync(album, "专辑", Page), await StageAsync(next, "另一部", new("https://works.example/item/2")) };
        switch (change)
        {
            case "only the cover is left": File.Move(track, away); break;
            case "another track":
                File.Move(track, away);
                await File.WriteAllTextAsync(Path.Combine(album, "B.mp3"), "完全不同的另一张专辑");
                break;
            case "another track with the same name":
                File.Move(track, away);
                await File.WriteAllTextAsync(track, "完全不同的另一张专辑");
                _storage.Alter = (at, found) => at == track ? found with { Identity = Change(found.Identity!, created: true) } : found;
                break;
            case "cover added": await File.WriteAllTextAsync(Path.Combine(album, "back.jpg"), new string('底', 500)); break;
            case "tags edited": await File.AppendAllTextAsync(track, "，补上了标签"); break;
            case "renamed": File.Move(track, Path.Combine(album, "01 第一首.mp3")); break;
            case "renamed and tags edited":
                File.Move(track, Path.Combine(album, "01 第一首.mp3"));
                await File.AppendAllTextAsync(Path.Combine(album, "01 第一首.mp3"), "，补上了标签");
                break;
            case "moved out of a subfolder": File.Move(Path.Combine(album, "Disc 1", "02.mp3"), Path.Combine(album, "02.mp3")); break; // 原来的子文件夹空了，还留着
            case "moved into a subfolder": File.Move(track, Path.Combine(Directory.CreateDirectory(Path.Combine(album, "Disc 1")).FullName, "01.mp3")); break;
            case "gone and back":
                File.Move(track, away);
                File.Move(away, track);
                break;
        }

        var result = await Batch.ApproveAsync(drafts);
        Assert.Equal([reason == null, true], result.Items.Select(i => i.Success)); // 后面的照常入库
        if (reason != null) Assert.Equal(reason, result.Items[0].Message);
        Assert.Equal(reason == null ? [album, next] : [next], await PathsAsync());
        Assert.Equal(reason == null ? [] : ["专辑"], (await Pending.RunAsync(s => s.LoadInboxAsync())).Drafts.Select(d => d.Preview.Title));
        if (reason == null) return;

        // 把原来的放回去就能入库。换上来的那一首还留在里面的，这样一张他没有见过，再核对一次
        File.Delete(track);
        File.Move(away, track);
        _storage.Alter = null;
        if (change == "another track")
        {
            Assert.Equal("这个位置换过内容，现在的和识别时不完全一样，没有入库。请核对还是不是这部作品。", (await Batch.ApproveAsync((await Pending.RunAsync(s => s.LoadInboxAsync())).Drafts)).Items.Single().Message);
            File.Delete(Path.Combine(album, "B.mp3"));
        }
        Assert.Equal(1, (await Batch.ApproveAsync((await Pending.RunAsync(s => s.LoadInboxAsync())).Drafts)).Succeeded);
    }

    [Theory]
    [InlineData("Disc 1")] // 里面单独挂载的存储断开了，挂载点是空的
    [InlineData("另一块盘/Disc 1")]
    public async Task FolderWhoseMainFileIsOnADisconnectedStorage_IsNotCalledReplaced(string inside)
    {
        var album = Directory.CreateDirectory(Path.Combine(Folder, "专辑")).FullName;
        var disc = Path.Combine(album, inside.Split('/')[0]);
        FoundFile OnAnotherDevice(string at, FoundFile found) => found.Identity is { } identity && SourcePresence.IsInside(disc, at)
            ? found with { Identity = string.Join(':', identity.Split(':').Select((part, i) => i == 1 ? "7f" : part)) } : found;
        _storage.Alter = OnAnotherDevice;
        await File.WriteAllTextAsync(Path.Combine(Directory.CreateDirectory(Path.Combine(album, inside)).FullName, "01.mp3"), "第一张专辑");
        await File.WriteAllTextAsync(Path.Combine(album, "cover.jpg"), "封面");
        var draft = await StageAsync(album, "专辑", Page);
        Directory.Move(disc, Path.Combine(Folder, "拆下来的"));
        Directory.CreateDirectory(disc);
        _storage.Alter = null; // 露出来的挂载点在外面那一块上
        Assert.StartsWith($"作品里面的“{Path.GetFileName(disc)}”所在的存储没有接上，没有入库", Assert.Single((await Batch.ApproveAsync([draft])).Items).Message);
        Assert.Empty(await PathsAsync());
        _storage.Alter = OnAnotherDevice;
        Directory.Delete(disc);
        Directory.Move(Path.Combine(Folder, "拆下来的"), disc);
        Assert.Equal(1, (await Batch.ApproveAsync([draft])).Succeeded);
    }

    [Theory]
    [InlineData("checked", true)] // 没有再变过
    [InlineData("changed again", true)] // 说明显示出来之后、用户点下去之前又换了一个
    [InlineData("disconnected", true)] // 点下去时存储断开，恢复之后还是那个文件
    [InlineData("disconnected and changed", true)] // 断开期间又换了一个
    [InlineData("checked", false)]
    [InlineData("changed again", false)]
    [InlineData("disconnected and changed", false)]
    [InlineData("changed again, alike", true)] // 名字、大小和修改时间都一样，只有标识不同
    [InlineData("changed again, alike", false)]
    [InlineData("disconnected and changed, alike", true)]
    [InlineData("disconnected and changed, alike", false)]
    [InlineData("changed again, alike the first", true)] // 这一个和最初识别的大小、修改时间都一样，和用户核对的那个不一样
    [InlineData("changed again, alike the first", false)]
    [InlineData("disconnected and changed, alike the first", true)]
    [InlineData("disconnected and changed, alike the first", false)]
    [InlineData("the first is back, alike", true)] // 看到说明之后把原来的放了回来，不用再核对
    [InlineData("the first is back, alike", false)]
    public async Task Acceptance_IsOnlyForTheFileTheUserLookedAt(string kind, bool folder)
    {
        var path = folder ? Path.Combine(Nas, "专辑") : Path.Combine(Nas, "作品.mp3");
        var (away, modified) = (new Dictionary<string, string>(), new Dictionary<string, DateTime>());
        string At(string content) => folder ? Path.Combine(path, $"{content}.mp3") : path;
        void TakeAway(string content) => File.Move(At(content), away[content] = Path.Combine(Nas, $"移走的 {Guid.NewGuid():N}.mp3")); // 不删掉，编号才不会马上又给别的文件用
        async Task PutAsync(string content, string? instead = null)
        {
            if (folder) Directory.CreateDirectory(path);
            if (instead != null) TakeAway(instead);
            await File.WriteAllTextAsync(At(content), new string('歌', content[0] - 'A' + 1));
            if (!modified.TryAdd(content, File.GetLastWriteTimeUtc(At(content)))) File.SetLastWriteTimeUtc(At(content), modified[content]);
        }
        await PutAsync("A");
        var draft = await StageAsync(path, "作品", Page);
        await PutAsync("B", instead: "A");
        if (!kind.Contains("alike")) _storage.Alter = (_, found) => found.Identity is { } identity ? found with { Identity = Change(identity, created: true) } : found; // 靠标识分不出来
        Assert.False(Assert.Single((await Batch.ApproveAsync([draft])).Items).Success);
        var review = new DraftReview(draft, Use<FilesService>(), Use<MediaService>(), Use<SourceService>());
        var notice = review.Error!;
        Assert.Contains("请核对还是不是这部作品", notice);
        Task<bool> AcceptAsync() => review.ImportAsync(d => Use<FilesService>().RunAsync(s => s.CommitAsync(d))).WaitAsync(TimeSpan.FromSeconds(30));
        await Task.Delay(1100);

        if (kind.StartsWith("disconnected"))
        {
            _storage.Hang(Nas);
            Assert.False(await AcceptAsync());
            Assert.Equal("这个作品所在的存储没有答复，没有入库。请恢复连接后重试。" + notice, review.Error); // 要核对的事还在
            Assert.Equal(("还是这部作品，入库", true), (review.ImportText, review.CanImport));
            _storage.Recover();
        }
        if (kind.StartsWith("the first"))
        {
            TakeAway("B");
            File.Move(away["A"], At("A"));
        }
        if (kind.Contains("changed"))
        {
            await PutAsync(kind.EndsWith("the first") ? "A" : kind.Contains("alike") ? "B" : "C", instead: "B");
            Assert.False(await AcceptAsync());
            Assert.Equal("你核对之后，这个位置的内容又变了，没有入库。请再核对一次还是不是这部作品。", review.Error);
            Assert.Empty(await PathsAsync());
            Assert.Single((await Pending.RunAsync(s => s.LoadInboxAsync())).Drafts); // 候选还在
            Assert.False(await AcceptAsync()); // 说明刚换掉，紧接着的一下不算看过
            await Task.Delay(1100);
        }
        Assert.True(await AcceptAsync(), review.Error);
        Assert.Equal([path], await PathsAsync());
        var saved = await Database.RunAsync(db => db.Medias.Include(m => m.Source).SingleAsync());
        Assert.True(SeenFile.HasSameContent(saved.Source!.FileKey, path)); // 记下的就是入库的这一个
        if (!kind.StartsWith("the first")) Assert.Equal(new FileInfo(folder ? Directory.GetFiles(path).Single() : path).Length, saved.Size);
    }

    [Theory]
    [InlineData("before the size is read", true)] // 文件夹没有变，里面的歌换掉了
    [InlineData("before the size is read", false)]
    [InlineData("after the size is read", true)]
    [InlineData("after the size is read", false)]
    [InlineData("one track", true)] // 最大的那首还在
    [InlineData("silent", true)] // 正要读的时候断开了
    [InlineData("silent", false)]
    [InlineData("partial", true)] // 只列出来一部分
    [InlineData("after the last check", true)] // 写进去之后再看才看出来，退回来请他核对 C，记下的就是 C
    [InlineData("after the last check", false)] // B 还在旁边，记录跟着它走，记下的仍然是 B
    public async Task AcceptedFileThatChangesInTheLastCheck_IsNotMixedWithTheNewOne(string what, bool folder)
    {
        // 用户核对过换上来的 B。写入之前还要最后核对一遍，记下 B 有多大，正好在这时又变了
        var path = Path.Combine(Nas, folder ? "专辑" : "作品.mp3");
        if (folder) Directory.CreateDirectory(path);
        var count = 0;
        void Put(int size, bool onlyTheSmallOne = false)
        {
            foreach (var (name, length) in folder ? new[] { ("01.mp3", size), ("02.mp3", size / 2) } : [("", size)])
            {
                if (onlyTheSmallOne && name == "01.mp3") continue;
                var file = Path.Combine(path, name);
                if (File.Exists(file)) File.Move(file, Path.Combine(Nas, $"移走的 {++count}.mp3"));
                File.WriteAllText(file, new string('x', length));
            }
        }
        Put(100);
        var draft = await StageAsync(path, "作品", Page);
        Put(200);
        Assert.False(Assert.Single((await Batch.ApproveAsync([draft])).Items).Success);
        var review = new DraftReview(draft, Use<FilesService>(), Use<MediaService>(), Use<SourceService>());
        Task<bool> AcceptAsync() => review.ImportAsync(d => Use<FilesService>().RunAsync(s => s.CommitAsync(d))).WaitAsync(TimeSpan.FromSeconds(30));
        await Task.Delay(1100);
        Task<MediaBase> SavedAsync() => Database.RunAsync(db => db.Medias.Include(m => m.Source).SingleAsync());
        if (what == "after the last check")
        {
            var (accepted, listings) = (await _storage.SeeAsync(path, default), 0);
            _storage.AlterListing = source =>
            {
                if (++listings != 2) return source;
                Put(300); // 核对过之后又去读的话，读到的是换上来的 C
                return new MediaSource(path);
            };
            if (folder)
            {
                Assert.False(await AcceptAsync());
                Assert.Contains("没有入库", review.Error);
                Assert.Empty(await PathsAsync());
                accepted = await _storage.SeeAsync(path, default);
                await Task.Delay(1100);
            }
            Assert.True(await AcceptAsync(), review.Error);
            var imported = await SavedAsync();
            Assert.Equal((accepted, folder ? 450 : 200), (imported.Source!.FileKey, imported.Size));
            return;
        }

        // 每核对一遍，先看它有没有答复，再读
        var (visits, changed) = (0, false);
        _storage.Failing = at =>
        {
            if (at != path || ++visits != 4 || what is not ("before the size is read" or "one track")) return null;
            changed = true;
            Put(300, onlyTheSmallOne: what == "one track");
            return null;
        };
        _storage.Alter = (_, found) =>
        {
            if (visits != 2 || what != "silent" || changed) return found;
            changed = true;
            _storage.Hang(Nas);
            return found;
        };
        _storage.AlterListing = source =>
        {
            if (what == "partial") source.Content = source.Content! with { IsPartial = changed = true };
            if (what == "after the size is read" && !changed)
            {
                changed = true;
                Put(300);
            }
            return source;
        };
        Assert.False(await AcceptAsync());
        Assert.True(changed);
        Assert.StartsWith(what switch
        {
            "silent" => "这个作品所在的存储没有答复，没有入库。",
            "partial" => "暂时读不到要入库的文件，没有入库。",
            _ => "你核对之后，这个位置的内容又变了，没有入库。"
        }, review.Error);
        Assert.Empty(await PathsAsync());
        Assert.Single((await Pending.RunAsync(s => s.LoadInboxAsync())).Drafts); // 候选还在

        // 恢复之后、再核对过之后，大小和记录都是同一份的
        (_storage.Failing, _storage.Alter, _storage.AlterListing) = (null, null, null);
        _storage.Recover();
        await Task.Delay(1100);
        Assert.True(await AcceptAsync(), review.Error);
        var saved = await SavedAsync();
        Assert.Equal(await _storage.SeeAsync(path, default), saved.Source!.FileKey);
        Assert.Equal((folder ? Directory.GetFiles(path) : [path]).Sum(file => new FileInfo(file).Length), saved.Size);
    }

    [Theory]
    [InlineData("album", true)]
    [InlineData("album", false)]
    [InlineData("single", true)]
    [InlineData("single", false)]
    [InlineData("entry", true)] // 用户选好的入口文件不见了
    public async Task ReplacedBetweenTheChecks_IsNotImportedAsTheOldWork(string kind, bool batch)
    {
        // 第一遍核对之后，还要确认是不是库里的作品移动过来的，可能等很久。这期间换掉的，不能用原来的资料入库
        var isFolder = kind != "single";
        var path = Path.Combine(Folder, isFolder ? "专辑" : "作品.mp3");
        var track = isFolder ? Path.Combine(Directory.CreateDirectory(path).FullName, "01.mp3") : path;
        var (entry, away) = (Path.Combine(path, "播放.exe"), Path.Combine(Folder, "移走的"));
        await File.WriteAllTextAsync(track, "第一张专辑");
        if (kind == "entry") await File.WriteAllTextAsync(entry, "入口");
        await StageAsync(path, "作品", Page);
        if (kind == "entry") await Use<SourceService>().RunAsync(async s => await s.SetEntryFileAsync((await s.GetDetailsAsync(1))!, entry));
        async Task<MediaDraft> ReloadAsync() => (await Pending.RunAsync(s => s.LoadInboxAsync())).Drafts.Single(d => d.Source.FullPath == path);
        var next = await StageAsync(Source("普通.mp3").FullPath, "另一部", new("https://works.example/item/2"));
        var (isChecked, isSwapped) = (false, false);
        _storage.Alter = (at, found) =>
        {
            if (at == path && isChecked && !isSwapped)
            {
                isSwapped = true;
                File.Move(kind == "entry" ? entry : track, away);
                if (kind != "entry") File.WriteAllText(isFolder ? Path.Combine(path, "B.mp3") : path, "完全不同的另一张专辑");
                return found with { Identity = FileIdentity.Read(path) };
            }
            isChecked |= at == track;
            return found;
        };
        var draft = await ReloadAsync();
        var reason = kind switch
        {
            "album" => "文件夹里的“01.mp3”在识别之后不见了，没有入库。请核对还是不是这部作品。",
            "single" => "这个位置的文件和识别时不一样了，没有入库。请核对还是不是这部作品。",
            _ => "要入库的文件刚刚变化过，没有入库。请稍后再试。"
        };
        if (batch)
        {
            var result = await Batch.ApproveAsync([draft, next]);
            Assert.Equal([(false, reason), (true, "已入库")], result.Items.Select(i => (i.Success, i.Message)));
        }
        else Assert.Equal(reason, (await Assert.ThrowsAsync<MediaConflictException>(() => Use<FilesService>().RunAsync(s => s.CommitAsync(draft)))).Message);
        Assert.True(isSwapped);
        Assert.Equal(batch ? [next.Source.FullPath] : [], await PathsAsync());

        // 候选还在，放回去就能入库
        if (kind != "entry") File.Delete(isFolder ? Path.Combine(path, "B.mp3") : path);
        File.Move(away, kind == "entry" ? entry : track);
        await Use<FilesService>().RunAsync(async s => await s.CommitAsync(await ReloadAsync()));
        Assert.Contains(path, await PathsAsync());
    }

    [Fact]
    public async Task MovedAlbumReplacedWhileTheOldLocationIsChecked_KeepsItsRecord()
    {
        // 库里的专辑移到了新位置。确认原位置的时候，里面的内容换成了另一张，收藏不能跟到那上面去
        var (original, moved) = (Path.Combine(Nas, "专辑"), Path.Combine(Folder, "专辑"));
        await File.WriteAllTextAsync(Path.Combine(Directory.CreateDirectory(original).FullName, "01.mp3"), "第一张专辑");
        var draft = await StageAsync(original, "作品", Page);
        await Use<FilesService>().RunAsync(s => s.CommitAsync(draft));
        Directory.Move(original, moved);
        draft = await StageAsync(moved, "作品", Page);
        var isSwapped = false;
        _storage.Failing = at =>
        {
            if (at != original || isSwapped) return null;
            isSwapped = true;
            File.Move(Path.Combine(moved, "01.mp3"), Path.Combine(Folder, "移走的.mp3"));
            File.WriteAllText(Path.Combine(moved, "B.mp3"), "完全不同的另一张专辑");
            return null;
        };
        Assert.Equal("库里的“作品”移到了这里，但是文件夹里的“01.mp3”在入库之后不见了，没有入库。请核对还是不是这部作品，是的话原来的记录会跟过来。", Assert.Single((await Batch.ApproveAsync([draft])).Items).Message);
        Assert.True(isSwapped);
        Assert.Equal([original], await PathsAsync());
        File.Delete(Path.Combine(moved, "B.mp3"));
        File.Move(Path.Combine(Folder, "移走的.mp3"), Path.Combine(moved, "01.mp3"));
        Assert.Equal(1, (await Batch.ApproveAsync((await Pending.RunAsync(s => s.LoadInboxAsync())).Drafts)).Succeeded);
        Assert.Equal([moved], await PathsAsync());
    }

    /// <summary>同上，换的是用户选过的入口：移过来的时候还没有放好，确认原位置的时候才放了进来。照一开始看到的跟过来，入口就没有了。先不入库，再点一次时入口也跟过来。</summary>
    [Fact]
    public async Task EntryThatArrivesWhileTheOldLocationIsChecked_IsNotLost()
    {
        var (original, moved, away) = (Path.Combine(Nas, "专辑"), Path.Combine(Folder, "专辑"), Path.Combine(Folder, "还没有放好的.mp3"));
        Directory.CreateDirectory(original);
        await File.WriteAllTextAsync(Path.Combine(original, "01.mp3"), "很长的一段音频");
        await File.WriteAllTextAsync(Path.Combine(original, "02.mp3"), "入口");
        var draft = await StageAsync(original, "作品", Page);
        await Use<FilesService>().RunAsync(s => s.CommitAsync(draft));
        var source = await Database.RunAsync(db => db.MediaSources.AsNoTracking().SingleAsync());
        await Use<SourceService>().RunAsync(async s => { await s.SetEntryFileAsync(source, Path.Combine(original, "02.mp3")); return true; });
        File.Move(Path.Combine(original, "02.mp3"), away);
        Directory.Move(original, moved);
        draft = await StageAsync(moved, "作品", Page);
        _storage.Failing = at =>
        {
            if (at == original && File.Exists(away)) File.Move(away, Path.Combine(moved, "02.mp3"));
            return null;
        };
        Assert.Equal("要入库的文件刚刚变化过，没有入库。请稍后再试。", Assert.Single((await Batch.ApproveAsync([draft])).Items).Message);
        Assert.Equal([original], await PathsAsync());
        Assert.Equal(1, (await Batch.ApproveAsync((await Pending.RunAsync(s => s.LoadInboxAsync())).Drafts)).Succeeded);
        Assert.Equal([(moved, Path.Combine(moved, "02.mp3"))], await Database.RunAsync(db => db.MediaSources.Select(s => new ValueTuple<string, string?>(s.FullPath, s.EntryFilePath)).ToArrayAsync()));
    }

    /// <summary>
    /// 入库的专辑选过入口，现在只剩那一个文件，拿了出来。标识证明不了是同一个（FAT 和 exFAT 就是这样），要看内容，内容这时却读不了：看不出是不是它，不能让原来的记录跟过去，也不能另存一份。读得了之后，内容一样的才跟。
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EntryTakenOutOfAnAlbum_OnlyFollowsOnceItsContentCanBeCompared(bool isSame)
    {
        var (album, single) = (Path.Combine(Nas, "专辑"), Path.Combine(Folder, "单曲.mp3"));
        var inner = Path.Combine(album, "01.mp3");
        _storage.Alter = (at, found) => at == inner || at == single ? found with { Identity = "win:1:2:1dd94ecc3336160" } : found;
        Directory.CreateDirectory(album);
        await File.WriteAllTextAsync(inner, "很长的一段音频");
        var draft = await StageAsync(album, "作品", Page);
        await Use<FilesService>().RunAsync(s => s.CommitAsync(draft));
        var source = await Database.RunAsync(db => db.MediaSources.AsNoTracking().SingleAsync());
        await Use<SourceService>().RunAsync(async s => { await s.SetEntryFileAsync(source, inner); return true; });
        var time = File.GetLastWriteTimeUtc(inner);
        File.Move(inner, single);
        Directory.Delete(album);
        if (!isSame) await File.WriteAllTextAsync(single, "一样长的另一段");
        File.SetLastWriteTimeUtc(single, time);
        draft = await StageAsync(single, "作品", Page);
        using (new FileStream(single, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.Equal((false, "暂时读不到要入库的文件，没有入库。请检查它所在的存储有没有接上、有没有访问权限、是不是别的程序正占着，再重试。"), Assert.Single((await Batch.ApproveAsync([draft])).Items) is var item ? (item.Success, item.Message) : default);
        Assert.Equal([album], await PathsAsync());
        Assert.Equal(isSame ? 1 : 0, (await Batch.ApproveAsync((await Pending.RunAsync(s => s.LoadInboxAsync())).Drafts)).Succeeded);
        Assert.Equal([isSame ? single : album], await PathsAsync()); // 不是它的是同名的另一部，请用户核对
        Assert.Equal(isSame ? 0 : 1, (await Pending.RunAsync(s => s.LoadInboxAsync())).Drafts.Count);
    }

    [Theory]
    [InlineData("replaced")] // 音轨都换成了完全不同的另一张
    [InlineData("alike")] // 同上，另一张的每一首都叫一样的名字，大小和时间也碰巧一样，只有标识说得清是另外几首
    [InlineData("alike", true)]
    [InlineData("alike, accepted")]
    [InlineData("alike, accepted", true)]
    [InlineData("accepted")] // 同上，用户核对之后说还是这部作品
    [InlineData("unreadable")] // 换没换过，这时看不出来
    [InlineData("cover added")]
    [InlineData("most kept")] // 最大的那首删掉了，其余的都在
    [InlineData("cover added", true)]
    public async Task AlbumMovedAndChangedBeforeItWasFoundAgain_OnlyFollowsWhenItIsStillTheSame(string kind, bool isSameFolder = false)
    {
        // 文件夹移到新位置，或者就在原处改了名（isSameFolder），换掉里面的音轨，再识别出来。新的候选说的就是换上来的这些，要和库里记着的比，收藏才不会不声不响地跟过去
        var (original, moved, away, isAlike) = (Path.Combine(isSameFolder ? Folder : Nas, "专辑"), Path.Combine(Folder, isSameFolder ? "改了名的专辑" : "专辑"), Path.Combine(Folder, "移走的"), kind.StartsWith("alike"));
        if (isAlike && !FileIdentity.IsProof(FileIdentity.Read(Folder))) return; // FAT32 和 exFAT 上标识说不清
        Directory.CreateDirectory(original);
        for (var i = 1; i <= 3; i++) await File.WriteAllTextAsync(Path.Combine(original, $"0{i}.mp3"), new string('歌', 40 - i));
        var draft = await StageAsync(original, "作品", Page);
        await Use<FilesService>().RunAsync(s => s.CommitAsync(draft));
        await Database.RunAsync(async db =>
        {
            (await db.Medias.SingleAsync()).Favorites = [new Favorite { Name = "常听" }];
            await db.SaveChangesAsync();
        });
        Task<string> RowAsync() => Database.RunAsync(async db =>
        {
            var media = await db.Medias.AsNoTracking().Include(m => m.Source).Include(m => m.Favorites).SingleAsync();
            return $"{media.Id} #{media.Source!.Id} {media.Source.FullPath} {string.Join(',', media.Favorites!.Select(f => f.Name))}";
        });
        var before = await RowAsync();
        var after = before.Replace(original, moved);
        Directory.Move(original, moved);
        if (kind is "cover added") await File.WriteAllTextAsync(Path.Combine(moved, "cover.jpg"), "封面");
        else if (kind is "most kept") File.Delete(Path.Combine(moved, "01.mp3"));
        else
        {
            Directory.CreateDirectory(away);
            foreach (var track in Directory.GetFiles(moved)) File.Move(track, Path.Combine(away, Path.GetFileName(track)));
            await Task.Delay(20); // 创建时间没有那么细，再快的话标识说不清是不是同一个
            if (!isAlike) await File.WriteAllTextAsync(Path.Combine(moved, "B.mp3"), "完全不同的另一张专辑");
            else foreach (var track in Directory.GetFiles(away))
                {
                    var other = Path.Combine(moved, Path.GetFileName(track));
                    await File.WriteAllTextAsync(other, (await File.ReadAllTextAsync(track)).Replace('歌', '曲'));
                    File.SetLastWriteTimeUtc(other, File.GetLastWriteTimeUtc(track));
                }
        }
        draft = await StageAsync(moved, "作品", Page);
        if (kind == "unreadable") _storage.Alter = (at, found) => at == Path.Combine(moved, "01.mp3") ? found with { State = PathState.Unknown } : found;
        var result = Assert.Single((await Batch.ApproveAsync([draft])).Items);
        if (kind is "cover added" or "most kept")
        {
            Assert.True(result.Success, result.Message);
            Assert.Equal(after, await RowAsync());
            return;
        }

        // 两边都留着，由用户核对
        var reason = $"库里的“作品”移到了这里，但是文件夹里的“01.mp3”{(isAlike ? "和入库时不一样了" : "在入库之后不见了")}，没有入库。请核对还是不是这部作品，是的话原来的记录会跟过来。";
        Assert.Equal((false, kind == "unreadable" ? "暂时读不到要入库的文件，没有入库。请检查它所在的存储有没有接上、有没有访问权限、是不是别的程序正占着，再重试。"
            : reason), (result.Success, result.Message));
        Assert.Equal(before, await RowAsync());
        Assert.Equal(moved, Assert.Single((await Pending.RunAsync(s => s.LoadInboxAsync())).Drafts).Source.FullPath);
        if (kind.EndsWith("accepted"))
        {
            // 重新打开核对。库里有同名的，但是要问的是里面换过了，不能只说同名
            var review = new DraftReview((await Pending.RunAsync(s => s.LoadInboxAsync())).Drafts.Single(), Use<FilesService>(), Use<MediaService>(), Use<SourceService>());
            await review.CheckTitleAsync();
            Task<bool> ConfirmAsync() => review.ImportAsync(d => Use<FilesService>().RunAsync(s => s.CommitAsync(d)));
            Assert.Equal(("入库", true, false), (review.ImportText, review.Conflict != null, await ConfirmAsync()));
            Assert.Equal((reason, "还是这部作品，入库"), (review.Error, review.ImportText));
            await Task.Delay(1100);
            Assert.True(await ConfirmAsync(), review.Error);
            Assert.Equal(new DirectoryInfo(moved).GetFiles().Sum(file => file.Length), await Database.RunAsync(db => db.Medias.Select(m => m.Size).SingleAsync()));
        }
        else
        {
            // 原来的音轨放回去，重新识别之后照常跟过去
            _storage.Alter = null;
            File.Delete(Path.Combine(moved, "B.mp3"));
            foreach (var track in Directory.GetFiles(away)) File.Move(track, Path.Combine(moved, Path.GetFileName(track)), overwrite: true);
            await Pending.RunAsync(s => s.DiscardAsync(draft));
            Assert.Equal(1, (await Batch.ApproveAsync([await StageAsync(moved, "作品", Page)])).Succeeded);
        }
        Assert.Equal(after, await RowAsync());
        Assert.Empty((await Pending.RunAsync(s => s.LoadInboxAsync())).Drafts);
    }

    [Fact]
    public async Task MovedGameWhoseChosenEntryIsGone_StillFollows()
    {
        // 移到新位置、重新识别之后，用户选过的入口文件又没有了。不能每次都说文件刚刚变化过，一直入不了库
        var (original, moved) = (Path.Combine(Nas, "游戏"), Path.Combine(Folder, "游戏"));
        await File.WriteAllTextAsync(Path.Combine(Directory.CreateDirectory(original).FullName, "data.mp3"), "音乐");
        await File.WriteAllTextAsync(Path.Combine(Nas, "别的.mp3"), "原来的存储还在");
        var draft = await StageAsync(original, "作品", Page);
        await Use<FilesService>().RunAsync(s => s.CommitAsync(draft));
        Directory.Move(original, moved);
        draft = await StageAsync(moved, "作品", Page);
        var entry = Path.Combine(moved, "start.exe");
        await File.WriteAllTextAsync(entry, "x");
        await Use<SourceService>().RunAsync(async s => await s.SetEntryFileAsync((await s.GetDetailsAsync(draft.Source.Id))!, entry));
        File.Delete(entry);
        var result = Assert.Single((await Batch.ApproveAsync((await Pending.RunAsync(s => s.LoadInboxAsync())).Drafts)).Items);
        Assert.True(result.Success, result.Message);
        Assert.Equal([moved], await PathsAsync());
    }

    [Fact]
    public async Task UnidentifiedFileReplacedAndScannedAgain_FollowsTheRename()
    {
        // 没有识别成的来源换了一个文件，又识别过一次。记着的应该是新的那个，改名时才不会当成换过。
        var path = Path.Combine(Nas, "作品.mp3");
        await File.WriteAllTextAsync(path, "第一个");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(null);
        Task IdentifyAsync() => Tasks.ExecuteTaskImmediatelyAsync(new SingleSourceIdentificationTask(Root.GetRequiredService<IServiceScopeFactory>(), path, new IdentificationOptions()));
        await IdentifyAsync();
        File.Delete(path);
        await File.WriteAllTextAsync(path, "换成了第二个文件");
        _storage.Alter = (_, found) => found.Identity is { } identity ? found with { Identity = Change(identity, created: true) } : found;
        await IdentifyAsync();
        var renamed = Path.Combine(Nas, "改过名.mp3");
        File.Move(path, renamed);
        Assert.Equal(SourceState.Unidentified, await Use<SourceService>().RunAsync(s => s.MoveAsync(path, renamed, default)));
        Assert.Equal(renamed, await Database.RunAsync(db => db.MediaSources.Select(s => s.FullPath).SingleAsync()));
    }

    [Theory]
    [InlineData(true)] // 单独登记的是已经入库的作品
    [InlineData(false)] // 是待入库的候选
    public async Task RenamedFolder_SourcesInsideAreCheckedOneByOne(bool imported)
    {
        // 文件夹改名，处理通知之前里面又有变动。能认出来的跟过去，换成了别的文件、不见了、读不到的都留在原处，互不影响。
        var (before, after) = (Path.Combine(Nas, "before"), Path.Combine(Nas, "after"));
        string[] names = ["没有变.mp3", "换掉了.mp3", "移走了.mp3", Path.Combine("慢的", "读不到.mp3"), "也没有变.mp3"];
        foreach (var (name, i) in names.Select((name, i) => (name, i)))
        {
            var (path, page) = (Path.Combine(before, name), new Uri($"https://works.example/item/{i + 1}"));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, name);
            if (imported) await ImportOnNasAsync(Path.Combine("before", name), name, page);
            else await StageAsync(path, name, page);
        }
        Directory.Move(before, after);
        var replaced = Path.Combine(after, "换掉了.mp3");
        File.Delete(replaced);
        await File.WriteAllTextAsync(replaced, "同名的另一部作品");
        _storage.Alter = (at, found) => at == replaced ? found with { Identity = Change(found.Identity!, created: true) } : found;
        File.Delete(Path.Combine(after, "移走了.mp3"));
        _storage.Hang(Path.Combine(after, "慢的"));

        Assert.Null(await Use<SourceService>().RunAsync(s => s.MoveAsync(before, after, default)).WaitAsync(TimeSpan.FromSeconds(30)));
        _storage.Recover();
        var sources = await Database.RunAsync(db => db.MediaSources.AsNoTracking().OrderBy(s => s.Id).ToArrayAsync());
        Assert.Equal(names.Select((name, i) => Path.Combine(i is 0 or 4 ? after : before, name)), sources.Select(s => s.FullPath));
        Assert.All(sources, s => Assert.Equal(s.FullPath, s.EntryFilePath));
        if (imported) Assert.Equal(names, await Database.RunAsync(db => db.MediaSources.OrderBy(s => s.Id).Select(s => s.MediaBase!.Title).ToArrayAsync()));
        else
        {
            var drafts = (await Pending.RunAsync(s => s.LoadInboxAsync())).Drafts;
            Assert.Equal(names.Order(), drafts.Select(d => d.Preview.Title).Order());
            // 跟过去的照常入库，换掉的不会以原来的资料入库
            var result = await Batch.ApproveAsync(drafts);
            Assert.Equal(["也没有变.mp3", "没有变.mp3"], result.Items.Where(i => i.Success).Select(i => i.Name).Order());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // 改名之后，文件夹里没有动过
    public async Task RenamedFolderWithoutIdentities_OnlyTakesAlongWhatIsKnownToBeTheSame(bool touched)
    {
        // 有的网络盘不提供创建时间。通知只说文件夹改了名，里面的文件可能是之后换上去的，不能让收藏指到它上面
        var (before, after) = (Path.Combine(Nas, "before"), Path.Combine(Nas, "after"));
        string[] names = ["没有变.mp3", "换掉了.mp3", "读不到.mp3"];
        foreach (var (name, i) in names.Select((name, i) => (name, i))) await ImportOnNasAsync(Path.Combine("before", name), name, new Uri($"https://works.example/item/{i + 1}"));
        await Database.RunAsync(async db =>
        {
            foreach (var media in await db.Medias.ToListAsync()) media.Favorites = [new Favorite { Name = "收藏 " + media.Title }];
            await db.SaveChangesAsync();
        });
        Task<string[]> RowsAsync() => Database.RunAsync(async db => (await db.Medias.AsNoTracking().Include(m => m.Source).Include(m => m.Favorites).OrderBy(m => m.Id).ToListAsync())
            .Select(m => $"{m.Title} {Path.GetRelativePath(Nas, m.Source!.FullPath)} {m.Source.EntryFilePath == m.Source.FullPath} {Assert.Single(m.Favorites).Name}").ToArray());
        string Row(int i, bool moved) => $"{names[i]} {Path.Combine(moved ? "after" : "before", names[i])} True 收藏 {names[i]}";

        Directory.Move(before, after);
        var (replaced, unreadable) = (Path.Combine(after, names[1]), Path.Combine(after, names[2]));
        if (touched)
        {
            File.Move(replaced, Path.Combine(Nas, "移走的.mp3"));
            await File.WriteAllTextAsync(replaced, "同名的另一部作品");
            File.SetLastWriteTimeUtc(replaced, DateTime.UtcNow.AddHours(-1));
        }
        else Directory.SetLastWriteTimeUtc(after, DateTime.UtcNow.AddHours(-1));
        FoundFile WithoutIdentity(string at, FoundFile found) => SourcePresence.IsInside(after, at) && at != after ? found with { Identity = null } : found;
        _storage.Alter = (at, found) => at == unreadable ? new FoundFile(PathState.Unknown, false, null) : WithoutIdentity(at, found);
        var renaming = new Renaming(before, after);
        async Task<string[]> MoveAsync()
        {
            var look = renaming.LookNow();
            await Use<SourceService>().RunAsync(s => s.MoveAsync(before, after, default, look));
            renaming.Conclude(null);
            return [.. look.Unread];
        }
        Assert.Equal([unreadable], await MoveAsync());
        Assert.Equal([Row(0, true), Row(1, !touched), Row(2, false)], await RowsAsync());
        _storage.Alter = WithoutIdentity; // 恢复之后再看一次
        Assert.Empty(await MoveAsync());
        Assert.Equal([Row(0, true), Row(1, !touched), Row(2, true)], await RowsAsync());
    }

    [Fact]
    public async Task EmptiedAlbumInsideARenamedFolder_GoesAlong()
    {
        // 里面的音轨都拿走了，文件夹还在。同一块存储上的空文件夹就是空的，不能一直当作读不到
        var (before, after) = (Path.Combine(Nas, "before"), Path.Combine(Nas, "after"));
        var track = Path.Combine(Directory.CreateDirectory(Path.Combine(before, "专辑")).FullName, "01.mp3");
        await File.WriteAllTextAsync(track, "音轨");
        var draft = await StageAsync(Path.GetDirectoryName(track)!, "作品", Page);
        await Use<FilesService>().RunAsync(s => s.CommitAsync(draft));
        File.Delete(track);
        Directory.Move(before, after);
        var look = new Renaming(before, after).LookNow();
        await Use<SourceService>().RunAsync(s => s.MoveAsync(before, after, default, look));
        Assert.Empty(look.Unread);
        Assert.Equal([Path.Combine(after, "专辑")], await PathsAsync());
    }

    [Fact]
    public async Task ReplacedFile_CanBeAcceptedAfterReadingTheNotice()
    {
        var path = Source("作品.mp3").FullPath;
        var draft = await StageAsync(path, "作品", Page);
        File.Delete(path);
        await File.WriteAllTextAsync(path, "换成了音质更好的一份");
        _storage.Alter = (_, found) => found with { Identity = Change(found.Identity!, created: true) };

        // 批量入库不会认定，点多少次都一样
        for (var i = 0; i < 2; i++) Assert.False(Assert.Single((await Batch.ApproveAsync([draft])).Items).Success);
        var review = new DraftReview(draft, Use<FilesService>(), Use<MediaService>(), Use<SourceService>());
        Assert.Equal(("这个位置的文件和识别时不一样了，没有入库。请核对还是不是这部作品。", "还是这部作品，入库"), (review.Error, review.ImportText));
        Assert.False(await review.ImportAsync(_ => throw new InvalidOperationException("双击的第二下，还没有看过说明")));
        await Task.Delay(1100);
        Assert.True(await review.ImportAsync(d => Use<FilesService>().RunAsync(s => s.CommitAsync(d))));
        Assert.Equal([path], await PathsAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReplacedByAFolder_CanBeImportedAfterIdentifyingAgain(bool automatic)
    {
        // 待入库的单个文件后来整理成了同名文件夹。提示要重新识别，照做之后就能入库。
        var path = Path.Combine(Folder, "Dr.作品.mp3");
        await File.WriteAllTextAsync(path, "test");
        await StageAsync(path, "作品", Page);
        File.Delete(path);
        await File.WriteAllTextAsync(Path.Combine(Directory.CreateDirectory(path).FullName, "01.mp3"), "test");
        var names = new List<string>();
        var offline = true;
        Website.RespondAsync = (query, _) =>
        {
            names.Add(query.Name);
            return offline ? throw new HttpRequestException("offline") : Task.FromResult<WorkMetadata?>(AudioWork("作品", "1"));
        };
        Task<TaskResult> IdentifyAsync() => Root.GetRequiredService<UnifiedTaskService>().ExecuteTaskImmediatelyAsync(new SingleSourceIdentificationTask(
            Root.GetRequiredService<IServiceScopeFactory>(), path, new IdentificationOptions { AutoAddToDatabase = automatic }));

        // 站点没能答复时还是原来的结果，不能当成已经重新识别过。
        Assert.Contains("连不上", (await IdentifyAsync()).ErrorMessage);
        var draft = Assert.Single((await Pending.RunAsync(s => s.LoadInboxAsync())).Drafts);
        Assert.Contains("识别时是文件，现在是文件夹", Assert.Single((await Batch.ApproveAsync([draft])).Items).Message);

        offline = false;
        Assert.True((await IdentifyAsync()).Success);
        Assert.Equal(["Dr.作品.mp3", "Dr.作品.mp3"], names); // 文件夹的名字里没有扩展名
        if (!automatic)
        {
            draft = Assert.Single((await Pending.RunAsync(s => s.LoadInboxAsync())).Drafts);
            Assert.Equal(1, (await Batch.ApproveAsync([draft])).Succeeded);
        }
        var saved = await Database.RunAsync(db => db.MediaSources.AsNoTracking().SingleAsync());
        Assert.Equal((path, true, TopCategory.Audio, true), (saved.FullPath, saved.IsFolder, saved.PossibleTopCategory, saved.InDatabase));
        Assert.NotEqual(path, saved.EntryFilePath);
    }

    [Fact]
    public async Task RegisteredWhileTheStorageWasGone_IsCorrectedOnceItIsBack()
    {
        // 识别期间存储和站点一起断开，登记时看不出是文件夹。恢复之后重试，照常入库。
        var album = Directory.CreateDirectory(Path.Combine(Nas, "Dr.专辑")).FullName;
        await File.WriteAllTextAsync(Path.Combine(album, "01.mp3"), "test");
        Website.RespondAsync = (_, _) =>
        {
            Directory.Move(Nas, Nas + "-detached");
            throw new HttpRequestException("offline");
        };
        Task<TaskResult> IdentifyAsync() => Root.GetRequiredService<UnifiedTaskService>().ExecuteTaskImmediatelyAsync(new SingleSourceIdentificationTask(
            Root.GetRequiredService<IServiceScopeFactory>(), album, new IdentificationOptions { AutoAddToDatabase = true }));
        Assert.False((await IdentifyAsync()).Success);
        Directory.Move(Nas + "-detached", Nas);

        var names = new List<string>();
        Website.RespondAsync = (query, _) =>
        {
            names.Add($"{query.Name} {query.Category}");
            return Task.FromResult<WorkMetadata?>(AudioWork("专辑", "1"));
        };
        var result = await IdentifyAsync();
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(["Dr.专辑 Audio"], names);
        Assert.Equal([album], await PathsAsync());
        Assert.True(await Database.RunAsync(db => db.MediaSources.Select(s => s.IsFolder).SingleAsync()));
    }

    [Fact]
    public async Task RetryAll_ReportsTheSilentStorageAndQueuesTheRest()
    {
        var silent = Path.Combine(Nas, "没有答复.mp3");
        await File.WriteAllTextAsync(silent, "test");
        var items = new[] { new MediaSource(silent), new MediaSource(Source("普通.mp3").FullPath) };
        foreach (var item in items) await Use<SourceService>().RunAsync(s => s.AddMediaSourceAsync(item));
        await Database.RunAsync(db => db.MediaSources.ExecuteUpdateAsync(set =>
            set.SetProperty(s => s.SiteFailures, new[] { new SiteFailure("Test", SiteProblem.Unreachable) })));
        string[] Queued() => Root.GetRequiredService<TaskMetadataStore>() is var store
            ? store.GetActiveTaskIds().Select(id => store.Find(id)!.Task).OfType<SingleSourceIdentificationTask>().Select(task => task.TaskName).ToArray() : [];

        _storage.Hang(Nas);
        var result = await Batch.QueueAsync(items).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal([false, true], result.Items.Select(i => i.Success));
        Assert.Equal("没有加入队列：它所在的存储没有答复，请恢复连接后重试。", result.Items[0].Message);
        Assert.Contains("普通.mp3", Assert.Single(Queued()));

        // 启动时排在前面的监视文件夹没有答复，不扫描它，后面的和失败的来源照常处理。
        var other = Directory.CreateDirectory(Path.Combine(Folder, "另一个监视文件夹")).FullName;
        Root.GetRequiredService<Config>().Source.WatchFolders = [Nas, other];
        await Use<FilesService>().RunAsync(s => s.StartProcessConfiguredFolders()).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(2, Queued().Length);
        Assert.All(Queued(), name => Assert.Contains("普通.mp3", name));
        var store = Root.GetRequiredService<TaskMetadataStore>();
        Assert.Equal(["另一个监视文件夹"], store.GetActiveTaskIds().Select(id => store.Find(id)!.Task).OfType<BatchSourceIdentificationTask>()
            .Select(task => task.TaskName.Split(": ")[1]));
    }

    private UnifiedTaskService Tasks => Root.GetRequiredService<UnifiedTaskService>();
    private TaskMetadataStore Metadata => Root.GetRequiredService<TaskMetadataStore>();
    private MonitorService Monitor => Root.GetRequiredService<MonitorService>();
    private T[] Queued<T>() where T : class => Metadata.GetActiveTaskIds().Select(id => Metadata.Find(id)!.Task).OfType<T>().ToArray();
    private string Shown(string task) => Root.GetRequiredService<TaskProgressService>().GetProgress(task)!.ErrorMessage ?? "";

    private static async Task UntilAsync(Func<bool> condition, int seconds = 20)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        while (!condition()) await Task.Delay(50, stop.Token);
    }

    [Fact]
    public async Task Queueing_ChecksTheDiskOnceAndExecutionChecksItAgain()
    {
        // 第一次检查刚通过，存储就断开了。提交时不能再去访问磁盘，执行时再限时检查。
        var path = Path.Combine(Nas, "新作品.mp3");
        await File.WriteAllTextAsync(path, "test");
        var checks = 0;
        _storage.Alter = (at, found) =>
        {
            if (at == path && ++checks == 1) { File.Delete(path); _storage.Hang(Nas); }
            return found;
        };
        var id = await Use<FilesService>().RunAsync(s => s.IdentifySingleMedia(path)).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(1, checks);
        await Tasks.ExecuteTaskAsync(id, null).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(1, Metadata.GetRetryCount(id)); // 等存储恢复了再试

        // 恢复之后发现文件确实不在了，不再重试
        _storage.Recover();
        await Tasks.ExecuteTaskAsync(id, null);
        Assert.Equal("没有识别：找不到这个文件或文件夹。", Shown(id));
        Assert.Contains("没有加入队列：找不到这个文件或文件夹。",
            (await Assert.ThrowsAsync<MediaConflictException>(() => Use<FilesService>().RunAsync(s => s.IdentifySingleMedia(path)))).Message);
        Assert.Equal(0, Website.Calls);

        // 整个文件夹没有答复时，扫描同样不能一直占着后台。
        _storage.Hang(Nas);
        var scan = new BatchSourceIdentificationTask(Root.GetRequiredService<IServiceScopeFactory>(), Nas);
        await Tasks.SubmitParentTaskAsync(scan);
        await Tasks.ExecuteParentTaskAsync(scan.TaskId, null).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Contains("没有扫描：它所在的存储没有答复", Shown(scan.TaskId));
    }

    [Theory]
    [InlineData("replaced", true)]
    [InlineData("replaced", false)]
    [InlineData("discarded", true)]
    [InlineData("discarded", false)]
    public async Task CandidateChangedWhileTheDiskWasBeingChecked_IsLeftAlone(string change, bool autoAdd)
    {
        // 用户让已有的来源重新识别，提交时先看一眼磁盘。硬盘还没转起来，他又自己改选或丢弃了候选。
        var path = Source("作品.mp3").FullPath;
        var draft = await StageAsync(path, "A", Page);
        var changed = false;
        _storage.Alter = (at, found) =>
        {
            if (at != path || changed) return found;
            changed = true;
            (change == "replaced" ? Use<FilesService>().RunAsync(async s => await s.SavePendingAsync((await s.BeginManualAddAsync(path)).CreateDraft("B", TopCategory.Audio)))
                : Pending.RunAsync(s => s.DiscardAsync(draft))).Wait();
            return found;
        };
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("C", "3"));
        var id = await Use<FilesService>().RunAsync(s => s.IdentifySingleMedia(path, new IdentificationOptions { AutoAddToDatabase = autoAdd }));
        Assert.True(changed);
        Task<string[]> ReadAsync() => Database.RunAsync(db => db.PendingIdentifications.AsNoTracking().Select(p => p.Id + "|" + p.IdentifiedAt + "|" + p.MediaBaseJson).ToArrayAsync());
        var before = await ReadAsync();

        await Tasks.ExecuteTaskAsync(id, null);
        Assert.Contains("识别结果已经换过", Shown(id));
        Assert.Equal(before, await ReadAsync());
        Assert.Equal(change == "replaced" ? ["B"] : [], (await Pending.RunAsync(s => s.LoadInboxAsync())).Drafts.Select(d => d.Preview.Title));
        Assert.Equal((0, false), (Website.Calls, await Database.RunAsync(db => db.Medias.AnyAsync())));
    }

    [Theory]
    [InlineData(true)] // 重试期间恢复
    [InlineData(false)] // 重试用完了还没有恢复
    public async Task OutageDuringAScan_LosesNothing(bool shortly)
    {
        Root.GetRequiredService<Config>().Tasks.RetryCount = 1;
        var paths = Enumerable.Range(1, 6).Select(i => Path.Combine(Nas, $"作品{i}.mp3")).ToArray();
        foreach (var path in paths) await File.WriteAllTextAsync(path, "test");
        Website.RespondAsync = (query, _) => Task.FromResult<WorkMetadata?>(AudioWork(query.Name));
        var scan = new BatchSourceIdentificationTask(Root.GetRequiredService<IServiceScopeFactory>(), Nas,
            new IdentificationOptions { AutoAddToDatabase = false }, maxDepth: 0);
        await Tasks.SubmitParentTaskAsync(scan);
        await Tasks.ExecuteParentTaskAsync(scan.TaskId, null);
        async Task RunQueuedAsync()
        {
            foreach (var task in Queued<SingleSourceIdentificationTask>()) await Tasks.ExecuteTaskAsync(task.TaskId, null).WaitAsync(TimeSpan.FromSeconds(30));
        }

        await Tasks.ExecuteTaskAsync(Queued<SingleSourceIdentificationTask>()[0].TaskId, null); // 识别到一半断开
        _storage.Hang(Nas);
        await RunQueuedAsync();
        if (shortly) _storage.Recover();
        await RunQueuedAsync();
        Assert.Empty(Queued<SingleSourceIdentificationTask>());
        if (shortly)
        {
            Assert.Equal(7, (await Pending.RunAsync(s => s.LoadInboxAsync())).Drafts.Count); // 六部，加上原来就有的那个
            return;
        }

        // 没有轮到的都留在待识别，写明原因。恢复之后监控补扫时自己再试
        var inbox = await Pending.RunAsync(s => s.LoadInboxAsync());
        Assert.Equal(6, inbox.Unidentified.Count);
        Assert.All(inbox.Unidentified, s => Assert.Equal("所在的存储读不到", SiteFailure.Summarize(s.SiteFailures!)));
        _storage.Recover();
        Assert.True(await Monitor.StartAsync(Nas, "watch", new IdentificationOptions { AutoAddToDatabase = false }));
        await Monitor.ReconcileAsync(Nas);
        await UntilAsync(() => Queued<SingleSourceIdentificationTask>().Length == 6);
        await Monitor.StopAsync(Nas);
        await RunQueuedAsync();
        Assert.Equal(7, (await Pending.RunAsync(s => s.LoadInboxAsync())).Drafts.Count);
    }

    [Theory]
    [InlineData("silent")] // 开机时 NAS 还没有答复
    [InlineData("missing")] // 还没有挂载好
    public async Task WatchFolderThatIsNotReadyAtStartup_IsMonitoredAndScannedLater(string kind)
    {
        Root.GetRequiredService<Config>().Source.WatchFolders = [Nas];
        if (kind == "missing") Directory.Move(Nas, Nas + "-detached");
        else _storage.Hang(Nas);
        await Use<FilesService>().RunAsync(s => s.StartProcessConfiguredFolders()).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Empty(Queued<BatchSourceIdentificationTask>());
        Assert.True(Monitor.GetStatus(Nas)!.IsRecovering);

        if (kind == "missing") Directory.Move(Nas + "-detached", Nas);
        else _storage.Recover();
        await UntilAsync(() => Queued<BatchSourceIdentificationTask>().Length == 1); // 启动时没能进行的扫描
        await Tasks.ExecuteParentTaskAsync(Queued<BatchSourceIdentificationTask>()[0].TaskId, null);
        Assert.Single(Queued<SingleSourceIdentificationTask>());
        await UntilAsync(() => !Monitor.GetStatus(Nas)!.IsRecovering);
        await File.WriteAllTextAsync(Path.Combine(Nas, "后来放进去的.mp3"), "test");
        await UntilAsync(() => Queued<SingleSourceIdentificationTask>().Length == 2);
        await Monitor.StopAsync(Nas);
    }

    [Fact]
    public async Task ScanThatCouldNotStart_IsMadeUpByTheMonitor()
    {
        var id = await Use<FilesService>().RunAsync(s => s.IdentifyBatchMedia(Nas));
        _storage.Hang(Nas); // 排队期间断开
        await Tasks.ExecuteParentTaskAsync(id, null).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Contains("没有扫描：它所在的存储没有答复", Shown(id));
        _storage.Recover();
        await UntilAsync(() => Queued<BatchSourceIdentificationTask>().Length == 1);
        await Tasks.ExecuteParentTaskAsync(Queued<BatchSourceIdentificationTask>()[0].TaskId, null);
        Assert.Single(Queued<SingleSourceIdentificationTask>());
        await Monitor.StopAsync(Nas);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // 移除之后才有答复，不能又扫描一遍，把里面的登记进来
    public async Task RemovingTheSilentFolderDuringStartup_DoesNotStopTheRest(bool answers)
    {
        await File.WriteAllTextAsync(Path.Combine(Nas, "网络盘里的.mp3"), "test");
        var other = Directory.CreateDirectory(Path.Combine(Folder, "另一个监视文件夹")).FullName;
        var config = Root.GetRequiredService<Config>();
        config.Source.WatchFolders = [Nas, other];
        _storage.Hang(Nas);
        var starting = Use<FilesService>().RunAsync(s => s.StartProcessConfiguredFolders());
        await UntilAsync(() => _storage.Waiting > 0);
        config.Source.WatchFolders.Remove(Nas);
        if (answers) _storage.Recover();
        await starting.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Single(Queued<BatchSourceIdentificationTask>());
    }

    [Theory]
    [InlineData("recovers")]
    [InlineData("removed")] // 等的时候用户移除了它
    [InlineData("exit")] // 等的时候退出程序
    public async Task StorageLostWhileStartingToWatch_HoldsUpNothingElse(string then)
    {
        // 刚确认过有答复，开始监听时断开了。这时启动、停止别的监视文件夹和退出程序都不能跟着等。
        var other = Directory.CreateDirectory(Path.Combine(Folder, "本地的")).FullName;
        _storage.Hang(Nas);
        var starting = Monitor.StartAsync(Nas, "nas", null);
        await UntilAsync(() => _storage.Waiting > 0);
        Assert.False(starting.IsCompleted);
        Assert.True(await Monitor.StartAsync(other, "local", null).WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.False(await Monitor.StartAsync(Nas, "again", null).WaitAsync(TimeSpan.FromSeconds(1))); // 已经登记了
        await File.WriteAllTextAsync(Path.Combine(other, "本地的新作品.mp3"), "test");
        await UntilAsync(() => Queued<SingleSourceIdentificationTask>().Length == 1);
        Assert.True(await Monitor.StopAsync(other).WaitAsync(TimeSpan.FromSeconds(5)));
        if (then == "removed") Assert.True(await Monitor.StopAsync(Nas).WaitAsync(TimeSpan.FromSeconds(5)));
        if (then == "exit") await Monitor.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(await starting.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(then == "recovers" ? true : null, Monitor.GetStatus(Nas)?.IsRecovering);

        _storage.Recover(); // 这时那次监听才返回
        if (then == "recovers") await UntilAsync(() => Monitor.GetStatus(Nas) is { IsRecovering: false });
        await File.WriteAllTextAsync(Path.Combine(Nas, "新作品.mp3"), "test");
        if (then == "recovers") await UntilAsync(() => Queued<SingleSourceIdentificationTask>().Length == 3); // 连同恢复时补扫到的
        else
        {
            await Task.Delay(3000);
            Assert.Single(Queued<SingleSourceIdentificationTask>()); // 已经移除的不会又开始监视
            Assert.Null(Monitor.GetStatus(Nas));
        }
        await Monitor.StopAsync(Nas);
    }

    [Fact]
    public async Task FolderLostJustBeforeWatching_IsWatchedOnceItIsBack()
    {
        // 开始监听时马上报错，和没有答复一样，等它恢复
        Directory.Move(Nas, Nas + "-detached");
        Assert.True(await Monitor.StartAsync(Nas, "nas", null));
        Assert.True(Monitor.GetStatus(Nas)!.IsRecovering);
        Assert.Contains("找不到这个文件夹", Monitor.GetStatus(Nas)!.Problem);
        Directory.Move(Nas + "-detached", Nas);
        await UntilAsync(() => Monitor.GetStatus(Nas) is { IsRecovering: false, Problem: null });
        await UntilAsync(() => Queued<SingleSourceIdentificationTask>().Length == 1); // 补扫到原有的文件
        await Monitor.StopAsync(Nas);
    }

    [Theory]
    [InlineData("stop")] // 移除监视文件夹
    [InlineData("exit")]
    public async Task MonitoringASilentStorage_CanBeStopped(string how)
    {
        Assert.True(await Monitor.StartAsync(Nas, "watch", null));
        _storage.Hang(Nas);
        await UntilAsync(() => Monitor.GetStatus(Nas)!.IsRecovering); // 几秒检查一次，没有答复就算断开
        await (how == "stop" ? Monitor.StopAsync(Nas) : Monitor.DisposeAsync().AsTask()).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(Monitor.GetStatus(Nas));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StorageLostDuringTheLookup_KeepsWhatWasReadBefore(bool found)
    {
        // 站点可能很久才有答复，存储多半就在这段时间里断开。之后不能再去访问磁盘。
        var album = Directory.CreateDirectory(Path.Combine(Nas, "专辑")).FullName;
        await File.WriteAllTextAsync(Path.Combine(album, "01.mp3"), "12345");
        Website.RespondAsync = (query, _) =>
        {
            Directory.Move(Nas, Nas + "-detached");
            return found ? Task.FromResult<WorkMetadata?>(AudioWork(query.Name)) : throw new HttpRequestException("offline");
        };
        await Tasks.ExecuteTaskImmediatelyAsync(new SingleSourceIdentificationTask(Root.GetRequiredService<IServiceScopeFactory>(), album,
            new IdentificationOptions { AutoAddToDatabase = false }));
        Directory.Move(Nas + "-detached", Nas);
        var inbox = await Pending.RunAsync(s => s.LoadInboxAsync());
        if (found) Assert.Equal(5, inbox.Drafts.Single(d => d.Source.FullPath == album).Preview.Size);
        else Assert.Equal((true, TopCategory.Audio), inbox.Unidentified.Where(s => s.FullPath == album).Select(s => (s.IsFolder, s.PossibleTopCategory)).Single());
    }

    [Fact]
    public async Task Startup_RetriesAFolderThatWasRegisteredAsAFile()
    {
        // 媒体都在下一层的专辑，登记时存储断开，较早的版本记成了文件。扫描不会收它，启动时要自己再试。
        var album = Directory.CreateDirectory(Path.Combine(Nas, "专辑")).FullName;
        await File.WriteAllTextAsync(Path.Combine(Directory.CreateDirectory(Path.Combine(album, "Disc 1")).FullName, "01.mp3"), "test");
        var registered = new MediaSource { FullPath = album, EntryFilePath = album, SiteFailures = [new SiteFailure("Test", SiteProblem.Unreachable)] };
        await Use<SourceService>().RunAsync(s => s.AddMediaSourceAsync(registered));

        Website.RespondAsync = (query, _) => Task.FromResult<WorkMetadata?>(AudioWork(query.Name));
        await Use<FilesService>().RunAsync(s => s.StartProcessConfiguredFolders());
        await Tasks.ExecuteParentTaskAsync(Queued<BatchSourceIdentificationTask>().Single(t => t.TaskName.EndsWith(Path.GetFileName(Nas))).TaskId, null);
        Assert.Equal(["识别: 专辑", "识别: 别的作品.mp3"], Queued<SingleSourceIdentificationTask>().Select(t => t.TaskName).Order(StringComparer.Ordinal));
        await Tasks.ExecuteTaskAsync(Queued<SingleSourceIdentificationTask>().Single(t => t.TaskName == "识别: 专辑").TaskId, null);
        var saved = await Database.RunAsync(db => db.MediaSources.AsNoTracking().SingleAsync());
        Assert.Equal((registered.Id, true, true), (saved.Id, saved.IsFolder, saved.Identified));
        Assert.Null(saved.SiteFailures);
    }

    [Fact]
    public async Task BatchImport_WaitsForADiskThatIsWakingUp()
    {
        // 休眠的硬盘要等一会儿才转起来。只看状态时很快放弃，入库时接着等，整批都能成功。
        var storage = new HungStorage { Limit = TimeSpan.FromMilliseconds(300), PatientLimit = TimeSpan.FromSeconds(8) };
        var paths = Enumerable.Range(1, 3).Select(i => Path.Combine(Nas, $"{i}.mp3")).ToArray();
        storage.Hang(Nas);
        Assert.False((await storage.ReadAsync(paths[0], () => 1)).Answered);
        var clock = Stopwatch.StartNew();
        Assert.False((await storage.ReadAsync(paths[1], () => 1)).Answered); // 已经等够了，不再等
        Assert.InRange(clock.Elapsed, TimeSpan.Zero, TimeSpan.FromMilliseconds(250));

        var reading = paths.Select(path => storage.ReadAsync(path, () => 1, patient: true)).ToArray();
        await Task.Delay(700);
        Assert.All(reading, r => Assert.False(r.IsCompleted));
        Assert.Equal(1, storage.Waiting); // 都在等同一个调用，没有越积越多
        storage.Recover();
        Assert.All(await Task.WhenAll(reading), r => Assert.True(r.Answered));
    }

    [Fact]
    public async Task FolderThatHasBecomeEmpty_StaysPendingUntilItsFilesAreBack()
    {
        var folder = Directory.CreateDirectory(Path.Combine(Nas, "专辑")).FullName;
        var track = Path.Combine(folder, "01.mp3");
        await File.WriteAllTextAsync(track, "test");
        var draft = await StageAsync(folder, "专辑", Page);
        File.Move(track, Path.Combine(Folder, "01.mp3"));
        Assert.Contains("暂时读不到要入库的文件", Assert.Single((await Batch.ApproveAsync([draft])).Items).Message);
        Assert.Empty(await PathsAsync());
        File.Move(Path.Combine(Folder, "01.mp3"), track);
        Assert.Equal(1, (await Batch.ApproveAsync([draft])).Succeeded);
    }

    [Fact]
    public async Task FileOnAStorageWithoutFileIds_IsImported()
    {
        _storage.Alter = (_, found) => found with { Identity = null };
        var draft = await StageAsync(Source("新作品.mp3").FullPath, "新作品", Page);
        Assert.Equal(1, (await Batch.ApproveAsync([draft])).Succeeded);
        var source = await Database.RunAsync(db => db.MediaSources.SingleAsync());
        Assert.Equal((true, (string?)null), (source.InDatabase, SeenFile.ReadIdentity(source.FileKey)));
    }

    [Fact]
    public async Task BatchImport_WaitsOnceForAStorageAndLeavesOneStuckCall()
    {
        var drafts = new List<MediaDraft>();
        for (var i = 1; i <= 8; i++)
        {
            var page = new Uri($"https://works.example/item/{i}");
            var original = await ImportOnNasAsync(Path.Combine($"社团 {i}", "原作.mp3"), $"作品 {i}", page);
            var target = Path.Combine(Folder, $"新位置 {i}.mp3");
            File.Copy(original, target);
            drafts.Add(await StageAsync(target, $"作品 {i}", page));
        }

        _storage.Hang(Nas);
        var elapsed = Stopwatch.StartNew();
        var result = await Batch.ApproveAsync(drafts).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.InRange(elapsed.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(8)); // 逐个等的话至少要 8 秒
        Assert.All(result.Items, i => Assert.Contains("原位置暂不可访问", i.Message));
        Assert.Equal(1, _storage.Waiting);
        Assert.Equal(8, await Database.RunAsync(db => db.PendingIdentifications.CountAsync()));
    }

    [Fact]
    public async Task BatchImport_FileItselfOnAHungStorage_StaysPending()
    {
        var path = Path.Combine(Nas, "新作品.mp3");
        await File.WriteAllTextAsync(path, "test");
        var first = await StageAsync(path, "新作品", Page);
        var second = await StageAsync(Source("普通.mp3").FullPath, "另一部", new("https://works.example/item/2"));

        _storage.Hang(Nas);
        var result = await Batch.ApproveAsync([first, second]).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal([false, true], result.Items.Select(i => i.Success));
        Assert.Contains("存储没有答复，没有入库", result.Items[0].Message);

        _storage.Recover();
        var kept = Assert.Single((await Pending.RunAsync(s => s.LoadInboxAsync())).Drafts);
        Assert.Equal(1, (await Batch.ApproveAsync([kept])).Succeeded);
        Assert.Equal([second.Source.FullPath, path], await PathsAsync());
    }

    [Theory]
    [InlineData(true)] // 整个监视文件夹没有答复
    [InlineData(false)] // 监视文件夹读得到，里面单独挂载的没有答复
    public async Task CleanupCheck_SkipsAStorageThatDoesNotAnswer(bool root)
    {
        await ImportOnNasAsync(Path.Combine("社团", "作品.mp3"), "网络盘上的", Page);
        await ImportOnNasAsync("还在.mp3", "也在网络盘上", new("https://works.example/item/2"));
        await SaveAsync(Audio("本地.mp3", "本地的"));
        Source("别的.mp3"); // 所在的目录还有内容，才看得出文件真的不在了
        File.Delete(Path.Combine(Folder, "本地.mp3"));
        Root.GetRequiredService<Config>().Source.WatchFolders = [Nas, Folder];
        _storage.Hang(root ? Nas : Path.Combine(Nas, "社团"));
        await using var scope = Root.CreateAsyncScope();
        var result = await Root.GetRequiredService<UnifiedTaskService>().ExecuteTaskImmediatelyAsync(
            scope.ServiceProvider.GetRequiredService<MediaCleanupTask>()).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Contains($"检查 3 条媒体，疑似缺失 1，跳过 {(root ? 2 : 1)}", result.Message);
    }

    [Fact]
    public async Task StorageThatNeverAnswers_CountsAsUnavailableAfterFiveSeconds()
    {
        var storage = new HungStorage();
        storage.Hang("/nas");
        try
        {
            await Database.RunAsync(async db =>
            {
                var sources = new SourceService(db, Root.GetRequiredService<Config>(), storage, new SourceDiscovery());
                var elapsed = Stopwatch.StartNew();
                Assert.Equal(SourceLocation.Unavailable, await sources.CheckLocationAsync("/nas/作品.mp3").WaitAsync(TimeSpan.FromSeconds(20)));
                Assert.InRange(elapsed.Elapsed, TimeSpan.FromSeconds(4.5), TimeSpan.FromSeconds(15));
            });
        }
        finally { storage.Recover(); }
    }

    [Fact]
    public async Task StuckFolder_IsNotProbedAgainAndDoesNotAffectOtherFolders()
    {
        var storage = new HungStorage { Limit = TimeSpan.FromMilliseconds(200), RetryAfter = TimeSpan.FromHours(1) };
        storage.Hang(Nas);
        try
        {
            Assert.False((await storage.ReadAsync(Path.Combine(Nas, "a.mp3"), () => 1)).Answered);
            Assert.False((await storage.ReadAsync(Path.Combine(Nas, "社团", "b.mp3"), () => 1)).Answered);
            Assert.Equal(1, storage.Waiting);
            Assert.Equal((true, 1), await storage.ReadAsync(Path.Combine(Folder, "c.mp3"), () => 1));
        }
        finally { storage.Recover(); }
        // 卡住的访问返回了就说明存储已经恢复，不用等到下次重试。
        Assert.Equal((true, 1), await storage.ReadAsync(Path.Combine(Nas, "a.mp3"), () => 1));
    }

    [Fact]
    public async Task CallThatNeverReturns_DoesNotBlockTheFolderForever()
    {
        var path = Path.Combine(Nas, "a.mp3");
        var storage = new HungStorage { Limit = TimeSpan.FromMilliseconds(200), RetryAfter = TimeSpan.FromSeconds(3) };
        storage.Hang(Nas);
        try
        {
            Assert.False((await storage.ReadAsync(path, () => 1)).Answered);
            storage.Remount();
            Assert.False((await storage.ReadAsync(path, () => 1)).Answered);
            for (var i = 0; i < 200 && storage.IsStuck(path); i++) await Task.Delay(50);
            Assert.Equal((true, 1), await storage.ReadAsync(path, () => 1));
            Assert.Equal(1, storage.Waiting);
        }
        finally { storage.Recover(); }
    }

    [Fact]
    public async Task Cancelling_StopsWaitingAndStillRemembersTheStuckCall()
    {
        var path = Path.Combine(Nas, "a.mp3");
        var storage = new HungStorage { Limit = TimeSpan.FromSeconds(3), RetryAfter = TimeSpan.FromHours(1) };
        storage.Hang(Nas);
        try
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            var reading = storage.ReadAsync(path, () => 1, stop.Token);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);
            Assert.False(storage.IsStuck(path)); // 还没有到时限就已经不等了
            for (var i = 0; i < 200 && !storage.IsStuck(path); i++) await Task.Delay(50);
            Assert.False((await storage.ReadAsync(path, () => 1)).Answered);
            Assert.Equal(1, storage.Waiting);
        }
        finally { storage.Recover(); }
    }
}
