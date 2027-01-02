using System.Collections.Concurrent;
using System.Text.Json;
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
public partial class SourceService
{
    private readonly MediaDbContext _dbContext;
    private readonly Config _config;
    private readonly StorageProbe _storage;
    private readonly SourceDiscovery _discovery;
    private readonly FileOwners _owners;

    public SourceService(MediaDbContext dbContext, Config config, StorageProbe storage, SourceDiscovery discovery)
    {
        _dbContext = dbContext;
        _config = config;
        _storage = storage;
        _discovery = discovery;
        _owners = new FileOwners(dbContext, storage, config);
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

    internal const string FileChanged = "识别期间这个位置上的文件变过，不能确定还是同一个，没有保存这次的结果。请核对之后再识别一次。";

    /// <summary>
    /// 在写事务中验证。旧预览不能消费后来替换的草稿，也不能在删除后复活来源。
    /// 用户点的识别，问站点的时候后台也识别出来了、登记了的，照样换成他的：选了哪个站点、哪个编号，后台不知道。
    /// 要能确认说的是同一个文件：原来的可能已经挪走，在这个位置上又放进来另一个，后台识别的是那一个，不能盖掉。光看记下的分不出来的，核对过再写，见 <see cref="MediaConflictException.Unconfirmed"/>。
    /// </summary>
    internal static void ValidateSnapshot(SourceDiscovery discovery, MediaSource snapshot, MediaSource? current, PendingIdentification? pending)
    {
        var version = SourceRevision.Read(current, pending);
        if (current != null && !version.IsConsistent(current))
            throw new MediaConflictException("来源和入库记录状态不一致，请核对后重试。");

        if (snapshot.Revision is { } expected)
        {
            var isAutomatic = snapshot.IsRequested && version is { SourceId: > 0, MediaId: null } && (version.Pending == null ? expected.Pending == null : discovery.IsAutomatic(version.Pending));
            if (expected != version && !isAutomatic)
                throw new MediaConflictException("来源或待入库结果已变更，请刷新后重试。");
            // 没有匹配上的，版本不会变，看是不是别的任务后来又看过。用户在界面上保存的不管，换过的入库时另外请他核对。登记的时候存储没有答复、又没有候选的，记着的只有一个名字，没有可以盖掉的
            var its = current == null ? null : discovery.FindSight(current.Id);
            var isChanged = expected != version || snapshot.CheckedAt != null && its?.Moment > snapshot.Sight?.Moment;
            // 标识证明不了的，两边看到的大小、时间和内容的样本都一样，也是同一个。之后它可能又改了名、改过标签，到磁盘上就核对不出来了
            if (isChanged && current is { } now && (now.FileKey, pending) is not (null, null) && !SeenFile.IsSame(snapshot.FileKey, now.FileKey) && snapshot.Sight?.Confirmed != (now.FileKey ?? ""))
                throw new MediaConflictException(FileChanged) { Unconfirmed = now.FileKey ?? "", HasCandidate = pending != null, Candidate = pending == null || its == null ? null : its with { FileKey = SeenFile.Trust(now.FileKey) ?? its.FileKey } };
        }
        else if (pending != null)
            throw new MediaConflictException("已有待入库结果，请刷新后重新确认。");
        else if (snapshot.Id != 0 && (current == null || current.Id != snapshot.Id ||
            (snapshot.Identified && !current.Identified)))
            throw new MediaConflictException("来源已移除或状态已变更，请刷新后重试。");
    }

    /// <summary>
    /// 来源在磁盘上改名或移动后，让原记录跟随到新路径。已入库媒体、待确认结果和入口文件一并保留。
    /// 只在旧路径确认已不存在、新路径存在时处理；目标路径已有记录的那一条保持原样，不会被覆盖。没有匹配上、用户也没有动过的让开，见 <see cref="FindIdleAsync"/>。
    /// 改名的是文件夹时，里面单独登记过的来源一并跟随，不论文件夹自己有没有记录，见 <see cref="FindInsideAsync"/>。
    /// </summary>
    /// <param name="look">
    /// 这次改名的情况，见 <see cref="Renaming"/>。它之后可能又改过名，要到 <see cref="Renaming.Look.Path"/> 去核对。
    /// 暂时读不到的位置记在 <see cref="Renaming.Look.Unread"/> 里，和里面其余的来源互不影响，恢复之后可以再调用一次。
    /// </param>
    /// <returns>
    /// 原路径上那条记录移动后所处的状态。原路径没有记录、或新路径已被占用时返回 null，
    /// 由调用方把这个路径交回新增和缺失流程（文件夹内的来源此时已经跟随完毕）。
    /// </returns>
    internal async Task<SourceState?> MoveAsync(string oldPath, string newPath, CancellationToken ct, Renaming.Look? look = null)
    {
        look ??= new Renaming(oldPath, newPath).LookNow();
        oldPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(oldPath));
        newPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(newPath));
        var place = Path.TrimEndingDirectorySeparator(Path.GetFullPath(look.Path));
        // 一个路径不可能被改名成自己的上级或下级目录。系统通知不完整时会给出这样的路径
        //（例如新名字缺失时得到的是监控目录本身），照着改会把记录指到整个目录上。
        // 只改大小写时，不区分大小写的磁盘上新旧路径指向同一个对象：旧路径“仍存在”是正常的，两个路径也谈不上谁包含谁。
        var onlyCase = string.Equals(oldPath, place, StringComparison.OrdinalIgnoreCase);
        if (oldPath == place || !onlyCase && (SourcePresence.IsInside(place, oldPath) || SourcePresence.IsInside(oldPath, place))) return null;
        var seen = look.IsConcluded ? null : await ReadSeen(_dbContext, _dbContext.MediaSources.Where(s => s.FullPath == oldPath)).SingleOrDefaultAsync(ct);
        // 文件系统的探测都在写事务开始之前完成，存储没有答复时不当成改名。
        // 旧路径读不到（没有权限、I/O 出错）时无法判断它是否真的被改走了，同样不能当成改名。
        var (state, isRenamed) = (PathState.Unknown, false);
        var (answered, moved) = await _storage.ReadAsync(place, () =>
        {
            if ((state = SourcePresence.Probe(place)) != PathState.Present) return null;
            var key = _storage.Identify(place);
            var changed = new FileInfo(place).LinkTarget == null && _storage.RecordsRenames(Path.GetDirectoryName(place)!) ? FileIdentity.ReadChanged(place) : null; // 链接看到的是它指着的
            var renamedAt = look.GetTime(FileStamp.ReadTime(new DirectoryInfo(Path.GetDirectoryName(place)!)), changed);
            // 按原来的写法也找得到，列出来的却只有新的写法，才是只改了大小写的同一个位置。原来的写法找不到的，区分大小写，那是另一个名字，和别的改名一样核对
            var listed = onlyCase ? SourcePresence.FindSpelling(oldPath) : null;
            var isSamePlace = listed == place;
            if (listed == oldPath && SourcePresence.FindSpelling(place) == oldPath) return null; // 列出来的还是原来的写法：又改了回来，或者没有改成，FAT 上直接只改大小写就是这样
            if (seen != null && !isSamePlace && IsNewcomer(seen, place, look, isNameTaken: true)) seen = null; // 登记的是后来放到原来的名字上的那一个，改名的那一个自己没有登记过
            if (!isSamePlace && !look.HasLeft && !IsVacated(oldPath, seen, renamedAt))
            {
                if (SourcePresence.Probe(oldPath) == PathState.Unknown) state = PathState.Unknown; // 不知道它是不是真的改走了，恢复之后再看
                return null;
            }
            var created = FileIdentity.ReadCreated(key);
            // FAT 和 exFAT 说不出是什么时候改的名。它们接在本机上，时间是同一个，和收到通知的时候比
            var wasThere = IsBefore(created, renamedAt == DateTime.MinValue && !FileIdentity.IsProof(key) ? look.NoticedAt : renamedAt) || FileIdentity.CanBeRenamed(SeenFile.ReadIdentity(seen?.FileKey), key);
            isRenamed = seen == null ? look.IsCertain : IsRenamed(seen, key, place, look.IsCertain && (seen.FileKey == null || look.Recognises?.Invoke(oldPath) != false), wasThere);
            return new
            {
                IsFolder = Directory.Exists(place), IsSamePlace = isSamePlace, IsNameTaken = !isSamePlace && Directory.Exists(oldPath), Key = key, RenamedAt = renamedAt,
                // 等着确认的，识别之后换成了另一个的也跟着走，但是不能记成那里现在的那一个，不然入库时就看不出换过了。已入库的是用户自己换上了更好的版本
                _storage.ReadKeys(place, seen?.FileKey, key, oldPath, isKnown: seen is not { IsImported: false, FileKey: not null }).Keys
            };
        }, ct, patient: true);
        if (!answered || state == PathState.Unknown) look.Unread.Add(look.Path);
        look.IsMissing = answered && state == PathState.Missing;
        if (moved == null) return null;
        var (isSame, newKeys, newKey) = (isRenamed, moved.Keys, moved.Key);
        if (seen != null && (isRenamed || MustProve(seen)))
        {
            var (canTell, isStill) = await IsStillSameAsync(seen, place, isRenamed, look, ct);
            // 只改了大小写的还是那个位置，按原来的写法也找得到。看不出来、说不清的也照新的写法改，但是不能记成那里现在的那一个
            if (isStill == null && moved.IsSamePlace) (canTell, isStill, newKeys) = (true, true, default);
            if (!canTell) return await LookLaterAsync();
            isSame = isStill == true;
        }
        // 登记在通知说的这种写法上的可能已经不是它了，它自己照另一种写法登记着
        var (isClear, beside, isReplaced) = look.IsConcluded ? (true, null, false) : await FindBesideAsync(oldPath, place, newKey, isSame ? seen : null, ct);
        if (!isClear) return await LookLaterAsync();
        // 以前互换过名字、没能对过来的，用户照说明把名字改了回来。改了名的是另一部作品的文件，记录跟着走的话又错开了，留在原处正好对上。就登记在新的名字上、等一下要去掉的那一条不算
        if (isSame && seen != null && (beside != null ? isReplaced : await _owners.FindOwnerPathAsync(seen.ToKnown(), place, ct) is { } owner && (look.Prepare == null || owner != place))) isSame = false;
        if (seen != null) look.IsAnother = !isSame;
        var record = seen != null && isSame ? seen : beside;
        if (record != null && record == beside) newKeys = new(newKey, newKeys.Home);
        var (inside, left) = moved.IsFolder ? await FindInsideAsync(oldPath, place, newKey, moved.RenamedAt, look.IsAnother ? false : isSame ? true : null, moved.IsSamePlace, moved.IsNameTaken, record?.FullPath, look, ct) : ([], []);
        if (look.IsHere != null && !await look.IsHere())
        {
            look.Unread.Add(look.Path);
            return null;
        }
        if (look.IsOutdated) return null;
        // 新的名字、里面的和另一部那里是先后看的。看的时候又改了名，通知还没有到的话，看到的不是同一时刻的，对不到一起，要到最后的名字那里重新看
        if (await _storage.ReadAsync(place, () => SourcePresence.Probe(place), ct, patient: true) is (true, PathState.Missing))
        {
            look.IsMissing = true;
            return null;
        }
        var entries = await AlignEntriesAsync(_storage, inside.Select(moved => (moved.Source, place + moved.Source.FullPath[oldPath.Length..])).Concat(record == null ? [] : [(record, place)]), ct);
        var written = record != null || inside.Count > 0 ? await WriteAsync() : (null, 0); // 没有登记过的不用占着库
        if (written is not var (result, nested)) return await MoveAsync(oldPath, newPath, ct, look);
        look.Finish(left);
        if (nested > 0)
            Log.Information("文件夹改名，其中 {Count} 条来源记录跟随到新路径: {OldPath} -> {NewPath}",
                nested, oldPath, place);
        return result;

        // 改到了别的名字上的，等看得出来再说，里面单独登记过的和它一起等。等的时候在原来的名字上新登记的不算
        async Task<SourceState?> LookLaterAsync()
        {
            look.Unread.Add(look.Path);
            var waiting = await Inside(_dbContext, oldPath).Select(s => s.Id).ToListAsync(ct);
            if (!look.IsOutdated) look.Finish(waiting.Where(look.Renaming.IsLeft));
            return null;
        }

