using System.Security.Cryptography;
using System.Text;
using NineKgTools.Core.Models.Media.Source;

namespace NineKgTools.Core.Services.Files;

/// <summary>
/// 看到的那些现在还有哪些，一对一地找，一个只能抵一个，见 <see cref="SeenFile"/>。同一类的才能对上：少了一首歌，旁边碰巧一样大的封面不是它。
/// 只看大小和修改时间的时候，名字没有变的先对上。换到了别的名字上的，修改时间是它自己才有的，大小和时间都一样就是它。
/// 好几个都是同一个时间的（从压缩包里一起解开，或者一起拷到只精确到两秒的存储上），大小碰巧一样说明不了什么：每一个都换成了长一点的，就可能正好和旁边那一个原来一样大。
/// 这时要看别的去了哪里，见 <see cref="FindByStamp"/>。
/// </summary>
internal sealed class StampMatch
{
    private readonly OtherFile[] _files, _now;
    private readonly ILookup<long, int> _records, _sizes; // 这么大的，那时和现在各是第几个
    private readonly ILookup<string?, int> _names; // 现在叫这个名字的是第几个
    private readonly int[] _places; // 每一个现在是第几个，没有找到的是 -1
    private readonly bool[] _isTaken;
    private readonly Func<int, bool?>? _isKept;
    private readonly Func<IEnumerable<int>, bool>? _isRest;

    /// <param name="files">看到的那些。</param>
    /// <param name="now">现在有的。</param>
    /// <param name="isKept">现在的第几个，那时要是就有，是不是一个个记着，默认都是。是的，没有记着就是多出来的；本来就不记的不是，多了少了都不用管；合起来记的、游戏里零碎的说不准，为空，只有最大的几个一定记着。</param>
    /// <param name="isRest">现在的这几个，正好是合起来记着的那些，见 <see cref="OtherFiles.Digest"/>。没有合起来记的为空。</param>
    public StampMatch(IEnumerable<OtherFile> files, IEnumerable<OtherFile> now, Func<int, bool?>? isKept = null, Func<IEnumerable<int>, bool>? isRest = null)
    {
        (_files, _now, _isKept, _isRest) = ([.. files], [.. now], isKept, isRest);
        (_places, _isTaken) = (Enumerable.Repeat(-1, _files.Length).ToArray(), new bool[_now.Length]);
        _records = Enumerable.Range(0, _files.Length).ToLookup(i => _files[i].Stamp.Size);
        _sizes = Enumerable.Range(0, _now.Length).ToLookup(at => _now[at].Stamp.Size);
        _names = Enumerable.Range(0, _now.Length).ToLookup(at => _now[at].Name);
    }

    /// <summary>还没有找到的。</summary>
    public IEnumerable<OtherFile> Gone => _files.Where((_, i) => IsGone(i));

    /// <summary>现在有的里面，还没有对上的是第几个。</summary>
    public IEnumerable<int> Left => Enumerable.Range(0, _now.Length).Where(at => !_isTaken[at]);

    public bool IsGone(int i) => _places[i] < 0;

    public void Take(int i, int at) => (_places[i], _isTaken[at]) = (at, true);

    // 不算找到了
    private void Release(IEnumerable<int> files)
    {
        foreach (var i in files.Where(i => !IsGone(i)).ToArray()) (_isTaken[_places[i]], _places[i]) = (false, -1);
    }

    /// <summary>这几个里还没有找到的逐个去找，大小和时间都不看。</summary>
    public void Find(Func<int, int, bool> isIt, IEnumerable<int> files)
    {
        foreach (var i in files.ToArray())
            if (IsGone(i) && Enumerable.Range(0, _now.Length).FirstOrDefault(at => !_isTaken[at] && isIt(i, at), -1) is >= 0 and var at) Take(i, at);
    }

    /// <summary>还没有找到的里面，改写过的：名字没有变，或者标识证明得了还是它。</summary>
    /// <param name="mayBe">名字一样的可能还是它。标识说得清是另一个的不是。</param>
    /// <param name="isIt">标识证明就是它。</param>
    public void FindRewritten(Func<int, int, bool> mayBe, Func<int, int, bool> isIt)
    {
        var all = Enumerable.Range(0, _files.Length).ToArray();
        Find(isIt, all.Where(i => _files[i].Identity is { Length: > 0 }));
        Find((i, at) => _files[i].Name != null && _files[i].Name == _now[at].Name && mayBe(i, at), all);
    }

    /// <summary>大小和时间没有变的，不管叫什么名字。一点不差的先对上，时间差一两秒的在后面。</summary>
    /// <param name="mayBe">第几个可能是现在的第几个：标识说得清是另一个的不是。</param>
    /// <param name="files">要找第几个，默认全都找。一样大的可能有几千个，不用找的先说好，不然每一个都要和所有的比一遍。</param>
    public void FindAlike(Func<int, int, bool> mayBe, IEnumerable<int>? files = null) => FindAlike(files ?? Enumerable.Range(0, _files.Length), i => _sizes[_files[i].Stamp.Size], mayBe);

