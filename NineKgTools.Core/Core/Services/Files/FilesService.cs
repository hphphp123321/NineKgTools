using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Tasks;
using NineKgTools.Core.Services.Tasks.Interfaces;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Images;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Source;
using NineKgTools.Core.Services.Tasks;
using NineKgTools.Core.Services.Tasks.Diagnostics;
using NineKgTools.Core.Services.Tasks.IdentificationTasks;
using NineKgTools.Core.Services.Websites;
using Hangfire;
using Serilog;

namespace NineKgTools.Core.Services.Files;

/// <summary>
/// 负责管理文件源、加入数据库
/// </summary>
public partial class FilesService
{
    private readonly Config _config;
    private readonly WatchFolderService _watchFolders;
    private readonly MonitorService _monitorService;
    private readonly SourceService _sourceService;
    private readonly WebsiteService _websiteService;
    private readonly MediaService _mediaService;
    private readonly IServiceScopeFactory _serviceScopeFactory;

    private readonly UnifiedTaskService _taskService;
    private readonly StorageProbe _storage;
    private readonly SourceDiscovery _discovery;

    public FilesService(Config config, SourceService sourceService,
        WebsiteService websiteService, MediaService mediaService,
        UnifiedTaskService taskService,
        IServiceScopeFactory serviceScopeFactory,
        WatchFolderService watchFolders, MonitorService monitorService, StorageProbe storage, SourceDiscovery discovery)
    {
        _storage = storage;
        _discovery = discovery;
        _taskService = taskService;
        _sourceService = sourceService;
        _websiteService = websiteService;
        _mediaService = mediaService;
        _config = config;
        _serviceScopeFactory = serviceScopeFactory;
        _watchFolders = watchFolders;
        _monitorService = monitorService;
    }

    /// <summary>
    /// 【对外接口】批量识别文件夹中的媒体文件
    /// </summary>
    /// <param name="directoryPath">文件夹路径</param>
    /// <param name="options">识别选项，为空即默认</param>
    /// <param name="maxDepth">识别深度，0即directoryPath下的一层所有子文件夹</param>
    /// <param name="startMonitoring">在监视列表里的，同时开始监视。扫描有没有完成、成不成功都不影响监视</param>
    /// <returns>任务ID，可用于查询进度或取消任务</returns>
    public Task<string> IdentifyBatchMedia(string directoryPath, IdentificationOptions? options = null, int maxDepth = 0, bool startMonitoring = true) =>
        IdentifyBatchMediaAsync(directoryPath, options, maxDepth, startMonitoring, automatic: false);

    /// <param name="automatic">启动时的例行扫描。此前没有匹配结果的来源不再联网重查，用户主动扫描时才重试。</param>
    private async Task<string> IdentifyBatchMediaAsync(string directoryPath, IdentificationOptions? options, int maxDepth,
        bool startMonitoring, bool automatic)
    {
        Log.Information("开始解析文件夹: {DirectoryPath}", directoryPath);
        var requestedAt = _discovery.Now; // 先记下时刻，再去看磁盘
        try { directoryPath = await _sourceService.UseKnownSpellingAsync(directoryPath, isFolder: true, CancellationToken.None); }
        catch (IOException ex) { throw new MediaConflictException($"没有开始扫描：{ex.Message}。"); }
        // 先开始监视再扫描，扫描期间放进去的文件不会漏掉。两边碰到同一个文件时，后轮到的不会重复登记，也不会再问一遍站点
        startMonitoring &= _watchFolders.Contains(directoryPath);
        if (startMonitoring) await _watchFolders.StartAsync(directoryPath, options, isNew: !automatic);
        if (await FindFolderObstacleAsync(directoryPath) is { } obstacle)
        {
            if (!startMonitoring) throw new MediaConflictException($"没有开始扫描：{obstacle}。");
            ScanWhenReady(directoryPath, options, automatic);
            throw new MediaConflictException("现在读不到这个文件夹，恢复连接后会自动扫描并开始监视。");
        }

        if (automatic && !_watchFolders.Contains(directoryPath)) throw new MediaConflictException("等存储答复的时候移出了监视列表，不再扫描。");
        if (maxDepth != 0) Log.Warning("当前仅扫描第一层目录，忽略 maxDepth={MaxDepth}", maxDepth);

        // 创建文件夹批量识别任务
        var task = new BatchSourceIdentificationTask(
            _serviceScopeFactory, // 传递ServiceScopeFactory而不是this
            directoryPath,
            options ?? _config.Identification.ToIdentificationOptions(), // 使用配置的默认识别选项
            maxDepth: 0, // 只处理一级
            extensions: null, // 处理所有支持的扩展名
            TaskPriority.Normal
        ) { SkipKnownUnmatched = automatic, RequestedAt = requestedAt };

        // 提交任务到队列。SubmitParentTaskAsync 返回 Hangfire JobId（仅 Hangfire 内部用），
        // 调用方需要的是真正能查 TaskProgressService 的 TaskId——直接用 task.TaskId。
        var jobId = await _taskService.SubmitParentTaskAsync(task);

        Log.Information("文件夹处理任务已提交: {Path}, TaskId: {TaskId}, JobId: {JobId}", directoryPath, task.TaskId, jobId);

        return task.TaskId;
    }

    /// <summary>
    /// 【对外接口】识别单个媒体文件或文件夹
    /// </summary>
    /// <param name="path">文件或文件夹路径</param>
    /// <param name="options">识别选项</param>
    /// <returns>任务ID，可用于查询进度或取消任务</returns>
    public Task<string> IdentifySingleMedia(string path, IdentificationOptions? options = null) =>
        SubmitSingleAsync(path, options, null);

    internal async Task<string> QueueUnidentifiedAsync(MediaSource source, CancellationToken ct)
    {
        if (!await _sourceService.IsUnidentifiedAsync(source, ct))
            throw new MediaConflictException("来源已变更，请刷新后核对。");
        ct.ThrowIfCancellationRequested();
        return await SubmitSingleAsync(source.FullPath, null, source.Id);
    }

    /// <summary>监控发现的。</summary>
    /// <param name="since">什么时候开始处理的，见 <see cref="SourceDiscovery.Now"/>。等文件写完、看磁盘都可能要很久，用户这期间移除、丢弃的不能又被加回来。</param>
    /// <param name="failed">上次没有识别成、现在要再试的那一条。它已经不在了，或者同一个位置重新登记过的，不再处理。</param>
    /// <param name="foundAt">什么时候发现的，见 <see cref="SingleSourceIdentificationTask.RequestedAt"/>。</param>
    /// <returns>任务编号，不用处理时为空。</returns>
    internal async Task<string?> IdentifyDiscoveredAsync(string path, IdentificationOptions? options, long since, MediaSource? failed = null, long? foundAt = null)
    {
        if (failed == null ? await _sourceService.IsDismissedSinceAsync(path, since, CancellationToken.None)
            : _discovery.IsDismissedSince(path, since) || !await _sourceService.IsUnidentifiedAsync(failed, CancellationToken.None)) return null;
        return await SubmitSingleAsync(path, options, failed?.Id, since, foundAt);
    }

