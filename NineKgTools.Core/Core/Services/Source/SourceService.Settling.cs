using Microsoft.EntityFrameworkCore;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using Serilog;

namespace NineKgTools.Core.Services.Source;

/// <summary>刚写进去的一条，和同一个文件的另外几条对过之后怎么样了，见 <see cref="SourceService.SettleAsync"/>。</summary>
internal enum Settlement
{
    /// <summary>留在原处：已经在现在的名字上了，或者跟不过去，现在在那里的看不出还是它。</summary>
    Kept,

    /// <summary>让给了另一条，它要紧一些。</summary>
    Yielded,

    /// <summary>用户在新的名字上移除过，撤回了。</summary>
    Dismissed,

    /// <summary>用户刚刚改过，不能撤回。</summary>
    Changed,

    /// <summary>跟到了新的名字上、去掉了另外几条，写进去的那一下可能又改了名。或者看的时候又变了，什么都没有改。都要再看一遍。</summary>
    Again
}

/// <summary>同一个文件有两条时，哪一条要紧。</summary>
internal enum Worth
{
    /// <summary>没有匹配上，只有一个名字，丢了也没有什么。</summary>
    Blank,

    /// <summary>后台识别出来的，用户还没有动过。</summary>
    Automatic,

    /// <summary>
    /// 带着用户的内容，请求识别之前就有了：入了库的，他填过、改过的候选，选过播放器、改过类型的。他接着又点了识别，要的是新的结果，所以两条都留着。
    /// 程序重新启动之后，分不清候选是不是后台识别的，也当作他的。
    /// </summary>
    Earlier,

    /// <summary>用户点的识别，这次的结果，他还没有动过。</summary>
    Requested,

    /// <summary>请求识别之后，用户在别的窗口里填好、改过的候选，还有这之后入了库的。</summary>
    Since
}

/// <summary>一个名字上登记的是哪一个文件，见 <see cref="SourceService.FindHolderAsync"/>。</summary>
internal enum Holder
{
    /// <summary>没有登记，登记的只有一个名字，或者登记的就是它。</summary>
    None,

    /// <summary>另一个文件。那一个删掉了、挪走了，名字给了它。</summary>
    Another,

    /// <summary>看上去一样，说不清：可能是另一个硬链接、拷出来的一份。</summary>
    Unclear
}

public partial class SourceService
{
    /// <summary>同一个文件的另一条。</summary>
    /// <param name="HasChoice">见 <see cref="MediaSource.HasChoice"/>。</param>
    private sealed record Row(SeenSource Source, PendingRevision? Pending, bool HasChoice)
    {
        /// <summary>没有匹配上，用户也没有动过，见 <see cref="FindIdleAsync"/>。</summary>
        public bool IsIdle => Pending == null && !Source.IsImported && !HasChoice;
    }

    /// <param name="IsThere">就登记在文件现在的名字上。不是的话，它的名字上已经没有东西了。</param>
    /// <param name="IsSure">刚写进去的那一条说的也是它。不确定的是刚写进去的那一条：后台识别的没有取样本，两个可能只是碰巧一样长，这时只能让给它。</param>
    private sealed record Twin(Row Row, Worth Worth, bool IsThere, bool IsSure)
    {
        public string Path => Row.Source.FullPath;
    }

    /// <summary>这一条现在登记在哪里，已经移除了的为空。</summary>
    internal Task<string?> FindPathAsync(int id, CancellationToken ct) => _dbContext.MediaSources.Where(s => s.Id == id).Select(s => s.FullPath).SingleOrDefaultAsync(ct);

    /// <summary>同上，连同那一条上记着的，见 <see cref="MediaSource.FileKey"/>。</summary>
    internal async Task<(string Path, string? FileKey)?> FindPlaceAsync(int id, CancellationToken ct) =>
        await _dbContext.MediaSources.Where(s => s.Id == id).Select(s => new { s.FullPath, s.FileKey }).SingleOrDefaultAsync(ct) is { } source ? (source.FullPath, source.FileKey) : null;

    /// <summary>这一条还有候选，或者入了库。</summary>
    internal Task<bool> HasResultAsync(int id, CancellationToken ct) => _dbContext.MediaSources.AnyAsync(s => s.Id == id && (s.MediaBase != null || _dbContext.PendingIdentifications.Any(p => p.MediaSourceId == id)), ct);

