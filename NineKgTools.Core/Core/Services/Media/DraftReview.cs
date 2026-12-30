using System.Diagnostics;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Source;
using Serilog;

namespace NineKgTools.Core.Services.Media;

/// <summary>
/// 用户核对一条识别结果的过程：改选候选、对照库里的同名作品、改标题、确认入库。Web 和桌面端共用，界面只负责展示。
/// 确认之前只换预览，已经保存的待入库结果不变。
/// </summary>
public sealed class DraftReview
{
    private readonly ScopedOperation<FilesService> _files;
    private readonly ScopedOperation<MediaService> _media;
    private readonly ScopedOperation<SourceService> _sources;
    private LibraryConflict? _sameTitle;
    private int _check;
    private long _noticedAt = Stopwatch.GetTimestamp(); // 什么时候说明文件换过的

    public DraftReview(MediaDraft draft, ScopedOperation<FilesService> files, ScopedOperation<MediaService> media,
        ScopedOperation<SourceService> sources)
    {
        (_files, _media, _sources) = (files, media, sources);
        Candidates = draft.Match is { Candidates: { IsDefaultOrEmpty: false } candidates } ? candidates : [];
        Draft = draft;
        IsRefresh = draft.OriginalTitle != null;
        Title = draft.Preview.Title;
        Error = draft.ReplacedNotice;
    }

    /// <summary>内容有变化，界面需要刷新。在发起操作的线程上触发。</summary>
    public event Action? Changed;

    public MediaDraft Draft { get; private set; }
    public MediaBase Work => Draft.Preview;

    /// <summary>来源已经入库，确认后只补上空着的资料。</summary>
    public bool IsRefresh { get; private set; }

    /// <summary>入库标题，用户可以修改。</summary>
    public string Title { get; set; }

    /// <summary>可以改选的作品，包括当前这一部。</summary>
    public IReadOnlyList<WorkCandidate> Candidates { get; private set; }
    public WorkCandidate? Selected => Draft.Match is { Id: { } id } match
        ? new WorkCandidate(match.Site, id, match.Title ?? "", null, match.Score) : null;

    /// <summary>库里和入库标题同名的作品。标题改掉之后不再算冲突。更新已有记录不会新增一份，不检查。</summary>
    public LibraryConflict? Conflict => _sameTitle != null && Title.Trim() == _sameTitle.Title ? _sameTitle : null;
    /// <summary>同名作品登记的位置现在的状态，检查出来之前为空。</summary>
    public SourceLocation? ConflictLocation { get; private set; }

    /// <summary>确认按钮上的文字。文件在识别之后换过时写明点下去的意思，看过说明再点才算认定还是这部作品。</summary>
    public string ImportText => IsRefresh ? "更新资料" : Draft.ReplacedNotice != null ? "还是这部作品，入库" : "入库";

    /// <summary>上一步没有成功的原因，可以直接展示。</summary>
    public string? Error { get; set; }
    /// <summary>正在读取改选的作品。</summary>
    public bool IsLoading { get; private set; }
    public bool IsSaving { get; private set; }
    public bool IsBusy => IsLoading || IsSaving;

    /// <summary>
    /// 原位置上找不到文件时，入库会核对是不是原来那份被移动了，能确认就让原记录跟过来，所以仍然可以试。
    /// </summary>
    public bool CanImport => !IsBusy && !string.IsNullOrWhiteSpace(Title) &&
        (Conflict == null || ConflictLocation == SourceLocation.Missing);