    /// <summary>
    /// 用户自己点的位置还没有登记过，可能是登记过的来源改成了这个名字。没有在监视、只改了大小写的，先把记录对过来。刚改了名、记录还没有跟过来的不能另外登记一条，不然原来的就跟不过来了。
    /// </summary>
    /// <returns>登记的是哪种写法，还有要等的原因，不用等时为空。</returns>
    private async Task<(string Path, string? Obstacle)> LocateAsync(string path, CancellationToken ct)
    {
        path = Path.GetFullPath(path);
        if ((await ReadBaselineAsync(path, ct)).SourceId > 0) return (path, null);
        var given = path;
        try { path = await _sourceService.UseKnownSpellingAsync(path, isFolder: false, ct, onlyWatched: true); }
        catch (IOException ex) { return (path, ex.Message); }
        if (path != given && (await ReadBaselineAsync(path, ct)).SourceId > 0)
        {
            // 换成监视的写法，正好是登记过的。同一个文件夹里的这一个可能已经换过，不是它的话照给的写法另外登记
            try { if (await _sourceService.FindSamePlaceAsync(given, ct, watched: path) is { } registered) return (registered, null); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (given, ReportUnclear(ex, path)); }
            path = given;
        }
        // 通知不太准的系统上，记录可能正要跟过来，和监视、扫描一样等它核对完
        var isChecked = await _monitorService.WaitUntilCheckedAsync(path, _sourceService, ct);
        if ((await ReadBaselineAsync(path, ct)).SourceId > 0) return (path, null);
        if (!isChecked) return (path, SourceService.BeingRenamed);
        // 别的程序一直占着库的时候会一直再试，用户不跟着一直等
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(2));
        try { await _monitorService.AlignUnwatchedAsync(path, limit.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return (path, SourceService.BeingRenamed); }
        if ((await ReadBaselineAsync(path, ct)).SourceId > 0) return (path, null);
        if (await _sourceService.FindOtherSpellingsAsync(path, ct) is { Length: > 0 } others)
        {
            // 改了写法的可能是上面的架子，从写法还一样的那一级往里核对
            try { foreach (var folder in others.Select(other => SourcePresence.FindCommonFolder(path, other)).Distinct()) await _monitorService.AlignAsync(folder, again: true, limit.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return (path, $"登记过的“{others[0]}”和它只有大小写不一样，还没有核对完是不是同一个。请过几分钟再试"); }
            // 磁盘上没有变，用户给的是另一种写法，或者改了写法的是监视文件夹自己，登记的写法都不用改，说的就是那一条
            try
            {
                if (await _sourceService.FindSamePlaceAsync(path, ct) is { } registered)
                {
                    Log.Debug("和登记的只有大小写不一样，是同一个: {Path}，登记的是 {Registered}", path, registered);
                    path = registered;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (path, ReportUnclear(ex, others[0])); }
        }
        try
        {
            // 没有登记过的，和同一个文件夹里登记过的用一样的写法。换过来正好是刚才看出来的另一个的，不换
            var known = await _sourceService.UseKnownSpellingAsync(path, isFolder: false, ct);
            if (known != path && (await ReadBaselineAsync(known, ct)).SourceId == 0) path = known;
        }
        catch (IOException ex) { return (path, ex.Message); }
        return (path, (await _sourceService.FindBeingRenamedAsync([path], ct)).Count > 0 ? SourceService.BeingRenamed : null);

        string ReportUnclear(Exception ex, string registered)
        {
            Log.Information(ex, "和登记的只有大小写不一样，现在看不出是不是同一个: {Path}", path);
            return $"登记过的“{registered}”和它只有大小写不一样，现在读不到，看不出是不是同一个。请检查存储有没有接上、有没有访问权限，再试一次";
        }
    }

    /// <param name="discoveredAt">监控发现的才有，见 <see cref="IdentifyDiscoveredAsync"/>。</param>
    private async Task<string> SubmitSingleAsync(string path, IdentificationOptions? options, int? expectedUnidentifiedId,
        long? discoveredAt = null, long? foundAt = null)
    {
        var isDiscovery = discoveredAt != null;
        if (!isDiscovery)
        {
            (path, var waiting) = await LocateAsync(path, CancellationToken.None);
            if (waiting != null) throw new MediaConflictException($"没有加入队列：{waiting}。");
        }
        if (!isDiscovery) _discovery.RecordRequest(path);
        // 先记下来源现在的样子，再去看磁盘。休眠的硬盘可能十几秒才有答复，用户这时改选或丢弃的也算在提交之后，不能再动它。
        var baseline = await ReadBaselineAsync(path, CancellationToken.None);
        if (discoveredAt is { } since) baseline = baseline with { Moment = since };
        // 监控已经检查过一遍。存储恰好在这时没有答复的话，也要留给任务去重试，否则这个新文件就漏掉了。
        // 轮到它之前可能就改了名，用户照新的名字先识别过，所以现在就看旁边有些什么，那时才分得清是不是同一个
        var look = isDiscovery ? null : await LookAsync(path, filter: true, mustExist: true, listsNames: true);
        if (look?.Obstacle is { } obstacle) throw new MediaConflictException($"没有加入队列：{obstacle}。");

        // 里面文件特别多的要列很久，一次也可能点了很多个，不让用户一直等着，在后台接着看，轮到的时候才要
        var isBusy = _discovery.Looking.CurrentCount == 0;
        var asked = look == null ? null : SeeAsync(path, look);
        if (asked != null && !isBusy) await Task.WhenAny(asked, Task.Delay(TimeSpan.FromSeconds(1)));

        Log.Information("提交单个媒体识别任务: {Path}", path);

        // 创建单个识别任务
        var task = new SingleSourceIdentificationTask(
            _serviceScopeFactory,
            path,
            options ?? _config.Identification.ToIdentificationOptions(),
            TaskPriority.High  // 用户手动触发的任务优先级更高
        )
        {
            ExpectedUnidentifiedId = expectedUnidentifiedId,
            IsDiscovery = isDiscovery,
            RequestedAt = foundAt,
            Baseline = baseline,
            Trail = look == null ? null : new(path, look.Beside, baseline.Moment) { Asked = asked }
        };

        // SubmitTaskAsync 返回 Hangfire JobId（仅 Hangfire 内部用），调用方需要的是
        // 能查 TaskProgressService 的 TaskId——直接用 task.TaskId。
        var jobId = await _taskService.SubmitTaskAsync(task);

        Log.Information("单个媒体识别任务已提交: {Path}, TaskId: {TaskId}, JobId: {JobId}", path, task.TaskId, jobId);

        return task.TaskId;
    }

    /// <summary>用户点的时候那里是什么，轮到的时候和它比，见 <see cref="Trail.Asked"/>。没能看清里面有什么的，看的时候又换过的，只认得它自己。</summary>
    private async Task<Sight> SeeAsync(string path, Look look)
    {
        var (trail, startedAt) = (new Trail(path, look.Beside, _discovery.Now), Stopwatch.GetTimestamp());
        var (found, now) = (default(MediaSource), look.File?.Stamp);
        await _discovery.Looking.WaitAsync();
        try
        {
            found = (await _storage.DescribeAsync(path, CancellationToken.None, takesPrint: true)).Value;
            if (now != null && Stopwatch.GetElapsedTime(startedAt) > TimeSpan.FromSeconds(1)) now = (await _storage.ReadAsync(path, () => FileStamp.Read(path), CancellationToken.None)).Value;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Debug(ex, "提交识别的时候没能看清里面有什么: {Path}", path); }
        finally { _discovery.Looking.Release(); }
        // 隔了好一会儿才看清、大小和时间又变过的，标识证明不了的话，看到的不一定是用户点的那一个，只认得点的那一下的样子
        if (look.File is { Stamp: { } then } clicked && now != then && !FileIdentity.IsProof(clicked.Identity)) return new Sight(trail, look, SeenFile.Describe(new FileMark(clicked.Identity, then), isUnread: true), trail.Since);
        if (FileIdentity.IsSurelyAnother(look.File?.Identity, SeenFile.ReadIdentity(found?.FileKey))) found = null;
        return new Sight(trail, look, found?.FileKey ?? look.File?.Identity, trail.Since);
    }

    public async Task<ManualAddTarget> BeginManualAddAsync(string path, int? expectedUnidentifiedId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        cancellationToken.ThrowIfCancellationRequested();
        (path, var waiting) = await LocateAsync(path, cancellationToken);
        if (waiting != null) throw new MediaConflictException($"不能手动添加：{waiting}。");
        var (source, _) = await _sourceService.ReadForIdentificationAsync(path, cancellationToken);
        if (expectedUnidentifiedId is int id && (source.Id != id || source.Identified))
            throw new MediaConflictException("来源已移除或已处理，请刷新后核对。");
        _discovery.RecordRequest(path);
        var lookedAt = _discovery.Tick();
        var look = await LookAsync(path, filter: false, mustExist: false, cancellationToken, listsNames: true);
        try
        {
            source = look.IsOutage || await DescribeAsync(source, look, takesPrint: true, cancellationToken) is not { } described
                ? throw new MediaConflictException($"不能手动添加：{StorageProbe.NoAnswer}。") : described;
        }
        catch (HiddenPartException ex)
        {
            var (fact, advice) = ex.Explain();
            throw new MediaConflictException($"不能手动添加：{fact}。{advice}。");
        }
        _discovery.RecordLook(path, lookedAt);
        source.Sight = new(new(path, look.Beside, lookedAt), look, source.FileKey, lookedAt);
        if (source.Id == 0) source.Distinct = await _sourceService.EnsureNotKnownAsync(path, cancellationToken);
        // 资料是用户对着现在的这个文件填的，提交时要核对还是不是它
        return new ManualAddTarget(source);
    }

    /// <param name="Obstacle">不能识别的原因，接在“没有识别：”之类的说明后面。</param>
    /// <param name="IsOutage">是存储读不到，恢复之后可以再试。</param>
    /// <param name="File">看到的文件，不能识别时为空。</param>
    /// <param name="Folders">看的时候放着它的是哪些文件夹，见 <see cref="ReadFolders"/>。系统说不出来，或者看的时候正好换了的为空。</param>
    /// <param name="Beside">那时同一个文件夹里有些什么，见 <see cref="Trail.Beside"/>。没有看、没能列出来的为空。</param>
    /// <param name="HasOneName">那时它只有这一个名字，见 <see cref="FileIdentity.HasOneName"/>。之后标识一样、还是只有一个名字的，一定就是它。硬链接删掉一个，剩下的那一个不是它改的名。</param>
    /// <param name="IsFirm">标识自己不会变，见 <see cref="StorageProbe.IsFirm"/>。</param>
    internal sealed record Look(string? Obstacle, bool IsOutage = false, FoundFile? File = null, (string Path, WatchRoot Root)[]? Folders = null, Names? Beside = null, bool HasOneName = false, bool IsFirm = false)
    {
        /// <summary>之后再看的时候读不了内容，看不出换过没有，见 <see cref="MediaService.FindReplacedAsync"/>。</summary>
        public bool IsUnread { get; init; }

        /// <summary>代表它的那一个文件：单个文件是它自己，文件夹是里面最大的那个。入库之前最后一次核对的时候才看。那时已经不是记着的那一个、靠别的大部分还在才算没有换过的为空，它说明不了什么。</summary>
        public FoundFile? Main { get; init; }

        /// <summary>
        /// 要整个都一样才算的，说的是哪一份，见 <see cref="SeenFile.HasToBeWhole"/>：用户核对过的是他看着的那一份，看出换过一次的是识别时的那一份。别的为空。
        /// 之后别的窗口里才看出换过的也记在这里，见 <see cref="SourceDiscovery.KeepDoubt(SavedSource, string)"/>。
        /// </summary>
        public string? Whole { get; init; }

        /// <summary>要入库的这一份是什么时候看的，见 <see cref="SourceDiscovery.FindMoment"/>。入库之前最后一次核对的时候才记。</summary>
        public long Moment { get; init; }

        /// <summary>
        /// 看过之后改了名、移走了或者删掉了，放着它的文件夹改了名的也算。要能证明还在的那一级是那时的文件夹：存储断开时露出来的挂载点里只要有别的东西，看上去也像是只少了它。
        /// </summary>
        /// <param name="path">那时看的位置。记录在同一个文件夹里跟着改过名的，是它现在登记的位置。</param>
        public async Task<bool> IsGoneAsync(string path, StorageProbe storage, CancellationToken ct)
        {
            if (File?.State != PathState.Present || Folders is not { } folders) return false;
            try { return (await storage.ReadAsync(path, IsGone, ct, patient: true)).Value; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }

            bool IsGone()
            {
                var (folder, root) = folders.SkipWhile(folder => SourcePresence.Probe(folder.Path) == PathState.Missing).FirstOrDefault();
                return folder != null && ReadFolder(folder) == root && !SourcePresence.IsExact(path) && ReadFolder(folder) == root;
            }
        }
    }

    /// <summary>
    /// 看一眼要识别的位置。断开的网络盘可能一直没有答复，所以有时限：不能卡住界面，也不能让后面的项目轮不到。
    /// </summary>
    /// <param name="filter">按设置里的过滤规则检查。</param>
    /// <param name="mustExist">要不要读得到文件。用户更新已入库作品的资料时，存储没接上也可以继续。</param>
    /// <param name="listsNames">也看同一个文件夹里有些什么。标识证明得了、又只有一个名字的用不着，不列。</param>
    private async Task<Look> LookAsync(string path, bool filter, bool mustExist, CancellationToken ct = default, bool listsNames = false)
    {
        var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path));
        var (answered, look) = await _storage.ReadAsync(path, () =>
        {
            var folders = ReadFolders(parent);
            var file = _storage.Inspect(path);
            if (mustExist && file.State != PathState.Present)
            {
                // 上一级目录读得到、里面也还有别的内容，才是真的不在了或者空了。否则多半是存储没有接上，除非监控一直看着那个目录，知道它没有断开过。
                var isConnected = SourcePresence.CanInspectParent(path) || _monitorService.IsIntact(parent);
                if (isConnected && file.State == PathState.Missing) return new Look(NotFound);
                if (isConnected && file.IsFolder && SourcePresence.IsEmpty(path)) return new Look("文件夹里是空的");
                return new Look("这个位置暂时读不到", IsOutage: true);
            }
            if (filter && !IsValidMediaSource(path)) return new Look("文件名不合法或已被过滤");
            return new Look(null, File: file, Folders: folders is [var (_, nearest), ..] && ReadFolder(parent) == nearest ? folders : null, HasOneName: FileIdentity.HasOneName(path), IsFirm: _storage.IsFirm(path, file.Identity));
        }, ct, patient: true);
        if (!answered) return new Look(StorageProbe.NoAnswer, IsOutage: true);
        // 分开列：文件特别多的时候很慢，列不出来也照样识别
        return listsNames && look is { File: not null } and not { HasOneName: true, IsFirm: true } && parent != null ? look with { Beside = await _storage.ListNamesAsync(parent, ct, path) } : look!;
    }