    private void FindAlike(IEnumerable<int> files, Func<int, IEnumerable<int>> list, Func<int, int, bool> mayBe)
    {
        var all = files.ToArray();
        foreach (var isExact in new[] { true, false })
            foreach (var i in all)
                if (IsGone(i) && list(i).FirstOrDefault(at => !_isTaken[at] && _files[i].IsAlike(_now[at]) && (!isExact || _files[i].Stamp == _now[at].Stamp) && mayBe(i, at), -1) is >= 0 and var at) Take(i, at);
    }

    /// <summary>
    /// 同上，名字也要说得通：没有变，或者修改时间是它自己才有的，或者一个没有少、一个没有多，只是一起改了名。不然要看别的去了哪里，见 <see cref="ListExplained"/>，说得通的占到一半，剩下的也算。
    /// 各类分开看：旁边很大的附件只是改了名，说明不了歌换没换过。一样大的有好几个的也说明不了什么：每一个都一样大的，换成另一套也还是那么大，要有别的说得通。
    /// </summary>
    /// <param name="from">从第几个开始，前面的另外找。</param>
    public void FindByStamp(Func<int, int, bool> mayBe, int from = 0)
    {
        var all = Enumerable.Range(0, _files.Length).Skip(from).ToArray();
        FindAlike(all, i => _files[i].Name is { } name ? _names[name] : _sizes[_files[i].Stamp.Size], mayBe);
        if (!all.Any(IsGone)) return;
        var hasOwnTime = FindOwnTimes();
        FindAlike(all.Where(i => hasOwnTime[i]), i => _sizes[_files[i].Stamp.Size], mayBe);

        var rest = all.Where(IsGone).ToArray();
        FindAlike(mayBe, rest);
        if (!Gone.Any() && (_isRest?.Invoke(Left) ?? !Left.Any(at => IsKept(at) == true))) return;
        Release(rest);

        var alone = rest.Where(IsAlone).ToHashSet();
        FindAlike((i, at) => HasSameExtension(_files[i], _now[at]) && mayBe(i, at), rest);
        var found = rest.Where(i => !IsGone(i)).ToArray();
        if (found.Length == 0) return;
        var explained = ListExplained(found).ToHashSet();
        foreach (var same in found.GroupBy(i => _files[i].Kind))
            if (!same.Any(i => explained.Contains(i) && alone.Contains(i)) || SizeOf(same.Where(explained.Contains)) * 2 < SizeOf(same)) Release(same);

        // 那时、现在大小和时间一样、又是同一种扩展名的，都只有它一个
        bool IsAlone(int i) => !_records[_files[i].Stamp.Size].Where(other => IsGone(other) && IsSame(_files[i], _files[other])).Skip(1).Any() && !_sizes[_files[i].Stamp.Size].Where(at => !_isTaken[at] && IsSame(_files[i], _now[at])).Skip(1).Any();

        static bool IsSame(OtherFile one, OtherFile other) => one.IsAlike(other) && HasSameExtension(one, other);

        long SizeOf(IEnumerable<int> files) => files.Sum(i => _files[i].Stamp.Size);
    }