    /// <summary>
    /// 刚写进去的 <paramref name="own"/> 说的那个文件现在叫 <paramref name="name"/>。同一个文件只留一条，登记在现在的名字上：空着的跟过去，还有另一条的看哪一条要紧，一样的留 own。
    /// 让位的那一条在同一个写事务里去掉，留下的那一条变过、跟不过去的，什么都不改。两边同时在看的时候，不会都让掉。
    /// </summary>
    /// <param name="isNewThere">写进去之后没有一直在这个名字上。用户在这里移除过的，不能又加回来。</param>
    /// <param name="withdraw">去掉 own，在写事务里调用。用户改过的为 false，不在那里了的为空。</param>
    /// <param name="isUnread">那里现在读不了内容，只是多半是它。没有登记过别的才跟过去。</param>
    internal async Task<Settlement> SettleAsync(SavedSource own, string name, bool isNewThere, Func<Task<bool?>> withdraw, CancellationToken ct, bool isUnread = false)
    {
        var (isAt, checkedAt) = (own.Source.FullPath == name, _discovery.Now);
        try
        {
            var identity = (await _storage.ReadAsync(name, () => _storage.Identify(name), ct, patient: true)).Value;
            var twins = await FindTwinsAsync(own, name, identity, ct, isUnread);
            // 选过播放器、改过类型的，还有他原来就有候选的，只去掉这次的结果。最后那一次只是丢弃了候选的，来源还在待识别列表里
            if ((own.CanWithdraw || own.CanWithdrawResult) && await FindDismissedAsync(isHere: isNewThere && twins != null) is (true, var isDiscard))
                return await WithdrawAsync(own.CanWithdraw && twins is { Count: 0 } && isDiscard ? KeepUnidentifiedAsync : withdraw, ct) switch { true => Settlement.Dismissed, false => Settlement.Changed, _ => Settlement.Again };
            if (twins == null) return await StayAsync(); // 这个名字上登记的是另一个文件，没有让开
            var there = twins.Find(twin => twin.IsThere);
            // 现在的名字上那一条丢不得的，别的都过不去，只和它比。用户自己连着点了两次的，先存好的那一次算，已经入了库的不让
            var best = there != null && !IsSpare(there) ? there : twins.MaxBy(twin => (twin.Worth, twin.IsThere));
            var isYielding = own.CanWithdraw && (best?.Worth > own.Worth || best?.Worth == Worth.Requested && own is { Worth: Worth.Requested, IsImported: false } || best is { IsSure: false, Worth: not Worth.Blank });
            var spare = twins.Where(twin => IsSpare(twin) && !(isYielding && twin == best)).ToArray();
            if (isYielding)
            {
                bool? withdrawn = null;
                async Task<bool> YieldAsync() => await AreUnchangedAsync(twins, ct) && (withdrawn = await withdraw()) == true && await DropAsync(spare, ct);
                if (best!.IsThere ? await WriteAsync(YieldAsync, ct) : await MoveAsync(best.Path, name, ct, LookNow(best.Path, YieldAsync)) != null) return Settlement.Yielded;
                return withdrawn == false ? Settlement.Changed : Settlement.Again;
            }
            async Task<bool> TakeAsync() => !IsDismissedAgain() && !IsAboutAnother(own.Source.Id, own.Source.Sight!, own.Moment) && await FindPathAsync(own.Source.Id, ct) == own.Source.FullPath && (!own.HasResult || await HasResultAsync(own.Source.Id, ct)) &&
                await AreUnchangedAsync(spare, ct) && await DropAsync(spare, ct);
            bool IsDismissedAgain() => isNewThere && own.CanWithdraw && _discovery.IsDismissedAgain(name, checkedAt, identity); // 用户可能刚刚才移除、丢弃的
            if (isAt)
            {
                if (spare.Length == 0) return Settlement.Kept;
                await WriteAsync(TakeAsync, ct);
                return Settlement.Again;
            }
            if (twins.Exists(twin => !IsSpare(twin) && (twin.IsThere || !twin.IsSure))) return Settlement.Kept; // 两条都丢不得，或者那个名字是另一条的
            // 原来的名字上又有了东西的，要看得出那里的是另一个
            var (sight, from) = (own.Source.Sight!, own.Source.FullPath);
            var hasLeft = FileIdentity.IsSurelySame(SeenFile.ReadIdentity(sight.FileKey), identity) || (await _storage.ReadAsync(from, () => sight.IsReplacedAt(from, _storage.Inspect(from), _storage.Inspect), ct, patient: true)).Value;
            var look = LookNow(from, TakeAsync) with { HasLeft = hasLeft };
            if (await MoveAsync(own.Source.FullPath, name, ct, look) != null) return Settlement.Again;
            // 又改了名的、有了别的一条的再看一遍，不然看几遍都一样
            return look.IsMissing || IsDismissedAgain() || await FindPathAsync(own.Source.Id, ct) != own.Source.FullPath || !await AreUnchangedAsync(twins, ct) ||
                there == null && await _dbContext.MediaSources.AnyAsync(s => s.FullPath == name, ct) ? Settlement.Again : Settlement.Kept;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Information(ex, "刚登记的改了名，新的名字现在读不到: {Path} -> {NewPath}", own.Source.FullPath, name);
            return await StayAsync();
        }

        // 用户移除、丢弃过它：在识别期间用过的别的名字上，或者就在现在的名字上（isHere）。是移除还是只丢弃了候选，看最后那一次
        async Task<(bool IsDismissed, bool IsDiscard)> FindDismissedAsync(bool isHere)
        {
            var elsewhere = _discovery.FindDismissedElsewhere(own.Source.Sight! with { Trail = own.Source.Sight.Trail.To(name) }, own.Source.Id);
            if (isHere && await FindSinceAsync(name, own.Moment, ct) is var since && await IsDismissedSinceAsync(name, since, ct))
                return (true, _discovery.FindDismissed(name) is { } here && here.Moment > since && (elsewhere?.Moment > here.Moment ? elsewhere : here).IsDiscard); // 照另一种大小写移除的找不到，当作移除
            return (elsewhere != null, elsewhere?.IsDiscard == true);
        }

        // 用户没有动过的，丢得。他点的识别留下的候选，自己已经入了库的话也用不着了，给它选过播放器、改过类型的除外。带着结果的，自己也要有结果才行
        bool IsSpare(Twin twin) => twin.Worth == Worth.Blank || own.HasResult && twin.IsSure &&
            (twin.Worth == Worth.Automatic || twin is { Worth: Worth.Requested, Row.HasChoice: false } && own is { Worth: Worth.Requested, IsImported: true });

        // 用户只丢弃了候选，来源还要留在待识别列表里。他那一条已经给这一条让开了：扫描、监视先把这一条对到了新的名字上
        async Task<bool?> KeepUnidentifiedAsync()
        {
            if (await withdraw() is var isWithdrawn && isWithdrawn != true) return isWithdrawn;
            var left = own.MoveTo(name).Source;
            (left.Id, left.Identified, left.InDatabase, left.SiteFailures) = (0, false, false, null);
            _dbContext.MediaSources.Add(left);
            await _dbContext.SaveChangesAsync(ct);
            return true;
        }

        // 看的时候又改了名的，看到的说明不了什么
        async Task<Settlement> StayAsync() => await _storage.ReadAsync(name, () => SourcePresence.Probe(name), ct) is (true, PathState.Missing) ? Settlement.Again : Settlement.Kept;

        Renaming.Look LookNow(string from, Func<Task<bool>> prepare) => new Renaming(from, name).LookNow() with { Prepare = prepare };
    }