        // 挑的时候看的已经变了，要从头再看的为空
        async Task<(SourceState? Result, int Nested)?> WriteAsync()
        {
            await using var transaction = await _dbContext.Database.BeginTransactionAsync(ct);
            _dbContext.ChangeTracker.Clear(); // 同一个操作里前面读过、写过的，别的窗口可能又改过
            // 照两种写法登记着两条的，是看有没有入库、有没有候选挑出来的。之后别的窗口又存了候选、入了库、移除过的，跟过去的可能该是另一条
            if (seen != null && beside != null && (await ReadSeen(_dbContext, _dbContext.MediaSources.Where(s => s.Id == seen.Id || s.Id == beside.Id)).ToListAsync(ct))
                .Count(now => (now.IsImported, now.HasPending) == (now.Id == seen.Id ? (seen.IsImported, seen.HasPending) : (beside.IsImported, beside.HasPending))) < 2) return null;
            if (look.Prepare != null && !await look.Prepare()) return Cancel(); // 可能就是去掉上面两条中的一条，所以在它们之后
            // 直接改到现在的名字。那里还有别的记录时（几个文件夹互换名字，要等轮到后面那次改名，它们才会让开），连同里面的都先改到这一次的新名字，后面那次再一起接着改。
            // 只有个别不冲突的先过去的话，轮到占着那里的文件夹时，会被当成它里面的一起带走
            var isBusy = !look.IsConcluded && newPath != place && (await _dbContext.MediaSources.AnyAsync(s => s.FullPath == place, ct) || await Inside(_dbContext, place).AnyAsync(ct));
            var target = isBusy ? newPath : place;
            SourceState? result = null;
            var source = record == null ? null : await _dbContext.MediaSources.Include(s => s.MediaBase).SingleOrDefaultAsync(s => s.Id == record.Id, ct);
            // 拒绝迟到的改名事件：新位置上已经是另一个文件。核对之后记录又变过的，看到的也不算数。
            var (there, givingWay) = (_dbContext.MediaSources.Where(s => s.FullPath == target), new List<int>());
            var idle = await FindIdleAsync(_dbContext, there, ct);
            if (source != null && record!.Matches(source, isEntryFree: true) && (idle.Count > 0 || !await there.AnyAsync(ct)))
            {
                givingWay.AddRange(idle.Values);
                var hasPending = await _dbContext.PendingIdentifications.AnyAsync(p => p.MediaSourceId == source.Id, ct);
                Align(source, record);
                Relocate(_discovery, source, target, newKeys, hasPending);
                result = source.Classify(source.MediaBase != null, hasPending);
            }

            // 文件夹内单独登记过的来源随文件夹一起移动，与文件夹自己有没有记录、能不能移动无关：
            // 只登记了里面某个文件的文件夹改名后，那个文件的记录同样要跟到新路径。
            // 记录原地改写，已入库媒体和待确认结果都挂在同一条记录上，不受影响。目标路径已有记录的保持原样，只剩一个名字的让开。
            var nested = 0;
            if (inside.Count > 0)
            {
                var children = await Inside(_dbContext, oldPath).Include(s => s.MediaBase).ToDictionaryAsync(s => s.Id, ct);
                var taken = await Inside(_dbContext, target).Select(s => s.FullPath).ToHashSetAsync(ct);
                idle = await FindIdleAsync(_dbContext, Inside(_dbContext, target), ct);
                foreach (var (before, keys) in inside)
                {
                    var path = target + before.FullPath[oldPath.Length..];
                    if (!children.TryGetValue(before.Id, out var child) || !before.Matches(child, isEntryFree: true)) continue;
                    if (!taken.Add(path) && idle.GetValueOrDefault(path, child.Id) == child.Id) continue; // 照两种写法登记过的，占着的可能就是它自己
                    if (idle.Remove(path, out var other)) givingWay.Add(other);
                    Align(child, before);
                    Relocate(_discovery, child, path, keys, before.HasPending);
                    nested++;
                }
            }

            if (result == null && (nested == 0 || look.Prepare != null)) return Cancel();
            await GiveWayAsync(_dbContext, givingWay, ct); // 路径有唯一索引，先腾出来
            await _dbContext.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            _dbContext.ChangeTracker.Clear();
            return (result, nested);

            (SourceState?, int) Cancel()
            {
                _dbContext.ChangeTracker.Clear();
                return (null, 0);
            }
        }