    private static WatchRoot? ReadFolder(string? folder) => folder != null && WatchRoot.Read(folder) is { } root && root != default ? root : null;

    /// <summary>放着它的文件夹，从最近的一级往上，只看在同一块存储上的：外面的那一块说明不了它，存储断开时，挂载点自己可能也跟着没有了。</summary>
    private static (string Path, WatchRoot Root)[] ReadFolders(string? parent)
    {
        var folders = new List<(string Path, WatchRoot Root)>();
        for (var folder = parent; ReadFolder(folder) is { } root && (folders.Count == 0 || root.IsOnSameStorage(folders[0].Root)); folder = Path.GetDirectoryName(folder)) folders.Add((folder!, root));
        return [.. folders];
    }

    /// <summary>
    /// 读出来源现在的内容，更正登记的类型，并记下看到的是哪个文件。文件夹要列出里面的全部文件，查询站点之前就读好，
    /// 之后不再访问磁盘：站点可能很久才有答复，存储多半就在这段时间里断开。
    /// </summary>
    /// <param name="asked">用户点的时候看到的。现在读不了内容、取不到样本的，那时、以前登记的时候取过的还留着，不然换上来的一样长的另一个，读得了之后也看不出来了。</param>
    /// <returns>存储没有答复时为空。</returns>
    /// <exception cref="HiddenPartException">里面有一部分没有接上、没有权限读取，看到的只是剩下的。</exception>
    private async Task<MediaSource?> DescribeAsync(MediaSource source, Look look, bool takesPrint, CancellationToken ct, string? asked = null)
    {
        var (answered, found) = await _storage.DescribeAsync(source.FullPath, ct, takesPrint);
        if (answered && found!.Content is { IsPartial: true })
        {
            // 列到一半出错。存储断开的等恢复了再试，不能把看到的一部分当成全部。只是里面个别位置有问题的，用读得到的部分。
            if ((await LookAsync(source.FullPath, filter: false, mustExist: true, ct)).Obstacle != null) return null;
            (answered, found) = await _storage.DescribeAsync(source.FullPath, ct, takesPrint);
        }
        var recorded = source.InDatabase ? null : source.FileKey;
        if (!answered || !await _storage.EnsureVisibleAsync(asked, source.FullPath, isStrict: true, ct) || !await _storage.EnsureVisibleAsync(recorded, source.FullPath, isStrict: false, ct)) return null;
        if (found!.Content is { IsPartial: false } content) foreach (var seen in new[] { asked, recorded }) SeenFile.EnsureVisible(seen, content, isAnew: true);
        if (source.Id == 0)
        {
            (found.Revision, found.FileKey) = (source.Revision, SeenFile.KeepSample(found.FileKey, asked));
            return found;
        }
        source.Content = found.Content;
        if (source.InDatabase) return source;
        // 磁盘上读得到时才更正。
        if (look.File is { State: PathState.Present } file && file.IsFolder == found.IsFolder) source.CorrectType(found);
        source.FileKey = SeenFile.KeepSample(found.FileKey, asked, source.FileKey) ?? source.FileKey;
        return source;
    }

    /// <summary>见 <see cref="SourceService.RefreshSeenAsync"/>。</summary>
    internal Task RefreshSeenAsync(string path, CancellationToken ct) => _sourceService.RefreshSeenAsync(path, ct);

    /// <returns>不能扫描这个文件夹的原因，可以时为空。</returns>
    internal async Task<string?> FindFolderObstacleAsync(string folder, CancellationToken ct = default)
    {
        var startedAt = Stopwatch.GetTimestamp();
        var (answered, exists) = await _storage.ReadAsync(folder, () => Directory.Exists(folder), ct, patient: true);
        if (exists) return null;
        Log.Information("看不到要扫描的文件夹: {Folder}，存储{Answer}，等了 {Elapsed:0} 毫秒", folder, answered ? "说没有它" : "没有答复", Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds);
        return answered ? "找不到这个文件夹" : StorageProbe.NoAnswer;
    }

    /// <summary>只识别，不写媒体库。后台和交互预览共用同一次站点查询。</summary>
    public Task<IdentificationOutcome> IdentifyAsync(string path, IdentificationOptions? options = null,
        IProgressReporter? reporter = null, CancellationToken cancellationToken = default) =>
        IdentifyAsync(path, options, reporter, cancellationToken, null);

    /// <param name="keepImported">后台任务没有用户确认，不会改写已入库的记录，因此也不为它查询站点。</param>
    /// <param name="skipKnownUnmatched">例行扫描遇到此前没有匹配结果的来源时不再联网重查。</param>
    /// <param name="baseline">后台任务提交时来源的版本。它已被移除、同一路径登记成了另一条，或者识别结果已经换过时不再识别。</param>
    /// <param name="mustExist">见 <see cref="LookAsync"/>。</param>
    /// <param name="skipRenamed">识别期间改了名、移走了就不用结果了。没有谁会来识别新的名字时返回 <see cref="IdentificationOutcome.Renamed"/>。用户自己点的，找不到新的名字时结果照样留下。</param>
    /// <param name="requestedAt">见 <see cref="SingleSourceIdentificationTask.RequestedAt"/>。</param>
    /// <param name="trail">请求的时候已经看过的，见 <see cref="SingleSourceIdentificationTask.Trail"/>。没有时从现在算起。</param>
    internal async Task<IdentificationOutcome> IdentifyAsync(string path, IdentificationOptions? options,
        IProgressReporter? reporter, CancellationToken cancellationToken, int? expectedUnidentifiedId,
        MediaSource? expectedSource = null, bool preservePending = false, bool keepImported = false,
        bool skipKnownUnmatched = false, SourceBaseline? baseline = null, bool mustExist = false, bool skipRenamed = false, long? requestedAt = null, Trail? trail = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(path)) return new IdentificationOutcome.Unavailable("文件名不合法或已被过滤。");

        path = Path.GetFullPath(path);
        // 用户点的是那时的那一个，要先找到它。排队的时候它改了名、这里换成了别的话，登记的那一条可能已经跟着它走了，也可能归了换上来的这一个，看记录看不出来
        var (look, lookedAt, isStill, isReplaced) = (default(Look), 0L, false, false);
        var asked = trail?.Asked is { } seeing ? await seeing.WaitAsync(cancellationToken) : null;
        if (asked != null)
        {
            await LookNowAsync();
            (isStill, isReplaced, var conclusion) = await FollowAsync(path, look!, asked with { Trail = trail! }, baseline?.SourceId ?? 0, options, cancellationToken);
            // 原来的候选还留着：没有识别成的，之后入库用的还是它
            if (isReplaced && look!.File is { State: PathState.Present } && conclusion is not IdentificationOutcome.Renamed) await DistrustAsync(new() { FullPath = path, FileKey = asked.FileKey }, await _storage.SeeClearlyAsync(path, cancellationToken), lookedAt);
            if (conclusion != null) return conclusion;
        }
        // 先看库里的记录。已经有结论的不用访问磁盘，重扫大库时快得多，网络盘断开时也不受影响。
        MediaSource source;
        MediaBase? pending;
        try
        {
            (source, pending) = await _sourceService.ReadForIdentificationAsync(path, cancellationToken);
        }
        catch (MediaConflictException ex)
        {
            return new IdentificationOutcome.Unavailable(ex.Message);
        }
        if (source.Revision?.IsConsistent(source) != true)
            return new IdentificationOutcome.Unavailable("来源和正式记录状态不一致，请核对。");
        if (expectedSource != null && (source.Id != expectedSource.Id ||
            source.Identified != expectedSource.Identified || source.InDatabase != expectedSource.InDatabase ||
            expectedSource.Revision != null && source.Revision != expectedSource.Revision))
            return new IdentificationOutcome.Unavailable("来源或待入库结果已变更，请刷新后重试。");

        if (baseline != null && await _sourceService.IsGoneAsync(baseline, source, cancellationToken)) return new IdentificationOutcome.Unavailable(SourceGone);

        // 只识别待识别列表里那一条的任务有这个前置条件。读取后到写入前的变化由同一快照保护。后台自己重试的，已经有了结果就照常保留，不算失败。
        if (expectedUnidentifiedId is int id && (source.Id != id || source.Identified && !preservePending))
            return new IdentificationOutcome.Unavailable("排队期间来源已移除或已处理，请刷新后核对。");

