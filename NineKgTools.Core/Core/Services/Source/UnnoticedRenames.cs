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
/// 不区分大小写的存储上，只改了大小写的按原来的写法也找得到，看文件夹里列出来的是哪一种，见 <see cref="ReadSpellingsAsync"/>。
/// </summary>
internal sealed class UnnoticedRenames(MediaDbContext db, StorageProbe storage, SourceDiscovery discovery)
{
    private static readonly StringComparer Paths = SourceDiscovery.PathComparer;

    /// <param name="Key">登记时的标识，见 <see cref="FileIdentity.GetKey"/>。没有记过的为空字符串。</param>
    private sealed record Registered(int Id, string Path, bool IsFolder, string? FileKey, string Key)
    {
        /// <summary>登记时的标识，完整的。</summary>
        public string? Identity { get; } = SeenFile.ReadIdentity(FileKey);

        /// <summary>见 <see cref="SourceService.SeenSource.Known"/>。</summary>
        public string? Known { get; } = SeenFile.Trust(FileKey);
    }

    /// <param name="Moved">改过的记录原来的位置，和现在的位置。</param>
    /// <param name="Renamed">换了名字、还没有识别成的来源现在的位置，值得按新名字再识别一次。</param>
    /// <param name="Strangers">登记的位置上现在认不出是它的，升级之前入库、还说不清的也在里面，见 <see cref="FindStrangersAsync"/>。没有要求看时是空的。</param>
    /// <param name="Replaced">
    /// 第一层的文件换成了别的，原来的那一个还在，只是叫别的名字。可能是改标签的软件留的备份，也可能是用户拿别的换了进来，分不清，记录留在原处，但是也算认不出来。没有要求看时也有。
    /// 文件夹里面的不算，它们跟着文件夹走，不管叫这个名字的是哪一个。放着它的文件夹改走了、它认不出来没有跟去的算：原来的名字以后再给了谁，都不是它。
    /// </param>
    /// <param name="Skipped">由别处去管、没有看的。</param>
    /// <param name="Recognised">和认不出来的只有大小写不一样，自己认得出来的：同一个位置上登记着两条，另一条已经作废了。</param>
    public sealed record Result(IReadOnlyDictionary<string, string> Moved, IReadOnlyList<string> Renamed, IReadOnlyList<string> Strangers, IReadOnlyList<string> Replaced, IReadOnlyList<string> Skipped, IReadOnlyList<string> Recognised)
    {
        /// <summary>多半换到了别的位置上，那里现在却读不了内容、看不出是不是它的，原来的位置和多半是哪里。记录留在原处，等读得了再核对，专辑里面单独登记的也一起等。在那之前不能在那里另外登记，不然它就再也跟不过去了，见 <see cref="FolderMonitor.Doubts"/>。</summary>
        public IReadOnlyDictionary<string, string> Unread { get; init; } = new Dictionary<string, string>();
    }

    private sealed record Row(int Id, string Path, bool IsFolder, string? FileKey);

    /// <summary>入库时一共多大。0.3.0 之前从 DLsite 入库的，记的是作品页上写的容量，不是磁盘上的大小，当作不知道。</summary>
    /// <param name="links">作品的链接，作品页在最前面。</param>
    public static long ReadSize(long? size, List<Uri>? links) => links?.FirstOrDefault()?.Host.EndsWith("dlsite.com", StringComparison.OrdinalIgnoreCase) == true ? 0 : size ?? 0;

