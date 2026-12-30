using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Source;

namespace NineKgTools.Core.Services.Files;

/// <summary>一个文件夹里有哪些名字，那些文件各有多大、什么时候改的。只留散列，碰巧一样的当作一样。</summary>
internal sealed class Names
{
    /// <summary>文件夹是这个样子。要看里面才知道一样不一样，都算一样。</summary>
    public static readonly FileStamp Folder = new(-1, default);

    private readonly long[] _entries; // 高半边是名字，低半边是样子，说不清的为 0，排好了

    private Names(IEnumerable<long> entries)
    {
        _entries = [.. entries];
        Array.Sort(_entries);
    }

    /// <param name="entries">Stamp 为空的说不清是什么样，读不到的就是这样。</param>
    public Names(IEnumerable<(string Name, FileStamp? Stamp)> entries) : this(entries.Select(entry => (long)Hash(entry.Name) << 32 | (uint)Hash(entry.Stamp))) { }

    /// <summary>有几个叫这个名字的，样子又和 <paramref name="other"/> 一样，见 <see cref="GetAlike"/>。不分大小写。</summary>
    public int CountAlike(string name, string other) => GetAlike(other).Find(name).Count();

    /// <summary>只要和它一样的那些，说不清是什么样的也算。文件夹里有几万个的时候，每一部都记着全部的话太多了。</summary>
    public Names GetAlike(string name) => Find(name).DefaultIfEmpty(0).ToHashSet() is var looks && looks.Contains(0) ? this : new(_entries.Where(entry => (int)entry == 0 || looks.Contains((int)entry)));

    /// <summary>和 <paramref name="name"/> 一样的，除了它自己，在 <paramref name="now"/> 里都还叫原来的名字、没有变样。文件夹不看，别的走了说明不了它。</summary>
    public bool AreOthersIn(Names now, string name)
    {
        var (i, isOwnLeft) = (0, true);
        foreach (var entry in GetAlike(name)._entries)
        {
            while (i < now._entries.Length && now._entries[i] < entry) i++;
            if (i < now._entries.Length && now._entries[i] == entry) i++;
            else if ((int)entry == Hash(Folder)) continue;
            else if (isOwnLeft && (int)(entry >> 32) == Hash(name)) isOwnLeft = false;
            else return false;
        }
        return true;
    }

    private IEnumerable<int> Find(string name)
    {
        var hash = Hash(name);
        var at = Array.BinarySearch(_entries, (long)hash << 32);
        for (at = at < 0 ? ~at : at; at > 0 && (int)(_entries[at - 1] >> 32) == hash;) at--;
        for (; at < _entries.Length && (int)(_entries[at] >> 32) == hash; at++) yield return (int)_entries[at];
    }

    private static int Hash(FileStamp? stamp) => stamp is { } known ? known.GetHashCode() | 1 : 0;

