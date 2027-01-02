using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Source;
using Serilog;

namespace NineKgTools.Core.Services.Files;

public partial class FilesService
{
    /// <summary>
    /// 写进库里之后再看一眼。正要写的那一下改了名的，收到通知的时候库里还没有它，没有谁会来跟，新的名字会另外登记一条，所以自己跟过去，跟过去的那一下又改了名的接着跟。
    /// 写进去之前可能等了很久，用户在别的窗口里也许已经照新的名字填好了资料，或者移除过，别的任务也可能登记了它。同一个文件只留一条，留哪一条见 <see cref="SourceService.SettleAsync"/>。
    /// 正要入库的那一下原来的位置上换成了另一个的，也在这里找原来那一个，跟不过去的不能留在库里，见 <see cref="SavedSource.IsReplaced"/>。
    /// 新的名字可能正在核对、识别，要等它让出来，它又可能在等原来的名字，所以不能占着原来的名字调用。
    /// </summary>
    /// <returns>Path 是登记在哪个名字上。Instead 是写进去的那一条没有留下时，这次识别算是什么结果。</returns>
    internal async Task<(string Path, IdentificationOutcome? Instead)> SettleAsync(SavedSource own, CancellationToken ct)
    {
        if (!own.IsReplaced) return await SettleOnceAsync(own, ct);
        // 已经写进去了，这时取消也要退回去。没能退回的说清楚，不能再试一次：那时它已经在库里，会说成已入库
        try { return await SettleOnceAsync(own, CancellationToken.None); }
        catch (Exception ex) when (ex is not (MediaConflictException or OutOfMemoryException))
        {
            Log.Error(ex, "入库的时候这个位置上换成了另一个，没能退回去: {Path}", own.Source.FullPath);
            throw new MediaConflictException(DescribeUnsettled(own));
        }
    }

    /// <summary>退不回去的留在库里，说的却不是现在在那里的，不能说成入了库。</summary>
    private static string DescribeUnsettled(SavedSource own)
    {
        var why = own.IsUnread ? "读不了这里的内容，看不出是不是换成了别的" : "这个位置上换成了另一个";
        return own.Moved != null ? $"库里原来的那一部已经跟到了这个位置，可是这时候{why}，又没能放回去。请打开这部作品核对文件。"
            : $"已经入库了，可是入库的时候{why}，又没能退回待入库。请打开这部作品核对文件，不是它的就移除。";
    }