        // 目录选项可能继承自动入库或强制刷新。只有显式操作才能替换或消费待确认版本。
        if (preservePending && pending != null)
            return new IdentificationOutcome.Pending(pending);

        var refresh = options?.SkipCache == true ||
            options?.Strategy is IdentificationStrategy.ForceRefresh or IdentificationStrategy.Manual;
        if ((keepImported || !refresh) && source.MediaBase is { } media)
            return new IdentificationOutcome.Existing(media.Id, media.Title, media.GetType().Name);
        // 排队或等待重试期间用户改选、丢弃或另外得到了结果，以现在的为准。读取后到写入前的变化由同一快照保护。
        // 后台自动识别出来的不算，用户点的时候选了哪个站点、哪个编号，后台不知道。
        var isNewer = baseline != null && source.Revision!.Pending != baseline.Pending;
        if (baseline != null && (isNewer && !_discovery.IsAutomatic(source.Revision!.Pending) || await _sourceService.IsDismissedAsync(baseline, path, cancellationToken))) return new IdentificationOutcome.Unavailable(ResultChanged);
        if (isNewer && isReplaced) return new IdentificationOutcome.Unavailable(Replaced); // 后台给换上来的这一个识别出来的
        // 到这里状态已核对一致：有记录、没有正式媒体也没有待确认结果，就是此前未匹配的来源。
        // 上次是站点没能答复的不算，还不知道有没有匹配，每次扫描都再试。
        var isKnownUnmatched = source is { Id: > 0, MediaBase: null, SiteFailures: null } && pending == null;
        if (skipKnownUnmatched && !refresh && isKnownUnmatched) return new IdentificationOutcome.KnownUnmatched(source.FullPath, source.Id);

        if (!preservePending) _discovery.RecordRequest(path);
        var hadResult = pending != null || source.MediaBase != null;
        if (look == null) await LookNowAsync();
        trail = trail?.To(path) ?? new(path, look!.Beside, baseline?.Moment ?? lookedAt);
        var isThere = look!.File is { State: PathState.Present };
        // 后台识别的时候，这里暂时放着的是另一个。登记的时候里面有什么，那一条上记着的最全
        if (isNewer && isThere && _discovery.FindSight(source.Id) is { } its && await IsStillAsync(path, its with { FileKey = SeenFile.Trust(source.FileKey) ?? its.FileKey }, cancellationToken) == false)
        {
            await DistrustAsync(source, await _storage.SeeClearlyAsync(path, cancellationToken), lookedAt);
            return new IdentificationOutcome.Unavailable(ResultChanged);
        }
        if (look is { Obstacle: { } obstacle, IsOutage: false }) return new IdentificationOutcome.Unavailable($"没有识别：{obstacle}。");
        var (described, unread) = (default(MediaSource), new IdentificationOutcome.SitesFailed(path, source.Id, [SiteFailure.Storage]) { HadResult = hadResult });
        // 后台的不取内容的样本：扫描一遍有几千部，挂载的云盘上每一部都要多花好几秒。旁边有用户刚刚点过的除外
        try { described = look.IsOutage ? null : await DescribeAsync(source, look, takesPrint: !preservePending || _discovery.IsRequestedBeside(path), cancellationToken, isStill ? asked!.FileKey : null); } // 已经看出换成了另一个的，识别的是现在的这一个，不能照点的时候的记
        catch (HiddenPartException ex) { unread = unread with { Failures = [new(ex.Name, ex.IsDenied ? SiteProblem.Denied : SiteProblem.Storage)] }; }
        // 只是更新已入库作品的资料时用不到文件，其余的等存储恢复后再试，和站点没有答复一样处理。
        if (described == null && source.MediaBase == null) return await SkipRenamedAsync(unread);
        // 看的时候又换掉了，刚才核对的不是这一个，再来一次。标识证明不了的样本、文件夹里面的和点的时候的不一样，要再核对一遍：也可能只是又写进来了一些
        if (asked != null && described is { Content: { IsPartial: false, MainFiles.Count: > 0 } } && (FileIdentity.IsSurelyAnother(look.File?.Identity, SeenFile.ReadIdentity(described.FileKey)) ||
            isStill && asked.FileKey != described.FileKey && await IsStillAsync(path, asked, cancellationToken) == false))
            return new IdentificationOutcome.Renamed(path, new IdentificationOutcome.Unavailable(Replaced));
        if (described != null) _discovery.RecordLook(path, lookedAt);
        source = described ?? source;
        source.Sight = new(trail, look, described?.FileKey, lookedAt);
        // 存储刚刚断开，现在读不到的，以用户点的时候看到的为准。保存的时候再看就晚了，那时在这里的可能是另一个
        if (!isThere && asked is { FileKey: not null }) (source.FileKey, source.Sight) = (asked.FileKey, asked with { Trail = trail, Moment = lookedAt });
        // 登记过只有大小写不一样的，趁现在看好是不是同一个。问完站点再看，存储可能已经断开了，看不出来，结果就留不下来
        if (source.Id == 0)
            try { source.Distinct = await _sourceService.EnsureNotKnownAsync(path, cancellationToken); }
            catch (MediaConflictException ex) { return ex.IsKnown ? new IdentificationOutcome.Skipped(AlreadyKnown) : await SkipRenamedAsync(unread); }

        // 类别决定问哪些站点，用户可能刚刚改过。没能读全里面的，不知道变过没有
        var query = source.Content is { IsPartial: false } content ? $"{source.PossibleTopCategory}|{content.Size}|{string.Join('|', content.MainFiles.Select(file => $"{file.Path}:{file.Stamp}"))}|{options?.DescribeQuery()}" : null;
        if (isKnownUnmatched && requestedAt is { } moment && query != null && _discovery.IsAskedSince(path, query, moment)) return new IdentificationOutcome.KnownUnmatched(source.FullPath, source.Id);

        if (IdentificationDiagnosticsContext.Current is { } diagnostics) diagnostics.PossibleTopCategory = source.PossibleTopCategory.ToString();
        if (reporter != null) await reporter.InfoAsync("正在查询网站数据...", 50, path);
        var outcome = await _websiteService.IdentifyAsync(source, options, reporter, cancellationToken);
        var result = await SkipRenamedAsync(outcome with { HadResult = hadResult, Found = source });
        if (result.HasLeft) await DistrustAsync(source, await _storage.SeeClearlyAsync(path, cancellationToken), _discovery.Tick()); // 这个位置上现在的不是它。没有匹配上的，原来的候选也还留着
        // 没有用上的不算问过
        if (result is IdentificationOutcome.NoMatch && query != null) _discovery.RecordAsked(path, query);
        return result;

        async Task LookNowAsync() => (lookedAt, look) = (_discovery.Tick(), await LookAsync(path, options?.Strategy != IdentificationStrategy.Manual, mustExist, cancellationToken, listsNames: trail == null));