    private static int Hash(string name) => string.GetHashCode(Path.GetFileName(name.AsSpan()), StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// 一次识别从请求的时候起（手动添加从打开窗口的时候起），在哪些名字上看到过它的文件，请求的时候旁边又有些什么。
/// 登记在另一个名字上、看上去一样的，靠它分清是这一个改了名，还是另一个：硬链接、拷出来的一份，或者碰巧一样长的一首。
/// </summary>
/// <param name="Places">第一个是请求的时候给的，最后一个是现在的。</param>
/// <param name="Beside">请求的时候，同一个文件夹里有什么。那时就有、和它一样的是另一个，那时还没有的、不是那个样子的（旧版本，后来换掉了）才可能是它改的名。没有看、没能列出来的为空，说不清的都当作另一个。</param>
/// <param name="Since">什么时候请求的，见 <see cref="SourceDiscovery.Tick"/>。从那时起一直到写进库里，在它用过的名字上移除、丢弃过的，结果都不能再存。</param>
internal sealed record Trail(IReadOnlyList<string> Places, Names? Beside, long Since)
{
    public Trail(string place, Names? beside, long since) : this([place], beside, since) { }

    /// <summary>用户点的时候在那里看到的。轮到的时候那里换成了另一个的，跟着这一个走，找不到它的，他选的编号也不能用在换上来的那一个上。后台的没有，那里现在是什么就识别什么。里面文件特别多的，提交之后还在接着看。</summary>
    public Task<Sight>? Asked { get; init; }

    /// <summary>它现在叫这个名字。</summary>
    public Trail To(string place) => Places[^1] == place ? this : this with { Places = [.. Places.Where(other => other != place), place] };

    /// <summary>这个名字是它用过的，或者请求的时候还没有，在那里的不是这个样子。</summary>
    public bool MayLeadTo(string place) => Places.Contains(place) || Knows(place) && !Saw(place);

    /// <summary>两边看到的一样时，看得出是同一个：两边的名字没有同时在过，又看到过对方用的名字，或者知道请求的时候还没有那个名字、也不会是旁边的另一个改的。</summary>
    /// <param name="now">这个文件夹里现在有什么。</param>
    public bool IsOne(Trail other, Names? now) => MayBeOne(other) && (other.Places.Any(Places.Contains) || AreOthersIn(now) && other.AreOthersIn(now));

    /// <summary>同上，没有看旁边的另一个是不是也改了名。</summary>
    public bool MayBeOne(Trail other) => !other.Places.Any(Saw) && !Places.Any(other.Saw) && (other.Places.Any(Places.Contains) || other.Places.Any(Knows) || Places.Any(other.Knows));

    /// <summary>
    /// 请求的时候旁边和它一样的（硬链接、拷出来的一份、一样长的另一首），现在都还在原来的名字上。有一个不在了的，后来才有的名字也可能是那一个改的。不知道旁边有什么的也说不清。
    /// </summary>
    public bool AreOthersIn(Names? now) => Beside != null && now != null && Beside.AreOthersIn(now, Places[0]);

    private bool Knows(string place) => Beside != null && Path.GetDirectoryName(place) == Path.GetDirectoryName(Places[0]);

    /// <summary>请求的时候旁边就有，和它一样。只有大小写不一样的，它自己也算在里面。</summary>
    public bool Saw(string place) => !Places.Contains(place) && Knows(place) &&
        Beside!.CountAlike(place, Places[0]) > (string.Equals(Path.GetFileName(place), Path.GetFileName(Places[0]), StringComparison.OrdinalIgnoreCase) ? 1 : 0);
}

/// <summary>登记之前最后看到的是什么。存好之后再看一眼时和它比，见 <see cref="FilesService.SettleAsync"/>。跟着来源走，不保存。</summary>
/// <param name="FileKey">是哪个文件，见 <see cref="SeenFile"/>。</param>
/// <param name="Moment">什么时候看的，见 <see cref="SourceDiscovery.Tick"/>。</param>
internal sealed record Sight(Trail Trail, FilesService.Look Look, string? FileKey, long Moment)
{
    /// <summary>见 <see cref="SourceContent.Print"/>。没有取的为空，只比大小和修改时间。没能取到的是空的文字，变过之后就认不出来了。</summary>
    public string? Print => SeenFile.ReadSample(FileKey);

    /// <summary>在哪里看到的。</summary>
    public string Place => Trail.Places[^1];

    /// <summary>库里记着的是这个文件的时候，到磁盘上核对过，那里的还是它，见 <see cref="IsStillAt"/>。没有核对过的为空，库里没有记着的是空的文字。</summary>
    public string? Confirmed { get; init; }

    /// <summary>要记很久的，几千部作品都识别一遍的时候合起来很长。标识就认得出来的只留标识，不留里面有哪些文件，旁边的只留和它一样的。</summary>
    public Sight Trim() => this with
    {
        Trail = Trail with { Beside = Trail.Beside?.GetAlike(Trail.Places[0]), Asked = null },
        Look = Look with { Beside = null },
        FileKey = Print == null && SeenFile.ReadIdentity(FileKey) is var identity && FileIdentity.IsProof(identity) ? identity : FileKey
    };

    /// <summary>
    /// 看上去这里的就是那时看到的那一个：标识能证明，或者大小、修改时间和内容的样本都一样。没有取过样本的，两首歌的长度和时间可能碰巧一样，还要有别的证据，见 <see cref="Trail"/>。
    /// 用户核对过的，标识证明了也要没有改写过。在限时的读取里调用。
    /// </summary>
    /// <param name="identity">这里现在的标识。</param>
    /// <exception cref="IOException">没能读全里面的内容。</exception>
    public bool IsAt(string path, string? identity, bool isFolder) => FileIdentity.IsSurelySame(SeenFile.ReadIdentity(FileKey), identity) && (Look.Accepted == null || SeenFile.HasSameStamp(FileKey, path)) ||
        !FileIdentity.IsCopy(SeenFile.ReadIdentity(FileKey), identity) && !IsAnother(identity) && SeenFile.HasSameStamp(FileKey, path) && HasSamePrint(path) && (!isFolder || SeenFile.HasAll(FileKey, new PresentFiles(path, isFolder: true)));

    /// <summary>别的都像是它，取过的样本却比不了：现在读不了内容。在限时的读取里调用。</summary>
    /// <exception cref="IOException">没能读全里面的内容。</exception>
    public bool IsUnreadAt(string path, string? identity, bool isFolder) => Print is { Length: > 0 } && !FileIdentity.IsCopy(SeenFile.ReadIdentity(FileKey), identity) && !IsAnother(identity) &&
        SeenFile.HasSameStamp(FileKey, path) && SeenFile.HasSameSample(FileKey, path) == null && (!isFolder || SeenFile.HasAll(FileKey, new PresentFiles(path, isFolder: true)));

    /// <summary>同 <see cref="IsAt"/>，而且不会是碰巧一样长的另一个：标识能证明，或者内容的样本也一样。</summary>
    public bool IsSurelyAt(string path, string? identity, bool isFolder) => IsAt(path, identity, isFolder) && (Print is { Length: > 0 } || FileIdentity.IsSurelySame(SeenFile.ReadIdentity(FileKey), identity));

    /// <summary>
    /// 同一个位置上现在的还是它，没有换过。正在往里拷的，写长了、又放进来了别的，改过标签的也算。大小和时间都一样，标识却说得清是另一个的不算。
    /// 要在这个位置上写结果时用它，所以比入库时核对的严，见 <see cref="SeenFile.FindReplacement"/>：用同一个引擎的游戏，最大的那个文件常常一模一样。在限时的读取里调用。
    /// </summary>
    /// <param name="inspect">见 <see cref="StorageProbe.Inspect"/>。</param>
    /// <returns>说不清的为空：标识证明不了，又没有取过内容的样本；或者现在读不到内容，别的程序占着，大小和时间没有变，或者又写长了。</returns>
    /// <exception cref="IOException">没能读全里面的内容。</exception>
    public bool? IsStillAt(string path, string? identity, Func<string, FoundFile> inspect)
    {
        var (before, isProof) = (SeenFile.ReadIdentity(FileKey) ?? Look.File?.Identity, FileIdentity.IsProof(identity));
        // 文件夹看里面的。去掉了多出来的一层、重新建过的，文件夹是另一个，里面的都还是原来那些
        if (SeenFile.ReadLargest(FileKey) is { Name.Length: > 0 }) return SeenFile.HasStayed(FileKey, identity, path, inspect, Look.IsFirm) is var hasStayed && hasStayed == false && Print == null && !isProof ? null : hasStayed;
        if (IsAnother(identity)) return false;
        if (SeenFile.ReadLargest(FileKey) == null) return FileIdentity.IsSurelySame(before, identity) ? true : null; // 没有记里面有什么，只认得它自己
        if (FileIdentity.IsSurelySame(before, identity)) return true;
        if (Print == null) return isProof ? SeenFile.IsStill(FileKey, identity, path, inspect) : null; // 后台识别的，没有取样本
        return SeenFile.HasSameSample(FileKey, path) ?? (SeenFile.MayStillBe(FileKey, path) ? null : false);
    }

    /// <summary>看到的是同一个文件，只是那时叫别的名字：标识能证明，或者内容一样，两边的名字又没有同时在过，见 <see cref="Trail.MayBeOne"/>。标识能证明、都只有一个名字的不用看名字。</summary>
    /// <param name="isGone">它原来的位置上、那个文件夹里都没有它了。样本也一样的就当作是它挪过去的，拷过去再删掉的也一样。</param>
    public bool IsSameAs(Sight other, bool isGone) => SeenFile.IsLike(FileKey, other.FileKey) && (Trail.MayBeOne(other.Trail) || isGone && ContentPrint.IsSame(Print, other.Print) == true ||
        Look.HasOneName && other.Look.HasOneName && FileIdentity.IsSurelySame(SeenFile.ReadIdentity(FileKey), SeenFile.ReadIdentity(other.FileKey)));

    /// <summary>看得出这里现在的是另一个：它挪走了，别的又放了进来，或者互换了名字。标识说不清的，取过样本的单个文件看内容。文件夹里面的随时会变，标识说了是另一个文件夹才看里面。在限时的读取里调用。</summary>
    public bool IsReplacedAt(string path, FoundFile now, Func<string, FoundFile> inspect)
    {
        if (now.State != PathState.Present || !IsAnother(now.Identity) && (Print is not { Length: > 0 } || now.IsFolder)) return false;
        try { return IsStillAt(path, now.Identity, inspect) == false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; } // 里面的读不全
    }

    // 本机的磁盘上，标识不一样的就是另一个。差不多同时创建的两个，创建时间可能一点不差，光看标识说不清
    private bool IsAnother(string? identity) => (SeenFile.ReadIdentity(FileKey) ?? Look.File?.Identity) is var before &&
        (FileIdentity.IsSurelyAnother(before, identity) || Look.IsFirm && before != null && identity != null && !FileIdentity.IsSame(before, identity));

    private bool HasSamePrint(string path) => Print == null || (Look.Accepted != null ? SeenFile.IsUntouched(FileKey, path) : SeenFile.HasSameSample(FileKey, path)) == true;
}

/// <summary>刚刚写进库里的一条，见 <see cref="FilesService.SettleAsync"/>。</summary>
/// <param name="Source">写进去的样子，带着编号、那时的版本，还有登记之前看到的。</param>
/// <param name="Removal">直接入了库的才有，撤回时靠它确认还没有人改过。</param>
/// <param name="IsDiscovery">扫描、监视自己识别的，不是用户点的。</param>
/// <param name="HasResult">有结果，已经存在库里了。这次没有匹配上、原来就有的也算。</param>
/// <param name="IsNew">识别之前没有登记过。</param>
/// <param name="MustStay">不能撤回：识别之前就有结果的，库里原来那一部跟过来的，用户自己入库的，刚刚又改过的。</param>
/// <param name="Moment">什么时候请求的识别，见 <see cref="SourceBaseline.Moment"/>，之后用户移除过的不能又加回来。</param>
internal sealed record SavedSource(MediaSource Source, MediaRemoval? Removal, bool IsDiscovery, bool HasResult, bool IsNew, bool MustStay, long Moment)
{
    public bool IsImported => Removal != null || Source.InDatabase;

    /// <summary>写进去的是哪一份资料。刚刚入库的，可能要退回成候选。</summary>
    public MediaDraft? Draft { get; init; }

    /// <summary>库里原来的那一部跟了过来，没有新建的时候才有。</summary>
    public MovedWork? Moved { get; init; }

    /// <summary>入库的时候换成过另一个，后来原来的放了回来，或者记录已经跟着它走了：就是入了库，不用再退回待入库。见 <see cref="FilesService.CommitAsync"/>。</summary>
    public bool IsSettled { get; init; }

    /// <summary>写进去的，或者跟过来的是哪一部。没有入库的为空。</summary>
    public int? MediaId => Removal?.MediaId ?? Moved?.MediaId;

    /// <summary>入库的说的不是现在在这里的，见 <see cref="MediaRemoval.Replaced"/>。</summary>
    public bool IsReplaced => (Removal?.Replaced ?? Moved?.Replaced) != null;

    /// <summary>同上，只是那时读不了内容，看不出换过没有。</summary>
    public bool IsUnread => (Removal?.Replaced ?? Moved?.Replaced) is { IsUnread: true };

    /// <summary>入库的是用户核对过的那一个，见 <see cref="FilesService.Look.Accepted"/>。入库的时候换成了另一个的才知道。</summary>
    public bool IsAccepted => (Removal?.Replaced ?? Moved?.Replaced) is { Accepted: not null };

    /// <summary>
    /// 入库的时候换成了另一个的，靠它认出入了库的是哪一个，退回成候选之后来源上记着的也是它：用户核对过的是他看着的那一份，别的照入库时记下的。
    /// 换过一次的事要记下来，没有样本的以后只有大小和时间一样说明不了是它，刷新页面、重新启动之后也不能不核对就入库，见 <see cref="SeenFile.Distrust"/>。
    /// </summary>
    public string? Seen => (Removal?.Replaced ?? Moved?.Replaced)?.Accepted ?? SeenFile.Distrust(Source.FileKey);

    /// <summary>库里原来的那一部跟过来的，它上面原来记着的，见 <see cref="StorageProbe.IsReplaced"/>。单个文件变成了文件夹的比不了，为空。</summary>
    public string? Former => Moved?.From is { } from && from.IsFolder == Source.IsFolder ? from.FileKey : null;

    /// <summary>见 <see cref="MediaRemoval.Used"/>。</summary>
    public UsedCandidate? Used => Removal?.Used ?? Moved?.Used;

    /// <summary>撤回了也没有可丢的。登记过的，用户可能给它选过入口、改过类型。</summary>
    public bool CanWithdraw => !MustStay && !Source.HasChoice;

    /// <summary>里面的结果是用户的：请求之前就有的，或者写进去之后他又改过的。什么都不能撤。</summary>
    public bool IsUsers { get; init; }

    /// <summary>整条撤不得的，也能只撤回这次的结果，来源和用户选的都留着：候选，或者刚刚直接入库新建的那一部。本来就在库里的不算。</summary>
    public bool CanWithdrawResult => HasResult && !IsUsers && (Removal != null || !Source.InDatabase);

    /// <summary>和同一个文件的另外几条比，有多要紧。</summary>
    public Worth Worth => !HasResult ? Worth.Blank : IsDiscovery ? Worth.Automatic : Worth.Requested;

    /// <summary>改到了新的名字上，还是这一条。</summary>
    public SavedSource MoveTo(string path)
    {
        var moved = Source.Copy();
        (moved.FullPath, moved.EntryFilePath) = (path, SourcePresence.Rebase(Source.EntryFilePath, Source.FullPath, path));
        if (moved.Sight is { } sight) moved.Sight = sight with { Trail = sight.Trail.To(path) };
        return this with { Source = moved, Removal = Removal?.MoveTo(path), Moved = Moved?.MoveTo(path) };
    }

    /// <summary>不带识别结果的，登记成了 <paramref name="id"/>。</summary>
    public static MediaSource Unidentified(MediaSource found, int id)
    {
        var saved = found.Copy();
        (saved.Id, saved.Revision) = (id, new(id, MediaId: null, Title: null, MediaType: null, Pending: null));
        return saved;
    }
}
