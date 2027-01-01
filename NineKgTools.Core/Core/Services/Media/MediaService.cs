using System.Diagnostics;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Audio;
using NineKgTools.Core.Models.Media.Game;
using NineKgTools.Core.Models.Media.Picture;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Models.Media.Text;
using NineKgTools.Core.Models.Media.Video;
using NineKgTools.Core.Services.Categories;
using NineKgTools.Core.Services.Favorites;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Images;
using NineKgTools.Core.Services.Media.Audio;
using NineKgTools.Core.Services.Media.Game;
using NineKgTools.Core.Services.Media.Picture;
using NineKgTools.Core.Services.Media.QueryParameters;
using NineKgTools.Core.Services.Media.Text;
using NineKgTools.Core.Services.Media.Video;
using NineKgTools.Core.Services.Source;
using NineKgTools.Core.Services.Tags;
using NineKgTools.Core.Services.Vectors;
using NineKgTools.Utils;
using Microsoft.EntityFrameworkCore;
using Serilog;
using X.PagedList;
using X.PagedList.Extensions;

namespace NineKgTools.Core.Services.Media;

public partial class MediaService
{
    private readonly MediaVectorIndex _index;
    private readonly MediaDbContext _dbContext;
    private readonly SourceService _sourceService;
    private readonly TagService _tagService;
    private readonly CategoryService _categoryService;
    private readonly FavoriteService _favoriteService;
    private readonly GameMediaService _gameMediaService;
    private readonly AudioMediaService _audioMediaService;
    private readonly VideoMediaService _videoMediaService;
    private readonly PictureMediaService _pictureMediaService;
    private readonly TextMediaService _textMediaService;
    private readonly ImageService _imageService;
    private readonly CreatorService _creatorService;
    private readonly StorageProbe _storage;

    public MediaService(MediaVectorIndex index, MediaDbContext dbContext,
        SourceService sourceService, TagService tagService,
        CategoryService categoryService, FavoriteService favoriteService,
        GameMediaService gameMediaService, AudioMediaService audioMediaService,
        VideoMediaService videoMediaService, PictureMediaService pictureMediaService,
        TextMediaService textMediaService, ImageService imageService, CreatorService creatorService, StorageProbe storage)
    {
        _index = index;
        _dbContext = dbContext;
        _sourceService = sourceService;
        _tagService = tagService;
        _categoryService = categoryService;
        _favoriteService = favoriteService;
        _gameMediaService = gameMediaService;
        _audioMediaService = audioMediaService;
        _videoMediaService = videoMediaService;
        _pictureMediaService = pictureMediaService;
        _textMediaService = textMediaService;
        _imageService = imageService;
        _creatorService = creatorService;
        _storage = storage;
    }

    public async Task<MediaBase?> GetMediaAsync(int id)
    {
        var media = await _dbContext.Medias
            .Include(m => m.Circle)
            .Include(m => m.Tags)
            .Include(m => m.Category)
            .Include(m => m.Favorites)
            .Include(m => m.Source)
            .Include(m => m.Poster)
            .Include(m => m.Pictures)
            .Include(m => m.RelatedMedias).ThenInclude(r => r.Poster)
            .Include(m => m.RelatedMedias).ThenInclude(r => r.Category)
            .Include(m => m.Creators)
            .FirstOrDefaultAsync(m => m.Id == id);

        if (media == null) return media;
        // 根据媒体类型加载具体子类的特定数据
        switch (media)
        {
            case VideoMedia videoMedia:
                await LoadVideoMediaDetails(videoMedia);
                break;
            case AudioMedia audioMedia:
                await LoadAudioMediaDetails(audioMedia);
                break;
            case GameMedia gameMedia:
                await LoadGameMediaDetails(gameMedia);
                break;
            case PictureMedia pictureMedia:
                await LoadPictureMediaDetails(pictureMedia);
                break;
            case TextMedia textMedia:
                await LoadTextMediaDetails(textMedia);
                break;
        }

        return media;
    }

    /// <summary>
    /// 获取简化的媒体信息，仅包含SimpleMediaCard所需的属性
    /// </summary>
    /// <param name="id">媒体ID</param>
    /// <returns>包含基本信息的媒体对象</returns>
    public async Task<MediaBase?> GetSimpleMediaAsync(int id)
    {
        var media = await _dbContext.Medias
            .AsNoTracking()
            .Include(m => m.Category)
            .Include(m => m.Poster)
            .FirstOrDefaultAsync(m => m.Id == id);

        return media;
    }

    /// <summary>
    /// 获取MediaCard所需的媒体信息（包含Circle、Category、Poster、Rating）
    /// </summary>
    /// <param name="id">媒体ID</param>
    /// <returns>包含卡片显示所需信息的媒体对象</returns>
    public async Task<MediaBase?> GetMediaForCardAsync(int id)
    {
        var media = await _dbContext.Medias
            .AsNoTracking()
            .Include(m => m.Category)
            .Include(m => m.Poster)
            .Include(m => m.Circle)
            .FirstOrDefaultAsync(m => m.Id == id);

        return media;
    }

    /// <summary>
    /// 获取分页的 Media 列表，支持多种过滤和排序方式
    /// </summary>
    /// <param name="parameters">查询参数</param>
    /// <returns>分页的 Media 列表</returns>
    public IPagedList<MediaBase> GetPagedMediaList(MediaQueryParameters parameters)
    {
        // 构建基础查询
        var query = _dbContext.Medias
            .AsNoTracking()
            .Include(m => m.Circle)
            .Include(m => m.Tags)
            .Include(m => m.Category)
            .Include(m => m.Favorites)
            .Include(m => m.Source)
            .Include(m => m.Poster)
            .Include(m => m.Pictures)
            .Include(m => m.RelatedMedias)
            .AsQueryable();

        // 应用过滤规范
        var filterSpec = new MediaFilterSpecification(parameters);
        query = filterSpec.Apply(query);

        // 应用排序规范（收藏时间排序需要 MediaFavorite 连接表做关联子查询）
        var sortSpec = new MediaSortSpecification(
            parameters.SortOption,
            favoriteLinks: _dbContext.MediaFavorites.AsNoTracking(),
            favoriteNames: parameters.FavoriteNames);
        query = sortSpec.Apply(query);

        // 使用 X.PagedList 进行分页
        return query.ToPagedList(parameters.PageNumber, parameters.PageSize);
    }

    /// <summary>
    /// 批量添加或更新媒体信息
    /// </summary>
    /// <param name="medias"></param>
    /// <returns></returns>
    public async Task<IEnumerable<MediaBase?>> AddOrUpdateMediaAsync(IEnumerable<MediaBase> medias)
    {
        var results = new List<MediaBase?>();
        foreach (var media in medias)
            results.Add(await AddOrUpdateMediaAsync(media));
        return results;
    }

