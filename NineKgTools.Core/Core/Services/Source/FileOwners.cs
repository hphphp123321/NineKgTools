using System.Collections.Concurrent;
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
/// <param name="Place">这里的不知道是谁的，但是登记的那些现在在这个位置上，那里登记着的是那一部。</param>
public sealed record Occupant(string Title, bool IsEntryOnly = false, string? Place = null)
{
    /// <summary>给用户看的说明，前面接上什么没有做成。</summary>
    public string Describe() => IsEntryOnly
        ? $"入口文件现在是“{Title}”的，可能是存储断开或者程序没有运行的时候换过。请核对之后把它们换回来。确实要用这个文件的话，重新选择一次入口"
        : Place != null
        ? $"登记的文件现在在“{Place}”，可能是存储断开或者程序没有运行的时候和“{Title}”换过名字。请核对之后把名字改回来。“{Title}”已经不在了的话，把它从库中移除，再重新扫描"
        : $"这个位置上现在是“{Title}”的文件，可能是存储断开或者程序没有运行的时候换过名字。请核对之后把名字改回来，或者把已经不在了的那一部从库中移除，再重新扫描";
}

/// <summary>
/// 一个位置上现在放着谁的文件。没有在监听的时候换过、又认不准的，记录留在原处（见 <see cref="UnnoticedRenames"/>），
/// 打开之前、跟着改名走之前都要看一眼，不能把另一部作品当成这一部。两处用同样的规则：这里说了是另一部的，用户照说明把名字改回来时，记录才不会又跟错。
/// 和另一部登记过的一模一样，可能是换过名字，也可能只是拷过来的（备份、换上音质更好的一份、同一个引擎的启动程序），拷过来的要照常打开。
/// 所以还要看那一部自己的位置：还是它的，或者读不到，就是拷过来的；放着应该在这里的，或者又放着第三部的，就是换过了。
/// </summary>
internal sealed class FileOwners(MediaDbContext db, StorageProbe storage, Config config)
{
    /// <summary>登记过的一条来源。</summary>
    /// <param name="Title">还没有入库时为空。</param>
    public sealed record Known(int Id, string FullPath, string? EntryFilePath, bool IsFolder, string? FileKey, string? EntryFileKey, string? Title)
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

        /// <summary>是文件夹里的入口，不是来源自己。</summary>
        public bool IsEntry { get; init; }

        /// <summary>里面应该有的，现在是不是在另一部的文件夹里。在限时的读取里调用。</summary>
        public Func<Known, bool>? IsThere { get; init; }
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

        /// <summary>放着不认识的。</summary>
        Replaced,

