using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Models.Tasks;
using NineKgTools.Core.Models.Tasks.Diagnostics;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Images;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Progress;
using NineKgTools.Core.Services.Source;
using NineKgTools.Core.Services.Tasks.Diagnostics;
using NineKgTools.Core.Services.Tasks.Interfaces;
using Serilog;

namespace NineKgTools.Core.Services.Tasks.IdentificationTasks;

/// <summary>
/// 单媒体源识别任务 - 处理单个媒体源（文件或文件夹）
/// </summary>
public class SingleSourceIdentificationTask : IExecutableTask
{
    private readonly IServiceScopeFactory _serviceScopeFactory;
    private string _filePath; // 识别期间改了名的换成新的
    private SavedSource? _saved; // 刚刚写进库里、还没有再看一眼的，见 FilesService.SettleAsync
    private readonly IdentificationOptions? _options;

    public string TaskId { get; }
    public string TaskName { get; }
    public TaskType TaskType => TaskType.SingleSourceIdentification;
    public string? Description => $"识别文件: {Path.GetFileName(_filePath)}";
    public TaskPriority Priority { get; set; }

    public string? ParentTaskId { get; set; }

    internal string SourcePath => _filePath;
    internal bool IsDiscovery { get; init; }
    internal bool SkipKnownUnmatched { get; init; }
    internal int? ExpectedUnidentifiedId { get; set; }

    /// <summary>
    /// 这个路径上的来源在提交时的样子。没有指定时，以第一次执行时读到的为准。之后用户可能把它移除、改选了别的结果，
    /// 同一路径也可能登记成了新的来源，排队的和重试的都不能再碰：移除的会被加回来，改选的会被盖掉，重新登记的归登记它的操作处理。
    /// </summary>
    internal SourceBaseline? Baseline { get; set; }

    /// <summary>扫描时读不到这个文件夹，还不知道里面有没有媒体文件。读得到之后先看一眼，不是作品的不识别，仍然读不到的也不登记。</summary>
    internal bool IsUnchecked { get; init; }

    /// <summary>
    /// 什么时候开始扫描的，或者监控什么时候发现它的。这之后别的任务已经问过站点、没有匹配上，内容也没有变过的，不再问一遍，见 <see cref="SourceDiscovery.IsAskedSince"/>。
    /// 扫描一次派发很多任务，不逐个查库，也用它当作 <see cref="SourceBaseline.Moment"/>：轮到之前用户移除或丢弃过的不再识别，否则过几分钟又会回来。
    /// </summary>
    internal long? RequestedAt { get; init; }

    /// <summary>请求的时候旁边有些什么，见 <see cref="Files.Trail"/>。监视发现的没有，轮到的时候再看。识别期间改了名的，照新的名字再识别时接着用。</summary>
    internal Trail? Trail { get; set; }

    public SingleSourceIdentificationTask(
        IServiceScopeFactory serviceScopeFactory,
        string filePath,
        IdentificationOptions? options = null,
        TaskPriority priority = TaskPriority.Normal)
    {
        _serviceScopeFactory = serviceScopeFactory;
        _filePath = filePath;
        _options = options;
        Priority = priority;
        TaskId = Guid.NewGuid().ToString();
        TaskName = $"识别: {Path.GetFileName(filePath)}";
    }
    
