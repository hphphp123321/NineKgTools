using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Models.Tasks;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Progress;
using NineKgTools.Core.Services.Source;
using NineKgTools.Core.Services.Tasks;
using NineKgTools.Core.Services.Tasks.IdentificationTasks;
using Serilog;

namespace NineKgTools.Core.Services.Files;

/// <summary>按规范化路径注册监控，停止时等待该次注册的监听、补扫和文件回调全部结束。</summary>
public sealed class MonitorService(TaskProgressService progress, IServiceScopeFactory scopes, StorageProbe storage, SourceDiscovery discovery, Config config) : IDisposable, IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, FolderMonitor> _activeMonitors = new(SourceDiscovery.PathComparer);
    private readonly object _lifecycle = new();
    // 没能进行的扫描，等文件夹读得到了补上。AfterRecovery 的进行过，但是什么都没有找到，断开再恢复之后才补
    private readonly Dictionary<string, (Func<FilesService, Task> Scan, bool AfterRecovery)> _missed = new(SourceDiscovery.PathComparer);
    // 没有监视的文件夹里多半改了名、还看不出来的，见 FolderMonitor.Doubts。没有谁会接着看，下次扫描、用户自己去识别的时候再对
    private readonly List<(string Folder, Renaming Renaming)> _doubts = [];
    private bool _shutdown;

    /// <summary>登记并开始监控一个文件夹，等到已经在监听，或者现在还读不到、转为等它恢复时返回。</summary>
    /// <param name="isReady">文件夹现在读得到。读不到时先登记，状态是正在重连，恢复后自动开始监听并补扫。</param>
    /// <param name="isNew">刚加进监视列表，里面的都还没有看过，见 <see cref="CheckScannedAsync"/>。</param>
    /// <returns>已经登记。同一个文件夹不能重复登记。</returns>
    public async Task<bool> StartAsync(string folderPath, string taskId, IdentificationOptions? options, bool isReady = true, bool isNew = false)
    {
        try
        {
            folderPath = SourceDiscovery.Normalize(folderPath);
            var context = new FolderMonitor(folderPath, taskId, options, storage, discovery, isNew);

            // 注册和应用停机共用一个入口，避免补扫任务在停机后重新启动监控。锁里只登记：开始监听要访问磁盘，
            // 断开的网络盘可能一直不返回，这时别的文件夹还要能启动和停止，程序也要能退出。
            lock (_lifecycle)
            {
                if (_shutdown || !_activeMonitors.TryAdd(folderPath, context)) return false;
                discovery.FindRenamings = FindRenamings;
            }
            await context.StartAsync(
                // 开始监听之前刚建好的也会补发一条通知的话，开始时已经在那里的就不是刚放进来的
                (path, place) => OnArrivedAsync(new(path, discovery.Tick(), MayBeOld: storage.HasLooseNotices, IsNoticed: true), context, place),
                path => OnFileDeletedAsync(path, context),
                renaming => OnFileRenamedAsync(renaming, context),
                () => AlignCoreAsync(context), isUnnoticed => ReconcileCoreAsync(context, recovered: true, isUnnoticed), names => AlignNamedAsync(context, names), isReady);

            Log.Information(context.Status.IsRecovering ? "文件夹恢复后开始监控: {FolderPath}, TaskId: {TaskId}" : "文件夹监控已启动: {FolderPath}, TaskId: {TaskId}", folderPath, taskId);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "启动文件夹监控失败: {FolderPath}", folderPath);
            return false;
        }
    }

    public Task<bool> StopAsync(string folderPath)
    {
        lock (_lifecycle) _missed.Remove(SourceDiscovery.Normalize(folderPath));
        return StopAsync(_activeMonitors.GetValueOrDefault(SourceDiscovery.Normalize(folderPath)));
    }

    // 按任务取消时直接停止命中的实例。禁止用旧任务查到的路径再次定位，防止误停同路径的新任务。
    internal Task<bool> StopByTaskIdAsync(string taskId) =>
        StopAsync(_activeMonitors.Values.FirstOrDefault(m => m.TaskId == taskId));

    private async Task<bool> StopAsync(FolderMonitor? context)
    {
        if (context == null) return false;
        var folderPath = context.FolderPath;
        try
        {
            await StopContextAsync(context).ConfigureAwait(false);

            // 回调结束后再发布最终计数
            var reporter = progress.CreateProgressReporter(context.TaskId, context.TaskId, taskType: TaskType.FolderMonitor);
            if (reporter != null)
            {
                await reporter.CompleteAsync($"监控已停止（已处理 {context.ProcessedCount} 个文件）",
                    context.ProcessedCount, context.FailedCount);
            }

            Log.Information("文件夹监控已停止: {FolderPath}, 处理: {Processed}, 失败: {Failed}",
                folderPath, context.ProcessedCount, context.FailedCount);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "停止文件夹监控失败: {FolderPath}", folderPath);
            return false;
        }
    }

    public FolderMonitorStatus? GetStatus(string folderPath) =>
        _activeMonitors.GetValueOrDefault(SourceDiscovery.Normalize(folderPath))?.Status;

    /// <summary>见 <see cref="FolderMonitor.IsIntact"/>。没有在监控时不知道，返回 false。</summary>
    internal bool IsIntact(string? folderPath) => folderPath != null &&
        _activeMonitors.GetValueOrDefault(SourceDiscovery.Normalize(folderPath)) is { IsIntact: true };

    /// <summary>正在监听这个文件夹，第一层有什么变化都会知道。更里面的不会。</summary>
    internal bool IsListening(string folderPath) =>
        _activeMonitors.GetValueOrDefault(SourceDiscovery.Normalize(folderPath)) is { Current.IsOver: false, Status.IsRecovering: false };

    public IReadOnlyList<FolderMonitorStatus> GetStatuses() =>
        _activeMonitors.Values.Select(m => m.Status).ToArray();

    public void Dispose() => StopAllAsync().GetAwaiter().GetResult();

    public ValueTask DisposeAsync() => new(StopAllAsync());

    private Task StopAllAsync()
    {
        FolderMonitor[] contexts;
        lock (_lifecycle)
        {
            _shutdown = true;
            contexts = _activeMonitors.Values.ToArray();
        }
        return Task.WhenAll(contexts.Select(StopContextAsync));
    }

    private async Task StopContextAsync(FolderMonitor context)
    {
        try
        {
            await context.StopAsync().ConfigureAwait(false);
        }
        finally
        {
            _activeMonitors.TryRemove(new KeyValuePair<string, FolderMonitor>(context.FolderPath, context));
        }
    }

    /// <summary>等放进来的写完，像作品的就识别。</summary>
    /// <param name="place">是在哪个文件夹里发现的。等的时候那里可能换成了别的文件夹，同名的不是同一个，先放着，等它回来再看。</param>
    private async Task OnArrivedAsync(Arrival arrival, FolderMonitor context, WatchedFolder place)
    {
        var filePath = arrival.Path;
        if (FilesService.IsReserved(filePath)) return;
        if (arrival.IsNoticed) place.Notice(filePath, arrival.Since); // 可能正在等它写完，由等着的那一边提交
        try
        {
            Log.Debug("检测到新文件/文件夹: {FilePath}，等待写入完成...", filePath);
            // 等的时候删掉、又放进来同名的，就不是早就在那里的那一个了，所以每次都现看
            bool IsOld() => arrival.MayBeOld && place.IsOld(filePath);

            for (var tries = 1; ; tries++)
            {
                // 早就在那里的架子可能很大，不用等它写完，每次重新监听都把里面列上几遍
                var stability = tries == 1 && IsOld() && await IsSourceAsync() == false ? Stability.Ready : await place.StabilityChecker.WaitAsync(filePath, IsOld, IsIgnored, context.Token);
                if (stability == Stability.AlreadyWaiting) return;
                var isSource = stability == Stability.Ready ? await IsSourceAsync() : null;
                // 看完再确认看的还是那个文件夹里的
                if (!await context.IsAtAsync(place, context.Token))
                {
                    if (!context.TryLeave(place, arrival)) continue; // 又接上了
                    Log.Debug("等的时候文件夹断开了或者换成了另一个，等它回来再看: {FilePath}", filePath);
                    return;
                }
                // 不要的再看一眼，刚才看的时候可能正好断开了一下
                if (stability == Stability.Gone)
                {
                    if (await storage.ReadAsync(filePath, () => SourcePresence.Probe(filePath), context.Token, patient: true) is (true, PathState.Missing)) return;
                    continue;
                }
                if (isSource == false && await IsSourceAsync() == false)
                {
                    Log.Debug("文件不符合媒体源要求，跳过: {FilePath}", filePath);
                    place.MarkSeen(filePath, isTaken: false);
                    return;
                }
                if (isSource == true || isSource == null && tries >= 3) break; // 一直读不到的，留给识别任务去重试，还不行会留下说明
            }

            bool IsIgnored(FileInfo file) => this.IsIgnored(filePath, file);

            // 早就在那里的和扫描用同样的规则：没有直接放着媒体文件的文件夹（例如按年份整理的架子）不是作品。读不到时为空
            async Task<bool?> IsSourceAsync()
            {
                // 重新监听时几千个架子要一起看，排着队来，不能每个都占一个线程
                var isMany = IsOld();
                if (isMany) await context.Looks.WaitAsync(context.Token);
                try
                {
                    using var looking = scopes.CreateScope();
                    var files = looking.ServiceProvider.GetRequiredService<FilesService>();
                    var (answered, isSource) = await storage.ListAsync(filePath, () =>
                    {
                        if (SourcePresence.Probe(filePath) == PathState.Missing) throw new FileNotFoundException("刚刚还在，现在没有了", filePath);
                        return files.IsValidMediaSource(filePath) && (!IsOld() || !Directory.Exists(filePath) || BatchSourceIdentificationTask.IsWorkFolder(filePath));
                    }, context.Token);
                    return answered ? isSource : null;
                }
                catch (IOException ex)
                {
                    Log.Debug(ex, "暂时看不出是不是媒体源: {FilePath}", filePath);
                    return null;
                }
                finally { if (isMany) context.Looks.Release(); }
            }

            string? taskId = null;
            FileStabilityChecker.Taken? taken;
            bool isRegistered;
            if (!place.TrySubmit(filePath)) return;
            try
            {
                using var scope = scopes.CreateScope();
                // 通知不太准的系统上，它可能是登记过的改了名。先等记录跟过来，不然会登记成另一条
                if (context.WhenCheckedAsync() is { IsCompleted: false } check)
                {
                    await check.WaitAsync(context.Token);
                    if (!await context.IsAtAsync(place, context.Token) && context.TryLeave(place, arrival)) return; // 等的时候又断开了
                }
                // 看过了、又通知了一遍的：开始监听时补发的，或者又接着写了。和补扫一样，登记过的、已经在排队的不再识别，移除过的等下次扫描
                var sources = scope.ServiceProvider.GetRequiredService<SourceService>();
                if (arrival.IsNoticed && storage.HasLooseNotices && place.IsSeen(filePath) && !await IsReplacedAsync(filePath, place, sources, context.Token))
                {
                    if ((await sources.FindSettledAsync([filePath], context.Token)).GetValueOrDefault(filePath))
                    {
                        Log.Debug("看过了又通知了一遍，登记过的只更新记下的内容: {FilePath}", filePath);
                        await sources.RefreshSeenAsync(filePath, context.Token);
                        return;
                    }
                    if (await sources.IsDismissedSinceAsync(filePath, 0, context.Token))
                    {
                        Log.Debug("看过了又通知了一遍，用户移除过，不再识别: {FilePath}", filePath);
                        return;
                    }
                    if (FindQueued(scope.ServiceProvider).Contains(filePath))
                    {
                        Log.Debug("看过了又通知了一遍，已经在排队，不再识别: {FilePath}", filePath);
                        return;
                    }
                }
                if (arrival.Takes is { } takes && place.IsTakenAfter(filePath, takes)) return; // 开始看之后，收到通知的那一边已经提交了
                taken = await place.StabilityChecker.SeeAsync(filePath, IsIgnored, context.Token);
                // macOS 上过了一会儿，或者只是改了别的属性，系统也会再说一次新增。收下之后没有变过的不用再来
                if (!arrival.IsNoticed || taken == null) place.MarkSeen(filePath, isTaken: true, taken);
                else if (!place.TryTake(filePath, taken))
                {
                    Log.Debug("收下之后没有变过，不用再识别: {FilePath}", filePath);
                    return;
                }
                try
                {
                    // 等的时候只改了大小写，或者删掉之后又放进来一个只有大小写不一样的，原来的写法也找得到。按现在的写法重新看：
                    // 新的写法收到通知之后自己也会来，后到的看得出已经收下了。没有通知的（网络盘上别的电脑改的）只有这一边知道。
                    // 要先收下再看：看过之后才改的，收到通知就不算收下过了，新的那一边会接着来
                    if (await FindSpellingAsync(filePath, context.Token) is var spelling && spelling != filePath)
                    {
                        // 没有了的，也可能是存储刚刚断开，露出来的是挂载点。还没有提交，不能就这样算看过了，等它接回来从头再看
                        if (spelling == null && !await context.IsAtAsync(place, context.Token))
                        {
                            place.Release(filePath, taken);
                            if (!context.TryLeave(place, arrival)) _ = context.TrackAsync(() => OnArrivedAsync(arrival, context, place));
                            return;
                        }
                        place.Untake(filePath, taken);
                        if (spelling == null) return;
                        var next = arrival with { Path = spelling, Since = Math.Max(arrival.Since, place.FindNotice(spelling)) };
                        // 监听断过的留到重新开始之后：它可能登记过，断开的时候改了写法，记录要那时才对过来
                        if (!context.TryLeave(place, next)) _ = context.TrackAsync(() => OnArrivedAsync(next, context, place));
                        return;
                    }
                    // 改了名马上又改回来的、移走又移了回来的，系统也说是新增或者改名。登记过的还是它
                    isRegistered = arrival.IsNoticed && taken != null && await IsRegisteredAsync(filePath, sources, context.Token);
                    if (isRegistered) Log.Debug("登记过的还是它，内容也没有变过，不用再识别: {FilePath}", filePath);
                    else
                    {
                        Log.Information("文件夹监控检测到新媒体源: {FilePath}", filePath);
                        Log.Debug("看到的内容: {FilePath}，{Contents}，标识 {Identity}，{Origin}", filePath, taken?.Contents, taken?.Identity, arrival.IsNoticed ? "收到通知" : "核对时发现");

                        // 提交识别任务。扫描先收下了的也要提交：它的任务可能还没有轮到就取消了，也可能只看到一半。已经问过站点、之后没有变过的，轮到时不会再问
                        context.Token.ThrowIfCancellationRequested();
                        taskId = await scope.ServiceProvider.GetRequiredService<FilesService>().IdentifyDiscoveredAsync(filePath, context.Options, FindSince(filePath, arrival.Since, taken?.Identity, place), foundAt: arrival.Since);
                    }
                }
                catch
                {
                    place.Release(filePath, taken); // 没有提交成的不算收下，之后再通知、补扫的时候照常识别
                    throw;
                }
            }
            finally { place.EndSubmit(filePath); }
            if (isRegistered)
            {
                await LookLaterAsync(filePath, taken!, context, place);
                return;
            }
            if (taskId == null)
            {
                await LeaveAloneAsync(filePath, taken, context, place);
                return;
            }

            // 更新统计（线程安全）
            context.RecordSubmission();

            // 更新任务进度
            var reporter = progress.CreateProgressReporter(context.TaskId, context.TaskId, taskType: TaskType.FolderMonitor);
            if (reporter != null)
            {
                await reporter.InfoAsync(
                    $"监控中 - 已处理 {context.ProcessedCount} 个文件",
                    0,
                    filePath
                );
            }

            Log.Debug("文件识别任务已提交: {FilePath}, TaskId: {TaskId}", filePath, taskId);

            if (taken != null) await LookLaterAsync(filePath, taken, context, place);
        }
        catch (OperationCanceledException)
        {
            Log.Debug("文件处理被取消: {FilePath}", filePath);
        }
        catch (IOException ex) when (arrival.Failures < 3)
        {
            // 写完了，正要收下的时候断开了一下，系统不会再通知。真的断开了的等它接回来，没有的过一会儿再来
            Log.Information(ex, "收下的时候读不到，过一会儿再看: {FilePath}", filePath);
            var next = arrival with { Failures = arrival.Failures + 1 };
            _ = context.TrackAsync(async () =>
            {
                await Task.Delay(storage.SettleInterval, context.Token);
                if (!context.TryLeave(place, next)) await OnArrivedAsync(next, context, place);
            });
        }
        catch (Exception ex)
        {
            context.RecordFailure();
            Log.Error(ex, "处理新文件时发生错误: {FilePath}", filePath);

            // 更新失败计数
            var reporter = progress.CreateProgressReporter(context.TaskId, context.TaskId, taskType: TaskType.FolderMonitor);
            if (reporter != null)
            {
                await reporter.InfoAsync(
                    $"监控中 - 已处理 {context.ProcessedCount} 个文件（失败 {context.FailedCount}）",
                    0,
                    filePath
                );
            }
        }
    }

    /// <summary>
    /// 看过的又通知了一遍，说的不一定还是原来那一个：macOS 上接着写、改了属性、被另一个盖住，说法可能都一样。标识说明换成了另一个的，和刚放进来的一样处理。说不清的当作还是它。
    /// </summary>
    private async Task<bool> IsReplacedAsync(string path, WatchedFolder place, SourceService sources, CancellationToken ct)
    {
        // 监视自己上次收下的、登记过的、用户移除的，和其中一个是同一个就算。存储断开时露出来的挂载点里同名的，本来就不是登记的那一个，不是换上来的
        var recorded = place.Recognises(path) ? await sources.FindSeenAsync(path, ct) ?? discovery.FindDismissed(path)?.Source.FileKey : null;
        var known = new[] { place.FindTaken(path)?.Identity, SeenFile.ReadIdentity(recorded) }.OfType<string>().ToArray();
        if (known.Length == 0) return false;
        try { return (await storage.ReadAsync(path, () => storage.Identify(path), ct)).Value is { } now && known.All(one => FileIdentity.IsSurelyAnother(one, now)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// 登记在这个位置上的就是它：标识能证明是同一个，内容也一点没有变，而且有结果了。没有匹配上的不算：它可能刚刚改了名，记录是核对的时候跟过来的，还没有按新的名字识别过。
    /// </summary>
    private async Task<bool> IsRegisteredAsync(string path, SourceService sources, CancellationToken ct)
    {
        if (await sources.IsUnidentifiedAsync(path, ct) || SeenFile.Trust(await sources.FindSeenAsync(path, ct)) is not { } seen) return false;
        try { return (await storage.ListAsync(path, () => FileIdentity.IsSurelySame(SeenFile.ReadIdentity(seen), storage.Identify(path)) && SeenFile.HasWholeContent(seen, path, Directory.Exists(path)), ct)).Value; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// 从什么时候起，用户移除、丢弃的才算数，见 <see cref="FilesService.IdentifyDiscoveredAsync"/>。等写完的时候，扫描可能先登记了它，用户又移除了，不能再加回来；他之后又扫描过一遍的，照常识别。
    /// 移除的是原来叫这个名字的另一个时，这一个也照常识别。标识说不清的，看它来的时候移除的那一条是不是已经登记了。
    /// </summary>
    /// <param name="since">什么时候发现的。</param>
    /// <param name="identity">现在是哪一个。</param>
    private long FindSince(string path, long since, string? identity, WatchedFolder place)
    {
        var dismissed = discovery.FindDismissed(path);
        var removed = SeenFile.ReadIdentity(dismissed?.Source.FileKey);
        if (FileIdentity.IsSurelyAnother(removed, identity) || !FileIdentity.IsSurelySame(removed, identity) && (dismissed?.LookedAt ?? 0) < place.FindNotice(path)) return discovery.Now;
        return Math.Max(since, place.FindScan(path));
    }

    /// <summary>用户移除过，不再识别。只是丢弃了候选、或者自己又添加过的还登记着，记下的换成写完之后的。</summary>
    private async Task LeaveAloneAsync(string path, FileStabilityChecker.Taken? taken, FolderMonitor context, WatchedFolder place)
    {
        Log.Information("用户刚刚移除或者丢弃过，不再识别: {FilePath}", path);
        place.Release(path, taken);
        await RefreshSeenAsync(path, context);
    }

    /// <summary>访达、资源管理器和 NAS 自己放的，里面只有这些时还算空着。</summary>
    private bool IsIgnored(string path, FileInfo file) => FilesService.IsIgnoredInside(config.Files, path, file.FullName);

    /// <summary>按这个写法找得到的，现在叫什么名字，见 <see cref="SourcePresence.FindSpelling"/>。存储没有答复时当作没有变。</summary>
    private async Task<string?> FindSpellingAsync(string path, CancellationToken ct) =>
        await storage.ReadAsync(path, () => SourcePresence.FindSpelling(path), ct, patient: true) is (true, var spelling) ? spelling : path;

    /// <summary>收下之后再看一段时间，见 <see cref="FileStabilityChecker.WaitForMoreAsync"/>。停下来久一点又接着写的，写完之后再识别一次。</summary>
    /// <param name="taken">收下的时候是什么样。</param>
    private async Task LookLaterAsync(string path, FileStabilityChecker.Taken taken, FolderMonitor context, WatchedFolder place)
    {
        var (since, first) = (discovery.Now, taken);
        foreach (var quiet in new[] { 30, 300 }) // 第一次等安静一分钟，还没有写完的等十分钟
        {
            var last = taken;
            if (await place.StabilityChecker.WaitForMoreAsync(path, last, quiet, () => place.IsStillTaken(path, last), () => context.IsAtAsync(place, context.Token),
                    file => IsIgnored(path, file), context.Token) is not { } now) break;
            if (await FindSpellingAsync(path, context.Token) is var spelling && spelling != path)
            {
                if (spelling == null && !await context.IsAtAsync(place, context.Token)) continue; // 又断开了，露出来的是挂载点，等它接回来再看一轮
                if (spelling == null) break;
                return; // 断开的时候换了写法，没有通知。还算在接着看，记录对过来之后按现在的写法去看
            }
            Log.Information("收下之后又变过，再识别一次: {FilePath}", path);
            Log.Debug("看到的内容: {FilePath}，{Contents}，标识 {Identity}，原来是 {Before}，标识 {IdentityBefore}", path, now.Contents, now.Identity, last.Contents, last.Identity);
            taken = now;
            if (!place.TryTake(path, taken, last)) break; // 收到通知的那一边先收下了，由它接着看
            using var scope = scopes.CreateScope();
            string? taskId;
            try { taskId = await scope.ServiceProvider.GetRequiredService<FilesService>().IdentifyDiscoveredAsync(path, context.Options, FindSince(path, since, now.Identity, place), foundAt: since); }
            catch
            {
                place.Release(path, taken);
                throw;
            }
            if (taskId == null)
            {
                await LeaveAloneAsync(path, taken, context, place);
                return;
            }
        }
        // 上面的只是提交了任务。轮到它的时候存储可能正好没有答复，也可能正好撞上用户自己在识别，存下的还是写到一半的，所以最后再对一遍。存储断开了的等它接回来
        for (var tries = 0; taken != first && tries < 5 && place.IsStillTaken(path, taken); await Task.Delay(storage.SettleInterval * 15, context.Token))
        {
            if (!await context.IsAtAsync(place, context.Token)) continue;
            if (await RefreshSeenAsync(path, context)) break;
            tries++;
        }
        place.EndLook(path, taken);
    }

    // 仅补交没有来源记录的新文件，以及上次因为存储读不到而没识别的。沿用创建事件的稳定性检测，避免和正常回调重复提交。
    public Task ReconcileAsync(string folderPath) => ScanAsync(folderPath, context => ReconcileCoreAsync(context, recovered: false));

    private Task ScanAsync(string folderPath, Func<FolderMonitor, Task> scan) =>
        _activeMonitors.TryGetValue(SourceDiscovery.Normalize(folderPath), out var context)
            ? context.TrackAsync(() => Task.Run(() => context.ScanAsync(() => scan(context))))
            : Task.CompletedTask;

    /// <summary>
    /// 扫描因为存储断开没能进行，等文件夹读得到了由监控补上。还没有开始监控的先记着，开始时再补：那时存储可能已经恢复，看不出漏过一次扫描。
    /// </summary>
    /// <param name="afterRecovery">
    /// 刚刚扫描过，什么都没有找到。监视的可能是还没有接上存储的空挂载点，等文件夹断开再恢复，也就是换成了真正的内容之后再扫描一遍。
    /// </param>
    internal void ScanWhenReady(string folderPath, Func<FilesService, Task> scan, bool afterRecovery = false)
    {
        lock (_lifecycle) _missed[SourceDiscovery.Normalize(folderPath)] = (scan, afterRecovery);
        if (!afterRecovery && GetStatus(folderPath) is { IsRecovering: false }) _ = ScanMissedAsync(folderPath); // 正在等它恢复的，恢复之后自己会补
    }

    /// <summary>有没能进行的扫描时补上，没有时什么都不做，也不等正在进行的核对。</summary>
    internal Task ScanMissedAsync(string folderPath)
    {
        lock (_lifecycle)
            if (!_missed.ContainsKey(SourceDiscovery.Normalize(folderPath))) return Task.CompletedTask;
        return ScanAsync(folderPath, context => ScanMissedCoreAsync(context, recovered: false));
    }

    /// <param name="recovered">文件夹刚刚恢复。</param>
    private async Task<bool> ScanMissedCoreAsync(FolderMonitor context, bool recovered)
    {
        (Func<FilesService, Task> Scan, bool AfterRecovery) missed;
        lock (_lifecycle)
        {
            if (!_missed.TryGetValue(context.FolderPath, out missed) || missed.AfterRecovery && !recovered) return false;
            _missed.Remove(context.FolderPath);
        }
        try
        {
            using var scope = scopes.CreateScope();
            await missed.Scan(scope.ServiceProvider.GetRequiredService<FilesService>());
            return true;
        }
        catch
        {
            lock (_lifecycle) _missed.TryAdd(context.FolderPath, missed); // 又断开了，下次恢复时再补
            throw;
        }
    }

    /// <param name="recovered">重新监听之后的，不是单独要求的。</param>
    /// <param name="isUnnoticed">没有断开过，只是里面有变化没有通知，见 <see cref="Watch.HasUnnoticedChange"/>。早就在那里的都看过了，只看新出现的。</param>
    private async Task ReconcileCoreAsync(FolderMonitor context, bool recovered, bool isUnnoticed = false)
    {
        var since = discovery.Now;
        // 存储恢复了，先让等着的改名有结论。新的名字先被当成没见过的作品登记的话，原来的记录就跟不过去了
        var renamings = context.Renamings;
        var waiting = renamings.Where(r => !r.IsStarted).ToArray();
        var renamed = renamings.Where(r => r.IsOpen).ToArray();
        foreach (var started in renamings.Where(r => r.IsStarted).GroupBy(r => r.IsOpen).OrderByDescending(group => group.Key))
            await Task.WhenAll(started.Select(r => LookAsync(r, context, context.Token, isHeld: recovered)));
        // 等着前面那些的，现在按先后轮到了。留到之后的话，下面核对记录时会跳过它们的名字，就没有人管了。前面的还没有结论（正被别的程序占着）的接着等：记录还没有到它原来的名字上，先看的话会当作没有登记过
        foreach (var next in waiting.Where(next => !renamings.TakeWhile(r => r != next).Any(r => r.IsOpen && (r.Concerns(next.OldPath) || r.Concerns(next.NewPath)))))
            await LookAsync(next, context, context.Token, isHeld: recovered);
        if (recovered) await AlignCoreAsync(context, renamings);
        // 上次断开时还在等的接着等。登记过的来源刚改了名、还没有按新名字识别过的也在里面，下面的只看登记过没有，会漏掉它们
        var place = context.Place;
        var takes = place.Takes;
        foreach (var arrival in place.TakeLeft()) _ = context.TrackAsync(() => OnArrivedAsync(arrival, context, place));
        // 扫描会收下现有的全部内容，不用再逐个补交。它不等文件写完，所以等着存储接上的那一次，不能让别的电脑正在放的给触发了
        if (await ScanMissedCoreAsync(context, recovered && !isUnnoticed)) return;
        if (context.Current == null) return; // 还没有开始监听，开始之后会补扫
        var ct = context.Token;
        using var scope = scopes.CreateScope();
        var sources = scope.ServiceProvider.GetRequiredService<SourceService>();
        var (answered, entries) = await storage.ListAsync(context.FolderPath, () => storage.List(context.FolderPath).ToArray(), ct);
        if (!answered) throw new IOException("监控目录所在的存储没有答复");
        var queued = await RetryUnseenAsync(context, scope.ServiceProvider);
        queued.RemoveWhere(place.HasAppeared); // 断开期间放进来的只有扫描能给它排队，监视还没有接上，没有人等它写完
        queued.UnionWith(renamed.Concat(context.Doubts).Select(r => r.Path)); // 改名的有了结论之后，自己会接着识别
        foreach (var paths in entries!.Where(path => !queued.Contains(path) && !(isUnnoticed && place.HasSeen(path))).Chunk(256))
        {
            ct.ThrowIfCancellationRequested();
            var known = await sources.FindSettledAsync(paths, ct);
            foreach (var path in paths)
                if (!known.TryGetValue(path, out var isSettled))
                {
                    // 用户移除过、文件一直在那里的，下次扫描才会重新出现。补扫可能很频繁，别的电脑每往网络盘里放一个就有一次
                    if (!place.HasSeen(path) || !await sources.IsDismissedSinceAsync(path, 0, ct)) _ = context.TrackAsync(() => OnArrivedAsync(new(path, since, MayBeOld: true, Takes: takes), context, place));
                }
                else if (!isSettled || place.HasAppeared(path)) _ = context.TrackAsync(() => OnArrivedAsync(new(path, since, MayBeOld: false, Takes: takes), context, place)); // 登记过的，不用再看像不像作品
        }
    }

    /// <summary>
    /// 没有在监听的时候换过名字的，先把记录对到现在的位置上，不然扫描会把新的名字当成没见过的作品。
    /// </summary>
    /// <param name="again">
    /// 正在监听的，开始时已经对过一遍，之后的改名都有通知，只要等它对完。但是系统只通知第一层的，用户自己让它扫描时再对一遍。
    /// 现在没有在监听的（存储刚刚接上还没有发现，或者系统的监听数量用完了）没有通知，总是要对。
    /// </param>
    internal async Task AlignAsync(string folder, bool again, CancellationToken ct)
    {
        folder = SourceDiscovery.Normalize(folder);
        if (_activeMonitors.TryGetValue(folder, out var context))
            await context.TrackAsync(() => context.HoldAsync(() => again || context.Status.IsRecovering ? AlignCoreAsync(context) : Task.CompletedTask, context.Token)).WaitAsync(ct);
        else if (await FollowUnnoticedAsync(folder, null, [], ct) is { } found) Doubt(folder, found.Unread);
    }

    /// <summary>这个文件夹又对过一遍，里面以前记着的不算了。</summary>
    /// <param name="unread">还看不出来的，见 <see cref="UnnoticedRenames.Result.Unread"/>。监视着的由监视去等，不记在这里。</param>
    private void Doubt(string folder, IReadOnlyDictionary<string, string>? unread = null)
    {
        lock (_doubts)
        {
            _doubts.RemoveAll(doubt => SourcePresence.MayBeInside(folder, doubt.Renaming.OldPath));
            _doubts.AddRange((unread ?? new Dictionary<string, string>()).Select(doubt => (folder, new Renaming(doubt.Key, doubt.Value))));
        }
        discovery.FindRenamings = FindRenamings;
    }

    /// <summary>见 <see cref="SourceDiscovery.FindRenamings"/>。</summary>
    private IEnumerable<Renaming> FindRenamings()
    {
        Renaming[] unwatched;
        lock (_doubts) unwatched = [.. _doubts.Select(doubt => doubt.Renaming)];
        return _activeMonitors.Values.SelectMany(m => m.Renamings.Concat(m.Doubts)).Concat(unwatched);
    }

    /// <summary>用户自己点了这个位置。没有监视的文件夹里，上次扫描时看不出它是不是登记过的改了名的，没有谁会再去看，趁现在再对一遍。还是读不了的不用对，登记过的可能有几千条。</summary>
    internal async Task AlignUnwatchedAsync(string path, CancellationToken ct)
    {
        (string Folder, Renaming Renaming) found;
        lock (_doubts) found = _doubts.Find(doubt => doubt.Renaming.FindFormer(path) != null);
        if (found.Folder == null) return;
        using var scope = scopes.CreateScope();
        if (await scope.ServiceProvider.GetRequiredService<UnnoticedRenames>().CanTellAsync(found.Renaming.OldPath, found.Renaming.Path, ct)) await AlignAsync(found.Folder, again: true, ct);
    }

    /// <param name="noticed">断开之前收到过通知，但是还没有来得及处理完的改名。</param>
    private async Task AlignCoreAsync(FolderMonitor context, Renaming[]? noticed = null)
    {
        var (since, place, takes) = (discovery.Now, context.Place, context.Place.Takes);
        var busy = context.Renamings.Where(r => !r.IsFinished).SelectMany(r => new[] { r.OldPath, r.NewPath, r.Path }).ToHashSet(SourceDiscovery.PathComparer);
        var found = await FollowUnnoticedAsync(context.FolderPath, context, busy, context.Token);
        place.Recognise(found, context.Current);
        if (found == null)
        {
            context.EndHold(hasMoved: false);
            return;
        }
        var followed = new List<(string Path, FileStabilityChecker.Taken? Taken)>();
        foreach (var (from, to) in found.Moved)
        {
            // 断开之前收到过通知的，看过的那些已经按改了之后的名字记着了
            place.Vacate(noticed?.FirstOrDefault(r => SourceDiscovery.PathComparer.Equals(r.OldPath, from))?.Path ?? from);
            var taken = place.TakeLost(from);
            if (!found.Renamed.Contains(to)) followed.Add((to, taken));
        }
        var (settled, mustWait) = context.Doubt(found.Unread, path => busy.Any(other => SourcePresence.IsInside(other, path))); // 让出来之前就要记下，别处登记之前会看
        Doubt(context.FolderPath);
        context.EndHold(hasMoved: found.Moved.Count > 0);
        // 等着的时候新的名字上都没有识别，不是它的现在要重新来过。跟过去了的，原来的名字上可能又放进来了另一个，那时看着像登记过的。专辑里面单独登记的不是新放进来的作品，不用
        foreach (var path in settled.Select(doubt => found.Moved.ContainsKey(doubt.OldPath) ? doubt.OldPath : doubt.Path).Where(path => SourceDiscovery.PathComparer.Equals(Path.GetDirectoryName(path), context.FolderPath)))
        {
            place.Release(path, place.FindTaken(path));
            _ = context.TrackAsync(() => OnArrivedAsync(new(path, since, MayBeOld: true, Takes: takes), context, place));
        }
        if (mustWait) _ = context.TrackAsync(() => AlignLaterAsync(context));
        foreach (var path in found.Renamed) _ = context.TrackAsync(() => OnArrivedAsync(new(path, since, MayBeOld: false, Takes: takes), context, place));
        foreach (var (path, taken) in followed)
        {
            place.MarkSeen(path, isTaken: taken != null, taken);
            if (taken != null) _ = context.TrackAsync(() => KeepLookingAsync(path, taken, context, place));
        }
    }

    /// <summary>多半改了名、核对的时候却读不了内容的，见 <see cref="FolderMonitor.Doubts"/>，读得了之后再核对。登记过的可能有几千条，所以先只看它们几个，看得出来了才都对一遍。</summary>
    private async Task AlignLaterAsync(FolderMonitor context)
    {
        for (var wait = storage.RetryAfter; !context.AreDoubtsSettled(); wait = wait * 2 < storage.MaxRetryAfter ? wait * 2 : storage.MaxRetryAfter)
        {
            await Task.Delay(wait, context.Token);
            if (!await context.IsAtAsync(context.Place, context.Token)) continue; // 断开了，恢复之后会整个对一遍。系统的监听数量用完了、一直没能监听的，没有谁会再来
            using var scope = scopes.CreateScope();
            var renames = scope.ServiceProvider.GetRequiredService<UnnoticedRenames>();
            foreach (var doubt in context.Doubts)
                if (await renames.CanTellAsync(doubt.OldPath, doubt.Path, context.Token))
                {
                    await context.HoldAsync(() => AlignCoreAsync(context), context.Token);
                    break;
                }
        }
    }

    /// <summary>通知里提到过的名字里有登记过的，它可能换了名字，通知却没有说全。把登记过的来源再对一遍。下载用的临时文件之类没有登记过的不用。</summary>
    private async Task AlignNamedAsync(FolderMonitor context, IReadOnlySet<string> names)
    {
        using (var scope = scopes.CreateScope())
            if (!await scope.ServiceProvider.GetRequiredService<SourceService>().IsAnyRegisteredAsync(context.FolderPath, names, context.Token)) return;
        await context.HoldAsync(() => AlignCoreAsync(context), context.Token);
    }

    /// <param name="busy">改名还没有处理完的，由它们自己去跟。</param>
    /// <returns>没能核对时为空。</returns>
    private async Task<UnnoticedRenames.Result?> FollowUnnoticedAsync(string folder, FolderMonitor? context, IReadOnlyCollection<string> busy, CancellationToken ct)
    {
        folder = SourceDiscovery.Normalize(folder);
        // 里面单独监视着的文件夹由那一个去对。它的写法可能和外面的不一样，里面登记的两种都有
        var (elsewhere, inside) = (busy.ToHashSet(SourceDiscovery.PathComparer), new FolderScope(folder, storage));
        Renaming[] doubts;
        lock (_doubts) doubts = context?.Doubts ?? [.. _doubts.Select(doubt => doubt.Renaming).Where(doubt => SourcePresence.MayBeInside(folder, doubt.OldPath))];
        foreach (var other in _activeMonitors.Keys.Where(other => !SourcePresence.MayBeInside(other, folder)))
            if (await inside.ContainsAsync(other, ct)) elsewhere.UnionWith([other, folder + other[folder.Length..]]);
        while (true)
            try
            {
                using var scope = scopes.CreateScope();
                var sources = scope.ServiceProvider.GetRequiredService<SourceService>();
                await sources.AlignEntriesAsync(folder, ct);
                if (context != null) await sources.RespellAsync(folder, ct);
                return await scope.ServiceProvider.GetRequiredService<UnnoticedRenames>().FollowAsync(folder, path => elsewhere.Any(other => SourcePresence.IsInside(other, path)), ct,
                    context?.Place.GetDoubts(context.Current), isHomeKnown: context?.HasMoved != true, doubts.Select(doubt => (doubt.OldPath, doubt.Path)), context?.Current?.QuietAt);
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == SqliteBusy)
            {
                // 别的操作一直占着库。就这样算了的话，新的名字会登记成另一条，原来的就再也对不过来了
                Log.Information(ex, "核对登记过的来源时写不进库里，再核对一次: {Path}", folder);
                await Task.Delay(1000, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Warning(ex, "没能核对登记过的来源是不是换过名字: {Path}", folder);
                return null;
            }
    }

    /// <summary>
    /// 上次没识别成，这次扫描又看不到的来源，等文件夹恢复之后看得到了再试一次。没有在监视的不管。
    /// 挂载点里放着别的东西时扫描会正常结束，看不出存储没有接上，它们不记下来就会漏掉。
    /// </summary>
    internal void RetryWhenSeen(string folder, IEnumerable<int> unseen)
    {
        if (!_activeMonitors.TryGetValue(SourceDiscovery.Normalize(folder), out var context)) return;
        context.Unseen = [.. unseen];
        if (context.Unseen.Count == 0) return;
        // 扫描看过之后、记下来之前可能刚好恢复，马上再看一遍，两边都错过的话就要等到下一次恢复了
        _ = ScanAsync(folder, async c =>
        {
            using var scope = scopes.CreateScope();
            await RetryUnseenAsync(c, scope.ServiceProvider);
        });
    }

    /// <summary>正在排队、正在识别的位置。大小写不一样的不算，Windows 上也是：排队的时候只改了大小写的，原来的写法轮到时不登记，现在的写法还要提交。</summary>
    internal static HashSet<string> FindQueued(IServiceProvider services)
    {
        var tasks = services.GetRequiredService<TaskMetadataStore>();
        return tasks.GetActiveTaskIds().Select(id => tasks.Find(id)?.Task).OfType<SingleSourceIdentificationTask>().Select(task => task.SourcePath).ToHashSet();
    }

    /// <returns>已经在排队的位置，包括刚刚提交的。</returns>
    private async Task<HashSet<string>> RetryUnseenAsync(FolderMonitor context, IServiceProvider services)
    {
        // 断开之前就在排队的还会轮到，再交一次的话会多查一遍站点
        var queued = FindQueued(services);
        if (context.Unseen is not { Count: > 0 } unseen) return queued;
        var files = services.GetRequiredService<FilesService>();
        var since = discovery.Now;
        // 期间已经有了结果，或者被用户移除的，不在上次没识别成的里面了。看磁盘又要一会儿，提交之前再确认一次
        foreach (var source in (await files.FindFailedAsync(context.FolderPath, source => unseen.Contains(source.Id), context.Token)).Seen)
        {
            if (queued.Add(source.FullPath) && await files.IdentifyDiscoveredAsync(source.FullPath, context.Options, since, source) != null) context.RecordSubmission();
            context.MarkRetried(source.Id);
        }
        return queued;
    }

    /// <summary>
    /// 监控目录内的改名或移动：先让库记录跟随到新路径。原路径没有记录、或新路径已被占用时，
    /// 这个路径本身退回到“旧路径缺失 + 新路径新增”两条独立流程；改名的是文件夹时，
    /// 里面单独登记的来源此时已经由 MoveAsync 跟随到新路径。
    /// </summary>
    private async Task OnFileRenamedAsync(Renaming renaming, FolderMonitor context)
    {
        // 先让出系统监听器的回调线程。SQLite 的异步调用实际是同步执行的，写锁被占用时会等上很久，
        // 回调线程被堵住期间系统的事件缓冲区会溢出，后面的改名就收不到了。
        var since = discovery.Tick();
        await Task.Yield();
        var place = renaming.Watch!.Place!;
        renaming.IsStarted = true;
        var hasWaited = !await LookAsync(renaming, context, CancellationToken.None);
        if (!hasWaited) context.Forget(renaming);
        else if (!context.TryTrack(() => LookAgainAsync(renaming, context))) renaming.Conclude(null); // 正在停止，不等它恢复了
        // 改名的那一个自己读不到时一直等到有结论。只是里面有来源读不到时，不用等它们
        var moved = await renaming.Conclusion.WaitAsync(context.Token);
        var (oldPath, newPath) = (renaming.OldPath, renaming.Path);
        if (moved == null)
        {
            place.Release(newPath, place.FindTaken(newPath)); // 扫描先列到的，监视可能已经收下、提交过了，可是还没有结论的时候识别都跳过了。现在要重新来过，不能当作没有变过
            await Task.WhenAll(OnFileDeletedAsync(oldPath, context), OnArrivedAsync(new(newPath, since, MayBeOld: true, IsNoticed: true), context, place));
            return;
        }

        // 等的时候记录还占着原来的名字，那里又放进来的另一部看着像登记过的。有通知的正等着这次改名，没有的（监听断过，网络盘上别的电脑放进来的）没有别的机会了。整理用的架子也可能改成了这个名字
        if (hasWaited)
        {
            place.Release(oldPath, place.FindTaken(oldPath)); // 等的时候可能已经收下、提交过了，那时识别看到的是登记过的。两边谁先来都要再识别一次
            _ = context.TrackAsync(() => OnArrivedAsync(new(oldPath, since, MayBeOld: true, Takes: place.Takes), context, place));
        }
        if (moved != SourceState.Unidentified) place.MarkSeen(newPath, isTaken: true, renaming.Taken); // 没有匹配上的，下面再识别的时候才算收下
        context.RecordActivity();
        Log.Information("媒体源已改名，库记录跟随到新路径: {OldPath} -> {NewPath}", oldPath, newPath);
        try
        {
            var reporter = progress.CreateProgressReporter(context.TaskId, context.TaskId, taskType: TaskType.FolderMonitor);
            if (reporter != null) await reporter.InfoAsync("媒体源已改名，库记录已跟随到新路径", 0, newPath);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "记录改名事件失败");
        }

        // 此前没匹配上的来源换了名字，值得按新名字再识别一次。已入库和待确认的保持原样。
        if (moved == SourceState.Unidentified) await OnArrivedAsync(new(newPath, since, MayBeOld: false), context, place);
        else if (renaming.Taken is { } taken) await KeepLookingAsync(newPath, taken, context, place);
    }

    /// <summary>收下之后还在看着的改了名，记录已经跟过来了。下载工具写完之后才改成真正的名字，再识别一次的可能已经提交了，按原来的名字找不到，先换成现在的，再接着看。</summary>
    private async Task KeepLookingAsync(string path, FileStabilityChecker.Taken taken, FolderMonitor context, WatchedFolder place)
    {
        await RefreshSeenAsync(path, context);
        await LookLaterAsync(path, taken, context, place);
    }

    /// <summary>见 <see cref="SourceService.RefreshSeenAsync"/>。</summary>
    private async Task<bool> RefreshSeenAsync(string path, FolderMonitor context)
    {
        using var scope = scopes.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<SourceService>().RefreshSeenAsync(path, context.Token);
    }

    /// <summary>核对一次，让库记录跟随到新路径。</summary>
    /// <param name="ct">刚收到通知的不能取消，退出程序或者停止监控之后就没有机会了。停止时最多等它 10 秒。</param>
    /// <param name="isHeld">已经占满了改记录的名额，见 <see cref="FolderMonitor.HoldAsync"/>。</param>
    /// <returns>都有了结论，不用再看。暂时有读不到的为 false，见 <see cref="LookAgainAsync"/>。</returns>
    private async Task<bool> LookAsync(Renaming renaming, FolderMonitor context, CancellationToken ct, bool isHeld = false)
    {
        if (!isHeld) await context.EnterMoveAsync(ct);
        try
        {
            await renaming.Turn.WaitAsync(ct);
            try { return await LookCoreAsync(renaming, context, ct); }
            finally { renaming.Turn.Release(); }
        }
        finally { if (!isHeld) context.LeaveMove(); }
    }

    private async Task<bool> LookCoreAsync(Renaming renaming, FolderMonitor context, CancellationToken ct)
    {
        try
        {
            if (renaming.IsFinished) return true;
            // 改的是那个文件夹里的，现在换成了别的，等它回来再看
            var place = renaming.Watch?.Place;
            async Task<bool> IsHereAsync() => place == null || await context.IsAtAsync(place, ct);
            if (!renaming.IsOpen && context.Renamings.Any(r => r.IsOpen && r.Concerns(renaming.Path))) return false; // 又改过名，等那一次先改好
            SourceState? moved = null;
            Renaming.Look look;
            while (true)
            {
                if (!await IsHereAsync()) return false;
                look = renaming.LookNow() with { IsHere = IsHereAsync, Recognises = place == null ? null : place.Recognises };
                using var scope = scopes.CreateScope();
                var services = scope.ServiceProvider;
                // 与扫描、新增事件共用同一路径的识别窗口，避免移动和识别同时改写新路径的来源记录。已经开始的要做完
                moved = await services.GetRequiredService<SourceDiscovery>().RunAsync(look.Path,
                    () => services.GetRequiredService<SourceService>().MoveAsync(renaming.OldPath, renaming.NewPath, CancellationToken.None, look), ct) ?? moved;
                // 马上又改了一次名的，磁盘上已经没有这个名字了，通知却可能还在路上
                if (look.IsMissing && renaming.Watch is { IsOver: false }) await Task.Delay(storage.HasLooseNotices ? 1000 : 300, ct);
                if (look.IsOutdated) continue;
                // 监视文件夹自己没有接上，或者刚刚换成了别的时，系统对里面的东西回答的也是没有这个名字，所以都再看一眼
                var isHere = moved != null || await IsHereAsync();
                if (isHere && look.IsMissing)
                {
                    var (answered, now) = await storage.ReadAsync(context.FolderPath,
                        () => SourcePresence.CanInspect(context.FolderPath, out _) || context.IsIntact ? SourcePresence.Probe(look.Path) : PathState.Unknown, ct, patient: true);
                    if (answered && now == PathState.Present) continue; // 刚才正好断开了一下，或者删掉之后马上又放进来同名的
                    isHere = answered && now == PathState.Missing;
                }
                if (!isHere) look.Unread.Add(look.Path);
                break;
            }
            if (!look.Unread.Contains(look.Path)) renaming.Conclude(moved);
            if (look.Unread.IsEmpty) return true;
            Log.Information("改名之后有 {Count} 个位置暂时读不到，恢复之后再核对: {OldPath} -> {NewPath}", look.Unread.Count, renaming.OldPath, look.Path);
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException { SqliteErrorCode: SqliteBusy } && !context.Token.IsCancellationRequested)
        {
            // 看的时候正好断开了，或者别的操作占着库、一直没能写进去，都和没有答复一样
            Log.Information(ex, "改名之后暂时读不到或者写不进库里，过一会儿再核对: {OldPath} -> {NewPath}", renaming.OldPath, renaming.Path);
            return false;
        }
        catch (Exception ex) when (!context.Token.IsCancellationRequested)
        {
            Log.Warning(ex, "来源改名后更新库记录失败，按新增文件处理: {Path}", renaming.Path);
            renaming.Conclude(null);
            return renaming.IsFinished;
        }
    }

    private const int SqliteBusy = 5; // SQLITE_BUSY

    /// <summary>系统的改名通知只有一次，存储恰好没有答复的要等它恢复了再核对，否则记录会一直留在旧路径上。</summary>
    private async Task LookAgainAsync(Renaming renaming, FolderMonitor context)
    {
        try
        {
            var wait = storage.RetryAfter;
            do
            {
                await Task.Delay(wait, context.Token);
                wait = wait * 2 < storage.MaxRetryAfter ? wait * 2 : storage.MaxRetryAfter;
            } while (!await LookAsync(renaming, context, context.Token));
        }
        finally
        {
            context.Forget(renaming);
            renaming.Conclude(null);
        }
    }

    /// <summary>
    /// 通知不太准的系统上，改名可能只说了一半，提到过的名字要安静几秒才核对，见 <see cref="FolderMonitor.WhenCheckedAsync"/>。用户自己识别、添加的也等它核对完，记录可能正要跟过来。
    /// 只有提到过这个位置，又有登记过的不知道改成了什么的时候才等。知道是谁变成了谁的，登记之前会逐条对，见 <see cref="SourceService.FindBeingRenamedAsync(IEnumerable{string}, CancellationToken)"/>。
    /// </summary>
    /// <returns>等了很久还没有核对完时为 false：存储没有答复，或者别的位置正在识别，还轮不到。</returns>
    internal async Task<bool> WaitUntilCheckedAsync(string path, SourceService sources, CancellationToken ct)
    {
        foreach (var context in _activeMonitors.Values.Where(m => SourcePresence.MayBeInside(m.FolderPath, path))) // 用户给的写法可能不一样，多等一会儿没有关系
        {
            if (storage.HasLooseNotices && !context.IsSeen(path)) await Task.Delay(1000, ct); // 刚刚才出现的，通知可能还在路上，和扫描时一样
            if (context.WhenCheckedAsync() is not { IsCompleted: false } check || context.FindMentionedWith(path) is not { Count: > 0 } names || !await sources.IsAnyRegisteredAsync(context.FolderPath, names, ct)) continue;
            if (await Task.WhenAny(check, Task.Delay(TimeSpan.FromSeconds(5) + storage.PatientLimit, ct)) != check) return false; // 最多五秒之后开始核对
        }
        return true;
    }

    /// <summary>
    /// 扫描觉得不像作品的文件夹里，还没有看过的也要识别：刚加进监视列表的文件夹里的，断开期间放进来的。没有在监视的不管。
    /// 存储刚刚接上、监视还没有发现时也不管，这时分不出哪些是后来放进来的，重新监听之后自己会补扫。
    /// </summary>
    /// <param name="scanned">开始扫描时监听着的，见 <see cref="FindWatched"/>。扫描到一半换成了别的文件夹时，看到的不知道是哪一个里面的，不算数。</param>
    /// <param name="taken">扫描收下的，也算看过了。</param>
    /// <param name="others">不像作品的文件夹。</param>
    /// <param name="since">扫描是什么时候开始的。</param>
    /// <param name="writing">收下的里面刚刚还变过的，见 <see cref="StorageProbe.IsRecent"/>。开始监视时就在那里的，多半也没有写完。</param>
    internal async Task CheckScannedAsync(string folder, WatchedFolder? scanned, IEnumerable<string> taken, IEnumerable<string> others, long since, CancellationToken ct, IEnumerable<string>? writing = null)
    {
        if (scanned == null || !_activeMonitors.TryGetValue(SourceDiscovery.Normalize(folder), out var context)) return;
        if (storage.HasLooseNotices)
        {
            // 刚改了名的，列出来的是新的名字，通知可能还在路上，也可能没有说全。等记录都跟过来，不然新的名字会登记成另一条
            await Task.Delay(1000, ct);
            await context.WhenCheckedAsync().WaitAsync(ct);
        }
        if (!await context.IsAtAsync(scanned, ct)) return;
        using var scope = scopes.CreateScope();
        var sources = scope.ServiceProvider.GetRequiredService<SourceService>();
        // 扫描不等写完。后来放进来、监视自己还没有看过的，再由它等写完了看一次。不能只等通知：网络盘上别的电脑放进来的没有，正在等着的也可能随着存储断开丢掉了
        var renamed = context.Renamings.Where(r => r.IsOpen).Concat(context.Doubts).Select(r => r.OldPath).ToHashSet(SourceDiscovery.PathComparer); // 记录还占着原来的名字，那里又放进来的另一部，跟走之后也要识别
        renamed.UnionWith(await sources.FindBeingRenamedAsync(taken, ct)); // 有了结论之后自己会接着识别
        scanned.MarkWriting(writing ?? []); // 之后接着写，系统不一定会再通知
        foreach (var path in taken.Where(path => !renamed.Contains(path)))
            if (scanned.MarkScanned(path, since) is { } takes) _ = context.TrackAsync(() => OnArrivedAsync(new(path, since, MayBeOld: false, Takes: takes), context, scanned));
        var unsettled = others.Where(path => !scanned.IsOld(path)).ToArray();
        if (unsettled.Length == 0) return;
        // 以前收下过的，登记好了或者还在排队的不用再收
        var (queued, known) = (FindQueued(scope.ServiceProvider), await sources.FindSettledAsync(unsettled, ct));
        foreach (var path in unsettled.Where(path => !queued.Contains(path) && !known.ContainsKey(path)))
            _ = context.TrackAsync(() => OnArrivedAsync(new(path, since, MayBeOld: false), context, scanned));
    }

    /// <summary>这个位置上现在监听着的文件夹。没有在监视，或者正在等它恢复时为空。</summary>
    internal WatchedFolder? FindWatched(string folder) =>
        _activeMonitors.TryGetValue(SourceDiscovery.Normalize(folder), out var context) && context.Current is { IsOver: false } watch ? watch.Place : null;

    private async Task OnFileDeletedAsync(string filePath, FolderMonitor context)
    {
        try
        {
            // 原子替换、重命名和挂载点断开都可能先触发 Deleted。
            await Task.Delay(300, context.Token);
            if (await storage.ReadAsync(filePath, () => Path.Exists(filePath), context.Token) is (true, true)) return;

            context.RecordActivity();
            var reporter = progress.CreateProgressReporter(context.TaskId, context.TaskId,
                taskType: TaskType.FolderMonitor);
            await reporter.WarningAsync("媒体源暂不可用，已保留库记录", currentItem: filePath);
        }
        catch (OperationCanceledException) when (context.Token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Log.Error(ex, "记录媒体源缺失事件失败");
        }
    }
}
