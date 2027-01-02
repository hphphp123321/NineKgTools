using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Files;
using Serilog;

namespace NineKgTools.Core.Services.Source;

/// <summary>作品登记的位置上，现在是登记过的另一部作品的文件。</summary>
/// <param name="Title">那一部的名字。</param>
/// <param name="IsEntryOnly">文件夹还是自己的，只有入口换成了那一部的。</param>
/// <param name="Place">这里的不知道是谁的，但是登记的那些（只有入口换过时是登记的入口）现在在这个位置上，那里登记着的是那一部。</param>
/// <param name="IsUnsure">入口的内容和那一部的一样，那边的却没有了。没有标识可以证明，挪过来的和先拷过来、再把那边的删掉的分不清，只说看到了什么。</param>
/// <param name="IsAstray">单独登记的一个文件，登记的时候放着它的那个文件夹，现在是 <paramref name="Place"/>。是那一部的，没有登记过的时候 <paramref name="Title"/> 是它自己。</param>
/// <param name="IsGone">同上，这里什么都没有了。不是的话，这里的在另一个文件夹里，只是名字一样。</param>
/// <param name="IsMoved">同上，它自己没有换过，看得出就在那里面，<paramref name="Place"/> 是它现在的位置。</param>
/// <param name="Blocker">同上，那个位置上登记着的另一条，它要是留在那里，就跟不过去。</param>
public sealed record Occupant(string Title, bool IsEntryOnly = false, string? Place = null, bool IsUnsure = false, bool IsAstray = false, bool IsGone = false, bool IsMoved = false, string? Blocker = null)
{
    /// <summary>给用户看的说明，前面接上什么没有做成。</summary>
    public string Describe() => IsMoved
        ? $"放着它的文件夹改过名或者挪过地方，它现在在“{Place}”。请重新扫描一遍，这里就会换成现在的位置{(Blocker == null ? "" : $"。还是没有换的话，是那个位置上还登记着“{Blocker}”，请先打开那一部，照说明核对好，再重新扫描")}"
        : IsAstray && IsGone
        ? $"原来放着它的文件夹现在是“{Place}”，可能是存储断开或者程序没有运行的时候改过名、挪过地方。它自己也换过，看不出那里面的还是不是它。请核对之后把文件夹改回原来的名字和位置，重新选择一次入口，以后再改名就会一起跟过去。它已经不在了的话，把它从库中移除，再重新扫描"
        : IsAstray
        ? $"原来放着它的文件夹现在是“{Place}”，这里的在另一个文件夹里，只是名字一样，可能是存储断开或者程序没有运行的时候改过名、挪过地方。请核对之后把文件夹改回原来的名字和位置，重新选择一次入口，以后再改名就会一起跟过去。确实要用这里的这个文件的话，现在就重新选择一次入口"
        : IsUnsure
        ? $"入口文件和“{Title}”登记的入口一模一样，那边的却不见了，可能是从那里拿过来的。请核对一下，确实要用这个文件的话，重新选择一次入口"
        : IsEntryOnly && Place != null
        ? $"登记的入口现在在“{Place}”，那里是“{Title}”的入口，可能是存储断开或者程序没有运行的时候换过。请核对之后把它们换回来。确实要用现在的这个文件的话，重新选择一次入口"
        : IsEntryOnly
        ? $"入口文件现在是“{Title}”的，可能是存储断开或者程序没有运行的时候换过。请核对之后把它们换回来。确实要用这个文件的话，重新选择一次入口"
        : Place != null
        ? $"登记的文件现在在“{Place}”，可能是存储断开或者程序没有运行的时候和“{Title}”换过名字。请核对之后把名字改回来。“{Title}”已经不在了的话，把它从库中移除，再重新扫描"
        : $"这个位置上现在是“{Title}”的文件，可能是存储断开或者程序没有运行的时候换过名字。请核对之后把名字改回来，或者把已经不在了的那一部从库中移除，再重新扫描";
}

/// <summary>
/// 一个位置上现在放着谁的文件。没有在监听的时候换过、又认不准的，记录留在原处（见 <see cref="UnnoticedRenames"/>），
/// 打开之前、跟着改名走之前都要看一眼，不能把另一部作品当成这一部。两处用同样的规则：这里说了是另一部的，用户照说明把名字改回来时，记录才不会又跟错。
/// 和另一部登记过的一模一样，可能是换过名字，也可能只是拷过来的（备份、换上音质更好的一份、同一个引擎的启动程序）；登记的那些在别处，也可能是用户挪走留着的旧版。
/// 平常的用法比换过名字多得多，所以要两边都对得上才算换过：那一部的在这里，应该在这里的在那一部的位置上，其中一边可以是登记之后改过的。
/// 说不清的照常打开，改了名记录照旧跟过去。
/// </summary>
internal sealed class FileOwners(MediaDbContext db, StorageProbe storage, Config config)
{
    /// <summary>登记过的一条来源。</summary>
    /// <param name="Title">还没有入库时为空。</param>
    /// <param name="Size">入库时一共多大，不知道时为 0。0.3.0 之前入库的没有记过是哪些文件，靠它认，要一点不差才算。</param>
    public sealed record Known(int Id, string FullPath, string? EntryFilePath, bool IsFolder, string? FileKey, string? EntryFileKey, string? Title, long Size)
    {
        public string Name => Title ?? Path.GetFileName(FullPath);
        public string? Key => FileIdentity.GetKey(SeenFile.ReadIdentity(FileKey));
    }

    /// <summary>要核对的一个位置。</summary>
    /// <param name="Own">应该在这里的，和里面登记过的，不用比。</param>
    /// <param name="FileKey">应该在这里的那一条的记录。没有登记过，或者没有记过时为空。</param>
    private sealed record Place(string Path, bool IsFolder, int[] Own, string? FileKey)
    {
        /// <summary>刚从这个名字改过来的。</summary>
        public string? OldPath { get; init; }

        /// <summary>应该在这里的那一条一共多大，见 <see cref="Known"/>。</summary>
        public long Size { get; init; }

        /// <summary>是文件夹里的入口，不是来源自己。</summary>
        public bool IsEntry { get; init; }

        /// <summary>里面应该有的，现在是不是在另一部的文件夹里。在限时的读取里调用。</summary>
        public Func<Known, Match>? FindThere { get; init; }
    }

    /// <summary>这里的和另一部登记时看到的一样，是不是同一个。</summary>
    private enum Likeness
    {
        /// <summary>大小和修改时间一样，标识说明是另一个，是拷过来的。</summary>
        Copy,

        /// <summary>大小和修改时间一样，文件系统不提供标识，或者重新挂载之后变过，分不清。</summary>
        Unclear,

        /// <summary>就是那一个，换了地方。之后又改过内容的也算。</summary>
        Same
    }

    /// <summary>另一部自己的位置上现在有什么。</summary>
    private enum Home
    {
        /// <summary>读不到，或者可能是存储没有接上。</summary>
        Unknown,

