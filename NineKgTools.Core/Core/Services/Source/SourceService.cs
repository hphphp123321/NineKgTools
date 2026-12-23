using System.Collections.Concurrent;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using Microsoft.EntityFrameworkCore;
using Serilog;

namespace NineKgTools.Core.Services.Source;

/// <summary>作品登记的位置现在的状态。读不到不等于不存在。</summary>
public enum SourceLocation
{
    /// <summary>暂时不可访问：没有权限、设备没接上、网络盘没有答复，或者上级目录是空的。</summary>
    Unavailable,

    /// <summary>还在原来的位置。</summary>
    Present,

    /// <summary>存储读得到，但原来的位置上没有了。</summary>
    Missing
}

/// <summary>
/// 媒体源服务，负责处理媒体源的增删改查
/// </summary>
public class SourceService
{
    private readonly MediaDbContext _dbContext;
    private readonly Config _config;
    private readonly StorageProbe _storage;
    private readonly SourceDiscovery _discovery;

    public SourceService(MediaDbContext dbContext, Config config, StorageProbe storage, SourceDiscovery discovery)
    {
        _dbContext = dbContext;
        _config = config;
        _storage = storage;
        _discovery = discovery;
    }

    /// <summary>
    /// 寻找数据库中的MediaSource
    /// </summary>
    public async Task<MediaSource?> FindMediaSourceAsync(MediaSource mediaSource)
    {
        return await _dbContext.MediaSources
            .Include(m => m.MediaBase)
            .SingleOrDefaultAsync(m => m.FullPath == mediaSource.FullPath);
    }

    // 同一条 SQL 取得来源、正式关联和待入库版本。快照不持有 EF 导航。只读数据库，没有登记过的来源只有路径。
    internal async Task<(MediaSource Source, MediaBase? Pending)> ReadForIdentificationAsync(string path, CancellationToken ct)
    {
        var row = await _dbContext.MediaSources.AsNoTracking().Where(s => s.FullPath == path)
            .Select(s => new
            {
                Source = s, Media = s.MediaBase,
                HasPoster = s.MediaBase != null && s.MediaBase.Poster != null,
                HasPictures = s.MediaBase != null && s.MediaBase.Pictures.Any(),
                Pending = _dbContext.PendingIdentifications.FirstOrDefault(p => p.MediaSourceId == s.Id)
            }).SingleOrDefaultAsync(ct);
        var pending = row?.Pending == null ? null : PendingIdentificationService.EnsureReadable(row.Pending);
        var source = row?.Source ?? new MediaSource { FullPath = path };
        source.MediaBase = row?.Media;
        source.Revision = SourceRevision.Read(source, row?.Pending);
        if (row?.Media != null)
            source.FieldsAtRead = MediaRefresh.Present(row.Media, row.HasPoster, row.HasPictures);
        if (pending != null) pending.Source = source.Copy();
        return (source, pending);
    }

    // 在写事务中验证。旧预览不能消费后来替换的草稿，也不能在删除后复活来源。
    internal static void ValidateSnapshot(MediaSource snapshot, MediaSource? current, PendingIdentification? pending)
    {
        var version = SourceRevision.Read(current, pending);
        if (current != null && !version.IsConsistent(current))
            throw new MediaConflictException("来源和入库记录状态不一致，请核对后重试。");

        if (snapshot.Revision is { } expected)
        {
            if (expected != version)
                throw new MediaConflictException("来源或待入库结果已变更，请刷新后重试。");
        }
        else if (pending != null)
            throw new MediaConflictException("已有待入库结果，请刷新后重新确认。");
        else if (snapshot.Id != 0 && (current == null || current.Id != snapshot.Id ||
            (snapshot.Identified && !current.Identified)))
            throw new MediaConflictException("来源已移除或状态已变更，请刷新后重试。");
    }

