using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Source;

namespace NineKgTools.Core.Services.Media;

/// <summary>请用户确认移除的那部作品。标题和会一起删除的内容，都以打开确认框时的数据库为准。</summary>
public sealed class MediaRemoval
{
    public int MediaId { get; }
    public string Title { get; }
    internal string Version { get; }

    /// <summary>来源登记在哪里，入口是哪一个。</summary>
    internal (int Id, string FullPath, string? EntryFilePath)? Source { get; }

    /// <summary>最后一次核对之后、写进去之前的那一下，这个位置上换成了另一个：核对的时候在那里的是什么。没有换的为空，见 <see cref="MediaService.FindReplacedAsync"/>。</summary>
    internal FilesService.Look? Replaced { get; set; }

    /// <summary>入库的时候用掉了的候选。没有的为空。</summary>
    internal UsedCandidate? Used { get; init; }

    internal MediaRemoval(MediaBase media, string version) : this(media.Id, media.Title, version, ReadSource(media)) { }

    private MediaRemoval(int id, string title, string version, (int, string, string?)? source) => (MediaId, Title, Version, Source) = (id, title, version, source);

    internal static (int Id, string FullPath, string? EntryFilePath)? ReadSource(MediaBase media) => media.Source is { } source ? (source.Id, source.FullPath, source.EntryFilePath) : null;

    /// <summary>自己刚刚把来源改到了这个名字上，见 <see cref="SavedSource.MoveTo"/>。别的还要和原来一样。</summary>
    internal MediaRemoval MoveTo(string path) => new(MediaId, Title, Version, Source is var (id, from, entry) ? (id, path, SourcePresence.Rebase(entry, from, path)) : null) { Replaced = Replaced, Used = Used };
}

/// <summary>入库的时候用掉了的那一份候选。没有入成的照原样放回去，见 <see cref="SourceService.ReturnToPendingAsync"/>。</summary>
/// <param name="FileKey">那时来源上记着的。</param>
/// <param name="Remember">见 <see cref="SourceDiscovery.KeepSaved"/>。</param>
internal sealed record UsedCandidate(PendingIdentification Pending, string? FileKey, Action<int> Remember);

/// <summary>作品的来源登记在哪里、是哪个文件，还有作品记着多大。</summary>
internal sealed record SourcePlace(string FullPath, bool IsFolder, string? EntryFilePath, string? EntryFileKey, string? FileKey, long Size)
{
    public static SourcePlace Of(MediaSource source, MediaBase media) => new(source.FullPath, source.IsFolder, source.EntryFilePath, source.EntryFileKey, source.FileKey, media.Size);
}

/// <summary>
/// 库里原来的那一部，凭什么认出它来的。跟过来之前、写进去之后、退回来再试的时候，都照它看在这里的还是不是。
/// 单独的一首整理进了文件夹的，靠的是里面的那一首，和文件夹里最大的那个、用户选在外面的播放器都没有关系。
/// </summary>
/// <param name="Source">它原来登记的样子。</param>
/// <param name="Entry">它的入口，照来源的写法对好了，见 <see cref="SourceService.AlignEntryAsync"/>。没有的为空。</param>
internal sealed record FormerWork(MediaSource Source, string? Entry)
{
    /// <summary>
    /// 在不在 <paramref name="target"/> 这里，入口又在哪里。文件和文件夹相互转换时，必须核对实际的那个文件，不能只看同名。类型没有变的只看是不是同一个，里面换过没有另外看。
    /// 在限时的读取里调用。
    /// </summary>
    /// <param name="identity">这里现在的标识。</param>
    /// <exception cref="UnreadableContentException">要比内容才分得清，现在却读不了。</exception>
    public (string? Entry, bool IsIt) FindIn(MediaSource target, string? identity, StorageProbe storage)
    {
        var found = SourcePresence.ResolveEntry(Source, Entry, target, storage.Inspect);
        // 用户选的入口可能是外面的播放器，说明不了作品自己搬到了哪里。标识证明不了的，内容也要没有变。FAT 和 exFAT 上，别的文件可能用上原来那个的编号和创建时间
        var (before, isProof, isOutside) = (SeenFile.ReadIdentity(Source.FileKey), FileIdentity.IsProof(identity), Entry != null && !SourcePresence.IsInside(Source.FullPath, Entry));
        var inside = isOutside && !Source.IsFolder ? SourcePresence.ResolveEntry(Source, Source.FullPath, target, storage.Inspect) : found;
        return (found, (Source.IsFolder, target.IsFolder) switch
        {
            (false, true) => before != null && inside != null && before == storage.Inspect(inside).Identity && (FileIdentity.IsProof(before) || SeenFile.HasSameContent(Source.FileKey, inside)),
            (true, false) when isOutside => SeenFile.IsOnlyFile(Source.FileKey, identity, target.FullPath),
            (true, false) => FileMark.Parse(Source.EntryFileKey) is { } launcher && launcher.Identity == identity && (isProof || IsStill(launcher)),
            _ => isProof && before == identity || FileIdentity.IsSame(before, identity) && SeenFile.HasSameStamp(Source.FileKey, target.FullPath) // 样本不一样的，另外问用户
        });

        bool IsStill(FileMark launcher)
        {
            var now = FileMark.Read(target.FullPath, storage.Inspect, launcher);
            return now?.IsUnclearFrom(launcher) == true ? throw new UnreadableContentException(target.FullPath) : launcher.HasSameContent(now);
        }
    }
}

