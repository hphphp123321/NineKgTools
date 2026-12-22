using Avalonia;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Models.Tasks.Diagnostics;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Source;
using NineKgTools.Core.Services.Tasks.Diagnostics;
using NineKgTools.Core.Services.Tasks.Progress;
using NineKgTools.Core.Services.Websites;
using NineKgTools.Desktop.ViewModels.Components;
using NineKgTools.Desktop.ViewModels.Dialogs;
using NineKgTools.Desktop.Views.Dialogs;
using Serilog;

namespace NineKgTools.Desktop.Services;

/// <summary>
/// 桌面端"交互式识别"共享流程：选项或查找作品（A）→ 进度+诊断（B）→ 核对后入库，或整体替换已入库的记录（C）。
///
/// 与 Web 端 <c>IdentificationDialogService</c> 行为一致：调 <see cref="FilesService.IdentifyForPreviewAsync"/> 同步等结果
/// （不是 fire-and-forget Hangfire 队列）；识别期间通过 <see cref="IdentificationDiagnosticsContext"/> 自开作用域采集诊断，
/// 实时反馈到 B 对话框。待处理页和媒体详情窗共用。
/// </summary>
public class IdentificationFlowService
{
    private readonly Config _config;
    private readonly DesktopMediaWriter _writer;
    private readonly ScopedOperation<FilesService> _filesService;
    private readonly ScopedOperation<WebsiteService> _websiteService;
    private readonly ScopedOperation<MediaService> _mediaService;
    private readonly ScopedOperation<SourceService> _sourceService;
    private readonly WindowManager _windows;

    public IdentificationFlowService(Config config, DesktopMediaWriter writer, ScopedOperation<FilesService> filesService,
        ScopedOperation<WebsiteService> websiteService, ScopedOperation<MediaService> mediaService,
        ScopedOperation<SourceService> sourceService, WindowManager windows)
    {
        _config = config;
        _writer = writer;
        _filesService = filesService;
        _websiteService = websiteService;
        _mediaService = mediaService;
        _sourceService = sourceService;
        _windows = windows;
    }

    /// <summary>用户自己指出是哪一部作品：按名称查找，或者给出编号、作品页地址。</summary>
    /// <param name="replace">把已入库的记录整个换成选中的作品，否则核对后入库。</param>
    public async Task<IdentificationFlowResult> RematchAsync(Visual? owner, MediaSource source, bool replace = false)
    {
        using var search = new WorkSearchViewModel(_websiteService, source);
        if (await WorkPickerDialog.ShowAsync(owner, search) is not { } work) return IdentificationFlowResult.Canceled;
        return await IdentifyAsync(owner, source.FullPath, IdentificationOptions.CreateManual(work.Site, work.Id), source, replace);
    }

    /// <summary>核对一条识别结果，由用户决定入库、改选还是以后再说。</summary>
    public async Task<IdentificationFlowResult> ReviewAsync(Visual? owner, MediaDraft draft)
    {
        using var review = new DraftReviewViewModel(new DraftReview(draft, _filesService, _mediaService, _sourceService),
            new WorkSearchViewModel(_websiteService, draft.Source));
        review.OpenRequested += id => _windows.OpenMediaDetail(id);
        switch (await PendingMediaPreviewDialog.ReviewAsync(owner, review, _writer.CommitAsync))
        {
            case ReviewAnswer.Imported:
                Log.Information("核对后入库：{Title} ({Path})", review.Review.Work.Title, draft.Source.FullPath);
                return IdentificationFlowResult.Imported;
            case ReviewAnswer.Replace:
                return await ReplaceAsync(owner, review.Review.Draft);
            default:
                return IdentificationFlowResult.UserDeclined;
        }
    }

    /// <summary>不打开预览，直接入库。遇到同名作品时改为核对，让用户对照两边再决定。</summary>
    public async Task<IdentificationFlowResult> ImportAsync(Visual? owner, MediaDraft draft)
    {
        try
        {
            await _writer.CommitAsync(draft);
            return IdentificationFlowResult.Imported;
        }
        catch (MediaConflictException ex) when (ex.Existing != null)
        {
            return await ReviewAsync(owner, draft);
        }
        catch (Exception ex)
        {
            return await FailAsync(owner, "未能入库", ex, draft.Source.FullPath);
        }
    }

    /// <summary>把已入库的记录整个换成草稿里的这部作品。替换前列出会失去的内容。</summary>
    private async Task<IdentificationFlowResult> ReplaceAsync(Visual? owner, MediaDraft draft)
    {
        try
        {
            var replacement = await _mediaService.BeginReplacementAsync(draft);
            return await MediaReplacementDialog.ShowAsync(owner, replacement, _writer.ConfirmReplacementAsync)
                ? IdentificationFlowResult.Imported : IdentificationFlowResult.UserDeclined;
        }
        catch (Exception ex)
        {
            return await FailAsync(owner, "未能替换", ex, draft.Source.FullPath);
        }
    }

    private static async Task<IdentificationFlowResult> FailAsync(Visual? owner, string title, Exception ex, string path)
    {
        if (ex is not MediaConflictException) Log.Error(ex, "{Title}: {Path}", title, path);
        await NineKgConfirmDialog.ShowAsync(owner, title, ex is MediaConflictException ? ex.Message : "请稍后重试。",
            confirmText: "知道了", cancelText: "");
        return IdentificationFlowResult.Failed;
    }