        // 列里面的文件、问站点的时候改了名的，按新的名字识别。还按原来的名字登记的话，同一个文件就有两条，之后再改名分不清该跟哪一条。
        // 登记过的也不用：记录跟着改了名的，没有匹配上时会按新的名字再识别一次。没有跟着的，登记的是原来叫这个名字的另一个
        async Task<IdentificationOutcome> SkipRenamedAsync(IdentificationOutcome found)
        {
            if (!skipRenamed || found is not (IdentificationOutcome.Matched or IdentificationOutcome.NoMatch or IdentificationOutcome.SitesFailed)) return found;
            // 改走了又改了回来的，记录还在中间的那个名字上，正等着跟回来，这时再登记就成了两条。没有记录可跟的，那一边会再来识别
            if (source.Id == 0 && (await _sourceService.FindBeingRenamedAsync([path], cancellationToken)).Count > 0) return new IdentificationOutcome.Skipped(BeingRenamed);
            var sight = source.Sight ?? new(trail, look, FileKey: null, lookedAt);
            var isGone = await look.IsGoneAsync(path, _storage, cancellationToken);
            if (!isGone && !await IsReplacedAsync(path, sight, cancellationToken)) return found;
            // 后台发现的，监视着的话，新的名字收到通知之后自己会来。只扫描一次的、在监视文件夹更里面的，没有谁会来
            if (preservePending && IsListening(path)) return isGone ? NotRegistered(path) : new IdentificationOutcome.Renamed(path, found);
            var (name, isTaken, _) = await FindNewNameAsync(path, source.Id, sight, found is IdentificationOutcome.Matched, cancellationToken);
            if (isTaken) return found with { HasLeft = true };
            if (name != null) return new IdentificationOutcome.Renamed(name, found);
            // 挪到了别处，用户在那里移除、丢弃过的不留
            if (isGone && _discovery.FindDismissedElsewhere(sight, source.Id, isGone) != null) return new IdentificationOutcome.Unavailable(SourceGone);
            // 用户自己点的，结果照样留下：可能只是暂时移走了。换上了另一个的不能自动入库，请他核对。后台的重新识别换上来的这一个，刚刚找的时候才放进来的也是
            if (!preservePending) return isGone ? found : found with { HasLeft = true };
            return isGone && await look.IsGoneAsync(path, _storage, cancellationToken) ? NotRegistered(path) : new IdentificationOutcome.Renamed(path, found);
        }
    }

    /// <summary>用户点的那一个，轮到的时候还在不在原来的位置上，不在了的去找它，见 <see cref="Trail.Asked"/>。</summary>
    /// <param name="look">这个位置现在是什么。</param>
    /// <param name="asked">点的时候看到的。</param>
    /// <param name="id">那时登记的是哪一条，没有登记过的为 0。</param>
    /// <returns>
    /// Conclusion 不为空的到此为止：改了名，或者不能识别。IsStill 是核对过，这里的还是它。IsReplaced 是找不到它，这里现在的多半是另一个，也可能是改标签的软件重新存过。
    /// 两样都不是的，是存储读不到，或者重新存过、原来的留作了备份。
    /// </returns>
    private async Task<(bool IsStill, bool IsReplaced, IdentificationOutcome? Conclusion)> FollowAsync(string path, Look look, Sight asked, int id, IdentificationOptions? options, CancellationToken ct)
    {
        var (isThere, place) = (look.File is { State: PathState.Present }, id > 0 ? await _sourceService.FindPathAsync(id, ct) : null);
        if (id > 0 && place == null && _discovery.IsDismissed(id, asked.Trail.Since)) return Stop(SourceGone);
        if (look.IsOutage) return default;
        // 现在读不了内容、说不清的，后台这期间看过这里的话，看那时记下的
        var isStill = isThere ? await IsStillAsync(path, asked, ct) : false;
        if (isStill == null && SeenFile.IsReplacedBy(asked.FileKey, await _sourceService.FindSeenSinceAsync(path, asked.Moment, ct))) isStill = false;
        // 它还在这里，登记的那一条却不在：跟着改过名，它又改了回来，或者和另一条并到了一起
        if (isStill != false) return (true, false, id == 0 || place == path ? null : Follow(path));
        // 登记过的记录可能已经跟着它走了，也可能跟到了别的文件夹里
        if (place != null && place != path && await IsAtAsync(place)) return (false, true, Follow(place));
        var isInside = isThere && FileIdentity.IsSurelySame(asked.Look.File?.Identity, look.File!.Identity); // 文件夹还是那一个，换的是里面的
        var (name, isTaken, _) = isInside ? default : await FindNewNameAsync(path, id, asked, hasResult: true, ct, isReplaced: true);
        if (isTaken) return Stop($"没有识别：排队的时候它改名为“{Path.GetFileName(name)}”，那里登记的是另一个文件，请先核对那一条。");
        if (name != null) return name == path ? default : (false, true, Follow(name));
        // 用户说的是哪一部的，不能用在换上来的这一个上。没有说的，识别现在的这一个。这里也没有了的不识别，之后又放进来的可能是另一个
        if (isThere) return options?.IsForOneWork == true ? Stop(Replaced) : (false, true, null);
        return await asked.Look.IsGoneAsync(path, _storage, ct) ? Stop($"没有识别：{NotFound}。") : (false, true, null);

        async Task<bool> IsAtAsync(string place) => (await _storage.ReadAsync(place, () => _storage.Inspect(place).State, ct, patient: true)).Value == PathState.Present && await IsStillAsync(place, asked, ct) != false;

        IdentificationOutcome Follow(string name) => new IdentificationOutcome.Renamed(name, new IdentificationOutcome.Unavailable(SourceGone) { Found = new MediaSource { FullPath = path, Sight = asked } });

        static (bool, bool, IdentificationOutcome?) Stop(string reason) => (false, true, new IdentificationOutcome.Unavailable(reason));
    }

    /// <summary>见 <see cref="Sight.IsStillAt"/>。没有答复、读不到的也是说不清。</summary>
    private async Task<bool?> IsStillAsync(string path, Sight sight, CancellationToken ct)
    {
        try
        {
            return (await _storage.ListAsync(path, () =>
            {
                _storage.EnsureVisible(sight.FileKey, path, isStrict: true); // 里面有的没有接上，剩下的当然和那时不一样
                return sight.IsStillAt(path, _storage.Identify(path), _storage.Inspect);
            }, ct)).Value;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>见 <see cref="Sight.IsReplacedAt"/>。没有答复的不算。</summary>
    private async Task<bool> IsReplacedAsync(string path, Sight sight, CancellationToken ct) => (await _storage.ReadAsync(path, () => sight.IsReplacedAt(path, _storage.Inspect(path), _storage.Inspect), ct, patient: true)).Value;

    /// <summary>
    /// 看过之后改成了什么名字：在同一个文件夹里按标识找，标识说不清的看内容。请求的时候就在旁边、和它一样的多半是另一个：硬链接、拷出来的一份。删掉了、移到了别处的找不到，不只一个像它的分不清，都为空。
    /// 现在读不了内容的（下载工具改好名还占着），原来的名字上已经没有了、请求之后才有的又只有这一个，大小和时间都一样的，也当作是它：记着的还是那时取的样本，入库的时候再比。
    /// 又有了的（撤销了改名，改标签的软件写好了放回来）还是原来的名字，从头再识别一次。
    /// </summary>
    /// <param name="id">登记的是哪一条，没有登记过的为 0。</param>
    /// <param name="sight">那时看到的。</param>
    /// <param name="hasResult">识别出了结果。没有结果的，另一个硬链接上已经有了别的结果时让给它，不用分清。</param>
    /// <param name="isReplaced">核对过内容，原来的名字上现在的不是它。没有核对过的见 <see cref="Sight.IsReplacedAt"/>。</param>
    /// <returns>IsTaken 是它现在就在 Name 上，那里登记的却是原来叫这个名字的另一个文件，不能用那一条。IsUnread 是读不了内容，只是多半是它。</returns>
    private async Task<(string? Name, bool IsTaken, bool IsUnread)> FindNewNameAsync(string path, int id, Sight sight, bool hasResult, CancellationToken ct, bool isReplaced = false)
    {
        var (folder, before) = (Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path))!, SeenFile.ReadIdentity(sight.FileKey) ?? sight.Look.File?.Identity);
        if (_storage.IsStuck(path)) return default; // 它单独在一块没有答复的存储上（链接过去的、挂载在这里的），再去看它会等在那里，放着它的文件夹、旁边别的也跟着当作没有答复
        try
        {
            var (entries, isProven) = (await _storage.ListAsync(folder, Find, ct)).Value;
            if (entries is not { Length: > 0 }) return default;
            if (entries is [var only] && (only.Name == path || isProven && !hasResult)) return (only.Name, false, false);
            // 请求之后才有的优先，读不了内容的也算一个，不然早就在旁边的一份拷贝就成了它
            var found = entries.Where(entry => sight.Trail.MayLeadTo(entry.Name)).ToArray();
            var isNew = found.Length > 0;
            if ((isNew ? found : entries) is not [var entry]) return default;
            var now = sight.Trail.Beside == null ? null : await _storage.ListNamesAsync(folder, ct);
            return await _sourceService.FindHolderAsync(entry.Name, id, sight, now, ct) switch
            {
                Holder.Another => (entry.Name, true, entry.IsUnread),
                // 标识证明了、内容也一样的，早就在旁边也行：没有登记过，写到它上面什么也不会丢。后台的没有取样本，只有大小和时间一样，可能是另一首
                Holder.None when entry.IsClear && (isProven || sight.Print != null && !entry.IsUnread || isNew && sight.Trail.AreOthersIn(now)) => (entry.Name, false, entry.IsUnread),
                _ => default
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug(ex, "找不到识别期间改成了什么名字: {Path}", path);
            return default;
        }

        // 标识证明是它的先算，没有的话才是内容一样的，读不了内容的也算，原来的名字上还有的除外。以前有标识、现在读不到的（IsClear 为 false）也分不清
        ((string Name, bool IsClear, bool IsUnread)[] Entries, bool IsProven) Find()
        {
            // 不区分大小写的存储上，改走之后又放进来一个只有大小写不一样的，按原来的写法找到的是它，所以写法变了的要能证明还是它
            var (spelling, hasOther) = (SourcePresence.FindSpelling(path), false);
            if (spelling != null && _storage.Inspect(spelling) is var there)
            {
                hasOther = spelling == path && (isReplaced ? IsAlike(path, there) != true : sight.IsReplacedAt(path, there, _storage.Inspect));
                if (spelling == path ? !hasOther : FileIdentity.IsSurelySame(before, there.Identity)) return ([(spelling, true, false)], true);
            }
            var (same, alike) = (new List<string>(), new List<(string, bool, bool)>());
            foreach (var entry in StorageProbe.Reporting(Directory.EnumerateFileSystemEntries(folder)).Where(entry => (!hasOther || entry != path) && !_storage.IsStuck(entry))) // 已经看出不是它了，标识一样的是在原处改写过
                if (_storage.Inspect(entry) is var now && FileIdentity.IsSurelySame(before, now.Identity)) same.Add(entry);
                else if (IsAlike(entry, now) is var isAlike && (isAlike ?? spelling == null)) alike.Add((entry, now.Identity != null || before == null, isAlike == null));
            (string Name, bool IsClear, bool IsUnread)[] found = same.Count > 0 ? [.. same.Select(entry => (entry, true, false))] : [.. alike];
            // 原来的名字上又有了、它自己成了 A.mp3.bak、A.bak 的，是改标签的软件留的备份，写好的放回了原来的名字上。早就在旁边的（硬链接、拷出来的一份）不是
            // 换成别的媒体扩展名的是用户改了名。换成说不清的名字的，不知道他要的是哪一个，当作没有找到，请他核对。从待入库列表里点的不知道旁边原来有什么，备份是不是早就在也说不清
            var (isMoved, isUnknown) = (same.Count == 1 && sight.Look.HasOneName, sight.Trail.Beside == null);
            if (hasOther && (isMoved || isUnknown ? found : [.. found.Where(entry => sight.Trail.MayLeadTo(entry.Name))]) is [var (backup, _, _)] && IsSetAside(backup))
                return IsBackup(backup) && (isMoved || !isUnknown) ? ([(path, true, false)], true) : ([], false);
            return (found, same.Count > 0);
        }

        // 不再是媒体文件的名字
        bool IsSetAside(string name) => !Directory.Exists(name) && MediaSourceExtensions.GetMediaTopCategory(name) == TopCategory.Unknown &&
            !string.Equals(Path.GetExtension(name), Path.GetExtension(path), StringComparison.OrdinalIgnoreCase);

        bool IsBackup(string name) => Path.GetFileName(name).StartsWith(Path.GetFileName(path), StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Path.GetFileNameWithoutExtension(name), Path.GetFileNameWithoutExtension(path), StringComparison.OrdinalIgnoreCase) && BackupExtensions.Contains(Path.GetExtension(name));

        // 用同一个引擎的游戏，最大的那个文件常常一模一样，所以里面的都要在。没有权限的文件夹（lost+found）不影响找别的。大小和时间都一样、只是读不了样本的为空
        bool? IsAlike(string entry, FoundFile now)
        {
            try { return sight.IsAt(entry, now.Identity, now.IsFolder) ? true : sight.IsUnreadAt(entry, now.Identity, now.IsFolder) ? null : false; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    private async Task<MediaBase> ReadExistingAsync(IdentificationOutcome.Existing existing, bool cacheOnly,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var scope = _serviceScopeFactory.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var media = await services.GetRequiredService<MediaService>().GetMediaAsync(existing.MediaId)
            ?? throw new MediaConflictException("媒体已被删除，请刷新后重试。");
        media.CacheOnly = cacheOnly;
        if (!cacheOnly) await services.GetRequiredService<ImageService>().EnsureMediaImagesAsync(media, ct);
        return media;
    }

    /// <summary>没有结果的来源留在待识别列表，用户才能看到并处理。站点没能答复的另外记下原因。</summary>
    /// <param name="checkedAt">见 <see cref="MediaSource.CheckedAt"/>。</param>
    /// <returns>来源编号。没有登记或更新时为 0。</returns>
    internal Task<int> RememberUnidentifiedAsync(IdentificationOutcome outcome, long checkedAt, CancellationToken ct) => outcome switch
    {
        // 查询之前就有识别结果的，原来的结果留着，不用记进待识别列表。
        IdentificationOutcome.NoMatch { HadResult: true } miss => Task.FromResult(miss.SourceId),
        IdentificationOutcome.SitesFailed { HadResult: true } failed => Task.FromResult(failed.SourceId),
        IdentificationOutcome.NoMatch miss => _sourceService.RememberUnidentifiedAsync(miss.Path, miss.SourceId, null, miss.Found, checkedAt, ct),
        IdentificationOutcome.SitesFailed failed =>
            _sourceService.RememberUnidentifiedAsync(failed.Path, failed.SourceId, failed.Failures, failed.Found, checkedAt, ct),
        _ => Task.FromResult(0)
    };

    private static readonly HashSet<string> BackupExtensions = new([".bak", ".backup", ".old", ".orig", ".original", ".save", ".tmp"], StringComparer.OrdinalIgnoreCase);

    private const string NotFound = "找不到这个文件或文件夹";
    internal const string BeingRenamed = "它可能是登记过的来源改了名，先等原来的记录跟过来，没有另外登记";
    internal const string AlreadyKnown = "它刚刚已经登记过了，只是大小写的写法不一样，没有另外登记";
    internal const string SourceGone = "来源在识别期间已移除或已处理，不再识别。";
    internal const string ResultChanged = "等待期间识别结果已经换过，保留现在的，不再识别。";
    internal const string Replaced = "没有识别：排队的时候这个位置上换过内容，不能确定还是你选的那一个。请核对之后再识别一次。";

    internal Task<SourceBaseline> ReadBaselineAsync(string path, CancellationToken ct) =>
        _sourceService.ReadBaselineAsync(Path.GetFullPath(path), ct);

    /// <summary>提交之后用户移除过它，识别的结果不能再存，见 <see cref="SourceService.IsDismissedAsync"/>。</summary>
    /// <returns>没有移除过，是什么时候看的，见 <see cref="MediaSource.CheckedAt"/>。移除过的为空。</returns>
    internal async Task<long?> CheckDismissedAsync(SourceBaseline baseline, string path, CancellationToken ct)
    {
        var now = _discovery.Now;
        return await _sourceService.IsDismissedAsync(baseline, path, ct) ? null : now;
    }

    public async Task<IdentificationPreview> IdentifyForPreviewAsync(string path, IdentificationOptions? options,
        IProgressReporter? progressReporter = null, CancellationToken cancellationToken = default,
        MediaSource? expectedSource = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var moment = _discovery.Now;
        if (progressReporter != null) await progressReporter.StartAsync($"识别媒体: {Path.GetFileName(path)}", 1);
        (path, var waiting) = await LocateAsync(path, cancellationToken);
        var outcome = waiting != null ? new IdentificationOutcome.Unavailable($"没有识别：{waiting}。")
            : await IdentifyAsync(path, options, progressReporter, cancellationToken, null, expectedSource);
        cancellationToken.ThrowIfCancellationRequested();
        switch (outcome)
        {
            case IdentificationOutcome.Existing existing:
                var media = await ReadExistingAsync(existing, options?.Strategy == IdentificationStrategy.CacheOnly, cancellationToken);
                if (progressReporter != null) await progressReporter.CompleteAsync($"已入库: {existing.Title}", 1, 0);
                return new IdentificationPreview(outcome, media);
            case IdentificationOutcome.Matched matched:
                if (progressReporter != null) await progressReporter.CompleteAsync($"识别成功: {matched.Draft.Preview.Title}", 1, 0);
                return new IdentificationPreview(outcome);
        }
        if (options?.Strategy != IdentificationStrategy.Manual)
        {
            try
            {
                if (await RememberUnidentifiedAsync(outcome, moment, cancellationToken) is not 0 and var remembered && outcome.Found is { } found)
                    await SettleForUserAsync(new(SavedSource.Unidentified(found, remembered), Removal: null, IsDiscovery: false, HasResult: outcome.HadResult, IsNew: found.Id == 0, MustStay: HasUsersResult(found), moment));
            }
            catch (MediaConflictException ex) { outcome = new IdentificationOutcome.Unavailable(ex.Message); }
        }
        if (progressReporter != null) await progressReporter.FailAsync(outcome.FailureReason!);
        return new IdentificationPreview(outcome);
    }

    /// <summary>
    /// 用户确认入库。原来没有登记过的，存好之后再看一眼，见 <see cref="SettleAsync"/>。正要写进去的那一下换成了另一个的都看，跟不过去的退回成候选，请他核对。
    /// 没能退回去的，再点一次接着退，不能说成已经入了库。原来的放了回来的除外。
    /// </summary>
    public Task<int> CommitAsync(MediaDraft draft, CancellationToken cancellationToken = default) => CommitAsync(draft, isAgain: false, cancellationToken);

    /// <param name="isAgain">已经自己又试过一次了。</param>
    private async Task<int> CommitAsync(MediaDraft draft, bool isAgain, CancellationToken cancellationToken)
    {
        if (draft.Committed is { } last)
        {
            var place = await _sourceService.FindPathAsync(last.Source.Id, cancellationToken);
            if (place == null || await _mediaService.GetMediaIdByFullPathAsync(place) != last.MediaId) draft.Committed = null; // 用户已经把这部作品移除了
            // 库里原来的那一部已经回到了原来的位置上的，说的不是这里的，接着退：这里的候选还要重新登记
            // 这期间别的窗口里看出换过的是照原来的名字记的，监视可能又把它对到了新的名字上
            else if (last.IsSettled || place != last.Moved?.From.FullPath && await IsItsOwnAsync(_discovery.KeepDoubt(last, last.Source.FullPath), place, cancellationToken) == true) return await KeepAsync(last);
        }
        if (draft.Committed == null)
        {
            var isNew = draft.Source.Id == 0;
            (draft.Removal, draft.Moved) = (null, null); // 以前就入了库的，再点一次不会又写一遍，不能动它
            var id = await ImportAsync(draft, cancellationToken);
            var saved = new SavedSource(draft.Source, draft.Removal, IsDiscovery: false, HasResult: true, isNew, MustStay: true, draft.Source.Sight?.Moment ?? long.MaxValue) { IsUsers = true, Draft = draft, Moved = draft.Moved };
            if (!saved.IsReplaced)
            {
                if (isNew) await SettleForUserAsync(saved);
                return id;
            }
            draft.Committed = saved;
        }
        // 要等有了结论，才说得清入没入库。跟着原来的那一个去了新名字的留在库里
        var own = draft.Committed = draft.Committed with { Draft = draft };
        var (_, instead) = await SettleAsync(own, CancellationToken.None);
        if (instead is { FailureReason: { } reason })
        {
            if (instead.IsTakenBack) draft.Committed = null; // 已经不在库里了，没有什么要接着退的
            throw new MediaConflictException(reason);
        }
        if (instead is not IdentificationOutcome.Pending) return await KeepAsync(own);
        draft.Committed = null;
        // 只是那一下读不了内容，或者换掉之后又放了回来，退回来之后看还是它：再入一次就行。读不了的不请用户核对，他看着的是哪一个以后认不出来
        var path = draft.Source.FullPath;
        var seen = own.IsUnread && _storage.IsStuck(path) ? null : await _storage.SeeClearlyAsync(path, cancellationToken); // 一直没有答复的不用再等一遍
        var isBack = seen == null ? null : await IsItsOwnAsync(own, path, cancellationToken);
        if (isBack == true && !isAgain) return await CommitAsync(draft, isAgain: true, cancellationToken);
        if (isBack != false) throw new MediaConflictException(await _storage.IsMissingAsync(path, cancellationToken) ? MediaService.NotFound
            : "入库的时候内容读不到了，看不出有没有换成另一个，没有入库。请检查它所在的存储有没有接上、是不是别的程序正占着，再试一次。");
        const string notice = "入库的时候，这个位置上换成了另一个，没有入库。请核对还是不是这部作品。";
        draft.ReportReplaced(notice, seen);
        await DistrustAsync(draft.Source, seen, _discovery.Tick()); // 写进去之后读不到、退回来了才看出来的，候选上还没有记
        throw new MediaConflictException(notice) { IsFileReplaced = true, FoundFile = seen };

        // 留在库里的是第一次提交的，之后又提交的可能改过。说明过一次的再点几次也一样。已经有了结论，那里再换成什么都是入了库以后的事，不用再退
        async Task<int> KeepAsync(SavedSource saved)
        {
            draft.Committed = saved with { IsSettled = true };
            await EnsureSavedAsync(draft, saved.MediaId!.Value);
            if (draft.Preview.Id == 0) draft.Accept(saved.Source, saved.MediaId.Value); // 表单每提交一次都是新的一份
            return draft.Preview.Id;
        }
    }

    /// <summary>
    /// 看出这个位置上换过，没有入库，或者没有识别：不能只有这一个窗口知道，候选上也记下，以后都照着核对，见 <see cref="SeenFile.Distrust"/>。
    /// 别的程序正占着库、没能写进去的，这次运行里照样记得，原因也照样告诉用户。
    /// </summary>
    /// <param name="refused">说的是哪个文件。</param>
    /// <param name="found">那时在这里的是什么，没有看清的为空。</param>
    /// <param name="moment">什么时候看出来的。</param>
    private async Task DistrustAsync(MediaSource refused, string? found, long moment)
    {
        _discovery.RecordReplaced(refused, found, moment);
        try
        {
            await using var scope = _serviceScopeFactory.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<PendingIdentificationService>().DistrustAsync(refused, found);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Log.Warning(ex, "看出这里换过，没能记到候选上: {Path}", refused.FullPath); }
    }

    private async Task EnsureSavedAsync(MediaDraft draft, int mediaId) => draft.EnsureSaved(draft.HasChanged ? await _mediaService.GetSimpleMediaAsync(mediaId) : null);

    /// <summary>入库的时候换成过另一个的，现在在这里的就是入了库的那一个：原来的放了回来，或者记录已经跟着它走了。照 <see cref="SavedSource.Seen"/> 认。看完的时候别的窗口里看出换过的，整个再比一遍。</summary>
    /// <param name="place">登记在哪里。</param>
    /// <returns>现在读不到、看不出来的为空。</returns>
    private async Task<bool?> IsItsOwnAsync(SavedSource own, string place, CancellationToken ct)
    {
        try
        {
            var source = own.MoveTo(place).Source;
            while (true)
            {
                var seen = own.Seen;
                var (answered, isIt) = await _storage.ListAsync(place, () =>
                {
                    if (_storage.Inspect(place) is not { State: PathState.Present } now || now.IsFolder != source.IsFolder) return false;
                    _storage.EnsureIdentified(own.Replaced?.Main, now, place, seen);
                    return !_storage.IsReplaced(seen, own.Moved?.Former, source, now.Identity);
                }, ct);
                if (!answered) return null;
                own = _discovery.KeepDoubt(own, place);
                if (!isIt || own.Seen == seen) return isIt;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// 用户点的识别，写的时候后台已经看过这里，光看记下的又分不出还是不是同一个文件的，到磁盘上核对了再写：正在往里拷的，写长了、又放进来了别的还是它，真正换过的不写。
    /// 现在读不了内容、看不出来的，取过样本的照样写，不能因为别的程序正占着就丢了用户的结果：记着的还是那时的样本，入库的时候再比。后台看到的那一个已经说明了换过的除外。
    /// 点的时候就没能取到样本的，以后也比不出来，那里还没有候选可以丢的才写。
    /// 换掉后台识别出来的候选之前，那个候选说的也要是它：可能暂时放进来过另一个，后台识别的是那一个。
    /// 等着写的时候改了名、登记的那一条已经跟着走了的，写到它现在的名字上。
    /// </summary>
    private async Task<int> WriteAsync(MediaDraft draft, Func<Task<int>> write, CancellationToken ct)
    {
        for (var tries = 1; ; tries++)
            try { return await write(); }
            catch (MediaConflictException ex) when (tries < 5 && draft.Source is { CheckedAt: not null, Sight: not null })
            {
                var (source, sight) = (draft.Source, draft.Source.Sight!);
                if (source.Id > 0 && await _sourceService.FindPlaceAsync(source.Id, ct) is ({ } place, var recorded) && place != source.FullPath) draft.MoveTo(place, recorded);
                else if (ex.Unconfirmed == null) throw;
                else if (!(await IsStillAsync(source.FullPath, sight, ct) ?? (sight.Print is { Length: > 0 } || sight.Print == "" && !ex.HasCandidate) && !SeenFile.IsReplacedBy(sight.FileKey, ex.Unconfirmed)) ||
                    ex.Candidate is { } its && await IsStillAsync(source.FullPath, its, ct) == false)
                {
                    await DistrustAsync(source, await _storage.SeeClearlyAsync(source.FullPath, ct), _discovery.Tick()); // 这一次的，或者留着的候选，说的不是现在在这里的
                    throw;
                }
                else draft.Confirm(ex.Unconfirmed);
            }
    }

    internal Task<int> ImportAsync(MediaDraft draft, CancellationToken cancellationToken) => WriteAsync(draft, () => ImportOnceAsync(draft, cancellationToken), cancellationToken);

    /// <summary>在独立写事务中提交，成功后才把稳定 ID 和当前来源返回给界面。</summary>
    private async Task<int> ImportOnceAsync(MediaDraft draft, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (draft.Preview.Id > 0 && draft.Source.InDatabase)
        {
            var existing = await _mediaService.GetMediaIdByFullPathAsync(draft.Source.FullPath);
            if (existing != draft.Preview.Id) throw new MediaConflictException("来源已变更，请刷新后重试。");
            await EnsureSavedAsync(draft, existing.Value);
            return existing.Value;
        }
        await using var scope = _serviceScopeFactory.CreateAsyncScope();
        var writer = scope.ServiceProvider.GetRequiredService<MediaService>();
        MediaBase? saved;
        try
        {
            (saved, draft.Moved, draft.Removal) = await writer.ImportAsync(draft.PrepareImport(), draft.Origin, draft.IsSeparateFrom, draft.AcceptedFile, cancellationToken);
        }
        catch (MediaConflictException ex) when (ex.Existing is { } existing)
        {
            draft.ReportConflict(existing.MediaId);
            throw;
        }
        catch (MediaConflictException ex) when (ex.IsFileReplaced || ex.IsAnother)
        {
            if (ex.IsFileReplaced) draft.ReportReplaced(ex.Message, ex.FoundFile);
            if (ex.IsAnother) await DistrustAsync(draft.Source, ex.FoundFile, _discovery.Tick());
            throw;
        }
        if (saved?.Source == null) throw new InvalidOperationException("媒体写入失败");
        if (draft.Moved is { } moved) draft.AcceptMoved(saved, moved.From.FullPath);
        else draft.Accept(saved.Source, saved.Id);
        draft.RecordSaved();
        if ((draft.Removal?.Replaced ?? draft.Moved?.Replaced) is { } look) draft.LookFor(look, _discovery.Now);
        return saved.Id;
    }

    public async Task<int> SavePendingAsync(MediaDraft draft, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // 没有记过的，以现在的文件为准。
        if (draft.Source is { FileKey: null } unseen) draft.Remember(await _storage.SeeAsync(unseen.FullPath, cancellationToken));
        return await WriteAsync(draft, async () =>
        {
            await using var scope = _serviceScopeFactory.CreateAsyncScope();
            var pending = scope.ServiceProvider.GetRequiredService<PendingIdentificationService>();
            var saved = await pending.SaveCandidateAsync(draft, cancellationToken);
            draft.Accept(saved, saved.Revision?.MediaId ?? 0);
            return saved.Id;
        }, cancellationToken);
    }

    /// <summary>
    /// 用户明确要求按路径移除库记录时调用。监控事件不能证明用户要删除记录。
    /// </summary>
    /// <param name="path"> 文件路径 </param>
    /// <param name="cancellationToken"> 取消令牌 </param>
    /// <returns></returns>
    public async Task RemoveMediaByPath(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var tempSource = MediaSourceFactory.Create(path);
        var realSource = await _sourceService.FindMediaSourceAsync(tempSource);

        if (realSource == null) return; // 数据库中无此路径记录

        if (realSource.MediaBase != null)
        {
            // 有关联 Media：删除 Media（数据库级联删除 MediaSource）
            await _mediaService.RemoveMediaAsync(realSource.MediaBase.Id);
            Log.Information("文件删除：已移除媒体及其源记录 {Path}", path);
        }
        else
        {
            // 孤立 MediaSource（源存在但无 Media）：直接删除源记录
            await _sourceService.RemoveMediaSourceAsync(realSource);
            Log.Information("文件删除：已移除孤立媒体源记录 {Path}", path);
        }
    }


    #region 私有方法
    
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "@eaDir", "@Recycle", "@Recently-Snapshot", "#recycle", "#snapshot", "$RECYCLE.BIN", ".Trash", ".Trashes", "System Volume Information", "lost+found"
    };

    /// <summary>NAS 和系统自己用的文件夹，例如缩略图、回收站和快照。</summary>
    internal static bool IsReserved(string path) => Path.GetFileName(Path.TrimEndingDirectorySeparator(path)) is var name && (ReservedNames.Contains(name) || name.StartsWith(".Trash-", StringComparison.Ordinal)); // Linux 上别的盘的回收站，后面是用户的编号

    /// <summary>作品文件夹里的一个文件是系统、NAS 自己放的，或者在忽略列表里，不算作品的内容。</summary>
    internal bool IsIgnoredInside(string folder, string file) => IsIgnoredInside(_config.Files, folder, file);

    /// <inheritdoc cref="IsIgnoredInside(string, string)"/>
    internal static bool IsIgnoredInside(FilesConfig? config, string folder, string file)
    {
        var parts = Path.GetRelativePath(folder, file).Split(Path.DirectorySeparatorChar);
        return parts.Any(IsReserved) || (config?.IgnoredFiles ?? []).Contains(parts[^1], StringComparer.OrdinalIgnoreCase) ||
               (config?.IgnoredPatterns ?? []).Any(pattern => MatchesPattern(parts[^1], pattern));
    }

    /// <summary>
    /// 验证文件是否为有效的媒体文件（根据配置过滤）
    /// </summary>
    /// <param name="pathOrFileName">文件路径或文件名</param>
    /// <returns>如果文件有效返回true，否则返回false</returns>
    public bool IsValidMediaSource(string pathOrFileName)
    {
        if (IsReserved(pathOrFileName)) return false;

        // 获取文件名
        string fileName = Path.GetFileName(pathOrFileName);
        
        // 获取配置中的忽略列表
        var ignoredFiles = _config.Files?.IgnoredFiles ?? new List<string>();
        var ignoredPatterns = _config.Files?.IgnoredPatterns ?? new List<string>();
        
        // 精确匹配（不区分大小写）
        foreach (var ignoredFile in ignoredFiles)
        {
            if (fileName.Equals(ignoredFile, StringComparison.OrdinalIgnoreCase))
            {
                Log.Debug("文件名 {FileName} 匹配忽略列表中的 {IgnoredFile}", fileName, ignoredFile);
                return false;
            }
        }
        
        // 模式匹配
        foreach (var pattern in ignoredPatterns)
        {
            if (MatchesPattern(fileName, pattern))
            {
                Log.Debug("文件名 {FileName} 匹配忽略模式 {Pattern}", fileName, pattern);
                return false;
            }
        }
        
        // 如果是完整路径，检查文件属性和大小
        if (File.Exists(pathOrFileName))
        {
            var fileInfo = new FileInfo(pathOrFileName);
            var fileConfig = _config.Files;

            // 检查隐藏文件
            if (fileConfig?.SkipHiddenFiles == true &&
                (fileInfo.Attributes & FileAttributes.Hidden) != 0)
            {
                Log.Debug("文件 {FilePath} 是隐藏文件，跳过处理", pathOrFileName);
                return false;
            }

            // 检查系统文件
            if (fileConfig?.SkipSystemFiles == true &&
                (fileInfo.Attributes & FileAttributes.System) != 0)
            {
                Log.Debug("文件 {FilePath} 是系统文件，跳过处理", pathOrFileName);
                return false;
            }

            // 检查文件大小
            var minimumSize = fileConfig?.MinimumFileSize ?? 1024; // 默认1KB
            if (fileInfo.Length < minimumSize)
            {
                Log.Debug("文件 {FilePath} 大小 {Size} 字节，小于最小文件大小 {MinSize} 字节，跳过处理",
                    pathOrFileName, fileInfo.Length, minimumSize);
                return false;
            }
        }
        else if (Directory.Exists(pathOrFileName))
        {
            var dirInfo = new DirectoryInfo(pathOrFileName);
            var fileConfig = _config.Files;

            // 检查隐藏目录
            if (fileConfig?.SkipHiddenFiles == true &&
                (dirInfo.Attributes & FileAttributes.Hidden) != 0)
            {
                Log.Debug("目录 {Path} 是隐藏目录，跳过处理", pathOrFileName);
                return false;
            }

            // 检查系统目录
            if (fileConfig?.SkipSystemFiles == true &&
                (dirInfo.Attributes & FileAttributes.System) != 0)
            {
                Log.Debug("目录 {Path} 是系统目录，跳过处理", pathOrFileName);
                return false;
            }

            // 检查目录是否为空
            if (!HasFiles(pathOrFileName))
            {
                Log.Debug("目录 {Path} 为空，跳过处理", pathOrFileName);
                return false;
            }
        }

        // 检查扩展名（如果配置了允许的扩展名列表，仅对文件检查）
        var allowedExtensions = _config.Files?.AllowedExtensions;
        if (allowedExtensions != null && allowedExtensions.Any() && !Directory.Exists(pathOrFileName))
        {
            var extension = Path.GetExtension(pathOrFileName).ToLowerInvariant();
            if (!allowedExtensions.Contains(extension))
            {
                Log.Debug("文件 {FilePath} 的扩展名 {Extension} 不在允许列表中，跳过处理",
                    pathOrFileName, extension);
                return false;
            }
        }

        return true;
    }
    
    // 里面有的位置读不到时，不能说是空的，留给识别去分辨。
    private static bool HasFiles(string folder)
    {
        try { return SourceContent.List(folder).Any(); }
        catch (IOException) { return true; }
    }

    /// <summary>
    /// 简单的通配符匹配
    /// </summary>
    /// <param name="fileName">文件名</param>
    /// <param name="pattern">模式（支持 * 通配符）</param>
    /// <returns>是否匹配</returns>
    private static bool MatchesPattern(string fileName, string pattern)
    {
        // 转换为不区分大小写的比较
        fileName = fileName.ToLowerInvariant();
        pattern = pattern.ToLowerInvariant();
        
        // 处理特殊情况
        if (pattern == "*") return true;
        
        // 分割模式为前缀和后缀
        if (pattern.StartsWith("*") && pattern.EndsWith("*"))
        {
            // *xxx* - 包含
            var middle = pattern.Substring(1, pattern.Length - 2);
            return fileName.Contains(middle);
        }
        else if (pattern.StartsWith("*"))
        {
            // *xxx - 以xxx结尾
            var suffix = pattern.Substring(1);
            return fileName.EndsWith(suffix);
        }
        else if (pattern.EndsWith("*"))
        {
            // xxx* - 以xxx开头
            var prefix = pattern.Substring(0, pattern.Length - 1);
            return fileName.StartsWith(prefix);
        }
        else if (pattern.Contains("*"))
        {
            // xxx*yyy - 以xxx开头且以yyy结尾
            var parts = pattern.Split('*');
            if (parts.Length == 2)
            {
                return fileName.StartsWith(parts[0]) && fileName.EndsWith(parts[1]);
            }
        }
        
        // 没有通配符，精确匹配
        return fileName == pattern;
    }

    #endregion

    /// <summary>
    /// 开始处理配置中的监视文件夹：先独立启动文件夹监控（保证实时响应文件变化），
    /// 再异步提交批量识别扫描已有文件。
    /// </summary>
    public async Task StartProcessConfiguredFolders()
    {
        // 没有答复的网络盘要等一会儿，用户可能在这期间增删监视文件夹
        foreach (var folder in _config.Source.WatchFolders.ToArray())
        {
            if (string.IsNullOrWhiteSpace(folder) || !_config.Source.WatchFolders.Contains(folder))
                continue;

            try
            {
                await IdentifyBatchMediaAsync(folder, null, 0, startMonitoring: true, automatic: true);
            }
            catch (MediaConflictException ex)
            {
                // 断开的网络盘可能一直没有答复，不能让后面的文件夹和失败的来源轮不到。
                Log.Warning("{Folder}：{Reason}", folder, ex.Message);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "提交启动时批量识别失败: {Folder}", folder);
            }
        }
        await RetryFailedSourcesAsync();
    }

    /// <summary>扫描因为存储断开没能进行，交给监控，等文件夹读得到了补上。</summary>
    /// <param name="afterRecovery">扫描进行过，只是什么都没有找到。文件夹断开再恢复之后才补。</param>
    internal void ScanWhenReady(string folder, IdentificationOptions? options, bool automatic, bool afterRecovery = false)
    {
        if (!_watchFolders.Contains(folder)) return; // 单次扫描的，或者用户已经移除的，没有谁会去补
        _monitorService.ScanWhenReady(folder, files => files.IdentifyBatchMediaAsync(folder, options, 0, startMonitoring: false, automatic), afterRecovery);
    }

    /// <summary>
    /// 上次因为站点没能答复，或者存储读不到，而没识别成的来源，启动时再试一次。监视文件夹里的由扫描自己带上，见 <see cref="FindFailedAsync"/>，
    /// 这里只管其余的，例如单独加入队列的文件。
    /// </summary>
    private async Task RetryFailedSourcesAsync()
    {
        try
        {
            var folders = WatchedPaths().Select(folder => new FolderScope(folder, _storage)).ToArray();
            foreach (var source in await _sourceService.GetFailedAsync(CancellationToken.None))
            {
                if (await IsInAnyAsync(folders, source.FullPath, CancellationToken.None) || !await IsThereAsync(source.FullPath, CancellationToken.None)) continue;
                try
                {
                    await QueueUnidentifiedAsync(source, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "重新识别上次失败的来源时出错: {Path}", source.FullPath);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "读取上次识别失败的来源时出错");
        }
    }

    private string[] WatchedPaths() => _watchFolders.Paths.Select(SourceDiscovery.Normalize).ToArray();

    private static async Task<bool> IsInAnyAsync(IEnumerable<FolderScope> folders, string path, CancellationToken ct)
    {
        foreach (var folder in folders)
            if (await folder.ContainsAsync(path, ct)) return true;
        return false;
    }

    private async Task<bool> IsThereAsync(string path, CancellationToken ct) =>
        (await _storage.ReadAsync(path, () => SourcePresence.Exists(path), ct, patient: true)).Value;

    /// <summary>一个监视文件夹里上次没识别成的来源。</summary>
    /// <param name="filter">只看其中这些。</param>
    /// <returns>Unseen 是现在看不到的，见 <see cref="MonitorService.RetryWhenSeen"/>。</returns>
    internal async Task<(IReadOnlyList<MediaSource> Seen, IReadOnlyList<MediaSource> Unseen)> FindFailedAsync(string folder, Func<MediaSource, bool> filter, CancellationToken ct)
    {
        folder = SourceDiscovery.Normalize(folder);
        var (scope, nested) = (new FolderScope(folder, _storage), new List<FolderScope>()); // 里面还有别的监视文件夹时，由那一个的扫描去管
        foreach (var other in WatchedPaths().Where(other => !SourcePresence.MayBeInside(other, folder)))
            if (await scope.ContainsAsync(other, ct)) nested.Add(new FolderScope(other, _storage));
        var (seen, unseen) = (new List<MediaSource>(), new List<MediaSource>());
        foreach (var source in await _sourceService.GetFailedAsync(ct))
            if (await scope.ContainsAsync(source.FullPath, ct) && filter(source) && !await IsInAnyAsync(nested, source.FullPath, ct))
                (await IsThereAsync(source.FullPath, ct) ? seen : unseen).Add(source);
        return (seen, unseen);
    }

    /// <summary>扫描时读不到的文件夹，轮到它时再看一次是不是作品。</summary>
    /// <returns>是作品，或者已经登记过、有没有结论要看库里的，为空，接着识别。不是作品或者仍然读不到时是这次的结论。</returns>
    internal async Task<IdentificationOutcome?> CheckWorkFolderAsync(string path, CancellationToken ct)
    {
        if ((await ReadBaselineAsync(path, ct)).SourceId != 0) return null;
        try
        {
            var (answered, isWork) = await _storage.ReadAsync(path, () => BatchSourceIdentificationTask.IsWorkFolder(path), ct, patient: true);
            if (answered) return isWork ? null : new IdentificationOutcome.Skipped("里面没有直接放着媒体文件，没有识别");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug(ex, "仍然读不到文件夹: {Path}", path);
        }
        return new IdentificationOutcome.SitesFailed(path, 0, [SiteFailure.Storage]);
    }
}
