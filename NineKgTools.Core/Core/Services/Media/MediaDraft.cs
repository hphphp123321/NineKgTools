using System.Diagnostics;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Source;

namespace NineKgTools.Core.Services.Media;

/// <summary>
/// 只复制正向资料。避免把 EF 反向导航、已跟踪的对象或写入产生的临时 ID 带入另一次操作。
/// </summary>
public sealed class MediaDraft
{
    /// <summary>预览只包含本次操作独占的对象，写入前再复制一份。</summary>
    public MediaBase Preview { get; }
    public bool CacheOnly { get; }
    public MediaSource Source => _source.Copy();
    private MediaSource _source;

    /// <summary>站点凭什么认定是这部作品，以及还有哪些候选。手动添加的、旧版本留下的待入库结果没有。</summary>
    public WorkMatch? Match { get; }

    /// <summary>手动添加的作品，全部资料都是用户填写的。</summary>
    internal bool IsManual { get; init; }

    internal ImportOrigin Origin => IsManual ? ImportOrigin.Manual
        : Match?.Title is { } title ? ImportOrigin.Site(title) : ImportOrigin.Unknown;

    /// <summary>提交后不为空时，本次没有新建记录：库里已有的同一作品从这个旧路径跟随到了当前来源。</summary>
    public string? MovedFrom { get; private set; }

    /// <summary>提交后不为空时，是这次新入库的。还没有人改过的时候可以撤回，见 <see cref="Files.FilesService.SettleAsync"/>。</summary>
    internal MediaRemoval? Removal { get; set; }

    /// <summary>提交后不为空时，是库里原来的那一部跟了过来，见 <see cref="MovedFrom"/>。</summary>
    internal MovedWork? Moved { get; set; }

    /// <summary>已经写进库里了，才看出这个位置上换成了另一个，又没能退回去的。没有核对清楚之前（<see cref="Files.SavedSource.IsSettled"/>），再点一次不能说成已经入了库，见 <see cref="Files.FilesService.CommitAsync"/>。</summary>
    internal Files.SavedSource? Committed { get; set; }

    /// <summary>同上，还没有核对清楚。要接着退的是这一份，这时不能改选别的作品。</summary>
    internal bool IsUnsettled => Committed is { IsSettled: false };

    /// <summary>就是从待入库列表里打开的那一份，不是另外识别、填写的。</summary>
    internal bool IsStored { get; init; }

    private readonly Dictionary<int, string> _told = []; // 和库里哪一部冲突 → 告诉用户时的标题

    /// <summary>告诉用户这份草稿和库里的哪一部冲突之后记下来。</summary>
    internal void ReportConflict(int mediaId) => _told[mediaId] = Preview.Title.Trim();

    /// <summary>用户知道和库里的那一部冲突之后又改了标题来入库，才是明确要另存一份。原样再点一次不算，之前就改过的也不算，那时他还不知道。</summary>
    internal bool IsSeparateFrom(int mediaId) => _told.TryGetValue(mediaId, out var title) && Preview.Title.Trim() != title;

    /// <summary>见 <see cref="MediaSource.CheckedAt"/> 和 <see cref="MediaSource.IsRequested"/>。</summary>
    internal void MarkChecked(long moment, bool isRequested) => (_source.CheckedAt, _source.IsRequested) = (moment, isRequested);

    /// <summary>见 <see cref="Files.Sight.Confirmed"/>。</summary>
    internal void Confirm(string recorded) => _source.Sight = _source.Sight! with { Confirmed = recorded };

    /// <summary>等着写的时候改了名，登记的那一条已经跟着到了那里。</summary>
    /// <param name="recorded">那一条上现在记着的，见 <see cref="MediaSource.FileKey"/>。可能挪到了别的文件夹里，放着它的是哪一个以它为准。</param>
    internal void MoveTo(string path, string? recorded)
    {
        (_source.EntryFilePath, _source.FullPath) = (Files.SourcePresence.Rebase(_source.EntryFilePath, _source.FullPath, path), path);
        Remember(Files.SeenFile.Follow(_source.FileKey, new(Own: null, Files.SeenFile.ReadHome(recorded))));
        _source.Sight = _source.Sight! with { Trail = _source.Sight.Trail.To(path) };
    }

    /// <summary>记下这份草稿说的是哪个文件，之后发现换成了另一个就不能直接用它入库。</summary>
    internal void Remember(string? fileKey) => _source.FileKey = fileKey;

    /// <summary>文件在识别之后换过，因此没有入库时的说明。用户核对之后可以认定还是这部作品。</summary>
    internal string? ReplacedNotice { get; private set; }
    private string? _replacement;