    /// <param name="folder">只看它里面登记过的来源。</param>
    /// <param name="isElsewhere">由别处去管的位置：改名还没有处理完的，里面单独监视着的文件夹。</param>
    /// <param name="isDoubtful">还要看哪些认不认得出来，见 <see cref="WatchedFolder.GetDoubts"/>。都不用看时为空。</param>
    /// <param name="isHomeKnown">标识说得清是不是登记时的那个文件夹，见 <see cref="FolderMonitor.HasMoved"/>。说不清的，里面换过内容的都当作认不出来。</param>
    /// <param name="last">上一遍还看不出来的，原来的位置和多半是哪里，见 <see cref="Result.Unread"/>。专辑的记录在等的时候移除了，里面单独登记的就只能靠它找到。</param>
    /// <param name="quietAt">到这一刻为止，文件夹都还叫原来的名字，见 <see cref="Watch.QuietAt"/>。不知道时为空。</param>
    public async Task<Result> FollowAsync(string folder, Func<string, bool> isElsewhere, CancellationToken ct, Func<string, bool>? isDoubtful = null, bool isHomeKnown = true, IEnumerable<(string From, string To)>? last = null, DateTime? quietAt = null)
    {
        folder = SourceDiscovery.Normalize(folder);
        var all = await SourceService.Inside(db, folder).AsNoTracking().Select(s => new Row(s.Id, s.FullPath, s.IsFolder, s.FileKey)).ToListAsync(ct);
        // 查库时不分大小写，旁边只有大小写不一样的另一个文件夹里的也取了出来，由它自己去对。它可能是断开了的网络盘，一看就没有答复。
        // 是同一个的，监视的写法改过之后，已经换成了另一个、那时读不到的还留在以前的写法上，见 SourceService.RespellAsync
        var former = new HashSet<string>(StringComparer.Ordinal);
        foreach (var beside in all.Select(row => row.Path[..folder.Length]).Where(name => name != folder).ToHashSet())
            if (await storage.AreListedApartAsync(folder, beside, ct)) all.RemoveAll(row => row.Path.StartsWith(beside, StringComparison.Ordinal));
            else if (await storage.AreSamePlaceAsync(folder, beside, ct) == true) former.Add(beside);
        var rows = all.ToLookup(row => isElsewhere(row.Path));
        var sources = rows[false].Select(row => FileIdentity.GetKey(SeenFile.ReadIdentity(row.FileKey)) is { } key
            ? new Registered(row.Id, row.Path, row.IsFolder, row.FileKey, key) : null).OfType<Registered>().ToArray();

        // 每个位置上现在是哪一个，系统说没有这个名字的为空字符串。读不到的不在里面，它们的记录不动
        var places = new ConcurrentDictionary<string, string>(Paths);
        var identities = new ConcurrentDictionary<string, string>(Paths); // 同上，完整的标识
        var unclear = new ConcurrentDictionary<string, bool>(Paths); // 有这个名字，偏偏读不到它的标识。可能换成了别的，自己在旁边找得到的才算换了名字
        var hollow = new ConcurrentDictionary<string, bool>(Paths); // 没有这个名字，上面的文件夹却是空的，可能是没有接上的挂载点。放着它的文件夹在别处找得到的才算挪走了
        await LookAsync(sources.Select(source => source.Path));
        var displaced = sources.Where(source => places.TryGetValue(source.Path, out var now) ? now != source.Key : unclear.ContainsKey(source.Path) && FileIdentity.IsProof(source.Identity)).ToArray();
        var (moves, left) = (new Dictionary<Registered, string>(), new List<string>()); // left 见 FindLeftAsync
        // 写法变了的，是不是还是它，写入之前再核对，见 SourceService.SeenSource.IsStillAt
        var paths = rows[false].Select(row => places.GetValueOrDefault(row.Path) != "" ? row.Path : Path.GetDirectoryName(row.Path)!).ToArray();
        var spell = await ReadSpellingsAsync(storage, folder, former.Count == 0 ? paths : paths.Concat(paths.Select(Align)), ct);
        var respelled = rows[false].Where(row => spell(row.Path) != row.Path).ToDictionary(row => row.Id, row => new Registered(row.Id, row.Path, row.IsFolder, row.FileKey, ""));
        if (displaced.Length == 0 && hollow.IsEmpty && respelled.Count == 0) return await FinishAsync(new Dictionary<int, string>(), [], []);

        // 换到了没有登记过的名字上的，到原来所在的文件夹里去找。登记的有几种写法时只列一遍，不然里面的都像是在两个位置上
        var (found, looked) = (places.Values.ToHashSet(), places.Where(place => place.Value.Length > 0).Select(place => Locate(place.Key)).ToHashSet(Paths));
        foreach (var parent in displaced.Where(source => !found.Contains(source.Key)).Select(source => Locate(Path.GetDirectoryName(source.Path)!)).ToHashSet(Paths))
        {
            try
            {
                var (_, entries) = await storage.ListAsync(parent, () => StorageProbe.Reporting(Directory.EnumerateFileSystemEntries(parent)).ToArray(), ct);
                await LookAsync((entries ?? []).Where(path => !looked.Contains(path) && !isElsewhere(path)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Debug(ex, "没能列出文件夹: {Path}", parent); }
        }

        var (homesFound, homesAt) = await FindHomesAsync();
        displaced = [.. displaced, .. sources.Where(source => hollow.ContainsKey(source.Path) && homesFound.Exists(moved => SourcePresence.MayBeInside(moved.From, source.Path)))];

        // 同一个文件登记过两次，或者在两个位置上都看到（硬链接），认不准是哪一个。没有匹配上的那一条不算，只有大小写不一样的两条看有结果的那一条
        var extra = await FindExtraAsync(sources, displaced, former, folder, ct);
        var lost = displaced.Where(source => !extra.Contains(source.Id)).ToArray();
        var owners = sources.Where(source => !extra.Contains(source.Id)).GroupBy(source => source.Key).ToDictionary(group => group.Key, group => group.Count());
        var at = places.Where(place => place.Value.Length > 0).GroupBy(place => place.Value, place => Locate(place.Key)).ToDictionary(group => group.Key, group => group.Distinct(Paths).ToArray());
        var (waited, saved) = ((last ?? []).Select(renamed => renamed.From).ToHashSet(Paths), new Dictionary<int, string>()); // 上一遍就在等的；里面换过内容、照样跟着走的，和那里现在的标识
        var folders = (last ?? []).ToList(); // 改过名的，还没有读过内容
        // 登记的时候哪个文件夹在哪里，单独登记的那些也知道自己放在哪个里面。同一个文件夹在两个位置上都登记过的，说不准
        var homes = new Lazy<Dictionary<string, string>>(() => sources.Select(source => source.IsFolder ? (Identity: source.Identity, source.Path) : (Identity: SeenFile.ReadHome(source.FileKey), Path: Path.GetDirectoryName(source.Path)!))
            .Where(home => FileIdentity.IsProof(home.Identity)).Select(home => (Key: FileIdentity.GetKey(home.Identity)!, Path: Align(home.Path))).GroupBy(home => home.Key)
            .Select(group => (group.Key, Paths: group.Select(home => home.Path).Distinct(Paths).ToArray())).Where(home => home.Paths.Length == 1).ToDictionary(home => home.Key, home => home.Paths[0]));
        foreach (var source in lost)
        {
            if (owners[source.Key] > 1 || at.GetValueOrDefault(source.Key) is not [var place] || Paths.Equals(place, Locate(source.Path))) continue; // 刚才不在、读不到，列文件夹的时候又在原处的，没有改过名
            // 单个文件的名字又给了没有登记过的文件时分不清：改标签的软件会把原文件改名留作备份，再把写好的改成原来的名字，这时记录要留在原处。只有大小写不一样的不是它放回来的
            var isTaken = places.GetValueOrDefault(source.Path) is { Length: > 0 } now ? !owners.ContainsKey(now) : unclear.ContainsKey(source.Path);
            // 整个文件夹都在别处的也不是，它还在登记时的那个文件夹里
            if (!source.IsFolder && isTaken && Path.GetFileName(spell(source.Path)) == Path.GetFileName(source.Path) && !(ReadHomeKey(source) is { } home && homesAt.GetValueOrDefault(home) is { } there && Paths.Equals(there, Path.GetDirectoryName(place)))) continue;
            if (await IsPutBackAsync(source, place)) continue;
            moves[source] = place;
            if (source.IsFolder) folders.Add((source.Path, place));
            else if (FindRenamedFolder(Align(source.Path), place) is { } renamed) homesFound.Add(renamed);
        }
        await FollowFoldersAsync(); // 先看改了名的文件夹里对应的位置，下面的凭据弱一些，旁边碰巧像它的不能抢先
        // FAT32 上改一次名，文件夹自己的编号就可能变，创建时间和里面的文件不会。只跟里面的走，专辑和它的歌就分开了
        var likely = new ConcurrentDictionary<Registered, string>();
        var located = identities.GroupBy(place => Locate(place.Key), place => place.Value).ToDictionary(group => group.Key, group => group.First(), Paths);
        var halves = located.SelectMany(place => FileIdentity.GetHalves(place.Value).Select(half => (Half: half, Path: place.Key))).ToLookup(place => place.Half, place => place.Path);
        await Parallel.ForEachAsync(lost.Where(source => source.IsFolder && !moves.ContainsKey(source) && owners[source.Key] == 1 && !FileIdentity.IsProof(source.Identity)),
            new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (source, token) =>
            {
                if (await IsAsync(source.Path, () => SeenFile.HasKeptLargest(source.Known, source.Path, storage.Inspect), token)) return; // 里面还是原来的，只是编号变了
                await FindAsync(source, now => FileIdentity.HasSameCreationTime(source.Identity, now), path => SeenFile.IsMovedTo(source.Known, path, storage.Inspect), token);
            });
        // 重新挂载之后，网络盘上常常只剩编号或者创建时间对得上。原来的名字也没有了的，内容一点没有变才算。登记着别的地方不看，没有匹配上、用户也没有动过的会让开
        var renumbered = lost.Where(source => !moves.ContainsKey(source) && owners[source.Key] == 1 && FileIdentity.IsProof(source.Identity) && places.GetValueOrDefault(source.Path) == "").ToArray();
        var blank = renumbered.Length + likely.Count == 0 ? [] : (await SourceService.FindIdleAsync(db, SourceService.Inside(db, folder), ct)).Values.ToHashSet();
        var registered = sources.Where(source => !blank.Contains(source.Id)).Select(source => Locate(source.Path)).ToHashSet(Paths);
        await Parallel.ForEachAsync(renumbered, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (source, token) =>
            await FindAsync(source, now => IsHalfKnown(source, now), path => !registered.Contains(path) && SeenFile.HasWholeContent(source.Known, path, source.IsFolder), token));
        // 几条记录都像是到了同一个位置的，分不清是哪一条，都留在原处。没有匹配上、用户也没有动过的不和别的争
        var claimed = moves.ToLookup(move => move.Value, move => move.Key, Paths);
        foreach (var claims in likely.GroupBy(move => move.Value, Paths))
        {
            var rivals = claims.Select(move => move.Key).ToLookup(source => blank.Contains(source.Id));
            if (rivals[!rivals[false].Any()].ToArray() is not [var source] || claimed[claims.Key].Any(other => !blank.Contains(other.Id))) continue;
            foreach (var other in claimed[claims.Key]) moves.Remove(other);
            moves[source] = claims.Key;
            if (source.IsFolder) folders.Add((source.Path, claims.Key));
        }
        await FollowFoldersAsync();
        foreach (var source in moves.Keys.ToArray())
        {
            moves[source] = Locate(moves[source]);
            respelled.Remove(source.Id);
        }
        foreach (var source in respelled.Values) moves[source] = spell(source.Path);
        var (gone, toRetry, removed, unread) = moves.Count == 0 ? (new Dictionary<int, string>(), [], [], []) : await MoveAsync(moves, saved, ct);
        await FindLeftAsync(gone);
        return await FinishAsync(gone, toRetry, removed) with { Unread = await FindWaitingAsync(unread) };

        // 文件夹去了哪里。放着它的不一定登记过（歌手的文件夹、只收藏了里面一首的专辑），改了名、挪到了旁边的架子里，登记过的里面就找不到。照登记时记着的是哪一个，从它原来的旁边开始，一级一级往上，到旁边的里面去找。
        // 上面的一级改了名、自己也改过的，到上面的那一级现在的位置里找。打开的时候说明的也是这样找到的，见 FileOwners。顺带看到别的只在这里用，是不是它、什么时候改的还要另外看
        async Task<(List<(string From, string To)> Pairs, Dictionary<string, string> Homes)> FindHomesAsync()
        {
            var (pairs, found, looked) = (new List<(string From, string To)>(), new Dictionary<string, string>(), new ConcurrentDictionary<string, string>(Paths)); // found 是哪一个现在在哪里
            var tried = new HashSet<string>(Paths); // 看过的，读不到的也不再看
            var (listed, inside, went) = (new Dictionary<string, string[]>(Paths), new ConcurrentDictionary<string, HashSet<string>>(Paths), new Dictionary<string, string>(Paths)); // went 是原来在这里的去了哪里
            var known = sources.Where(source => source.IsFolder && places.GetValueOrDefault(source.Path) == source.Key).GroupBy(source => source.Key).ToDictionary(group => group.Key, group => Locate(group.First().Path));
            var astray = displaced.Concat(sources.Where(source => hollow.ContainsKey(source.Path))).Select(source => (Source: source, From: Locate(Path.GetDirectoryName(source.Path)!), Home: ReadHomeKey(source))).ToArray();
            var wanted = astray.Where(one => one.Home != null).Select(one => (one.From, Key: one.Home!)).Concat(astray.Where(one => one.Source.IsFolder && FileIdentity.IsProof(one.Source.Identity)).Select(one => (From: Locate(one.Source.Path), one.Source.Key)))
                .Where(one => one.From.Length > folder.Length).Distinct().OrderBy(one => one.From.Length).ToArray();
            await ReadKeysAsync([.. wanted.Select(one => one.From).Distinct()]); // 可能有几千个，一起看快得多
            foreach (var (from, key) in wanted)
            {
                if (await ReadKeyAsync(from) == key) continue;
                var place = known.GetValueOrDefault(key); // 登记过的就在它那里
                for (var level = from; place == null && level.Length > folder.Length; level = Path.GetDirectoryName(level)!)
                {
                    var (parent, rest) = (Path.GetDirectoryName(level)!, from[level.Length..]);
                    if (parent.Length > folder.Length && await ReadKeyAsync(parent) is null or "" && !went.TryGetValue(parent, out parent)) continue;
                    if (!listed.TryGetValue(parent, out var beside)) listed[parent] = beside = await ListFoldersAsync(parent);
                    var others = rest == "" ? beside : await FilterAsync(beside, rest);
                    var keys = await ReadKeysAsync([.. others.Select(other => other + rest)]);
                    if (others.Where((_, i) => keys[i] == key).ToArray() is [var now]) place = now + rest;
                }
                if (place == null) continue;
                pairs.Add((from, place));
                (found[key], went[from]) = (place, place);
            }
            // 里面的歌也改过名的，不在对应的位置上，标识证明得了。原来的名字上还有的不找：那是改标签的软件存过，标识一样的是它留的备份
            foreach (var songs in astray.Where(one => !one.Source.IsFolder && one.Home != null && found.ContainsKey(one.Home)).GroupBy(one => found[one.Home!], one => one.Source))
            {
                await LookAsync(songs.Select(song => Path.Combine(songs.Key, Path.GetFileName(song.Path))).Where(path => !places.ContainsKey(path)));
                var missing = songs.Where(song => places.GetValueOrDefault(Path.Combine(songs.Key, Path.GetFileName(song.Path))) == "").Select(song => song.Key).ToHashSet();
                if (missing.Count == 0) continue;
                var files = await ListAsync(songs.Key, () => Directory.EnumerateFiles(songs.Key));
                var keys = await ReadKeysAsync(files);
                await LookAsync(files.Where((path, i) => keys[i] is { } key && missing.Contains(key) && !places.ContainsKey(path)));
            }
            return (pairs, found);

            // 里面没有这个名字的不用去访问：少了几百张的时候，每一张都要把所有的歌手看一遍
            async Task<string[]> FilterAsync(string[] others, string rest)
            {
                await Parallel.ForEachAsync(others.Where(other => !inside.ContainsKey(other)), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct },
                    async (other, _) => inside[other] = (await ListAsync(other, () => Directory.EnumerateDirectories(other))).Select(path => Path.GetFileName(path)).ToHashSet(Paths));
                return Array.FindAll(others, other => inside[other].Contains(rest.Split(Path.DirectorySeparatorChar, 3)[1]));
            }

            async Task<string?> ReadKeyAsync(string path) => (await ReadKeysAsync(path))[0];

            async Task<string?[]> ReadKeysAsync(params string[] paths)
            {
                if (Array.FindAll(paths, path => !places.ContainsKey(path) && tried.Add(path)) is { Length: > 0 } others) await LookAsync(others, looked);
                return [.. paths.Select(path => places.GetValueOrDefault(path) ?? looked.GetValueOrDefault(path))];
            }
        }

        // 链接不算，指着的可能是别处的
        async Task<string[]> ListFoldersAsync(string parent) => [.. (await ListAsync(parent, () => new DirectoryInfo(parent).EnumerateDirectories().Where(other => other.LinkTarget == null).Select(other => other.FullName))).Where(path => !isElsewhere(path))];

        async Task<string[]> ListAsync(string parent, Func<IEnumerable<string>> list)
        {
            try { return (await storage.ListAsync(parent, () => StorageProbe.Reporting(list()).ToArray(), ct)).Value ?? []; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Debug(ex, "没能列出文件夹: {Path}", parent); }
            return [];
        }

        // 登记的时候放着它的是哪一个文件夹，证明不了的为空
        static string? ReadHomeKey(Registered source) => SeenFile.ReadHome(source.FileKey) is var home && FileIdentity.IsProof(home) ? FileIdentity.GetKey(home) : null;

        // 以前的写法换成监视的写法，说的还是那个位置
        string Align(string path) => former.Contains(path[..folder.Length]) ? folder + path[folder.Length..] : path;
        // 磁盘上现在是什么写法。同一个位置只有一种
        string Locate(string path) => spell(Align(path));

        // 文件夹改了名，它自己和里面的都跟着，不管原来的位置上现在有什么
        async Task FollowFoldersAsync()
        {
            var renamed = IndexRenamed();
            foreach (var source in lost.Where(source => !moves.ContainsKey(source) && owners[source.Key] == 1))
                foreach (var (from, to, isNew) in renamed(source.Path))
                {
                    var place = to + source.Path[from.Length..];
                    if (!places.ContainsKey(place)) await LookAsync([place]);
                    if (places.GetValueOrDefault(place) != source.Key && !(IsHalfKnown(source, identities.GetValueOrDefault(place)) &&
                        await CheckAsync(place, () => SeenFile.HasWholeContent(source.Known, place, source.IsFolder), ct) != false) && !await WasThereAsync(source, from, to, place, isNew) || await IsPutBackAsync(source, place)) continue;
                    moves[source] = place;
                    break;
                }
        }

        // 一个位置上改了名的是它自己，还是放着它的哪一级，里面的在前。登记的写法可能不一样，是不是它再看标识。IsNew 是这一次才看出来改了名的，照放着它的文件夹找到的不知道是什么时候改的，可能早就处理过了。
        // 可能有几千个一起改了名，一级一级往上查，不一个个比
        Func<string, IEnumerable<(string From, string To, bool IsNew)>> IndexRenamed()
        {
            var renamed = folders.Select(moved => (moved.From, moved.To, IsNew: true)).Concat(homesFound.Select(moved => (moved.From, moved.To, IsNew: false))).ToLookup(moved => moved.From, StringComparer.OrdinalIgnoreCase);
            return Find;

            IEnumerable<(string From, string To, bool IsNew)> Find(string path)
            {
                for (var at = path; at.Length > folder.Length; at = Path.GetDirectoryName(at)!)
                    foreach (var moved in renamed[at]) yield return moved;
            }
        }

        // 改错了名字，又从备份里盖了回去：原来的位置上又是登记时的那么大、时间也一样，编号虽然还是那一个的，里面已经换成了别的。收藏指着的就是它，不能跟着编号走
        async Task<bool> IsPutBackAsync(Registered source, string place) => places.GetValueOrDefault(source.Path) is { Length: > 0 } &&
            await IsAsync(source.Path, () => SeenFile.HasSameStamp(source.Known, source.Path), ct) && await IsAsync(place, () => !SeenFile.HasSameStamp(source.Known, place), ct);

        // 换过内容的单个文件（改标签的软件另存的），标识、内容都认不出来了。监听的时候改的名，只是通知还没有到（macOS 上可能晚几秒），这里先发现了的，和通知马上就到的时候一样，那时叫这个名字的就是它：
        // 文件夹还叫原来的名字的时候它就在里面，之后没有动过。改名之后才放进来的、挪进来的，它自己的时间会晚，别的记录说就是它的也不是。专辑走了它不走的话，以后就不知道该到哪里去找。
        // 只有第一层的改名才有通知，再往里的不知道是什么时候改的，不能这样看。互换过名字的，留在原处就指着另一张里的那一首了，换之前它就在里面的也算。
        // 只是原来的名字上又放了别的，说明不了什么：改名之后也可能换成了另一首，留在原处，打开的时候说明，见 FileOwners
        async Task<bool> WasThereAsync(Registered source, string from, string to, string place, bool isNew)
        {
            if (source.IsFolder || identities.GetValueOrDefault(place) is not { } now || FileIdentity.GetTrace(now) is not { } trace) return false;
            var (isWatched, swaps) = (isNew && quietAt != null && !waited.Contains(from) && Paths.Equals(Path.GetDirectoryName(from), folder) && isDoubtful?.Invoke(source.Path) != true, new List<(string Old, string Now)>());
            for (var (old, at) = (Path.GetDirectoryName(source.Path)!, Path.GetDirectoryName(place)!); old.Length >= from.Length; (old, at) = (Path.GetDirectoryName(old)!, Path.GetDirectoryName(at)!))
                if (await IsSwappedAsync(Align(old), at)) swaps.Add((Forward(Align(old)), at));
            isWatched = isWatched && await IsAsync(to, () => FileIdentity.ReadChanged(to) > quietAt, ct); // 在那之前就改好了名的，里面后来也可能换过
            if (!isWatched && swaps.Count == 0) return false;
            // 别的监视文件夹里的、别的专辑里的也算，放着它的专辑不算
            var others = await db.MediaSources.AsNoTracking().Where(s => s.Id != source.Id && s.FileKey!.Contains(trace)).Select(s => s.FullPath).ToListAsync(ct);
            if (others.Exists(path => !SourcePresence.MayBeInside(path, source.Path))) return false;
            // 链接自己的时间看不到，看到的是它指着的
            if (!await IsAsync(place, () => new FileInfo(place).LinkTarget == null && storage.Identify(Path.GetDirectoryName(place)!) is var home && FileIdentity.IsProof(home) && storage.RecordsRenames(Path.GetDirectoryName(place)!) &&
                SeenFile.IsInSameFolder(source.FileKey, now, home) == true && (isWatched && FileIdentity.ReadChanged(place) < quietAt || swaps.Exists(swap => IsKept(swap.Old, swap.Now, place))), ct)) return false;
            saved[source.Id] = now;
            return true;
        }

        // 放着它的文件夹改走了，它认不出来、没有跟去的，不管原来的位置上现在有没有东西
        async Task FindLeftAsync(IReadOnlyDictionary<int, string> gone)
        {
            var renamed = IndexRenamed();
            foreach (var source in lost.Where(source => !source.IsFolder && !gone.ContainsKey(source.Id) && FileIdentity.IsProof(SeenFile.ReadHome(source.FileKey))))
                foreach (var (from, to, _) in renamed(source.Path))
                {
                    var now = Path.GetDirectoryName(to + source.Path[from.Length..])!;
                    if (!places.ContainsKey(now)) await LookAsync([now]);
                    if (!FileIdentity.IsSame(SeenFile.ReadHome(source.FileKey), identities.GetValueOrDefault(now))) continue;
                    left.Add(source.Path);
                    break;
                }
        }

        // 上面的一级改了名的，原来的这个位置现在是哪里
        string Forward(string path) => folders.Concat(homesFound).Where(renamed => renamed.From.Length < path.Length && SourcePresence.MayBeInside(renamed.From, path)).OrderByDescending(renamed => renamed.From.Length).FirstOrDefault() is ({ } from, { } to) ? to + path[from.Length..] : path;

        // 原来在 from 的文件夹现在在 to，原来在 to 的是不是也到了 from。几个轮着换的，一个个看下去，要回得到 to。只是上面的一级改了名、自己没有的不算
        async Task<bool> IsSwappedAsync(string from, string to)
        {
            for (var (at, seen) = (Forward(from), new HashSet<string>(Paths) { to }); seen.Add(at);)
            {
                if (!places.ContainsKey(at)) await LookAsync([at]);
                if (identities.GetValueOrDefault(at) is not { } now || !FileIdentity.IsProof(now) || !homes.Value.TryGetValue(FileIdentity.GetKey(now)!, out var before)) return false;
                at = Forward(before);
                if (Paths.Equals(at, to)) return true;
            }
            return false;
        }

        // 它换名字之前就在里面了：它和放着它的每一级，变得都比换名字的时候早。看换到它原来名字上的那一个（other）和放着它的这一个（folder）是什么时候改的名，取早的。
        // 有一个里面后来又动过、说不出来的，看另一个。放着它的这一个说不出来，上次变却比那一个还早的，那一个是后来又单独改过名，不是换名字的时候
        static bool IsKept(string other, string folder, string place)
        {
            var (there, here) = (ReadRenamed(other), ReadRenamed(folder));
            if (there is not { IsLast: true } && here is not { IsLast: true }) return false;
            var swappedAt = there is { } one && !(here?.At < one.At) ? one.At : here!.Value.At;
            if (here == null && FileIdentity.ReadChanged(folder) < swappedAt) return false;
            // 放进来的时候，文件夹的修改时间也一起变。比它建好的时候还早的，是后来又改回去的，说不出什么时候放进来的
            if ((FileIdentity.ReadCreated(FileIdentity.Read(place)) ?? FileIdentity.ReadChanged(place)) > FileStamp.ReadTime(new DirectoryInfo(Path.GetDirectoryName(place)!)).AddSeconds(1)) return false;
            for (var at = place; at.Length > folder.Length; at = Path.GetDirectoryName(at)!)
                if (!(FileIdentity.ReadChanged(at) < swappedAt)) return false;
            return true;
        }

        // 一个文件夹什么时候改的名。往里放、从里面拿走，修改时间和变更时间一起变，只改了自己的名字的，变的只有后一个。改名之后里面又动过的看不出来，为空。
        // 里里外外一起改过权限的也看不出来，里面的和它差不多同时变过，系统自己放的不算。有的文件系统只记到秒，差一秒以上才算。
        // 改名的时候，放着它的文件夹的修改时间也一起变：比那还晚的，是后来又改过权限、改过时间（解压的软件最后才改），不是改名。IsLast 是两边对得上的，那之后旁边没有再变过，看得出就是改名
        static (DateTime At, bool IsLast)? ReadRenamed(string folder)
        {
            if (FileIdentity.ReadChanged(folder) is not { } changed || new DirectoryInfo(folder) is not { LinkTarget: null } it || it.LastWriteTimeUtc.AddSeconds(1) >= changed) return null;
            var outside = FileStamp.ReadTime(new DirectoryInfo(Path.GetDirectoryName(folder)!));
            if (changed > outside.AddSeconds(1)) return null;
            var entries = StorageProbe.Reporting(Directory.EnumerateFileSystemEntries(folder)).Where(entry => !SourceContent.IsSystemFile(Path.GetFileName(entry)));
            return entries.All(entry => FileIdentity.ReadChanged(entry)?.AddSeconds(1) < changed) ? (changed, changed >= outside.AddSeconds(-1)) : null;
        }

        // 那里登记着别的、又不走的，读得了也跟不过去，不用等。没有匹配上、用户也没有动过的会让开。里面的跟着专辑，只说专辑
        async Task<IReadOnlyDictionary<string, string>> FindWaitingAsync(IReadOnlyCollection<int> unread)
        {
            var waiting = moves.Where(move => unread.Contains(move.Key.Id)).ToDictionary(move => move.Key.Path, move => move.Value);
            if (waiting.Count == 0) return waiting;
            var (targets, leaving) = (waiting.Values.ToHashSet(Paths), moves.Keys.Select(source => source.Id).ToHashSet());
            var staying = all.Where(row => targets.Contains(row.Path) && !leaving.Contains(row.Id)).ToLookup(row => row.Path, row => row.Id, Paths);
            var ids = staying.SelectMany(row => row).ToArray();
            var idle = ids.Length == 0 ? [] : (await SourceService.FindIdleAsync(db, db.MediaSources.Where(s => ids.Contains(s.Id)), ct)).Values.ToHashSet();
            foreach (var (from, to) in waiting.ToArray())
                if (staying[to].Any(id => !idle.Contains(id))) waiting.Remove(from);
            foreach (var (from, to) in waiting.ToArray())
                if (waiting.Any(album => album.Key != from && IsInside(from, to, album.Key, album.Value))) waiting.Remove(from);
                else Log.Information("多半改过名，新的位置上现在却读不了内容，看不出是不是它，读得了再核对: {OldPath} -> {NewPath}", from, to);
            return waiting;
        }

        async Task<Result> FinishAsync(IReadOnlyDictionary<int, string> gone, IReadOnlyList<string> toRetry, IReadOnlyCollection<int> removed)
        {
            var moved = moves.Where(move => gone.ContainsKey(move.Key.Id)).ToDictionary(move => move.Key.Path, move => move.Value, Paths);
            var (skipped, present) = (rows[true].Select(row => row.Path).ToArray(), places.Values.ToHashSet());
            // 留在以前写法上的不用管：通知说的都是监视的写法，说的不会是它们
            bool IsFormer(string path) => former.Contains(path[..folder.Length]);
            var changed = displaced.Where(source => !gone.ContainsKey(source.Id) && !removed.Contains(source.Id) && !IsFormer(source.Path) && places.GetValueOrDefault(source.Path) is { Length: > 0 }).ToLookup(source => present.Contains(source.Key) && Paths.Equals(Path.GetDirectoryName(source.Path), folder));
            var replaced = left.ToList();
            foreach (var source in changed[true])
                if (!await IsAsync(source.Path, () => SeenFile.HasSameStamp(source.Known, source.Path) && SeenFile.HasSameSample(source.Known, source.Path) != false, ct)) replaced.Add(source.Path); // 比不了样本的不算换过。列不全、没有答复的算，以后说这个名字的通知，要内容对得上才信
            if (isDoubtful == null) return new(moved, toRetry, [], replaced, skipped, []);

            // 登记时放着它的还是现在这个文件夹的，换过内容也还是它
            await LookAsync(changed[false].Select(source => Path.GetDirectoryName(source.Path)!).Distinct(Paths).Where(parent => !places.ContainsKey(parent)));
            var known = gone.Keys.Except(respelled.Keys).Concat(sources.Except(displaced).Where(source => places.ContainsKey(source.Path)).Concat(changed[false].Where(source => isHomeKnown && IsAtHome(source.Path, source.FileKey) == true)).Select(source => source.Id)).ToHashSet();
            known.UnionWith(removed);
            var strangers = await FindStrangersAsync(rows[false].Where(row => !IsFormer(row.Path) && !known.Contains(row.Id) && isDoubtful(row.Path)), ct);
            var (strange, alike) = (strangers.ToHashSet(Paths), strangers.ToHashSet(StringComparer.OrdinalIgnoreCase));
            var recognised = rows[false].Select(row => row.Path).Where(path => alike.Contains(path) && !strange.Contains(path) && !IsFormer(path));
            return new(moved, toRetry, [.. strangers.Select(Now)], replaced, skipped, [.. recognised.Select(Now)]);

            string Now(string path) => moved.GetValueOrDefault(path, path);

            bool? IsAtHome(string path, string? seen) => SeenFile.IsAtHome(seen, identities.GetValueOrDefault(path), identities.GetValueOrDefault(Path.GetDirectoryName(path)!));
        }

        async Task LookAsync(IEnumerable<string> paths, ConcurrentDictionary<string, string>? into = null) =>
            await Parallel.ForEachAsync(paths, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (path, token) =>
            {
                try
                {
                    if ((await storage.ReadAsync(path, () => Look(path), token, patient: true)).Value is not { } identity) return;
                    (into ?? places)[path] = FileIdentity.GetKey(identity) ?? "";
                    if (into == null && identity.Length > 0) identities[path] = identity;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Debug(ex, "没能核对来源: {Path}", path); }
            });

        // 找出对得上的位置，只有一处才算。现在读不了内容的也可能是它，不能当作没有看到：旁边碰巧像它的一份拷贝就成了唯一的一处。是不是它，跟过去之前还要看，见 MoveAsync
        async Task FindAsync(Registered source, Func<string, bool> isAlike, Func<string, bool> isThere, CancellationToken token)
        {
            var there = new List<string>();
            foreach (var path in FileIdentity.GetHalves(source.Identity).SelectMany(half => halves[half]).Distinct(Paths).Where(path => !Paths.Equals(path, Locate(source.Path))))
                if (isAlike(located[path]) && await CheckAsync(path, () => isThere(path), token) != false) there.Add(path);
            if (there is [var place]) likely[source] = place;
        }

        async Task<bool> IsAsync(string path, Func<bool> check, CancellationToken token) => await CheckAsync(path, check, token) == true;

        // 现在读不到、看不出来的为空
        async Task<bool?> CheckAsync(string path, Func<bool> check, CancellationToken token)
        {
            try { return await storage.ReadAsync(path, check, token, patient: true) is (true, var isIt) ? isIt : null; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Debug(ex, "没能核对来源: {Path}", path);
                return null;
            }
        }

        string? Look(string path)
        {
            if (storage.Identify(path) is { } identity && FileIdentity.GetKey(identity) != null) return identity;
            var state = SourcePresence.Probe(path);
            if (state == PathState.Present && HasIdentities(path)) unclear[path] = true;
            if (state != PathState.Missing) return null;
            // 单独挂载的存储没有接上时，系统对它上面的文件回答的也是没有这个名字
            if (!SourcePresence.IsDisconnected(path, folder, isSeparate: true, storage.Inspect)) return "";
            hollow[path] = true;
            return null;
        }
    }

    /// <summary>
    /// 同一个文件登记过两条，其中一条已经不在原处了，该跟着走的是哪一条。没有匹配上、用户也没有动过的不算，另外那一条才是：改了名、还没有扫描，用户就照新的名字识别过的会这样，见 <see cref="SourceService.FindIdleAsync"/>。
    /// 以前的版本能把同一个文件照两种大小写各登记一条。原来的名字都没有了的，跟到新的名字上的是入库了的，都没有入库就看有没有候选，和监听时改名一样，见 <see cref="SourceService.SeenSource.IsSupersededBy"/>。
    /// 标识证明不了的存储上，空出来的编号可能给了另一个文件，标识一样的两条说的不一定是同一个。没有关系：该跟着走的那一条，跟过去之前还要看内容，见 <see cref="Check"/>。
    /// </summary>
    /// <param name="former">监视文件夹以前的写法。两条一样的，跟过去的是监视的写法上的那一条。</param>
    /// <returns>留在原处的那些。</returns>
    private async Task<HashSet<int>> FindExtraAsync(Registered[] sources, Registered[] displaced, HashSet<string> former, string folder, CancellationToken ct)
    {
        var (gone, moved) = (displaced.ToHashSet(), displaced.Select(source => source.Key).ToHashSet());
        var shared = sources.Where(source => moved.Contains(source.Key)).GroupBy(source => source.Key).Where(group => group.Count() > 1).ToArray();
        if (shared.Length == 0) return [];
        var ids = shared.SelectMany(group => group.Select(source => source.Id)).ToArray();
        var idle = (await SourceService.FindIdleAsync(db, db.MediaSources.Where(s => ids.Contains(s.Id)), ct)).Values.ToHashSet();
        var extra = shared.Where(group => !group.All(source => idle.Contains(source.Id))).SelectMany(group => group.Select(source => source.Id)).Where(idle.Contains).ToHashSet();
        var twins = shared.Select(group => group.Where(source => !extra.Contains(source.Id)).ToArray()).Where(group => group.Length > 1 && group.All(gone.Contains) &&
            group.Select(source => source.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1).ToArray();
        var results = twins.Length == 0 ? [] : await SourceService.ReadSeen(db, db.MediaSources.Where(s => ids.Contains(s.Id))).ToDictionaryAsync(source => source.Id, source => (source.IsImported, source.HasPending), ct);
        extra.UnionWith(twins.SelectMany(group => group.OrderByDescending(source => results.GetValueOrDefault(source.Id)).ThenBy(source => former.Contains(source.Path[..folder.Length])).ThenBy(source => source.Id).Skip(1)).Select(source => source.Id));
        return extra;
    }

    /// <summary>它所在的文件夹有标识。这样的存储上偏偏读不到它自己的，只是一时，可能已经换成了别的。</summary>
    private bool HasIdentities(string path) => storage.Identify(Path.GetDirectoryName(path)!) != null;

    /// <summary>
    /// 不区分大小写的存储上，每个文件夹里实际叫什么名字。只改了大小写的，按登记的写法也找得到，标识也对，看不出来改过。记录不跟过去的话，扫描时列出来的是另一种写法，会登记成第二条。
    /// </summary>
    /// <param name="paths">登记过的位置，知道已经不在了的不用给。</param>
    /// <returns>把一个位置换成实际的写法。区分大小写的、看不出来的原样返回。</returns>
    internal static async Task<Func<string, string>> ReadSpellingsAsync(StorageProbe storage, string folder, IEnumerable<string> paths, CancellationToken ct)
    {
        IEnumerable<string> Levels(string path)
        {
            for (; path.Length > folder.Length; path = Path.GetDirectoryName(path)!) yield return path;
        }
        var names = new ConcurrentDictionary<string, ILookup<string, string>>(StringComparer.Ordinal);
        await Parallel.ForEachAsync(paths.SelectMany(Levels).Distinct(StringComparer.Ordinal).GroupBy(path => Path.GetDirectoryName(path)!),
            new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (inside, token) =>
            {
                try
                {
                    if ((await storage.ListAsync(inside.Key, () => List(inside.Key, inside.Select(path => Path.GetFileName(path))), token)).Value is { } listed)
                        names[inside.Key] = listed.ToLookup(name => name, StringComparer.OrdinalIgnoreCase);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Debug(ex, "没能列出文件夹: {Path}", inside.Key); }
            });
        return names.IsEmpty ? path => path : Spell;

        string Spell(string path)
        {
            if (path.Length <= folder.Length) return path;
            var (parent, name) = (Path.GetDirectoryName(path)!, Path.GetFileName(path));
            return Path.Combine(Spell(parent), names.GetValueOrDefault(parent)?[name].ToArray() is [var only] ? only : name);
        }

        // 换一种大小写就找不到的，区分大小写，不用列出来。看一个就知道
        static string[]? List(string folder, IEnumerable<string> names)
        {
            if (names.FirstOrDefault(name => SourcePresence.FlipCase(name) != name && Path.Exists(Path.Combine(folder, name))) is not { } one || !Path.Exists(Path.Combine(folder, SourcePresence.FlipCase(one)))) return null;
            var listed = StorageProbe.Reporting(Directory.EnumerateFileSystemEntries(folder)).Select(entry => Path.GetFileName(entry)).ToArray();
            return listed.Contains(one) && listed.Contains(SourcePresence.FlipCase(one)) ? null : listed; // 两种写法都有，是两个文件，还是区分大小写
        }
    }

    /// <summary>
    /// 哪些在登记的位置上认不出来：不在了、读不到，或者那里的标识和内容都对不上。存储断开时露出来的挂载点里，同名的就是这样。
    /// 每一条只看它自己的凭据，别的有多少还在、内容都对得上，也说明不了它：挂载点里可能留着大部分作品的拷贝。
    /// 升级之前登记的没有记过是哪些文件，都先当作认不出来，改名的时候再看，见 <see cref="SourceService.SeenSource.IsAt"/>。
    /// </summary>
    /// <param name="doubtful">标识没有对上，也不是在原来的文件夹里换过内容的。</param>
    private async Task<IReadOnlyList<string>> FindStrangersAsync(IEnumerable<Row> doubtful, CancellationToken ct)
    {
        var strangers = new ConcurrentBag<string>();
        await Parallel.ForEachAsync(doubtful, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (row, token) =>
        {
            try { if (row.FileKey != null && (await storage.ListAsync(row.Path, () => SeenFile.HasSameStamp(row.FileKey, row.Path), token)).Value) return; } // 可能有几千条，不看样本
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Debug(ex, "没能核对来源: {Path}", row.Path); }
            strangers.Add(row.Path);
        });
        return [.. strangers];
    }

    /// <summary>
    /// 还和入库时一样大。比那时大的，可能是之后又放进去过别的，例如番剧更新了几集：入库之前就建好的那些加起来正好那么大，选过的入口也在里面，才算。
    /// 不管是什么时候建的，只要有几个加起来那么大就算的话，挂载点里正好有一份那么大的说明，旁边放着什么都行。要列出里面的全部文件，在限时的读取里调用。
    /// </summary>
    /// <param name="storedAt">什么时候入库的。不知道的，还有存储说不出创建时间的，看不出哪些是后来放进去的。</param>
    /// <param name="entry">里面的入口，没有选过时为空。</param>
    /// <returns>说不清时为空：只差一点，或者大得多，又看不出多出来的是不是后来放进去的。</returns>
    public static bool? HasSize(string path, bool isFolder, long expected, DateTime? storedAt, string? entry, Func<string, FoundFile> inspect)
    {
        var files = (isFolder ? SourceContent.List(path) : [new FileInfo(path)]).Select(file => (Path: file.FullName, Size: SourceContent.Follow(file).Length)).ToArray();
        var size = files.Sum(file => file.Size);
        if (size == expected) return true;
        if (size > expected)
        {
            // 一个就比入库时整部还大的，那时一定还没有。剩下的加起来不够，就是另一个，不用知道是什么时候建的
            var fitting = files.Where(file => file.Size <= expected || SeenFile.IsClose(file.Size, expected)).Sum(file => file.Size);
            if (fitting < expected && !SeenFile.IsClose(fitting, expected)) return false;
            var created = storedAt == null ? [] : StorageProbe.Reporting(files).Select(file => (file.Path, file.Size, At: FileIdentity.ReadCreated(inspect(file.Path).Identity))).ToArray();
            if (storedAt == null || created.Any(file => file.At == null)) return null;
            var before = created.Where(file => file.At <= storedAt).ToArray();
            var kept = before.Sum(file => file.Size);
            if (kept == expected && (entry == null || before.Any(file => Paths.Equals(file.Path, entry)))) return true;
            if (SeenFile.IsClose(kept, expected)) return null;
        }
        return SeenFile.IsClose(size, expected) ? null : false;
    }

    /// <summary>
    /// 标识只有一半对得上，又说明不了是另一个。编号和创建时间都不会凭空变，只有重新挂载过的网络盘是这样，内容也没有变时可以认作原来的那一个。
    /// FAT 和 exFAT 不算，它们的编号和创建时间都会给别的文件用。
    /// </summary>
    private static bool IsHalfKnown(Registered source, string? now) => now != null && FileIdentity.IsProof(source.Identity) && FileIdentity.IsUnclear(source.Identity, now) && !FileIdentity.IsCopy(source.Identity, now);

    /// <summary>两个位置只有中间某一级的名字不一样时，是那一级的文件夹改了名。</summary>
    private static (string From, string To)? FindRenamedFolder(string from, string to)
    {
        if (Paths.Equals(from, to) || !Paths.Equals(Path.GetFileName(from), Path.GetFileName(to))) return null;
        while (Paths.Equals(Path.GetFileName(from), Path.GetFileName(to)))
        {
            if (Path.GetDirectoryName(from) is not { } one || Path.GetDirectoryName(to) is not { } other) return null; // 到顶了，不在同一个盘上
            (from, to) = (one, other);
        }
        return Paths.Equals(Path.GetDirectoryName(from), Path.GetDirectoryName(to)) ? (from, to) : null;
    }

    // 从 from 到 to 的，在从 folder 改到了 place 的那个文件夹里面，或者就是它
    private static bool IsInside(string from, string to, string folder, string place) => SourcePresence.MayBeInside(folder, from) && SourcePresence.MayBeInside(place, to);

    /// <summary>多半从 <paramref name="from"/> 到了 <paramref name="to"/> 的那一条，和里面单独登记的，现在都看得出是不是它了，见 <see cref="Result.Unread"/>。已经移除了、改到了别处的不用看。</summary>
    public async Task<bool> CanTellAsync(string from, string to, CancellationToken ct)
    {
        foreach (var row in await db.MediaSources.Where(s => s.FullPath == from).Concat(SourceService.Inside(db, from)).AsNoTracking().Select(s => new Row(s.Id, s.FullPath, s.IsFolder, s.FileKey)).ToListAsync(ct))
        {
            if (FileIdentity.GetKey(SeenFile.ReadIdentity(row.FileKey)) is not { } key) continue;
            var place = to + row.Path[from.Length..];
            try { if (await storage.ListAsync(place, () => { Check(new(row.Id, row.Path, row.IsFolder, row.FileKey, key), place); return true; }, ct) is not (true, true)) return false; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }
        return true;
    }

    /// <summary>
    /// 现在在这里的是它。文件夹还是那一个，里面的却都换过了的，说不清还是不是这部作品，留在原处，由用户核对。单个文件的标识证明不了时，内容也要没有变。在限时的读取里调用。
    /// </summary>
    /// <param name="known">只是写法变了的，登记的时候是什么样。</param>
    /// <param name="saved">换过内容、照样跟着走的，刚才看到的是哪一个。别的为空。</param>
    /// <returns>不是它的为空。</returns>
    /// <exception cref="IOException">现在读不到，看不出来。没有权限时是 <see cref="UnauthorizedAccessException"/>。</exception>
    private FoundFile? Check(Registered source, string place, SourceService.SeenSource? known = null, string? saved = null)
    {
        var file = storage.Inspect(place);
        // 空着的不是它。看的时候正好有东西放了进来的，再看一眼
        if (file.State == PathState.Unknown && !(file.IsFolder && SourcePresence.IsEmpty(place)) && (file = storage.Inspect(place)).State == PathState.Unknown) throw new IOException($"暂时读不到: {place}");
        var isIt = file.State == PathState.Present && file.IsFolder == source.IsFolder && (saved != null ? FileIdentity.IsSurelySame(saved, file.Identity)
            : source.Key.Length == 0 ? SourcePresence.Exists(source.Path) && known?.IsStillAt(place, file.Identity, storage) != false : FileIdentity.GetKey(file.Identity) != source.Key ? IsHalfKnown(source, file.Identity) ? SeenFile.HasWholeContent(source.Known, place, file.IsFolder)
                    : file.IsFolder && !FileIdentity.IsProof(file.Identity) && SeenFile.IsMovedTo(source.Known, place, storage.Inspect)
                : file.IsFolder ? storage.FindReplacement(source.Known, file.Identity, place, isMoved: true) == null
                : FileIdentity.IsProof(file.Identity) || SeenFile.HasSameContent(source.Known, place));
        return isIt ? file : null;
    }

    /// <summary>一起改到新的位置上。核对之后又变过的、新的位置上还有别的记录的，留在原处。没有匹配上、用户也没有动过的让开，见 <see cref="SourceService.FindIdleAsync"/>。</summary>
    /// <param name="moves">没有带着标识的还在原来的位置上，只是写法变了。</param>
    /// <param name="saved">见 <see cref="Check"/>。</param>
    /// <returns>改过的记录和它们原来的位置，还有 <see cref="Result.Renamed"/>，让开了的编号，和现在读不到、看不出是不是它的编号，见 <see cref="Result.Unread"/>。</returns>
    private async Task<(IReadOnlyDictionary<int, string>, IReadOnlyList<string>, IReadOnlyCollection<int>, IReadOnlyCollection<int>)> MoveAsync(Dictionary<Registered, string> moves, IReadOnlyDictionary<int, string> saved, CancellationToken ct)
    {
        var (files, keys, unread) = (new ConcurrentDictionary<int, FoundFile>(), new ConcurrentDictionary<int, PlaceKeys>(), new ConcurrentDictionary<int, bool>());
        var respelled = moves.Keys.Where(source => source.Key.Length == 0).Select(source => source.Id).ToArray();
        var known = respelled.Length == 0 ? [] : await SourceService.ReadSeen(db, db.MediaSources.Where(s => respelled.Contains(s.Id))).ToDictionaryAsync(source => source.Id, ct);
        await Parallel.ForEachAsync(moves, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (move, token) =>
        {
            var (source, place) = (move.Key, move.Value);
            var file = default(FoundFile);
            try
            {
                (var isAnswered, file) = await storage.ListAsync(place, () =>
                {
                    var it = Check(source, place, known.GetValueOrDefault(source.Id), saved.GetValueOrDefault(source.Id));
                    if (it != null && source.Key.Length > 0) keys[source.Id] = storage.ReadKeys(place, source.FileKey, it.Identity, source.Path).Keys; // 只是写法变了的，凭据不动
                    return it;
                }, token);
                if (isAnswered && file == null) return; // 不是它
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Debug(ex, "没能核对来源: {Path}", place); }
            // 现在看不出来的，换了位置的先不动。只是写法变了的照改：还是那个位置，不改的话，扫描会按现在的写法另外登记一条，它就再也改不过来了
            if (file != null || source.Key.Length == 0) files[source.Id] = file ?? new(PathState.Unknown, source.IsFolder, Identity: null);
            else unread[source.Id] = true;
        });
        // 专辑和里面单独登记的一起走，有一个现在看不出来就一起等。分开了的话，剩下的以后就不知道该到哪里去找。专辑已经看出是另一张、不会跟过去的也一样，不然新的名字上马上登记了换上来的那一张，分不清是哪一条改了名
        foreach (var (album, to) in unread.IsEmpty ? [] : moves.Where(move => move.Key is { IsFolder: true, Key.Length: > 0 }).ToArray())
        {
            var together = moves.Where(move => IsInside(move.Key.Path, move.Value, album.Path, to)).Select(move => move.Key.Id).ToArray();
            if (!Array.Exists(together, unread.ContainsKey)) continue;
            foreach (var id in together)
            {
                files.TryRemove(id, out _);
                unread[id] = true;
            }
        }
        // 放着它的已经看出是另一部的，里面没有记过是哪个文件的，碰巧一样大也不能跟着改
        var others = moves.Keys.Where(source => source.IsFolder && source.Key.Length == 0 && !files.ContainsKey(source.Id)).Select(source => source.Path).ToHashSet(Paths);
        bool IsInsideAnother(string path) => Path.GetDirectoryName(path) is { } folder && (others.Contains(folder) || IsInsideAnother(folder));
        foreach (var source in moves.Keys.Where(source => others.Count > 0 && source.FileKey == null && IsInsideAnother(source.Path))) files.TryRemove(source.Id, out _);

        var ids = files.Keys.ToArray();
        var placeOf = moves.ToDictionary(move => move.Key.Id, move => move.Value);
        var sources = await SourceService.ReadSeen(db, db.MediaSources.Where(s => ids.Contains(s.Id))).ToDictionaryAsync(source => source.Id, ct);
        var entries = await SourceService.AlignEntriesAsync(storage, sources.Values.Select(source => (source, placeOf[source.Id])), ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var records = await db.MediaSources.Include(s => s.MediaBase).Where(s => ids.Contains(s.Id)).ToDictionaryAsync(s => s.Id, ct);
        var pending = (await db.PendingIdentifications.Where(p => ids.Contains(p.MediaSourceId)).Select(p => p.MediaSourceId).ToListAsync(ct)).ToHashSet();
        var ready = moves.Where(move => records.TryGetValue(move.Key.Id, out var record) && (record.FullPath, SeenFile.Trust(record.FileKey)) == (move.Key.Path, move.Key.Known))
            .GroupBy(move => move.Value, Paths).Where(claims => claims.Count() == 1).ToDictionary(claims => claims.Key, claims => claims.Single().Key.Id, Paths);
        var targets = ready.Keys.ToArray();
        var taken = await db.MediaSources.AsNoTracking().Where(s => targets.Contains(s.FullPath)).Select(s => new { s.Id, s.FullPath }).ToListAsync(ct);
        // 只是写法变了、现在又看不出是不是它的，不能占了别的位置
        var idle = (await SourceService.FindIdleAsync(db, db.MediaSources.Where(s => targets.Contains(s.FullPath)), ct)).Where(other => files[ready[other.Key]].State == PathState.Present).Select(other => other.Value).ToHashSet();
        // 占着新位置的那一条自己不走，这一条就也走不了，再占着它的位置。里面换过内容的只跟着专辑走，专辑看出是另一张、走不了的也留下
        for (var count = -1; count != ready.Count;)
        {
            count = ready.Count;
            var leaving = ready.Values.ToHashSet();
            foreach (var (source, place) in moves.Where(move => saved.ContainsKey(move.Key.Id)))
                if (moves.Any(album => album.Key.IsFolder && !leaving.Contains(album.Key.Id) && IsInside(source.Path, place, album.Key.Path, album.Value))) ready.Remove(place);
            foreach (var other in taken.Where(other => !leaving.Contains(other.Id) && !idle.Contains(other.Id))) ready.Remove(other.FullPath);
        }
        if (ready.Count == 0) return (new Dictionary<int, string>(), [], [], [.. unread.Keys]);
        var givingWay = taken.Where(other => ready.ContainsKey(other.FullPath) && !ready.ContainsValue(other.Id)).Select(other => other.Id).ToArray();
        await SourceService.GiveWayAsync(db, givingWay, ct);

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
            if (entries.GetValueOrDefault(id) is { } entry && record.EntryFilePath == sources[id].EntryFilePath) record.EntryFilePath = entry;
            SourceService.Relocate(discovery, record, place, keys.GetValueOrDefault(id), pending.Contains(id));
            if (record.Classify(record.MediaBase != null, pending.Contains(id)) == SourceState.Unidentified && Path.GetFileName(from) != Path.GetFileName(place)) renamed.Add(place);
            Log.Information("没有在监听的时候改过名，库记录跟随到新路径: {OldPath} -> {NewPath}", from, place);
        }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return (old, renamed, givingWay, [.. unread.Keys]);
    }
}