    /// <summary>
    /// 按识别选项跑一次完整流程。返回 <see cref="IdentificationFlowResult"/> 让调用方按结果刷新 UI。
    /// </summary>
    public async Task<IdentificationFlowResult> RunInteractiveAsync(string path, IdentificationFlowKind kind,
        MediaSource? expectedSource = null)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            Log.Warning("IdentificationFlowService: 路径为空，跳过");
            return IdentificationFlowResult.Canceled;
        }

        // ============= 步骤 1：选项对话框 =============
        var initOpts = _config.Identification.ToIdentificationOptions();
        initOpts.AutoAddToDatabase = false;       // 手动 / 重识别一律手动确认入库
        initOpts.SourcePath = path;
        if (kind == IdentificationFlowKind.Reidentify)
        {
            initOpts.SkipCache = true;            // 重识别强制跳缓存（与 Web SourceDetailPage 一致）
        }

        var catalog = _websiteService.Run(service => service.EnabledCatalog);

        IdentificationOptions? options;
        try
        {
            options = await IdentificationOptionsDialog.ShowAsync(
                path,
                initOpts,
                catalog,
                isReidentify: kind == IdentificationFlowKind.Reidentify);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "识别选项对话框异常：{Path}", path);
            return IdentificationFlowResult.Failed;
        }

        if (options is null)
        {
            Log.Debug("用户取消识别选项：{Path}", path);
            return IdentificationFlowResult.Canceled;
        }

        return await IdentifyAsync(null, path, options, expectedSource, replace: false);
    }

    private async Task<IdentificationFlowResult> IdentifyAsync(Visual? owner, string path, IdentificationOptions options,
        MediaSource? expectedSource, bool replace)
    {
        // ============= 步骤 2：进度 + 诊断对话框，并跑识别 =============
        var diagnostics = new IdentificationDiagnostics
        {
            SourcePath = path,
            PossibleTopCategory = TryGetPossibleTopCategory(path),
            StartTime = DateTime.UtcNow,
        };

        var reporter = new DialogProgressReporter();
        diagnostics.Reporter = reporter; // 让深处 Search 类能写日志（即使桌面端非 SingleSourceIdentificationTask）

        using var cts = new CancellationTokenSource();
        var handle = IdentificationProgressDialog.Show(owner, reporter, diagnostics, onCancelRequested: () =>
        {
            try { cts.Cancel(); }
            catch (Exception ex) { Log.Warning(ex, "取消识别请求异常：{Path}", path); }
        });

        IdentificationPreview? preview = null;
        Exception? identifyError = null;
        var wasCanceled = false;

        // 开诊断作用域：从此 IWebsite / Search 实现里的 RecordKeywords / RecordCandidates / MarkChosen
        // 都会写到 diagnostics 上，B 对话框通过 100ms timer 拉取渲染
        using (IdentificationDiagnosticsContext.BeginScope(diagnostics))
        {
            try
            {
                preview = await _filesService.RunAsync(service =>
                    service.IdentifyForPreviewAsync(path, options, reporter, cts.Token, expectedSource));
                cts.Token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException)
            {
                wasCanceled = true;
            }
            catch (Exception ex)
            {
                identifyError = ex;
                Log.Error(ex, "桌面端交互式识别失败：{Path}", path);
            }
        }

        diagnostics.EndTime = DateTime.UtcNow;
        var media = preview?.Media;
        if (media == null && diagnostics.OverallFailureReason == null)
        {
            diagnostics.OverallFailureReason = wasCanceled
                ? "用户取消"
                : preview?.Outcome.FailureReason ?? "识别异常";
        }

        await handle.CloseAsync();

        if (wasCanceled) return IdentificationFlowResult.Canceled;
        if (preview == null || media == null || identifyError != null)
        {
            var message = preview?.FailureMessage ?? "识别失败，请稍后重试。";
            await NineKgConfirmDialog.ShowAsync(owner, "未能识别", message, confirmText: "知道了", cancelText: "");
            return preview?.Outcome is IdentificationOutcome.NoMatch
                ? IdentificationFlowResult.NoMatch : IdentificationFlowResult.Failed;
        }

        // ============= 步骤 3：核对后入库，或者整体替换 =============
        // 取消核对时丢弃这次的结果，原来的待入库记录不变（与 Web 一致）。
        if (preview.Draft is { } draft)
            return replace ? await ReplaceAsync(owner, draft) : await ReviewAsync(owner, draft);
        await PendingMediaPreviewDialog.ShowExistingAsync(owner, media);
        return IdentificationFlowResult.Existing;
    }

    private static string TryGetPossibleTopCategory(string path)
    {
        try
        {
            var src = MediaSourceFactory.Create(path);
            return src.PossibleTopCategory.ToString();
        }
        catch
        {
            return "Unknown";
        }
    }
}

public enum IdentificationFlowKind
{
    /// <summary>首次手动识别（待识别 Tab）。SkipCache 不强制；标题"手动识别选项"。</summary>
    FirstTime,

    /// <summary>重新识别（详情页 / 待入库 Tab）。SkipCache=true；标题"重新识别选项"。</summary>
    Reidentify,
}

public enum IdentificationFlowResult
{
    /// <summary>用户在选项 / 进度阶段点了取消</summary>
    Canceled,

    /// <summary>识别完成但没有任何网站匹配</summary>
    NoMatch,

    /// <summary>识别 / 入库过程抛出异常（详情已 Log）</summary>
    Failed,

    /// <summary>识别成功但用户在预览阶段拒绝入库</summary>
    UserDeclined,

    /// <summary>已查阅正式媒体，无需提交</summary>
    Existing,

    /// <summary>用户确认后已经入库、补全或替换——调用方应刷新</summary>
    Imported,
}
