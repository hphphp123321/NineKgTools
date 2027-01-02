using System.Diagnostics;
using System.Threading.Channels;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Tasks;
using Serilog;

namespace NineKgTools.Core.Services.Files;

/// <summary>一个目录从启动到停止的完整生命周期。重连只替换系统监听器，保留任务编号、计数和正在处理的路径。</summary>
/// <param name="isNew">刚加进监视列表，里面的都还没有看过。</param>
internal sealed class FolderMonitor(string folderPath, string taskId, IdentificationOptions? options, StorageProbe storage, SourceDiscovery discovery, bool isNew)
{
    public string FolderPath { get; } = folderPath;
    public string TaskId { get; } = taskId;
    public IdentificationOptions? Options { get; } = options;
    private readonly CancellationTokenSource _cts = new();
    public CancellationToken Token => _cts.Token;
    private readonly DateTime _startTime = DateTime.UtcNow;
    private readonly SemaphoreSlim _scan = new(1, 1);
    private const int Movers = 8;
    private readonly SemaphoreSlim _moves = new(Movers, Movers); // 改记录的路径时占一个名额，把记录整个对一遍时占满
    private bool _isHeld; // 占满了，由占着 _scan 的一方管
    private volatile Watch? _watch; // 现在的这一次监听，第一次开始之前为空
    private readonly List<WatchedFolder> _folders = [new(folderPath, storage)]; // 监听过的几个文件夹，最近的在前面。还没有监听过时不知道是哪个
    private const int MaxFolders = 4;
    private static readonly TimeSpan MaxRest = TimeSpan.FromMinutes(10);
    private readonly List<Changes> _changes = []; // 通知里提到过、还没有核对完的名字，只有通知不太准的系统上才有

    /// <summary>同时看几个早就在那里的，见 <see cref="MonitorService"/>。</summary>
    public SemaphoreSlim Looks { get; } = new(8);

    private volatile bool _recovering = true; // 第一次开始监听之前也算
    private volatile bool _hasContent; // 监听以来里面有过东西
    private volatile string? _problem;
    private readonly List<Renaming> _renamings = []; // 按收到通知的先后，还没有处理完的
    private HashSet<int> _unseen = []; // 上次没识别成，扫描时又看不到的来源
    private int _processedCount, _failedCount;
    private long _lastActivity;

    public int ProcessedCount => Volatile.Read(ref _processedCount);
    public int FailedCount => Volatile.Read(ref _failedCount);
    public void RecordFailure() => Interlocked.Increment(ref _failedCount);
    public void RecordActivity() => Interlocked.Exchange(ref _lastActivity, DateTime.UtcNow.Ticks);

    public void RecordSubmission()
    {
        Interlocked.Increment(ref _processedCount);
        RecordActivity();
    }

    public FolderMonitorStatus Status
    {
        get
        {
            var ticks = Interlocked.Read(ref _lastActivity);
            return new(TaskId, FolderPath, _startTime, ProcessedCount, FailedCount,
                ticks == 0 ? null : new DateTime(ticks, DateTimeKind.Utc), _recovering || _watch?.IsOver == true) { Problem = _problem };
        }
    }

    /// <summary>
    /// 一直在监听，而且还是开始监听时的那个文件夹。这时里面空了就是真的空了，不是存储没有接上。
    /// 开始监听时就是空的不算，那可能只是一个空的挂载点。要访问磁盘，通过 <see cref="StorageProbe"/> 调用。
    /// </summary>
    public bool IsIntact => _hasContent && !Status.IsRecovering && _watch is { } watch && watch.Root != default && watch.IsAtPlace();

    /// <summary>现在的这一次监听。第一次开始之前为空，断开之后、重新监听之前是断开了的那一次。</summary>
    public Watch? Current => _watch;

    /// <summary>扫描时看不到的来源，之后看得到了要再试一次。每次扫描重新记。</summary>
    public HashSet<int> Unseen
    {
        get { lock (_gate) return [.. _unseen]; }
        set { lock (_gate) _unseen = value; }
    }

    /// <summary>已经提交了，或者已经有别的任务在处理。</summary>
    public void MarkRetried(int source) { lock (_gate) _unseen.Remove(source); }

    /// <summary>监听着的文件夹移走过，那里可能换成了另一个，编号却一样，见 <see cref="HeldFolder"/>。之后编号说明不了那里的是哪一个，也说明不了里面的来源登记时是不是放在这个文件夹里。</summary>
    public bool HasMoved { get; private set; }

    /// <summary>现在监听着的，或者断开之前监听的是哪个文件夹。</summary>
    public WatchedFolder Place { get { lock (_gate) return _folders[0]; } }

