using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Files;
using Serilog;

namespace NineKgTools.Core.Services.Source;

/// <summary>
/// 没有在监听的时候（存储断开了、程序没有运行），里面的文件和文件夹可能改过名、互换过名字，系统不会再说。
/// 互换之后名字都还在，里面也可能都有同名的文件，光看路径看不出来，收藏却已经指向了另一部作品。
/// 这里按登记时记下的文件标识，把记录对到现在的位置上。文件夹自己的标识说不准时，看里面最大的那个文件，见 <see cref="SeenFile.IsMovedTo"/>。
/// 重新挂载之后标识只剩一半对得上的，内容也要一点没有变，见 <see cref="IsHalfKnown"/>。认不准的留在原处，打开时由 <see cref="SourceService.FindOccupantAsync"/> 说明。
/// </summary>
internal sealed class UnnoticedRenames(MediaDbContext db, StorageProbe storage)
{
    private static readonly StringComparer Paths = SourceDiscovery.PathComparer;

    /// <param name="Key">登记时的标识，见 <see cref="FileIdentity.GetKey"/>。</param>
    private sealed record Registered(int Id, string Path, bool IsFolder, string FileKey, string Key)
    {
        /// <summary>登记时的标识，完整的。</summary>
        public string? Identity { get; } = SeenFile.ReadIdentity(FileKey);
    }

    /// <param name="Moved">改过的记录原来的位置，和现在的位置。</param>
    /// <param name="Renamed">换了名字、还没有识别成的来源现在的位置，值得按新名字再识别一次。</param>
    /// <param name="Strangers">登记的位置上现在认不出是它的，见 <see cref="FindStrangersAsync"/>。没有要求看时是空的。</param>
    /// <param name="Replaced">
    /// 第一层的文件换成了别的，原来的那一个还在，只是叫别的名字。可能是改标签的软件留的备份，也可能是用户拿别的换了进来，分不清，记录留在原处，但是也算认不出来。没有要求看时也有。
    /// 文件夹里面的不算，它们跟着文件夹走，不管叫这个名字的是哪一个。
    /// </param>
    /// <param name="Skipped">由别处去管、没有看的。</param>
    public sealed record Result(IReadOnlyDictionary<string, string> Moved, IReadOnlyList<string> Renamed, IReadOnlyList<string> Strangers, IReadOnlyList<string> Replaced, IReadOnlyList<string> Skipped);

    /// <param name="Size">入库时一共多大，不知道时为 0。0.3.0 之前从 DLsite 入库的，记的是作品页上写的容量，不是磁盘上的大小，也当作不知道。</param>
    private sealed record Row(int Id, string Path, bool IsFolder, string? FileKey, long Size);

