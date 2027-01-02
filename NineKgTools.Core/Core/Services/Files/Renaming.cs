using System.Collections.Concurrent;
using NineKgTools.Core.Models.Media.Source;

namespace NineKgTools.Core.Services.Files;

/// <summary>
/// 监视文件夹里的一次改名，从收到系统的通知，到库里的记录都跟过去为止。通知只有一次，处理却可能晚一点，存储断开时要晚很多，
/// 所以记着之后又收到的通知：又改了名的，要到最后的名字那里去核对；又有别的东西放到这个名字上的，那里的就不一定是改名的那一个了。
/// </summary>
internal sealed class Renaming(string oldPath, string newPath)
{
    private static readonly StringComparer Same = SourceDiscovery.PathComparer;

    private readonly Lock _gate = new();
    private readonly DateTime _noticedAt = DateTime.UtcNow;
    private readonly TaskCompletionSource<SourceState?> _concluded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string _path = newPath;
    private bool _isCertain = true;
    private bool _isGone; // 上一条通知刚说它没有了，那之前是确定的
    private volatile bool _isAnother; // 见 Look.IsAnother
    private int _version;
    private DateTime? _renamedAt;
    private HashSet<int>? _left; // 里面还没有结论的来源。第一次看完、写进库里之前为空，里面的全部都还没有

    public string OldPath { get; } = oldPath;
    public string NewPath { get; } = newPath;

    /// <summary>是哪一次监听收到的。改的是那个文件夹里的，换成了别的时要等它回来再看。</summary>
    public Watch? Watch { get; init; }

    /// <summary>收到通知的时刻，见 <see cref="SourceDiscovery.Tick"/>。之后才去看过、登记在原来的名字上的，是又放进来的另一个。不是监视收到的不知道，当作没有。</summary>
    public long Moment { get; init; } = long.MaxValue;

    /// <summary>收到通知的时候，到哪一刻为止都还叫原来的名字，见 <see cref="Files.Watch.QuietAt"/>。不知道时为空。</summary>
    public DateTime? QuietAt { get; init; }

    /// <summary>监视收下它的时候是什么样。它可能还在接着写，跟到新的名字上之后要接着看。不是监视收下的时候为空。</summary>
    public FileStabilityChecker.Taken? Taken { get; init; }

    /// <summary>改名的那一个现在的名字。之后又改过名的话，和 <see cref="NewPath"/> 不一样。</summary>
    public string Path { get { lock (_gate) return _path; } }

    /// <summary>同一次改名同时只核对一遍。</summary>
    public SemaphoreSlim Turn { get; } = new(1, 1);

    /// <summary>已经轮到它，前面的改名都有了结论。</summary>
    public bool IsStarted { get; set; }

    /// <summary>改名的文件或文件夹自己有了结论，结果是记录跟过去之后的状态，没有记录可以跟过去时为空。里面可能还有读不到的来源在等。</summary>
    public Task<SourceState?> Conclusion => _concluded.Task;

    public void Conclude(SourceState? moved) => _concluded.TrySetResult(moved);

    /// <summary>改名的那一个还没有结论。</summary>
    public bool IsOpen => !Conclusion.IsCompleted;

    /// <summary>都有了结论，不用再看。</summary>
    public bool IsFinished { get { lock (_gate) return !IsOpen && _left is not { Count: > 0 }; } }

    /// <summary>登记在 <see cref="OldPath"/> 里面的这条来源还没有结论，看完了、还没有写进库里的也算。已经有了的不再看：换成了别的文件的，时间久了反而分不清，跟过去了的，原来的位置上可能又有了别的。</summary>
    public bool IsLeft(int sourceId) { lock (_gate) return _left?.Contains(sourceId) != false; }

    /// <summary>
    /// 改名之后在这个位置上的，原来在哪里。不是改名的那一个、也不在它里面的为空。里面的又改了写法，系统不会通知，所以不分大小写，由调用的一方看是不是同一个位置。
    /// </summary>
    /// <returns>Former 是原来的位置，Place 是改名的那一个现在的名字。</returns>
    public (string Former, string Place)? FindFormer(string path)
    {
        var place = Path;
        return path.StartsWith(place, StringComparison.OrdinalIgnoreCase) && (path.Length == place.Length || path[place.Length] == System.IO.Path.DirectorySeparatorChar) ? (OldPath + path[place.Length..], place) : null;
    }

    public bool Concerns(string? path) => path != null && (Same.Equals(path, OldPath) || Same.Equals(path, NewPath) || Same.Equals(path, Path));