/// <summary>库里原来的那一部跟到了新的位置上，见 <see cref="MediaService.FindMovedCandidateAsync"/>。写进去的那一下新的位置上换成了另一个的，照它放回去。</summary>
/// <param name="From">跟过来之前是什么样。</param>
/// <param name="To">跟过来之后是什么样。</param>
/// <param name="Candidate">新的位置上原来登记着的那一条，让开了。没有登记过的，是这次识别的样子。</param>
/// <param name="Former">凭什么认出来的。</param>
internal sealed record MovedWork(int SourceId, int MediaId, SourcePlace From, SourcePlace To, MediaSource Candidate, FormerWork Former)
{
    /// <summary>见 <see cref="MediaRemoval.Replaced"/>。</summary>
    public FilesService.Look? Replaced { get; init; }

    /// <summary>见 <see cref="MediaRemoval.Used"/>。</summary>
    public UsedCandidate? Used { get; init; }

    /// <summary>见 <see cref="MediaRemoval.MoveTo"/>。</summary>
    public MovedWork MoveTo(string path) => this with { To = To with { FullPath = path, EntryFilePath = SourcePresence.Rebase(To.EntryFilePath, To.FullPath, path) } };
}

/// <summary>读取和移除分属两次操作，中间等用户确认。期间有任何会被删除的内容变过，就抛出 <see cref="MediaConflictException"/>，不移除。</summary>
public static class MediaRemoving
{
    public static Task<MediaRemoval> BeginRemovalAsync(this ScopedOperation<MediaService> services, MediaEdit edit) =>
        services.RunAsync(service => service.ReadRemovalAsync(edit));

    public static Task ConfirmRemovalAsync(this ScopedOperation<MediaService> services, MediaRemoval removal) =>
        services.RunAsync(service => service.RemoveMediaAsync(removal.MediaId, removal));
}

public partial class MediaService
{
    internal async Task<MediaRemoval> ReadRemovalAsync(MediaEdit edit)
    {
        var media = await RequireForRemovalAsync(edit.Id);
        // 页面上显示的内容已经过时，先让用户看到最新的，再决定要不要移除。
        if (!edit.Matches(_dbContext.Entry(media))) throw ChangedBeforeRemoval();
        return new MediaRemoval(media, await ReadRemovalVersionAsync(media));
    }

    /// <summary>撤回刚刚入库的，在写事务里调用，提交之后再调用 <see cref="AfterWithdrawnAsync"/>。不是用户移除的，以后照样可以再加回来。</summary>
    /// <param name="keepsSource">只去掉这一部作品，来源留在待识别列表里，用户选的播放器、改的类型都还在。</param>
    /// <returns>见 <see cref="SourceService.WithdrawAsync(Models.Media.Source.MediaSource, bool)"/>。</returns>
    internal async Task<bool?> WithdrawAsync(MediaRemoval added, bool keepsSource)
    {
        if (await GetMediaAsync(added.MediaId) is not { } media || MediaRemoval.ReadSource(media)?.FullPath != added.Source?.FullPath) return null;
        if (MediaRemoval.ReadSource(media) != added.Source || added.Version != await ReadRemovalVersionAsync(media)) return false;
        _dbContext.ChangeTracker.Clear();
        if (keepsSource) await _sourceService.DetachAsync(added.Source!.Value.Id); // 不然跟着作品一起删掉
        await DeleteAsync(added.MediaId);
        return true;
    }