        /// <summary>它自己的还在，这里的是拷过来的一份。之后改过标签、更新过一版的也算。</summary>
        Kept,

        /// <summary>放着应该在这里的，两边换过了。</summary>
        Swapped,

        /// <summary>又放着第三部的：几部一起轮换，或者删掉了前面的，后面的依次往前改了名。</summary>
        Passed,

        /// <summary>放着不认识的。可能是换过之后又改过，也可能是拷完之后那一部又换了新版，说不清。</summary>
        Replaced,

        /// <summary>没有了。</summary>
        Gone
    }

    /// <summary>里面的文件比这还多的，是放着很多作品的架子，不是一部作品。</summary>
    private const int MostFiles = 500;

    /// <summary>最多用多久去看是不是和旁边的换过名字。登记得很多时不能让用户一直等，批量改名时也不能越来越慢。</summary>
    private static readonly TimeSpan LookingLimit = TimeSpan.FromSeconds(2);

    private static readonly StringComparer Paths = SourceDiscovery.PathComparer;

    public Task<List<Known>> FindAsync(Expression<Func<MediaSource, bool>> which, CancellationToken ct) => FindAsync(db.MediaSources.Where(which), ct);

    private static Task<List<Known>> FindAsync(IQueryable<MediaSource> sources, CancellationToken ct) => sources.AsNoTracking()
        .Select(s => new Known(s.Id, s.FullPath, s.EntryFilePath, s.IsFolder, s.FileKey, s.EntryFileKey, s.MediaBase!.Title, (long?)s.MediaBase!.Size ?? 0)).ToListAsync(ct);

    /// <summary>打开这部作品，会不会打开另一部的文件。</summary>
    /// <returns>不会，或者说不清时为空。</returns>
    public async Task<Occupant?> FindOccupantAsync(Known source, CancellationToken ct) => Describe(await FindAsync(source, source.FullPath, ct));

    /// <param name="entry">刚刚读到的入口，不在了时为空。核对的和接下来要打开的得是同一份，所以这里不再读一遍。</param>
    public async Task<Occupant?> FindOccupantAsync(Known source, FileMark? entry, CancellationToken ct) => Describe(await FindAsync(source, source.FullPath, ct, () => entry));

    private static Occupant? Describe(Finding? found) => found == null ? null : new(found.Owner.Name, found.IsEntryOnly, found.Place, found.IsUnsure, found.IsAstray, found.IsGone, found.IsMoved, found.Blocker);

    /// <summary>
    /// 改了名的那一个现在在 <paramref name="place"/>，它是不是登记过的另一条来源，而不是原来的名字上登记着的。
    /// 系统说改了名的就是它，所以要能证明是另一条的才算，不然记录和收藏就跟不过去了，通知也不会再来。
    /// </summary>
    /// <param name="source">原来的名字上登记着的那一条。</param>
    /// <returns>那一条登记的位置。不是，或者说不清时为空。</returns>
    public async Task<string?> FindOwnerPathAsync(Known source, string place, CancellationToken ct)
    {
        for (var tries = 1; ; tries++)
        {
            try { return await FindOnceAsync(source, place, ct) is { } found ? found.Place ?? found.Owner.FullPath : null; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Debug(ex, "没能核对这里是谁的文件: {Path}", place); }
            if (tries >= 3) return null;
            await Task.Delay(100 * tries, ct); // 正看着的时候另一部也改了名，读到一半就会出错，再看就清楚了
        }
    }

    private sealed record Finding(Known Owner, bool IsEntryOnly = false, string? Place = null, bool IsUnsure = false, bool IsAstray = false, bool IsGone = false, bool IsMoved = false, string? Blocker = null);

    /// <summary>要看来源自己、它的入口，还有上级文件夹。</summary>
    /// <param name="place">来源现在的位置。刚改了名的，和登记的不一样，这时不看入口。</param>
    /// <param name="entry">已经读过入口时给出它，不用再读。</param>
    private async Task<Finding?> FindAsync(Known source, string place, CancellationToken ct, Func<FileMark?>? entry = null)
    {
        try { return await FindOnceAsync(source, place, ct, entry); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Debug(ex, "没能核对这里是谁的文件: {Path}", place); }
        return null;
    }

    /// <exception cref="IOException">有读不到的，说不清。没有权限时是 <see cref="UnauthorizedAccessException"/>。</exception>
    private async Task<Finding?> FindOnceAsync(Known source, string place, CancellationToken ct, Func<FileMark?>? entry = null)
    {
        var oldPath = place == source.FullPath ? null : source.FullPath;
        var path = oldPath == null && source.EntryFilePath is { Length: > 0 } chosen ? chosen : source.IsFolder ? null : place;
        var isItself = path != null && Paths.Equals(path, place);
        var recorded = isItself ? SeenFile.ReadFile(source.FileKey) : FileMark.Parse(source.EntryFileKey);
        var file = entry != null ? entry() : path == null ? null : await ReadAsync(path, recorded, ct);
        // 就是登记的那个文件，旁边的换没换过都没有关系
        if (Compare(recorded, file) == Likeness.Same) return null;

        var (isPresent, isOwn, owner) = await FindOwnerAsync(new Place(place, source.IsFolder, [source.Id], source.FileKey) { OldPath = oldPath, Size = source.Size }, ct);
        if (owner != null) return new(owner);
        var isUnchanged = file?.HasSameContent(recorded) == true && !FileIdentity.IsCopy(recorded!.Identity, file.Identity); // 一样大的另一个，标识说得清的不算
        if (file != null)
        {
            // 选的入口可能是单独登记过的一首
            if (!isItself && !isUnchanged && (await FindOwnerAsync(new Place(path!, IsFolder: false, [source.Id], SeenFile.Describe(recorded)) { IsEntry = true }, ct)).Owner is { } song) return new(song, IsEntryOnly: true);
            // 看上去没有变的，也可能是另一部一模一样的那一个，标识能证明时才算
            if ((!isUnchanged || FileIdentity.IsProof(file.Identity)) &&
                await FindFileOwnerAsync(source.Id, isItself ? source.FullPath : path!, isItself ? Path.GetDirectoryName(source.FullPath)! : place, file, recorded, isUnchanged, ct) is { Other: { } other } claim)
                return new(other, IsEntryOnly: !isItself, IsUnsure: claim is { State: Home.Gone, Likeness: Likeness.Unclear });
            if (!isItself && !file.HasSameContent(recorded) && await FindEntryElsewhereAsync(source.Id, path!, recorded, file, ct) is { } holder) return new(holder, IsEntryOnly: true, Place: holder.EntryFilePath);
        }
        if (isOwn || isUnchanged && isItself) return null;
        // 这里什么都没有了的，先看放着它的文件夹去了哪里，那个文件夹多半也不在这里了，没有上级可看
        var isAstray = isItself && oldPath == null;
        return (isAstray && file == null ? await FindAstrayAsync(source, isGone: true, ct) : null) ?? await FindAroundAsync(source, place, oldPath, isPresent, ct) ??
            (isAstray && file != null ? await FindAstrayAsync(source, isGone: false, ct) : null);
    }