    /// <param name="folder">只看它里面登记过的来源。</param>
    /// <param name="isElsewhere">由别处去管的位置：改名还没有处理完的，里面单独监视着的文件夹。</param>
    /// <param name="hasDoubts">还要看哪些认不出来，见 <see cref="WatchedFolder.HasDoubts"/>。</param>
    public async Task<Result> FollowAsync(string folder, Func<string, bool> isElsewhere, CancellationToken ct, bool hasDoubts = false)
    {
        folder = SourceDiscovery.Normalize(folder);
        var rows = (await SourceService.Inside(db, folder).AsNoTracking()
            .Select(s => new { s.Id, s.FullPath, s.IsFolder, s.FileKey, Size = (long?)s.MediaBase!.Size, s.MediaBase!.Links }).ToListAsync(ct))
            .Select(s => new Row(s.Id, s.FullPath, s.IsFolder, s.FileKey, s.Links?.FirstOrDefault()?.Host.EndsWith("dlsite.com", StringComparison.OrdinalIgnoreCase) == true ? 0 : s.Size ?? 0)).ToLookup(row => isElsewhere(row.Path));
        var sources = rows[false].Select(row => FileIdentity.GetKey(SeenFile.ReadIdentity(row.FileKey)) is { } key
            ? new Registered(row.Id, row.Path, row.IsFolder, row.FileKey!, key) : null).OfType<Registered>().ToArray();

        // 每个位置上现在是哪一个，系统说没有这个名字的为空字符串。读不到的不在里面，它们的记录不动
        var places = new ConcurrentDictionary<string, string>(Paths);
        var identities = new ConcurrentDictionary<string, string>(Paths); // 同上，完整的标识
        await LookAsync(sources.Select(source => source.Path));
        var displaced = sources.Where(source => places.TryGetValue(source.Path, out var now) && now != source.Key).ToArray();
        var moves = new Dictionary<Registered, string>();
        if (displaced.Length == 0) return await FinishAsync(new Dictionary<int, string>(), []);

        // 换到了没有登记过的名字上的，到原来所在的文件夹里去找
        var found = places.Values.ToHashSet();
        foreach (var parent in displaced.Where(source => !found.Contains(source.Key)).Select(source => Path.GetDirectoryName(source.Path)!).ToHashSet(Paths))
        {
            try
            {
                var (_, entries) = await storage.ListAsync(parent, () => StorageProbe.Reporting(Directory.EnumerateFileSystemEntries(parent)).ToArray(), ct);
                await LookAsync((entries ?? []).Where(path => !places.ContainsKey(path) && !isElsewhere(path)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Debug(ex, "没能列出文件夹: {Path}", parent); }
        }

        // 同一个文件登记过两次，或者在两个位置上都看到（硬链接），认不准是哪一个
        var owners = sources.GroupBy(source => source.Key).ToDictionary(group => group.Key, group => group.Count());
        var at = places.Where(place => place.Value.Length > 0).GroupBy(place => place.Value, place => place.Key).ToDictionary(group => group.Key, group => group.ToArray());
        var folders = new List<(string From, string To)>(); // 认准了改过名的
        foreach (var source in displaced)
        {
            if (owners[source.Key] > 1 || at.GetValueOrDefault(source.Key) is not [var place]) continue;
            // 单个文件的名字又给了没有登记过的文件时分不清：改标签的软件会把原文件改名留作备份，再把写好的改成原来的名字，这时记录要留在原处
            if (!source.IsFolder && places[source.Path] is { Length: > 0 } now && !owners.ContainsKey(now)) continue;
            moves[source] = place;
            if (source.IsFolder) folders.Add((source.Path, place));
            else if (FindRenamedFolder(source.Path, place) is { } renamed) folders.Add(renamed);
        }
        // FAT32 上改一次名，文件夹自己的编号就可能变，创建时间和里面的文件不会。只跟里面的走，专辑和它的歌就分开了
        var likely = new ConcurrentDictionary<Registered, string>();
        var halves = identities.SelectMany(place => FileIdentity.GetHalves(place.Value).Select(half => (Half: half, Path: place.Key))).ToLookup(place => place.Half, place => place.Path);
        await Parallel.ForEachAsync(displaced.Where(source => source.IsFolder && !moves.ContainsKey(source) && owners[source.Key] == 1 && !FileIdentity.IsProof(source.Identity)),
            new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (source, token) =>
            {
                if (await IsAsync(source.Path, () => SeenFile.IsProven(source.FileKey, identity: null, source.Path, storage.Inspect), token)) return; // 里面还是原来的，只是编号变了
                await FindAsync(source, now => FileIdentity.HasSameCreationTime(source.Identity, now), path => SeenFile.IsMovedTo(source.FileKey, path, storage.Inspect), token);
            });
        // 重新挂载之后，网络盘上常常只剩编号或者创建时间对得上。原来的名字也没有了的，内容一点没有变才算
        var registered = sources.Select(source => source.Path).ToHashSet(Paths);
        await Parallel.ForEachAsync(displaced.Where(source => !moves.ContainsKey(source) && owners[source.Key] == 1 && FileIdentity.IsProof(source.Identity) && places[source.Path].Length == 0),
            new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (source, token) =>
                await FindAsync(source, now => IsHalfKnown(source, now), path => !registered.Contains(path) && SeenFile.HasWholeContent(source.FileKey, path, source.IsFolder), token));
        // 几条记录都像是到了同一个位置的，分不清是哪一条，都留在原处
        var claimed = moves.Values.ToHashSet(Paths);
        foreach (var claims in likely.GroupBy(move => move.Value, Paths))
        {
            if (claimed.Contains(claims.Key) || claims.Count() > 1) continue;
            var source = claims.Single().Key;
            moves[source] = claims.Key;
            if (source.IsFolder) folders.Add((source.Path, claims.Key));
        }
        // 文件夹改了名，里面的都跟着，不管原来的位置上现在有什么
        foreach (var source in displaced.Where(source => !moves.ContainsKey(source) && owners[source.Key] == 1))
            foreach (var (from, to) in folders.Where(renamed => SourcePresence.IsInside(renamed.From, source.Path)).OrderByDescending(renamed => renamed.From.Length))
            {
                var place = SourcePresence.Rebase(source.Path, from, to)!;
                if (!places.ContainsKey(place)) await LookAsync([place]);
                if (places.GetValueOrDefault(place) != source.Key && !(IsHalfKnown(source, identities.GetValueOrDefault(place)) &&
                    await IsAsync(place, () => SeenFile.HasWholeContent(source.FileKey, place, source.IsFolder), ct))) continue;
                moves[source] = place;
                break;
            }
        var (gone, toRetry) = moves.Count == 0 ? (new Dictionary<int, string>(), []) : await MoveAsync(moves, ct);
        return await FinishAsync(gone, toRetry);

        async Task<Result> FinishAsync(IReadOnlyDictionary<int, string> gone, IReadOnlyList<string> toRetry)
        {
            var moved = sources.Where(source => gone.ContainsKey(source.Id)).ToDictionary(source => source.Path, source => moves[source], Paths);
            var (skipped, present) = (rows[true].Select(row => row.Path).ToArray(), places.Values.ToHashSet());
            var changed = displaced.Where(source => !gone.ContainsKey(source.Id) && places[source.Path].Length > 0).ToLookup(source => present.Contains(source.Key) && Paths.Equals(Path.GetDirectoryName(source.Path), folder));
            var replaced = new List<string>();
            foreach (var source in changed[true])
                if (!await IsAsync(source.Path, () => SeenFile.HasSameContent(source.FileKey, source.Path), ct)) replaced.Add(source.Path);
            if (!hasDoubts) return new(moved, toRetry, [], replaced, skipped);

            // 登记时放着它的还是现在这个文件夹的，换过内容也还是它
            await LookAsync(sources.Select(source => Path.GetDirectoryName(source.Path)!).Distinct(Paths).Where(parent => !places.ContainsKey(parent)));
            var known = gone.Keys.Concat(sources.Except(displaced).Where(source => places.ContainsKey(source.Path)).Concat(changed[false].Where(source => IsAtHome(source.Path, source.FileKey) == true)).Select(source => source.Id)).ToHashSet();
            return new(moved, toRetry, await FindStrangersAsync([.. rows[false]], known, row => IsAtHome(row.Path, row.FileKey), ct), replaced, skipped);

            bool? IsAtHome(string path, string? seen) => SeenFile.IsAtHome(seen, identities.GetValueOrDefault(path), identities.GetValueOrDefault(Path.GetDirectoryName(path)!));
        }

        async Task LookAsync(IEnumerable<string> paths) =>
            await Parallel.ForEachAsync(paths, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (path, token) =>
            {
                try
                {
                    if ((await storage.ReadAsync(path, () => Look(path), token, patient: true)).Value is not { } identity) return;
                    places[path] = FileIdentity.GetKey(identity) ?? "";
                    if (identity.Length > 0) identities[path] = identity;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Debug(ex, "没能核对来源: {Path}", path); }
            });

        // 找出对得上的位置，只有一处才算
        async Task FindAsync(Registered source, Func<string, bool> isAlike, Func<string, bool> isThere, CancellationToken token)
        {
            var there = new List<string>();
            foreach (var path in FileIdentity.GetHalves(source.Identity).SelectMany(half => halves[half]).Distinct(Paths).Where(path => !Paths.Equals(path, source.Path)))
                if (isAlike(identities[path]) && await IsAsync(path, () => isThere(path), token)) there.Add(path);
            if (there is [var place]) likely[source] = place;
        }

        async Task<bool> IsAsync(string path, Func<bool> check, CancellationToken token)
        {
            try { return (await storage.ReadAsync(path, check, token, patient: true)).Value; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }

        // 单独挂载的存储没有接上时，系统对它上面的文件回答的也是没有这个名字
        string? Look(string path) => storage.Identify(path) is { } identity && FileIdentity.GetKey(identity) != null ? identity :
            (SourcePresence.Probe(path) == PathState.Missing && !SourcePresence.IsDisconnected(path, folder, isSeparate: true, storage.Inspect) ? "" : null);
    }

    /// <summary>
    /// 哪些在登记的位置上认不出来：不在了、读不到，或者那里的标识和内容都对不上。存储断开时露出来的挂载点里，同名的就是这样。
    /// 每一条只看它自己的凭据，别的内容都对得上也说明不了它：挂载点里可能留着大部分作品的拷贝。
    /// 升级之前登记的没有记过是哪些文件，大小也对不上的，要看这里是不是原来的存储。
    /// </summary>
    /// <param name="known">标识已经对上了的，还有在原来的文件夹里换过内容的。</param>
    /// <param name="isAtHome">登记时放着它的还是现在这个文件夹，见 <see cref="SeenFile.IsAtHome"/>。</param>
    private async Task<IReadOnlyList<string>> FindStrangersAsync(Row[] rows, HashSet<int> known, Func<Row, bool?> isAtHome, CancellationToken ct)
    {
        var options = new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct };
        var (strangers, there) = (new ConcurrentBag<string>(), new ConcurrentDictionary<string, bool>(Paths));
        await Parallel.ForEachAsync(rows.Where(row => row.FileKey != null && !known.Contains(row.Id)), options, async (row, token) =>
        {
            if (!await IsAsync(row, () => SeenFile.HasSameContent(row.FileKey, row.Path), token)) strangers.Add(row.Path);
        });
        var old = rows.Where(row => row.FileKey == null).ToArray();
        if (old.Length == 0) return [.. strangers];

        // 有十条以上还在，就是原来的存储，挂载点里不会碰巧有这么多同名的。之后又放进去很多集、打过补丁的，大小说明不了什么；看完就删、记录还留着的可能更多
        foreach (var some in rows.Chunk(20))
        {
            await Parallel.ForEachAsync(some, options, async (row, token) =>
            {
                if (await IsAsync(row, () => SourcePresence.Probe(row.Path) == PathState.Present, token)) there[row.Path] = true;
            });
            if (there.Count >= 10) return [.. strangers];
        }
        // 升级之后登记的，那时的文件夹都还是现在这些，也是。只有一两条的不算，存储断开的时候，挂载点里残留的可能也登记过
        var homes = rows.Select(isAtHome).ToLookup(isHome => isHome);
        if (homes[true].Count() >= 3 && !homes[false].Any()) return [.. strangers];

        // 没有几条的，看大小和入库时是不是还对得上。不知道有多大的跟着别的走：登记过的大多还在，别的也大多对得上。已经不在了的说明不了什么
        var matches = rows.Where(row => row.FileKey != null).ToDictionary(row => row.Path, row => !strangers.Contains(row.Path), Paths);
        foreach (var row in old.Where(row => row.Size > 0)) matches[row.Path] = await IsAsync(row, () => HasSize(row), ct);
        var (like, unlike) = (matches.Count(match => match.Value), matches.Count(match => !match.Value && there.ContainsKey(match.Key)));
        var isLikely = there.Count * 2 > rows.Length && (unlike == 0 || like > unlike);
        return [.. strangers, .. old.Where(row => !(matches.TryGetValue(row.Path, out var isSame) ? isSame : isLikely)).Select(row => row.Path)];

        // 入库之后又放进去过别的，最早的那些加起来还是正好那么大
        static bool HasSize(Row row)
        {
            var size = 0L;
            foreach (var file in (row.IsFolder ? SourceContent.List(row.Path) : [new FileInfo(row.Path)]).Select(SourceContent.Follow).OrderBy(file => file.LastWriteTimeUtc))
                if ((size += file.Length) == row.Size) return true;
            return SeenFile.IsClose(size, row.Size);
        }

        async Task<bool> IsAsync(Row row, Func<bool> check, CancellationToken token)
        {
            try { return (await storage.ListAsync(row.Path, check, token)).Value; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    /// <summary>
    /// 标识只有一半对得上，又说明不了是另一个。编号和创建时间都不会凭空变，只有重新挂载过的网络盘是这样，内容也没有变时可以认作原来的那一个。
    /// FAT 和 exFAT 不算，它们的编号和创建时间都会给别的文件用。
    /// </summary>
    private static bool IsHalfKnown(Registered source, string? now) => now != null && FileIdentity.IsProof(source.Identity) && FileIdentity.IsUnclear(source.Identity, now) && !FileIdentity.IsCopy(source.Identity, now);

    /// <summary>两个位置只有中间某一级的名字不一样时，是那一级的文件夹改了名。</summary>
    private static (string From, string To)? FindRenamedFolder(string from, string to)
    {
        if (!Paths.Equals(Path.GetFileName(from), Path.GetFileName(to))) return null;
        while (Paths.Equals(Path.GetFileName(from), Path.GetFileName(to))) (from, to) = (Path.GetDirectoryName(from)!, Path.GetDirectoryName(to)!);
        return Paths.Equals(Path.GetDirectoryName(from), Path.GetDirectoryName(to)) ? (from, to) : null;
    }

    /// <summary>一起改到新的位置上。核对之后又变过的、新的位置上还有别的记录的，留在原处。</summary>
    /// <returns>改过的记录和它们原来的位置，还有 <see cref="Result.Renamed"/>。</returns>
    private async Task<(IReadOnlyDictionary<int, string>, IReadOnlyList<string>)> MoveAsync(Dictionary<Registered, string> moves, CancellationToken ct)
    {
        var files = new ConcurrentDictionary<int, FoundFile>();
        await Parallel.ForEachAsync(moves, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (move, token) =>
        {
            try
            {
                if ((await storage.ListAsync(move.Value, () => Check(move.Key, move.Value), token)).Value is { } file) files[move.Key.Id] = file;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Debug(ex, "没能核对来源: {Path}", move.Value); }
        });

        // 文件夹还是那一个，里面的却都换过了的，说不清还是不是这部作品，留在原处，由用户核对。单个文件的标识证明不了时，内容也要没有变
        FoundFile? Check(Registered source, string place) => storage.Inspect(place) is { State: PathState.Present } file && file.IsFolder == source.IsFolder &&
            (FileIdentity.GetKey(file.Identity) != source.Key ? IsHalfKnown(source, file.Identity) ? SeenFile.HasWholeContent(source.FileKey, place, file.IsFolder)
                    : file.IsFolder && !FileIdentity.IsProof(file.Identity) && SeenFile.IsMovedTo(source.FileKey, place, storage.Inspect)
                : file.IsFolder ? SeenFile.FindReplacement(source.FileKey, file.Identity, place, storage.Inspect) == null
                : FileIdentity.IsProof(file.Identity) || SeenFile.HasSameContent(source.FileKey, place)) ? file : null;

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var ids = files.Keys.ToArray();
        var records = await db.MediaSources.Include(s => s.MediaBase).Where(s => ids.Contains(s.Id)).ToDictionaryAsync(s => s.Id, ct);
        var pending = (await db.PendingIdentifications.Where(p => ids.Contains(p.MediaSourceId)).Select(p => p.MediaSourceId).ToListAsync(ct)).ToHashSet();
        var ready = moves.Where(move => records.TryGetValue(move.Key.Id, out var record) && (record.FullPath, record.FileKey) == (move.Key.Path, move.Key.FileKey))
            .GroupBy(move => move.Value, Paths).Where(claims => claims.Count() == 1).ToDictionary(claims => claims.Key, claims => claims.Single().Key.Id, Paths);
        var targets = ready.Keys.ToArray();
        var taken = await db.MediaSources.AsNoTracking().Where(s => targets.Contains(s.FullPath)).Select(s => new { s.Id, s.FullPath }).ToListAsync(ct);
        // 占着新位置的那一条自己不走，这一条就也走不了，再占着它的位置
        for (var count = -1; count != ready.Count;)
        {
            count = ready.Count;
            var leaving = ready.Values.ToHashSet();
            foreach (var other in taken.Where(other => !leaving.Contains(other.Id))) ready.Remove(other.FullPath);
        }
        if (ready.Count == 0) return (new Dictionary<int, string>(), []);

        // 路径不能重复。互换名字的先都让开，再改到新的位置上
        var occupied = taken.Select(other => other.Id).ToHashSet();
        var old = ready.Values.ToDictionary(id => id, id => records[id].FullPath);
        foreach (var id in ready.Values.Where(occupied.Contains)) records[id].FullPath = $"?{id}";
        await db.SaveChangesAsync(ct);
        var renamed = new List<string>();
        foreach (var (place, id) in ready)
        {
            var (record, from) = (records[id], old[id]);
            record.FullPath = from;
            SourceService.Relocate(record, place, files[id].Identity, pending.Contains(id));
            if (record.Classify(record.MediaBase != null, pending.Contains(id)) == SourceState.Unidentified && Path.GetFileName(from) != Path.GetFileName(place)) renamed.Add(place);
            Log.Information("没有在监听的时候改过名，库记录跟随到新路径: {OldPath} -> {NewPath}", from, place);
        }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return (old, renamed);
    }
}