    internal Task AfterWithdrawnAsync(int id) => _index.AfterDeleteAsync(id);

    /// <summary>
    /// 跟过来的那一部放回原来的位置，在写事务里调用。只改来源登记在哪里、是哪个文件，资料、收藏和别的窗口刚刚改过的都不动。
    /// 播放器选在来源外面的，放回去也不影响它：用户这期间在别的窗口里又选过一次的，记的是他刚选的那一个，不换回以前的。
    /// </summary>
    /// <returns>来源刚刚又改过、原来的位置上登记了别的，放不回去的为 false，在来源里面又选过播放器的也是，那是换上来的这一个里的。不在这个位置上了、移除了的为空。都没有动。</returns>
    internal async Task<bool?> MoveBackAsync(MovedWork moved, CancellationToken ct)
    {
        _dbContext.ChangeTracker.Clear();
        var (from, to) = (moved.From, moved.To);
        var source = await _dbContext.MediaSources.Include(s => s.MediaBase).SingleOrDefaultAsync(s => s.Id == moved.SourceId, ct);
        if (source?.MediaBase is not { } media || media.Id != moved.MediaId || source.FullPath != to.FullPath) return null;
        var there = _dbContext.MediaSources.Where(s => s.FullPath == from.FullPath && s.Id != moved.SourceId);
        var idle = await SourceService.FindIdleAsync(_dbContext, there, ct);
        var isChosenAgain = source.EntryFileKey != to.EntryFileKey;
        if (source.EntryFilePath != to.EntryFilePath || isChosenAgain && from.EntryFilePath != to.EntryFilePath || idle.Count == 0 && await there.AnyAsync(ct)) return false;
        await SourceService.GiveWayAsync(_dbContext, idle.Values, ct);
        // 播放器还是那一个、以前没有记过是哪个文件的，留着跟过来的时候记下的：这期间又选了一次同一个，看不出选过
        if (!isChosenAgain && (from.EntryFileKey != null || from.EntryFilePath != to.EntryFilePath)) source.EntryFileKey = from.EntryFileKey;
        (source.FullPath, source.IsFolder, source.EntryFilePath, source.FileKey) = (from.FullPath, from.IsFolder, from.EntryFilePath, from.FileKey);
        if (media.Size == to.Size) media.Size = from.Size;
        await _dbContext.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>在移除的事务里调用，确认数据库里的内容和用户确认时一致。</summary>
    private async Task CheckRemovalAsync(MediaRemoval removal)
    {
        var media = await RequireForRemovalAsync(removal.MediaId);
        if (removal.Version != await ReadRemovalVersionAsync(media) || removal.Source != MediaRemoval.ReadSource(media)) throw ChangedBeforeRemoval();
        // 核对时加载了全部关联，移除时仍按原来的方式只处理要删除的记录。
        _dbContext.ChangeTracker.Clear();
    }

    // 收藏、关联作品、创作者关联可以在别处单独修改，来源也是，见 MediaRemoval.Source。保存详情时会保留它们，所以不在 MediaEdit 的比较范围里，
    // 移除却会把它们一起删掉，要另外核对。打开时间不算，另一个窗口只是看看不该拦住移除。
    private async Task<string> ReadRemovalVersionAsync(MediaBase media) => JsonSerializer.Serialize(new
    {
        Details = MediaEdit.Snapshot(_dbContext.Entry(media)),
        Favorites = media.Favorites.Select(f => f.Id).Distinct().Order(),
        Related = media.RelatedMedias.Select(m => m.Id).Distinct().Order(),
        RelatedFrom = await ReadIncomingRelationsAsync(media.Id),
        Creators = media.Creators.Select(c => c.Id).Distinct().Order()
    });

    private async Task<MediaBase> RequireForRemovalAsync(int id) => await GetMediaAsync(id)
        ?? throw new MediaConflictException("媒体记录已不存在，可能已在其他窗口移除。");

    private static MediaConflictException ChangedBeforeRemoval() =>
        new("媒体已被其他窗口或任务修改，没有移除。请核对最新内容后再试。");
}