    /// <summary>
    /// 同一个文件的另外几条：登记在它现在的名字上的，还有请求识别之后才写进库里、登记在别的位置上、那里已经没有了的（用户改成那个名字、登记过，又改了名，或者从那里搬了过来）。
    /// 以前就登记在别处的不在这里管：扫描、开始监视的时候会自己对上，入库的时候也会，那里核对得更细，见 <see cref="UnnoticedRenames"/>。
    /// 看上去一样的可能是另一个：硬链接、拷出来的一份，没有标识时碰巧一样长的一首。带着结果的要看得出是同一个：标识一样、又只有这一个名字，或者看得出是改了名，见 <see cref="IsSure"/> 和 <see cref="Trail.IsOne"/>。
    /// 它原来的位置也要核对过、确实已经没有了，不然各留各的：那一个可能只是暂时移走，存储也可能只是没有接上。
    /// </summary>
    /// <param name="identity">它现在的标识。</param>
    /// <returns><paramref name="name"/> 上登记的是另一个文件时为空。没有匹配上、用户也没有动过的不算，见 <see cref="FindIdleAsync"/>。</returns>
    private async Task<List<Twin>?> FindTwinsAsync(SavedSource own, string name, string? identity, CancellationToken ct, bool isUnread)
    {
        // 它改走了，这个名字上又换进来了另一个：看到的说明不了它，那一个的几条记录也不归它管
        if (!isUnread && !(await _storage.ListAsync(name, () => own.Source.Sight!.IsAt(name, identity, own.Source.IsFolder), ct)).Value) return own.Source.FullPath == name ? [] : null;
        var there = own.Source.FullPath == name ? null : await FindThereAsync();
        var others = _discovery.FindSavedSince(own.Moment, name, identity, own.Source.FileKey).Where(id => id != own.Source.Id && id != there);
        var rows = await ReadRowsAsync([.. others, .. there is { } known ? [known] : Array.Empty<int>()], ct);
        var now = rows.Count == 0 || own.Source.Sight!.Trail.Beside == null ? null : await _storage.ListNamesAsync(Path.GetDirectoryName(name)!, ct);
        var twins = new List<Twin>();
        foreach (var row in rows)
        {
            var (source, its, worth) = (row.Source, _discovery.FindSight(row.Source.Id), WorthOf(row));
            var isThere = source.Id == there;
            if (!isThere && (its == null || Path.GetDirectoryName(source.FullPath) != Path.GetDirectoryName(its.Place) || !await its.Look.IsGoneAsync(source.FullPath, _storage, ct))) continue;
            // 只剩一个名字的，说的是谁都让开
            var (isIt, isSure) = isThere && worth == Worth.Blank ? (true, true) : (await _storage.ListAsync(name, () => Judge(source, its, worth, isThere), ct)).Value;
            if (isIt) twins.Add(new Twin(row, worth, isThere, isSure));
            else if (isThere) return null;
        }
        return twins;

        // 说的都是现在在这里的这一个
        (bool IsIt, bool IsSure) Judge(SeenSource source, Sight? its, Worth worth, bool isThere)
        {
            var sight = own.Source.Sight!;
            if (IsReplaced(source)) return default;
            // 没有匹配上的丢了也没有什么，是另一个硬链接、已经删掉了的也不用留着
            if (IsCertainly(sight, worth == Worth.Blank ? null : its, its?.FileKey ?? source.FileKey, name, identity) || isThere && own.Worth == Worth.Blank && !IsAnother(source)) return (true, true);
            // 看那一个的时候，旁边已经有了现在这个名字的，是改名之后才拷的一份
            if (its?.IsAt(name, identity, source.IsFolder) != true || its.Trail.To(source.FullPath) is var trail && (trail.Saw(name) || !sight.Trail.IsOne(trail, now))) return default;
            return IsSure(sight, its, source.FullPath) ? (true, true) : (its.IsSurelyAt(name, identity, source.IsFolder), false);
        }

        // 只有大小写不一样的，可能是同一个位置
        async Task<int?> FindThereAsync()
        {
            var spellings = (await FindSpellingsAsync(_dbContext, name, ct)).ToLookup(one => one.Id == own.Source.Id);
            var known = spellings[false].All(one => one.FullPath != name) && spellings[false].Any() ? await FindSamePlaceAsync(_dbContext, _storage, name, ct, judged: [.. spellings[true]]) : name;
            return spellings[false].FirstOrDefault(one => one.FullPath == known)?.Id;
        }

        // 文件夹还是那一个，里面的也可能都换过了
        bool IsReplaced(SeenSource source) => source.FileKey == null ? source.IsAt(name, _storage.Inspect) == false : _storage.FindReplacement(source.Known, identity, name, isMoved: true) != null;

        // 大小和时间碰巧一样的，标识说得清是另一个文件
        bool IsAnother(SeenSource source) => !source.IsFolder && FileIdentity.IsSurelyAnother(SeenFile.ReadIdentity(source.FileKey), identity);

        Worth WorthOf(Row row) => (row.Source.IsImported ? Worth.Since : _discovery.WorthOf(row.Pending)) is var worth &&
            (worth > Worth.Automatic ? !_discovery.IsSavedSince(row.Source.Id, own.Moment) : row.HasChoice) ? Worth.Earlier : worth;
    }