    /// <summary>
    /// 来源在磁盘上改名或移动后，让原记录跟随到新路径。已入库媒体、待确认结果和入口文件一并保留。
    /// 只在旧路径确认已不存在、新路径存在时处理；目标路径已有记录的那一条保持原样，不会被覆盖。
    /// 改名的是文件夹时，里面单独登记过的来源一并跟随，不论文件夹自己有没有记录，见 <see cref="FindInsideAsync"/>。
    /// </summary>
    /// <param name="unread">新位置暂时读不到，还没有结论时调用，参数是哪个位置。它和里面其余的来源互不影响，恢复之后可以再调用一次。</param>
    /// <returns>
    /// 原路径上那条记录移动后所处的状态。原路径没有记录、或新路径已被占用时返回 null，
    /// 由调用方把这个路径交回新增和缺失流程（文件夹内的来源此时已经跟随完毕）。
    /// </returns>
    internal async Task<SourceState?> MoveAsync(string oldPath, string newPath, CancellationToken ct, Action<string>? unread = null)
    {
        oldPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(oldPath));
        newPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(newPath));
        // 一个路径不可能被改名成自己的上级或下级目录。系统通知不完整时会给出这样的路径
        //（例如新名字缺失时得到的是监控目录本身），照着改会把记录指到整个目录上。
        // 只改大小写时，不区分大小写的磁盘上新旧路径指向同一个对象：旧路径“仍存在”是正常的，两个路径也谈不上谁包含谁。
        var onlyCase = string.Equals(oldPath, newPath, StringComparison.OrdinalIgnoreCase);
        if (oldPath == newPath || !onlyCase && (SourcePresence.IsInside(newPath, oldPath) || SourcePresence.IsInside(oldPath, newPath))) return null;
        var seen = await ReadSeen(_dbContext.MediaSources.Where(s => s.FullPath == oldPath)).SingleOrDefaultAsync(ct);
        // 文件系统的探测都在写事务开始之前完成，存储没有答复时不当成改名。
        // 旧路径读不到（没有权限、I/O 出错）时无法判断它是否真的被改走了，同样不能当成改名。
        var state = PathState.Unknown;
        var (answered, moved) = await _storage.ReadAsync(newPath, () =>
        {
            if ((state = SourcePresence.Probe(newPath)) != PathState.Present) return null;
            var key = _storage.Inspect(newPath).Identity ?? FileIdentity.Read(newPath);
            var isSamePlace = onlyCase && (SourceDiscovery.PathComparer.Equals(oldPath, newPath) || key != null && key == FileIdentity.Read(oldPath));
            if (!isSamePlace && SourcePresence.Probe(oldPath) != PathState.Missing) return null;
            // 改名会更新上一级文件夹的修改时间。它和里面各级文件夹、文件的时间来自同一个文件系统，可以比较
            var renamedAt = Directory.GetLastWriteTimeUtc(Path.GetDirectoryName(newPath)!);
            return new
            {
                IsFolder = Directory.Exists(newPath), Key = key, IsSame = seen == null || CanBeRenamed(seen, key, newPath, renamedAt), RenamedAt = renamedAt
            };
        }, ct, patient: true);
        if (!answered || state == PathState.Unknown) unread?.Invoke(newPath);
        if (moved == null) return null;
        var (isFolder, newKey, isSame) = (moved.IsFolder, moved.Key, moved.IsSame);
        var inside = isFolder ? await FindInsideAsync(oldPath, newPath, moved.RenamedAt, isSame, unread, ct) : [];

        await using var transaction = await _dbContext.Database.BeginTransactionAsync(ct);
        SourceState? result = null;
        var source = await _dbContext.MediaSources.Include(s => s.MediaBase)
            .SingleOrDefaultAsync(s => s.FullPath == oldPath, ct);
        // 拒绝迟到的改名事件：新位置上已经是另一个文件。核对之后记录又变过的、刚登记的，看到的也不算数。
        if (source != null && isSame && seen?.Matches(source) == true && !await _dbContext.MediaSources.AnyAsync(s => s.FullPath == newPath, ct))
        {
            var hasPending = await _dbContext.PendingIdentifications.AnyAsync(p => p.MediaSourceId == source.Id, ct);
            source.EntryFilePath = SourcePresence.Rebase(source.EntryFilePath, oldPath, newPath);
            source.FullPath = newPath;
            source.FileKey = SeenFile.Follow(source.FileKey, newKey);
            // 还没识别成功的单个文件：分类是按扩展名猜的，换了扩展名就要重新猜，接下来的识别才会去找对的站点。
            // 用户手动改过分类的（与按旧名字猜的不一致）保持不动。已入库和待确认的来源不改。
            if (!source.IsFolder && source.MediaBase == null && !hasPending &&
                source.PossibleTopCategory == MediaSourceExtensions.GetMediaTopCategory(oldPath))
                source.PossibleTopCategory = MediaSourceExtensions.GetMediaTopCategory(newPath);
            result = source.Classify(source.MediaBase != null, hasPending);
        }

        // 文件夹内单独登记过的来源随文件夹一起移动，与文件夹自己有没有记录、能不能移动无关：
        // 只登记了里面某个文件的文件夹改名后，那个文件的记录同样要跟到新路径。
        // 记录原地改写，已入库媒体和待确认结果都挂在同一条记录上，不受影响。目标路径已有记录的保持原样。
        var nested = 0;
        if (inside.Count > 0)
        {
            var children = await Inside(oldPath).Include(s => s.MediaBase).ToDictionaryAsync(s => s.Id, ct);
            var taken = (await Inside(newPath).Select(s => s.FullPath).ToListAsync(ct)).ToHashSet();
            foreach (var (before, target, key) in inside)
            {
                if (!children.TryGetValue(before.Id, out var child) || !before.Matches(child) || !taken.Add(target)) continue;
                child.EntryFilePath = SourcePresence.Rebase(child.EntryFilePath, oldPath, newPath);
                child.FullPath = target;
                child.FileKey = SeenFile.Follow(child.FileKey, key);
                nested++;
            }
        }

        if (result == null && nested == 0) return null;
        await _dbContext.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        if (nested > 0)
            Log.Information("文件夹改名，其中 {Count} 条来源记录跟随到新路径: {OldPath} -> {NewPath}",
                nested, oldPath, newPath);
        return result;
    }

    /// <summary>核对磁盘之前读到的来源。之后写入时要再比较一次，中间可能又被移动、入库或者重新识别过。</summary>
    private sealed record SeenSource(int Id, string FullPath, string? EntryFilePath, bool IsFolder, string? FileKey, bool IsImported)
    {
        public bool Matches(MediaSource now) => (now.Id, now.FullPath, now.EntryFilePath, now.FileKey, now.MediaBase != null) ==
            (Id, FullPath, EntryFilePath, FileKey, IsImported);
    }

    private static IQueryable<SeenSource> ReadSeen(IQueryable<MediaSource> sources) => sources.AsNoTracking()
        .Select(s => new SeenSource(s.Id, s.FullPath, s.EntryFilePath, s.IsFolder, s.FileKey, s.MediaBase != null));

    // 改名之前很久就是这样了，不是改名之后才放进去的。读不到时间的不算。
    private static bool IsLongBefore(DateTime time, DateTime renamedAt) => time.Year > 1601 && time.AddMinutes(10) < renamedAt;

    /// <summary>
    /// 系统说来源改了名，新位置上的是不是它。知道是另一个才说不是，没有标识可以比较的相信系统的通知。
    /// 整个库搬到新硬盘之后，创建时间全变了，内容没有变，改名之前很久就在那里了，也是它。已入库的只有内容一样还不够，刚拷出来的另一份不能接管原来的记录。
    /// </summary>
    private static bool CanBeRenamed(SeenSource source, string? identity, string path, DateTime renamedAt) =>
        SeenFile.ReadIdentity(source.FileKey) is not { } before || identity == null || FileIdentity.IsSame(before, identity) ||
        SeenFile.HasSameContent(source.FileKey, path) && (!source.IsImported || IsLongBefore(File.GetCreationTimeUtc(path), renamedAt));

    private IQueryable<MediaSource> Inside(string folder)
    {
        var prefix = folder + Path.DirectorySeparatorChar;
        return _dbContext.MediaSources.Where(s => s.FullPath.StartsWith(prefix));
    }

    /// <summary>
    /// 改名的文件夹里单独登记过的来源，以及它们的新位置。逐个限时核对，互不影响：
    /// 换成了别的文件、不在了或者暂时读不到的不在返回里，记录留在原处，等恢复之后再核对或者由用户处理。
    /// </summary>
    /// <param name="isSameFolder">新位置上还是那个文件夹。不是的话，只有能认出来的才算跟着移动过去了。</param>
    private async Task<List<(SeenSource Source, string Target, string? Key)>> FindInsideAsync(string oldPath, string newPath, DateTime renamedAt, bool isSameFolder,
        Action<string>? unread, CancellationToken ct)
    {
        var sources = (await ReadSeen(Inside(oldPath)).ToListAsync(ct)).Select(source => (Source: source, Target: SourcePresence.Rebase(source.FullPath, oldPath, newPath)!))
            .Where(s => s.Target != s.Source.FullPath).ToArray();

        // 往文件夹里放、从里面拿走东西，它的修改时间一定会变。改名之前很久就没有动过的，里面还是原来登记的那些。
        // 登记之后重新保存过、换过更好的版本的，标识和内容都对不上，不能当成改名之后才换掉的。
        var untouched = new ConcurrentDictionary<string, bool>();
        bool IsUntouched(string folder) => untouched.GetOrAdd(folder, _ => IsLongBefore(Directory.GetLastWriteTimeUtc(folder), renamedAt) &&
            (folder == newPath || IsUntouched(Path.GetDirectoryName(folder)!)));

        FoundFile? Look(SeenSource source, string target, out PathState state)
        {
            var now = _storage.Inspect(target);
            state = now.State;
            if (now.State == PathState.Missing || source.FileKey != null && now.IsFolder != source.IsFolder) return null;
            if (IsUntouched(Path.GetDirectoryName(target)!)) return now;
            return now.State == PathState.Present && (source.FileKey != null || isSameFolder) && CanBeRenamed(source, now.Identity, target, renamedAt) ? now : null;
        }

        var found = new FoundFile?[sources.Length];
        await Parallel.ForEachAsync(Enumerable.Range(0, sources.Length), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (i, token) =>
        {
            var (source, target) = sources[i];
            var (answered, state) = (false, PathState.Unknown);
            try { (answered, found[i]) = await _storage.ReadAsync(target, () => Look(source, target, out state), token, patient: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Debug(ex, "没能核对改名之后的来源: {Path}", target); }
            if (found[i] != null) return;
            if (!answered || state == PathState.Unknown) unread?.Invoke(target);
            else Log.Warning("文件夹改名后，新位置上不是原来的文件，记录留在原处: {Path}", source.FullPath);
        });
        return sources.Select((s, i) => (s.Source, s.Target, File: found[i])).Where(s => s.File != null).Select(s => (s.Source, s.Target, s.File!.Identity)).ToList();
    }

    /// <summary>
    /// 作品登记的位置现在能不能访问。它所在的目录或监控目录读不到、为空时不算找不到。
    /// 断开的网络盘可能很久都没有答复，等一会儿没有结果也按暂不可访问处理。
    /// </summary>
    /// <param name="patient">结果决定要不要写入时多等一会儿，见 <see cref="StorageProbe.PatientLimit"/>。</param>
    public async Task<SourceLocation> CheckLocationAsync(string path, CancellationToken ct = default, bool patient = false)
    {
        var watchFolders = _config.Source.WatchFolders.ToArray();
        var (answered, location) = await _storage.ReadAsync(path, () =>
            SourcePresence.Inspect(path).State == PathState.Present ? SourceLocation.Present
            : SourcePresence.IsConfirmedMissing(path, watchFolders) ? SourceLocation.Missing : SourceLocation.Unavailable, ct, patient);
        return answered ? location : SourceLocation.Unavailable;
    }

    /// <summary>
    /// 把已入库媒体的来源记录改到新路径，并替换新路径上尚未入库的记录（连同它的待确认结果）。
    /// 原路径确认已不存在、入口文件确实可用，都由调用方在事务开始之前核对好，这里不访问文件系统。
    /// </summary>
    /// <param name="entry">改到新路径后使用的入口文件，见 <see cref="SourcePresence.ResolveEntry"/>。</param>
    internal async Task RelinkAsync(MediaSource moved, MediaSource? replaced, MediaSource target, string? entry,
        CancellationToken ct)
    {
        if (replaced != null)
        {
            if (replaced.MediaBase != null) throw new MediaConflictException("新路径已关联其他媒体，已保留原记录。");
            // 路径有唯一索引，先腾出新路径再改写。待确认结果随来源记录级联删除。
            _dbContext.MediaSources.Remove(replaced);
            await _dbContext.SaveChangesAsync(ct);
        }

        moved.EntryFilePath = entry;
        moved.FullPath = target.FullPath;
        moved.IsFolder = target.IsFolder;
        moved.MarkImported();
        await _dbContext.SaveChangesAsync(ct);
    }

    /// <summary>按链接文本粗筛媒体。链接列是 JSON 文本，精确比较由调用方在内存中完成。</summary>
    internal Task<List<int>> FindMediaIdsByLinkAsync(Uri link, CancellationToken ct)
    {
        // 旧数据迁移而来的链接可能是未转义的写法，两种写法都要找。
        var escaped = link.AbsoluteUri;
        var readable = link.ToString();
        return _dbContext.Database
            .SqlQuery<int>($"SELECT Id AS Value FROM Medias WHERE instr(Links, {escaped}) > 0 OR instr(Links, {readable}) > 0")
            .ToListAsync(ct);
    }

    /// <summary>
    /// 把这次没有结果的来源留在待识别列表。<paramref name="failures"/> 不为空表示站点没能答复，下次扫描会再试；
    /// 为空表示站点都答复了，确实没有匹配，例行扫描不再重复查询。
    /// </summary>
    /// <param name="sourceId">查询开始时读到的来源编号。不为 0 时只更新那一条：用户在查询期间移除的来源不会被加回来。</param>
    /// <param name="found">识别时在磁盘上看到的来源。没能读到时为空，这里不再访问磁盘，先按名字登记。</param>
    /// <returns>来源编号。来源已移除、已有识别结果时没有改动，返回 0。</returns>
    internal async Task<int> RememberUnidentifiedAsync(string path, int sourceId, IReadOnlyList<SiteFailure>? failures,
        MediaSource? found, CancellationToken ct)
    {
        var added = sourceId == 0 ? found?.Copy() ?? MediaSource.Guess(path) : null;
        if (added != null) (added.Id, added.SiteFailures) = (0, failures);
        await using var transaction = await _dbContext.Database.BeginTransactionAsync(ct);
        if (added == null || await _dbContext.MediaSources.AnyAsync(s => s.FullPath == path, ct))
        {
            // 查询期间可能已由另一个窗口入库或暂存，只改仍未识别的来源。
            var current = Unidentified(_dbContext).Where(s => s.FullPath == path && (sourceId == 0 || s.Id == sourceId));
            var updated = await current.ExecuteUpdateAsync(set => set.SetProperty(s => s.SiteFailures, failures), ct);
            var id = updated == 0 ? 0 : await current.Select(s => s.Id).SingleAsync(ct);
            // 登记时读不到磁盘的，类型是按名字猜的。这次看到了就更正，用户自己选过的分类不动。
            if (id != 0 && found != null)
            {
                if (found.FileKey is { } key) await current.ExecuteUpdateAsync(set => set.SetProperty(s => s.FileKey, key), ct); // 文件可能已经换过
                await current.Where(s => s.IsFolder != found.IsFolder).ExecuteUpdateAsync(set => set.SetProperty(s => s.IsFolder, found.IsFolder)
                    .SetProperty(s => s.PossibleTopCategory, found.PossibleTopCategory)
                    .SetProperty(s => s.EntryFilePath, found.EntryFilePath).SetProperty(s => s.EntryFileKey, (string?)null), ct);
                await current.Where(s => s.PossibleTopCategory == TopCategory.Unknown)
                    .ExecuteUpdateAsync(set => set.SetProperty(s => s.PossibleTopCategory, found.PossibleTopCategory), ct);
            }
            await transaction.CommitAsync(ct);
            return id;
        }
        _dbContext.MediaSources.Add(added);
        await _dbContext.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return added.Id;
    }

    /// <summary>提交后台任务时记下来源现在的样子。</summary>
    internal async Task<SourceBaseline> ReadBaselineAsync(string path, CancellationToken ct)
    {
        var moment = _discovery.Now;
        var row = await _dbContext.MediaSources.AsNoTracking().Where(s => s.FullPath == path)
            .Select(s => new { Source = s, Pending = _dbContext.PendingIdentifications.FirstOrDefault(p => p.MediaSourceId == s.Id) })
            .SingleOrDefaultAsync(ct);
        return new SourceBaseline(row?.Source.Id ?? 0, PendingRevision.Read(row?.Pending), moment);
    }

    /// <summary>提交之后，来源被用户移除，或者移除后又重新登记过。</summary>
    internal bool IsGone(SourceBaseline baseline, MediaSource now) =>
        baseline.SourceId > 0 && now.Id != baseline.SourceId || now.Id == 0 && IsDismissed(baseline, now.FullPath);

    /// <summary>提交之后，用户在这个位置上移除过来源或作品，或者丢弃过候选。只看内存。</summary>
    internal bool IsDismissed(SourceBaseline baseline, string path) => _discovery.IsDismissedSince(path, baseline.Moment);

    /// <summary>因为站点没能答复，或者所在的存储读不到，而留在待识别列表里的来源。</summary>
    internal Task<List<MediaSource>> GetFailedAsync(CancellationToken ct) =>
        Unidentified(_dbContext).AsNoTracking().Where(s => s.SiteFailures != null).OrderBy(s => s.Id).ToListAsync(ct);

    /// <summary>
    /// 批量查询给定路径列表中已存在 MediaSource 记录的 path→Id 映射。
    /// 用于 SourcesPage 等场景判断哪些路径已经被识别过，决定是否显示"查看详情"按钮。
    /// 不在数据库的路径不会出现在结果字典中。
    /// </summary>
    public Task<Dictionary<string, int>> GetIdsForPathsAsync(IEnumerable<string> paths) =>
        GetIdsForPathsAsync(paths, CancellationToken.None);

    internal async Task<Dictionary<string, int>> GetIdsForPathsAsync(IEnumerable<string> paths, CancellationToken ct)
    {
        var pathList = paths.ToList();
        if (pathList.Count == 0)
            return new Dictionary<string, int>();

        var found = await _dbContext.MediaSources
            .Where(m => pathList.Contains(m.FullPath))
            .Select(m => new { m.FullPath, m.Id })
            .ToListAsync(ct);

        return found.ToDictionary(x => x.FullPath, x => x.Id);
    }
    
    public async Task<MediaSource?> GetDetailsAsync(int id)
    {
        var row = await _dbContext.MediaSources.AsNoTracking()
            .Include(s => s.MediaBase).ThenInclude(m => m!.Poster)
            .Where(s => s.Id == id)
            .Select(s => new
            {
                Source = s, Pending = _dbContext.PendingIdentifications.FirstOrDefault(p => p.MediaSourceId == s.Id)
            }).SingleOrDefaultAsync();
        if (row == null) return null;
        row.Source.Revision = SourceRevision.Read(row.Source, row.Pending);
        return row.Source;
    }

    // 查询和条件删除共用完全相同的条件。即使标志被旧版本写错也不能级联删除关联。
    internal static IQueryable<MediaSource> Unidentified(MediaDbContext db) =>
        db.MediaSources.Where(s => !s.Identified && !s.InDatabase && s.MediaBase == null &&
            !db.PendingIdentifications.Any(p => p.MediaSourceId == s.Id));

    internal Task<bool> IsUnidentifiedAsync(MediaSource source, CancellationToken ct) =>
        Unidentified(_dbContext).AnyAsync(s => s.Id == source.Id && s.FullPath == source.FullPath, ct);

    public Task<List<MediaSource>> GetUnidentifiedAsync() =>
        Unidentified(_dbContext).AsNoTracking().OrderByDescending(s => s.FullPath).ToListAsync();

    public async Task SetCategoryAsync(MediaSource snapshot, TopCategory category)
    {
        var changed = await _dbContext.MediaSources
            .Where(s => s.Id == snapshot.Id && s.PossibleTopCategory == snapshot.PossibleTopCategory)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.PossibleTopCategory, category));
        if (changed != 1) throw new MediaConflictException("来源分类已变更，请刷新后重试。");
    }

    public async Task SetEntryFileAsync(MediaSource snapshot, string path)
    {
        // 存储没有答复时照样保存用户的选择，只是以后认不出这个文件改过名。
        var entryKey = snapshot.IsFolder ? (await _storage.ReadAsync(path, () => FileIdentity.Read(path))).Value : null;
        var changed = await _dbContext.MediaSources
            .Where(s => s.Id == snapshot.Id && s.FullPath == snapshot.FullPath && s.EntryFilePath == snapshot.EntryFilePath)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.EntryFilePath, path)
                .SetProperty(s => s.EntryFileKey, entryKey));
        if (changed != 1) throw new MediaConflictException("来源入口已变更，请刷新后重试。");
    }

    // 界面列表可能早于另一个窗口的确认操作，不能直接删除从列表传来的实体。
    public async Task RemoveUnidentifiedAsync(int id, CancellationToken ct = default)
    {
        var path = await Unidentified(_dbContext).Where(s => s.Id == id).Select(s => s.FullPath).SingleOrDefaultAsync(ct);
        var removed = await Unidentified(_dbContext).Where(s => s.Id == id).ExecuteDeleteAsync(ct);
        if (path == null || removed != 1) throw new MediaConflictException("来源已被处理或移除，请刷新后重试。");
        _discovery.RecordDismissal(path);
    }

    /// <summary>作品连同来源被用户移出媒体库之后调用，排队的旧任务不会再把它加回来。</summary>
    internal void RecordDismissal(string path) => _discovery.RecordDismissal(path);

    /// <summary>补扫时查登记过的路径，值是不用再识别。上次因为存储读不到而没识别的还要识别，补扫就是因为存储恢复了。</summary>
    internal async Task<Dictionary<string, bool>> FindSettledAsync(IReadOnlyCollection<string> paths, CancellationToken ct)
    {
        var known = await _dbContext.MediaSources.AsNoTracking().Where(s => paths.Contains(s.FullPath))
            .Select(s => new { s.FullPath, s.SiteFailures }).ToListAsync(ct);
        return known.ToDictionary(s => s.FullPath, s => s.SiteFailures?.Any(f => f.Problem == SiteProblem.Storage) != true, SourceDiscovery.PathComparer);
    }

    public async Task RemoveMediaSourceAsync(MediaSource mediaSource)
    {
        _dbContext.MediaSources.Remove(mediaSource);
        await _dbContext.SaveChangesAsync();
    }

    public async Task<MediaSource> AddMediaSourceAsync(MediaSource mediaSource)
    {
        await _dbContext.MediaSources.AddAsync(mediaSource);
        await _dbContext.SaveChangesAsync();
        
        return mediaSource;
    }
}