    /// <summary>
    /// 换成新的一次监听，先认出是哪个文件夹。和它上次列出来的比较，断开期间放进来的就是没有看过的。断开时监听的可能是空着的挂载点，所以要往前找。以前没有监听过的分不出来。
    /// </summary>
    /// <param name="identity">见 <see cref="FileIdentity"/>。</param>
    /// <param name="entries">第一层里现在有的。</param>
    /// <param name="isContinued">上一次监听的就是这个文件夹，中间没有换过。</param>
    /// <param name="isSame">刚才一直看着，知道还是那个文件夹，不用认。没有标识、里面又换了大半的，认不出来。</param>
    /// <returns>在这之前收到的通知，按先后，现在可以处理了。</returns>
    private Notice[] Begin(Watch watch, string? identity, HashSet<string> entries, bool isContinued, bool isSame)
    {
        lock (_gate)
        {
            // 标识说明就是它的最好，其次看哪一个里面现在还在的最多。移走过之后，标识一样的还要看里面有什么。看得出它在别处的，那里现在的一定不是它
            HasMoved |= _watch is { IsMoved: true };
            var replaced = _watch is { IsReplaced: true } last ? last.Place : null;
            var known = _folders.Where(folder => folder.IsKnown).ToArray();
            var place = isSame ? _folders[0] : known.Where(folder => IsSameFolder(folder == replaced ? null : folder.Identity, folder.Seen, identity, entries, isProof: !HasMoved))
                .MaxBy(folder => (FileIdentity.IsSame(folder.Identity, identity), folder.Seen.Count(entries.Contains)));
            var isUnsure = !isSame && place is { Seen.Count: 0 } && !FileIdentity.IsSame(place.Identity, identity); // 空着的和什么都对得上，说明不了是哪一个
            var early = watch.Early.Select(notice => (notice.Gone, notice.Arrived, Taken: place?.Note(notice.Gone, notice.Arrived))).ToArray(); // 收到时还不知道是哪个文件夹
            foreach (var (gone, arrived, _) in early.Where(notice => notice.Gone != null)) // 可能是先列出来的，也可能已经是改了之后的
            {
                entries.Remove(gone!);
                if (arrived != null) entries.Add(arrived);
            }
            var before = place != null && !isUnsure ? place.Seen
                : isUnsure && known.Any(folder => folder.Seen.Count > 0) ? known.SelectMany(folder => folder.Seen) // 不知道是哪一个时，以前在哪里看过的都不算新的
                : isNew && known.All(folder => folder.Seen.Count == 0) ? [] : entries; // 以前没有看过里面有什么，分不出来
            place ??= known.Length == 0 ? _folders[0] : new WatchedFolder(FolderPath, storage);
            place.Remember(identity, before.Where(entries.Contains).ToHashSet(SourceDiscovery.PathComparer), entries, early.Where(notice => notice.Gone != null).Select(notice => notice.Arrived).OfType<string>());
            place.IsShared |= watch.IsShared || isSame && !storage.HasLooseNotices; // 通知不太准的系统上，多半只是本机的通知没有说全
            _folders.Remove(place);
            _folders.Insert(0, place);
            if (_folders.Count > MaxFolders) _folders.RemoveAt(MaxFolders);
            watch.Begin(place, isContinued && _watch!.Place == place ? _watch : null);
            _watch = watch;
            return early.Select(notice => Tell(notice.Gone, notice.Arrived, notice.Taken, watch, place)).ToArray();
        }
    }

