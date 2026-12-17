using System;
using System.Collections.Generic;
using System.IO;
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
using NineKgTools.Core.Services.Tasks.Diagnostics;
using NineKgTools.Core.Services.Tasks.Interfaces;
using Serilog;

namespace NineKgTools.Core.Services.Tasks.IdentificationTasks;

/// <summary>
/// 单媒体源识别任务 - 处理单个媒体源（文件或文件夹）
/// </summary>
public class SingleSourceIdentificationTask : IIdentificationTask
{
    private readonly IServiceScopeFactory _serviceScopeFactory;
    private readonly string _filePath;
    private readonly IdentificationOptions? _options;

    public string TaskId { get; }
    public string TaskName { get; }
    public TaskType TaskType => TaskType.SingleSourceIdentification;
    public string? Description => $"识别文件: {Path.GetFileName(_filePath)}";
    public TaskPriority Priority { get; set; }
    public Dictionary<string, object>? Parameters { get; set; }

    // 父子任务关系（来自 ITask 接口）
    public string? ParentTaskId { get; set; }
    public List<string> ChildTaskIds { get; } = new();
    public string? HangfireBatchId { get; set; }

    internal bool IsDiscovery { get; init; }
    internal int? ExpectedUnidentifiedId { get; init; }
    public string TargetPath => _filePath;
    public IdentificationOptions? Options => _options;
    public bool IsBatch => false;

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

        Parameters = new Dictionary<string, object>
        {
            ["path"] = filePath
        };