    private async Task<List<Row>> ReadRowsAsync(int[] ids, CancellationToken ct)
    {
        if (ids.Length == 0) return [];
        var pending = await _dbContext.PendingIdentifications.AsNoTracking().Where(p => ids.Contains(p.MediaSourceId)).ToDictionaryAsync(p => p.MediaSourceId, ct);
        return [.. (await _dbContext.MediaSources.AsNoTracking().Include(s => s.MediaBase).Where(s => ids.Contains(s.Id)).ToListAsync(ct)).Select(source =>
            new Row(SeenSource.Of(source, source.MediaBase, pending.GetValueOrDefault(source.Id)), PendingRevision.Read(pending.GetValueOrDefault(source.Id)), source.HasChoice))];
    }

    /// <summary>另外那几条还是刚才看到的样子。</summary>
    private async Task<bool> AreUnchangedAsync(IReadOnlyCollection<Twin> twins, CancellationToken ct)
    {
        var now = (await ReadRowsAsync([.. twins.Select(twin => twin.Row.Source.Id)], ct)).ToDictionary(row => row.Source.Id);
        return twins.All(twin => now.TryGetValue(twin.Row.Source.Id, out var row) && Read(row) == Read(twin.Row));

        static (string, string?, string?, bool, PendingRevision?, bool) Read(Row row) => (row.Source.FullPath, row.Source.EntryFilePath, row.Source.FileKey, row.Source.IsImported, row.Pending, row.HasChoice);
    }