        /// <summary>没有了。</summary>
        Gone
    }

    /// <summary>里面的文件比这还多的，是放着很多作品的架子，不是一部作品。</summary>
    private const int MostFiles = 500;

    /// <summary>打开一部作品时，最多用多久去找它登记的那些在不在旁边。登记得很多时不能让用户一直等。</summary>
    private static readonly TimeSpan LookingLimit = TimeSpan.FromSeconds(2);

    private static readonly StringComparer Paths = SourceDiscovery.PathComparer;

    public Task<List<Known>> FindAsync(Expression<Func<MediaSource, bool>> which, CancellationToken ct) => db.MediaSources.AsNoTracking().Where(which)
        .Select(s => new Known(s.Id, s.FullPath, s.EntryFilePath, s.IsFolder, s.FileKey, s.EntryFileKey, s.MediaBase!.Title)).ToListAsync(ct);

    /// <summary>打开这部作品，会不会打开另一部的文件。</summary>
    /// <returns>不会，或者说不清时为空。</returns>
    public async Task<Occupant?> FindOccupantAsync(Known source, CancellationToken ct) =>
        await FindAsync(source, source.FullPath, ct) is { } found ? new(found.Owner.Name, found.IsEntryOnly, found.Place) : null;

    /// <summary>
    /// 改了名的那一个现在在 <paramref name="place"/>，它是不是登记过的另一条来源，而不是原来的名字上登记着的。
    /// 系统说改了名的就是它，所以要能证明是另一条的才算，不然记录和收藏就跟不过去了，通知也不会再来。
    /// </summary>
    /// <param name="source">原来的名字上登记着的那一条。</param>
    /// <returns>那一条登记的位置。不是，或者说不清时为空。</returns>
    public async Task<string?> FindOwnerPathAsync(Known source, string place, CancellationToken ct) =>
        await FindAsync(source, place, ct) is { } found ? found.Place ?? found.Owner.FullPath : null;

    private sealed record Finding(Known Owner, bool IsEntryOnly = false, string? Place = null);

    /// <summary>要看来源自己、它的入口，还有上级文件夹。</summary>
    /// <param name="place">来源现在的位置。刚改了名的，和登记的不一样，这时不看入口。</param>
    private async Task<Finding?> FindAsync(Known source, string place, CancellationToken ct)
    {
        var oldPath = place == source.FullPath ? null : source.FullPath;
        try
        {
            var path = oldPath == null && source.EntryFilePath is { Length: > 0 } entry ? entry : source.IsFolder ? null : place;
            var isItself = path != null && Paths.Equals(path, place);
            var recorded = isItself ? SeenFile.ReadFile(source.FileKey) : FileMark.Parse(source.EntryFileKey);
            var file = path == null ? null : await ReadAsync(path, ct);
            // 就是登记的那个文件，旁边的换没换过都没有关系
            if (file != null && FileIdentity.IsSame(recorded?.Identity, file.Identity)) return null;

            var (isPresent, isOwn, owner) = await FindOwnerAsync(new Place(place, source.IsFolder, [source.Id], source.FileKey) { OldPath = oldPath }, ct);
            if (owner != null) return new(owner);
            var isUnchanged = file?.HasSameStamp(recorded) == true;
            if (file != null && !isUnchanged)
            {
                // 选的入口可能是单独登记过的一首
                if (!isItself) (_, _, owner) = await FindOwnerAsync(new Place(path!, IsFolder: false, [source.Id], SeenFile.Describe(recorded)) { IsEntry = true }, ct);
                owner ??= await FindFileOwnerAsync(source.Id, isItself ? source.FullPath : path!, isItself ? Path.GetDirectoryName(source.FullPath)! : place, file, recorded, ct);
                if (owner != null) return new(owner, IsEntryOnly: !isItself);
            }
            if (isOwn || isUnchanged && isItself) return null;

            // 单看它自己说不清时，上级文件夹换成了另一部作品的，里面的也就是那一部的。没有登记过的上级也要看，登记的可能只是里面的一首
            var missing = isUnchanged ? null : recorded; // 应该在这里，现在不在了的
            var folders = new List<string>();
            for (var folder = Path.GetDirectoryName(place); folder != null; folder = Path.GetDirectoryName(folder)) folders.Add(folder);
            var registered = (await FindAsync(s => s.IsFolder && folders.Contains(s.FullPath), ct)).ToDictionary(s => s.FullPath, Paths);
            var isShelf = false;
            foreach (var folder in folders)
            {
                // 刚改过来的，这一级登记着的不是它原来所在的那一部
                var parent = registered.GetValueOrDefault(folder) is { } found && SourcePresence.IsInside(folder, source.FullPath) ? found : null;
                if (parent == null && (isShelf = isShelf || await IsShelfAsync(folder, ct))) continue;
                (_, isOwn, owner) = await FindOwnerAsync(new Place(folder, IsFolder: true, parent == null ? [source.Id] : [source.Id, parent.Id], parent?.FileKey)
                {
                    IsThere = missing != null || source.FileKey != null ? IsThere : null
                }, ct);
                if (owner != null) return new(owner);
                if (isOwn) return null;

                // 应该在这里的，现在在那一部的文件夹里。那一部登记时就有的不算，那是它自己的一份
                bool IsThere(Known one)
                {
                    var from = oldPath != null && SourcePresence.IsInside(folder, oldPath) ? oldPath : place; // 自己改了名的，在那边还是原来的名字
                    return missing != null && !SeenFile.HasFile(one.FileKey, missing) && FileMark.Read(SourcePresence.Rebase(isItself ? from : path, folder, one.FullPath)!, storage.Inspect)?.IsSame(missing) == true ||
                        source.IsFolder && SourcePresence.Rebase(from, folder, one.FullPath) is { } inside && Directory.Exists(inside) && SeenFile.IsMostlyIn(source.FileKey, one.FileKey, inside);
                }
            }
            // 那一部改过，或者没有记过，单看这里的认不出来。应该在这里的在那一部的位置上，也就知道换过了
            return isPresent ? await FindElsewhereAsync(source, place, ct) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Debug(ex, "没能核对这里是谁的文件: {Path}", place); }
        return null;
    }

    /// <summary>一个位置上现在是哪一条来源登记过的，文件夹和单个文件都一样。</summary>
    /// <param name="only">只和这一条比。为空时和登记过的全部比。</param>
    /// <returns>IsOwn 是能确定就是应该在这里的那一条。Owner 是现在放在这里的另一条。都说不清时两样都没有。</returns>
    private async Task<(bool IsPresent, bool IsOwn, Known? Owner)> FindOwnerAsync(Place place, CancellationToken ct, Known? only = null)
    {
        var (own, before) = (place.Own, SeenFile.ReadIdentity(place.FileKey));
        var (isPresent, now, isUnchanged, size) = (await storage.ReadAsync(place.Path, () => (place.IsFolder ? Directory.Exists(place.Path) : File.Exists(place.Path),
            storage.Identify(place.Path), SeenFile.HasSameContent(place.FileKey, place.Path), place.IsFolder ? null : FileStamp.Read(place.Path)), ct, patient: true)).Value;
        if (!isPresent) return default; // 没有答复的也一样
        var (recorded, key) = (FileIdentity.GetKey(before), FileIdentity.GetKey(now));
        if (key != null && key == recorded) return (true, true, null);
        if (key != null)
            foreach (var other in (only != null ? [only] : await FindByIdentityAsync(own, key, ct)).Where(other => other.IsFolder == place.IsFolder && other.Key == key))
                if (Paths.Equals(other.FullPath, place.Path) || await LookAtHomeAsync(other.FullPath, place.Path, place.IsFolder, () => IsItselfAt(other) ? Home.Kept : IsMineAt(other) ? Home.Swapped : Home.Replaced, ct) is var home &&
                    (home == Home.Swapped || home != Home.Kept && other.Title != null)) return (true, false, other);

        // 最大的那个文件没有变，也没有别的作品带着一样的，就是自己的。两个游戏可能带着一模一样的运行库，那时要把里面的都比一遍
        var part = SizeOf(isUnchanged ? SeenFile.ReadLargest(place.FileKey)?.File.Stamp : size) ?? "";
        var others = only != null ? [only] : place is { IsEntry: true, FileKey: null } ? [] : await FindAsync(s => !own.Contains(s.Id) && s.IsFolder == place.IsFolder && s.FileKey != null && s.FileKey.Contains(part), ct);
        var here = new PresentFiles(place.Path, place.IsFolder);
        var alike = others.Count == 0 ? [] : await CompareAsync(here, place.Path, place.FileKey, others, ct);
        foreach (var (other, isWhole, isOverOwn, likeness) in alike)
        {
            // 没有记过这里应该是什么的，也可能只是用了同一个引擎，要一个不少才算
            var isLikely = isWhole || place.FileKey != null || only != null;
            if (isLikely && Paths.Equals(other.FullPath, place.Path)) return (true, false, other); // 改回了它自己的名字
            if (await JudgeAsync(other, likeness, here) switch
            {
                Home.Swapped => true,
                Home.Kept => false,
                _ when other.Title == null || likeness == Likeness.Copy => false, // 没有入库的，是用户拿它换掉了这里原来的：把新版放进来，删掉旧的，再改成旧的名字
                Home.Passed => true,
                _ when isOverOwn => false, // 自己的大部分还在，多出来的可能是用户放进来的
                _ when likeness == Likeness.Same => true,
                Home.Replaced => isLikely,
                // 它自己的位置空着，也可能是用户删掉了多余的一份。所以要一个不少都在这里，在同一个监视文件夹里，并且知道这里应该是什么。
                // 刚改了名的，原来的名字又给了别的才像是在换名字
                Home.Gone => isWhole && IsNearby(other.FullPath, place.Path) &&
                    (place.OldPath == null ? place.FileKey != null : (await storage.ReadAsync(place.OldPath, () => SourcePresence.Exists(place.OldPath), ct)).Value),
                _ => false
            }) return (true, false, other);
        }
        // 有更像的，就说不清是不是自己的了。标识说明是另一个文件夹的，一个不少都还在才是搬过来的它。刚改了名的也要有这样的把握，跟错了会指到别人的文件上
        if (alike.Length > 0) isUnchanged = false;
        if (isUnchanged && place.IsFolder && (place.OldPath != null || FileIdentity.IsCopy(before, now)))
            isUnchanged = (await storage.ListAsync(place.Path, () => SeenFile.HasAll(place.FileKey, here), ct)).Value;
        return (true, isUnchanged, null);

        async Task<Home> JudgeAsync(Known other, Likeness likeness, PresentFiles here)
        {
            var resident = default(Resident);
            var home = await LookAtHomeAsync(other.FullPath, place.Path, place.IsFolder, () =>
            {
                if (IsMineAt(other)) return Home.Swapped;
                resident = SeenFile.FindResident(other.FileKey, place.FileKey, here, new PresentFiles(other.FullPath, place.IsFolder));
                return resident == Resident.Its ? Home.Kept : resident == Resident.Mine || place.IsThere?.Invoke(other) == true ? Home.Swapped : IsItselfAt(other) ? Home.Kept : Home.Replaced;
            }, ct);
            if (home != Home.Replaced || likeness == Likeness.Copy) return home;
            if (await IsPassedOnAsync(other)) return Home.Passed;
            return likeness == Likeness.Same ? home : resident switch { Resident.LikeMine => Home.Swapped, Resident.LikeIts => Home.Kept, _ => home };
        }

        // 那一部自己的位置上，从标识看得出来是它自己，或者是应该在这里的。在限时的读取里调用
        bool IsItselfAt(Known other) => other.Key is { } its && its == FileIdentity.GetKey(storage.Identify(other.FullPath));
        bool IsMineAt(Known other) => recorded != null && recorded == FileIdentity.GetKey(storage.Identify(other.FullPath));

        // 那一部的位置上放着第三部的，第三部也不在它自己的位置上
        async Task<bool> IsPassedOnAsync(Known other)
        {
            var part = place.IsFolder ? "" : SizeOf((await storage.ReadAsync(other.FullPath, () => FileStamp.Read(other.FullPath), ct)).Value) ?? "?";
            var thirds = await FindAsync(s => s.Id != other.Id && !own.Contains(s.Id) && s.IsFolder == place.IsFolder && s.FileKey != null && s.FileKey.Contains(part), ct);
            var there = new PresentFiles(other.FullPath, place.IsFolder);
            foreach (var (third, _, _, likeness) in await CompareAsync(there, other.FullPath, other.FileKey, thirds, ct))
                if (likeness != Likeness.Copy && await LookAtHomeAsync(third.FullPath, place.Path, place.IsFolder, () =>
                        SeenFile.FindResident(third.FileKey, other.FileKey, there, new PresentFiles(third.FullPath, place.IsFolder)) == Resident.Its ? Home.Kept : Home.Replaced, ct) is not (Home.Kept or Home.Unknown))
                    return true;
            return false;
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
    private async Task<Known?> FindFileOwnerAsync(int source, string path, string root, FileMark file, FileMark? recorded, CancellationToken ct)
    {
        foreach (var claim in await FindClaimsAsync(source, file))
            if (claim.State == Home.Swapped || claim.Likeness == Likeness.Same && claim.State != Home.Kept && claim.Other.Title != null ||
                claim is { State: Home.Replaced, Likeness: not Likeness.Copy } && await IsRotatedAsync(claim)) return claim.Other;
        return null;

        async Task<Claim[]> FindClaimsAsync(int except, FileMark file)
        {
            var others = FileIdentity.GetKey(file.Identity) is { } key ? await FindByIdentityAsync([except], key, ct) : [];
            if (SizeOf(file.Stamp) is { } size) others.AddRange(await FindAsync(s => s.Id != except && (s.IsFolder && s.FileKey!.Contains(size) || s.EntryFileKey!.Contains(size)), ct));
            var claims = others.DistinctBy(other => other.Id).SelectMany(other => ListClaims(other, file))
                .Where(claim => recorded != null || claim.Likeness == Likeness.Same).ToArray(); // 没有记过应该是哪一个，看不出换没换
            // 用同一个启动程序的游戏可能有很多，一起看
            await Parallel.ForEachAsync(Enumerable.Range(0, claims.Length), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (i, token) =>
            {
                FileMark? now = null;
                var state = await LookAtHomeAsync(claims[i].Home, path, isFolder: false, () => (now = FileMark.Read(claims[i].Home, storage.Inspect)) == null ? Home.Unknown
                    : now.IsSame(file) ? Home.Kept : now.IsSame(recorded) ? Home.Swapped : Home.Replaced, token);
                claims[i] = claims[i] with { State = state, Now = now };
            });
            return claims;
        }

        IEnumerable<Claim> ListClaims(Known other, FileMark file)
        {
            if (other.EntryFilePath is { Length: > 0 } entry && Compare(FileMark.Parse(other.EntryFileKey), file) is { } launcher) yield return new(other, entry, launcher);
            // 没有选过入口，或者登记的是它所在的整张专辑
            else if (other.IsFolder && SeenFile.HasFile(other.FileKey, file)) yield return new(other, SourcePresence.Rebase(path, root, other.FullPath)!, Likeness.Unclear);
        }

        // 几部一起轮换的，它的位置上放着的是第三部的。顺着一直找下去，最后找到了应该在这里的
        async Task<bool> IsRotatedAsync(Claim first)
        {
            var (seen, next) = (new HashSet<string>(Paths) { path, first.Home }, new Stack<Claim>([first]));
            while (next.TryPop(out var lost))
                foreach (var claim in await FindClaimsAsync(lost.Other.Id, lost.Now!))
                {
                    if (claim.Likeness == Likeness.Copy || !seen.Add(claim.Home)) continue;
                    if (claim.State == Home.Swapped) return true;
                    if (claim.State == Home.Replaced) next.Push(claim);
                }
            return false;
        }
    }

    /// <summary>应该在这里的那些，现在是不是在旁边另一部的位置上，而且不是拷过去的一份。</summary>
    /// <param name="place">来源现在的位置，放着的不是登记的那些。</param>
    private async Task<Finding?> FindElsewhereAsync(Known source, string place, CancellationToken ct)
    {
        if (source.FileKey == null) return null;
        var isRenamed = place != source.FullPath;
        // 改走的是别的，它自己已经回到了原来的名字上。照说明把名字改回来，改到一半的时候是这样
        if (isRenamed && (await storage.ListAsync(source.FullPath, () => SourcePresence.Exists(source.FullPath) &&
                SeenFile.IsMostlyIn(source.FileKey, new(source.FullPath, source.IsFolder), than: new(place, source.IsFolder)), ct)).Value) return new(source, Place: source.FullPath);
        if ((FindWatchFolder(source.FullPath) ?? Path.GetDirectoryName(source.FullPath)) is not { } root) return null;
        // 换了名字的只会是其中一级。那一级旁边登记过的，里面同样的位置都看一遍
        var names = source.FullPath.Split(Path.DirectorySeparatorChar);
        var places = new Dictionary<string, int>(Paths);
        foreach (var other in await SourceService.Inside(db, root).AsNoTracking().Where(s => s.Id != source.Id).Select(s => new { s.Id, s.FullPath, s.IsFolder }).ToListAsync(ct))
        {
            var its = other.FullPath.Split(Path.DirectorySeparatorChar);
            var level = Enumerable.Range(0, Math.Min(names.Length, its.Length)).FirstOrDefault(i => !Paths.Equals(names[i], its[i]), -1);
            if (level < 0) continue; // 一个在另一个里面
            if (level == names.Length - 1 && source.IsFolder != (other.IsFolder || its.Length > names.Length)) continue; // 文件夹和单个文件换不了
            var neighbour = string.Join(Path.DirectorySeparatorChar, [.. names[..level], its[level], .. names[(level + 1)..]]);
            if (!places.TryAdd(neighbour, other.Id) && Paths.Equals(neighbour, other.FullPath)) places[neighbour] = other.Id;
        }

        var found = new ConcurrentBag<string>();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(isRenamed ? storage.ListLimit : LookingLimit);
        try
        {
            await Parallel.ForEachAsync(places.Keys.Where(path => !Paths.Equals(path, place)), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = limit.Token }, async (path, token) =>
            {
                try { if ((await storage.ReadAsync(path, () => IsAt(path), token)).Value) found.Add(path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Debug(ex, "没能核对来源: {Path}", path); }
            });
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        foreach (var path in found.Order(StringComparer.Ordinal))
        {
            var id = places[path];
            var holder = (await FindAsync(s => s.Id == id, ct)).SingleOrDefault();
            if (holder == null) continue;
            var isExact = Paths.Equals(holder.FullPath, path);
            if ((await FindOwnerAsync(new Place(path, source.IsFolder, isExact ? [holder.Id] : [], isExact ? holder.FileKey : null), ct,
                    only: source with { FullPath = place, Title = source.Name })).Owner != null) return new(holder, Place: path);
        }
        return null;

        bool IsAt(string path) => storage.Identify(path) is var now && source.Key is { } key && key == FileIdentity.GetKey(now) ||
            !FileIdentity.IsCopy(SeenFile.ReadIdentity(source.FileKey), now) && SeenFile.HasSameContent(source.FileKey, path);
    }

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
        .Where(folder => SourcePresence.IsInside(folder, path) && !Paths.Equals(folder, path)).MinBy(folder => folder.Length);

    private static Likeness? Compare(FileMark? recorded, FileMark? now)
    {
        if (recorded == null || now == null) return null;
        if (FileIdentity.IsSame(recorded.Identity, now.Identity)) return Likeness.Same;
        if (!now.HasSameStamp(recorded)) return null;
        return FileIdentity.IsCopy(recorded.Identity, now.Identity) ? Likeness.Copy : Likeness.Unclear;
    }

    /// <summary>是监视的文件夹，或者里面的文件太多，放着的不止一部作品。</summary>
    private async Task<bool> IsShelfAsync(string folder, CancellationToken ct) =>
        config.Source.WatchFolders.Any(watched => !string.IsNullOrWhiteSpace(watched) && Paths.Equals(SourceDiscovery.Normalize(watched), folder)) ||
        (await storage.ListAsync(folder, () => !SourceContent.List(folder).Skip(MostFiles).Any(), ct)).Value != true;

    private Task<List<Known>> FindByIdentityAsync(int[] own, string key, CancellationToken ct)
    {
        var part = key[(key.IndexOf(':') + 1)..]; // 少掉的那一段可能在中间
        return FindAsync(s => !own.Contains(s.Id) && (s.FileKey!.Contains(part) || s.EntryFileKey!.Contains(part)), ct);
    }

    private async Task<FileMark?> ReadAsync(string path, CancellationToken ct) =>
        (await storage.ReadAsync(path, () => FileMark.Read(path, storage.Inspect), ct, patient: true)).Value;

    // 记录里大小后面接着修改时间。修改时间的精度可能不一样，所以只按大小找，再逐个比较
    private static string? SizeOf(FileStamp? stamp) => stamp is { } file ? $"{file.Size:x}:" : null;
}
