using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Tasks;
using NineKgTools.Core.Models.Tasks.Diagnostics;
using NineKgTools.Core.Services.Tasks.Interfaces;
using NineKgTools.Core.Services.Websites;
using NineKgTools.Utils;

namespace NineKgTools.Core.Services.Tasks.Diagnostics;

/// <summary>
/// 通过 <see cref="AsyncLocal{T}"/> 在单个识别任务执行期间提供"诊断收集器"。
/// 不修改任何 IWebsite / IProgressReporter 接口签名，所有上报都是 <c>Current?.RecordX(...)</c> 调用，
/// 上下文外（非任务驱动的网站调用）不会产生任何副作用。
/// </summary>
public static class IdentificationDiagnosticsContext
{
    private static readonly AsyncLocal<IdentificationDiagnostics?> _current = new();

    /// <summary>当前任务的诊断收集器；非任务上下文中为 null。</summary>
    public static IdentificationDiagnostics? Current => _current.Value;

    /// <summary>
    /// 在 <see cref="SingleSourceIdentificationTask"/> 入口开启作用域，using 释放时自动还原。
    /// </summary>
    public static IDisposable BeginScope(IdentificationDiagnostics diagnostics)
    {
        var previous = _current.Value;
        _current.Value = diagnostics;
        return new ScopeReleaser(() => _current.Value = previous);
    }

    private sealed class ScopeReleaser : IDisposable
    {
        private Action? _onDispose;
        public ScopeReleaser(Action onDispose) => _onDispose = onDispose;
        public void Dispose()
        {
            var action = Interlocked.Exchange(ref _onDispose, null);
            action?.Invoke();
        }
    }

    // --------- 关键词上报（首站为准） ---------

    public static void RecordKeywords(MediaKeywords? keywords)
    {
        if (keywords == null) return;
        var ctx = Current;
        if (ctx == null || ctx.Keywords != null) return;

        ctx.Keywords = new IdentificationKeywordsSnapshot
        {
            PrimaryKeyword = keywords.PrimaryKeyword ?? string.Empty,
            SecondaryKeywords = keywords.SecondaryKeywords?.ToList() ?? new List<string>(),
            ProductCode = keywords.ProductCode,
            CircleName = keywords.CircleName,
            CleanedTitle = keywords.CleanedTitle ?? string.Empty,
            DetectedLanguage = keywords.DetectedLanguage.ToString(),
            Version = keywords.Version,
            Date = keywords.Date,
        };
    }

    // --------- 网站尝试上报 ---------

    public static WebsiteAttemptDiagnostic? BeginAttempt(
        string websiteName,
        WebsiteAttemptSource source,
        string? attemptedId = null)
    {
        var ctx = Current;
        if (ctx == null) return null;

        var attempt = new WebsiteAttemptDiagnostic
        {
            WebsiteName = websiteName,
            Source = source,
            AttemptedId = attemptedId,
            StartTime = DateTime.UtcNow,
        };
        ctx.WebsiteAttempts.Add(attempt);
        ctx.CurrentAttempt = attempt;
        return attempt;
    }

    internal static void EndLookup(WebsiteAttemptDiagnostic? attempt, WorkMetadata? work = null,
        Exception? exception = null, string? noMatchReason = null)
    {
        if (attempt == null) return;
        var ctx = Current;
        attempt.Duration = DateTime.UtcNow - attempt.StartTime;

        if (exception != null)
        {
            attempt.Status = WebsiteAttemptStatus.Exception;
            attempt.Reason = exception.Message;
        }
        else if (work != null)
        {
            attempt.Status = WebsiteAttemptStatus.Success;
            attempt.ResultId = work.ExternalId;
            attempt.ResultTitle = work.Title;
        }
        else
        {
            attempt.Status = WebsiteAttemptStatus.NoMatch;
            attempt.Reason = noMatchReason;
        }

        if (ctx != null && ReferenceEquals(ctx.CurrentAttempt, attempt))
        {
            ctx.CurrentAttempt = null;
        }
    }

    internal static void MarkChosen(string id, double score)
    {
        var attempt = Current?.CurrentAttempt;
        if (attempt == null) return;

        attempt.ResultId = id;
        attempt.ResultScore = score;
        var match = attempt.TopCandidates.FirstOrDefault(candidate => candidate.Id == id);
        if (match != null) match.Chosen = true;
    }

    public static void RecordSkippedWebsite(string websiteName, string reason)
    {
        var ctx = Current;
        if (ctx == null) return;
        ctx.WebsiteAttempts.Add(new WebsiteAttemptDiagnostic
        {
            WebsiteName = websiteName,
            Source = WebsiteAttemptSource.Search,
            Status = WebsiteAttemptStatus.Skipped,
            Reason = reason,
            StartTime = DateTime.UtcNow,
            Duration = TimeSpan.Zero,
        });
    }

    internal static void RecordCacheHit(WorkMetadata work)
    {
        var ctx = Current;
        if (ctx == null) return;
        var attempt = new WebsiteAttemptDiagnostic
        {
            WebsiteName = work.Website,
            Source = WebsiteAttemptSource.Cache,
            Status = WebsiteAttemptStatus.CacheHit,
            AttemptedId = work.ExternalId,
            StartTime = DateTime.UtcNow,
            Duration = TimeSpan.Zero,
            ResultId = work.ExternalId,
            ResultTitle = work.Title,
        };
        ctx.WebsiteAttempts.Add(attempt);
        // FinalChoice 自动通过计算属性命中
    }

    internal static void RecordCandidates(IReadOnlyList<RankedCandidate> ranked, int totalScanned)
    {
        var attempt = Current?.CurrentAttempt;
        if (attempt == null) return;

        attempt.TotalCandidatesScanned = totalScanned;
        attempt.FilteredByMinSimilarityCount = totalScanned - ranked.Count;
        attempt.TopCandidates = ranked.Take(5).Select(candidate => new CandidateDiagnostic
        {
            Id = candidate.Item.Id,
            Title = candidate.Item.Title,
            Url = candidate.Item.Url,
            Score = candidate.Score,
            SearchKey = candidate.Item.SearchKey
        }).ToList();
    }

    // --------- 任务日志快捷写入（让 Search 类等"深处代码"无需 IProgressReporter 参数即可写日志） ---------

    /// <summary>
    /// 通过当前作用域绑定的 IProgressReporter 写一条 Debug 日志；
    /// 上下文外（无 SingleSourceIdentificationTask 包裹）静默丢弃。
    /// </summary>
    public static Task DebugAsync(string message, string? currentItem = null)
    {
        var reporter = Current?.Reporter;
        return reporter != null ? reporter.DebugAsync(message, currentItem) : Task.CompletedTask;
    }

    public static Task InfoAsync(string message, double? progress = null, string? currentItem = null)
    {
        var reporter = Current?.Reporter;
        return reporter != null
            ? reporter.ReportAsync(message, progress, TaskLogLevel.Info, currentItem)
            : Task.CompletedTask;
    }

    public static Task WarningAsync(string message, string? currentItem = null)
    {
        var reporter = Current?.Reporter;
        return reporter != null ? reporter.WarningAsync(message, null, currentItem) : Task.CompletedTask;
    }
}