    private async Task<bool> DropAsync(IReadOnlyCollection<Twin> twins, CancellationToken ct)
    {
        var ids = twins.Select(twin => twin.Row.Source.Id).ToArray();
        if (ids.Length == 0) return true;
        await _dbContext.PendingIdentifications.Where(p => ids.Contains(p.MediaSourceId)).ExecuteDeleteAsync(ct);
        await _dbContext.MediaSources.Where(s => ids.Contains(s.Id)).ExecuteDeleteAsync(ct);
        Log.Information("同一个文件还登记过另外几条，用不着了，去掉了: {Paths}", twins.Select(twin => twin.Path));
        return true;
    }

    /// <summary>在一个写事务里做完，返回 false 时什么都不改。</summary>
    private async Task<bool> WriteAsync(Func<Task<bool>> act, CancellationToken ct)
    {
        await using var transaction = await _dbContext.Database.BeginTransactionAsync(ct);
        var isDone = await act();
        if (isDone) await transaction.CommitAsync(ct);
        _dbContext.ChangeTracker.Clear();
        return isDone;
    }

    /// <summary>撤回刚写进去的一条，不看还有没有另一条。</summary>
    /// <param name="withdraw">见 <see cref="SettleAsync"/>。</param>
    internal async Task<bool?> WithdrawAsync(Func<Task<bool?>> withdraw, CancellationToken ct)
    {
        bool? isWithdrawn = null;
        await WriteAsync(async () => (isWithdrawn = await withdraw()) == true, ct);
        return isWithdrawn;
    }

    /// <summary>撤回刚写进去、还没有入库的一条，在写事务里调用。</summary>
    /// <param name="saved">写进去的样子，带着那时的版本。</param>
    /// <param name="keepsSource">只去掉候选，来源留在待识别列表里。</param>
    /// <returns>之后别的窗口改过、处理过的为 false，不在原来的名字上了、移除了的为空，都没有动。</returns>
    internal async Task<bool?> WithdrawAsync(MediaSource saved, bool keepsSource)
    {
        var row = await _dbContext.MediaSources.AsNoTracking().Where(s => s.Id == saved.Id)
            .Select(s => new { Source = s, IsImported = s.MediaBase != null, Pending = _dbContext.PendingIdentifications.FirstOrDefault(p => p.MediaSourceId == s.Id) }).SingleOrDefaultAsync();
        if (row == null || row.Source.FullPath != saved.FullPath) return null;
        if (row.IsImported || SourceRevision.Read(row.Source, row.Pending) != saved.Revision || (row.Source.EntryFilePath, row.Source.PossibleTopCategory) != (saved.EntryFilePath, saved.PossibleTopCategory)) return false;
        await _dbContext.PendingIdentifications.Where(p => p.MediaSourceId == saved.Id).ExecuteDeleteAsync();
        if (keepsSource) await _dbContext.MediaSources.Where(s => s.Id == saved.Id).ExecuteUpdateAsync(set => set.SetProperty(s => s.Identified, false));
        else await _dbContext.MediaSources.Where(s => s.Id == saved.Id).ExecuteDeleteAsync();
        return true;
    }