    /// <summary>
    /// 这次改名之后，同一个监视文件夹里又收到了别的通知。
    /// NTFS 上只改大小写时，先说原来的名字没有了，紧接着再说改了名，没有了的就是改名的这一个，和 <see cref="WatchedFolder.Note"/> 一样。
    /// </summary>
    /// <param name="gone">这个名字没有了。</param>
    /// <param name="arrived">这个名字出现了。两个都有就是改名。</param>
    public void Note(string? gone, string? arrived)
    {
        lock (_gate)
        {
            var wasGone = _isGone;
            _isGone = false;
            if (arrived != null && Same.Equals(gone, _path))
            {
                _isCertain |= wasGone && string.Equals(gone, arrived, StringComparison.OrdinalIgnoreCase);
                _path = arrived;
            }
            else if (_isCertain && (Same.Equals(gone, _path) || Same.Equals(arrived, _path))) (_isCertain, _isGone) = (false, arrived == null);
            else return;
            _version++;
        }
    }

    /// <summary>有一段时间没有在监听，不知道又发生了什么。</summary>
    public void Miss()
    {
        lock (_gate) (_isCertain, _isGone, _version) = (false, false, _version + 1);
    }

    /// <summary>去看一次磁盘。</summary>
    public Look LookNow() { lock (_gate) return new Look(this, _path, _isCertain, _version); }

    /// <param name="Path">去这个位置看。</param>
    /// <param name="IsCertain">改名之后没有别的东西放到这个名字上，那里的就是改名的那一个。</param>
    public sealed record Look(Renaming Renaming, string Path, bool IsCertain, int Version)
    {
        /// <summary>暂时读不到，还没有结论的位置。</summary>
        public ConcurrentBag<string> Unread { get; } = [];

        /// <summary>看到的是不是改名的那个文件夹里的。看的时候存储可能断开，换成了挂载点里同名的，不算数。为空时不用看。</summary>
        public Func<Task<bool>>? IsHere { get; init; }

        /// <summary>改名之前，那里的是不是登记过的这一条来源，见 <see cref="WatchedFolder.Recognises"/>。为空时不知道，相信通知。</summary>
        public Func<string, bool>? Recognises { get; init; }

        /// <summary>在改记录的那个写事务里先做的，返回 false 时不改了，见 <see cref="Source.SourceService.SettleAsync"/>。占着库，不能访问磁盘。</summary>
        public Func<Task<bool>>? Prepare { get; init; }

        /// <summary>已经看过了：它就在新的名字上，原来的名字上又有了的是另一个。不用再看那里空没空出来。</summary>
        public bool HasLeft { get; init; }

        /// <summary>系统说新的名字也没有了。</summary>
        public bool IsMissing { get; set; }

        /// <summary>收到通知的时间，按本机的时钟。</summary>
        public DateTime NoticedAt => Renaming._noticedAt;

        /// <summary>改名的那一个以前已经有了结论，这次只看里面剩下的。</summary>
        public bool IsConcluded { get; } = !Renaming.IsOpen;

        /// <summary>改名的那一个登记过，看过之后不是它。里面剩下的下次再看的时候，也只有认得出来的才算。</summary>
        public bool IsAnother { get => Renaming._isAnother; set => Renaming._isAnother = value; }

        /// <summary>看完了，也写进库里了。</summary>
        /// <param name="left">里面还没有结论的来源。</param>
        public void Finish(IEnumerable<int> left) { lock (Renaming._gate) Renaming._left = [.. left]; }

        /// <summary>看的时候又收到了别的通知，看到的不算数。</summary>
        public bool IsOutdated { get { lock (Renaming._gate) return Renaming._version != Version; } }

        /// <summary>
        /// 什么时候改的名，按那个文件系统自己的时间，可以和里面的文件比较。改名会更新上一级文件夹的修改时间，
        /// 但是之后放进别的东西也会，所以减去收到通知以来过了多久。第一次看到的才准，之后都用它。
        /// 通知来得晚的时候，那之前旁边可能已经又放进了别的，所以还要看改名的那一个自己：改名也算变过，它上次变只会和改名同时，或者更晚。
        /// 上一级文件夹的修改时间很早的，是 Windows 上的 FAT 和 exFAT，它们不更新这个时间，也就分不清先后，当作什么都是改名之后的。
        /// </summary>
        /// <param name="parentModified">上一级文件夹现在的修改时间。</param>
        /// <param name="changed">改名的那一个上次变是什么时候，见 <see cref="FileIdentity.ReadChanged"/>。说不准的为空。</param>
        public DateTime GetTime(DateTime parentModified, DateTime? changed)
        {
            lock (Renaming._gate)
            {
                if (Renaming._renamedAt is { } known) return known;
                var time = parentModified > Renaming._noticedAt.AddDays(-1) ? parentModified - (DateTime.UtcNow - Renaming._noticedAt) : DateTime.MinValue;
                return (Renaming._renamedAt = changed < time ? changed : time).Value;
            }
        }
    }
}