        // 看的时候用户又改选过的，留着刚选的
        void Align(MediaSource source, SeenSource before)
        {
            if (entries.GetValueOrDefault(source.Id) is { } entry && source.EntryFilePath == before.EntryFilePath) source.EntryFilePath = entry;
        }
    }

    /// <summary>
    /// 改名的那一个照另一种大小写登记着的记录：监视的写法和磁盘上的不一样，那种写法又被登记过的另一个占着的时候，用户给的是哪种写法就登记成哪种。通知说的不是这种写法，要能证明是它。
    /// </summary>
    /// <param name="seen">登记在通知说的这种写法上、相信通知的话就是它的那一条。没有时为空。</param>
    /// <returns>
    /// 没有，或者不止一条的，Found 为空。IsReplaced 是有的时候，跟着走的该是它，不是 <paramref name="seen"/>，见 <see cref="SeenSource.IsSupersededBy"/>。
    /// 现在读不到的 CanTell 为 false，过一会儿再看：通知只有一次，当作不是它的话就再也跟不过来了。相信通知的已经知道是哪一条，不用等。
    /// </returns>
    private async Task<(bool CanTell, SeenSource? Found, bool IsReplaced)> FindBesideAsync(string oldPath, string place, string? identity, SeenSource? seen, CancellationToken ct)
    {
        var others = (await FindSpellingsAsync(_dbContext, oldPath, ct)).Select(other => other.FullPath).Where(other => other != oldPath && other != place).ToArray();
        if (others.Length == 0) return (true, null, false);
        var found = new List<SeenSource>();
        foreach (var source in await ReadSeen(_dbContext, _dbContext.MediaSources.Where(s => others.Contains(s.FullPath))).ToListAsync(ct))
        {
            // 先看是不是它，不是的不用去看它那里：旁边那一个可能是断开了的网络盘，一看就没有答复
            var isSurely = FileIdentity.IsSurelySame(SeenFile.ReadIdentity(source.FileKey), identity);
            var isIt = isSurely ? true : await LookAsync(() => source.IsProvenAt(place, identity, _storage));
            if (isIt == null && seen == null) return default;
            // 两种写法说的是同一个位置，就是它改了名。旁边真有另一个的不是，可能是硬链接、拷出来的一份。现在两种都没有了的，标识一样的算，只有内容一样的，它原来的位置要确实空了，不是存储没有接上
            if (isIt == true && (await _storage.AreSamePlaceAsync(oldPath, source.FullPath, ct) ?? (isSurely || await IsGoneAsync(source.FullPath)))) found.Add(source);
        }
        return found is [var only] ? (true, only, seen != null && await LookAsync(() => seen.IsSupersededBy(only, place, identity, _storage)) == true) : (true, null, false);

        // 现在读不到的为空
        async Task<bool?> LookAsync(Func<bool> look)
        {
            try { return await _storage.ListAsync(place, look, ct) is (true, var isSo) ? isSo : null; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Debug(ex, "没能核对改名之后的来源: {Path}", place);
                return null;
            }
        }

        async Task<bool> IsGoneAsync(string path) => (await _storage.ReadAsync(path, () => SourcePresence.Probe(path) == PathState.Missing && SourcePresence.CanInspectParent(path), ct, patient: true)).Value;
    }

    /// <summary>还是那一个，只是位置变了。入口文件跟着换到新的位置下面。看出换过、那时没能记到候选上的，内存里是照原来的名字记的，换名字的时候一起记上，见 <see cref="SourceDiscovery.KeepDoubt(string, string, long)"/>。没有候选的不用记，之后再打开看的就是那时的样子。</summary>
    /// <param name="now">它现在的标识。看不出还是记着的那一个时为空，记着的不动，见 <see cref="StorageProbe.ReadKeys"/>。</param>
    internal static void Relocate(SourceDiscovery discovery, MediaSource source, string path, PlaceKeys now, bool hasPending)
    {
        // 还没识别成功的单个文件：分类是按扩展名猜的，换了扩展名就要重新猜，接下来的识别才会去找对的站点。
        // 用户手动改过分类的（与按旧名字猜的不一致）保持不动。已入库和待确认的来源不改。
        if (!source.IsFolder && source.MediaBase == null && !hasPending &&
            source.PossibleTopCategory == MediaSourceExtensions.GetMediaTopCategory(source.FullPath))
            source.PossibleTopCategory = MediaSourceExtensions.GetMediaTopCategory(path);
        source.FileKey = SeenFile.Follow(source.InDatabase || !hasPending ? source.FileKey : discovery.KeepDoubt(source.FullPath, source.FileKey, discovery.FindMoment(source)), now);
        source.EntryFilePath = SourcePresence.Rebase(source.EntryFilePath, source.FullPath, path);
        source.FullPath = path;
    }

    /// <summary>核对磁盘之前读到的来源。之后写入时要再比较一次，中间可能又被移动、入库或者重新识别过。</summary>
    /// <param name="HasPending">有等着确认的候选。</param>
    /// <param name="Draft">升级之前登记的、等着确认的候选，见 <see cref="PendingIdentification.MediaBaseJson"/>。别的用不到，不读出来，都为空。</param>
    internal sealed record SeenSource(int Id, string FullPath, string? EntryFilePath, string? EntryFileKey, bool IsFolder, string? FileKey, bool IsImported, long Size, List<Uri>? Links, DateTime? StoreDate, bool HasPending, string? Draft)
    {
        /// <param name="media">已入库的作品。</param>
        /// <param name="candidate">等着确认的候选。</param>
        public static SeenSource Of(MediaSource source, MediaBase? media, PendingIdentification? candidate = null) => new(source.Id, source.FullPath, source.EntryFilePath, source.EntryFileKey, source.IsFolder, source.FileKey,
            media != null, media?.Size ?? 0, media?.Links, media?.StoreDate, candidate != null, source.FileKey == null && media == null ? candidate?.MediaBaseJson : null);

        /// <summary>已入库，或者有等着确认的候选。没有匹配上的记录上只有一个名字，跟错了也没有可丢的。</summary>
        public bool HasWork => IsImported || HasPending;

        /// <summary>
        /// 看那里是不是这一条的时候用它，不带看出换过、核对过的记号：放回来之后改过标签的、没有样本的，那是不是识别时的样子等入库的时候再问用户，不能因此认不出改了名的是哪一条。
        /// </summary>
        public string? Known => SeenFile.Trust(FileKey);

        /// <summary>
        /// 升级之前登记的没有记过是哪个文件，一个位置上的是不是它，只看它自己的凭据。选过入口的（放在作品外面的不算，它不跟着走，说明不了这里），入口要还在那里，升级之后选的还要是那一个：换成了别的、不在了的，一共有多大碰巧一样也不算。
        /// 没有记下入口是哪个文件的，和没有选过的，还要和入库、识别时一样大，之后又放进去过别的也认得出来，见 <see cref="UnnoticedRenames.HasSize"/>。只差一点的说不清：可能是改过标签、存过档，也可能是挂载点里同名的另一部。放着它的文件夹建得再早，也说明不了里面的内容是什么时候放进来的。
        /// 别的作品有多少还在、之后又登记过几部，都说明不了它，挂载点里也可能是那样。没有匹配上的例外：照旧跟过去，按新的名字再识别一次。
        /// </summary>
        /// <returns>说不清时为空：不知道入库时有多大，或者大小不一样，又看不出是不是另一个。</returns>
        /// <exception cref="IOException">里面的内容现在读不了，过一会儿再看。</exception>
        public bool? IsAt(string place, Func<string, FoundFile> inspect)
        {
            if (!HasWork) return true;
            var found = inspect(place);
            if (found.State == PathState.Present && found.IsFolder != IsFolder) return false; // 文件夹换成了同名的文件，或者反过来
            var entry = EntryFilePath != null && SourcePresence.IsInside(FullPath, EntryFilePath) ? SourcePresence.Rebase(EntryFilePath, FullPath, place)! : null;
            if (entry == null || FileMark.Parse(EntryFileKey) is not { } chosen)
            {
                var (size, storedAt) = ReadImport();
                var isSameSize = size > 0 ? UnnoticedRenames.HasSize(place, IsFolder, size, storedAt, entry, inspect) : null;
                return isSameSize == false || entry != null && !IsFile(entry) ? false : isSameSize; // 先比大小，对不上的不用管入口读不读得到
            }
            if (!IsFile(entry)) return false;
            var now = FileMark.Read(entry, inspect, chosen);
            return now?.IsUnclearFrom(chosen) != false ? throw new IOException($"读不了入口的内容: {entry}") : now.IsSame(chosen);

            bool IsFile(string path) => inspect(path) is var file && (file is { State: PathState.Unknown, IsFolder: false } ? throw new IOException($"读不到入口: {path}") : file is { State: PathState.Present, IsFolder: false });
        }

        /// <summary>
        /// 位置没有变，变的只是写法，那里的还是不是它。看得出是另一个的才不是：原来的删掉了，又放进来只有大小写不一样的一个，或者那是露出来的挂载点里的。说不清的算是。
        /// 自己的名字没有变，变的是上面架子的写法，放着它的又还是登记时的那个文件夹的，换过内容也还是它。整个拷回来的一份，标识不一样，里面的一个不少，也还是它。
        /// </summary>
        /// <param name="identity">那里现在的标识。</param>
        /// <param name="isInKnownShelf">变的只是监视文件夹自己的写法，它已经认出来是同一个。里面叫这个名字、大小只差一点的，多半是改过标签、更新过一版，也还是它。</param>
        /// <exception cref="IOException">里面的内容现在读不了。</exception>
        public bool IsStillAt(string place, string? identity, StorageProbe storage, bool isInKnownShelf = false)
        {
            if (FileKey == null) return IsAt(place, storage.Inspect) != false;
            var before = SeenFile.ReadIdentity(FileKey);
            if (FileIdentity.IsSurelySame(before, identity)) return true;
            if (SourcePresence.Inspect(place) is { State: PathState.Present } now && now.IsFolder != IsFolder) return false; // 文件夹换成了同名的文件，或者反过来
            if (Path.GetFileName(place) == Path.GetFileName(FullPath) && SeenFile.IsInSameFolder(FileKey, identity, storage.Identify(Path.GetDirectoryName(place)!)) == true) return true;
            if (isInKnownShelf && SeenFile.Compare(FileKey, new(place, IsFolder)) != Match.None) return true;
            // 用同一个引擎的游戏，最大的那个文件常常一模一样，标识说了是另一个的，里面的都要在
            return FileIdentity.IsSurelyAnother(before, identity) ? SeenFile.HasWholeContent(Known, place, IsFolder) : storage.FindReplacement(Known, identity, place, isMoved: true) == null;
        }

        /// <summary>那里的能证明就是它：标识是同一个，或者内容没有变，里面的一个不少。自己的名字没有变，放着它的又证明是登记时的那个文件夹的，换过内容也是。</summary>
        /// <param name="identity">那里现在的标识。</param>
        /// <exception cref="IOException">里面的内容现在读不了。</exception>
        public bool IsProvenAt(string place, string? identity, StorageProbe storage)
        {
            if (FileKey == null) return IsAt(place, storage.Inspect) == true;
            if (FileIdentity.IsSurelySame(SeenFile.ReadIdentity(FileKey), identity)) return true;
            if (Path.GetFileName(place) == Path.GetFileName(FullPath) && storage.Identify(Path.GetDirectoryName(place)!) is var home && FileIdentity.IsProof(home) && SeenFile.IsInSameFolder(FileKey, identity, home) == true) return true;
            return SeenFile.HasWholeContent(Known, place, IsFolder);
        }

        /// <summary>看得出那里已经换成了另一个，见 <see cref="SeenFile.IsReplaced"/>。升级之前入库的看它自己的凭据，之后又放进去过几集的也认得出来，见 <see cref="IsAt"/>。</summary>
        /// <param name="identity">那里现在的标识。</param>
        /// <exception cref="IOException">里面的内容现在读不了。</exception>
        public bool IsReplacedAt(string place, string? identity, StorageProbe storage) => FileKey == null ? IsAt(place, storage.Inspect) == false : SeenFile.IsReplaced(FileKey, place, IsFolder, identity);

        /// <summary>
        /// 同一个位置照两种写法登记着两条，那里的能证明是 <paramref name="other"/>，系统的通知说的却是这一条，跟着改名走的是不是该换成那一条。
        /// 以前的版本能把同一个登记两遍，说的都是它，这时跟过去的是入库了的，都没有入库就看有没有候选，另一条丢了也没有什么。一样的要看得出已经不是这一条了，之后改过标签的分不清，不换。
        /// 这一条入库了、那一条没有的也不换，那是用户换上了更好的版本，扫描又登记了一遍。标识说那一条是另一个文件的，那里的只是它的一份拷贝。
        /// </summary>
        /// <exception cref="IOException">里面的内容现在读不了。</exception>
        public bool IsSupersededBy(SeenSource other, string place, string? identity, StorageProbe storage) =>
            !FileIdentity.IsSurelyAnother(SeenFile.ReadIdentity(other.FileKey), identity) && (other.IsImported, other.HasWork).CompareTo((IsImported, HasWork)) switch
            {
                > 0 => true,
                0 => IsReplacedAt(place, identity, storage),
                _ => false
            };

        /// <summary>入库、识别的时候有多大，不知道时为 0，见 <see cref="UnnoticedRenames.ReadSize"/>。还有是什么时候，手动添加的不知道。</summary>
        private (long Size, DateTime? At) ReadImport()
        {
            if (Draft == null) return (UnnoticedRenames.ReadSize(Size, Links), StoreDate?.ToUniversalTime());
            try { return MediaBaseJsonSerializer.Deserialize(Draft) is { } media ? (UnnoticedRenames.ReadSize(media.Size, media.Links), media.StoreDate?.ToUniversalTime()) : default; }
            catch (Exception ex) when (ex is JsonException or NotSupportedException) { return default; }
        }

        public FileOwners.Known ToKnown() => new(Id, FullPath, EntryFilePath, IsFolder, FileKey, EntryFileKey: null, Title: null, Size);

        /// <summary>还是那时读到的样子。监控看到它写完了，记下的内容会换，标识不会变。</summary>
        /// <param name="isEntryFree">这之间用户可以改选入口。升级之前登记的没有记过是哪个文件，靠入口认，还是不行。</param>
        public bool Matches(MediaSource now, bool isEntryFree = false) => (now.Id, now.FullPath, now.MediaBase != null) == (Id, FullPath, IsImported) && (now.EntryFilePath == EntryFilePath || isEntryFree && FileKey != null) &&
            (SeenFile.Trust(now.FileKey) == Known || FileIdentity.IsSame(SeenFile.ReadIdentity(FileKey), SeenFile.ReadIdentity(now.FileKey)));
    }

    internal static IQueryable<SeenSource> ReadSeen(MediaDbContext db, IQueryable<MediaSource> sources) => sources.AsNoTracking()
        .Select(s => new SeenSource(s.Id, s.FullPath, s.EntryFilePath, s.EntryFileKey, s.IsFolder, s.FileKey, s.MediaBase != null, (long?)s.MediaBase!.Size ?? 0, s.MediaBase!.Links, s.MediaBase!.StoreDate,
            db.PendingIdentifications.Any(p => p.MediaSourceId == s.Id),
            s.FileKey == null && s.MediaBase == null ? db.PendingIdentifications.Where(p => p.MediaSourceId == s.Id).Select(p => p.MediaBaseJson).FirstOrDefault() : null));

    // 改名的时候已经是这样了，不是之后才放进去的。留三秒，有的文件系统只精确到两秒，通知也可能晚到。读不到时间的不算。
    private static bool IsBefore(DateTime? time, DateTime renamedAt) => time is { Year: > 1601 } at && at.AddSeconds(3) < renamedAt;

    /// <summary>
    /// 原来的名字空出来了，或者又给了别的（几个文件夹接连换名字）。是文件的话，十分钟以前就有的另一个才算：
    /// 改标签、存文档的软件常常先把原文件改名留作备份，再把刚写好的改成原来的名字，这时记录要留在原处。Windows 上刚写好的会沿用原来的创建时间。
    /// 不区分大小写的存储上，按原来的写法找到的只差大小写，就不是它们放回来的。
    /// </summary>
    private bool IsVacated(string path, SeenSource? source, DateTime renamedAt)
    {
        if (SourcePresence.Probe(path) is var state and not PathState.Present) return state == PathState.Missing;
        if (Directory.Exists(path) || !SourcePresence.IsExact(path)) return true;
        var now = _storage.Inspect(path).Identity;
        return IsBefore(FileIdentity.ReadCreated(now)?.AddMinutes(10), renamedAt) && !FileIdentity.HasSameCreationTime(SeenFile.ReadIdentity(source?.FileKey), now);
    }

    /// <summary>
    /// 新位置上的是不是记录原来指着的那一个。
    /// 系统说改了名，之后又没有别的东西放到这个名字上，改名时已经在那里的就是它，不管识别之后重新保存过没有、换过更好的版本没有。
    /// 分不清是不是改名之后才换上的，要就是那个文件才算。还没入库的，内容没有变也算，已入库的不行：刚拷出来的另一份不能接管原来的记录。
    /// </summary>
    /// <param name="isCertain">那里的就是改名的那一个，或者在它里面，而且记录说的本来就是它。</param>
    /// <param name="wasThere">改名的时候已经在那里了。</param>
    /// <param name="isInside">改名的是它上面的文件夹，系统的通知没有提到它。</param>
    private static bool IsRenamed(SeenSource source, string? identity, string path, bool isCertain, bool wasThere, bool isInside = false)
    {
        // 没有标识可以比较时，改名的那一个相信系统的通知。里面的要么那时已经在那里，要么内容没有变，不然可能是之后换上去的
        if (SeenFile.ReadIdentity(source.FileKey) is not { } before || identity == null)
            return isCertain && (wasThere || !isInside) || IsUnchanged();
        if (FileIdentity.IsSame(before, identity) && (isCertain || FileIdentity.IsProof(identity)) || isCertain && wasThere) return true;
        if (isCertain && !source.IsImported && SeenFile.HasSameStamp(source.FileKey, path)) return true; // 样本不一样的也跟过去，入库的时候再问用户
        // 断开过、不确定是不是它，但是标识只变了一半（重新挂载之后常常这样），改名时已经在那里，或者在认得出来的那个文件夹里，内容也没有变的，还是它。要看内容的放在最后，读不了的过一会儿再看
        return (FileIdentity.IsSame(before, identity) || (wasThere || isInside && isCertain) && FileIdentity.IsUnclear(before, identity) && !FileIdentity.IsCopy(before, identity)) && IsUnchanged();

        // 里面的可能有很多，不一个个读内容的样本
        bool IsUnchanged() => isInside ? SeenFile.HasSameStamp(source.FileKey, path) : SeenFile.HasSameContent(source.Known, path);
    }

    /// <summary>
    /// 登记的不是改名的那一个，是原来的名字上后来又放进来的：收到通知之后才去看过、登记的，或者登记的就是那里现在的那一个。它不跟着走，不然就指到了旧专辑里同名的那一首上。
    /// 看过之后它自己可能也改了名、删掉了，那里现在怎样都不影响。能证明就是改名的那一个的还是跟着走：互换名字的时候，用户正好在原来的名字上重新识别过；改名之后在原来的位置上留了一个链接，指到新的位置上。
    /// </summary>
    /// <param name="place">改名的那一个现在的位置，里面的是对应的位置。</param>
    /// <param name="isNameTaken">原来的名字上又有了别的。通知来得晚一点，在那之前登记的，看那里现在的是不是它。</param>
    private bool IsNewcomer(SeenSource source, string place, Renaming.Look look, bool isNameTaken)
    {
        return (_discovery.IsLookedAtSince(source.FullPath, look.Renaming.Moment) || isNameTaken && source.FileKey != null && _storage.Inspect(source.FullPath) is { State: PathState.Present } now && IsIt(source.FullPath, now.Identity)) &&
            !IsIt(place, _storage.Identify(place));

        // 用同一个引擎的游戏，最大的那个文件常常一模一样，所以没有标识可以比的，里面的都要在
        bool IsIt(string path, string? identity) => FileIdentity.IsProof(identity) && SeenFile.ReadIdentity(source.FileKey) is { } before ? FileIdentity.IsSame(before, identity) : SeenFile.HasWholeContent(source.Known, path, source.IsFolder);
    }

    /// <summary>升级之前登记的没有记过是哪个文件，通知之后断开过、又放进来过别的，不能确定那里的还是不是它。由它自己的凭据说了算，见 <see cref="SeenSource.IsAt"/>。</summary>
    private static bool MustProve(SeenSource source) => source is { FileKey: null, HasWork: true };

    /// <summary>
    /// 升级之前登记的没有记过是哪个文件，通知说改了名，也不知道说的是不是它：存储断开时露出来的挂载点里可能有同名的，见 <see cref="WatchedFolder.Recognises"/>。
    /// 看改了名的那一个是不是它，见 <see cref="SeenSource.IsAt"/>。开始监视时不逐个看，作品多、放在网络盘上时要列好几分钟。
    /// </summary>
    /// <param name="place">它现在的位置。</param>
    /// <param name="isRenamed">见 <see cref="IsRenamed"/>。</param>
    /// <returns>记过是哪个文件的、已经认出来的不用看，为 true，说不清的为空。存储没有答复、内容现在读不了的看不出来，过一会儿再看。</returns>
    private async Task<(bool CanTell, bool? IsIt)> IsStillSameAsync(SeenSource source, string place, bool isRenamed, Renaming.Look look, CancellationToken ct)
    {
        if (source.FileKey != null || isRenamed && look.Recognises?.Invoke(source.FullPath) != false) return (true, true);
        try { return await _storage.ListAsync(place, () => source.IsAt(place, _storage.Inspect), ct); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug(ex, "没能核对改名之后的来源: {Path}", place);
            return default;
        }
    }

    /// <summary>文件夹第一层的这些名字里，有没有自己登记过，或者里面有登记过的。</summary>
    /// <param name="before">在这个时刻之后才写进库里的不算，见 <see cref="SourceDiscovery.IsSavedSince"/>。</param>
    internal async Task<bool> IsAnyRegisteredAsync(string folder, IReadOnlySet<string> names, CancellationToken ct, long before = long.MaxValue)
    {
        var start = Path.EndsInDirectorySeparator(folder) ? folder.Length : folder.Length + 1;
        return (await Inside(_dbContext, folder).Select(s => new { s.Id, s.FullPath }).ToListAsync(ct)).Any(source => !_discovery.IsSavedSince(source.Id, before) &&
            names.Contains(source.FullPath.IndexOf(Path.DirectorySeparatorChar, start) is > 0 and var end ? source.FullPath[..end] : source.FullPath));
    }

    /// <summary>
    /// 这些位置里，哪些多半是登记过的改了名、记录还没有跟过来：改名的那一个自己，和它里面单独登记过的。从收到通知起，到写进库里为止，都不能在这里另外登记，不然原来的记录就跟不过去了。
    /// 扫描和监视先不收，用户自己识别、添加的请他等一等，登记之前再核对一次，见 <see cref="EnsureNotBeingRenamedAsync"/>。
    /// </summary>
    internal Task<HashSet<string>> FindBeingRenamedAsync(IEnumerable<string> paths, CancellationToken ct) => FindBeingRenamedAsync(_dbContext, _discovery, _storage, paths, ct);

    private static async Task<HashSet<string>> FindBeingRenamedAsync(MediaDbContext db, SourceDiscovery discovery, StorageProbe storage, IEnumerable<string> paths, CancellationToken ct)
    {
        var (waiting, renamings) = (new HashSet<string>(StringComparer.Ordinal), discovery.FindRenamings().Where(renaming => !renaming.IsFinished).ToArray());
        if (renamings.Length == 0) return waiting;
        foreach (var path in paths)
            foreach (var renaming in renamings) // 存储卡住时可能攒了很多，只有和这个位置有关的才查库
                if (renaming.FindFormer(path) is var (former, place) && await IsWaitingAsync(path, former, place, renaming))
                {
                    waiting.Add(path);
                    break;
                }
        return waiting;

        async Task<bool> IsWaitingAsync(string path, string former, string place, Renaming renaming)
        {
            // 记录跟过来之后会在哪里
            string[] places = former.Length != renaming.OldPath.Length ? [.. (await FindSpellingsAsync(db, former, ct)).Where(source => renaming.IsLeft(source.Id)).Select(source => place + source.FullPath[renaming.OldPath.Length..])]
                : renaming.IsOpen ? [place] : [];
            if (places.Contains(path)) return true;
            // 只有大小写不一样的，可能是旁边的另一个。读不到、看不出来的也等
            foreach (var other in places)
                try { if (await storage.ReadAsync(path, () => FindSharedPlace(path, other), ct) is not (true, null)) return true; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
            return false;
        }
    }

    /// <summary>等这里的改名有了结论：记录跟过来了，或者看出来没有要跟过来的。</summary>
    /// <returns>等了很久还没有时为 false：存储没有答复，或者别的位置正在识别，还轮不到。</returns>
    internal async Task<bool> WaitUntilFollowedAsync(string path, CancellationToken ct)
    {
        for (var until = DateTime.UtcNow + TimeSpan.FromSeconds(5) + _storage.PatientLimit; (await FindBeingRenamedAsync([path], ct)).Count > 0; await Task.Delay(200, ct))
            if (DateTime.UtcNow > until) return false;
        return true;
    }

    /// <summary>登记一条新的来源之前，在写事务里调用。改名那一边也要在写事务里才能把记录改过来，所以这时要么还没有改，要么已经在这个位置上了。</summary>
    /// <exception cref="MediaConflictException">它多半是登记过的改了名，见 <see cref="FindBeingRenamedAsync(IEnumerable{string}, CancellationToken)"/>。</exception>
    internal static async Task EnsureNotBeingRenamedAsync(MediaDbContext db, SourceDiscovery discovery, StorageProbe storage, string path, CancellationToken ct)
    {
        if ((await FindBeingRenamedAsync(db, discovery, storage, [path], ct)).Count > 0) throw new MediaConflictException($"没有保存：{BeingRenamed}。") { IsBeingRenamed = true };
    }

    internal Task EnsureNotBeingRenamedAsync(string path, CancellationToken ct) => EnsureNotBeingRenamedAsync(_dbContext, _discovery, _storage, path, ct);

    /// <summary>
    /// 同上，也不能是用户刚刚移除的。轮到写进库里之前可能等了一会儿，别的窗口登记了它，用户又移除了，库里已经看不出来。移除的那一边在提交之前就记下了，所以这时看得到。
    /// 只丢弃了候选的，来源还留在待识别列表里，看上去和没有匹配上一样，也要看。用原来的名字丢弃之后又改了名的也一样，改名之后原来的名字没有人再看，所以从请求的时候算起。
    /// </summary>
    /// <param name="isKnown">来源还在库里。移除的是只有大小写不一样的另一条时，说的不是它，所以只看写法一样的。</param>
    /// <exception cref="MediaConflictException">看过之后又移除、丢弃过，见 <see cref="MediaSource.CheckedAt"/>。</exception>
    internal static void EnsureNotDismissed(SourceDiscovery discovery, MediaSource source, bool isKnown)
    {
        if (source.CheckedAt is { } moment && ((isKnown ? discovery.IsDismissedSince(source.FullPath, moment) : discovery.IsDismissedAgain(source.FullPath, moment, SeenFile.ReadIdentity(source.FileKey))) ||
            source.Sight is { } sight && discovery.FindDismissedElsewhere(sight) != null))
            throw new MediaConflictException(FilesService.SourceGone);
    }

    internal void EnsureNotDismissed(MediaSource source, bool isKnown) => EnsureNotDismissed(_discovery, source, isKnown);

    internal void ValidateSnapshot(MediaSource snapshot, MediaSource? current, PendingIdentification? pending) => ValidateSnapshot(_discovery, snapshot, current, pending);

    /// <summary>见 <see cref="SourceDiscovery.KeepSaved"/>。</summary>
    internal Action<int> KeepSaved(int sourceId) => _discovery.KeepSaved(sourceId);

    /// <summary>见 <see cref="SourceDiscovery.RecordSaved"/>。</summary>
    internal void RecordSaved(MediaSource source, Sight? sight) => _discovery.RecordSaved(source, sight);

    /// <summary>见 <see cref="SourceDiscovery.KeepDoubt"/>。</summary>
    internal string? KeepDoubt(string path, string? seen, long moment) => _discovery.KeepDoubt(path, seen, moment);

    /// <summary>看出这个位置上换过，还在看清楚现在是什么，见 <see cref="SourceDiscovery.RecordReplaced"/>。</summary>
    internal void RecordReplaced(MediaSource refused) => _discovery.RecordReplaced(refused, found: null, _discovery.Tick());

    /// <summary>见 <see cref="SourceDiscovery.FindDoubt"/>。</summary>
    internal string? FindDoubt(string path, string? seen, Files.FilesService.Look? look) => _discovery.FindDoubt(path, seen, look);

    /// <summary>见 <see cref="SourceDiscovery.FindMoment"/>。</summary>
    internal long FindMoment(MediaSource source) => _discovery.FindMoment(source);

    /// <summary>
    /// 同上，也不能已经用另一种大小写登记过。打开窗口、开始识别的时候看过一次，这之间别的窗口、别的任务可能刚刚登记了它。
    /// 要到磁盘上看，网络盘可能很慢，不能一直占着库。所以打开写事务之前先看，在事务里只看这之后新登记的。
    /// </summary>
    /// <param name="judged">开始识别时、打开写事务之前看过，不是同一个的，见 <see cref="MediaSource.Distinct"/>。之后移除了、同样的写法又登记了别的，记着的文件换过的，都要重新看。</param>
    /// <param name="seen">那时看到的这一个是哪个文件，见 <see cref="MediaSource.FileKey"/>。这里又换过的也要重新看：原来那一首可能放了回来。现在读不到、看不出来的，照那时的结论。刚刚看过的不用给。</param>
    /// <returns>看过了、不是同一个的。</returns>
    /// <exception cref="MediaConflictException">登记过了，或者看不出来。</exception>
    internal static async Task<IReadOnlyCollection<RegisteredSpelling>> EnsureNotKnownAsync(MediaDbContext db, StorageProbe storage, string path, CancellationToken ct, IReadOnlyCollection<RegisteredSpelling>? judged = null, string? seen = null)
    {
        var others = await FindSpellingsAsync(db, path, ct);
        if (others.Count == 0 || others.Any(other => other.FullPath == path)) return others;
        if (judged is { Count: > 0 } && await IsReplacedAsync()) judged = null;
        if (others.All(other => judged?.Contains(other) == true)) return others;
        string? known;
        try { known = await FindSamePlaceAsync(db, storage, path, ct, judged); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Information(ex, "和登记的只有大小写不一样，现在看不出是不是同一个: {Path}", path);
            throw new MediaConflictException("没有保存：有登记过的和它只有大小写不一样，现在读不到，看不出是不是同一个。请检查存储有没有接上、有没有访问权限，再试一次。");
        }
        if (known != null) throw new MediaConflictException($"没有保存：它刚刚已经登记过了，写法是“{known}”，只有大小写不一样。请刷新之后再看。") { IsKnown = true };
        return others;

        async Task<bool> IsReplacedAsync()
        {
            if (seen == null) return false;
            try { return (await storage.ListAsync(path, () => storage.Inspect(path) is { State: PathState.Present } now && storage.FindReplacement(seen, now.Identity, path) != null, ct)).Value; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    internal Task<IReadOnlyCollection<RegisteredSpelling>> EnsureNotKnownAsync(string path, CancellationToken ct, IReadOnlyCollection<RegisteredSpelling>? judged = null, string? seen = null) => EnsureNotKnownAsync(_dbContext, _storage, path, ct, judged, seen);

    /// <summary>用户自己识别、添加时，为什么要等一等。</summary>
    internal const string BeingRenamed = "它可能是登记过的来源改了名，要等原来的记录跟过来。请过几分钟再试，一直这样的话，看看里面的文件有没有访问权限、是不是别的程序占着，放在另一块存储上的有没有接上";

    /// <summary>登记过的里面，和它一样，或者只有大小写不一样的。SQLite 自己比较时只认得英文字母，所以先找一样长的，取出来再比。</summary>
    private static async Task<List<RegisteredSpelling>> FindSpellingsAsync(MediaDbContext db, string path, CancellationToken ct)
    {
        var length = path.EnumerateRunes().Count(); // SQLite 也是这样数的
        return (await db.MediaSources.Where(s => s.FullPath.Length == length).Select(s => new RegisteredSpelling(s.Id, s.FullPath, s.FileKey)).ToListAsync(ct))
            .Where(source => string.Equals(source.FullPath, path, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    /// <summary>登记过的里面，只有大小写和它不一样、可能是同一个的。两种写法都列得出来的不是，见 <see cref="SourcePresence.AreListedApart"/>。</summary>
    internal async Task<string[]> FindOtherSpellingsAsync(string path, CancellationToken ct)
    {
        var others = new List<string>();
        foreach (var other in (await FindSpellingsAsync(_dbContext, path, ct)).Select(source => source.FullPath).Where(other => other != path))
            if (!await _storage.AreListedApartAsync(path, other, ct)) others.Add(other);
        return [.. others];
    }

    /// <summary>
    /// 只有大小写不一样的两种写法，现在是不是同一个位置。不区分大小写的存储上，给的写法可以和磁盘上的不一样，所以从写法还一样的那一级往里，看磁盘上实际叫什么，两种写法看出来的一样才是。在限时的读取里调用。
    /// </summary>
    /// <returns>磁盘上的写法。不是同一个位置时为空。</returns>
    /// <exception cref="IOException">读不到，或者按 <paramref name="path"/> 找不到，可能是存储没有接上，露出来的挂载点是空的。没有权限时是 <see cref="UnauthorizedAccessException"/>。</exception>
    private static string? FindSharedPlace(string path, string other)
    {
        var folder = SourcePresence.FindCommonFolder(path, other);
        var place = SourcePresence.FindPlace(path, folder) ?? throw new IOException($"找不到: {path}");
        return SourcePresence.FindPlace(other, folder) == place ? place : null;
    }

    /// <summary>
    /// 只有大小写不一样的，登记的是不是同一个位置，见 <see cref="FindSharedPlace"/>。
    /// 登记的就是磁盘上的写法时，和用户照着登记的写法给出来的一样，不用再看里面的内容。磁盘上是另一种写法的，可能是原来的删掉了、又放进来只有大小写不一样的一个，看得出是另一个的不算。
    /// </summary>
    /// <returns>登记的写法。都不是，或者这种写法自己就登记过时为空。</returns>
    /// <exception cref="IOException">现在读不到，看不出来。没有权限时是 <see cref="UnauthorizedAccessException"/>。</exception>
    /// <param name="watched">同一个位置照监视的写法是什么，两种写法只有监视文件夹自己那一段不一样。登记的正好是它的，见 <see cref="SeenSource.IsStillAt"/> 的 isInKnownShelf。没有监视的为空。</param>
    internal Task<string?> FindSamePlaceAsync(string path, CancellationToken ct, string? watched = null) => FindSamePlaceAsync(_dbContext, _storage, path, ct, watched: watched);

    /// <param name="judged">已经看过、不是同一个的，不用再看。</param>
    private static async Task<string?> FindSamePlaceAsync(MediaDbContext db, StorageProbe storage, string path, CancellationToken ct, IReadOnlyCollection<RegisteredSpelling>? judged = null, string? watched = null)
    {
        var others = (await FindSpellingsAsync(db, path, ct)).Except(judged ?? []).Select(source => source.FullPath).ToArray();
        if (others.Length == 0 || others.Contains(path)) return null;
        if (others.FirstOrDefault(other => SourcePresence.DifferOnlyInRoot(other, path)) is { } known) return known; // 不用看磁盘
        var sources = await ReadSeen(db, db.MediaSources.Where(s => others.Contains(s.FullPath))).ToListAsync(ct);
        var holders = await ReadHoldersAsync(db, sources, ct);
        foreach (var source in sources)
        {
            var (answered, place) = await FindSharedPlaceAsync(storage, path, source.FullPath, ct);
            if (answered && place == null) continue;
            if (answered && SourcePresence.DifferOnlyInRoot(source.FullPath, place!)) return source.FullPath;
            var isHere = false;
            if (answered) (answered, isHere) = await storage.ListAsync(path, () => IsStillHere(source, place!, holders, storage, isInKnownShelf: source.FullPath == watched && SourcePresence.HasSameRest(path, watched, place!)), ct);
            if (!answered) throw new IOException(StorageProbe.NoAnswer);
            if (isHere) return source.FullPath;
        }
        return null;
    }

    /// <summary>
    /// 同 <see cref="FindSharedPlace"/>，限时看。两种写法都列得出来的是两个，不用看里面。不然两边都先看一眼有没有答复：另一种写法可能在断开的存储上，直接看要等上列文件夹的时限。
    /// </summary>
    private static async Task<(bool Answered, string? Place)> FindSharedPlaceAsync(StorageProbe storage, string path, string other, CancellationToken ct)
    {
        if (await storage.AreListedApartAsync(path, other, ct)) return (true, null);
        return (await storage.ReadAsync(other, () => true, ct, patient: true)).Answered ? await storage.ListAsync(path, () => FindSharedPlace(path, other), ct) : default;
    }

    /// <summary>放着这些来源的文件夹里，自己也登记过的。只有没有记过是哪个文件的才要看，见 <see cref="IsStillHere"/>。</summary>
    private static async Task<Dictionary<string, SeenSource>> ReadHoldersAsync(MediaDbContext db, IEnumerable<SeenSource> sources, CancellationToken ct)
    {
        var folders = new HashSet<string>();
        foreach (var source in sources.Where(source => source.FileKey == null))
            for (var folder = Path.GetDirectoryName(source.FullPath); folder != null; folder = Path.GetDirectoryName(folder)) folders.Add(folder);
        return folders.Count == 0 ? [] : await ReadSeen(db, db.MediaSources.Where(s => s.IsFolder && folders.Contains(s.FullPath))).ToDictionaryAsync(s => s.FullPath, ct);
    }

    /// <summary>
    /// 磁盘上是另一种写法的，还是不是登记的这一个，见 <see cref="SeenSource.IsStillAt"/>。升级之前登记的没有记过是哪个文件，只能看大小：放着它的已经看出是另一部的，里面碰巧一样大的也不是它。
    /// </summary>
    /// <param name="holders">见 <see cref="ReadHoldersAsync"/>。</param>
    /// <param name="isInKnownShelf">见 <see cref="SeenSource.IsStillAt"/>。</param>
    private static bool IsStillHere(SeenSource source, string place, IReadOnlyDictionary<string, SeenSource> holders, StorageProbe storage, bool isInKnownShelf = false)
    {
        if (!source.IsStillAt(place, storage.Identify(place), storage, isInKnownShelf)) return false;
        for (var (from, at) = (Path.GetDirectoryName(source.FullPath), Path.GetDirectoryName(place)); source.FileKey == null && from != at && from != null && at != null; (from, at) = (Path.GetDirectoryName(from), Path.GetDirectoryName(at)))
            if (holders.GetValueOrDefault(from) is { } holder && !holder.IsStillAt(at, storage.Identify(at), storage)) return false;
        return true;
    }

    /// <summary>
    /// 用户给的位置换成已经在用的写法：盘符、从上一级点进来的文件夹，大小写可能和监视列表里、登记过的不一样，库里却是逐字比较的。照着给的去扫描、监视、添加，里面的会又登记一遍，之后改名也跟不上。
    /// 在监视着的文件夹里的，上面这一段照监视的写法，里面照给的写法登记过、现在还在的除外。其余的从最近的一级往上，照里面登记过的，都没有登记过的，照里面监视着的。给的就是这种写法的不换。
    /// 区分大小写的存储上那是另一个文件夹，也不换。里面的写法和磁盘上不一样的，核对时会改过来，见 <see cref="UnnoticedRenames"/>。
    /// </summary>
    /// <param name="isFolder">要扫描、监视的文件夹，它自己也算一级。</param>
    /// <param name="onlyWatched">只看监视列表里的，不看登记过的。登记过的可能在磁盘上刚改了写法，要先核对。</param>
    /// <exception cref="IOException">看不出给的和已经在用的是不是同一个文件夹。这时照哪一种写法用都可能不对，消息可以直接给用户看。</exception>
    internal async Task<string> UseKnownSpellingAsync(string path, bool isFolder, CancellationToken ct, bool onlyWatched = false)
    {
        path = SourceDiscovery.Normalize(path);
        var watched = _config.Source.WatchFolders.Where(folder => !string.IsNullOrWhiteSpace(folder)).Select(SourceDiscovery.Normalize).ToArray();
        // 先看是不是在监视着的里面
        var known = "";
        foreach (var folder in Levels())
        {
            var same = watched.Where(other => string.Equals(other, folder, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (same.Length == 0) continue;
            // 里面照给的写法登记过、现在还在的不用换，监视着的可能还没有核对过，里面的还没有跟着它改。已经换成了另一个的，是留在以前的写法上的，说的是监视着的那一个
            var nearest = Levels().First();
            if (!same.Contains(folder) && folder != nearest && await IsInUseAsync(nearest)) return path;
            string? spelling;
            try { spelling = await FindAsync(folder, same, isWatched: true); }
            catch (IOException)
            {
                // 多半是旁边另一块没有接上的存储，登记过的不能因为它就用不了
                if ((await FindFolderSpellingsAsync(nearest, ct)).Contains(nearest)) return path;
                throw;
            }
            if (spelling == null) continue;
            (path, known) = (spelling + path[folder.Length..], spelling);
            break;
        }
        if (onlyWatched) return path;
        // 没有监视的旁边可能就是监视着的，只是上面同一级的写法不一样。登记过的在前，不然里面的就分成了两种写法
        foreach (var folder in Levels().TakeWhile(folder => folder.Length > known.Length))
        {
            var inside = Path.EndsInDirectorySeparator(folder) ? folder : folder + Path.DirectorySeparatorChar;
            var registered = (await FindFolderSpellingsAsync(folder, ct)).Where(other => other.StartsWith(known, StringComparison.Ordinal)).ToArray();
            var holding = watched.Where(other => other.StartsWith(inside, StringComparison.OrdinalIgnoreCase) && other.StartsWith(known, StringComparison.Ordinal)).Select(other => other[..folder.Length]).Distinct().ToArray();
            if ((await FindAsync(folder, registered, isWatched: false) ?? await FindAsync(folder, holding, isWatched: true)) is { } spelling) return spelling + path[folder.Length..];
        }
        return path;

        IEnumerable<string> Levels()
        {
            for (var folder = isFolder ? path : Path.GetDirectoryName(path); folder != null; folder = Path.GetDirectoryName(folder)) yield return folder;
        }

        async Task<bool> IsInUseAsync(string folder)
        {
            if (!(await FindFolderSpellingsAsync(folder, ct)).Contains(folder)) return false;
            try { return await IsAnyStillInAsync(folder, folder, ct); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Debug(ex, "看不出里面登记过的还在不在: {Path}", folder);
                return false;
            }
        }

        async Task<string?> FindAsync(string folder, string[] spellings, bool isWatched)
        {
            if (spellings.Contains(folder)) return folder;
            foreach (var spelling in spellings)
                if (await FindSameFolderAsync(folder, spelling, isWatched, ct) != null) return spelling;
            return null;
        }
    }

    /// <summary>给的文件夹和已经在用的只有大小写不一样，是不是同一个，见 <see cref="FindSharedPlace"/>。偶尔出错的再看两次。</summary>
    /// <param name="isWatched">监视的是那个位置（它自己，或者里面的一个），不管里面换成了什么。登记过的，磁盘上现在是另一种写法时，还要看它是不是原来的那个文件夹，见 <see cref="IsAnyStillInAsync"/>。</param>
    /// <returns>磁盘上的写法，只有盘符不一样的不看磁盘，就是给的这一种。不是同一个时为空。</returns>
    /// <exception cref="IOException">一直看不出来。</exception>
    private async Task<string?> FindSameFolderAsync(string folder, string spelling, bool isWatched, CancellationToken ct)
    {
        if (SourcePresence.DifferOnlyInRoot(folder, spelling)) return folder;
        for (var tries = 1; ; tries++)
        {
            try
            {
                var (answered, place) = await FindSharedPlaceAsync(_storage, folder, spelling, ct);
                if (answered) return place != null && (isWatched || SourcePresence.DifferOnlyInRoot(spelling, place) || await IsAnyStillInAsync(spelling, place, ct)) ? place : null;
                tries = 3; // 已经等了很久
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Information(ex, "看不出是不是同一个文件夹: {Given}，{Known}", folder, spelling); }
            if (tries >= 3) throw new IOException($"“{folder}”和已经在用的“{spelling}”只有大小写不一样，现在读不到，看不出是不是同一个文件夹。请检查存储有没有接上、有没有访问权限，再试一次");
            await Task.Delay(300 * tries, ct);
        }
    }

    /// <summary>
    /// 登记在这个文件夹里的（它自己也算），有一个还在就是原来的那个文件夹，只是改了写法。在的都认不出来，是原来的拿走之后又放进来的另一个，不能把它里面的登记到原来的名下。
    /// 都不在了的说明不了什么，当作还是它。
    /// </summary>
    /// <param name="spelling">登记的写法。</param>
    /// <param name="place">磁盘上现在的写法。</param>
    /// <exception cref="IOException">没有认出来，又有读不到的。</exception>
    private async Task<bool> IsAnyStillInAsync(string spelling, string place, CancellationToken ct)
    {
        // 先看第一层有什么，不在了的不用逐个去看。最早登记的可能都已经不在了
        var (listed, names) = await _storage.ListAsync(place, () => _storage.List(place).Select(entry => Path.GetFileName(entry)).ToHashSet(StringComparer.OrdinalIgnoreCase), ct);
        if (!listed) throw new IOException(StorageProbe.NoAnswer);
        var paths = await Registered(_dbContext, spelling).OrderBy(s => s.Id).Select(s => new { s.Id, s.FullPath }).ToListAsync(ct);
        var ids = paths.Where(source => source.FullPath == spelling || names!.Contains(source.FullPath[spelling.Length..].TrimStart(Path.DirectorySeparatorChar).Split(Path.DirectorySeparatorChar)[0]))
            .Take(20).Select(source => source.Id).ToArray(); // 看几个就够了：都认不出来的，照给的写法用，原来的各看各的凭据，核对时照样会改过来
        var sources = await ReadSeen(_dbContext, _dbContext.MediaSources.Where(s => ids.Contains(s.Id))).ToListAsync(ct);
        var (holders, isAnother, problem) = (await ReadHoldersAsync(_dbContext, sources, ct), false, default(Exception));
        foreach (var source in sources)
        {
            var at = place + source.FullPath[spelling.Length..];
            try
            {
                var (answered, isHere) = await _storage.ListAsync<bool?>(at, () => SourcePresence.Probe(at) switch
                {
                    PathState.Present => IsStillHere(source, at, holders, _storage),
                    PathState.Missing => null,
                    _ => throw new IOException($"读不到: {at}")
                }, ct);
                if (isHere == true) return true;
                isAnother |= isHere == false;
                if (!answered) problem = new IOException(StorageProbe.NoAnswer);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { problem = ex; }
        }
        return problem == null ? !isAnother : throw new IOException("里面登记过的读不到", problem);
    }

    /// <summary>照这种写法登记在这个文件夹里的，它自己也算。逐字比较，和 <see cref="Inside"/> 不一样。</summary>
    private static IQueryable<MediaSource> Registered(MediaDbContext db, string folder)
    {
        var prefix = Path.EndsInDirectorySeparator(folder) ? folder : folder + Path.DirectorySeparatorChar;
        var length = prefix.EnumerateRunes().Count(); // SQLite 是这样数的
        return db.MediaSources.Where(s => s.FullPath == folder || s.FullPath.Substring(0, length) == prefix);
    }

    /// <summary>
    /// 监视文件夹叫什么以配置文件里的为准。直接改过它的大小写（盘符也是），登记在里面的还是以前的写法，扫描列出来的对不上，每次都要重新查询，收到改名的通知也找不到是哪一条。
    /// 还是那个文件夹的，登记的上面这一段改成现在的。原来的拿走之后又放进来的另一个不动，见 <see cref="IsAnyStillInAsync"/>。
    /// 登记的就是磁盘上的写法时，变的只是配置，和没有改过一样，里面的都跟着改。磁盘上也改过的，里面的可能也换过，所以一条一条地看：叫一样的名字、看得出已经是另一个的不动，不然旧的记录就指到新的文件上了。不在了的照改，以后放回来还是它。
    /// 看不出来的下次核对时再说，登记之前会再看，不会多出来，见 <see cref="EnsureNotKnownAsync(string, CancellationToken, IReadOnlyCollection{RegisteredSpelling}, string)"/>。
    /// </summary>
    internal async Task RespellAsync(string folder, CancellationToken ct)
    {
        var watched = _config.Source.WatchFolders.Where(other => !string.IsNullOrWhiteSpace(other)).Select(SourceDiscovery.Normalize).ToArray();
        foreach (var spelling in (await FindFolderSpellingsAsync(folder, ct)).Except(watched.Append(folder))) // 两种写法都在列表里的（以前的版本能加进来），登记的是哪种就是哪种，不来回换
        {
            string? name; // 磁盘上叫什么
            try { if ((name = await FindSameFolderAsync(folder, spelling, isWatched: false, ct)) == null) continue; }
            catch (IOException ex)
            {
                Log.Information("登记的写法先不改：{Reason}", ex.Message);
                continue;
            }
            var (mine, inside) = (Registered(_dbContext, spelling), Path.EndsInDirectorySeparator(folder) ? folder : folder + Path.DirectorySeparatorChar);
            // 里面还有别的监视文件夹时，由那一个来改
            foreach (var other in watched.Where(other => other.Length > inside.Length && other.StartsWith(inside, StringComparison.OrdinalIgnoreCase)).Select(other => spelling + other[folder.Length..]))
            {
                var ids = Registered(_dbContext, other).Select(s => s.Id);
                mine = mine.Where(s => !ids.Contains(s.Id));
            }
            var sources = await ReadSeen(_dbContext, mine).ToListAsync(ct);
            var (holders, still) = (await ReadHoldersAsync(_dbContext, sources, ct), new ConcurrentDictionary<int, SeenSource>());
            var isOnDisk = SourcePresence.DifferOnlyInRoot(spelling, name);
            var spell = isOnDisk ? path => path : await UnnoticedRenames.ReadSpellingsAsync(_storage, folder, sources.Select(source => folder + source.FullPath[spelling.Length..]), ct);
            // 偶尔出错的过一会儿再看，留在以前的写法上的话，扫描可能又登记一条。每个文件夹先看几个，还是都读不到的多半是那块存储没有接上，不用全部再等一遍
            var left = await LookAsync(sources);
            for (var tries = 1; tries <= 3 && left.Length > 0; tries++)
            {
                await Task.Delay(300 * tries, ct);
                var few = left.GroupBy(source => Path.GetDirectoryName(source.FullPath)).SelectMany(inside => inside.Take(4)).Take(64).ToArray();
                var unread = await LookAsync(few);
                var readable = few.Except(unread).Select(source => Path.GetDirectoryName(source.FullPath)).ToHashSet();
                var rest = left.Except(few).ToLookup(source => readable.Contains(Path.GetDirectoryName(source.FullPath)));
                left = [.. unread, .. rest[false], .. await LookAsync(rest[true])];
            }
            var count = still.IsEmpty ? 0 : await RespellAsync(mine, still, spelling, folder, ct);
            if (count > 0) Log.Information("监视文件夹的大小写改过，里面登记过的 {Count} 条跟着改: {Registered} -> {Folder}", count, spelling, folder);

            // 返回读不到的
            async Task<SeenSource[]> LookAsync(IEnumerable<SeenSource> which)
            {
                var unread = new ConcurrentBag<SeenSource>();
                await Parallel.ForEachAsync(which, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (source, token) =>
                {
                    var place = folder + source.FullPath[spelling.Length..];
                    // 里面叫什么也变过的，只换上面这一段，还对不上磁盘上现在的那一个。是不是它由后面核对，见 UnnoticedRenames
                    try { if (isOnDisk || spell(place) != place || (await _storage.ListAsync(place, () => IsStillIn(source, place), token)).Value) still[source.Id] = source; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        Log.Information(ex, "看不出还是不是登记的那一个，写法先不改: {Registered}，{Place}", source.FullPath, place);
                        unread.Add(source);
                    }
                });
                return [.. unread];
            }

            bool IsStillIn(SeenSource source, string place) => SourcePresence.Probe(place) switch
            {
                PathState.Present => IsStillHere(source, place, holders, _storage, isInKnownShelf: true),
                PathState.Missing => SourcePresence.CanInspect(folder, out _) && !SourcePresence.IsDisconnected(place, folder, isSeparate: true, _storage.Inspect), // 露出来的是空的挂载点时，说的也是没有
                _ => throw new IOException($"读不到: {place}")
            };
        }
    }

    /// <summary>登记的上面这一段换成另一种写法。看过之后又变过的、新的写法已经登记过的不动。</summary>
    /// <param name="still">看过还是它的。</param>
    private async Task<int> RespellAsync(IQueryable<MediaSource> registered, IReadOnlyDictionary<int, SeenSource> still, string spelling, string folder, CancellationToken ct)
    {
        await using var transaction = await _dbContext.Database.BeginTransactionAsync(ct);
        var (taken, count) = (await Registered(_dbContext, folder).Select(s => s.FullPath).ToHashSetAsync(ct), 0);
        foreach (var record in await registered.Include(s => s.MediaBase).ToListAsync(ct))
        {
            var path = folder + record.FullPath[spelling.Length..];
            if (still.GetValueOrDefault(record.Id) is not { } seen || !seen.Matches(record) || !taken.Add(path)) continue;
            record.EntryFilePath = SourcePresence.Rebase(record.EntryFilePath, spelling, folder); // 选在来源外面、同一个架子里的也跟着改
            Relocate(_discovery, record, path, default, seen.HasPending); // 凭据不动
            count++;
        }
        await _dbContext.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        _dbContext.ChangeTracker.Clear(); // 接下来核对改名时要看库里现在的
        return count;
    }

    /// <summary>登记过的里面，这个文件夹是哪几种写法，不分大小写。它自己登记过的也算。</summary>
    private async Task<string[]> FindFolderSpellingsAsync(string folder, CancellationToken ct)
    {
        var length = folder.EnumerateRunes().Count() + 1; // 多取一个，看它是不是到这里为止
        var starts = await _dbContext.MediaSources.Where(s => s.FullPath.Length >= length - 1).Select(s => s.FullPath.Substring(0, length)).Distinct().ToListAsync(ct);
        return [.. starts.Where(start => start.StartsWith(folder, StringComparison.OrdinalIgnoreCase) && (start.Length == folder.Length || Path.EndsInDirectorySeparator(folder) || start[folder.Length] == Path.DirectorySeparatorChar))
            .Select(start => start[..folder.Length]).Distinct()];
    }

    internal static IQueryable<MediaSource> Inside(MediaDbContext db, string folder)
    {
        var prefix = Path.EndsInDirectorySeparator(folder) ? folder : folder + Path.DirectorySeparatorChar;
        return db.MediaSources.Where(s => s.FullPath.StartsWith(prefix));
    }

    /// <summary>
    /// 改名的文件夹里单独登记过的来源，以及它们现在的标识（认不出来的为空）。逐个限时核对，互不影响：
    /// 换成了别的文件、不在了的，记录留在原处，由用户处理。暂时读不到的编号在 Left 里，等恢复之后再核对。
    /// </summary>
    /// <param name="folder">改名的文件夹现在的位置。</param>
    /// <param name="folderKey">它的标识。</param>
    /// <param name="isSameFolder">那里还是改名的那个文件夹。不是的话，只有能认出来的才算跟着移动过去了。它自己没有登记过、改名之后又放进来过别的，不能确定的为空，这时里面的各看各的凭据。</param>
    /// <param name="isSamePlace">只改了大小写，还是那个位置。</param>
    /// <param name="isNameTaken">原来的名字上又有了另一个文件夹。</param>
    /// <param name="registered">这个文件夹自己登记的写法，可能只有大小写和 <paramref name="oldPath"/> 不一样。没有登记过时为空。</param>
    private async Task<(List<(SeenSource Source, PlaceKeys Keys)> Moved, IReadOnlyCollection<int> Left)> FindInsideAsync(string oldPath, string folder, string? folderKey,
        DateTime renamedAt, bool? isSameFolder, bool isSamePlace, bool isNameTaken, string? registered, Renaming.Look look, CancellationToken ct)
    {
        var children = (await ReadSeen(_dbContext, Inside(_dbContext, oldPath)).ToListAsync(ct)).Where(source => look.Renaming.IsLeft(source.Id)).ToList();
        // 查库时不分大小写，旁边只有大小写不一样的另一个文件夹里的也在里面，它还在的不跟着走。不在了、看不出来的，也可能是以前用几种写法登记的同一个，见 SeenSource.IsProvenAt
        foreach (var beside in children.Select(source => source.FullPath[..oldPath.Length]).Where(name => name != oldPath).ToHashSet())
            if (await IsAnotherAsync(beside)) children.RemoveAll(source => source.FullPath.StartsWith(beside, StringComparison.Ordinal));
        var sources = children.Select(source => (Source: source, Place: folder + source.FullPath[oldPath.Length..], IsBeside: !source.FullPath.StartsWith(oldPath, StringComparison.Ordinal)))
            .OrderByDescending(source => source.Source.IsImported).ThenByDescending(source => source.Source.HasPending).ThenBy(source => source.IsBeside).ToArray(); // 照两种写法登记过两条的，有结果的先占位置，都一样的是按改名的这一种写法登记的

        // 磁盘上另有一个就叫这个名字的文件夹。只看列不列得出来，它自己可能在断开的存储上
        async Task<bool> IsAnotherAsync(string name)
        {
            var parent = Path.GetDirectoryName(name)!;
            try { return (await _storage.ListAsync(parent, () => StorageProbe.Reporting(Directory.EnumerateFileSystemEntries(parent)).Contains(name), ct)).Value; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }

        // 往文件夹里放、从里面拿走东西，它的修改时间一定会变。改名之后没有动过的，里面还是改名时的那些
        var untouched = new ConcurrentDictionary<string, bool>();
        bool IsUntouched(string path) => untouched.GetOrAdd(path, _ => IsBefore(FileStamp.ReadTime(new DirectoryInfo(path)), renamedAt) &&
            (path == folder || IsUntouched(Path.GetDirectoryName(path)!)));

        FoundFile? LookAt(SeenSource source, string place, bool isBeside, out PathState state, out bool isRenamed)
        {
            (state, isRenamed) = (PathState.Present, false);
            if (!isSamePlace && IsNewcomer(source, place, look, isNameTaken)) return null;
            var now = _storage.Inspect(place);
            state = now.State;
            var before = SeenFile.ReadIdentity(source.FileKey);
            var isSeparate = before == null || folderKey == null || FileIdentity.IsOnAnotherDevice(before, folderKey);
            if (state == PathState.Missing)
            {
                if (SourcePresence.IsDisconnected(place, folder, isSeparate, _storage.Inspect)) state = PathState.Unknown;
                return null;
            }
            // 读不到的等恢复之后再看。同一块存储上的空文件夹不是读不到，里面真的空了
            if (state == PathState.Unknown && now.IsFolder && !isSeparate && SourcePresence.IsEmpty(place))
                now = new FoundFile(state = PathState.Present, IsFolder: true, _storage.Identify(place));
            if (state == PathState.Unknown || source.FileKey != null && now.IsFolder != source.IsFolder) return null;
            if (isBeside) return (isRenamed = source.IsProvenAt(place, now.Identity, _storage)) ? now : null; // 通知说的不是它，不能相信通知
            // 上次核对的时候认不出来的，之后放着它的文件夹可能又改回了原来的名字
            var isCertain = isSameFolder == true && (source.FileKey == null || look.Recognises?.Invoke(source.FullPath) != false) || IsHome(source, place, now.Identity);
            var wasThere = isSameFolder == true && IsUntouched(Path.GetDirectoryName(place)!) || WasQuiet(source, place, now.Identity);
            isRenamed = IsRenamed(source, now.Identity, place, isCertain, wasThere, isInside: true);
            return isRenamed || isSameFolder != false && MustProve(source) ? now : null;
        }

        // 放着它的证明得了还是登记时的那个文件夹
        bool IsHome(SeenSource source, string place, string? identity) =>
            _storage.Identify(Path.GetDirectoryName(place)!) is var home && FileIdentity.IsProof(home) && SeenFile.IsInSameFolder(source.FileKey, identity, home) == true;

        // 文件夹里后来又放进来过别的，它自己在改名之前就没有再变过，那时也在那里，和核对时一样，见 UnnoticedRenames
        bool WasQuiet(SeenSource source, string place, string? identity) => look.Renaming.QuietAt is { } quietAt && IsHome(source, place, identity) &&
            new FileInfo(place).LinkTarget == null && _storage.RecordsRenames(Path.GetDirectoryName(place)!) && FileIdentity.ReadChanged(place) < quietAt;

        var (found, keys) = (new FoundFile?[sources.Length], new (PlaceKeys Now, bool IsIt)[sources.Length]);
        var (left, unsure) = (new ConcurrentBag<int>(), new ConcurrentBag<int>());
        await Parallel.ForEachAsync(Enumerable.Range(0, sources.Length), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (i, token) =>
        {
            var (source, place, isBeside) = sources[i];
            var (answered, state, isRenamed) = (false, PathState.Unknown, false);
            try
            {
                (answered, found[i]) = await _storage.ReadAsync(place, () =>
                {
                    var now = LookAt(source, place, isBeside, out state, out isRenamed);
                    if (now != null && !(keys[i] = _storage.ReadKeys(place, source.FileKey, now.Identity, from: place)).IsIt) unsure.Add(i); // 放着它的文件夹一起搬了过来，看现在的就行
                    return now;
                }, token, patient: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Debug(ex, "没能核对改名之后的来源: {Path}", place); }
            if (found[i] != null && await IsStillSameAsync(source, place, isRenamed, look, token) is (var canTell, var isStill) && isStill != true && !(isStill == null && isSamePlace))
                (found[i], state) = (null, canTell ? state : PathState.Unknown);
            if (found[i] != null) return;
            if (answered && state != PathState.Unknown)
            {
                Log.Warning("文件夹改名后，新位置上不是原来的文件，记录留在原处: {Path}", source.FullPath);
                return;
            }
            left.Add(source.Id);
            look.Unread.Add(place);
        });
        // 也可能是这个文件夹以前和别的换过名字，改走的其实是那一个。那样的话里面的都一样，看几个就够了。只是换在它里面的，照旧一起跟着走
        if (isSameFolder == true && !unsure.IsEmpty)
        {
            var (sample, others, scope) = (unsure.Order().Take(10).ToArray(), 0, new FolderScope(oldPath, _storage));
            foreach (var i in sample)
            {
                var (source, place, _) = sources[i];
                if (await _owners.FindOwnerPathAsync(source.ToKnown(), place, ct) is not { } home || home != source.FullPath && (registered != null && SourcePresence.IsInside(registered, home) || await scope.ContainsAsync(home, ct))) continue;
                // 放着它的专辑核对的时候先跟过来了，已经登记在这里，说的就是它自己的那一张
                if (!SourcePresence.IsInside(home, place) || !(await _storage.ReadAsync(place, () => WasQuiet(source, place, found[i]?.Identity), ct)).Value) others++;
            }
            if (others * 2 >= sample.Length) foreach (var i in unsure) found[i] = null;
        }
        return (sources.Select((s, i) => (s.Source, File: found[i], keys[i].Now)).Where(s => s.File != null).Select(s => (s.Source, s.Now)).ToList(), left);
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
    /// 页面上的来源换成库里现在的。页面可能早就打开了，这期间后台把记录对到了别的位置、别的窗口换过入口，
    /// 再照着原来的去打开，那里可能已经是另一部作品的文件。
    /// </summary>
    /// <returns>已经不在库里了时为 false。</returns>
    public async Task<bool> RefreshAsync(MediaSource shown, CancellationToken ct = default) => await ReadCurrentAsync(shown, ct) != null;

    private async Task<FileOwners.Known?> ReadCurrentAsync(MediaSource shown, CancellationToken ct)
    {
        var id = shown.Id;
        var now = (await _owners.FindAsync(s => s.Id == id, ct)).SingleOrDefault();
        if (now != null) (shown.FullPath, shown.EntryFilePath, shown.IsFolder) = (now.FullPath, now.EntryFilePath, now.IsFolder);
        return now;
    }

    /// <summary>
    /// 打开入口之前核对：入口在不在，这里是不是另一部作品的文件。核对和打开的要是同一个，所以要打开的由这里给出，页面不要再用自己记着的。
    /// 等磁盘答复都放在这里，拿到结果之后要马上打开，不能再等别的，不然等的时候又可能换过。
    /// </summary>
    /// <param name="shown">页面上显示的来源。和库里的不一样时换成现在的，由用户看过之后再打开。</param>
    /// <returns>可以打开时是 Path，不能打开时是给用户看的 Problem，前面接上什么没有做成。没有选过入口时两样都没有。</returns>
    public async Task<(string? Path, string? Problem)> CheckEntryAsync(MediaSource shown, CancellationToken ct = default)
    {
        const string moved = "它的位置或者入口刚刚变过，这里已经换成现在的。请核对之后再打开一次";
        var before = (shown.FullPath, shown.EntryFilePath);
        if (await ReadCurrentAsync(shown, ct) is not { } source) return (null, "它已经不在库里了，请刷新");
        if (before != (source.FullPath, source.EntryFilePath)) return (null, moved);

        var entry = source.EntryFilePath is { Length: > 0 } path ? path : null;
        var recorded = FileMark.Parse(source.EntryFileKey);
        var (_, last) = await LookAsync();
        var (occupant, isReplaced, isGrowing) = (default(Occupant), false, true);
        // 核对的时候又变过的，对着现在的再核对一遍。例如入口是刚刚才出现的，核对的时候还没有它。有的文件系统每次给的编号都不一样，
        // 还在往里写的（正在下载、录制）大小一直在变，都不会停下来，变过之后核对过一遍、看得出还是那个文件就行
        for (var (i, isSettled) = (0, false); last != null && !isSettled && i < 3; i++)
        {
            var first = last;
            occupant = entry == null ? await _owners.FindOccupantAsync(source, ct) : await _owners.FindOccupantAsync(source, first.Entry, ct);
            (_, last) = await LookAsync();
            isReplaced = last != null && first.IsReplacedBy(last);
            isGrowing &= last != null && last.HasGrownFrom(first);
            isSettled = last == first || i > 0 && !isReplaced;
        }
        // 上面等磁盘可能等了很久。后台把记录对到了别的位置、在别的窗口里改选过入口的，刚才核对的就不算了
        if (await ReadCurrentAsync(shown, ct) is not { } now || now with { Title = source.Title } != source) return (null, moved);
        // 先说这里是谁的文件。换成了另一部作品的，原来的入口多半也找不到，这时请用户重新选择，会把那一部的程序记成这一部的
        if (occupant != null) return (null, occupant.Describe());
        if (last == null) return (null, StorageProbe.NoAnswer);
        if (entry != null && last.Entry?.Stamp == null) return (null, "找不到入口文件，它可能改过名字或者移走了，请重新选择");
        if (recorded != null && last.Entry?.IsUnclearFrom(recorded) == true) return (null, "读不了入口文件的内容，看不出它换过没有。请检查有没有访问权限、是不是别的程序占着，再打开一次");
        // 换上来的只会变一次。每次看都比上次大，是还在往里写，标识说不准的存储（Samba、exFAT）上只能这样认
        return isReplaced && !isGrowing ? (null, "核对的时候文件又变过，请再打开一次") : (entry, null);

        // 休眠的硬盘转起来要十秒左右，多等一会儿
        Task<(bool Answered, Opening? Value)> LookAsync() => _storage.ReadAsync(entry ?? source.FullPath,
            () => new Opening(_storage.Identify(source.FullPath), entry == null ? null : FileMark.Read(entry, _storage.Inspect, recorded)), ct, patient: true);
    }

    /// <summary>要打开的来源和入口现在是哪一个。</summary>
    /// <param name="Entry">不在了时为空。</param>
    private sealed record Opening(string? Place, FileMark? Entry)
    {
        /// <summary>说不清是不是同一个，但是比上次看到的大。</summary>
        public bool HasGrownFrom(Opening before) => !FileIdentity.IsCopy(before.Place, Place) && before.Entry is { Stamp: { } then } && Entry is { Stamp: { } now } &&
            now.Size > then.Size && !FileIdentity.IsCopy(before.Entry.Identity, Entry.Identity);

        /// <summary>等磁盘的时候换过了，或者原来没有、刚刚才出现。有的文件系统每次给的编号都可能不一样，标识说不清时只看内容。</summary>
        public bool IsReplacedBy(Opening now) => FileIdentity.IsCopy(Place, now.Place) || Entry == null != (now.Entry == null) ||
            Entry != null && !FileIdentity.IsSurelySame(Entry.Identity, now.Entry!.Identity) && (!Entry.HasSameContent(now.Entry) || FileIdentity.IsCopy(Entry.Identity, now.Entry.Identity));
    }

    /// <summary>作品登记的位置上，现在是不是另一部作品的文件，见 <see cref="FileOwners"/>。</summary>
    /// <returns>不是，或者说不清时为空。</returns>
    public async Task<Occupant?> FindOccupantAsync(int sourceId, CancellationToken ct = default) =>
        (await _owners.FindAsync(s => s.Id == sourceId, ct)).SingleOrDefault() is { } source ? await _owners.FindOccupantAsync(source, ct) : null;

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
    /// <param name="checkedAt">见 <see cref="MediaSource.CheckedAt"/>。</param>
    /// <returns>来源编号。来源已移除、已有识别结果时没有改动，返回 0。</returns>
    /// <exception cref="MediaConflictException">见 <see cref="EnsureNotBeingRenamedAsync(string, CancellationToken)"/> 和 <see cref="EnsureNotKnownAsync(string, CancellationToken, IReadOnlyCollection{RegisteredSpelling}, string)"/>。</exception>
    internal async Task<int> RememberUnidentifiedAsync(string path, int sourceId, IReadOnlyList<SiteFailure>? failures,
        MediaSource? found, long checkedAt, CancellationToken ct)
    {
        var added = sourceId == 0 ? found?.Copy() ?? MediaSource.Guess(path) : null;
        if (added != null) (added.Id, added.SiteFailures, added.CheckedAt) = (0, failures, checkedAt);
        var others = added == null ? null : await EnsureNotKnownAsync(path, ct, added.Distinct, added.FileKey);
        await using var transaction = await _dbContext.Database.BeginTransactionAsync(ct);
        if (added == null || await _dbContext.MediaSources.AnyAsync(s => s.FullPath == path, ct))
        {
            // 查询期间可能已由另一个窗口入库或暂存，只改仍未识别的来源。
            var current = Unidentified(_dbContext).Where(s => s.FullPath == path && (sourceId == 0 || s.Id == sourceId));
            if (await current.AsNoTracking().SingleOrDefaultAsync(ct) is not { } now) return 0;
            var its = _discovery.FindSight(now.Id);
            var isLatest = !(its?.Moment > found?.Sight?.Moment);
            if (!isLatest && !SeenFile.IsSame(found!.FileKey, now.FileKey)) return now.Id; // 这期间换成了另一个，别的任务看过它。站点有没有答复，说的是原来那一个
            // 登记时读不到磁盘的，类型是按名字猜的，这次看到了就更正。别的任务后来又看过的照它的。
            if (found != null && isLatest)
            {
                now.CorrectType(found);
                now.FileKey = found.FileKey ?? now.FileKey;
                _discovery.RecordSaved(now, found.Sight);
            }
            await current.ExecuteUpdateAsync(set => set.SetProperty(s => s.SiteFailures, failures).SetProperty(s => s.IsFolder, now.IsFolder).SetProperty(s => s.PossibleTopCategory, now.PossibleTopCategory)
                .SetProperty(s => s.EntryFilePath, now.EntryFilePath).SetProperty(s => s.EntryFileKey, now.EntryFileKey).SetProperty(s => s.FileKey, now.FileKey), ct);
            await transaction.CommitAsync(ct);
            return now.Id;
        }
        EnsureNotDismissed(added, isKnown: false);
        await EnsureNotBeingRenamedAsync(path, ct);
        await EnsureNotKnownAsync(path, ct, others);
        _dbContext.MediaSources.Add(added);
        await _dbContext.SaveChangesAsync(ct);
        _discovery.RecordSaved(added, added.Sight);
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
    internal async Task<bool> IsGoneAsync(SourceBaseline baseline, MediaSource now, CancellationToken ct) =>
        baseline.SourceId > 0 && now.Id != baseline.SourceId || now.Id == 0 && await IsDismissedAsync(baseline, now.FullPath, ct);

    /// <summary>提交之后，用户在这个位置上移除过来源或作品，或者丢弃过候选。提交时登记过的只看它自己的写法，移除的是另一种写法登记的那一条时，这一条还在。</summary>
    internal async Task<bool> IsDismissedAsync(SourceBaseline baseline, string path, CancellationToken ct) =>
        baseline.SourceId > 0 ? _discovery.IsDismissedSince(path, baseline.Moment) : await IsDismissedSinceAsync(path, baseline.Moment, ct);

    /// <summary>
    /// 这个时刻之后，用户在这个位置上移除过来源或作品，或者丢弃过候选。移除的写法只有大小写不一样时，到磁盘上看：同一首歌可能照两种写法各排了一个任务。
    /// 现在就在那里、看得出是旁边的另一个，或者是后来放进来的另一个的，不算。看不出来的都算，排着的旧任务先不登记，以后扫描还会发现它。
    /// </summary>
    internal async Task<bool> IsDismissedSinceAsync(string path, long moment, CancellationToken ct)
    {
        if (_discovery.IsDismissedSince(path, moment)) return true;
        foreach (var removed in _discovery.FindOtherDismissals(path, moment))
        {
            try { if (await _storage.ListAsync(path, () => IsAt(removed), ct) is not (true, false)) return true; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Debug(ex, "看不出是不是刚刚移除的那一个: {Path}，{Removed}", path, removed.Path);
                return true;
            }
        }
        return false;

        // 不在那里的也算：可能是存储断开了，露出来的挂载点分不分大小写和原来的不一样。真的没有了，也就没有什么可以登记的
        bool IsAt(SourceDiscovery.Dismissal removed) => SourcePresence.FindPlace(path, SourcePresence.FindCommonFolder(path, removed.Path)) is not { } place ||
            SourcePresence.AreSamePlace(path, removed.Path) != false && removed.Source.IsStillAt(place, _storage.Identify(place), _storage);
    }

    /// <summary>
    /// 识别期间改成了这个名字的，从什么时候起用户在这里移除、丢弃的才算数。移除的是原来叫这个名字的另一个时，说的不是它，到那时为止的都不算。说不清的照样算。
    /// </summary>
    /// <param name="moment">什么时候请求的识别，见 <see cref="SourceBaseline.Moment"/>。</param>
    internal async Task<long> FindSinceAsync(string name, long moment, CancellationToken ct)
    {
        if (_discovery.FindDismissed(name) is not { } removed || removed.Moment <= moment) return moment;
        try { return (await _storage.ReadAsync(name, () => IsAnother(_storage.Inspect(name)), ct)).Value ? removed.Moment : moment; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return moment; }

        bool IsAnother(FoundFile now) => FileIdentity.IsSurelyAnother(SeenFile.ReadIdentity(removed.Source.FileKey), now.Identity) || removed.Sight?.IsReplacedAt(name, now, _storage.Inspect) == true;
    }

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
    internal static IQueryable<MediaSource> Unidentified(MediaDbContext db) => Unidentified(db, db.MediaSources);

    private static IQueryable<MediaSource> Unidentified(MediaDbContext db, IQueryable<MediaSource> sources) =>
        sources.Where(s => !s.Identified && !s.InDatabase && s.MediaBase == null &&
            !db.PendingIdentifications.Any(p => p.MediaSourceId == s.Id));

    /// <summary>
    /// 没有匹配上、用户也没有动过的，记着的只有一个名字。登记过的另一个改成了这个名字时要让开：这里原来的那一个已经删掉、移走了。
    /// 留着的话，改名的那一条跟不过去，用户填的、收藏的就丢在了原来的名字上，这里又会再识别一次，同一个文件有了两条。它只是还没有轮到改名的，之后当作新放进来的再识别一次，也没有丢什么。
    /// </summary>
    /// <returns>登记在哪里，还有编号。</returns>
    internal static async Task<Dictionary<string, int>> FindIdleAsync(MediaDbContext db, IQueryable<MediaSource> sources, CancellationToken ct) =>
        (await Unidentified(db, sources).AsNoTracking().ToListAsync(ct)).Where(source => !source.HasChoice).ToDictionary(source => source.FullPath, source => source.Id);

    /// <summary>把 <see cref="FindIdleAsync"/> 找到的去掉，在同一个写事务里调用。</summary>
    internal static async Task GiveWayAsync(MediaDbContext db, IReadOnlyCollection<int> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return;
        await db.MediaSources.Where(s => ids.Contains(s.Id)).ExecuteDeleteAsync(ct);
        Log.Information("登记过的改名改到了没有匹配上的名字上，原来在那里的 {Count} 条让开了", ids.Count);
    }

    /// <summary>登记在这个位置上，还没有匹配上。</summary>
    internal Task<bool> IsUnidentifiedAsync(string path, CancellationToken ct) => Unidentified(_dbContext).AnyAsync(s => s.FullPath == path, ct);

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

    /// <returns>存下来的写法，见 <see cref="AlignEntryAsync"/>。</returns>
    public async Task<string> SetEntryFileAsync(MediaSource snapshot, string path)
    {
        path = await AlignEntryAsync(_storage, snapshot.FullPath, path);
        // 来源就是这个文件时，来源上已经记着
        var isItself = SourceDiscovery.PathComparer.Equals(path, snapshot.FullPath);
        var entryKey = isItself ? null : await ReadEntryKeyAsync(path, CancellationToken.None);
        var own = isItself && !snapshot.IsFolder ? await ReadChosenAsync(snapshot) : null;
        await using var transaction = await _dbContext.Database.BeginTransactionAsync();
        var changed = await _dbContext.MediaSources
            .Where(s => s.Id == snapshot.Id && s.FullPath == snapshot.FullPath && s.EntryFilePath == snapshot.EntryFilePath)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.EntryFilePath, path)
                .SetProperty(s => s.EntryFileKey, entryKey));
        if (changed != 1) throw new MediaConflictException("来源入口已变更，请刷新后重试。");
        if (own is var (before, now, size) && await _dbContext.MediaSources.Where(s => s.Id == snapshot.Id && s.FileKey == before).ExecuteUpdateAsync(set => set.SetProperty(s => s.FileKey, now)) == 1)
            await _dbContext.Medias.Where(m => m.Source!.Id == snapshot.Id).ExecuteUpdateAsync(set => set.SetProperty(m => m.Size, size));
        await transaction.CommitAsync();
        return path;
    }

    /// <summary>
    /// 来源就是这个文件，用户又选了它一次：要用的就是现在这里的这一个。换过、认不出来了的记成它，之后打开、改名才认得出来。
    /// 是登记着的另一部的不算，那要先把名字改回来。等着确认的也不算，入库的时候还要请用户核对。
    /// </summary>
    /// <returns>来源上记着的，现在的，和现在多大。不用改、读不到时为空。</returns>
    private async Task<(string? Before, string Now, long Size)?> ReadChosenAsync(MediaSource source)
    {
        if ((await _owners.FindAsync(s => s.Id == source.Id && s.MediaBase != null, default)).SingleOrDefault() is not { } known || await _owners.FindOccupantAsync(known, default) is { IsAstray: false }) return null;
        try
        {
            var (_, file) = await _storage.ListAsync(known.FullPath, () => _storage.Inspect(known.FullPath) is { State: PathState.Present, IsFolder: false } found && _storage.DescribeWithIdentity(known.FullPath).Content is { IsPartial: false } content
                ? (Key: SeenFile.Describe(found.Identity, _storage.TakePrint(known.FullPath, found.Identity, content)), content.Size) : default, default);
            return file.Key == null ? null : (known.FileKey, file.Key, file.Size);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug(ex, "没能记下现在的是哪个文件: {Path}", known.FullPath);
            return null;
        }
    }

    /// <summary>入口现在是哪一个文件，见 <see cref="MediaSource.EntryFileKey"/>。</summary>
    /// <returns>存储没有答复、读不到时为空，照样保存用户的选择，只是以后认不出这个文件换过没有。</returns>
    internal async Task<string?> ReadEntryKeyAsync(string path, CancellationToken ct)
    {
        try { return (await _storage.ReadAsync(path, () => FileMark.Read(path, _storage.Inspect)?.TakePrint(path), ct)).Value?.ToString(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug(ex, "记不下入口是哪一个文件: {Path}", path);
            return null;
        }
    }

    /// <summary>
    /// 选择框给出来的是磁盘上的写法，来源登记的可能只有大小写不一样。是同一个位置的，入口也照来源的写法存，来源改名之后入口才跟得过去，见 <see cref="SourcePresence.Rebase"/>。旁边另一个里面的、看不出来的照选的存。
    /// </summary>
    /// <param name="place">来源已经去了哪里，还没有时为空。原来的位置上看不出来了的，这里对应的就是选的那一个，当然就是它里面的。</param>
    /// <param name="entryKey">选的是哪一个，见 <see cref="MediaSource.EntryFileKey"/>。</param>
    internal static async Task<string> AlignEntryAsync(StorageProbe storage, string source, string entry, CancellationToken ct = default, string? place = null, string? entryKey = null)
    {
        if (SourcePresence.IsInside(source, entry) || !SourcePresence.MayBeInside(source, entry)) return entry;
        var rest = entry[source.Length..];
        var isInside = await storage.AreSamePlaceAsync(source, entry[..source.Length], ct);
        if (isInside == null && place != null && FileMark.Parse(entryKey) is { } chosen) isInside = await IsChosenAsync(storage, place + rest, chosen, ct);
        return isInside == true ? source + rest : entry;
    }

    /// <summary>这里的就是选的那一个，见 <see cref="FileMark.IsAt"/>。读不到的不算。</summary>
    private static async Task<bool> IsChosenAsync(StorageProbe storage, string path, FileMark chosen, CancellationToken ct)
    {
        try { return (await storage.ReadAsync(path, () => chosen.IsAt(path, storage.Inspect), ct, patient: true)).Value; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug(ex, "没能核对入口: {Path}", path);
            return false;
        }
    }

    /// <summary>来源要改到新的位置上了，入口还没有照来源的写法对好的先对好，见 <see cref="AlignEntryAsync"/>。不用改的不在里面。</summary>
    /// <param name="moves">来源，和它要去的位置。</param>
    internal static async Task<Dictionary<int, string>> AlignEntriesAsync(StorageProbe storage, IEnumerable<(SeenSource Source, string Place)> moves, CancellationToken ct)
    {
        var aligned = new Dictionary<int, string>();
        foreach (var (source, place) in moves)
            if (source.EntryFilePath is { Length: > 0 } entry && await AlignEntryAsync(storage, source.FullPath, entry, ct, place, source.EntryFileKey) is var path && path != entry) aligned[source.Id] = path;
        return aligned;
    }

    /// <summary>以前选入口时照选择框给的写法存，和来源只有大小写不一样。跟着来源改名之前先对好，见 <see cref="AlignEntryAsync"/>。看不出来的下次核对时再说。</summary>
    /// <param name="folder">只看登记在它里面的。</param>
    internal async Task AlignEntriesAsync(string folder, CancellationToken ct)
    {
        var sources = await ReadSeen(_dbContext, _dbContext.MediaSources.Where(s => s.EntryFilePath != null && s.EntryFilePath.Substring(0, s.FullPath.Length) != s.FullPath)).ToListAsync(ct);
        var judged = new Dictionary<(string, string), bool>();
        foreach (var source in sources.Where(source => SourcePresence.MayBeInside(folder, source.FullPath) && SourcePresence.MayBeInside(source.FullPath, source.EntryFilePath!))) // 选在外面的也在这里
        {
            // 不一样的常常是上面同一级，几百个游戏只用看一次
            var (before, entry) = (source.EntryFilePath!, source.FullPath + source.EntryFilePath![source.FullPath.Length..]);
            var levels = SourcePresence.TrimCommonRest(source.FullPath, before[..source.FullPath.Length]);
            if (!judged.TryGetValue(levels, out var isSame)) judged[levels] = isSame = await _storage.AreSamePlaceAsync(levels.One, levels.Other, ct) == true;
            if (!isSame || !await IsItsOwnAsync(source, entry)) continue;
            await _dbContext.MediaSources.Where(s => s.Id == source.Id && s.FullPath == source.FullPath && s.EntryFilePath == before).ExecuteUpdateAsync(set => set.SetProperty(s => s.EntryFilePath, entry), ct);
            Log.Debug("入口照来源的写法改过来: {Before} -> {Entry}", before, entry);
        }

        // 存储断开时露出来的挂载点里也可能有同名的，那里分不分大小写说明不了原来的。能证明来源还是它的就算，选的文件更新过也没有关系，Samba 上编号没有变的也是。
        // 证明不了的，对过来的那里要是选的那一个。以前没有记下选的是哪一个的，来源不是另一个就算
        async Task<bool> IsItsOwnAsync(SeenSource source, string entry)
        {
            var (isProven, isAnother) = (false, false);
            try
            {
                (isProven, isAnother) = (await _storage.ListAsync(source.FullPath, () =>
                {
                    var (before, now) = (SeenFile.ReadIdentity(source.FileKey), _storage.Identify(source.FullPath));
                    return (before != null && FileIdentity.GetObject(before) == FileIdentity.GetObject(now) || source.IsProvenAt(source.FullPath, now, _storage), FileIdentity.IsSurelyAnother(before, now));
                }, ct)).Value;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Debug(ex, "没能核对来源: {Path}", source.FullPath); }
            return isProven || (FileMark.Parse(source.EntryFileKey) is { } chosen ? await IsChosenAsync(_storage, entry, chosen, ct) : !isAnother);
        }
    }

    /// <summary>
    /// 监控收下的时候还没有写完，现在写完了：记下的内容和大小换成现在的，不然以后会当成换过。
    /// 只换能证明还是原来那些、只是写长了的，见 <see cref="SeenFile.HasOnlyGrown"/>。换过的、证明不了的留着原来的记录，请用户核对。
    /// </summary>
    /// <returns>存储没有答复、没能看的为 false，之后可以再试。没有登记过的、不能更新的不用再试。</returns>
    internal async Task<bool> RefreshSeenAsync(string path, CancellationToken ct)
    {
        for (var tries = 0; tries < 3; tries++)
        {
            var source = await _dbContext.MediaSources.AsNoTracking().SingleOrDefaultAsync(s => s.FullPath == path, ct);
            if (source?.FileKey == null) return true;
            (MediaSource File, string? Entry) now;
            try
            {
                var (answered, found) = await _storage.ListAsync(path, () => See(source), ct);
                if (found == null)
                {
                    Log.Debug("记下的内容没有换，{Reason}: {Path}", answered ? "不能证明还是原来那些、只是写长了" : "存储没有答复", path);
                    return answered;
                }
                now = found.Value;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Debug(ex, "看不出写完之后的内容: {Path}", path);
                return false;
            }
            var size = now.File.Content!.Size;
            var updated = source.Copy();
            updated.CorrectType(now.File); // 类别是按那时的内容猜的，也换成写完之后的
            // 读磁盘的时候用户可能改选了入口、类别，移除了来源，监控可能又改了它的位置。和读之前不一样的，看到的不算数，重新看
            await using var transaction = await _dbContext.Database.BeginTransactionAsync(ct);
            if (await _dbContext.MediaSources.Where(s => s.Id == source.Id && s.FullPath == path && s.FileKey == source.FileKey && s.PossibleTopCategory == source.PossibleTopCategory &&
                        s.EntryFilePath == source.EntryFilePath && s.EntryFileKey == source.EntryFileKey)
                    .ExecuteUpdateAsync(set => set.SetProperty(s => s.FileKey, now.File.FileKey).SetProperty(s => s.EntryFileKey, now.Entry).SetProperty(s => s.PossibleTopCategory, updated.PossibleTopCategory), ct) != 1) continue;
            await _dbContext.Medias.Where(m => m.Source!.Id == source.Id).ExecuteUpdateAsync(set => set.SetProperty(m => m.Size, size), ct);
            await transaction.CommitAsync(ct);
            Log.Debug("记下的内容{Result}: {Path}，{Size} 字节", now.File.FileKey == source.FileKey ? "没有变过" : "换成了写完之后的", path, size);
            return true;
        }
        return false;

        // 标识和里面的内容是分几次读的，读到一半可能就换成了另一个。核对前后各读一遍，不一样的不算数，不能把两个文件的拼在一起记下来
        (MediaSource File, string? Entry)? See(MediaSource source) => Read(source) is { } now && SeenFile.HasOnlyGrown(source.FileKey, _storage.Inspect(path).Identity, path, _storage.Inspect, source.InDatabase) &&
            Read(source) is { } again && (again.File.FileKey, again.Entry) == (now.File.FileKey, now.Entry) ? now : null;

        (MediaSource File, string? Entry)? Read(MediaSource source)
        {
            var (state, isFolder, identity) = _storage.Inspect(path);
            if (state == PathState.Unknown) throw new IOException("现在读不到");
            if (state == PathState.Missing || isFolder != source.IsFolder) return null;
            if (!_storage.EnsureVisible(source.FileKey, path)) return null; // 里面单独挂载的没有接上，不能把剩下的当成写完之后的
            var file = _storage.DescribeWithIdentity(path);
            if (file.Content is not { IsPartial: false } content) throw new IOException("没能读全里面的内容");
            if (SeenFile.MayMiss(source.FileKey, content)) throw new IOException("里面有的文件夹没有权限看");
            // 以前取过内容的样本的，也换成写完之后的。别的程序正占着、读不了的过一会儿再来，不能把原来的弄丢了
            var sample = SeenFile.ReadSample(source.FileKey);
            if (sample != null && (file.Content = _storage.TakePrint(path, identity, content)).Print == "" && sample.Length > 0) throw new IOException("现在读不到内容");
            file.FileKey = SeenFile.Describe(identity, file.Content);
            return file.FileKey == null ? null : (file, ReadEntry(source));
        }

        // 入口也要能证明还是它，可能和另一部的互换过
        string? ReadEntry(MediaSource source) => source.EntryFilePath is { } entry && FileMark.Parse(source.EntryFileKey) is { Stamp: { } then } launcher && FileMark.Read(entry, _storage.Inspect) is { Stamp: { } now } file &&
            now.Size >= then.Size && FileIdentity.IsSurelySame(launcher.Identity, file.Identity) ? file.TakePrint(entry).ToString() : source.EntryFileKey;
    }

    // 界面列表可能早于另一个窗口的确认操作，不能直接删除从列表传来的实体。
    public async Task RemoveUnidentifiedAsync(int id, CancellationToken ct = default)
    {
        await using var transaction = await _dbContext.Database.BeginTransactionAsync(ct);
        var source = await ReadSeen(_dbContext, Unidentified(_dbContext).Where(s => s.Id == id)).SingleOrDefaultAsync(ct);
        var removed = await Unidentified(_dbContext).Where(s => s.Id == id).ExecuteDeleteAsync(ct);
        if (source == null || removed != 1) throw new MediaConflictException("来源已被处理或移除，请刷新后重试。");
        _discovery.RecordDismissal(source); // 要在提交之前。提交之后才记的话，正等着写库的旧任务可能赶在中间，看不出来移除过
        await transaction.CommitAsync(ct);
    }

    /// <summary>作品连同来源被用户移出媒体库之后调用，排队的旧任务不会再把它加回来。</summary>
    internal void RecordDismissal(MediaSource source, MediaBase media) => _discovery.RecordDismissal(SeenSource.Of(source, media));

    /// <summary>登记在这个位置上的是哪个文件，见 <see cref="MediaSource.FileKey"/>。没有登记过、没有记过的为空。</summary>
    internal Task<string?> FindSeenAsync(string path, CancellationToken ct) => _dbContext.MediaSources.Where(s => s.FullPath == path).Select(s => s.FileKey).SingleOrDefaultAsync(ct);

    /// <summary>这个位置上登记着的，在这个时刻之后又去看过的话，那时看到的是哪个文件。没有登记、没有再看过的为空。</summary>
    internal async Task<string?> FindSeenSinceAsync(string path, long moment, CancellationToken ct) =>
        await _dbContext.MediaSources.Where(s => s.FullPath == path).Select(s => new { s.Id, s.FileKey }).SingleOrDefaultAsync(ct) is { } source && _discovery.FindSight(source.Id)?.Moment > moment ? source.FileKey : null;

    /// <summary>补扫时查登记过的路径，值是不用再识别。上次因为存储读不到而没识别的还要识别，补扫就是因为存储恢复了。</summary>
    internal async Task<Dictionary<string, bool>> FindSettledAsync(IReadOnlyCollection<string> paths, CancellationToken ct)
    {
        var known = await _dbContext.MediaSources.AsNoTracking().Where(s => paths.Contains(s.FullPath))
            .Select(s => new { s.FullPath, s.SiteFailures }).ToListAsync(ct);
        return known.ToDictionary(s => s.FullPath, s => s.SiteFailures?.Any(f => f.IsStorage) != true);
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
