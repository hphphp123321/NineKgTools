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

    /// <param name="Moved">改过的记录原来的位置。</param>
    /// <param name="Renamed">换了名字、还没有识别成的来源现在的位置，值得按新名字再识别一次。</param>
    /// <param name="Strangers">登记的位置上现在认不出是它的，见 <see cref="FindStrangersAsync"/>。</param>
    /// <param name="Skipped">由别处去管、没有看的。</param>
    public sealed record Result(IReadOnlyList<string> Moved, IReadOnlyList<string> Renamed, IReadOnlyList<string> Strangers, IReadOnlyList<string> Skipped);

    /// <param name="Size">入库时一共多大，不知道时为 0。</param>
    private sealed record Row(int Id, string Path, bool IsFolder, string? FileKey, long Size);

    /// <param name="folder">只看它里面登记过的来源。</param>
    /// <param name="isElsewhere">由别处去管的位置：改名还没有处理完的，里面单独监视着的文件夹。</param>
    public async Task<Result> FollowAsync(string folder, Func<string, bool> isElsewhere, CancellationToken ct)
    {
        folder = SourceDiscovery.Normalize(folder);
        var rows = (await SourceService.Inside(db, folder).AsNoTracking()
            .Select(s => new Row(s.Id, s.FullPath, s.IsFolder, s.FileKey, (long?)s.MediaBase!.Size ?? 0)).ToListAsync(ct)).ToLookup(row => isElsewhere(row.Path));
        var sources = rows[false].Select(row => FileIdentity.GetKey(SeenFile.ReadIdentity(row.FileKey)) is { } key
            ? new Registered(row.Id, row.Path, row.IsFolder, row.FileKey!, key) : null).OfType<Registered>().ToArray();

        // 每个位置上现在是哪一个，系统说没有这个名字的为空字符串。读不到的不在里面，它们的记录不动
        var places = new ConcurrentDictionary<string, string>(Paths);
        var identities = new ConcurrentDictionary<string, string>(Paths); // 同上，完整的标识
        await LookAsync(sources.Select(source => source.Path));
        var displaced = sources.Where(source => places.TryGetValue(source.Path, out var now) && now != source.Key).ToArray();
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
        var moves = new Dictionary<Registered, string>();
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
            var known = sources.Where(source => places.GetValueOrDefault(source.Path) == source.Key).Select(source => source.Id).Concat(gone.Keys).ToHashSet();
            return new([.. gone.Values], toRetry, await FindStrangersAsync([.. rows[false]], known, ct), rows[true].Select(row => row.Path).ToArray());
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
    /// 登记在这里的大部分都认得出来时，就是原来那块存储，剩下的只是自己换过内容，不算。
    /// </summary>
    /// <param name="known">标识已经对上了的，包括刚刚跟到别处的。</param>
    private async Task<IReadOnlyList<string>> FindStrangersAsync(Row[] rows, HashSet<int> known, CancellationToken ct)
    {
        var same = new ConcurrentBag<int>();
        await Parallel.ForEachAsync(rows.Where(row => row.FileKey != null && !known.Contains(row.Id)), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (row, token) =>
        {
            if (await IsAsync(row, () => SeenFile.HasSameContent(row.FileKey, row.Path), token)) same.Add(row.Id);
        });
        known.UnionWith(same);
        if (known.Count == rows.Length || known.Count * 2 > rows.Count(row => row.FileKey != null)) return [];
        // 升级之前登记的没有记过是哪些文件，入库了的只知道一共多大，要把里面列一遍，看十条就够了
        var (old, matched) = (rows.Where(row => row is { FileKey: null, Size: > 0 }).Take(10).ToArray(), 0);
        foreach (var row in old)
            if (await IsAsync(row, () => new PresentFiles(row.Path, row.IsFolder).Size == row.Size, ct)) matched++;
        if (matched * 2 > old.Length || rows.All(row => row is { FileKey: null, Size: 0 })) return []; // 都没有凭据的，照旧相信通知
        return rows.Where(row => !known.Contains(row.Id)).Select(row => row.Path).ToArray();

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