    public async Task<TaskResult> ExecuteAsync(IProgressReporter progressReporter, CancellationToken cancellationToken = default)
    {
        var startTime = DateTime.UtcNow;

        // 开启识别诊断作用域：从这里起所有 WebsiteService / IWebsite 实现的调用都会向此 diagnostics 上报
        var diagnostics = new IdentificationDiagnostics
        {
            SourcePath = _filePath,
            StartTime = startTime,
            Reporter = progressReporter, // Search 类等深处代码可通过 IdentificationDiagnosticsContext.DebugAsync 写日志
        };
        using var diagScope = IdentificationDiagnosticsContext.BeginScope(diagnostics);
        AttachDiagnosticsToProgress(diagnostics);

        try
        {
            await using var scope = _serviceScopeFactory.CreateAsyncScope();
            var outcome = await ProcessAsync(scope.ServiceProvider, progressReporter, cancellationToken);
            if (!IsDiscovery && outcome is IdentificationOutcome.Skipped { Reason: var why }) outcome = new IdentificationOutcome.Unavailable(why + "。"); // 用户自己点的，结果没有留下，不能算成功
            diagnostics.EndTime = DateTime.UtcNow;
            var data = new Dictionary<string, object>
            {
                ["filePath"] = _filePath,
                ["identificationDiagnostics"] = diagnostics,
                ["outcome"] = outcome.GetType().Name
            };
            TaskResult result;
            if (outcome.FailureReason is { } reason)
            {
                diagnostics.OverallFailureReason = reason;
                await progressReporter.FailAsync(reason);
                result = TaskResult.CreateFailure(TaskId, TaskName, reason);
                result.Retryable = outcome is IdentificationOutcome.SitesFailed;
                result.FailedItems = 1;
            }
            else
            {
                string message;
                if (outcome is IdentificationOutcome.Existing existing)
                {
                    // 已入库的作品不重新查询站点。用户要求忽略缓存重新扫描时，缺失的图片可以按原地址重新下载。
                    var redownload = _options is { Strategy: not IdentificationStrategy.CacheOnly } and
                        ({ SkipCache: true } or { Strategy: IdentificationStrategy.ForceRefresh });
                    await scope.ServiceProvider.GetRequiredService<ImageService>()
                        .RestoreImagesAsync(existing.MediaId, redownload, cancellationToken);
                    data["mediaId"] = existing.MediaId;
                    data["title"] = existing.Title;
                    data["mediaType"] = existing.MediaType;
                    message = $"已入库，保留原记录: {existing.Title}";
                }
                else if (outcome is IdentificationOutcome.KnownUnmatched known)
                {
                    data["sourceId"] = known.SourceId;
                    message = "此前未匹配到结果，不再重复查询。可在待识别列表中手动识别，或对文件夹重新扫描";
                }
                else if (outcome is IdentificationOutcome.Skipped skipped)
                {
                    message = skipped.Reason;
                }
                else if (outcome is IdentificationOutcome.Pending pending)
                {
                    var preview = pending.Preview;
                    data["sourceId"] = preview.Source!.Id;
                    data["mediaId"] = 0;
                    data["title"] = preview.Title;
                    data["mediaType"] = preview.GetType().Name;
                    message = pending.IsUnread ? $"{UnreadNotice}: {preview.Title}" : pending.HasLeft ? $"{LeftNotice}: {preview.Title}" : $"已保留待确认结果: {preview.Title}";
                }
                else
                {
                    var draft = ((IdentificationOutcome.Matched)outcome).Draft;
                    var preview = draft.Preview;
                    data["sourceId"] = draft.Source.Id;
                    data["mediaId"] = preview.Id;
                    data["title"] = preview.Title;
                    data["mediaType"] = preview.GetType().Name;
                    data["outcome"] = draft.MovedFrom != null ? "Relinked" : draft.Source.InDatabase ? "Imported" : "Pending";
                    message = draft.MovedFrom != null ? $"来源已移动，原记录已跟随到新路径: {preview.Title}"
                        : draft.Source.InDatabase ? $"已入库: {preview.Title}"
                        : outcome.HasLeft ? $"{LeftNotice}: {preview.Title}"
                        : draft.Match is { IsCertain: false } match ? $"{match.UncertainReason}，已放进待入库等你确认: {preview.Title}"
                        : $"已暂存待确认: {preview.Title}";
                }
                await progressReporter.CompleteAsync(message, 1, 0);
                result = TaskResult.CreateSuccess(TaskId, TaskName, message, 1);
            }
            result.StartTime = startTime;
            result.ResultData = data;
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            diagnostics.EndTime = DateTime.UtcNow;
            diagnostics.OverallFailureReason = "任务被取消";
            throw;
        }
        catch (Exception ex)
        {
            diagnostics.EndTime = DateTime.UtcNow;
            diagnostics.OverallFailureReason = ex is OperationCanceledException ? "任务被取消" : $"识别异常: {ex.Message}";
            Log.Error(ex, "文件识别任务执行失败: {Path}", _filePath);
            await progressReporter.FailAsync($"识别异常: {ex.Message}", ex);

            var errorResult = TaskResult.CreateFailure(TaskId, TaskName, ex.Message, ex);
            // 重放旧任务会重新读取版本，进而覆盖用户刚刚替换或改名的候选。
            errorResult.Retryable = ex is not MediaConflictException;
            errorResult.StartTime = startTime;
            errorResult.FailedItems = 1;
            errorResult.ResultData = new Dictionary<string, object>
            {
                ["filePath"] = _filePath,
                ["identificationDiagnostics"] = diagnostics,
            };
            return errorResult;
        }
    }