    private async Task<(string Path, IdentificationOutcome? Instead)> SettleOnceAsync(SavedSource own, CancellationToken ct)
    {
        var (first, hasMoved) = (own.Source.FullPath, false);
        for (var tries = 0; own.Source.Sight is { } sight && tries < 6; tries++)
        {
            own = _discovery.KeepDoubt(own, own.Source.FullPath);
            if (own.Replaced is { Whole: not null } doubted) sight = sight with { Look = sight.Look with { Whole = doubted.Whole } };
            // 监视、别的窗口可能已经把它对到了现在的名字上，也可能移除了，同时在识别它的另一个任务也可能留下了自己的
            if (await _sourceService.FindPathAsync(own.Source.Id, ct) is not { } place) return (own.Source.FullPath, GiveWay(SourceGone));
            if (place != own.Source.FullPath) (own, sight) = (own.MoveTo(place), sight with { Trail = sight.Trail.To(place) });
            hasMoved |= place != first;
            var isGone = !(own.IsUnread && _storage.IsStuck(place)) && await sight.Look.IsGoneAsync(place, _storage, ct); // 一直没有答复的不用再等一遍
            var (name, isTaken, isUnread) = isGone || own.IsReplaced || await IsReplacedAsync(place, sight, ct) ? await FindAsync(place, sight) : (place, false, false);
            if (isUnread && own.IsImported) name = null; // 只是多半是它，入了库的不能就这样跟过去
            // 库里原来的那一部，文件又回到了原来的位置上，放回去正好
            var isBack = own.Moved is { From.FullPath: var from } && SourceDiscovery.PathComparer.Equals(name, from);
            // 在别的名字、别的文件夹里移除或者丢弃过的不留，也不能退回成候选
            var isDismissed = (isTaken || name == null) && isGone && (own.CanWithdraw || own.CanWithdrawResult) && _discovery.FindDismissedElsewhere(name == null ? sight : sight with { Trail = sight.Trail.To(name) }, own.Source.Id, isGone) != null;
            if (own.IsReplaced && !isDismissed && (isTaken || name == null || isBack || await IsAnotherAsync()))
            {
                if (await TakeBackAsync() is not { } outcome) continue;
                return (place, outcome.Instead);
            }

            // 文件夹还是那一个的，换的是里面的，再看一遍：原来的可能放了回来，也可能只是那一下读不了内容。改了名跟过去的也要再比一遍
            async Task<bool> IsAnotherAsync() => own.Source.IsFolder && await IsItsOwnAsync(own, name, ct) != true;

            // 这期间别的窗口里才看出换过的，从头再看一遍：标识一样的单个文件可能在原处改写过，文件夹里面的也没有整个都比
            bool IsJustDoubted() => _discovery.KeepDoubt(own, place).Seen != own.Seen;

            if (isTaken || name == null)
            {
                // 现在的名字上登记的是另一个，过不去的，两条都留着。用户自己点的、本来就登记着的找不到了也留下，可能只是暂时移走了，换上了另一个的入库时会请他核对
                // 已经入了库的，之后又重新存过、换过的，是入了库以后的事。挪走了的照旧撤回，留下的是一条打不开的记录
                if (!isDismissed && (isTaken || own is not { IsDiscovery: true, IsNew: true, CanWithdraw: true } || own.Removal != null && !isGone)) return (place, null);
                var withdrawn = await _sourceService.WithdrawAsync(() => WithdrawAsync(own), ct);
                if (withdrawn == null) continue; // 刚刚又被对到了别处
                if (withdrawn == false) return (place, null);
                await ForgetAsync(own);
                return (place, isDismissed ? new IdentificationOutcome.Unavailable(SourceGone) : NotRegistered(place));
            }
            if (isGone && name == place) continue; // 又改了回来
            Task<Settlement> AlignAsync() => _sourceService.SettleAsync(own, name, isNewThere: hasMoved || name != first, () => WithdrawAsync(own), ct, isUnread);
            var settlement = name != place ? await _discovery.RunAsync(name, AlignAsync, ct) : await AlignAsync();
            if (settlement is Settlement.Yielded or Settlement.Dismissed) await ForgetAsync(own);
            switch (settlement)
            {
                case Settlement.Kept when own.IsReplaced && name != place: // 找到了它，那里另外登记的一条丢不得，过不去
                    if (await TakeBackAsync() is not { } outcome) continue;
                    return (place, outcome.Instead);
                case Settlement.Kept when IsJustDoubted(): continue;
                case Settlement.Kept: return (place, null);
                case Settlement.Yielded or Settlement.Dismissed: // 移除之后用户又自己入了库的，也在那里
                    var (known, _) = await _sourceService.ReadForIdentificationAsync(name, ct);
                    return (name, known.MediaBase is { } media ? new IdentificationOutcome.Existing(media.Id, media.Title, media.GetType().Name)
                        : settlement == Settlement.Dismissed ? new IdentificationOutcome.Unavailable(SourceGone) : GiveWay(ResultChanged));
                case Settlement.Changed: own = own with { MustStay = true, IsUsers = true }; break; // 用户刚刚改过
            }
        }
        // 几次都没有对上，它还在变
        return (own.Source.FullPath, !own.IsReplaced ? null : await TakeBackAsync() is { } last ? last.Instead : new IdentificationOutcome.Unavailable(DescribeUnsettled(own)));

        // 入库的说的不是现在在这里的。后台自己新发现的整个撤回，重新识别现在的这一个，别的退回成候选请用户核对。别的窗口改过的留着，请他核对。这时又变了的为空，再看一遍
        async Task<(bool, IdentificationOutcome? Instead)?> TakeBackAsync()
        {
            var isDiscovered = own is { IsDiscovery: true, IsNew: true } && (own.CanWithdraw || own.Moved != null);
            var (saved, isTaken) = (default(MediaSource), false);
            var isWithdrawn = await _sourceService.WithdrawAsync(async () =>
            {
                var isDone = own.Moved is { } moved ? await _mediaService.MoveBackAsync(moved, ct) : await _mediaService.WithdrawAsync(own.Removal!, keepsSource: !isDiscovered);
                if (isDone == true && !isDiscovered) isTaken = (saved = await _sourceService.ReturnToPendingAsync(own, isAutomatic: own.IsUsers ? null : own.IsDiscovery, ct)) == null;
                return isDone;
            }, ct);
            if (isWithdrawn != true) return isWithdrawn == null ? null : (true, new IdentificationOutcome.Unavailable(DescribeUnsettled(own)));
            await ForgetAsync(own);
            if (isTaken) return (true, new IdentificationOutcome.Unavailable("入库的时候，这个位置上换成了另一个，已经另外登记了，没有入库。库里原来的那一部还在原来的位置上。") { IsTakenBack = true });
            if (saved == null) return (true, new IdentificationOutcome.Renamed(own.Source.FullPath, new IdentificationOutcome.NoMatch(own.Source.FullPath)));
            own.Draft!.Return(saved, own.Seen);
            return (true, new IdentificationOutcome.Pending(own.Draft.Preview) { HasLeft = true, IsUnread = own.IsUnread });
        }

        // 先在登记的文件夹里找，挪走又挪了回来的在识别时的文件夹里，再看是不是照别处的位置登记过
        async Task<(string? Name, bool IsTaken, bool IsUnread)> FindAsync(string place, Sight sight)
        {
            foreach (var path in new[] { place, first }.DistinctBy(Path.GetDirectoryName))
                if (await FindNewNameAsync(path, own.Source.Id, sight, own.HasResult, ct, isReplaced: own.IsReplaced) is { Name: not null } found) return found;
            return (await _sourceService.FindElsewhereAsync(own, ct), false, false);
        }

        // 后台识别的没有留下，不算失败
        IdentificationOutcome GiveWay(string reason) => own.IsDiscovery ? new IdentificationOutcome.Skipped("识别期间它已经处理过了，保留现在的结果") : new IdentificationOutcome.Unavailable(reason);
    }