        if (options != null)
        {
            Parameters["options"] = options;
        }
    }
    
    public async Task<TaskResult> ExecuteAsync(IProgressReporter progressReporter, CancellationToken cancellationToken = default)
    {
        var startTime = DateTime.UtcNow;

        // 开启识别诊断作用域：从这里起所有 WebsiteService / IWebsite 实现的调用都会向此 diagnostics 上报
        var diagnostics = new IdentificationDiagnostics
        {
            SourcePath = _filePath,
            PossibleTopCategory = TryGetPossibleTopCategory(),
            StartTime = startTime,
            Reporter = progressReporter, // Search 类等深处代码可通过 IdentificationDiagnosticsContext.DebugAsync 写日志
        };
        using var diagScope = IdentificationDiagnosticsContext.BeginScope(diagnostics);
        AttachDiagnosticsToProgress(diagnostics);

        try
        {
            await using var scope = _serviceScopeFactory.CreateAsyncScope();
            var outcome = await ProcessAsync(scope.ServiceProvider, progressReporter, cancellationToken);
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
                result.Retryable = outcome is IdentificationOutcome.Unavailable { CanRetry: true };
                result.FailedItems = 1;
            }
            else
            {
                string message;
                if (outcome is IdentificationOutcome.Existing existing)
                {
                    await scope.ServiceProvider.GetRequiredService<ImageService>()
                        .RestoreLocalImagesAsync(existing.MediaId, cancellationToken);
                    data["mediaId"] = existing.MediaId;
                    data["title"] = existing.Title;
                    data["mediaType"] = existing.MediaType;
                    message = $"已入库，保留原记录: {existing.Title}";
                }
                else if (outcome is IdentificationOutcome.Pending pending)
                {
                    var preview = pending.Preview;
                    data["sourceId"] = preview.Source!.Id;
                    data["mediaId"] = 0;
                    data["title"] = preview.Title;
                    data["mediaType"] = preview.GetType().Name;
                    message = $"已保留待确认结果: {preview.Title}";
                }
                else
                {
                    var draft = ((IdentificationOutcome.Matched)outcome).Draft;
                    var preview = draft.Preview;
                    data["sourceId"] = draft.Source.Id;
                    data["mediaId"] = preview.Id;
                    data["title"] = preview.Title;
                    data["mediaType"] = preview.GetType().Name;
                    data["outcome"] = draft.Source.InDatabase ? "Imported" : "Pending";
                    message = draft.Source.InDatabase ? $"已入库: {preview.Title}" : $"已暂存待确认: {preview.Title}";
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
    /// 用 MediaSourceFactory 解析一次文件名以拿到 PossibleTopCategory（仅用于诊断展示）。
    /// 失败时退化为 "Unknown"，不影响真实识别流程。
    /// </summary>
    private string TryGetPossibleTopCategory()
    {
        try
        {
            var src = MediaSourceFactory.Create(_filePath);
            return src.PossibleTopCategory.ToString();
        }
        catch
        {
            return "Unknown";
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

    // 旧任务接口只负责投影，识别和写入均复用同一流程。
    public async Task<MediaBase?> IdentifyAsync(IProgressReporter progressReporter, CancellationToken cancellationToken = default)
    {
        await using var scope = _serviceScopeFactory.CreateAsyncScope();
        var outcome = await ProcessAsync(scope.ServiceProvider, progressReporter, cancellationToken);
        return outcome switch
        {
            IdentificationOutcome.Pending pending => pending.Preview,
            IdentificationOutcome.Matched match => match.Draft.Preview,
            IdentificationOutcome.Existing existing =>
                await scope.ServiceProvider.GetRequiredService<FilesService>().ReadExistingAsync(
                    existing, _options?.Strategy == IdentificationStrategy.CacheOnly, cancellationToken),
            _ => null
        };
    }

    private async Task<IdentificationOutcome> ProcessAsync(IServiceProvider services, IProgressReporter reporter, CancellationToken ct)
    {
        await reporter.StartAsync($"识别媒体: {Path.GetFileName(_filePath)}", 1);
        var files = services.GetRequiredService<FilesService>();
        if (!IsDiscovery) return await IdentifyAndSaveAsync(files, reporter, ct);
        return await services.GetRequiredService<SourceDiscovery>()
            .RunAsync(_filePath, () => IdentifyAndSaveAsync(files, reporter, ct), ct);
    }

    private async Task<IdentificationOutcome> IdentifyAndSaveAsync(FilesService files, IProgressReporter reporter, CancellationToken ct)
    {
        var outcome = await files.IdentifyAsync(_filePath, _options, reporter, ct, ExpectedUnidentifiedId,
            preservePending: IsDiscovery);
        ct.ThrowIfCancellationRequested();
        if (outcome is IdentificationOutcome.NoMatch miss && _options?.Strategy != IdentificationStrategy.Manual)
            await files.RememberUnmatchedAsync(miss, ct);
        if (outcome is not IdentificationOutcome.Matched match) return outcome;

        var draft = match.Draft;
        // 已入库来源的强制刷新只生成预览，后台没有用户确认，不能覆盖原有字段。
        if (draft.Source.Revision is { MediaId: int existingId, Title: { } original, MediaType: { } type })
            return new IdentificationOutcome.Existing(existingId, original, type);

        if (_options is { AutoAddToDatabase: true, Strategy: not IdentificationStrategy.Manual })
        {
            await reporter.PhaseAsync("正在保存到数据库", 90);
            try
            {
                await files.CommitAsync(draft, ct);
            }
            catch (MediaConflictException) when (!draft.Source.InDatabase)
            {
                // 同名时保留候选。来源版本不一致时暂存也会被拒绝，不能覆盖新结果。
                await files.SavePendingAsync(draft, ct);
                throw;
            }
        }
        else
        {
            await reporter.PhaseAsync("正在暂存识别结果", 90);
            await files.SavePendingAsync(draft, ct);
            if (draft.Source.Revision is { MediaId: int id, Title: { } title, MediaType: { } mediaType })
                return new IdentificationOutcome.Existing(id, title, mediaType);
        }
        return match;
    }

    public Task<BatchIdentificationResult> IdentifyBatchAsync(IProgressReporter progressReporter, CancellationToken cancellationToken = default)
    {
        // 单文件识别不支持批量
        throw new NotSupportedException("单文件识别任务不支持批量识别");
    }
    
    public Task<List<string>> GetFilesToIdentifyAsync()
    {
        // 单文件识别只返回一个文件
        return Task.FromResult(new List<string> { _filePath });
    }
    
    public bool ValidateParameters()
    {
        if (string.IsNullOrEmpty(_filePath))
            return false;

        // 如果是手动识别模式，需要验证必要的参数
        if (_options?.Strategy == IdentificationStrategy.Manual)
        {
            return !string.IsNullOrEmpty(_options.PreferredWebsite) &&
                   (!string.IsNullOrEmpty(_options.WebsiteSpecificId) ||
                    _options.WebsiteIds?.Count > 0);
        }

        // 检查文件/目录是否存在
        if (!File.Exists(_filePath) && !Directory.Exists(_filePath))
            return false;

        // 使用统一的文件筛选逻辑（自动识别模式）
        using var scope = _serviceScopeFactory.CreateScope();
        var filesService = scope.ServiceProvider.GetRequiredService<FilesService>();
        return filesService.IsValidMediaSource(_filePath);
    }
    
    public TimeSpan? GetEstimatedDuration()
    {
        // 根据识别选项估算时间
        if (_options?.Strategy == IdentificationStrategy.Manual)
        {
            // 手动识别通常更快
            return TimeSpan.FromSeconds(5);
        }
        
        // 自动识别可能需要查询多个网站
        return TimeSpan.FromSeconds(15);
    }
}