    /// <summary>重新查找库里的同名作品，并检查它的原位置。</summary>
    public async Task CheckTitleAsync(CancellationToken ct = default)
    {
        // 又检查了一次，或者改选了别的作品时，前一次的结果作废。断开的存储可能几秒后才有结果，不能盖掉恢复之后的。
        var check = ++_check;
        (_sameTitle, ConflictLocation) = (null, null);
        Changed?.Invoke();
        if (IsRefresh || string.IsNullOrWhiteSpace(Title)) return;
        try
        {
            var found = await _media.RunAsync(service => service.FindTitleConflictAsync(Title.Trim(), Draft.Committed?.MediaId ?? 0, ct)); // 没能退回去的已经在库里，说的就是它自己
            if (check != _check || found == null) return;
            _sameTitle = found;
            Draft.ReportConflict(found.MediaId);
            Changed?.Invoke();
            // 原位置可能在很久没有答复的网络盘上，先让用户看到同名作品。
            var location = found.Path == null
                ? SourceLocation.Present : await _sources.RunAsync(service => service.CheckLocationAsync(found.Path, ct));
            if (check == _check) ConflictLocation = location;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // 只是提前提醒，入库时还会再核对一次。
            Log.Warning(ex, "检查同名作品时出错");
            if (check == _check) _sameTitle = null;
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
        finally
        {
            Changed?.Invoke();
        }
    }

    /// <summary>改选另一部作品，读取它的资料作为新的预览。</summary>
    public async Task ChooseAsync(WorkCandidate work, CancellationToken ct = default)
    {
        if (IsBusy) return;
        if (Draft.IsUnsettled)
        {
            Error = "现在不能改选：刚才写进库里的还没能退回来。请先再点一次“入库”，退回待入库之后再选。";
            Changed?.Invoke();
            return;
        }
        IsLoading = true;
        Error = null;
        Changed?.Invoke();
        try
        {
            var found = await _files.RunAsync(service => service.IdentifyForPreviewAsync(Draft.Source.FullPath,
                IdentificationOptions.CreateManual(work.Site, work.Id), null, ct, Draft.Source));
            if (found.Draft == null)
            {
                Error = found.FailureMessage ?? "没有读到这部作品的资料，请换一个候选。";
                return;
            }
            // 用户是看着原来那个文件改选的。读取资料时位置上可能已经换成别的了，入库前仍然要和他看着的那个比较
            found.Draft.LookAtFileOf(Draft);
            Draft = found.Draft;
            IsRefresh = Draft.OriginalTitle != null;
            Title = Work.Title;
            if (!Candidates.Any(c => c.Site == work.Site && c.Id == work.Id))
                Candidates = [work with { Title = Draft.Match?.Title ?? work.Title }, .. Candidates];
            IsLoading = false;
            await CheckTitleAsync(ct);
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (ex is not MediaConflictException) Log.Error(ex, "读取候选作品失败: {Site} {Id}", work.Site, work.Id);
            Error = ex is MediaConflictException ? ex.Message : "没有读到这部作品的资料，请稍后重试。";
        }
        finally
        {
            IsLoading = false;
            Changed?.Invoke();
        }
    }

    /// <param name="commit">实际写入的一步。桌面端要在退出前等它写完，所以由界面给出。</param>
    /// <returns>是否已经入库。没有成功时 <see cref="Error"/> 是原因，草稿可以继续使用。</returns>
    public async Task<bool> ImportAsync(Func<MediaDraft, Task> commit, CancellationToken ct = default)
    {
        if (!CanImport) return false;
        // 双击“入库”时，第一下被拦住，按钮马上换成“还是这部作品，入库”，第二下就点在它上面。说明刚出来，不能算用户看过了。
        if (Draft.ReplacedNotice != null && Stopwatch.GetElapsedTime(_noticedAt) < TimeSpan.FromSeconds(1)) return false;
        IsSaving = true;
        Error = null;
        Changed?.Invoke();
        try
        {
            Draft.Retitle(Title.Trim());
            Draft.IsFileAccepted = Draft.ReplacedNotice != null;
            await commit(Draft);
            return true;
        }
        catch (Exception ex)
        {
            Draft.RestoreTitle();
            IsSaving = false;
            if (ex is MediaConflictException { IsFileReplaced: true }) _noticedAt = Stopwatch.GetTimestamp();
            if (ex is not MediaConflictException) Log.Error(ex, "入库失败: {Path}", Draft.Source.FullPath);
            if (ex is MediaConflictException { Existing: not null }) await CheckTitleAsync(ct);
            // 同名作品的情况单独展示，这里不重复一遍。因为别的原因没有成功的照样要说
            Error = Conflict != null && ex is MediaConflictException { Existing: not null } ? "没有入库：库里已有同名作品，请看下面的说明。"
                : ex is MediaConflictException ? ex.Message : "没有入库成功，请稍后重试。";
            // 因为别的原因没有成功，文件换过这件事还在，按钮上写的仍然是“还是这部作品”
            if (Draft.ReplacedNotice is { } notice && notice != ex.Message) Error += notice;
            return false;
        }
        finally
        {
            Draft.IsFileAccepted = false;
            IsSaving = false;
            Changed?.Invoke();
        }
    }
}