    /// <param name="found">说明时这个位置上是哪个文件，见 <see cref="Files.SeenFile"/>。</param>
    internal void ReportReplaced(string notice, string? found) => (ReplacedNotice, _replacement, _reportedAt) = (notice, found, Stopwatch.GetTimestamp());
    private long _reportedAt;

    /// <summary>说明出来有一会儿了。双击“入库”时，第二下点下去说明才刚出来，不能算用户看过了。</summary>
    internal bool HasBeenRead => Stopwatch.GetElapsedTime(_reportedAt) >= TimeSpan.FromSeconds(1);

    /// <summary>用户看过说明，确认现在的文件还是这部作品。只对这一次入库有效，没有成功的话还要核对的仍然是同一个文件。</summary>
    internal bool IsFileAccepted { get; set; }

    /// <summary>用户核对过的是哪个文件。没有核对过时为空。说明过换掉了，他又看着换上来的那个改选了作品，也算核对过。</summary>
    internal string? AcceptedFile => IsFileAccepted || ReplacedNotice == null ? _replacement : null;

    /// <summary>同样的内容又提交了一次。上一次说明过文件换掉了的，他核对过的就是说明时的那个，原来的放回来了也行。上一次没能退回去的，还要接着退，已经入了库的，存下的还是那一次的。</summary>
    internal void Repeat(MediaDraft last) => (_replacement, Committed, _saved, _movedTitle) = (last._replacement, last.Committed, last._saved, last._movedTitle);

    private object?[]? _saved; // 已经入了库的是哪一份资料，见 Describe。没有入过库、又退了回来的为空

    /// <summary>刚刚入了库，存下的就是现在这一份。</summary>
    internal void RecordSaved() => (_saved, _formerTitle) = (Describe(Preview, OwnTitle), null);

    /// <summary>入了库之后又改过。</summary>
    internal bool HasChanged => _saved?.SequenceEqual(Describe(Preview, OwnTitle)) == false;

    /// <summary>已经入了库，又提交了一次。还是那一份的就是它，又改过的没有存，不能说成存好了：别的窗口可能也改过，不能盖掉。</summary>
    /// <param name="now">库里现在的，见 <see cref="HasChanged"/>。改过的那几样在库里也已经是这样了的（照说明打开那部作品改好了），不用再存。</param>
    internal void EnsureSaved(MediaBase? now)
    {
        if (HasChanged && !(now != null && Describe(Preview, OwnTitle).Zip(_saved!, Describe(now, now.Title)).All(field => Equals(field.First, field.Second) || Equals(field.First, field.Third))))
            throw new MediaConflictException(_movedTitle != null ? "库里原来的那一部已经跟到了这个位置。后来又改过的没有存，请打开这部作品再改。" : "第一次提交的资料已经入库，后来又改过的没有存。请打开这部作品再改。");
        Preview.Title = now?.Title ?? _movedTitle ?? Preview.Title;
    }

    private string? _formerTitle; // 提交之前的标题。这一次已经存下了的为空

    /// <summary>照用户在对话框里填的标题提交。</summary>
    internal void Retitle(string title) => (_formerTitle, Preview.Title) = (Preview.Title, title);

    /// <summary>没有入库成功的，标题还是提交之前的。这一次写进了库里、又退回成候选的，照存下的那一份，不然再打开的时候看着像是用户又改过。</summary>
    internal void RestoreTitle() => (Preview.Title, _formerTitle) = (_formerTitle ?? Preview.Title, null);

    // 提交之前用户改得了的。图片这些改不了，不用比，也太大
    private static object?[] Describe(MediaBase media, string title) =>
        [title, media.GetType(), media.Category.Id, media.Summary, media.SummaryTranslated, media.Description, media.DescriptionTranslated, media.ReleaseDate, media.Rating];

    // 跟过来的是库里原来的那一部时，预览换成了那一部的标题，没有再改过的还是这份草稿自己的
    private string OwnTitle => _ownTitle != null && Preview.Title == _movedTitle ? _ownTitle : Preview.Title;

    /// <summary>用户是看着 <paramref name="other"/> 说的那个文件改选了这部作品的。</summary>
    internal void LookAtFileOf(MediaDraft other)
    {
        (_source.FileKey, _replacement, _source.IsFolder) = (other._replacement ?? other._source.FileKey ?? _source.FileKey, other._replacement, other._source.IsFolder);
        if (other._replacement == null) _source.Sight = other._source.Sight ?? _source.Sight; // 那个文件是那时候看的，之后别的窗口里可能看出换过
    }

