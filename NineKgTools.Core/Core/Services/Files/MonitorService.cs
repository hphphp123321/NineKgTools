using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Models.Tasks;
using NineKgTools.Core.Services.Progress;
using NineKgTools.Core.Services.Source;
using NineKgTools.Core.Services.Tasks;
using NineKgTools.Core.Services.Tasks.IdentificationTasks;
using Serilog;

namespace NineKgTools.Core.Services.Files;

/// <summary>按规范化路径注册监控，停止时等待该次注册的监听、补扫和文件回调全部结束。</summary>
public sealed class MonitorService(TaskProgressService progress, IServiceScopeFactory scopes, StorageProbe storage, SourceDiscovery discovery) : IDisposable, IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, FolderMonitor> _activeMonitors = new(SourceDiscovery.PathComparer);
    private readonly object _lifecycle = new();
    // 没能进行的扫描，等文件夹读得到了补上。AfterRecovery 的进行过，但是什么都没有找到，断开再恢复之后才补
    private readonly Dictionary<string, (Func<FilesService, Task> Scan, bool AfterRecovery)> _missed = new(SourceDiscovery.PathComparer);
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
            var context = new FolderMonitor(folderPath, taskId, options, storage, isNew);

            // 注册和应用停机共用一个入口，避免补扫任务在停机后重新启动监控。锁里只登记：开始监听要访问磁盘，
            // 断开的网络盘可能一直不返回，这时别的文件夹还要能启动和停止，程序也要能退出。
            lock (_lifecycle)
            {
                if (_shutdown || !_activeMonitors.TryAdd(folderPath, context)) return false;
            }
            await context.StartAsync(
                async (path, watch) => await OnArrivedAsync(new(path, Since: null, MayBeOld: false), context, await watch.WhenBegun.WaitAsync(context.Token) ?? context.Place),
                path => OnFileDeletedAsync(path, context),
                renaming => OnFileRenamedAsync(renaming, context),
                () => AlignCoreAsync(context), () => ReconcileCoreAsync(context, recovered: true), isReady);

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
        try
        {
            Log.Debug("检测到新文件/文件夹: {FilePath}，等待写入完成...", filePath);
            // 等的时候删掉、又放进来同名的，就不是早就在那里的那一个了，所以每次都现看
            bool IsOld() => arrival.MayBeOld && place.HasSeen(filePath);

            for (var tries = 1; ; tries++)
            {
                var stability = await place.StabilityChecker.WaitAsync(filePath, IsOld, context.Token);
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

            // 早就在那里的和扫描用同样的规则：没有直接放着媒体文件的文件夹（例如按年份整理的架子）不是作品。读不到时为空
            async Task<bool?> IsSourceAsync()
            {
                try
                {
                    using var looking = scopes.CreateScope();
                    var files = looking.ServiceProvider.GetRequiredService<FilesService>();
                    var (answered, isSource) = await storage.ListAsync(filePath, () => files.IsValidMediaSource(filePath) &&
                        (!IsOld() || !Directory.Exists(filePath) || BatchSourceIdentificationTask.IsWorkFolder(filePath)), context.Token);
                    return answered ? isSource : null;
                }
                catch (IOException ex)
                {
                    Log.Debug(ex, "暂时看不出是不是媒体源: {FilePath}", filePath);
                    return null;
                }
            }

            Log.Information("文件夹监控检测到新媒体源: {FilePath}", filePath);

            // 提交识别任务
            context.Token.ThrowIfCancellationRequested();
            using var scope = scopes.CreateScope();
            var taskId = await scope.ServiceProvider.GetRequiredService<FilesService>().IdentifyDiscoveredAsync(filePath, context.Options, arrival.Since ?? discovery.Now);
            place.MarkSeen(filePath, isTaken: true);
            if (taskId == null)
            {
                Log.Information("用户刚刚移除了这个来源，不再识别: {FilePath}", filePath);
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
        }
        catch (OperationCanceledException)
        {
            Log.Debug("文件处理被取消: {FilePath}", filePath);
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

    private async Task ReconcileCoreAsync(FolderMonitor context, bool recovered)
    {
        var since = discovery.Now;
        // 存储恢复了，先让等着的改名有结论。新的名字先被当成没见过的作品登记的话，原来的记录就跟不过去了
        var renamings = context.Renamings;
        var renamed = renamings.Where(r => r.IsOpen).ToArray();
        foreach (var started in renamings.Where(r => r.IsStarted).GroupBy(r => r.IsOpen).OrderByDescending(group => group.Key))
            await Task.WhenAll(started.Select(r => LookAsync(r, context, context.Token, isHeld: recovered)));
        if (recovered) await AlignCoreAsync(context);
        // 上次断开时还在等的接着等。登记过的来源刚改了名、还没有按新名字识别过的也在里面，下面的只看登记过没有，会漏掉它们
        var place = context.Place;
        foreach (var arrival in place.TakeLeft()) _ = context.TrackAsync(() => OnArrivedAsync(arrival, context, place));
        if (await ScanMissedCoreAsync(context, recovered)) return; // 扫描会收下现有的全部内容，不用再逐个补交
        if (context.Current == null) return; // 还没有开始监听，开始之后会补扫
        var ct = context.Token;
        using var scope = scopes.CreateScope();
        var sources = scope.ServiceProvider.GetRequiredService<SourceService>();
        var (answered, entries) = await storage.ListAsync(context.FolderPath, () => StorageProbe.Reporting(Directory.EnumerateFileSystemEntries(context.FolderPath)).ToArray(), ct);
        if (!answered) throw new IOException("监控目录所在的存储没有答复");
        var queued = await RetryUnseenAsync(context, scope.ServiceProvider);
        queued.UnionWith(renamed.Select(r => r.Path)); // 改名的有了结论之后，自己会接着识别
        foreach (var paths in entries!.Where(path => !queued.Contains(path)).Chunk(256))
        {
            ct.ThrowIfCancellationRequested();
            var known = await sources.FindSettledAsync(paths, ct);
            foreach (var path in paths)
                if (!known.TryGetValue(path, out var isSettled)) _ = context.TrackAsync(() => OnArrivedAsync(new(path, since, MayBeOld: true), context, place));
                else if (!isSettled) _ = context.TrackAsync(() => OnArrivedAsync(new(path, since, MayBeOld: false), context, place)); // 登记过的，不用再看像不像作品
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
        if (!_activeMonitors.TryGetValue(SourceDiscovery.Normalize(folder), out var context)) await FollowUnnoticedAsync(folder, null, ct);
        else await context.TrackAsync(() => context.HoldAsync(() => again || context.Status.IsRecovering ? AlignCoreAsync(context) : Task.CompletedTask, context.Token)).WaitAsync(ct);
    }

    private async Task AlignCoreAsync(FolderMonitor context)
    {
        var (since, place) = (discovery.Now, context.Place);
        var (moved, renamed) = await FollowUnnoticedAsync(context.FolderPath, context, context.Token);
        context.EndHold(hasMoved: moved > 0);
        foreach (var path in renamed) _ = context.TrackAsync(() => OnArrivedAsync(new(path, since, MayBeOld: false), context, place));
    }

    private async Task<(int Moved, IReadOnlyList<string> Renamed)> FollowUnnoticedAsync(string folder, FolderMonitor? context, CancellationToken ct)
    {
        folder = SourceDiscovery.Normalize(folder);
        // 改名还没有处理完的由它们自己去跟，里面单独监视着的文件夹由那一个去对
        var elsewhere = (context?.Renamings ?? []).Where(r => !r.IsFinished).SelectMany(r => new[] { r.OldPath, r.NewPath, r.Path })
            .Concat(_activeMonitors.Keys.Where(other => !SourceDiscovery.PathComparer.Equals(other, folder) && SourcePresence.IsInside(folder, other))).ToHashSet(SourceDiscovery.PathComparer);
        try
        {
            using var scope = scopes.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<UnnoticedRenames>().FollowAsync(folder, path => elsewhere.Any(other => SourcePresence.IsInside(other, path)), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning(ex, "没能核对登记过的来源是不是换过名字: {Path}", folder);
            return (0, []);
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

    /// <returns>已经在排队的位置，包括刚刚提交的。</returns>
    private async Task<HashSet<string>> RetryUnseenAsync(FolderMonitor context, IServiceProvider services)
    {
        // 断开之前就在排队的还会轮到，再交一次的话会多查一遍站点
        var tasks = services.GetRequiredService<TaskMetadataStore>();
        var queued = tasks.GetActiveTaskIds().Select(id => tasks.Find(id)?.Task).OfType<SingleSourceIdentificationTask>().Select(task => task.SourcePath).ToHashSet(SourceDiscovery.PathComparer);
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
        var since = discovery.Now;
        await Task.Yield();
        renaming.IsStarted = true;
        if (await LookAsync(renaming, context, CancellationToken.None)) context.Forget(renaming);
        else if (!context.TryTrack(() => LookAgainAsync(renaming, context))) renaming.Conclude(null); // 正在停止，不等它恢复了
        // 改名的那一个自己读不到时一直等到有结论。只是里面有来源读不到时，不用等它们
        var moved = await renaming.Conclusion.WaitAsync(context.Token);
        var (oldPath, newPath) = (renaming.OldPath, renaming.Path);
        var place = await renaming.Watch!.WhenBegun.WaitAsync(context.Token) ?? context.Place;
        if (moved == null)
        {
            await Task.WhenAll(OnFileDeletedAsync(oldPath, context), OnArrivedAsync(new(newPath, Since: null, MayBeOld: true), context, place));
            return;
        }

        place.MarkSeen(newPath, isTaken: true);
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
            do
            {
                if (!await IsHereAsync()) return false;
                look = renaming.LookNow() with { IsHere = IsHereAsync };
                using var scope = scopes.CreateScope();
                var services = scope.ServiceProvider;
                // 与扫描、新增事件共用同一路径的识别窗口，避免移动和识别同时改写新路径的来源记录。已经开始的要做完
                moved = await services.GetRequiredService<SourceDiscovery>().RunAsync(look.Path,
                    () => services.GetRequiredService<SourceService>().MoveAsync(renaming.OldPath, renaming.NewPath, CancellationToken.None, look), ct) ?? moved;
            } while (look.IsOutdated);
            // 监视文件夹自己没有接上，或者刚刚换成了别的时，系统对里面的东西回答的也是没有这个名字。都接着的再看一眼，刚才可能正好断开了一下
            if (moved == null && !await IsHereAsync() || look.IsMissing &&
                !(await storage.ReadAsync(context.FolderPath, () => (SourcePresence.CanInspect(context.FolderPath, out _) || context.IsIntact) && SourcePresence.Probe(look.Path) == PathState.Missing, ct, patient: true)).Value)
                look.Unread.Add(look.Path);
            if (!look.Unread.Contains(look.Path)) renaming.Conclude(moved);
            if (look.Unread.IsEmpty) return true;
            Log.Information("改名之后有 {Count} 个位置暂时读不到，恢复之后再核对: {OldPath} -> {NewPath}", look.Unread.Count, renaming.OldPath, look.Path);
            return false;
        }
        catch (Exception ex) when (!context.Token.IsCancellationRequested)
        {
            Log.Warning(ex, "来源改名后更新库记录失败，按新增文件处理: {Path}", renaming.Path);
            renaming.Conclude(null);
            return renaming.IsFinished;
        }
    }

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

    /// <summary>刚改了名，还没有结论的位置。要等它们的记录跟过来，扫描时不能当成新的作品。</summary>
    internal HashSet<string> FindBeingRenamed() =>
        _activeMonitors.Values.SelectMany(m => m.Renamings).Where(r => r.IsOpen).Select(r => r.Path).ToHashSet(SourceDiscovery.PathComparer);

    /// <summary>
    /// 扫描觉得不像作品的文件夹里，还没有看过的也要识别：刚加进监视列表的文件夹里的，断开期间放进来的。没有在监视的不管。
    /// 存储刚刚接上、监视还没有发现时也不管，这时分不出哪些是后来放进来的，重新监听之后自己会补扫。
    /// </summary>
    /// <param name="scanned">开始扫描时监听着的，见 <see cref="FindWatched"/>。扫描到一半换成了别的文件夹时，看到的不知道是哪一个里面的，不算数。</param>
    /// <param name="taken">扫描收下的，也算看过了。</param>
    /// <param name="others">不像作品的文件夹。</param>
    /// <param name="since">扫描是什么时候开始的。</param>
    internal async Task CheckScannedAsync(string folder, WatchedFolder? scanned, IEnumerable<string> taken, IEnumerable<string> others, long since, CancellationToken ct)
    {
        if (scanned == null || !_activeMonitors.TryGetValue(SourceDiscovery.Normalize(folder), out var context) || !await context.IsAtAsync(scanned, ct)) return;
        foreach (var path in taken) scanned.MarkSeen(path, isTaken: true);
        foreach (var path in others.Where(path => !scanned.HasSeen(path))) _ = context.TrackAsync(() => OnArrivedAsync(new(path, since, MayBeOld: false), context, scanned));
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