    /// <summary>单看它自己说不清时，看上级文件夹，再看旁边的。</summary>
    /// <param name="oldPath">刚从这个名字改过来的，没有改过名时为空。</param>
    private async Task<Finding?> FindAroundAsync(Known source, string place, string? oldPath, bool isPresent, CancellationToken ct)
    {
        // 上级文件夹换成了另一部作品的，里面的也就是那一部的。没有登记过的上级也要看，登记的可能只是里面的一首
        var folders = new List<string>();
        for (var folder = Path.GetDirectoryName(place); folder != null; folder = Path.GetDirectoryName(folder)) folders.Add(folder);
        var registered = (await FindAsync(s => s.IsFolder && folders.Contains(s.FullPath), ct)).ToDictionary(s => s.FullPath, Paths);
        var isShelf = false;
        var isWatched = FindWatchFolder(place) != null;
        foreach (var folder in folders)
        {
            // 刚改过来的，这一级登记着的不是它原来所在的那一部
            var parent = registered.GetValueOrDefault(folder) is { } found && SourcePresence.IsInside(folder, source.FullPath) ? found : null;
            if (parent == null && (isShelf = isShelf || !isWatched && folders.IndexOf(folder) >= 2 || await IsShelfAsync(folder, ct))) continue; // 没有监视文件夹时不知道到哪里为止，最多看两级
            var (_, isOwn, owner) = await FindOwnerAsync(new Place(folder, IsFolder: true, parent == null ? [source.Id] : [source.Id, parent.Id], parent?.FileKey)
            {
                Size = parent?.Size ?? 0,
                FindThere = FindThere
            }, ct);
            if (owner != null) return new(owner);
            if (isOwn) return null;

            // 应该在这里的，现在在那一部的文件夹里。那一部登记时就有的不算，那是它自己的一份
            Match FindThere(Known one)
            {
                var from = oldPath != null && SourcePresence.IsInside(folder, oldPath) ? oldPath : place; // 自己改了名的，在那边还是原来的名字
                var (file, size) = SeenFile.ReadLargest(source.FileKey) is { File: { Stamp: { } stamp } largest } ? (largest, stamp.Size) : (null, source.Size);
                if (file != null ? SeenFile.HasFile(one.FileKey, file) : SeenFile.HasFile(one.FileKey, size)) return Match.None;
                var match = Look(source, SourcePresence.Rebase(from, folder, one.FullPath)!);
                // 说不清那一部登记时有没有，这里的又只差一点，多半是自己改过标签
                return match != Match.Same && SeenFile.MayHaveFile(one.FileKey, size) && Compare(source, new(place, source.IsFolder)) == Match.Like ? Match.None : match;
            }
        }
        // 换过名字的那一部又改过，单看这里的认不出来
        return isPresent ? await FindExchangedAsync(source, place, ct) : null;
    }