    /// <summary>
    /// 添加或更新媒体信息
    /// </summary>
    /// <param name="media"></param>
    /// <returns></returns>
    public async Task<MediaBase?> AddOrUpdateMediaAsync(MediaBase media) =>
        (await ImportAsync(media, ImportOrigin.Unknown, _ => false, null, CancellationToken.None)).Media;

    /// <param name="Media">写入后的媒体。</param>
    /// <param name="Moved">不为空时没有新建记录：库里已有的同一作品跟随到了新路径。</param>
    /// <param name="Removal">新入库的才有，说的是刚写进去的样子。</param>
    internal sealed record ImportResult(MediaBase Media, MovedWork? Moved, MediaRemoval? Removal = null);

    /// <param name="isSeparate">用户是不是明确要和库里的这一部分开，另存一份。</param>
    /// <param name="acceptedFile">文件在识别之后换过，用户核对过现在的这个还是这部作品。只认他核对的那个，之后又变了就要重新核对。</param>
    internal async Task<ImportResult> ImportAsync(MediaBase media, ImportOrigin origin, Func<int, bool> isSeparate,
        string? acceptedFile, CancellationToken cancellationToken)
    {
        MediaBase saved;
        CheckedFile? last = null; // 最后一次核对的时候看到的
        MediaRemoval? removal = null; // 新入库的才有
        MovedWork? followed = null; // 库里原来的那一部跟过来的才有
        // 探测文件系统放在写事务之前，而且都有时限。路径可能在响应很慢甚至挂起的网络盘上，
        // 不能占着数据库写锁等它，也不能让整批入库停在这一项。
        var source = media.Source ?? throw new ArgumentException("媒体缺少来源", nameof(media));
        MovedCandidate? movedCandidate = null;
        string? fileKey = null, entryKey = null, recorded = null;
        string? player = null, playerKey = null;
        long? size = null;
        // 已入库的作品只补资料，不用文件，存储没接上时也可以更新。
        if (source.Revision?.MediaId == null)
        {
            var isManual = origin == ImportOrigin.Manual;
            var before = await CheckFileAsync(source, source.EntryFilePath, acceptedFile, isManual, isFinal: false, cancellationToken);
            movedCandidate = await FindMovedCandidateAsync(media, isSeparate, before.File.Identity, cancellationToken);
            var entry = movedCandidate == null ? source.EntryFilePath : movedCandidate.Entry;
            // 选在外面的（播放器），选的时候没能记下是哪个文件的现在记，挪过来之后又选过的用刚选的。它可能在另一块没有接上的存储上，读不到也照样入库
            var here = await _dbContext.MediaSources.AsNoTracking().SingleOrDefaultAsync(s => s.FullPath == source.FullPath, cancellationToken);
            player = movedCandidate != null && here is { HasChosenEntry: true, EntryFilePath: not null } ? here.EntryFilePath : entry;
            if (!string.IsNullOrEmpty(player) && !SourcePresence.IsInside(source.FullPath, player) && !new[] { here, movedCandidate?.Former.Source }.Any(known => known?.EntryFilePath == player && known.EntryFileKey != null))
                playerKey = await _sourceService.ReadEntryKeyAsync(player, cancellationToken);
            recorded = await _dbContext.MediaSources.AsNoTracking().Where(s => s.FullPath == source.FullPath).Select(s => s.FileKey).SingleOrDefaultAsync(cancellationToken);
            source.FileKey = SeenFile.KeepDoubt(_sourceService.KeepDoubt(source.FullPath, source.FileKey, _sourceService.FindMoment(source)), recorded); // 别的窗口里已经看出换过的
            // 确认是不是移动时可能等了很久，开始写之前从头再核对一遍，这期间换掉的不能用原来的资料入库
            var now = last = await CheckFileAsync(source, entry, acceptedFile, isManual, isFinal: true, cancellationToken, recorded, movedCandidate);
            // 还是那一个就行，正在往里写的大小会变
            if (now.File with { Stamp = before.File.Stamp } != before.File || now.Entry != (movedCandidate == null ? before.Entry : movedCandidate.EntryFile)) throw new MediaConflictException(JustChanged);
            entryKey = (player == entry ? playerKey : null) ?? now.Entry?.File?.ToString();
            // 入库之后改名、移动时靠它认出来。用刚刚核对过的那一份，没有记过的用识别时读到的内容。之后不能再读，这时换上来的没有核对过
            fileKey = SeenFile.Follow(SeenFile.Trust(now.Seen) ?? (source.Content is { } read ? SeenFile.Describe(now.File.Identity, read) : null), now.Keys);
            size = now.Size ?? SeenFile.ReadSize(fileKey);
            media.Size = size ?? media.Size;
        }
        var others = await _sourceService.EnsureNotKnownAsync(source.FullPath, cancellationToken, source.Distinct, source.FileKey);
        // SQLite 写事务覆盖来源查询、子类型和关联写入、批准待入库记录的整个过程。
        LibraryConflict? conflict = null;
        await using (var transaction = await _dbContext.Database.BeginTransactionAsync(cancellationToken))
        {
            try
            {
                var current = await _sourceService.FindMediaSourceAsync(source);
                var pending = current == null ? null : await _dbContext.PendingIdentifications
                    .SingleOrDefaultAsync(p => p.MediaSourceId == current.Id, cancellationToken);
                _sourceService.ValidateSnapshot(source, current, pending);
                if (pending != null) PendingIdentificationService.EnsureReadable(pending);
                var used = pending == null ? null : new UsedCandidate(pending, current!.FileKey, _sourceService.KeepSaved(current.Id));
                // 核对之后监控又更新过来源上记着的，那时看到的比刚才核对的新。别的窗口里看出换过的，还没有登记过、那边写不进库里的只在内存里
                if (recorded != null && current is { MediaBase: null } && current.FileKey != recorded || last != null && _sourceService.FindDoubt(source.FullPath, last.Known, last.Look) != null) throw new MediaConflictException(JustChanged);
                if (movedCandidate == null) _sourceService.EnsureNotDismissed(source, isKnown: current != null);
                if (current == null && movedCandidate == null) await _sourceService.EnsureNotBeingRenamedAsync(source.FullPath, cancellationToken);
                if (current == null) await _sourceService.EnsureNotKnownAsync(source.FullPath, cancellationToken, others);
                if (movedCandidate is { } candidate &&
                    await ConfirmMovedAsync(candidate, media, current, cancellationToken) is { Source: { } old } moved)
                {
                    var chosen = current is { HasChosenEntry: true, EntryFilePath: not null } ? current : null; // 挪过来之后登记过、又给它选过入口的，用刚选的
                    var (before, there) = (SourcePlace.Of(old, moved), (current ?? source).Copy());
                    there.EntryFileKey = (current ?? source).EntryFileKey;
                    old.FileKey = fileKey;
                    // 选在外面的没有跟着走，还是选的那一个。跟着走的、在原来的位置上的可能已经是另一部作品的，不能就此记成选的是它
                    old.EntryFileKey = chosen != null ? chosen.EntryFileKey ?? (chosen.EntryFilePath == player ? playerKey : null)
                        : candidate.Entry == old.EntryFilePath ? old.EntryFileKey ?? entryKey
                        : string.Equals(Path.GetFileName(candidate.Entry), Path.GetFileName(old.EntryFilePath), StringComparison.OrdinalIgnoreCase) ? FollowEntry(old.EntryFileKey, entryKey) : entryKey;
                    moved.Size = size ?? moved.Size;
                    await _sourceService.RelinkAsync(old, current, source, chosen?.EntryFilePath ?? candidate.Entry, cancellationToken);
                    followed = new MovedWork(old.Id, moved.Id, before, SourcePlace.Of(old, moved), there, candidate.Former) { Used = used };
                    saved = moved;
                }
                else if (current?.MediaBase == null && (conflict = await FindTitleConflictAsync(media.Title, 0, cancellationToken)) != null)
                {
                    saved = media;
                }
                else
                {
                    var isNew = current?.MediaBase == null;
                    saved = await SaveMediaAsync(media, origin, current, fileKey, entryKey);
                    if (isNew) removal = new MediaRemoval(saved, await ReadRemovalVersionAsync(saved)) { Used = used };
                    if (pending != null)
                    {
                        _dbContext.PendingIdentifications.Remove(pending);
                        await _dbContext.SaveChangesAsync(cancellationToken);
                    }
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (conflict == null)
                {
                    if (saved.Source is { } registered) _sourceService.RecordSaved(registered, source.Sight);
                    await transaction.CommitAsync(cancellationToken);
                }
            }
            catch
            {
                _imageService.DiscardDeferredImages();
                _dbContext.ChangeTracker.Clear();
                throw;
            }
        }

        // 同名时没有写入任何内容。原位置可能在没有答复的网络盘上，释放写锁之后再去看。
        if (conflict != null)
        {
            _dbContext.ChangeTracker.Clear();
            var location = conflict.Path == null
                ? SourceLocation.Present : await _sourceService.CheckLocationAsync(conflict.Path, cancellationToken, patient: true);
            throw new MediaConflictException(conflict.Describe(location)) { Existing = conflict };
        }

        var replaced = last != null && (removal != null || followed != null) ? await FindReplacedAsync(source, last, followed?.Former) : null;
        if (followed != null)
        {
            Log.Information("来源已移动，原记录跟随到新路径，媒体 ID {MediaId}: {OldPath} -> {NewPath}",
                saved.Id, followed.From.FullPath, saved.Source!.FullPath);
            return new ImportResult(saved, followed with { Replaced = replaced });
        }
        if (removal != null) removal.Replaced = replaced;

        // 派生资源失败不能重试已经提交的入库操作。
        await _imageService.StoreDeferredImagesAsync(allowNetwork: !media.CacheOnly);
        if (!media.CacheOnly) await _index.AfterCommitAsync(saved.Id);
        return new ImportResult(saved, null, removal);
    }

    private const string JustChanged = "要入库的文件刚刚变化过，没有入库。请稍后再试。";

    /// <param name="Title">库里的那一部叫什么。</param>
    /// <param name="Entry">原记录跟随到新路径后使用的入口文件，已在磁盘上核对过；没有可用的为 null。</param>
    /// <param name="EntryFile">核对时看到的是哪个文件，见 <see cref="ReadEntry"/>。</param>
    private sealed record MovedCandidate(int MediaId, string Title, FormerWork Former, string? Entry, EntryFile? EntryFile);

    /// <summary>文件夹里的入口文件，不在了时 File 为空。单个文件的来源就是它自己，不另外记。选在外面的见 <see cref="SourceService.ReadEntryKeyAsync"/>。</summary>
    private sealed record EntryFile(FileMark? File);

    private EntryFile? ReadEntry(MediaSource source, string? path) =>
        source.IsFolder && path is { Length: > 0 } && SourcePresence.IsInside(source.FullPath, path) ? new(FileMark.Read(path, _storage.Inspect)?.TakePrint(path)) : null;

    /// <summary>入库的时候入口记成哪一个。还是选的那一个的，记现在的样子。换过的、现在读不到的照选的时候记下的，以后才看得出来它不是选的那一个。两个游戏的启动程序可能一模一样，标识说得清是另一个的也算换过。</summary>
    private static string? FollowEntry(string? recorded, string? now) =>
        FileMark.Parse(recorded) is { } chosen && (FileMark.Parse(now) is not { } file || !file.IsSame(chosen) || FileIdentity.IsSurelyAnother(chosen.Identity, file.Identity)) ? recorded : now;

    /// <param name="File">现在看到的来源。</param>
    /// <param name="Entry">现在看到的入口文件。</param>
    /// <param name="Seen">核对时用的是哪一份记录。较早留下的候选没有记过，是现在看到的。</param>
    /// <param name="Size">用户认定的是换上来的那一份时，它一共多大。</param>
    private sealed record CheckedFile(FoundFile File, EntryFile? Entry = null, string? Seen = null, long? Size = null)
    {
        /// <summary>最后一次核对的时候在这里的是什么，写进去之后马上再看一眼，和它比。</summary>
        public FilesService.Look? Look { get; init; }

        /// <summary>核对花的时间比平时等的还长。存储有答复，只是慢，写进去之后也要有耐心地等。</summary>
        public bool IsSlow { get; init; }

        /// <summary>同上，入库的时候照它记下。</summary>
        public PlaceKeys Keys { get; init; }

        /// <summary>同 <see cref="Seen"/>，标识还是以前记着的。那时别的窗口里看出换过没有是照它看的，之后再看也要照它：标识换过的和那边记着的对不上，每次都会说刚刚变化过。</summary>
        public string? Known { get; init; }
    }

    /// <summary>
    /// 最后一次核对之后、写进去之前的那一下换成了另一个的，入库的说的就不是现在在这里的了。写事务一提交就看，封面还没有下载，之后再变的是入了库以后的事。
    /// 多数时候还是核对时的那一个，看一眼就够了，看上去变过的照入库之前的办法再核对一遍。用户核对过的（他点头的只是那一份，专辑里别的几首换过了也不是）、看出换过一次的、库里原来的那一部跟过来的（带着收藏，不能跟错）每次都核对。
    /// 要比内容的样本、核对时还读得了、这时却读不了的，说不清是不是那一下换上来的：别的程序只是看一眼的马上就让开了，一直占着的当作换过，读得了再入库。
    /// 不在了的、存储没有答复、报错、读不到标识了的也是说不清，隔一会儿再看几次，还不行就当作换过，接上了再入库。平时等得不久，不让用户等着；最后一次核对的时候就很慢的，有耐心地等。
    /// 看完之后再看一眼这期间别的窗口里有没有看出换过，有的话整个再比一遍。
    /// </summary>
    /// <param name="former">跟过来的是库里原来的哪一部，不是的为空。</param>
    /// <returns>核对的时候在这里的是什么。没有换的为空。</returns>
    private async Task<FilesService.Look?> FindReplacedAsync(MediaSource source, CheckedFile last, FormerWork? former)
    {
        var (path, seen) = (source.FullPath, last.Seen);
        for (var tries = 1; ; tries++)
        {
            Exception? reason = null;
            try
            {
                var (answered, now) = await _storage.ReadAsync(path, () => _storage.Inspect(path) is var found && IsLast(found) ? null : found, patient: last.IsSlow);
                if (answered && now == null)
                    if (IsJustDoubted()) continue;
                    else return null;
                if (now is { State: PathState.Present })
                {
                    (answered, var isReplaced) = await _storage.ListAsync(path, () =>
                    {
                        if (now.IsFolder != source.IsFolder) return true;
                        _storage.EnsureIdentified(last.Look!.Main, now, path, seen);
                        return _storage.IsReplaced(seen, former, source, now.Identity);
                    });
                    if (answered && isReplaced) return last.Look! with { Whole = SeenFile.HasToBeWhole(seen) ? seen : null };
                    if (answered)
                        if (IsJustDoubted()) continue;
                        else return null;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { reason = ex; }
            if (tries >= 5)
            {
                Log.Information(reason, "入库之后读不到内容，看不出还是不是核对时的那一个: {Path}", path);
                return last.Look! with { IsUnread = true };
            }
            await Task.Delay(200);
        }

        bool IsJustDoubted()
        {
            if (_sourceService.FindDoubt(path, seen, last.Look) is not { } doubted) return false;
            seen = doubted;
            return true;
        }

        // 取过样本的，大小和时间一点没有变也可能是碰巧一样长的另一个，要再读一遍才知道，不能算在这一眼里：挂载的云盘可能要好几秒。
        // 要整个都一样才算的，文件夹里别的也要看，单个文件标识证明得了、也没有改写过才算。正文不是它的、有的放在另一块存储上的，它没有变也说明不了什么
        bool IsLast(FoundFile now) => former == null && now.State == PathState.Present && now.IsFolder == source.IsFolder && last.Look!.Main is { State: PathState.Present } main && _storage.InspectMain(now, path, seen) is { State: PathState.Present } it &&
            (SeenFile.HasToBeWhole(seen) ? !now.IsFolder && it.Stamp == main.Stamp && FileIdentity.IsSurelySame(main.Identity, it.Identity)
                : !SeenFile.HasBodyBeside(seen) && !SeenFile.HasApart(seen) && (FileIdentity.IsSurelySame(main.Identity, it.Identity) || it == main && SeenFile.ReadSample(seen) is null or ""));
    }

    /// <summary>要入库的还是识别时的那个，或者用户核对过的那个。不是的话说明原因，不入库。</summary>
    /// <param name="isManual">资料是用户自己填的，来源上记着的是打开表单时看到的文件。</param>
    /// <param name="isFinal">核对完就要写入了，要写入的都在这一次里读好。</param>
    /// <param name="recorded">来源上现在记着的。重新识别过的，记着的是以前的；页面打开之后监控看到它写完了的，记着的比页面上的新。所以看哪一份记得准。记的是以前叫这个名字的另一个的，不能用。</param>
    /// <param name="former">库里原来的那一部要跟过来的。核对它原来的位置可能等了很久，这里的又换过了，所以和它对不对得上也照这一次读到的看。</param>
    private async Task<CheckedFile> CheckFileAsync(MediaSource source, string? entry, string? acceptedFile, bool isManual, bool isFinal, CancellationToken ct, string? recorded = null, MovedCandidate? former = null)
    {
        var startedAt = Stopwatch.GetTimestamp();
        var (now, change, isAnother) = await ReadFileAsync<(CheckedFile, string? Change, bool IsAnother)>(source, () =>
        {
            var (found, moment) = (new FoundFile(PathState.Unknown, source.IsFolder, null), _sourceService.FindMoment(source));
            try
            {
                // 先读内容再核对。反过来的话，核对之后换上来的没有人看过，它的大小却会记到用户认定的这一份上
                var content = isFinal && (acceptedFile != null || source is { FileKey: null, Content: null }) ? _storage.DescribeWithIdentity(source.FullPath, isWhole: acceptedFile != null, acceptedFile).Content! : null;
                found = _storage.Inspect(source.FullPath);
                if (found.State != PathState.Present || found.IsFolder != source.IsFolder) return (new(found), null, false);
                if (former != null)
                {
                    var (its, isIt) = former.Former.FindIn(source, found.Identity, _storage);
                    if (!isIt || its != former.Entry || ReadEntry(source, its) != former.EntryFile) throw new MediaConflictException(JustChanged);
                }
                var seen = source.FileKey ?? SeenFile.Describe(found.Identity, content);
                if (acceptedFile != null)
                {
                    if (content is { IsPartial: true }) throw new IOException("没能读全里面的内容");
                    var accepted = Remember(SeenFile.Accept(acceptedFile), content?.Size); // 标识先读好再核对，核对的时候又换上来的，写进去之后才看得出来
                    // 用户核对过的，只认他看着的那一份。和最初的那个长得一样也不行，除非能证明就是它又放了回来，里面的也都没有变，写进去之后再看的时候也要这样
                    var isStill = _storage.IsStill(acceptedFile, found.Identity, source.FullPath, content);
                    if (isStill || !_storage.IsBack(source.FileKey, found.Identity, source.FullPath, content))
                        return (accepted, isStill ? null : "你核对之后，这个位置的内容又变了，没有入库。请再核对一次还是不是这部作品。", true);
                    seen = SeenFile.Accept(seen);
                }
                if (recorded != null && source.FileKey != null && recorded != seen && SeenFile.IsStill(recorded, found.Identity, source.FullPath, _storage.Inspect) &&
                    SeenFile.IsMoreAccurate(recorded, seen, new(source.FullPath, source.IsFolder))) seen = recorded;
                // 换过一次的事也要跟着。写事务里照这一份再看一次，见 CheckedFile.Known，这里先看过，不会每次都到那时候才说刚刚变过
                seen = _sourceService.KeepDoubt(source.FullPath, SeenFile.Inherit(seen, former?.Former.Source.FileKey), moment);
                var it = Remember(seen);
                // 文件夹还是库里的那一个，里面的可能都换过了。FAT 上单个文件的标识、大小和时间都一样的，内容也可能和取过的样本不一样。用户没有看着现在的内容点过头的，收藏不能不说一声就跟到新的内容上
                if (former?.Former.Source is { FileKey: var known, IsFolder: var isFolder } && isFolder == source.IsFolder && !SeenFile.WasAccepted(source.FileKey) &&
                    _storage.FindReplacement(known, found.Identity, source.FullPath, "入库") is { } difference)
                    return (it, $"库里的“{former.Title}”移到了这里，但是{difference}，没有入库。请核对还是不是这部作品，是的话原来的记录会跟过来。", FindReplacement() != null);
                return (it, FindReplacement() is { } replacement
                    ? $"{replacement}，没有入库。" + (isManual ? "填写的内容都还在，请核对还是不是这部作品，是的话再提交一次。" : "请核对还是不是这部作品。") : null, _storage.FindDetached(source.FileKey, source.FullPath) == null); // 里面单独挂载的可能没有接上，说不清的不记成换过，接回来还是它

                string? FindReplacement() => FindIn(source.FileKey) ?? (SeenFile.HasToBeWhole(seen) && !SeenFile.HasToBeWhole(source.FileKey) ? FindIn(seen) : null);
                string? FindIn(string? one) => _storage.FindReplacement(one, found.Identity, source.FullPath, isManual ? "填写" : "识别", isQuick: !isFinal);
            }
            catch (DetachedStorageException ex)
            {
                Log.Warning(ex, "没能核对要入库的内容: {Path}", source.FullPath);
                var (fact, advice) = DetachedStorageException.Explain(ex.Name);
                throw new MediaConflictException($"{fact}，没有入库。{advice}。");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warning(ex, "没能核对要入库的内容: {Path}", source.FullPath);
                return (new(found with { State = PathState.Unknown }), null, false);
            }

            CheckedFile Remember(string? seen, long? size = null)
            {
                if (!isFinal) return new CheckedFile(found, ReadEntry(source, entry), seen, size);
                var (keys, known) = (_storage.ReadKeys(source.FullPath, seen, found.Identity, source.FullPath, isKnown: true).Keys, seen);
                seen = SeenFile.Renew(seen, keys, () => _storage.DescribeWithIdentity(source.FullPath, SeenFile.HasToBeWhole(seen), seen).Content is { IsPartial: false } now ? now : throw new UnreadableContentException(source.FullPath));
                return new CheckedFile(found, ReadEntry(source, entry), seen, size)
                {
                    Look = new(null, File: found, HasOneName: FileIdentity.HasOneName(source.FullPath), IsFirm: _storage.IsFirm(source.FullPath, found.Identity))
                    {
                        Main = _storage.InspectMain(found, source.FullPath, seen) is { } main && SeenFile.IsLargest(seen, main) ? main : null,
                        Whole = SeenFile.HasToBeWhole(seen) ? seen : null,
                        Moment = moment
                    },
                    Keys = keys,
                    Known = known
                };
            }
        }, ct, list: true);
        EnsureFound(source, now.File);
        if (change != null) await ReportReplacedAsync(source, change, isAnother, ct);
        return now with { IsSlow = Stopwatch.GetElapsedTime(startedAt) > _storage.Limit };
    }

    /// <summary>不入库，请用户核对。记下现在是哪个文件，他看到说明之后核对的就是它。这时又读不到了，等能读到再说。</summary>
    /// <param name="isAnother">见 <see cref="MediaConflictException.IsAnother"/>。</param>
    private async Task ReportReplacedAsync(MediaSource source, string notice, bool isAnother, CancellationToken ct)
    {
        if (isAnother) _sourceService.RecordReplaced(source); // 看清楚要花时间，别的窗口里这时也要知道
        var seen = await _storage.SeeClearlyAsync(source.FullPath, ct);
        throw new MediaConflictException(seen == null ? Unreadable : notice) { IsAnother = isAnother, IsFileReplaced = seen != null, FoundFile = seen };
    }

    /// <summary>要入库的文件自己也可能在没有答复的存储上，这时不入库。</summary>
    /// <param name="list">可能要列出文件夹里的全部文件。</param>
    private async Task<T> ReadFileAsync<T>(MediaSource source, Func<T> read, CancellationToken ct, bool list = false)
    {
        var (answered, value) = list ? await _storage.ListAsync(source.FullPath, read, ct) : await _storage.ReadAsync(source.FullPath, read, ct, patient: true);
        return answered ? value! : throw new MediaConflictException("这个作品所在的存储没有答复，没有入库。请恢复连接后重试。");
    }

    /// <summary>要入库的已经不在那里了，写进去之前和刚刚写进去的时候都这样说。</summary>
    internal const string NotFound = "找不到要入库的文件，没有入库。请先看看它所在的存储有没有接上；确实移走或删除了，就从待处理列表移除。";

    private const string Unreadable = "暂时读不到要入库的文件，没有入库。请检查它所在的存储有没有接上、有没有访问权限、是不是别的程序正占着，再重试。";

    /// <summary>存储断开后挂载点往往还在，只是里面空了，系统会马上回答找不到。这时入库会留下一条打不开的记录，候选也没有了。</summary>
    private static void EnsureFound(MediaSource source, FoundFile file)
    {
        if (file.State == PathState.Missing)
            throw new MediaConflictException(NotFound);
        if (file.State == PathState.Unknown)
            throw new MediaConflictException(Unreadable);
        if (file.IsFolder != source.IsFolder)
            throw new MediaConflictException($"这个位置识别时是{Kind(source.IsFolder)}，现在是{Kind(file.IsFolder)}，没有入库。" + Rematch) { IsAnother = true };
    }

    private const string Rematch = "请重新匹配，确认还是不是这部作品。";
    private static string Kind(bool isFolder) => isFolder ? "文件夹" : "文件";

    /// <summary>
    /// 程序没在运行时被改名或移动的来源，会以新路径再次被识别。库里已有同一作品、
    /// 原路径缺失且文件系统身份匹配时，稍后在写事务里让它跟随到新路径，
    /// 不再报标题冲突，也不另建重复记录。这里只读数据库并探测文件系统，不做任何修改。
    /// </summary>
    /// <returns>里面的内容有没有换过还没有看，开始写之前和最后一次核对一起看，见 <see cref="CheckFileAsync"/>。</returns>
    /// <exception cref="MediaConflictException">就是库里那个文件，但原位置读不到，还不能确认是移动。</exception>
    private async Task<MovedCandidate?> FindMovedCandidateAsync(MediaBase media, Func<int, bool> isSeparate, string? identity, CancellationToken ct)
    {
        var source = media.Source;
        if (media.Id != 0 || source == null || identity == null)
            return null;

        // 没有作品页就无从认定是哪一部作品，按原流程入库或提示标题冲突。
        if (WorkPage(media) is not { } page) return null;
        var ids = await _sourceService.FindMediaIdsByLinkAsync(page, ct);
        if (ids.Count == 0) return null;

        // 用不跟踪的副本筛选，绝大多数入库不会命中，不能让无关的媒体留在本次写入的上下文里。
        var candidates = await _dbContext.Medias.AsNoTracking().Include(m => m.Source)
            .Where(m => ids.Contains(m.Id)).ToListAsync(ct);
        MovedCandidate? match = null;
        foreach (var candidate in candidates.Where(m => m.Source?.FileKey != null && IsSameWorkElsewhere(m, media)))
        {
            var old = candidate.Source!;
            var former = new FormerWork(old, old.EntryFilePath is { Length: > 0 } chosen ? await SourceService.AlignEntryAsync(_storage, old.FullPath, chosen, ct, source.FullPath, old.EntryFileKey) : null);
            // 先比较文件，这一步不碰原位置。挂载点即使只剩占位文件也能列举，但同作品的另一份拷贝不具备原文件的身份。
            var (entry, entryFile, sameObject) = await ReadFileAsync(source, () =>
            {
                try
                {
                    var (its, isIt) = former.FindIn(source, identity, _storage);
                    return (its, ReadEntry(source, its), isIt);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) // 看不出是不是它，不能当成是，也不能另存一份
                {
                    Log.Information(ex, "没能核对是不是库里原来的那一部: {Path}", source.FullPath);
                    EnsureFound(source, new(PathState.Unknown, source.IsFolder, identity));
                    throw;
                }
            }, ct);
            if (!sameObject) continue;

            var location = await _sourceService.CheckLocationAsync(old.FullPath, ct, patient: true);
            if (location == SourceLocation.Unavailable && !isSeparate(candidate.Id))
            {
                // 读不到时不能当成移动，也不能另存一份，否则存储恢复后同一个文件会有两条记录。
                var existing = new LibraryConflict(candidate.Id, candidate.Title, old.FullPath);
                throw new MediaConflictException(existing.DescribeSameFile(media.Title)) { Existing = existing };
            }
            if (location != SourceLocation.Missing) continue;
            if (match != null) return null;
            match = new MovedCandidate(candidate.Id, candidate.Title, former, entry, entryFile);
        }
        return match;
    }

    /// <summary>
    /// 在写事务里复核事务外选出的原记录：它还在、仍登记在同一个旧路径上、仍是同一作品，新路径也还没有被别的媒体占用。
    /// 这里不再碰文件系统。
    /// </summary>
    private async Task<MediaBase?> ConfirmMovedAsync(MovedCandidate candidate, MediaBase media,
        MediaSource? current, CancellationToken ct)
    {
        if (current?.MediaBase != null) return null;
        var existing = await _dbContext.Medias.Include(m => m.Source)
            .SingleOrDefaultAsync(m => m.Id == candidate.MediaId, ct);
        var original = candidate.Former.Source;
        if (existing?.Source is not { } source || source.Id != original.Id || source.FullPath != original.FullPath ||
            source.FileKey != original.FileKey || source.EntryFileKey != original.EntryFileKey ||
            source.EntryFilePath != original.EntryFilePath || !IsSameWorkElsewhere(existing, media))
            throw new MediaConflictException("原来源或入口已变化，请重新识别。");
        return existing;
    }

    /// <summary>
    /// 作品在识别站点上自己的页面。各站点都把它放在第一个链接，地址由站点和作品 ID 组成
    /// （例如 store.steampowered.com/app/730、bgm.tv/subject/22905），库里的记录靠它认定是哪一部作品。
    /// </summary>
    private static Uri? WorkPage(MediaBase media) => media.Links.FirstOrDefault();

    // 同类型、登记在另一个路径上，并且作品页相同，才是同一作品。
    // 标题和官网等其余链接会被不同的作品共用（同一工作室的系列作、同名的重制版），
    // 作品页不同或缺失时一律不接管原记录：原关联保持不变，后续按标题冲突提示，由用户处理。
    private static bool IsSameWorkElsewhere(MediaBase existing, MediaBase incoming) =>
        existing.GetType() == incoming.GetType() && existing.Source is { } old &&
        !SourceDiscovery.PathComparer.Equals(old.FullPath, incoming.Source!.FullPath) &&
        WorkPage(incoming) is { } page && page.Equals(WorkPage(existing));

    private async Task<MediaBase> SaveMediaAsync(MediaBase media, ImportOrigin origin, MediaSource? dbSource,
        string? fileKey, string? entryKey)
    {
        var source = media.Source!;
        var existing = dbSource?.MediaBase;
        await CheckTitleAsync(media.Title, existing?.Id ?? 0);
        if (existing != null)
        {
            if (existing.GetType() != media.GetType())
                throw new MediaConflictException("来源已关联其他类型的媒体，已保留原记录。");

            if (source.Revision == null || source is { Id: > 0, InDatabase: false })
            {
                // 旧预览的重复确认不能按重新识别处理。
                if (existing.Title == media.Title) return existing;
                throw new MediaConflictException("该来源已由其他操作入库，请刷新后查看。");
            }

            // 只补齐预览和提交时都为空的字段。其他窗口新填入或刚清空的值均保留。
            var current = (await GetMediaAsync(existing.Id))!;
            if (source.FieldsAtRead is not { } original)
                throw new MediaConflictException("缺少原始资料，请重新识别后确认。");
            var fill = MediaRefresh.Present(media) & ~original & ~MediaRefresh.Present(current);
            current.Title = media.Title;
            if (fill.HasFlag(RefreshFields.ReleaseDate)) current.ReleaseDate = media.ReleaseDate;
            if (fill.HasFlag(RefreshFields.Summary)) current.Summary = media.Summary;
            if (fill.HasFlag(RefreshFields.SummaryTranslated)) current.SummaryTranslated = media.SummaryTranslated;
            if (fill.HasFlag(RefreshFields.Description)) current.Description = media.Description;
            if (fill.HasFlag(RefreshFields.DescriptionTranslated)) current.DescriptionTranslated = media.DescriptionTranslated;
            if (fill.HasFlag(RefreshFields.Size)) current.Size = media.Size;
            if (fill.HasFlag(RefreshFields.Rating)) current.Rating = media.Rating;
            if (fill.HasFlag(RefreshFields.Links)) current.Links = media.Links;
            if (fill.HasFlag(RefreshFields.AliasTitles)) current.AliasTitles = media.AliasTitles;
            if (fill.HasFlag(RefreshFields.Infos)) current.Infos = media.Infos;
            if (fill.HasFlag(RefreshFields.Poster))
                current.Poster = await _imageService.ResolveSharedAsync(media.Poster);
            if (fill.HasFlag(RefreshFields.Pictures))
                current.Pictures = await _imageService.ResolveGalleryAsync(media.Pictures, current.Id);
            dbSource!.MarkImported();
            await _dbContext.SaveChangesAsync();
            current.SiteValues = MediaFields.RecordFilled(current.SiteValues, current, fill, titleFromSite: current.Title == origin.SiteTitle);
            await _dbContext.SaveChangesAsync();
            return current;
        }

        if (media.Id != 0)
            throw new MediaConflictException("媒体来源已变更，请刷新后重试。");

        dbSource?.CorrectType(source);
        media.Source = dbSource ?? source.Copy();
        if (dbSource == null) media.Source.Id = 0;
        media.Source.FileKey = fileKey;
        if (media.Source.EntryFilePath == source.EntryFilePath) media.Source.EntryFileKey = FollowEntry(media.Source.EntryFileKey, entryKey); // 刚刚又改选了的，选的时候记下了是哪个文件
        media.Source.MarkImported();
        await UpdateMediaBaseInfoAsync(media);

        MediaBase saved = media.Category.TopCategory switch
        {
            TopCategory.Picture => await _pictureMediaService.AddOrUpdatePictureAsync((PictureMedia)media),
            TopCategory.Video => await _videoMediaService.AddOrUpdateVideoAsync((VideoMedia)media),
            TopCategory.Audio => await _audioMediaService.AddOrUpdateAudioAsync((AudioMedia)media),
            TopCategory.Game => await _gameMediaService.AddOrUpdateGameAsync((GameMedia)media),
            TopCategory.Text => await _textMediaService.AddOrUpdateTextAsync((TextMedia)media),
            _ => throw new MediaConflictException("请选择有效的媒体分类。")
        };
        if (origin.IsKnown)
        {
            // 关联和图片保存之后才有编号。
            saved.SiteValues = MediaFields.Record(saved, origin);
            await _dbContext.SaveChangesAsync();
        }
        return saved;
    }

    /// <summary>
    /// 判断媒体是否存在
    /// </summary>
    /// <param name="mediaSource">媒体源</param>
    /// <returns></returns>
    public async Task<bool> MediaExistAsync(MediaSource mediaSource)
    {
        return await _dbContext.Medias.AnyAsync(m =>
            m.Source != null && m.Source.FullPath == mediaSource.FullPath);
    }

    /// <summary>
    /// 按媒体源路径查找关联 Media 的 Id（若存在）。用于"手动添加"流程的重复检测：
    /// 当用户选中的路径已有入库媒体时，直接导航到对应详情页而不是重复建档。
    /// </summary>
    /// <param name="fullPath">媒体源完整路径</param>
    /// <returns>关联 Media 的 Id；若路径未关联任何 Media 则返回 null</returns>
    public async Task<int?> GetMediaIdByFullPathAsync(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
            return null;

        return await _dbContext.Medias
            .AsNoTracking()
            .Where(m => m.Source != null && m.Source.FullPath == fullPath)
            .Select(m => (int?)m.Id)
            .FirstOrDefaultAsync();
    }

    public Task RemoveMediaAsync(int id) => RemoveMediaAsync(id, confirmed: null);

    /// <param name="confirmed">用户确认移除的内容。不为空时，数据库里的记录必须和它一致。</param>
    internal async Task RemoveMediaAsync(int id, MediaRemoval? confirmed)
    {
        await using (var transaction = await _dbContext.Database.BeginTransactionAsync())
        {
            try
            {
                if (confirmed != null) await CheckRemovalAsync(confirmed);
                if (await DeleteAsync(id) is not { } media) return;
                if (media.Source is { } source) _sourceService.RecordDismissal(source, media); // 要在提交之前，见 SourceService.RemoveUnidentifiedAsync
                await transaction.CommitAsync();
            }
            catch
            {
                _dbContext.ChangeTracker.Clear();
                throw;
            }
        }
        await _index.AfterDeleteAsync(id);
    }

    /// <summary>在写事务里调用。</summary>
    private async Task<MediaBase?> DeleteAsync(int id)
    {
        var media = await _dbContext.Medias.Include(m => m.Source).SingleOrDefaultAsync(m => m.Id == id);
        if (media == null) return null;
        // 旧库中的附图可能同时被海报或头像引用。先解除归属，避免级联删除图片。
        if (media.Pictures.Count > 0)
        {
            media.Pictures.Clear();
            await _dbContext.SaveChangesAsync();
        }
        // 未加载的附图只更新外键，整库扫描删除时无需把原始字节读入内存。
        await _dbContext.Images.Where(i => EF.Property<int?>(i, "MediaId") == id)
            .ExecuteUpdateAsync(set => set.SetProperty(i => EF.Property<int?>(i, "MediaId"), (int?)null));
        _dbContext.Medias.Remove(media);
        await _dbContext.SaveChangesAsync();
        return media;
    }

    /// <summary>
    /// 寻找一组Media
    /// </summary>
    public async Task<List<MediaBase?>> FindMediasAsync(List<MediaBase> medias)
    {
        var found = new List<MediaBase?>();
        foreach (var item in medias) found.Add(await FindMediaAsync(item.Title));
        return found;
    }

    /// <summary>
    /// 通过标题寻找Media
    /// </summary>
    public async Task<MediaBase?> FindMediaAsync(string title)
    {
        // 进行模糊匹配 /statuslineTODO 模糊匹配更加精确智能一些
        return await _dbContext.Medias.FirstOrDefaultAsync(m => m.Title.Contains(title));
    }

    /// <summary>
    /// 获取所有媒体记录
    /// </summary>
    public async Task<List<MediaBase>> GetAllMedia()
    {
        return await _dbContext.Medias
            .Include(m => m.Source)
            .ToListAsync();
    }

    /// <summary>
    /// 更新媒体基本信息，把媒体中一些在数据库中有可能存在的字段更新到媒体中
    /// </summary>
    /// <param name="media"></param>
    private async Task UpdateMediaBaseInfoAsync(MediaBase media)
    {
        media.Circle = media.Circle == null ? null : await _creatorService.AddOrUpdateCircle(media.Circle);
        media.Category = await _categoryService.FindCategoryAsync(media.Category);
        media.Favorites = await _favoriteService.FindFavoriteAsync(media.Favorites);
        media.Tags = await _tagService.FindTagsAsync(media.Tags);
        media.Poster = await _imageService.ResolveSharedAsync(media.Poster);
        media.Pictures = await _imageService.ResolveGalleryAsync(media.Pictures);

        // 更新相关媒体信息
        var medias = await FindMediasAsync(media.RelatedMedias);
        media.RelatedMedias = medias.Where(m => m != null).Select(m => m!).ToList();
    }

    // 加载视频媒体特定信息
    private async Task LoadVideoMediaDetails(VideoMedia videoMedia)
    {
        // 加载视频特有的关联信息
        await _dbContext.Entry(videoMedia)
            .Collection(v => v.Directors)
            .LoadAsync();

        await _dbContext.Entry(videoMedia)
            .Collection(v => v.ScreenWriters)
            .LoadAsync();

        await _dbContext.Entry(videoMedia)
            .Collection(v => v.Illustrators)
            .LoadAsync();

        await _dbContext.Entry(videoMedia)
            .Collection(v => v.Actors)
            .LoadAsync();

        await _dbContext.Entry(videoMedia)
            .Collection(v => v.Musicians)
            .LoadAsync();

        await _dbContext.Entry(videoMedia)
            .Collection(v => v.Makers)
            .LoadAsync();
    }

    // 加载音频媒体特定信息
    private async Task LoadAudioMediaDetails(AudioMedia audioMedia)
    {
        await _dbContext.Entry(audioMedia)
            .Collection(a => a.VoiceActors)
            .LoadAsync();

        await _dbContext.Entry(audioMedia)
            .Collection(a => a.ScreenWriters)
            .LoadAsync();

        await _dbContext.Entry(audioMedia)
            .Collection(a => a.Illustrators)
            .LoadAsync();

        await _dbContext.Entry(audioMedia)
            .Collection(a => a.Musicians)
            .LoadAsync();

        await _dbContext.Entry(audioMedia)
            .Collection(a => a.Authors)
            .LoadAsync();
    }

    // 加载游戏媒体特定信息
    private async Task LoadGameMediaDetails(GameMedia gameMedia)
    {
        await _dbContext.Entry(gameMedia)
            .Collection(g => g.ScreenWriters)
            .LoadAsync();

        await _dbContext.Entry(gameMedia)
            .Collection(g => g.Illustrators)
            .LoadAsync();

        await _dbContext.Entry(gameMedia)
            .Collection(g => g.VoiceActors)
            .LoadAsync();

        await _dbContext.Entry(gameMedia)
            .Collection(g => g.Musicians)
            .LoadAsync();

        await _dbContext.Entry(gameMedia)
            .Collection(g => g.Authors)
            .LoadAsync();
    }

    // 加载图片媒体特定信息
    private async Task LoadPictureMediaDetails(PictureMedia pictureMedia)
    {
        await _dbContext.Entry(pictureMedia)
            .Collection(p => p.Illustrators)
            .LoadAsync();

        await _dbContext.Entry(pictureMedia)
            .Collection(p => p.Actors)
            .LoadAsync();

        await _dbContext.Entry(pictureMedia)
            .Collection(p => p.Authors)
            .LoadAsync();
    }

    // 加载文本媒体特定信息
    private async Task LoadTextMediaDetails(TextMedia textMedia)
    {
        await _dbContext.Entry(textMedia)
            .Collection(t => t.Illustrators)
            .LoadAsync();

        await _dbContext.Entry(textMedia)
            .Reference(t => t.Author)
            .LoadAsync();
    }

    /// <summary>库里已经用了这个标题的作品。标题需要唯一。</summary>
    public Task<LibraryConflict?> FindTitleConflictAsync(string title, int exceptId = 0, CancellationToken ct = default) =>
        _dbContext.Medias.Where(m => m.Title == title && m.Id != exceptId)
            .Select(m => new LibraryConflict(m.Id, m.Title, m.Source == null ? null : m.Source.FullPath)).FirstOrDefaultAsync(ct);

    private async Task CheckTitleAsync(string title, int mediaId)
    {
        if (string.IsNullOrWhiteSpace(title)) throw new MediaConflictException("请填写标题。");
        if (await _dbContext.Medias.AnyAsync(m => m.Title == title && m.Id != mediaId))
            throw new MediaConflictException($"标题“{title}”已被其他媒体使用，请修改标题后重试。");
    }

    #region 相关媒体管理

    /// <summary>
    /// 简单搜索媒体（标题包含查询）
    /// </summary>
    /// <param name="searchTerm">搜索关键词</param>
    /// <param name="maxResults">最大结果数</param>
    /// <param name="excludeMediaId">排除的媒体ID（用于排除当前媒体）</param>
    /// <returns>匹配的媒体列表</returns>
    public async Task<List<MediaBase>> SearchMediaByTitleAsync(
        string searchTerm,
        int maxResults = 20,
        int? excludeMediaId = null)
    {
        if (string.IsNullOrWhiteSpace(searchTerm))
            return new List<MediaBase>();

        // 大小写不敏感：SQLite 的 instr（string.Contains 默认翻译目标）区分大小写，
        // 这里两侧 ToLower 让 EF 翻译成 instr(lower(Title), lower(@term))，在 SQL 端解决，
        // 不必把整表载入内存。lower() 仅影响 ASCII 字母，正好覆盖英文标题大小写需求。
        var lowered = searchTerm.ToLower();

        var query = _dbContext.Medias
            .Include(m => m.Poster)
            .Include(m => m.Category)
            .AsNoTracking()
            .Where(m => m.Title.ToLower().Contains(lowered));

        if (excludeMediaId.HasValue)
            query = query.Where(m => m.Id != excludeMediaId.Value);

        return await query
            .Take(maxResults)
            .ToListAsync();
    }

    /// <summary>一次提交选择器的增删差集，保持双向关联，并保留其他窗口新增的关联。</summary>
    public async Task<List<MediaBase>> UpdateRelatedMediasAsync(
        int mediaId, IEnumerable<int> add, IEnumerable<int> remove)
    {
        var additions = add.ToHashSet();
        var removals = remove.ToHashSet();
        if (additions.Contains(mediaId) || removals.Contains(mediaId) || additions.Overlaps(removals))
            throw new ArgumentException("无效的相关媒体选择。");

        await using var transaction = await _dbContext.Database.BeginTransactionAsync();
        var ids = additions.Concat(removals).Append(mediaId).ToArray();
        var items = await _dbContext.Medias.Where(m => ids.Contains(m.Id))
            .Include(m => m.RelatedMedias)
            .ToDictionaryAsync(m => m.Id);
        if (items.Count != ids.Length)
            throw new MediaConflictException("媒体已被移除，请刷新后重试。");

        var media = items[mediaId];
        foreach (var id in additions)
        {
            var related = items[id];
            if (!media.RelatedMedias.Contains(related)) media.RelatedMedias.Add(related);
            if (!related.RelatedMedias.Contains(media)) related.RelatedMedias.Add(media);
        }
        foreach (var id in removals)
        {
            media.RelatedMedias.Remove(items[id]);
            items[id].RelatedMedias.Remove(media);
        }

        await _dbContext.SaveChangesAsync();
        var result = await _dbContext.Medias.AsNoTracking()
            .Where(m => m.Id == mediaId).SelectMany(m => m.RelatedMedias)
            .Include(r => r.Category).Include(r => r.Poster).OrderBy(r => r.Id).ToListAsync();
        await transaction.CommitAsync();
        return result;
    }

    #endregion
}