    /// <summary>那里现在还是这个文件夹，监听正在重新开始也算。一直没能监听的（系统的监听数量用完了）分不清，就当没有换过。</summary>
    public async Task<bool> IsAtAsync(WatchedFolder place, CancellationToken ct)
    {
        if (_watch is not { } watch) return Place == place;
        try { return watch.Place == place && (await storage.ReadAsync(FolderPath, watch.IsStillThere, ct, patient: true)).Value; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>那里换成了别的文件夹，还没有结论的先记着，见 <see cref="WatchedFolder.Leave"/>。</summary>
    /// <returns>又接上了时为 false，接着处理。</returns>
    public bool TryLeave(WatchedFolder place, Arrival arrival)
    {
        lock (_gate)
        {
            if (_folders[0] == place && _watch?.IsOver != true) return false;
            place.Leave(arrival);
            return true;
        }
    }

    /// <summary>
    /// 标识说不清时（NFS 不提供，往 Samba 的文件夹里放东西会变），上次有的大部分还在就是同一个。个别重名的不算，没有接上存储的挂载点里可能也放着东西。
    /// 说得清不是同一个的，也可能是把整个库拷到了新硬盘上，现在的大部分还得是上次就有的。
    /// </summary>
    /// <param name="isProof">标识一样就是同一个。不然当作说不清，见 <see cref="HasMoved"/>。</param>
    internal static bool IsSameFolder(string? before, IReadOnlyCollection<string> seen, string? now, IReadOnlySet<string> entries, bool isProof = true)
    {
        if (isProof && FileIdentity.IsSame(before, now)) return true;
        var kept = seen.Count(entries.Contains);
        return (kept * 2 > seen.Count || seen.Count == 0) && (FileIdentity.IsUnclear(before, now) || kept * 2 > entries.Count);
    }

    /// <summary>现在这个文件夹里还没有处理完的改名。换成别的文件夹之前收到的还在等它回来，和现在这里同名的没有关系，不在里面。</summary>
    public Renaming[] Renamings { get { lock (_gate) return _renamings.Where(r => IsHere(r, _folders[0])).ToArray(); } }

    /// <summary>改的是这个文件夹里的。</summary>
    private static bool IsHere(Renaming renaming, WatchedFolder place) => renaming.Watch?.Place is not { } other || other == place;

    public void Forget(Renaming renaming) { lock (_gate) _renamings.Remove(renaming); }

    private readonly List<Renaming> _doubts = []; // 见 Doubts
    private bool _isWaiting; // 有一边在等它们读得到

    /// <summary>
    /// 没有在监听的时候多半改了名，核对的时候新的名字上却读不了内容（别的程序正占着），看不出是不是它。和收到了通知、还没有结论的改名一样，有结论之前不能在那里另外登记，不然原来的记录就再也跟不过去了。
    /// 是不是它由再核对一遍的说了算，见 <see cref="UnnoticedRenames"/>，没有通知可以相信，所以不在 <see cref="Renamings"/> 里。
    /// </summary>
    public Renaming[] Doubts { get { lock (_gate) return [.. _doubts.Where(r => IsHere(r, _folders[0]))]; } }

    /// <summary>又核对过一遍。</summary>
    /// <param name="unread">还看不出来的，见 <see cref="UnnoticedRenames.Result.Unread"/>。</param>
    /// <param name="isSkipped">有别的改名还没有处理完，这一遍没有看这里。到了这里的不知道是不是它，接着等。</param>
    /// <returns>Settled 是以前看不出来、现在有了结论的。MustWait 为 true 时，要由调用的一方去等剩下的，见 <see cref="AreDoubtsSettled"/>。</returns>
    public (Renaming[] Settled, bool MustWait) Doubt(IReadOnlyDictionary<string, string> unread, Func<string, bool> isSkipped)
    {
        lock (_gate)
        {
            var settled = _doubts.Where(doubt => unread.GetValueOrDefault(doubt.OldPath) != doubt.Path && !isSkipped(doubt.OldPath) && !isSkipped(doubt.Path)).ToArray();
            _doubts.RemoveAll(settled.Contains);
            foreach (var (from, to) in unread.Where(pair => _doubts.TrueForAll(doubt => doubt.OldPath != pair.Key))) _doubts.Add(new Renaming(from, to) { Watch = _watch });
            var mustWait = !_isWaiting && _doubts.Count > 0;
            _isWaiting |= mustWait;
            return ([.. settled.Where(doubt => IsHere(doubt, _folders[0]))], mustWait);
        }
    }

    /// <summary>都有了结论，不用再等。之后又有了的，要重新开始等。</summary>
    public bool AreDoubtsSettled()
    {
        lock (_gate) return !(_isWaiting = _doubts.Count > 0);
    }

    private static TaskCompletionSource<Exception> NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <param name="align">第一次开始监听时，把登记过的来源对到现在的位置上。</param>
    /// <param name="reconcile">重新监听之后的补扫，里面也要先对一遍。参数是没有断开过，只是里面有变化没有通知。</param>
    /// <param name="check">通知里提到过这些名字，安静下来之后再核对一次。只有通知不太准的系统上才有。</param>
    /// <param name="isReady">文件夹现在读得到。读不到时先登记，等它恢复后再监听和补扫。</param>
    /// <returns>已经在监听，或者现在还不能监听、转为等它恢复时完成。</returns>
    public async Task StartAsync(Func<string, WatchedFolder, Task> created, Func<string, Task> deleted, Func<Renaming, Task> renamed,
        Func<Task> align, Func<bool, Task> reconcile, Func<IReadOnlySet<string>, Task> check, bool isReady)
    {
        // 每次订阅独占一个信号。旧监听器迟到的事件不能影响新监听器。
        Subscription Subscribe(TaskCompletionSource<Exception> fault)
        {
            var held = storage.Hold(FolderPath); // 比监听先打开，最后再核对一次，才知道听着的、开着的是同一个
            var (watch, watcher) = Open();
            if (held != null) _ = fault.Task.ContinueWith(_ => ReleaseIfGoneAsync(watch), TaskScheduler.Default);
            // gone 是没有了的名字，arrived 是出现的名字，两个都有就是改名
            void Dispatch(string? gone, string? arrived, List<Task>? finishing = null)
            {
                Log.Debug("系统通知：没有了 {Gone}，出现了 {Arrived}", gone, arrived);
                watch.Note(gone, arrived);
                if (watch.IsOver) return;
                Notice notice;
                lock (_gate)
                {
                    if (watch.Place is not { } place)
                    {
                        watch.Early.Add((gone, arrived));
                        return;
                    }
                    notice = Tell(gone, arrived, place.Note(gone, arrived), watch, place);
                }
                Handle(notice, finishing);
            }
            void Handle(Notice notice, List<Task>? finishing)
            {
                _hasContent = true;
                if (!TryTrack(() => HandleAsync(notice)) && notice.Renaming != null) finishing?.Add(HandleAsync(notice)); // 正在停止，由 SortAsync 等它做完
                if (storage.HasLooseNotices) CheckWhenQuiet(notice.Gone, notice.Arrived, check);
            }
            async Task HandleAsync(Notice notice)
            {
                var (gone, arrived, place, earlier, renaming) = notice;
                if (earlier.Length > 0) await Task.WhenAll(earlier).WaitAsync(renaming != null ? CancellationToken.None : Token); // 停止时，收到了通知的改名都要做完
                await (renaming != null ? renamed(renaming) : arrived != null ? created(arrived, place) : deleted(gone!));
            }
            // 通知不太准的系统上，收到的要看一眼磁盘才知道说的是什么，先按先后排着，见 SortAsync
            var received = storage.HasLooseNotices ? Channel.CreateUnbounded<(string? Gone, string? Arrived)>() : null;
            void Receive(string? gone, string? arrived)
            {
                if (received == null)
                {
                    Dispatch(gone, arrived);
                    return;
                }
                lock (_gate)
                {
                    // 还没有列完第一层，不知道是哪个文件夹的，只是先攒着，见 Watch.Early。只说来了的可能是改了大小写，等知道了再去看
                    if (watch.Place == null && gone != null) Dispatch(gone, arrived);
                    else Log.Debug("收到通知，{Result}：没有了 {Gone}，出现了 {Arrived}", received.Writer.TryWrite((gone, arrived)) ? "先排着" : "这一次监听已经结束，不处理", gone, arrived);
                }
            }
            watcher.Created += (_, e) => Receive(null, e.FullPath);
            watcher.Deleted += (_, e) => Receive(e.FullPath, null);
            // 改名作为一个事件处理，库记录才能跟随到新路径。拆成删除加新增会把原记录留在失效路径上。
            watcher.Renamed += (_, e) =>
            {
                // Windows 把一次改名拆成两条通知，落在两个缓冲区时会收到缺少新名字或旧名字的事件，
                // 缺的那一侧路径就是监控目录本身。这种事件只能按单独的缺失或新增处理。
                var hasOld = !string.IsNullOrEmpty(e.OldName);
                var hasNew = !string.IsNullOrEmpty(e.Name);
                // macOS 上从外面移进来盖住一个同名的，说的是它自己改成了自己。移进来之后又接着写的也可能这样说，所以不是改名，也不能说明原来的没有了，看过才知道。逐字一样才算，只改了大小写的是改名
                if (e.OldFullPath == e.FullPath) hasOld = false;
                if (hasOld || hasNew) Receive(hasOld ? e.OldFullPath : null, hasNew ? e.FullPath : null);
            };
            watcher.Error += (_, e) => fault.TrySetResult(e.GetException());
            if (received != null)
            {
                _ = fault.Task.ContinueWith(_ => received.Writer.TryComplete(), TaskScheduler.Default);
                _ = TrackAsync(() => SortAsync(watch, received.Reader, Dispatch));
            }
            try
            {
                watcher.EnableRaisingEvents = true;
                var (startedAt, modified) = (DateTime.UtcNow, FileStamp.ReadTime(new DirectoryInfo(FolderPath)));
                var entries = storage.List(FolderPath).ToHashSet(SourceDiscovery.PathComparer);
                watch.Expect(modified, entries, startedAt);
                var identity = storage.Identify(FolderPath);
                // 存储可能恰好在这几步之间接上，列出来的和标识不是同一个文件夹的
                if (!watch.Check()) throw new IOException("监控目录刚刚换成了另一个");
                return new(watcher, watch, identity, entries, IsSame: _watch is { } last && last.Root == watch.Root && last.IsAtPlace(), notice => Handle(notice, null));
            }
            catch
            {
                watcher.Dispose();
                watch.Release();
                throw;
            }

            (Watch, FileSystemWatcher) Open()
            {
                try
                {
                    var root = storage.ReadRoot(FolderPath) ?? throw new DirectoryNotFoundException($"找不到这个文件夹: {FolderPath}");
                    return (new(FolderPath, root, fault, storage, held) { IsShared = storage.IsShared(FolderPath), IsRemote = storage.IsRemote(FolderPath) }, storage.Watch(FolderPath));
                }
                catch
                {
                    held?.Dispose();
                    throw;
                }
            }
        }

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await Task.WhenAny(started.Task, TrackAsync(() => Task.Run(() => WatchAsync(Subscribe, align, reconcile, isReady, started))));
    }

    /// <summary>
    /// 通知不太准的系统上，要看一眼磁盘才知道收到的说的是什么：监听着的还是不是那个文件夹，只有大小写不一样的两个新增是不是改了名。
    /// 断开的网络盘可能一直没有答复，在系统的回调里看的话，后面的通知就都堵住了。所以先按先后排着，攒着的一起看一次再处理。
    /// 没有答复的，这一次监听到此为止，和断开了一样：恢复之后重新监听，登记过的、放进来的都整个再对一遍。排着的不再处理，那时可能已经换成了另一个文件夹。
    /// 停止监视、退出程序时，排着的改名要做完：等下次启动再对的话，升级之前入库的、换过内容的就认不出来了。
    /// </summary>
    /// <param name="dispatch">处理一条。正在停止时，还要做完的加到后面的列表里。</param>
    private async Task SortAsync(Watch watch, ChannelReader<(string? Gone, string? Arrived)> received, Action<string?, string?, List<Task>> dispatch)
    {
        var (notices, finishing) = (new List<(string? Gone, string? Arrived)>(), new List<Task>());
        try
        {
            await watch.Begun.WaitAsync(Token);
            while (await received.WaitToReadAsync(Token))
            {
                Take();
                HashSet<string>? entries = null; // 第一层实际有哪些，要看写法时才列
                var (answered, isHere) = watch.HasTwins(notices.Select(notice => notice.Arrived).OfType<string>())
                    ? await storage.ListAsync(FolderPath, Look, Token) : await storage.ReadAsync(FolderPath, watch.Check, Token, patient: true);
                if (!answered) watch.Fault.TrySetResult(new IOException("监控目录所在的存储没有答复"));
                // FSEvents 按路径投递。根目录被快速替换时，旧订阅可能先收到新卷的文件事件，早于后台轮询。此时只能重新订阅并补扫，不能把原有来源当成新增或改名
                if (!answered || !isHere) return;
                foreach (var (gone, arrived) in notices)
                {
                    // macOS 上只改了大小写时，两种写法都找得到，说成了两个新增。实际是哪一种，就是改成了哪一种
                    var twin = gone == null && entries != null ? watch.FindTwin(arrived!) : null;
                    if (twin == null) dispatch(gone, arrived, finishing);
                    else if (entries!.Contains(arrived!)) dispatch(entries.Contains(twin) ? null : twin, arrived, finishing);
                }
                notices.Clear();

                bool Look()
                {
                    if (!watch.Check()) return false;
                    entries = storage.List(FolderPath).ToHashSet(StringComparer.Ordinal);
                    return watch.Check();
                }
            }
        }
        catch (OperationCanceledException) when (Token.IsCancellationRequested)
        {
            Take();
            var renamed = notices.Where(notice => notice is { Gone: not null, Arrived: not null }).ToArray();
            if (renamed.Length > 0 && await storage.ReadAsync(FolderPath, watch.Check, CancellationToken.None, patient: true) is (true, true))
                foreach (var (gone, arrived) in renamed) dispatch(gone, arrived, finishing);
        }
        catch (Exception ex) { watch.Fault.TrySetResult(ex); } // 不管是什么原因都重新来过，不能就此不再处理后面的
        await Task.WhenAll(finishing);

        void Take() { while (received.TryRead(out var notice)) notices.Add(notice); }
    }

    /// <param name="Gone">这个名字没有了。</param>
    /// <param name="Arrived">这个名字出现了。两个都有就是改名。</param>
    /// <param name="Place">说的是哪个文件夹里的。</param>
    /// <param name="Earlier">
    /// 和同一个名字有关、还没有结论的改名，要等它们有了结论再处理这一条：几个文件夹接连换名字时，先后颠倒的话记录会跟到别的文件夹上。
    /// </param>
    /// <param name="Renaming">这一条自己是改名时才有。</param>
    private sealed record Notice(string? Gone, string? Arrived, WatchedFolder Place, Task[] Earlier, Renaming? Renaming);

    /// <summary>把一条通知告诉同一个文件夹里还没有处理完的改名。在锁里按先后调用。</summary>
    /// <param name="taken">改名的那一个收下时是什么样，见 <see cref="WatchedFolder.Note"/>。</param>
    private Notice Tell(string? gone, string? arrived, FileStabilityChecker.Taken? taken, Watch watch, WatchedFolder place)
    {
        var related = _renamings.Where(r => IsHere(r, place)).ToArray();
        var earlier = related.Where(r => r.IsOpen && (r.Concerns(gone) || r.Concerns(arrived))).Select(r => (Task)r.Conclusion).ToArray();
        foreach (var other in related.Concat(_doubts.Where(doubt => IsHere(doubt, place)))) other.Note(gone, arrived);
        if (gone == null || arrived == null) return new(gone, arrived, place, earlier, null);
        var renaming = new Renaming(gone, arrived) { Watch = watch, Taken = taken, Moment = discovery.Tick(), QuietAt = watch.QuietAt };
        _renamings.Add(renaming);
        if (watch.IsOver) renaming.Miss();
        return new(gone, arrived, place, earlier, renaming);
    }

    /// <summary>攒在一起核对的几条通知。</summary>
    private sealed class Changes
    {
        public HashSet<string> Names { get; } = new(SourceDiscovery.PathComparer);
        public long FirstAt { get; } = Stopwatch.GetTimestamp();
        public long LastAt { get; set; }
        public bool IsClosed { get; set; }
        public TaskCompletionSource Checked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>
    /// 改名的通知可能不全，看不出谁变成了谁，见 <see cref="StorageProbe.HasLooseNotices"/>。安静三秒之后再核对一次，一直有变化时也最多等五秒：
    /// 新的名字七秒多就会当作新放进来的提交，那时记录还没有跟过来的话，就登记成另一条了。
    /// </summary>
    private void CheckWhenQuiet(string? gone, string? arrived, Func<IReadOnlySet<string>, Task> check)
    {
        Changes? started = null;
        lock (_gate)
        {
            if (_changes.LastOrDefault() is not { IsClosed: false } changes) _changes.Add(started = changes = new Changes());
            foreach (var name in new[] { gone, arrived }.OfType<string>()) changes.Names.Add(name);
            changes.LastAt = Stopwatch.GetTimestamp();
        }
        if (started != null && !TryTrack(() => CheckAsync(started))) lock (_gate) _changes.Remove(started);

        async Task CheckAsync(Changes changes)
        {
            try
            {
                while (true)
                {
                    TimeSpan left;
                    lock (_gate)
                    {
                        var (quiet, all) = (TimeSpan.FromSeconds(3) - Stopwatch.GetElapsedTime(changes.LastAt), TimeSpan.FromSeconds(5) - Stopwatch.GetElapsedTime(changes.FirstAt));
                        left = quiet < all ? quiet : all;
                        if (left <= TimeSpan.Zero) changes.IsClosed = true;
                    }
                    if (changes.IsClosed) break;
                    await Task.Delay(left, Token);
                }
                if (!Status.IsRecovering) await check(changes.Names); // 正在恢复的，补扫时会整个对一遍
            }
            finally
            {
                lock (_gate) _changes.Remove(changes);
                changes.Checked.TrySetResult();
            }
        }
    }

    /// <summary>到现在为止提到过的名字都核对完了。</summary>
    public Task WhenCheckedAsync()
    {
        lock (_gate) return Task.WhenAll(_changes.Select(changes => changes.Checked.Task));
    }

    /// <summary>它，或者放着它的第一层的文件夹，看过了。没有看过的可能刚刚才出现，通知还在路上。</summary>
    public bool IsSeen(string path) => Place.IsSeen(Path.Combine(FolderPath, Path.GetRelativePath(FolderPath, path).Split(Path.DirectorySeparatorChar)[0]));

    /// <summary>它，或者放着它的第一层的文件夹，通知里提到过、还没有核对的，同时还提到过哪些别的名字。收到了完整的改名通知、知道改成了什么的不算。没有提到过它的为空。</summary>
    public IReadOnlySet<string> FindMentionedWith(string path)
    {
        lock (_gate)
        {
            var names = _changes.SelectMany(changes => changes.Names).ToHashSet(SourceDiscovery.PathComparer);
            if (names.RemoveWhere(name => SourcePresence.MayBeInside(name, path)) == 0) names.Clear(); // 用户给的写法可能和通知里的不一样
            names.ExceptWith(Renamings.Select(renaming => renaming.OldPath));
            return names;
        }
    }

    /// <summary>见 <see cref="Watch.HasUnnoticedChange"/>。</summary>
    private sealed class UnnoticedChange() : IOException("里面有变化，系统却没有通知");

    /// <param name="Identity">是哪个文件夹。</param>
    /// <param name="Entries">第一层的内容。</param>
    /// <param name="IsSame">和上一次监听的是同一个文件夹。系统说不出是哪一个的，两次都说不出来也算。</param>
    /// <param name="Handle">处理一条通知。</param>
    private sealed record Subscription(FileSystemWatcher Watcher, Watch Watch, string? Identity, HashSet<string> Entries, bool IsSame, Action<Notice> Handle) : IDisposable
    {
        public void Dispose()
        {
            Watcher.Dispose();
            Watch.Release();
        }
    }

    /// <summary>
    /// 开始监听。它要访问文件夹，断开的网络盘可能一直不返回，所以有时限。超时或者停止监控之后才返回的监听器没有人要了，马上释放。
    /// </summary>
    /// <returns>现在不能监听时为空。</returns>
    /// <param name="isUnnoticed">没有断开过，只是里面有变化没有通知，见 <see cref="UnnoticedChange"/>。</param>
    private async Task<FileSystemWatcher?> TrySubscribeAsync(Func<TaskCompletionSource<Exception>, Subscription> subscribe, bool isUnnoticed, CancellationToken ct)
    {
        var (gate, fault) = (new Lock(), NewSignal());
        Subscription? found = null;
        var waiting = true;
        try
        {
            var (answered, _) = await storage.ReadAsync(FolderPath, () =>
            {
                var created = subscribe(fault);
                lock (gate)
                {
                    if (waiting) found = created;
                    else created.Dispose(); // 没有人要了
                }
                return true;
            }, ct, patient: true);
            if (!answered) _problem = "它所在的存储没有答复";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 拔掉的硬盘每次重试都是同一个原因，不用反复地记
            if (_problem != ex.Message) Log.Warning(ex, "现在不能监听，稍后重试: {Path}", FolderPath);
            _problem = ex.Message;
        }
        catch (OperationCanceledException)
        {
            lock (gate)
            {
                waiting = false;
                found?.Dispose();
            }
            throw;
        }
        lock (gate) waiting = false;
        var last = _watch;
        if (found == null)
        {
            fault.TrySetCanceled(CancellationToken.None); // 之后才开始监听的，在释放之前收到的事件也不处理
            if (last != null) await ReleaseIfGoneAsync(last); // 可能正好移走了，下次那里的是另一个，编号却一样。还在的接着开着，下次再比
            return null;
        }
        _problem = null;
        _hasContent |= found.Entries.Count > 0;
        var early = Begin(found.Watch, found.Identity, found.Entries, isContinued: found.IsSame && found.Watch.Root != default, isSame: isUnnoticed && found.IsSame);
        last?.Release(); // 已经和它比过了
        foreach (var notice in early) found.Handle(notice);
        return found.Watcher;
    }

    private async Task WatchAsync(Func<TaskCompletionSource<Exception>, Subscription> subscribe, Func<Task> align, Func<bool, Task> reconcile, bool isReady, TaskCompletionSource started)
    {
        var ct = Token;
        var retrySeconds = 1;
        FileSystemWatcher? watcher = null;
        var (rest, isUnnoticed, vague) = (TimeSpan.Zero, false, 0);
        try
        {
            // 开始监控时另外安排了扫描，第一次就能监听时不用补扫。从订阅之前占到对完为止，这中间收到的改名才不会和它同时改记录。
            if (isReady) await HoldAsync(async () =>
            {
                if ((watcher = await TrySubscribeAsync(subscribe, isUnnoticed: false, ct)) == null) return;
                _recovering = false;
                started.TrySetResult();
                await ScanCoreAsync(align);
            }, ct);
            started.TrySetResult();
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (watcher != null)
                {
                    var (watch, fault) = (_watch!, _watch!.Fault);
                    var startedAt = Stopwatch.GetTimestamp();
                    // 根目录移走时部分平台不会发送 Error。里面没有变化时只看一眼目录，不列出来
                    while (!fault.Task.IsCompleted)
                    {
                        await Task.WhenAny(fault.Task, Task.Delay(storage.CheckInterval, ct));
                        ct.ThrowIfCancellationRequested();
                        if (fault.Task.IsCompleted) break;
                        try
                        {
                            // 断开的网络盘可能一直没有答复，访问它没有时限。先确认有答复，停止监控和退出程序时才不会跟着等
                            var (isThere, isChanged) = (await storage.ReadAsync(FolderPath, () => watch.Check() ? (true, watch.IsChanged()) : default, ct, patient: true)).Value;
                            if (isThere) retrySeconds = 1;
                            if (!watcher.EnableRaisingEvents) fault.TrySetResult(new IOException("系统监听已停止"));
                            else if (!isThere) fault.TrySetResult(new IOException("监控目录所在的存储没有答复"));
                            else if (isChanged && Stopwatch.GetElapsedTime(startedAt) >= rest && (await storage.ListAsync(FolderPath, watch.HasUnnoticedChange, ct)).Value)
                                fault.TrySetResult(new UnnoticedChange());
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException) { fault.TrySetResult(ex); } // 不管是什么原因都重新来过，不能就此不再监视
                    }

                    (_recovering, _hasContent) = (true, false);
                    foreach (var renaming in Renamings) renaming.Miss(); // 从现在起收不到通知了
                    isUnnoticed = await fault.Task is UnnoticedChange;
                    vague = isUnnoticed && watch.IsVague ? vague + 1 : 0;
                    if (isUnnoticed) Log.Information("里面有变化，系统却没有通知，重新监听并补扫: {Path}", FolderPath);
                    else Log.Warning(await fault.Task, "文件监控中断，将重试并补扫，保留库记录: {Path}", FolderPath);
                    watcher.Dispose();
                    watcher = null;
                }
                while (watcher is null)
                {
                    if (!isUnnoticed) await Task.Delay(TimeSpan.FromSeconds(retrySeconds), ct); // 文件夹好好的，不用等它恢复
                    retrySeconds = Math.Min(30, retrySeconds * 2);
                    var took = TimeSpan.Zero;
                    // 先订阅再补扫，两条路径共用这个文件夹的稳定性检测器，避免漏掉枚举期间的新文件。
                    await HoldAsync(async () =>
                    {
                        var startedAt = Stopwatch.GetTimestamp();
                        if ((watcher = await TrySubscribeAsync(subscribe, isUnnoticed, ct)) != null) await ScanCoreAsync(() => reconcile(isUnnoticed));
                        took = Stopwatch.GetElapsedTime(startedAt);
                    }, ct);
                    rest = TimeSpan.Zero;
                    if (isUnnoticed)
                    {
                        // 别的电脑可能一直在往里放，每次都要把登记过的来源对一遍，不能让硬盘为它一直转着。至少歇半分钟，时间自己会变的歇得越来越久，最长十分钟
                        rest = storage.CheckInterval * (6 << Math.Min(vague, 5));
                        if (took * 10 > rest) rest = took * 10;
                        if (rest > MaxRest) rest = MaxRest;
                    }
                    isUnnoticed = false;
                }

                if (!_watch!.IsOver)
                {
                    _recovering = false;
                    Log.Information("已重新监听并补扫: {Path}", FolderPath);
                }
            }
        }
        finally { watcher?.Dispose(); }
    }

    private async Task ReleaseIfGoneAsync(Watch watch)
    {
        try { await storage.ReadAsync(FolderPath, watch.ReleaseIfGone, patient: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Debug(ex, "监视断开之后读不到文件夹: {Path}", FolderPath); }
    }

    public async Task ScanAsync(Func<Task> reconcile)
    {
        await _scan.WaitAsync(Token);
        try { await ScanCoreAsync(reconcile); }
        finally { _scan.Release(); }
    }

    /// <summary>占满改记录的名额再执行，等正在改的都改完。</summary>
    public async Task HoldAsync(Func<Task> action, CancellationToken ct)
    {
        await _scan.WaitAsync(ct);
        var held = 0;
        try
        {
            for (; held < Movers; held++) await _moves.WaitAsync(ct);
            _isHeld = true;
            await action();
        }
        finally
        {
            if (_isHeld) EndHold(hasMoved: false);
            else if (held > 0 && held < Movers) _moves.Release(held);
            _scan.Release();
        }
    }

    /// <summary>记录已经对到了现在的位置上，后面的不用占着。</summary>
    /// <param name="hasMoved">改过记录。期间收到通知的改名，磁盘上的结果已经对过了，之后只认标识和内容，不然会改到别的上面。</param>
    public void EndHold(bool hasMoved)
    {
        if (!_isHeld) return;
        if (hasMoved) foreach (var renaming in Renamings) renaming.Miss();
        _isHeld = false;
        _moves.Release(Movers);
    }

    public Task EnterMoveAsync(CancellationToken ct) => _moves.WaitAsync(ct);

    public void LeaveMove() => _moves.Release();

    private async Task ScanCoreAsync(Func<Task> reconcile)
    {
        try
        {
            if (_watch?.IsOver != true) await reconcile();
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            // 目录枚举或来源核对失败后仍需补扫，不能把半次枚举当成成功。
            _watch?.Fault.TrySetResult(ex);
        }
    }

    private readonly object _gate = new();
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _callbacks;
    private Task? _stop;

    // 同一监控周期内登记事件和补扫。即使停止后立刻重开，旧回调也不会进入新周期。
    public Task TrackAsync(Func<Task> callback) => TryEnter() ? RunAsync(callback) : Task.CompletedTask;

    /// <returns>正在停止时为 false，没有执行。</returns>
    public bool TryTrack(Func<Task> callback)
    {
        if (!TryEnter()) return false;
        _ = RunAsync(callback);
        return true;
    }

    private bool TryEnter()
    {
        lock (_gate)
        {
            if (_stop != null) return false;
            _callbacks++;
            return true;
        }
    }

    private async Task RunAsync(Func<Task> callback)
    {
        try { await callback().ConfigureAwait(false); }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested) { }
        catch (Exception ex) { Log.Error(ex, "监控回调失败: {FolderPath}", FolderPath); }
        finally
        {
            lock (_gate)
            {
                if (--_callbacks == 0 && _stop != null) _drained.TrySetResult();
            }
        }
    }

    public Task StopAsync()
    {
        lock (_gate)
        {
            if (_stop != null) return _stop;
            if (_callbacks == 0) _drained.TrySetResult();
            return _stop = Task.Run(StopCoreAsync);
        }
    }

    private async Task StopCoreAsync()
    {
        try
        {
            _cts.Cancel();
        }
        finally
        {
            // 断开的网络盘可能让某个回调一直不返回，移除监控和退出程序时不能跟着等。迟到的回调看到已经取消，就此结束。
            if (await Task.WhenAny(_drained.Task, Task.Delay(TimeSpan.FromSeconds(10))).ConfigureAwait(false) == _drained.Task)
            {
                _scan.Dispose();
                _cts.Dispose();
            }
            else Log.Warning("监控的回调还没有结束，不再等待: {FolderPath}", FolderPath);
            _watch?.Release(); // 收到了通知的改名要做完，做的时候还要看监听着的是不是那个文件夹，所以留到最后才关
        }
    }
}