    /// <summary>
    /// 刚刚撤回入库的，来源留了下来，资料存成它的候选，在同一个写事务里调用。库里原来的那一部放了回去的，这里照原来的样子重新登记。
    /// 来源上记着的是哪个文件见 <see cref="SavedSource.Seen"/>，是入库之前最后一次核对的那一个：换上来的这期间又改了名的，监视已经把来源上的换成了它。
    /// 用户自己填过、改过的候选，入库的时候用掉了，这次提交的又是另外识别、填写的，没有入成的话照原样放回去：这次提交的还在他打开的窗口里。
    /// </summary>
    /// <param name="isAutomatic">见 <see cref="PendingIdentificationService.WriteAsync"/>。</param>
    /// <returns>要重新登记的位置上，换上来的那一个已经自己登记了的为空。</returns>
    internal async Task<MediaSource?> ReturnToPendingAsync(SavedSource own, bool? isAutomatic, CancellationToken ct)
    {
        var (draft, source) = (own.Draft!, own.Moved?.Candidate ?? await _dbContext.MediaSources.SingleAsync(s => s.Id == own.Source.Id, ct));
        if (own.Moved is { } moved)
        {
            // 就在刚刚空出来的那个位置上，换上来的那一个这期间可能又改了名。记录已经由监视带回了原来的位置的，还照这次识别的位置
            var place = moved.To.FullPath == moved.From.FullPath ? source.FullPath : moved.To.FullPath;
            if (await _dbContext.MediaSources.AnyAsync(s => s.FullPath == place, ct)) return null;
            (source.Id, source.EntryFilePath, source.FullPath, source.FileKey) = (0, SourcePresence.Rebase(source.EntryFilePath, source.FullPath, place), place, own.Source.FileKey);
            _dbContext.MediaSources.Add(source);
        }
        own = _discovery.KeepDoubt(own, source.FullPath); // 只是读不到才退回来的，别的窗口里可能看出换过，那时候选还不在，没有地方可以记
        if (own is { IsUsers: true, Used: { } used } && !draft.IsStored && !_discovery.IsAutomatic(PendingRevision.Read(used.Pending)))
        {
            source.FileKey = own is { IsUnread: true, Replaced.Whole: null } ? used.FileKey : SeenFile.Distrust(used.FileKey);
            return await PendingIdentificationService.RestoreAsync(_dbContext, source, used, ct);
        }
        source.FileKey = own.Seen ?? SeenFile.Distrust(source.FileKey);
        return await PendingIdentificationService.WriteAsync(_dbContext, _discovery, source, pending: null, draft.PrepareReturn(), draft.Match, draft.Source.Sight, isAutomatic, ct);
    }

    /// <summary>来源不再属于库里的那一部，留在待识别列表里，在写事务里调用。</summary>
    internal Task DetachAsync(int id) => _dbContext.MediaSources.Where(s => s.Id == id)
        .ExecuteUpdateAsync(set => set.SetProperty(s => EF.Property<int?>(s, "MediaBaseId"), (int?)null).SetProperty(s => s.InDatabase, false).SetProperty(s => s.Identified, false));

    /// <summary>
    /// 标识证明登记的就是现在在这里的这一个，正在识别的那时和现在又都只有一个名字：不用知道中间改成过什么，一定是同一个。要访问磁盘，通过 <see cref="StorageProbe"/> 调用。
    /// 那时就有几个硬链接的不算：正在识别的删掉了，剩下的那一个有它自己的记录。登记的那一条看的时候有几个的也不算：那是后来才建的，两个同时在过，之后又拷到别处、删掉了。
    /// </summary>
    /// <param name="sight">正在识别的，那时看到的。</param>
    /// <param name="its">登记的那一条，那时看到的。不知道时为空。</param>
    /// <param name="seen">登记的是哪个文件。</param>
    /// <param name="identity">现在在这里的标识。</param>
    private static bool IsCertainly(Sight sight, Sight? its, string? seen, string path, string? identity) =>
        sight.Look.HasOneName && its?.Look.HasOneName != false && FileIdentity.IsSurelySame(SeenFile.ReadIdentity(seen), identity) && FileIdentity.HasOneName(path);