    /// <summary>
    /// 把诊断对象通过 TaskProgressService 挂到 TaskProgress 上，让运行中查询任务详情时能拿到实时累积的诊断。
    /// </summary>
    private void AttachDiagnosticsToProgress(IdentificationDiagnostics diagnostics)
    {
        try
        {
            using var scope = _serviceScopeFactory.CreateScope();
            var progressService = scope.ServiceProvider.GetService<TaskProgressService>();
            progressService?.AttachDiagnostics(TaskId, diagnostics);
        }
        catch (Exception ex)
        {
            // 挂载失败不影响识别本身，只让运行中详情看不到实时诊断
            Log.Warning(ex, "挂载识别诊断到 TaskProgress 失败: {TaskId}", TaskId);
        }
    }

    private const string LeftNotice = "识别期间它改过名或者换过，已放进待入库等你核对";
    private const string UnreadNotice = "入库的时候读不了它的内容，看不出换过没有，已放进待入库等你核对";

    private async Task<IdentificationOutcome> ProcessAsync(IServiceProvider services, IProgressReporter reporter, CancellationToken ct)
    {
        await reporter.StartAsync($"识别媒体: {Path.GetFileName(_filePath)}", 1);
        var files = services.GetRequiredService<FilesService>();
        var discovery = services.GetRequiredService<SourceDiscovery>();
        var sources = services.GetRequiredService<SourceService>();
        // 识别期间改了名的，按新的名字再识别一次，又改了的就不再跟了。排队的时候改的名，那时还没有识别过，不算一次
        for (var (times, asked) = (0, 0); ; times++)
        {
            var outcome = await IdentifyWhenKnownAsync(isAlone: IsDiscovery || times > 0); // 用户自己点的不用等后台正在识别的
            if (outcome is not IdentificationOutcome.Renamed(var name, var before)) return outcome;
            if (before is not IdentificationOutcome.Unavailable) asked++;
            if (asked > 1 || times > 5) return new IdentificationOutcome.Unavailable("识别期间它又改了名，没有登记。请等它不再变化之后再试一次。");
            if (name == _filePath) await reporter.InfoAsync("识别期间它变过，再识别一次", 0, name); // 刚才没有了，去找新名字的时候又有了
            if ((name != _filePath || before is IdentificationOutcome.Unavailable { Found: not null }) && await FollowAsync(name, before) is { } conclusion) return conclusion; // 名字没有变的，是登记的那一条不在这里了
        }

        // 只扫描一次的，没有谁会来识别新的名字。登记过的记录先对过去，再从头识别一次。用户又扫描了一遍的，那边已经有任务了。
        // 用户自己点的，监视可能也收到了新的名字，可是选了哪个站点、哪个编号只有这里知道，那一边轮到时看得出已经有了结果
        async Task<IdentificationOutcome?> FollowAsync(string name, IdentificationOutcome before)
        {
            // 移除过的不能又加回来，所以时刻还是提交的时候。移除的是原来叫这个名字的另一个的除外，给那一个排的任务也不会再识别了
            var moment = await sources.FindSinceAsync(name, Baseline!.Moment, ct);
            if (IsDiscovery && moment == Baseline.Moment && MonitorService.FindQueued(services).Contains(name)) return new IdentificationOutcome.Skipped($"识别期间它改名为“{Path.GetFileName(name)}”，由另一个任务识别");
            if (name != _filePath) await reporter.InfoAsync($"识别期间它改名为“{Path.GetFileName(name)}”，按新的名字再识别一次", 0, name);
            await services.GetRequiredService<MonitorService>().AlignAsync(Path.GetDirectoryName(name)!, again: true, ct);
            // 改名之前就丢弃了的，不用再照新的名字识别
            if (before.Found?.Sight is { } sight)
            {
                Trail = sight.Trail.To(name);
                if (discovery.FindDismissedElsewhere(sight with { Trail = Trail }) != null) return new IdentificationOutcome.Unavailable(FilesService.SourceGone);
            }
            // 登记过的记录没有跟过去，多半是那里另外登记了一条，先对到一起。排队的时候改了名的还没有识别过，没有匹配上的那一条就算让给了后台识别的，用户选的也还要识别
            var isQueued = before is IdentificationOutcome.Unavailable;
            var known = Baseline.SourceId > 0 ? await files.ReadKnownAsync(Baseline.SourceId, before, IsDiscovery, Baseline.Moment, ct) : null;
            if (known != null && await SettleAsync(known) is { } settled && !isQueued) return settled;
            // 还是跟不过去：新的名字上登记的是另一个，或者里面换过了。用户自己点的，结果记在它自己那一条上，不另外登记。里面换过的，记的就是现在的了，再对一次就跟得过去
            if (!IsDiscovery && !isQueued && known != null && _filePath != name)
            {
                var outcome = await SaveAsync(files, before, reporter, ct, canImport: false);
                return Interlocked.Exchange(ref _saved, null) is { } replaced && await SettleAsync(replaced) is { } instead ? instead : outcome;
            }
            // 后台的重新看它现在的样子，已经有了结果的会保留。用户点的还和提交的时候比，那之后在新的名字上填好的不能盖掉。原来那一条没有跟过来、现在说的是另一个文件的，和没有登记过的一样
            if (IsDiscovery) (Baseline, ExpectedUnidentifiedId) = (await files.ReadBaselineAsync(name, ct), null);
            else if (Baseline.SourceId > 0 && await sources.FindPathAsync(Baseline.SourceId, ct) != name) (Baseline, ExpectedUnidentifiedId) = (Baseline with { SourceId = 0, Pending = null }, null);
            Baseline = Baseline with { Moment = moment };
            _filePath = name;
            return null;
        }

        // 识别的时候才收到改名的通知，要核对完才知道有没有记录跟过来，在那之前结果留不下来。后台的不用等，有了结论之后监视会再来识别。
        // 用户自己点的只有这里知道，等一等再识别一次。核对要占着这个位置，所以先让出来
        async Task<IdentificationOutcome> IdentifyWhenKnownAsync(bool isAlone)
        {
            for (var canWait = !IsDiscovery; ; canWait = false)
            {
                IdentificationOutcome? found = null;
                var failure = default(ExceptionDispatchInfo);
                try { found = isAlone ? await discovery.RunAsync(_filePath, () => IdentifyAndSaveAsync(files, reporter, ct), ct) : await IdentifyAndSaveAsync(files, reporter, ct); }
                catch (MediaConflictException ex) when (ex.IsBeingRenamed) { found = new IdentificationOutcome.Skipped(FilesService.BeingRenamed); } // 正要保存的时候才收到
                catch (MediaConflictException ex) when (ex.IsKnown) { return new IdentificationOutcome.Skipped(FilesService.AlreadyKnown); }
                catch (MediaConflictException ex) when (_saved != null) { failure = ExceptionDispatchInfo.Capture(ex); } // 没能入库，留成了候选
                if (Interlocked.Exchange(ref _saved, null) is { } saved && await SettleAsync(saved) is { } instead) return instead;
                failure?.Throw();
                if (!canWait || found is not IdentificationOutcome.Skipped) return found!;
                await reporter.InfoAsync("收到了改名的通知，核对完之后再识别一次", 0, _filePath);
                if (!await sources.WaitUntilFollowedAsync(_filePath, ct)) return found;
            }
        }

        // 和同一个文件的另外几条对到一起。写进去的那一条没有留下时，返回算是什么结果
        async Task<IdentificationOutcome?> SettleAsync(SavedSource own)
        {
            var (place, instead) = await files.SettleAsync(own, ct);
            if (instead == null && place != _filePath) await reporter.InfoAsync($"它改名为“{Path.GetFileName(place)}”，记录跟了过去", 0, place);
            _filePath = place;
            return instead;
        }
    }