    /// <summary>
    /// 这几个里，换了名字说得通的。
    /// 整理过的，没有动的还是原来的时间，改过、补上的是那时没有的时间，还要更晚；也有软件改完标签留着原来的时间，补了封面的长一些。整套换上来的都是同一个时间，每一个都长了一点或者短了一点，总有几个说不清是从哪里来的。
    /// 所以比它大的里面，时间一样、多出来的，要正好有一个差不多大的没有了，中间也没有隔着它；没有了的，和它一样大的也是，要有改过、补上的来抵，这时比它小的也不能有说不清的。看的是同一种扩展名的，来抵的、多出来的同一类就行。
    /// 抵不完的，多出来的里面时间更早的也说不清：改过的不会更早。
    /// 删掉最大的、只是重新编过号的，和换成短一点、少一个的分不清，不算。
    /// </summary>
    private IEnumerable<int> ListExplained(int[] files)
    {
        var (gone, left) = (Gone.ToArray(), Left.Where(at => IsKept(at) != false).ToArray());
        var smallest = _files.GroupBy(file => ReadExtension(file).ToString()).ToDictionary(same => same.Key, same => same.Min(file => file.Stamp.Size));
        var times = _files.Select(file => file.Stamp).DistinctBy(stamp => stamp.Modified).ToArray();
        var isStray = left.ToDictionary(at => at, at => !Array.Exists(times, stamp => stamp.HasSameTime(_now[at].Stamp))); // 那时没有一个是这个时间的
        // 合起来记着的看不出有哪些。去掉最新的几个（最多试 5 个），剩下的正好是那时的那些，多出来的就是去掉的这几个。怎样都对不上的，说不清多了哪些、少了哪些
        var unsure = left.Where(at => !IsNew(at)).OrderByDescending(at => _now[at].Stamp.Modified).ToArray();
        var newest = _isRest == null ? 0 : Enumerable.Range(0, 6).Cast<int?>().FirstOrDefault(count => _isRest(unsure.Skip(count!.Value)));
        int[] added = _isRest == null ? left : newest is { } some ? [.. left.Where(IsNew), .. unsure.Take(some)] : [];
        return files.GroupBy(i => (_files[i].Kind, _files[i].Stamp.Modified)).SelectMany(same => Explain([.. same]));

        // 那时一定没有的。最大的几个没有挑满的，每一种扩展名都挑到了，没有见过的一定是多出来的
        bool IsNew(int at) => IsKept(at) ?? (smallest.TryGetValue(ReadExtension(_now[at]).ToString(), out var least) ? _now[at].Stamp.Size > least : _files.Length < SourceContent.MostKept);

        // 同一类、时间也一样的这几个
        IEnumerable<int> Explain(int[] same)
        {
            var (kind, stamp) = (_files[same[0]].Kind, _files[same[0]].Stamp);
            var lost = gone.Where(file => file.Kind == kind && file.Stamp.HasSameTime(stamp)).ToList();
            var there = left.Where(at => _now[at].Kind == kind).ToArray();
            var (edited, extra) = (new List<(long Then, long Now)>(), new List<long>()); // 改过、留着原来的时间的，和说不清从哪里来的
            Place(there.Where(at => _now[at].Stamp.HasSameTime(stamp)));
            var changed = added.Count(at => _now[at].Kind == kind && isStray[at] && _now[at].Stamp.Modified > stamp.Modified);
            if (newest == null || lost.Count > changed) Place(there.Where(at => isStray[at] && _now[at].Stamp.Modified < stamp.Modified));
            return [.. same.Where(IsExplained)];

            void Place(IEnumerable<int> these)
            {
                foreach (var file in these.Where(IsNew).Select(at => _now[at]).OrderByDescending(file => file.Stamp.Size))
                {
                    var size = file.Stamp.Size;
                    if (lost.FindAll(then => HasSameExtension(then, file) && size < then.Stamp.Size * 2 && size * 5 > then.Stamp.Size * 4) is { Count: > 0 } near)
                    {
                        var origin = near.MinBy(then => Math.Abs(then.Stamp.Size - size));
                        edited.Add((origin.Stamp.Size, size));
                        lost.Remove(origin);
                    }
                    else extra.Add(size);
                }
            }

            bool IsExplained(int i)
            {
                var size = _files[i].Stamp.Size;
                if (extra.Exists(other => other > size) || edited.Exists(one => Math.Min(one.Then, one.Now) < size && size < Math.Max(one.Then, one.Now))) return false;
                // 有留着原来的时间改过的，没有了的哪怕比它小，也可能才是它们原来的样子
                var unclear = lost.Count(then => HasSameExtension(then, _files[i]) && (then.Stamp.Size >= size || edited.Count > 0));
                return unclear == 0 || unclear <= changed && extra.Count == 0;
            }
        }
    }

    private bool? IsKept(int at) => _isKept == null ? true : _isKept(at);

    // 修改时间是不是它自己才有的
    private bool[] FindOwnTimes()
    {
        var order = Enumerable.Range(0, _files.Length).OrderBy(i => _files[i].Stamp.Modified).ToArray();
        var isOwn = Enumerable.Repeat(true, _files.Length).ToArray();
        foreach (var (one, other) in order.Zip(order.Skip(1)))
            if (_files[one].Stamp.HasSameTime(_files[other].Stamp)) isOwn[one] = isOwn[other] = false;
        return isOwn;
    }

    /// <summary>名字可能很长，里面什么字符都可能有，只留散列，后面接着扩展名的。挪进了子文件夹的也算没有变，Windows 上只改了大小写的也是。</summary>
    public static string HashName(string path)
    {
        var name = Path.GetFileName(path);
        return Hash(OperatingSystem.IsWindows() ? name.ToUpperInvariant() : name)[..NameLength] + Hash(Path.GetExtension(name).ToUpperInvariant())[..4];
    }

    internal static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)), 0, 4);

    private const int NameLength = 8;

    private static ReadOnlySpan<char> ReadExtension(OtherFile file) => file.Name is { Length: > NameLength } name ? name.AsSpan(NameLength) : default;

    /// <summary>名字的散列里扩展名的那一段。</summary>
    internal static string ReadExtension(string name) => name.Length > NameLength ? name[NameLength..] : "";

    private static bool HasSameExtension(OtherFile one, OtherFile other) => ReadExtension(one).SequenceEqual(ReadExtension(other));
}