    /// <summary>
    /// 登记的时候放着它的那个文件夹，现在是不是叫别的名字了。没有在监听的时候改过名，它自己又换过内容、证明不了，就留在了原处，见 <see cref="UnnoticedRenames"/>。
    /// 这里可能什么都没有了，也可能原来的名字又给了别的文件夹，里面正好也有一个叫这个名字的。
    /// </summary>
    /// <param name="isGone">这里什么都没有了。</param>
    private async Task<Finding?> FindAstrayAsync(Known source, bool isGone, CancellationToken ct)
    {
        var folder = Path.GetDirectoryName(source.FullPath)!;
        if (SeenFile.ReadHome(source.FileKey) is not { } home || !FileIdentity.IsProof(home)) return null;
        Task<(bool Answered, bool Value)> IsHomeAsync(string place, CancellationToken token) => storage.ReadAsync(place, () => FileIdentity.IsSame(home, storage.Identify(place)), token, patient: place == folder);
        if (await IsHomeAsync(folder, ct) is not (true, false)) return null;

        // 登记过的就在它那里。没有登记过的多半就在旁边，只是换了名字，也可能是上面的哪一级换了名字、挪到了旁边的架子里，和 UnnoticedRenames 一样找
        var root = FindWatchFolder(source.FullPath) ?? Path.GetDirectoryName(Path.GetDirectoryName(folder)) ?? folder; // 没有监视文件夹时不知道到哪里为止，最多看两级
        var works = await FindAsync(SourceService.Inside(db, root).Where(s => s.IsFolder), ct);
        var (looked, startedAt) = (new HashSet<string>(Paths) { folder }, Stopwatch.GetTimestamp());
        string? found = null;
        foreach (var work in works.Where(work => FileIdentity.IsSame(home, SeenFile.ReadIdentity(work.FileKey))))
            if ((await IsHomeAsync(work.FullPath, ct)).Value) found = work.FullPath;
        for (var (level, rest) = (folder, ""); found == null && !Paths.Equals(level, root) && Path.GetDirectoryName(level) is { } parent; (level, rest) = (parent, Path.Combine(Path.GetFileName(level), rest)))
        {
            // 链接不算，照着它改名就改错了
            var (_, beside) = await storage.ListAsync(parent, () => Directory.Exists(parent) ? StorageProbe.Reporting(new DirectoryInfo(parent).EnumerateDirectories()).Where(other => other.LinkTarget == null).Select(other => other.FullName).ToArray() : [], ct);
            var places = (beside ?? []).Select(at => Path.Combine(at, rest)).Where(looked.Add).ToArray();
            await Parallel.ForEachAsync(places.TakeWhile(_ => found == null && Stopwatch.GetElapsedTime(startedAt) < LookingLimit), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct },
                async (place, token) => { if ((await IsHomeAsync(place, token)).Value) found = place; });
        }
        // 里面另外监视着的文件夹由那一个去对，挪进去了的不会跟过去，不能叫用户重新扫描
        if (found == null || config.Source.WatchFolders.Where(other => !string.IsNullOrWhiteSpace(other)).Select(SourceDiscovery.Normalize).Any(other => SourcePresence.IsNested(other, found) && !SourcePresence.IsNested(other, source.FullPath))) return null;
        // 它自己也改了名的，标识一样的就是。原来的名字上还有的不是，那是改标签的软件留的备份
        var now = (await storage.ReadAsync(found, () => (Path.Combine(found, Path.GetFileName(source.FullPath)) is var place && File.Exists(place) ? [place] : StorageProbe.Reporting(Directory.EnumerateFiles(found)))
            .FirstOrDefault(file => FileIdentity.IsSurelySame(SeenFile.ReadIdentity(source.FileKey), storage.Identify(file))), ct, patient: true)).Value;
        var blocker = now == null ? null : (await FindAsync(s => s.FullPath == now && s.Id != source.Id, ct)).FirstOrDefault();
        return new(works.Find(work => Paths.Equals(work.FullPath, found) || SourcePresence.IsInside(work.FullPath, found)) ?? source, Place: now ?? found, IsAstray: true, IsGone: isGone, IsMoved: now != null, Blocker: blocker?.Name);
    }

    /// <summary>一个位置上现在是哪一条来源登记过的，文件夹和单个文件都一样。</summary>
    /// <returns>IsOwn 是能确定就是应该在这里的那一条。Owner 是现在放在这里的另一条。都说不清时两样都没有。</returns>
    private async Task<(bool IsPresent, bool IsOwn, Known? Owner)> FindOwnerAsync(Place place, CancellationToken ct)
    {
        var (own, before) = (place.Own, SeenFile.ReadIdentity(place.FileKey));
        var (isPresent, now, isUnchanged, size) = (await storage.ReadAsync(place.Path, () => (place.IsFolder ? Directory.Exists(place.Path) : File.Exists(place.Path),
            storage.Identify(place.Path), SeenFile.HasSameStamp(place.FileKey, place.Path), place.IsFolder ? null : FileStamp.Read(place.Path)), ct, patient: true)).Value;
        if (!isPresent) return default; // 没有答复的也一样
        var (recorded, key, here) = (FileIdentity.GetKey(before), FileIdentity.GetKey(now), new PresentFiles(place.Path, place.IsFolder));
        if (key != null && key == recorded && (isUnchanged || FileIdentity.IsProof(now))) return (true, true, null);
        if (key != null)
            foreach (var other in (await FindByIdentityAsync(own, key, ct)).Where(other => other.IsFolder == place.IsFolder && other.Key == key))
                if ((!FileIdentity.IsProof(now) || isUnchanged) && !(await storage.ReadAsync(place.Path, () => SeenFile.HasSameStamp(other.FileKey, place.Path), ct)).Value) continue; // 标识说不准的，内容也要没有变。这里又是登记时的样子的（从备份里盖了回来），编号是谁的都不算
                else if (Paths.Equals(other.FullPath, place.Path) || await HasReplacedAsync(other) || await LookAtHomeAsync(other.FullPath, place.Path, place.IsFolder, () => IsItselfAt(other) ? Home.Kept : IsMineAt(other) ? Home.Swapped : Home.Replaced, ct) is var home &&
                    (home == Home.Swapped || home != Home.Kept && other.Title != null)) return (true, false, other);

        // 最大的那个文件没有变，也没有别的作品带着一样的，就是自己的。两个游戏可能带着一模一样的运行库，那时要把里面的都比一遍
        var part = SizeOf(isUnchanged ? SeenFile.ReadLargest(place.FileKey)?.File.Stamp : size) ?? "";
        var others = place is { IsEntry: true, FileKey: null } ? [] : await FindAsync(s => !own.Contains(s.Id) && s.IsFolder == place.IsFolder && s.FileKey != null && s.FileKey.Contains(part), ct);
        var alike = others.Count == 0 ? [] : await CompareAsync(here, place.Path, place.FileKey, others, ct);
        var isExplained = key != null && key == recorded; // 标识没有变，或者是一部作品一个不少地拷过来的一份，这样的要两边换过了才算
        var unclear = new List<(Known Other, bool IsWhole, bool IsOverOwn, Likeness Likeness, Home Home)>();
        foreach (var (other, isWhole, isOverOwn, likeness) in alike)
        {
            // 改回了它自己的名字。没有记过这里应该是什么的，也可能只是用了同一个引擎，要一个不少才算
            if ((isWhole || place.FileKey != null) && (Paths.Equals(other.FullPath, place.Path) || await HasReplacedAsync(other))) return (true, false, other);
            if (isExplained && !isWhole) continue; // 只有一部分一样的，多半是用了同一个引擎
            var home = await JudgeAsync(other, likeness, here);
            if (home == Home.Swapped) return (true, false, other);
            isExplained |= isWhole && home == Home.Kept;
            if (home != Home.Kept) unclear.Add((other, isWhole, isOverOwn, likeness, home));
        }
        if (isExplained) unclear.Clear();
        foreach (var (other, isWhole, isOverOwn, likeness, home) in unclear)
        {
            if (home switch
            {
                _ when !isWhole && place is { FileKey: null, Size: > 0 } => false, // 没有记过这里应该是哪些文件，也可能只是用了同一个引擎
                _ when other.Title == null || likeness == Likeness.Copy => false, // 没有入库的，是用户拿它换掉了这里原来的：把新版放进来，删掉旧的，再改成旧的名字
                Home.Passed => true,
                _ when isOverOwn => false, // 自己的大部分还在，多出来的可能是用户放进来的
                _ when likeness == Likeness.Same => true,
                // 它自己的位置空着，也可能是用户删掉了多余的一份。所以要一个不少都在这里，在同一个监视文件夹里，并且知道这里应该是什么。
                // 刚改了名的，原来的名字又给了别的才像是在换名字
                Home.Gone => isWhole && place.FileKey != null && IsNearby(other.FullPath, place.Path) &&
                    (place.OldPath == null || (await storage.ReadAsync(place.OldPath, () => SourcePresence.Exists(place.OldPath), ct)).Value),
                _ => false
            }) return (true, false, other);
        }
        // 有更像的，就说不清是不是自己的了。标识说明是另一个文件夹的，一个不少都还在才是搬过来的它。刚改了名的也要有这样的把握，跟错了会指到别人的文件上
        if (alike.Length > 0) isUnchanged = false;
        if (isUnchanged && place.IsFolder && (place.OldPath != null || FileIdentity.IsCopy(before, now)))
            isUnchanged = (await storage.ListAsync(place.Path, () => SeenFile.HasAllAndBeside(place.FileKey, here), ct)).Value;
        return (true, isUnchanged, null);

        // 换上来的那一部单独登记了，登记的写法只有大小写不一样，见 SourceService.RespellAsync。以前的版本能把同一个登记两遍，也是这样，所以要看得出这里的不是应该在这里的那一条
        async Task<bool> HasReplacedAsync(Known other)
        {
            if (other.Title == null || !string.Equals(other.FullPath, place.Path, StringComparison.OrdinalIgnoreCase) || await storage.AreSamePlaceAsync(other.FullPath, place.Path, ct) != true) return false;
            var mine = own[^1]; // 看的是单曲外面的专辑时，后一个才是专辑
            var old = place is { FileKey: null, Size: > 0 } ? await SourceService.ReadSeen(db, db.MediaSources.Where(s => s.Id == mine)).SingleOrDefaultAsync(ct) : null; // 没有记过是哪些文件，看它自己的凭据
            return (await storage.ListAsync(place.Path, () => place.FileKey == null ? old?.IsReplacedAt(place.Path, now, storage) == true : SeenFile.IsReplaced(place.FileKey, place.Path, place.IsFolder, now), ct)).Value;
        }

        async Task<Home> JudgeAsync(Known other, Likeness likeness, PresentFiles here)
        {
            var (resident, there, isPartly) = (default(Resident), Match.None, false);
            var home = await LookAtHomeAsync(other.FullPath, place.Path, place.IsFolder, () =>
            {
                var now = new PresentFiles(other.FullPath, place.IsFolder);
                if (IsMineAt(other)) return Home.Swapped;
                resident = SeenFile.FindResident(other.FileKey, place.FileKey, here, now);
                if (IsWhole(now) && SeenFile.IsMostlyIn(other.FileKey, here, than: now)) return Home.Swapped;
                if (resident == Resident.Its) return Home.Kept;
                if (place.FindThere != null && (there = place.FindThere(other)) >= Match.Mostly) return Home.Swapped;
                if (resident == Resident.Mine)
                {
                    isPartly = !SeenFile.HasAllAndBeside(place.FileKey, now);
                    return Home.Swapped;
                }
                return IsItselfAt(other) ? Home.Kept : Home.Replaced;
            }, ct);
            // 应该在这里的只有一部分在那里，也可能是用同一个引擎的第三部
            if (isPartly && await FindThirdAsync(other, place.FileKey) is { Third: not null } better) return better.State == Home.Kept ? Home.Replaced : Home.Passed;
            if (home != Home.Replaced || likeness != Likeness.Unclear) return home;
            if (place.FileKey != null || place.Size > 0 || place.FindThere != null)
            {
                // 和它自己的差不多大时，也可能是它改过标签，第三部是之后从它那里拷出来的。要正好转了一圈才算
                var third = await FindThirdAsync(other, other.FileKey);
                if (third.State == Home.Swapped || third.State == Home.Replaced && resident != Resident.LikeIts) return Home.Passed;
            }
            return resident == Resident.LikeIts ? Home.Kept : resident == Resident.LikeMine || there is Match.Like or Match.Part ? Home.Swapped : home;
        }

        // 没有记过是哪些文件的，从一共多大看得出来
        bool IsWhole(PresentFiles files) => place.FileKey == null && place.Size > 0 && files.Size == place.Size;

        // 那一部自己的位置上，从标识看得出来是它自己，或者是应该在这里的。在限时的读取里调用
        bool IsItselfAt(Known other) => IsSameAt(other.FileKey, other.FullPath);
        bool IsMineAt(Known other) => IsSameAt(place.FileKey, other.FullPath);

        // 那一部的位置上放着的，是不是第三部的，比 than 登记的更像。State 是第三部的位置上：Kept 是还在，Swapped 是放着应该在这里的，Replaced 是放着别的
        async Task<(Known? Third, Home State)> FindThirdAsync(Known other, string? than)
        {
            var part = place.IsFolder ? "" : SizeOf((await storage.ReadAsync(other.FullPath, () => FileStamp.Read(other.FullPath), ct)).Value) ?? "?";
            var others = await FindAsync(s => s.Id != other.Id && !own.Contains(s.Id) && s.IsFolder == place.IsFolder && s.FileKey != null && s.FileKey.Contains(part), ct);
            var there = new PresentFiles(other.FullPath, place.IsFolder);
            var alike = await CompareAsync(there, other.FullPath, than, others, ct);
            foreach (var (third, _, _, likeness) in alike)
            {
                if (likeness == Likeness.Copy) continue;
                var resident = Resident.Stranger;
                var home = await LookAtHomeAsync(third.FullPath, place.Path, place.IsFolder, () =>
                {
                    var now = new PresentFiles(third.FullPath, place.IsFolder);
                    if (SeenFile.Compare(place.FileKey, now) == Match.Exact || IsWhole(now)) return Home.Swapped; // 应该在这里的在它那里，正好转了一圈
                    resident = SeenFile.FindResident(third.FileKey, other.FileKey, there, now);
                    return resident == Resident.Its ? Home.Kept : Home.Replaced;
                }, ct);
                if (home == Home.Swapped) return (third, home);
                if (home is Home.Kept or Home.Unknown || resident == Resident.LikeIts) continue;
                return (third, Home.Replaced);
            }
            return (alike.FirstOrDefault().Other, Home.Kept);
        }
    }

    /// <summary>这里现在放着的，和其中哪些登记过的一样。最像的在前面。</summary>
    private async Task<(Known Other, bool IsWhole, bool IsOverOwn, Likeness Likeness)[]> CompareAsync(PresentFiles here, string path, string? own, List<Known> others, CancellationToken ct) =>
        (await storage.ListAsync(path, () => SeenFile.FindOwners(own, others, other => other.FileKey, here).Select(other => (other.Source, other.IsWhole, other.IsOverOwn,
            SeenFile.ReadLargest(other.Source.FileKey) is var (name, largest) && Compare(largest, FileMark.Read(Path.Combine(path, name), storage.Inspect)) is { } likeness ? likeness : Likeness.Unclear)).ToArray(), ct)).Value ?? [];

    /// <summary>另一部登记的一个文件，和这里的一样。</summary>
    /// <param name="Home">它原来在哪里。</param>
    /// <param name="State">那里现在有什么。</param>
    /// <param name="Now">那里现在是哪个文件。</param>
    private sealed record Claim(Known Other, string Home, Likeness Likeness, Home State = default, FileMark? Now = null);

    /// <summary>一个文件是哪一部作品里面的，或者是哪一部的入口。用同一个引擎做的游戏，启动程序常常一模一样，还会各自更新，所以只有两边换过了的才算。</summary>
    /// <param name="root">这个文件所在的作品，或者它旁边那些所在的文件夹。</param>
    /// <param name="recorded">应该在这里的是哪一个，没有记过时为空。</param>
    /// <param name="onlyProven">只看标识说明就是那一个的。</param>
    private async Task<Claim?> FindFileOwnerAsync(int source, string path, string root, FileMark file, FileMark? recorded, bool onlyProven, CancellationToken ct)
    {
        // 内容和应该在这里的一样，打开哪一个都没有区别：去重的软件把一样的合成了一个，那一部之后又升级过
        var isSameContent = file.Print != null && file.Print == recorded?.Print;
        foreach (var claim in await FindClaimsAsync(source, file, onlyProven))
            if (claim.State == Home.Swapped || claim.Likeness == Likeness.Same && claim.State is not (Home.Kept or Home.Passed) && claim.Other.Title != null && !isSameContent ||
                claim is { State: Home.Replaced or Home.Passed, Likeness: not Likeness.Copy } && await IsRotatedAsync(claim) ||
                claim is { State: Home.Gone, Likeness: Likeness.Unclear } && await IsMovedAsync(claim)) return claim;
        return null;

        // 没有标识可以证明，但是内容就是那一部的入口，和应该在这里的不一样。那一部的文件夹还在，里面的入口却没有了，多半是从那里拿过来的
        async Task<bool> IsMovedAsync(Claim claim) => file.Print != recorded?.Print && claim.Home == claim.Other.EntryFilePath && FileMark.Parse(claim.Other.EntryFileKey)?.Print == file.Print &&
            (await storage.ReadAsync(claim.Home, () => SourcePresence.CanInspectParent(claim.Home), ct)).Value;

        async Task<Claim[]> FindClaimsAsync(int except, FileMark file, bool onlyProven = false)
        {
            var others = FileIdentity.GetKey(file.Identity) is { } key ? await FindByIdentityAsync([except], key, ct) : [];
            if (SizeOf(file.Stamp) is { } size) others.AddRange(await FindAsync(s => s.Id != except && (s.IsFolder && s.FileKey!.Contains(size) || s.EntryFileKey!.Contains(size)), ct));
            var claims = others.DistinctBy(other => other.Id).SelectMany(other => ListClaims(other, file))
                .Where(claim => recorded != null && !onlyProven || claim.Likeness == Likeness.Same).ToArray(); // 没有记过应该是哪一个的，看不出换没换
            // 用同一个启动程序的游戏可能有很多，一起看
            await Parallel.ForEachAsync(Enumerable.Range(0, claims.Length), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (i, token) =>
            {
                FileMark? now = null;
                var state = await LookAtHomeAsync(claims[i].Home, path, isFolder: false, () => (now = ReadLike(claims[i].Home, file)) == null ? Home.Unknown
                    : claims[i].Likeness == Likeness.Same && !FileIdentity.IsSame(file.Identity, now.Identity) && now.HasSameContent(file) ? JudgeByIdentity(now)
                    : now.IsSame(file) || IsItsOwn(claims[i], now) ? Home.Kept : now.IsSame(recorded) ? Home.Swapped : Home.Replaced, token);
                claims[i] = claims[i] with { State = state, Now = now };
            });
            return claims;
        }

        // 和要比的大小、时间都一样的，内容也要看一眼
        FileMark? ReadLike(string home, FileMark file) => FileMark.Read(home, storage.Inspect) is not { } now ? null
            : file.Print != null && now.HasSameStamp(file) || recorded?.Print != null && now.HasSameStamp(recorded) ? now.TakePrint(home) : now;

        // 那一部的到了这里，它的位置上是另一个一模一样的，只能听标识的：就是应该在这里的，或者是第三部的，也可能是用户移过来之后又拷了一份回去
        Home JudgeByIdentity(FileMark now) => FileIdentity.IsSame(now.Identity, recorded?.Identity) ? Home.Swapped : Home.Passed;

        // 和应该在这里的一样，但是那一部登记时就有，或者标识说明是另一份，是它自己的。两边都成了另一份的不算，是整个库搬到新硬盘之后又换过
        bool IsItsOwn(Claim claim, FileMark now) => now.IsSame(recorded) && !FileIdentity.IsSame(now.Identity, recorded?.Identity) &&
            (HadFile(claim.Other, recorded!) || claim.Likeness != Likeness.Copy && FileIdentity.IsCopy(recorded!.Identity, now.Identity));

        IEnumerable<Claim> ListClaims(Known other, FileMark file)
        {
            if (other.EntryFilePath is { Length: > 0 } entry && Compare(FileMark.Parse(other.EntryFileKey), file) is { } launcher) yield return new(other, entry, launcher);
            // 没有选过入口，或者登记的是它所在的整张专辑
            else if (other.IsFolder && HadFile(other, file)) yield return new(other, SourcePresence.Rebase(path, root, other.FullPath)!, Likeness.Unclear);
        }

        // 那一部登记的时候，文件夹里就有这一个。里面的只记了大小和修改时间，入口也是这么大、内容却不同的，说的是它自己的入口
        static bool HadFile(Known other, FileMark file) => SeenFile.HasFile(other.FileKey, file) &&
            (FileMark.Parse(other.EntryFileKey) is not { } launcher || !launcher.HasSameStamp(file) || launcher.HasSameContent(file));

        // 几部一起轮换的，它的位置上放着的是第三部的。顺着一直找下去，最后找到了应该在这里的
        async Task<bool> IsRotatedAsync(Claim first)
        {
            var (seen, next) = (new HashSet<string>(Paths) { path, first.Home }, new Stack<Claim>([first]));
            var startedAt = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(startedAt) < LookingLimit && next.TryPop(out var lost)) // 用同一个引擎的可能有几百个，不能让用户一直等
                foreach (var claim in await FindClaimsAsync(lost.Other.Id, lost.Now!))
                {
                    if (claim.Likeness == Likeness.Copy || !seen.Add(claim.Home)) continue;
                    if (claim.State == Home.Swapped) return true;
                    if (claim.State is Home.Replaced or Home.Passed) next.Push(claim);
                }
            return false;
        }
    }

    /// <summary>
    /// 登记的入口，标识能证明现在成了另一部的入口，那一部登记的却不是它。两部的换过之后，或者换之前，那一部又更新过一版的，单看这里的认不出来。
    /// 去重的软件会把一样的文件合成一个，那边现在的和那一部登记的内容一样时不算。
    /// </summary>
    private async Task<Known?> FindEntryElsewhereAsync(int source, string path, FileMark? recorded, FileMark file, CancellationToken ct)
    {
        if (!FileIdentity.IsProof(recorded?.Identity) || FileIdentity.IsSame(recorded!.Identity, file.Identity)) return null;
        var extension = Path.GetExtension(path);
        var others = await FindAsync(s => s.Id != source && s.EntryFileKey != null && s.EntryFilePath != null && s.EntryFilePath.EndsWith(extension), ct);
        var startedAt = Stopwatch.GetTimestamp();
        Known? holder = null;
        // 有的库里有几千个游戏，正常升级过的每次打开都要看，不能让用户一直等
        await Parallel.ForEachAsync(others.TakeWhile(_ => holder == null && Stopwatch.GetElapsedTime(startedAt) < LookingLimit), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (other, token) =>
        {
            var there = FileMark.Parse(other.EntryFileKey);
            var now = await ReadAsync(other.EntryFilePath!, there, token);
            if (now != null && FileIdentity.IsSurelySame(recorded.Identity, now.Identity) && !now.IsSame(there)) holder = other;
        });
        return holder;
    }

    /// <summary>
    /// 这里的认不出来，是不是和旁边登记着的换过名字。两边都要对得上才算：应该在这里的在那里，那里登记的在这里，其中一边可以是登记之后改过的。
    /// 只有一边对得上的，是把原来的挪走留着、拷了一份去别处，这里放的是用户自己换上的。
    /// </summary>
    /// <param name="place">来源现在的位置，放着的不是登记的那些。</param>
    private async Task<Finding?> FindExchangedAsync(Known source, string place, CancellationToken ct)
    {
        if (source is { FileKey: null, Size: 0 }) return null;
        var isRenamed = place != source.FullPath;
        // 改走的是别的，它自己已经回到了原来的名字上。照说明把名字改回来，改到一半的时候是这样
        if (isRenamed && (await storage.ListAsync(source.FullPath, () => SourcePresence.Exists(source.FullPath) && IsBack(new(source.FullPath, source.IsFolder), new(place, source.IsFolder)), ct)).Value)
            return new(source, Place: source.FullPath);
        bool IsBack(PresentFiles name, PresentFiles now) => source.FileKey != null ? SeenFile.IsMostlyIn(source.FileKey, name, than: now) : Compare(source, name) > Compare(source, now);

        // 换名字的是其中一级。刚改了名的，就是改了名的那一级
        var (levels, root) = (new List<(string Name, string Now)>(), "");
        if (isRenamed)
        {
            var (name, now) = (source.FullPath, place);
            while (Path.GetFileName(name) is { Length: > 0 } last && last == Path.GetFileName(now)) (name, now) = (Path.GetDirectoryName(name)!, Path.GetDirectoryName(now)!);
            root = Path.GetDirectoryName(name);
            if (root == null || !Paths.Equals(root, Path.GetDirectoryName(now))) return null; // 挪到了另一个文件夹里
            levels.Add((name, now));
        }
        else
        {
            root = FindWatchFolder(source.FullPath) ?? Path.GetDirectoryName(source.FullPath);
            for (var name = source.FullPath; root != null && name != null && !Paths.Equals(name, root); name = Path.GetDirectoryName(name)) levels.Add((name, name));
        }
        if (root == null) return null;

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(LookingLimit);
        try
        {
            var others = await FindAsync(SourceService.Inside(db, root).Where(s => s.Id != source.Id), ct);
            foreach (var (name, now) in levels)
                if (await FindExchangedAsync(source, name, now, others, limit.Token) is { } found) return found;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        return null;
    }

    /// <param name="name">可能换过的那一级登记的名字，是来源自己，或者它所在的文件夹。</param>
    /// <param name="now">它现在的位置。</param>
    private async Task<Finding?> FindExchangedAsync(Known source, string name, string now, List<Known> others, CancellationToken ct)
    {
        var (parent, place) = (Path.GetDirectoryName(name)!, SourcePresence.Rebase(source.FullPath, name, now)!);
        // 旁边登记过的，旁边的那一级叫什么，和它在这里对应的位置
        var pairs = others.Where(other => SourcePresence.IsInside(parent, other.FullPath) && !SourcePresence.IsInside(name, other.FullPath)).Select(other =>
        {
            var rest = Path.GetRelativePath(parent, other.FullPath);
            var folder = Path.Combine(parent, rest.Split(Path.DirectorySeparatorChar, 2)[0]);
            return (Other: other, Folder: folder, At: SourcePresence.Rebase(other.FullPath, folder, now)!);
        }).ToArray();
        // 先在这里比，大小都对不上的不用再到那边去看
        var (_, alike) = await storage.ListAsync(now, () =>
        {
            var here = new PresentFiles(place, source.IsFolder);
            var mine = Compare(source, here);
            if (mine == Match.Exact && source.FileKey == null) return []; // 一共多大都没有变，就是它自己的
            var isEdited = mine == Match.Like; // 和登记的只差一点，多半是它自己改过
            var files = isEdited || !Directory.Exists(now) ? [] : SourceContent.List(now).Take(MostFiles + 1).ToArray();
            var stamps = files.Length > MostFiles ? [] : files.ToDictionary(file => file.FullName, file => SourceContent.Follow(file), Paths);
            return pairs.Where(pair => pair.Other.IsFolder == source.IsFolder && Paths.Equals(pair.At, place) ? IsLikeSibling(pair.Other) : IsLikeInside(pair.Other, pair.At)).ToArray();

            // 没有记过的，大小不一样也可能是它改过，只有刚改了名、又认得出标识的才算
            bool IsLikeSibling(Known other) => other.FileKey == null ? Compare(other, here) == Match.Exact || other.Size == 0 && place != source.FullPath && !isEdited
                : Compare(other, here) is var its && its != Match.None && (source.FileKey == null || its == Match.Part && mine == Match.None || SeenFile.IsNearer(other.FileKey, source.FileKey, here));

            // 里面登记的位置不一样，例如两张专辑各登记了一首，不是同一首
            bool IsLikeInside(Known other, string at) => other.IsFolder ? stamps.Count > 0 && !Paths.Equals(at, now) && Directory.Exists(at) && Compare(other, new(at, isFolder: true)) != Match.None
                : stamps.TryGetValue(at, out var file) && (SeenFile.ReadFile(other.FileKey)?.Stamp is { } seen
                    ? FileStamp.Read(file) is var stamp && (stamp.Matches(seen) || SeenFile.IsClose(stamp, seen)) : other.FileKey == null && file.Length == other.Size);
        }, ct);
        // 换过的是上面这一级的话，两个架子上别的也都不在自己的位置上了。是它自己的话，里面单独登记的可能已经跟过去了，说明不了什么
        var neighbours = others.Where(other => SourcePresence.IsInside(name, other.FullPath)).Select(other => (Other: other, At: SourcePresence.Rebase(other.FullPath, name, now)!)).ToArray();
        if (name != source.FullPath && alike is { Length: > 0 } && await AnyAtAsync(neighbours)) return null;
        foreach (var (other, folder, at) in alike ?? [])
        {
            if (name != source.FullPath && await AnyAtAsync(others.Where(one => one.Id != other.Id && SourcePresence.IsInside(folder, one.FullPath)).Select(one => (one, one.FullPath)))) continue;
            var its = await MatchAsync(other, at, ct);
            // 那个位置上登记着的一样像，就是它自己的
            if (neighbours.FirstOrDefault(neighbour => Paths.Equals(neighbour.At, at)).Other is { } resident && await MatchAsync(resident, at, ct) >= its) continue;
            if (Paths.Equals(at, other.FullPath)) // 改回了它自己的名字
            {
                if (its != Match.None) return new(other);
                continue;
            }
            var there = SourcePresence.Rebase(source.FullPath, name, folder)!;
            var mine = await MatchAsync(source, there, ct);
            if (source.FileKey == null || other.FileKey == null) // 只知道一共多大的，两边都要一点不差才算
                (its, mine) = (its < Match.Exact ? Match.None : its, mine < Match.Exact ? Match.None : mine);
            var isExchanged = its == Match.None ? other is { FileKey: null, Size: 0 } && mine == Match.Same
                : mine != Match.None && (its >= Match.Mostly || mine >= Match.Mostly || (its, mine) == (Match.Part, Match.Part)) && !await IsAtHomeAsync(other, source, there, mine, ct);
            if (isExchanged && (mine is not (Match.Part or Match.Mostly) || !await IsThirdAsync(other, there))) return new(other, Place: there);
        }
        return null;

        async Task<bool> AnyAtAsync(IEnumerable<(Known Other, string At)> sources)
        {
            foreach (var (one, at) in sources.Take(5))
                if (await MatchAsync(one, at, ct) >= (one.IsFolder ? Match.Like : Match.Exact)) return true;
            return false;
        }

        // 应该在这里的只有一部分在那里，那里更像第三部的，例如用了同一个引擎
        async Task<bool> IsThirdAsync(Known other, string there) => (await CompareAsync(new(there, source.IsFolder), there, source.FileKey,
            others.Where(third => third.IsFolder == source.IsFolder && third.FileKey != null && third.Id != other.Id).ToList(), ct)).Length > 0;
    }

    /// <summary>它自己的还在，别处的只是和它像。</summary>
    /// <param name="source">在 <paramref name="there"/> 的那一条。用同一个引擎的游戏，两部的都有一大半在那里，看哪一部的更多。</param>
    /// <param name="mine">它有多像。</param>
    private async Task<bool> IsAtHomeAsync(Known other, Known source, string there, Match mine, CancellationToken ct) => await MatchAsync(other, other.FullPath, ct) switch
    {
        Match.Same => true,
        Match.Part or Match.Mostly or Match.Exact => !Paths.Equals(there, other.FullPath) || !(await storage.ListAsync(there, () => SeenFile.IsMoreAlike(source.FileKey, other.FileKey, new(there, source.IsFolder)), ct)).Value,
        Match.Like => mine < Match.Mostly && Paths.Equals(there, other.FullPath) && !(await storage.ListAsync(there, () => SeenFile.IsNearer(source.FileKey, other.FileKey, new(there, source.IsFolder)), ct)).Value, // 它自己也改过
        _ => false
    };

    /// <summary>一个位置上现在的，是不是这一条登记时看到的。标识说明是拷出来的另一份的不算。</summary>
    private async Task<Match> MatchAsync(Known source, string path, CancellationToken ct)
    {
        try { return (await (source.IsFolder ? storage.ListAsync(path, () => Look(source, path), ct) : storage.ReadAsync(path, () => Look(source, path), ct))).Value; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Match.None; }
    }

    /// <summary>见 <see cref="MatchAsync"/>。在限时的读取里调用。</summary>
    private Match Look(Known source, string path)
    {
        if (!(source.IsFolder ? Directory.Exists(path) : File.Exists(path))) return Match.None;
        if (IsSameAt(source.FileKey, path)) return Match.Same;
        var match = Compare(source, new PresentFiles(path, source.IsFolder));
        return match >= Match.Part && SeenFile.ReadLargest(source.FileKey) is var (name, largest) && Compare(largest, FileMark.Read(Path.Combine(path, name), storage.Inspect)) == Likeness.Copy ? Match.None : match;
    }

    /// <summary>从标识看得出这里的就是登记的那一个，之后改过也算。标识说不准的，内容也要没有变。在限时的读取里调用。</summary>
    private bool IsSameAt(string? seen, string path) => SeenFile.ReadIdentity(seen) is { } before && storage.Identify(path) is var now && FileIdentity.IsSame(before, now) &&
        (FileIdentity.IsProof(now) || SeenFile.HasSameStamp(seen, path));

    /// <summary>这里现在的，和一条来源登记的是不是同一份。只看大小和修改时间。</summary>
    private static Match Compare(Known source, PresentFiles now) => source.FileKey != null ? SeenFile.Compare(source.FileKey, now)
        : source.Size == 0 ? Match.None : now.Size == source.Size ? Match.Exact : SeenFile.IsClose(now.Size, source.Size) ? Match.Like : Match.None;

    /// <param name="place">要核对的位置。</param>
    /// <param name="look">那里有东西时，看看是什么。在限时的读取里执行。</param>
    private async Task<Home> LookAtHomeAsync(string home, string place, bool isFolder, Func<Home> look, CancellationToken ct)
    {
        var root = FindWatchFolder(place);
        try { return (isFolder ? await storage.ListAsync(home, Look, ct) : await storage.ReadAsync(home, Look, ct, patient: true)).Value; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Home.Unknown; }

        Home Look() => storage.Inspect(home).State switch
        {
            PathState.Present => look(),
            // 上一级也没有了，或者空着，可能只是存储没有接上。在同一个监视文件夹里的可以再往上看
            PathState.Missing when SourcePresence.CanInspectParent(home) ||
                root != null && SourcePresence.IsInside(root, home) && !SourcePresence.IsDisconnected(home, root, isSeparate: true, storage.Inspect) => Home.Gone,
            _ => Home.Unknown
        };
    }

    /// <summary>在同一个监视文件夹里，或者在同一个文件夹里。</summary>
    private bool IsNearby(string one, string other) => FindWatchFolder(one) is { } root ? Paths.Equals(root, FindWatchFolder(other)) : Paths.Equals(Path.GetDirectoryName(one), Path.GetDirectoryName(other));

    /// <summary>它所在的监视文件夹。一层套一层的取最外面的。</summary>
    private string? FindWatchFolder(string path) => config.Source.WatchFolders.Where(folder => !string.IsNullOrWhiteSpace(folder)).Select(SourceDiscovery.Normalize)
        .Where(folder => SourcePresence.IsNested(folder, path)).MinBy(folder => folder.Length);

    private static Likeness? Compare(FileMark? recorded, FileMark? now)
    {
        if (recorded == null || now == null) return null;
        if (FileIdentity.IsSurelySame(recorded.Identity, now.Identity)) return Likeness.Same;
        if (!now.HasSameContent(recorded)) return null;
        if (FileIdentity.IsSame(recorded.Identity, now.Identity)) return Likeness.Same;
        return FileIdentity.IsCopy(recorded.Identity, now.Identity) ? Likeness.Copy : Likeness.Unclear;
    }

    /// <summary>就是监视的文件夹（或者监视的在它里面），或者里面的文件太多，放着的不止一部作品。</summary>
    private async Task<bool> IsShelfAsync(string folder, CancellationToken ct) =>
        config.Source.WatchFolders.Any(watched => !string.IsNullOrWhiteSpace(watched) && SourcePresence.IsInside(folder, SourceDiscovery.Normalize(watched))) ||
        (await storage.ListAsync(folder, () => !SourceContent.List(folder).Skip(MostFiles).Any(), ct)).Value != true;

    private Task<List<Known>> FindByIdentityAsync(int[] own, string key, CancellationToken ct)
    {
        var part = key[(key.IndexOf(':') + 1)..]; // 少掉的那一段可能在中间
        return FindAsync(s => !own.Contains(s.Id) && (s.FileKey!.Contains(part) || s.EntryFileKey!.Contains(part)), ct);
    }

    private async Task<FileMark?> ReadAsync(string path, FileMark? recorded, CancellationToken ct) =>
        (await storage.ReadAsync(path, () => FileMark.Read(path, storage.Inspect, recorded), ct, patient: true)).Value;

    // 记录里大小后面接着修改时间。修改时间的精度可能不一样，所以只按大小找，再逐个比较
    private static string? SizeOf(FileStamp? stamp) => stamp is { } file ? $"{file.Size:x}:" : null;
}