    private async Task<IdentificationOutcome> IdentifyAndSaveAsync(FilesService files, IProgressReporter reporter, CancellationToken ct)
    {
        if (IsUnchecked && await files.CheckWorkFolderAsync(_filePath, ct) is { } conclusion) return conclusion;
        if (Baseline == null)
        {
            Baseline = await files.ReadBaselineAsync(_filePath, ct);
            if (RequestedAt is { } moment) Baseline = Baseline with { Moment = moment };
        }
        // 后台没有用户确认，不能覆盖已入库记录的字段，所以已入库的来源直接保留，不为它查询站点。
        var outcome = await files.IdentifyAsync(_filePath, _options, reporter, ct, ExpectedUnidentifiedId,
            preservePending: IsDiscovery, keepImported: true, skipKnownUnmatched: SkipKnownUnmatched,
            baseline: Baseline, mustExist: _options?.Strategy != IdentificationStrategy.Manual, skipRenamed: true, requestedAt: RequestedAt, trail: Trail);
        return outcome is IdentificationOutcome.Renamed ? outcome : await SaveAsync(files, outcome, reporter, ct, canImport: !outcome.HasLeft);
    }

    /// <param name="canImport">文件已经不叫这个名字的入不了库，先留成候选。</param>
    private async Task<IdentificationOutcome> SaveAsync(FilesService files, IdentificationOutcome outcome, IProgressReporter reporter, CancellationToken ct, bool canImport = true)
    {
        ct.ThrowIfCancellationRequested();
        var hadUsersResult = outcome.Found is { } read && files.HasUsersResult(read); // 要在存之前看，存的时候就换掉了
        // 已入库和等着确认的不再识别，只把记下的换成现在的。macOS 上接着写的时候，系统会再说一次新增，不只是监控自己看出来的才有
        if (IsDiscovery && ParentTaskId == null && outcome is IdentificationOutcome.Existing or IdentificationOutcome.Pending) await files.RefreshSeenAsync(_filePath, ct);
        // 查询期间另一个任务登记了它，用户又移除了。库里已经看不出来，不能再加回来。
        if (outcome is IdentificationOutcome.Unavailable) return outcome;
        if (await files.CheckDismissedAsync(Baseline!, _filePath, ct) is not { } checkedAt) return new IdentificationOutcome.Unavailable(FilesService.SourceGone);
        if (outcome is not IdentificationOutcome.Matched match)
        {
            if (_options?.Strategy == IdentificationStrategy.Manual) return outcome;
            var remembered = await files.RememberUnidentifiedAsync(outcome, checkedAt, ct);
            // 没有更新到原来的来源：查询期间它被移除，或者已经由别的操作处理。站点有没有答复都不必再试了。
            if (remembered == 0) return outcome is IdentificationOutcome.NoMatch { SourceId: not 0 } or IdentificationOutcome.SitesFailed { SourceId: not 0 } ? new IdentificationOutcome.Unavailable(FilesService.SourceGone) : outcome;
            Baseline = Baseline! with { SourceId = remembered };
            if (outcome.Found is { } found) Remember(SavedSource.Unidentified(found, remembered)); // 存储读不到的没有看清，不用再看一眼
            return outcome;
        }

        var draft = match.Draft;
        draft.MarkChecked(checkedAt, isRequested: !IsDiscovery);
        // 名称只是相近时可能是续作或另一个版本，即使开了自动入库也先留给用户确认。
        if (canImport && _options is { AutoAddToDatabase: true, Strategy: not IdentificationStrategy.Manual } && draft.Match is { IsCertain: true })
        {
            await reporter.PhaseAsync("正在保存到数据库", 90);
            try
            {
                await files.ImportAsync(draft, ct);
                Remember(draft.Source, draft);
            }
            catch (MediaConflictException ex) when (!draft.Source.InDatabase && ex is { IsBeingRenamed: false, IsKnown: false })
            {
                // 同名时保留候选。来源版本不一致时暂存也会被拒绝，不能覆盖新结果。
                await SavePendingAsync();
                throw;
            }
        }
        else
        {
            await reporter.PhaseAsync("正在暂存识别结果", 90);
            if (outcome.HasLeft) draft.Distrust(); // 这个位置上现在的不是它
            await SavePendingAsync();
            if (draft.Source.Revision is { MediaId: int id, Title: { } title, MediaType: { } mediaType })
                return new IdentificationOutcome.Existing(id, title, mediaType);
        }
        return match;

        async Task SavePendingAsync()
        {
            await files.SavePendingAsync(draft, ct);
            if (draft.Source.Revision?.Pending != null) Remember(draft.Source, draft); // 没有的是别的窗口刚刚入了库
        }

        // 库里原来的那一部换了位置过来的，本来就在库里，不能撤回
        void Remember(MediaSource source, MediaDraft? draft = null) => _saved = new(source, draft?.Removal, IsDiscovery, HasResult: draft != null || outcome.HadResult, IsNew: outcome.Found is { Id: 0 }, MustStay: hadUsersResult || draft?.MovedFrom != null, Baseline!.Moment) { Draft = draft, Moved = draft?.Moved };
    }

    // 只看参数。文件在不在、会不会被过滤要访问磁盘，断开的网络盘可能一直没有答复，由提交前和执行时的限时检查负责。
    // 手动模式可以识别被自动筛选排除的路径，但必须给出所选站点自己的 ID。
    public bool ValidateParameters() => !string.IsNullOrEmpty(_filePath) &&
        (_options?.Strategy != IdentificationStrategy.Manual || _options.Validate().IsValid);
}