    public string? OriginalTitle => _source.Revision?.Title;
    public string? SuggestedTitle { get; private set; }
    public string? RefreshNotice
    {
        get
        {
            if (OriginalTitle == null || _source.FieldsAtRead is not { } present) return null;
            var fields = MediaRefresh.Present(Preview) & ~present;
            var changes = fields == RefreshFields.None ? "没有其他空缺可补齐。" :
                $"将补齐{string.Join("、", MediaRefresh.Describe(fields))}中仍为空的项目。";
            return $"当前标题“{OriginalTitle}”，识别标题“{SuggestedTitle}”。“更新资料”只补空缺：{changes}" +
                   "已经填写的内容、收藏、关联和入口文件保持不变。原来认错了作品时，请用“换成这部作品”。";
        }
    }

    /// <summary>两份草稿读到的是同一个版本，中间没有被重新识别、入库或移动过。</summary>
    public bool IsSameVersion(MediaDraft other) => _source.FullPath == other._source.FullPath && _source.Revision == other._source.Revision;

    internal void PrepareRefresh(string? customTitle)
    {
        SuggestedTitle = Preview.Title;
        if (!string.IsNullOrWhiteSpace(customTitle)) Preview.Title = customTitle.Trim();
        else if (OriginalTitle != null) Preview.Title = OriginalTitle;
    }

    internal MediaDraft(MediaBase preview, WorkMatch? match = null)
    {
        ArgumentNullException.ThrowIfNull(preview.Source);
        Match = match;
        _source = preview.Source.Copy();
        CacheOnly = preview.CacheOnly;
        Preview = preview;
    }

    // 预览组件可修改标题等资料，但不能把待确认版本指向另一个来源或改变联网策略。
    internal MediaBase PrepareImport()
    {
        var candidate = ForImport(Preview);
        candidate.Source = _source.Copy();
        candidate.CacheOnly = CacheOnly;
        return candidate;
    }

    internal void Accept(MediaSource source, int mediaId = 0)
    {
        (ReplacedNotice, _replacement) = (null, null);
        var sight = _source.Sight;
        _source = source.Copy();
        _source.Sight ??= sight; // 从库里读出来的没有
        Preview.Source = source.Copy();
        Preview.Id = mediaId;
    }

    /// <summary>
    /// 入库之前的那一下换成了另一个，要去找原来的那一个：照最后一次核对时看到的找，入库之前就记着换过的还记着。用户核对过换上来的那一个的，识别时看到的已经不算数了。
    /// 没有样本的，只有大小和时间一样说明不了是它，见 <see cref="Files.SeenFile.Distrust"/>。只是那一下存储断开、它刚好改了名的，没有看出换过，不算。
    /// </summary>
    internal void LookFor(Files.FilesService.Look look, long now)
    {
        var seen = look.IsUnread ? look.Whole ?? _source.FileKey : Files.SeenFile.Distrust(look.Whole ?? _source.FileKey);
        _source.Sight = Files.SeenFile.WasAccepted(look.Whole) || _source.Sight is not { } sight ? new(new(_source.FullPath, null, now), look, seen, now)
            : sight with { Look = look with { Folders = sight.Look.Folders, Beside = sight.Look.Beside }, FileKey = seen };
    }

    /// <summary>入了库又撤回，退回成了候选。</summary>
    internal bool IsReturned { get; private set; }

    /// <summary>撤回之后存成候选的资料，不带刚才入库的编号。</summary>
    internal MediaBase PrepareReturn()
    {
        var media = ForImport(Preview);
        (media.Id, media.Title) = (0, _ownTitle ?? media.Title);
        return media;
    }

    /// <param name="saved">退回之后的来源，带着候选的版本。</param>
    /// <param name="seen">这份草稿说的是哪个文件。放回去的是用户原来的那一份候选时，来源上记着的是那一份的。</param>
    internal void Return(MediaSource saved, string? seen)
    {
        Accept(saved);
        Remember(seen);
        (Preview.Title, _ownTitle, _movedTitle, _saved, _formerTitle) = (_ownTitle ?? Preview.Title, null, null, null, null);
        (Removal, Moved, MovedFrom, IsReturned) = (null, null, null, true);
    }

    // 原记录的资料（包括用户改过的标题）保持不变，预览只是用来找到它。
    internal void AcceptMoved(MediaBase existing, string movedFrom)
    {
        Accept(existing.Source!, existing.Id);
        (_ownTitle, _movedTitle, Preview.Title) = (Preview.Title, existing.Title, existing.Title);
        MovedFrom = movedFrom;
    }
    private string? _ownTitle, _movedTitle; // 跟过来的是库里原来的那一部时，这份草稿自己的标题，和那一部的

    internal static MediaBase ForImport(MediaBase media) => MediaSnapshot.Import.Copy(media);
}
