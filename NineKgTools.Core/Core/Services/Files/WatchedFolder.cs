using NineKgTools.Core.Services.Source;

namespace NineKgTools.Core.Services.Files;

/// <summary>放进来的一个文件或文件夹，等它写完之后识别。</summary>
/// <param name="Since">是什么时候发现的，见 <see cref="FilesService.IdentifyDiscoveredAsync"/>。扫描和核对改名找到的，从开始看磁盘之前算起。</param>
/// <param name="MayBeOld">可能早就在那里，见 <see cref="WatchedFolder.IsOld"/>。</param>
/// <param name="IsNoticed">收到了通知的，不是扫描、核对时找到的。</param>
/// <param name="Takes">补扫、核对改名找到的，开始看之前的 <see cref="WatchedFolder.Takes"/>。</param>
/// <param name="Failures">正要收下的时候读不到，重新来过几次了。</param>
internal sealed record Arrival(string Path, long Since, bool MayBeOld, bool IsNoticed = false, long? Takes = null, int Failures = 0);

/// <summary>
/// 监视的位置上实际的那一个文件夹。存储断开时露出来的挂载点是另一个，接回来的还是原来那一个，见 <see cref="FolderMonitor.IsSameFolder"/>。
/// 第一层里看过哪些、正在等哪些写完都归它，不跟着监听走：断开几秒又好了的接着等。
/// 换成了别的文件夹时，还没有结论的先记在这里，等它回来再看，那里同名的不是同一个。
/// </summary>
internal sealed class WatchedFolder(string path, StorageProbe storage)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Arrival> _left = new(SourceDiscovery.PathComparer);
    private HashSet<string>? _seen; // 还没有监听过时为空
    private readonly Dictionary<string, Holding> _taken = new(SourceDiscovery.PathComparer); // 看过的里面当作作品收下了的
    private readonly Dictionary<string, FileStabilityChecker.Taken> _lost = new(SourceDiscovery.PathComparer); // 收下之后还在看着，名字却没有了的，那时是什么样。可能是改了名，系统没有说全
    private (string Name, bool IsSeen, Holding? Taken)? _gone; // 上一条通知说没有了的，那之前是什么样，见 Note
    private long _takes; // 收下过几个
    private readonly Dictionary<string, long> _noticed = new(SourceDiscovery.PathComparer); // 上次通知说它来了是什么时候，见 SourceDiscovery.Tick
    private readonly Dictionary<string, long> _scanned = new(SourceDiscovery.PathComparer); // 上次收下它的那次扫描是什么时候开始的
    private readonly HashSet<string> _submitting = new(SourceDiscovery.PathComparer); // 写完了，正在提交的
    private readonly HashSet<string> _renamed = new(SourceDiscovery.PathComparer); // 通知说改成了这个名字，看过没有已经跟着改好了
    private readonly HashSet<string> _replaced = new(SourceDiscovery.PathComparer); // 一直看着的这一段里，通知说没有了、或者又来了一次的名字，是看着换的
    private bool _isBack; // 以前监听过，不是第一次看到里面有什么
    private readonly HashSet<string> _original = new(SourceDiscovery.PathComparer); // 第一次开始监听时就在里面、一直都在的，不是后来放进来的
    private HashSet<string>? _strangers; // 登记在这里、最近一次核对时却认不出来的来源，见 UnnoticedRenames.Result。还没有核对过时为空。之后只改了大小写的还是认不出来，所以不分大小写
    private readonly HashSet<string> _recognised = new(SourceDiscovery.PathComparer); // 和它们只有大小写不一样，自己认得出来的，见 UnnoticedRenames.Result
    private object? _checkedIn; // 那一次核对时，从什么时候起一直看着，见 Watch.Span

    /// <param name="Number">是第几个收下的。</param>
    /// <param name="As">那时是什么样。</param>
    /// <param name="IsWatched">还在接着看。</param>
    /// <param name="IsReleased">收下了，却没有提交，见 <see cref="Release"/>。</param>
    private readonly record struct Holding(long Number, FileStabilityChecker.Taken? As, bool IsWatched, bool IsReleased);

    public FileStabilityChecker StabilityChecker { get; } = new(storage);

    /// <summary>是哪个文件夹，见 <see cref="FileIdentity"/>。</summary>
    public string? Identity { get; private set; }

    /// <summary>监听过。一直没能监听的不知道里面有过什么。</summary>
    public bool IsKnown { get { lock (_gate) return _seen != null; } }

    /// <summary>第一层里看过的。</summary>
    public IReadOnlyCollection<string> Seen { get { lock (_gate) return _seen?.ToArray() ?? []; } }

    /// <summary>开始监听时里面有哪些是看过的。</summary>
    /// <param name="listed">里面有哪些，没有看过的也在内。</param>
    /// <param name="renamed">开始监听的那一下，通知说改成了这些名字。</param>
    public void Remember(string? identity, HashSet<string> seen, IEnumerable<string> listed, IEnumerable<string> renamed)
    {
        lock (_gate)
        {
            if (_seen == null) _original.UnionWith(listed);
            else _original.IntersectWith(listed);
            (Identity, _seen, _isBack, _gone) = (identity, seen, _seen != null, null);
            foreach (var back in _lost.Keys.Where(seen.Contains).ToArray()) _lost.Remove(back); // 又有了的不知道是哪一个
            foreach (var gone in _taken.Keys.Except(seen, SourceDiscovery.PathComparer).ToArray()) Lose(gone);
            _renamed.IntersectWith(seen);
            _renamed.UnionWith(renamed);
        }
    }

    /// <summary>
    /// 第一层里的这个文件夹早就在那里，不是后来放进来的。分不清的也算。
    /// 早就在那里又不像作品的，多半是按年份、社团整理的架子。后来放进来的一般就是一部作品，媒体文件都在下一层的（分成几张碟、几季）也要收。
    /// 当作作品收下过的不算：识别任务轮到它的时候存储可能正好断开，没有登记成，还要再收一次。
    /// </summary>
    public bool IsOld(string entry) { lock (_gate) return _seen == null || _seen.Contains(entry) && !_taken.ContainsKey(entry); }

    /// <summary>第一层里的这个看过了，之后没有收到过它不在了的通知。扫描先收下的不算，它可能还没有写完，等写完了监视自己还要再看一次。</summary>
    public bool IsSeen(string entry) { lock (_gate) return _seen?.Contains(entry) == true && FindTaken(entry) != FileStabilityChecker.Taken.Unseen; }

    /// <summary>上次监听时就在那里，之后也没有收到过它不在了的通知。</summary>
    public bool HasSeen(string entry) { lock (_gate) return _isBack && _seen!.Contains(entry); }

    /// <summary>上次监听时还没有，断开期间才放进来的。</summary>
    public bool HasAppeared(string entry) { lock (_gate) return _isBack && !_seen!.Contains(entry); }

    /// <summary>通知说它来了。通知不太准的系统上，一直在那里的也会再说一次，看不出换没换过，不算。</summary>
    /// <param name="moment">什么时候，见 <see cref="SourceDiscovery.Tick"/>。</param>
    public void Notice(string entry, long moment)
    {
        lock (_gate)
            if (!storage.HasLooseNotices || _seen?.Contains(entry) != true && !_noticed.ContainsKey(entry)) _noticed[entry] = moment;
    }

    /// <summary>上次通知说它来了是什么时候。没有收到过时为 0。</summary>
    public long FindNotice(string entry) { lock (_gate) return _noticed.GetValueOrDefault(entry); }

    /// <summary>上次收下它的那次扫描是什么时候开始的。没有扫描过时为 0。</summary>
    public long FindScan(string entry) { lock (_gate) return _scanned.GetValueOrDefault(entry); }

    /// <summary>写完了，准备提交。收到通知的和补扫找到的可能同时走到这一步，只要一边提交。</summary>
    /// <returns>已经有一边在提交了时为 false。</returns>
    public bool TrySubmit(string entry) { lock (_gate) return _submitting.Add(entry); }

    public void EndSubmit(string entry) { lock (_gate) _submitting.Remove(entry); }

    /// <summary>到现在为止收下过几个。</summary>
    public long Takes { get { lock (_gate) return _takes; } }

    /// <summary>在那之后监视自己收下的。补扫看的时候还没有，轮到提交时，收到通知的那一边可能已经提交了。扫描先收下的不算，见 <see cref="IsSeen"/>，收下了却没有提交的也不算。</summary>
    /// <param name="takes">那时的 <see cref="Takes"/>。</param>
    public bool IsTakenAfter(string entry, long takes) { lock (_gate) return _taken.GetValueOrDefault(entry) is { IsReleased: false } taken && taken.Number > takes && taken.As != FileStabilityChecker.Taken.Unseen; }

    /// <summary>还是那时收下的那一个，之后没有改过名、删掉过，也没有又收下过一次。</summary>
    /// <param name="taken">那时是什么样，见 <see cref="MarkSeen"/>。</param>
    public bool IsStillTaken(string entry, FileStabilityChecker.Taken taken) { lock (_gate) return ReferenceEquals(_taken.GetValueOrDefault(entry).As, taken); }

    /// <summary>上次收下时是什么样。没有收下过、那时没能看的为空，扫描先收下的是 <see cref="FileStabilityChecker.Taken.Unseen"/>。</summary>
    public FileStabilityChecker.Taken? FindTaken(string entry) { lock (_gate) return _taken.GetValueOrDefault(entry).As; }

    /// <summary>不用再看着了。</summary>
    public void EndLook(string entry, FileStabilityChecker.Taken taken)
    {
        lock (_gate)
            if (_taken.TryGetValue(entry, out var last) && ReferenceEquals(last.As, taken)) _taken[entry] = last with { IsWatched = false };
    }

    /// <summary>
    /// 要提交识别之前先收下。收到通知的和收下之后一直看着的，可能同时发现同一个变化，只要先来的那一边提交。
    /// </summary>
    /// <param name="now">现在是什么样。</param>
    /// <param name="last">一直看着的那一边，上次收下时是什么样，之后又收下过的不算。收到通知的不知道，和上次收下的一样就不算。</param>
    /// <returns>不用再提交时为 false。</returns>
    public bool TryTake(string entry, FileStabilityChecker.Taken now, FileStabilityChecker.Taken? last = null)
    {
        lock (_gate)
        {
            var then = _taken.GetValueOrDefault(entry);
            if (last != null ? !ReferenceEquals(then.As, last) : then.As == now && !then.IsReleased) return false;
            MarkSeen(entry, isTaken: true, now);
            return true;
        }
    }

    /// <summary>收下了，却没有提交：出了错，或者用户移除过。之后再通知的时候不能当作没有变过，再扫描的时候要重新等它写完。</summary>
    public void Release(string entry, FileStabilityChecker.Taken? taken)
    {
        lock (_gate)
            if (_taken.TryGetValue(entry, out var last) && ReferenceEquals(last.As, taken)) _taken[entry] = last with { IsWatched = false, IsReleased = true };
    }

    /// <summary>收下之后才发现已经没有这个名字了，不算收下过。</summary>
    public void Untake(string entry, FileStabilityChecker.Taken? taken)
    {
        lock (_gate)
            if (_taken.TryGetValue(entry, out var last) && ReferenceEquals(last.As, taken)) _taken.Remove(entry);
    }

    /// <summary>看过了。只记第一层的。</summary>
    /// <param name="isTaken">当作作品收下了。</param>
    /// <param name="taken">收下的时候是什么样。不知道时，以前收下时看到过的留着，还在接着写的要接着看。</param>
    public void MarkSeen(string entry, bool isTaken, FileStabilityChecker.Taken? taken = null)
    {
        if (!SourceDiscovery.PathComparer.Equals(Path.GetDirectoryName(entry), path)) return;
        lock (_gate)
        {
            if (_seen == null) return;
            _seen.Add(entry);
            if (!isTaken) return;
            var last = _taken.GetValueOrDefault(entry);
            _taken[entry] = new(++_takes, taken ?? last.As, taken != null || last.IsWatched, IsReleased: false);
            if (taken != null) _lost.Remove(entry); // 以前叫这个名字的是另一个。没有看到的说明不了，可能就是那一个改了名
        }
    }

    /// <summary>第一次开始监听时就在里面、一直都在的。</summary>
    public bool IsOriginal(string entry) { lock (_gate) return _original.Contains(entry); }

    /// <summary>开始监听的时候就在里面，可是还在往里写，和后来放进来的一样，写完了还要再看，见 <see cref="MarkScanned"/>。</summary>
    public void MarkWriting(IEnumerable<string> entries) { lock (_gate) _original.ExceptWith(entries); }

    /// <summary>扫描收下了。</summary>
    /// <param name="since">扫描是什么时候开始的。</param>
    /// <returns>后来放进来的，监视自己没有收下过（收下了却没有提交的也算），可能还没有写完，要由它等写完了再看的，是第几个收下的。别的为空。</returns>
    public long? MarkScanned(string entry, long since)
    {
        lock (_gate)
        {
            var isUnseen = !_original.Contains(entry) && (_taken.GetValueOrDefault(entry) is { IsReleased: true } or { As: null } || FindTaken(entry) == FileStabilityChecker.Taken.Unseen);
            MarkSeen(entry, isTaken: true, isUnseen ? FileStabilityChecker.Taken.Unseen : null);
            if (_seen?.Contains(entry) != true) return null;
            _scanned[entry] = since;
            return isUnseen ? _takes : null;
        }
    }

    /// <summary>名字没有了。收下之后还在看着的，留着那时是什么样，见 <see cref="TakeLost"/>。</summary>
    private void Lose(string gone)
    {
        if (_taken.Remove(gone, out var taken) && taken is { IsWatched: true, As: { } last }) _lost[gone] = last;
    }

    /// <summary>核对时发现记录从这里跟到了别处。收下之后还在看着的，取出那时是什么样，到新的名字上接着看。</summary>
    public FileStabilityChecker.Taken? TakeLost(string gone)
    {
        lock (_gate)
        {
            Lose(gone);
            return _lost.Remove(gone, out var taken) ? taken : null;
        }
    }

    /// <summary>
    /// 收到了通知。不在了的，再出现的是另一个。架子改了名还是那个架子。收下了的换了名字要再看一次：识别任务可能还在排队，没有登记过，记录跟不过去。
    /// NTFS 上只改大小写时，先说原来的名字没有了，紧接着再说改了名，没有了的就是改名的这一个。
    /// </summary>
    /// <returns>没有了的那一个收下时是什么样，不知道时为空。</returns>
    public FileStabilityChecker.Taken? Note(string? gone, string? arrived)
    {
        lock (_gate)
        {
            if (arrived != null && _gone is { } last && last.Name == gone && string.Equals(gone, arrived, StringComparison.OrdinalIgnoreCase))
            {
                if (last.IsSeen) _seen!.Add(gone);
                if (last.Taken is { } holding) _taken.TryAdd(gone, holding);
            }
            _gone = gone != null && arrived == null ? (gone, _seen?.Contains(gone) == true, _taken.TryGetValue(gone, out var held) ? held : null) : null;
            if (gone != null) _replaced.Add(gone);
            if (arrived != null && _seen?.Contains(arrived) == true) _replaced.Add(arrived);
            if (gone == null) return null;
            _noticed.Remove(gone);
            if (arrived == null) Lose(gone);
            var wasTaken = _taken.Remove(gone, out var taken);
            _original.Remove(gone);
            _renamed.Remove(gone);
            if (arrived != null)
            {
                _taken.Remove(arrived); // 原来叫这个名字的被盖掉了
                _original.Remove(arrived);
                _renamed.Add(arrived);
            }
            if (_seen != null) Follow(_seen, gone, wasTaken ? null : arrived);
            return taken.As;
        }
    }

    /// <summary>
    /// 核对时发现记录从这里跟到了别处，这里现在有的是后来放进来的，例如把旧版改名留着、放进来的新版，不是早就在那里的那一个。
    /// 通知说改成了这个名字的不用管，看过没有已经跟着改好了，现在的可能是刚改成这个名字的架子。
    /// </summary>
    public void Vacate(string entry)
    {
        lock (_gate)
        {
            if (_seen == null || _renamed.Contains(entry)) return;
            Follow(_seen, entry, renamed: null);
            _original.Remove(entry);
        }
    }

    /// <summary>别的电脑也会改这里，系统不会通知。网络盘上是这样，本机的磁盘上发现过一次没有通知的变化也算。</summary>
    public bool IsShared { get; set; }

    /// <summary>第一层的内容按收到的通知更新。</summary>
    /// <param name="renamed">改成了这个名字。原来叫这个名字的（被盖掉的空文件夹）已经没有了。</param>
    public static void Follow(HashSet<string> entries, string gone, string? renamed)
    {
        var isKnown = entries.Remove(gone);
        if (renamed == null) return;
        if (isKnown) entries.Add(renamed);
        else entries.Remove(renamed);
    }

    /// <summary>
    /// 最近一次核对时，这里的就是登记的那一个，或者是之后才登记的。监视的位置上可能是另一个文件夹（存储断开时露出来的挂载点），里面同名的是别的东西：
    /// 给它改名的通知是真的，说的却不是这条记录。升级之前入库的没有记过是哪些文件，核对时多半还说不清，也当作不是。
    /// </summary>
    public bool Recognises(string source) { lock (_gate) return _strangers != null && (!_strangers.Contains(source) || _recognised.Contains(source)); }

    /// <summary>还要看哪些认不认得出来：上次认不出来的。一直看着的这一段里已经认出来了的不用再看，网络盘上的可能要把里面的都列一遍才知道。</summary>
    /// <returns>都不用看时为空。</returns>
    public Func<string, bool>? GetDoubts(Watch? watch)
    {
        lock (_gate)
            return _strangers == null || watch == null || watch.Span != _checkedIn ? _ => true : _strangers.Count == 0 ? null : _strangers.ToHashSet(StringComparer.OrdinalIgnoreCase).Contains;
    }

    /// <summary>
    /// 核对过登记过的来源了。一直看着的这一段里以前认得出来的，之后改过标签、换过内容也还是它：要是换成了别的文件夹，这一段就断了。
    /// </summary>
    /// <param name="found">没能核对时为空，都当作认不出来。没有看的照上次的。</param>
    /// <param name="watch">现在的这一次监听。</param>
    public void Recognise(UnnoticedRenames.Result? found, Watch? watch)
    {
        lock (_gate)
        {
            var before = _strangers;
            if (watch == null || watch.Span != _checkedIn || before == null)
            {
                _strangers = found?.Strangers.Concat(found.Skipped.Where(source => before?.Contains(source) != false)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                _replaced.Clear();
                _recognised.Clear();
            }
            else if (found != null)
            {
                var replaced = found.Replaced.Except(_replaced, SourceDiscovery.PathComparer).ToArray(); // 没有通知的时候换的，不是看着改标签的软件换上来的
                before.IntersectWith([.. found.Strangers, .. found.Skipped]);
                before.UnionWith(replaced);
                _recognised.ExceptWith(replaced);
            }
            _recognised.UnionWith(found?.Recognised ?? []);
            _checkedIn = watch?.Span;
        }
    }

    /// <summary>还没有结论，等它回来再看。</summary>
    public void Leave(Arrival arrival) { lock (_gate) _left[arrival.Path] = arrival; }

    /// <summary>上次离开时还没有结论的。</summary>
    public Arrival[] TakeLeft()
    {
        lock (_gate)
        {
            var left = _left.Values.ToArray();
            _left.Clear();
            return left;
        }
    }
}