    /// <summary>
    /// 登记过的一条，照库里现在的样子。它已经不在了的，识别时没能看清的，说的是另一个文件的为空：原来的删掉了、又放进来一个只有大小写不一样的，或者请求之后这个位置上换成了另一个，用户把那一个登记在了它上面。
    /// </summary>
    /// <param name="found">刚才识别的结果，还没有存。是用户点的，就不能让给后台的，存好了再比。</param>
    internal async Task<SavedSource?> ReadKnownAsync(int id, IdentificationOutcome found, bool isDiscovery, long moment, CancellationToken ct)
    {
        if (found.Found?.Sight is not { } sight || await _sourceService.FindPathAsync(id, ct) is not { } path) return null;
        var (source, _) = await _sourceService.ReadForIdentificationAsync(path, ct);
        source.Sight = sight;
        var isUsers = HasUsersResult(source);
        var isAnother = FileIdentity.IsSurelyAnother(SeenFile.ReadIdentity(source.FileKey), SeenFile.ReadIdentity(sight.FileKey)) || _sourceService.IsAboutAnother(id, sight, moment);
        return source.Id == id && !isAnother
            ? new(source, Removal: null, isDiscovery, HasResult: source.Revision!.Pending != null, IsNew: false, MustStay: isUsers || !isDiscovery && found is IdentificationOutcome.Matched, moment) { IsUsers = isUsers } : null;
    }

    /// <summary>读到的时候就有结果，不是后台自动识别的候选。换掉了、撤回了，用户的就没有了。</summary>
    internal bool HasUsersResult(MediaSource read) => read.Revision is { MediaId: not null } || read.Revision?.Pending is { } pending && !_discovery.IsAutomatic(pending);

    /// <summary>用户在对话框里识别、保存之后也看一眼。多半马上就有结论。新的名字正在识别的要等它让出来，不能让用户等着，在后台接着做。</summary>
    private async Task SettleForUserAsync(SavedSource own)
    {
        var settling = Task.Run(async () =>
        {
            try
            {
                await using var scope = _serviceScopeFactory.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<FilesService>().SettleAsync(own, CancellationToken.None);
            }
            catch (Exception ex) { Log.Warning(ex, "保存之后没能核对它有没有改名，下次扫描时再对: {Path}", own.Source.FullPath); }
        });
        await Task.WhenAny(settling, Task.Delay(TimeSpan.FromSeconds(2)));
    }

    /// <summary>撤回这次识别刚写进去的，在写事务里调用。来源不能一起去掉的，只去掉候选、刚刚入库的那一部。别的窗口改过的为 false，不在原来的名字上了、移除了的为空，都没有动。</summary>
    private Task<bool?> WithdrawAsync(SavedSource own) => own.Removal is { } removal ? _mediaService.WithdrawAsync(removal, keepsSource: !own.CanWithdraw) : _sourceService.WithdrawAsync(own.Source, keepsSource: !own.CanWithdraw);

    /// <summary>撤回已经提交了。</summary>
    private async Task ForgetAsync(SavedSource own)
    {
        if (own.Removal is { } removal) await _mediaService.AfterWithdrawnAsync(removal.MediaId);
        if (own.Moved is { } moved) _discovery.ForgetSaved(moved.SourceId);
    }

    private bool IsListening(string path) => _monitorService.IsListening(Path.GetDirectoryName(path)!);

    private IdentificationOutcome NotRegistered(string path) => IsListening(path) ? new IdentificationOutcome.Skipped("识别期间它改了名或者移走了，没有按原来的名字登记")
        : new IdentificationOutcome.Unavailable("识别期间它改了名或者移走了，没有登记。还在这个文件夹里的话，请再扫描一次。");
}