    /// <summary>在这个时刻之后又登记过，说的是另一个文件：它挪走了，这个位置上换成了另一个，用户把那一个的资料填在了这一条上。</summary>
    internal bool IsAboutAnother(int id, Sight sight, long moment) =>
        _discovery.IsSavedSince(id, moment) && _discovery.FindSight(id) is { } its && its.Moment > sight.Moment && !SeenFile.IsLike(its.FileKey, sight.FileKey);

    /// <summary>
    /// 正在识别的现在叫这个名字，这个名字上登记的是不是它。登记的是另一个的，它的候选、入了库的、选过的播放器都不能给这一个用。
    /// 没有匹配上、用户也没有动过的会让开，不算。
    /// </summary>
    /// <param name="own">正在识别的是哪一条，没有登记过的为 0。</param>
    /// <param name="sight">正在识别的是哪一个文件。</param>
    /// <param name="now">见 <see cref="Trail.IsOne"/>。</param>
    internal async Task<Holder> FindHolderAsync(string name, int own, Sight sight, Names? now, CancellationToken ct)
    {
        if (await ReadRowsAsync(await _dbContext.MediaSources.Where(s => s.FullPath == name && s.Id != own).Select(s => s.Id).ToArrayAsync(ct), ct) is not [{ IsIdle: false, Source: var source }]) return Holder.None;
        var its = _discovery.FindSight(source.Id);
        if ((its?.FileKey ?? source.FileKey) is not { } seen) return Holder.Unclear;
        if ((await _storage.ReadAsync(name, () => IsCertainly(sight, its, seen, name, _storage.Identify(name)), ct, patient: true)).Value) return Holder.None;
        if (!SeenFile.IsLike(seen, sight.FileKey)) return Holder.Another;
        if (its == null || !sight.Trail.IsOne(its.Trail.To(name), now)) return Holder.Unclear;
        // 后台识别的没有取样本，说不准是不是它。登记的确实是现在在这里的，可以跟过去，到时候让给它，见 SettleAsync
        return IsSure(sight, its, name) || sight.Print is not { Length: > 0 } && (await _storage.ListAsync(name, () => its.IsSurelyAt(name, _storage.Identify(name), source.IsFolder), ct)).Value ? Holder.None : Holder.Unclear;
    }

    /// <summary>
    /// 两边看上去一样，不会是碰巧。标识证明不了的，光是大小和修改时间一样还不够，两首歌可能一样长：两边都要取过内容的样本，或者看到过它叫对方用的名字，那是收到了改名的通知。
    /// </summary>
    /// <param name="registered">另一条登记在哪里。</param>
    private static bool IsSure(Sight own, Sight its, string registered) => FileIdentity.IsSurelySame(SeenFile.ReadIdentity(its.FileKey), SeenFile.ReadIdentity(own.FileKey)) ||
        own.Print is { Length: > 0 } && its.Print is { Length: > 0 } || its.Trail.To(registered).Places.Any(own.Trail.Places.Contains);

    /// <summary>在原来的文件夹里找不到了，用户移到别处之后照那里的位置登记过。只有标识能证明的才算，还要看得出是从那里移过去的，不是另一个硬链接。</summary>
    internal async Task<string?> FindElsewhereAsync(SavedSource own, CancellationToken ct)
    {
        var (path, seen) = (own.Source.FullPath, own.Source.Sight?.FileKey);
        var identity = SeenFile.ReadIdentity(seen);
        if (!FileIdentity.IsProof(identity)) return null;
        foreach (var id in _discovery.FindSavedSince(own.Moment, path, identity, seen).Where(id => id != own.Source.Id))
            try
            {
                if (await FindPathAsync(id, ct) is not { } place) continue;
                var (sight, its) = (own.Source.Sight!, _discovery.FindSight(id));
                var isOne = its != null && sight.Trail.IsOne(its.Trail.To(place), now: null);
                if ((await _storage.ReadAsync(place, () => _storage.Identify(place) is var now && (isOne ? FileIdentity.IsSurelySame(identity, now) : IsCertainly(sight, its, seen, place, now)), ct)).Value) return place;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Debug(ex, "看不出是不是移到了别处: {Path}", path); }
        return null;
    }
}
