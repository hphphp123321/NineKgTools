using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Media.Source;

namespace NineKgTools.Core.Services.Files;

/// <summary>
/// 代表作品的（一段广告、一张封面）说明不了是哪一部，旁边的没有了多少、又有了多少，是不是换成了另一部，见 <see cref="SeenFile.HasBodyBeside(string)"/>。都是一共多大。
/// </summary>
/// <param name="kept">代表作品的同一类，还在的。</param>
/// <param name="body">旁边的每一类，那时有多大。</param>
/// <param name="gone">上面这些里没有了的。</param>
/// <param name="added">每一类又有了的，那时没有的种类也在里面。</param>
/// <param name="more">另外多出来的：代表作品的同一类，图片和很短的文字。图片只多了几张的是封面，不算。</param>
/// <param name="covers">上面没有算的那几张。</param>
/// <param name="replacements">代表作品的同一类又有了几个。</param>
internal sealed class BodyChange(long kept, IReadOnlyDictionary<TopCategory, long> body, IReadOnlyDictionary<TopCategory, long> gone, IReadOnlyDictionary<TopCategory, long> added, long more, long covers = 0, int replacements = 0)
{
    /// <summary>
    /// 旁边的大部分都还在，代表作品的不见了也还是那一部：那段广告删掉了，封面换了一张，又补上一话。又有了的连同封面不到还在的一半，压缩包不算还在的，它可能是每一部里都一样的工具，旁边只有它的时候一点新的都不能有。
    /// 代表作品的最多又有了一个：三张画都换掉了的，旁边的可能是每一部里都一样的说明。
    /// </summary>
    public bool IsKept()
    {
        var (all, lost) = (body.Values.Sum(), gone.Values.Sum());
        return replacements <= 1 && lost * 2 <= all && (added.Values.Sum() + more + covers) * 2 <= all - lost - body.GetValueOrDefault(TopCategory.Unknown) + gone.GetValueOrDefault(TopCategory.Unknown);
    }

    /// <summary>
    /// 换成了另一部。旁边的大部分没有了，又有了同一类的就是，不管多大。压缩包解开之后，里面放着的小压缩包也会露出来，不到原来十分之一的不算。
    /// 换成别的种类的，看剩下没有动的和换上来的哪个多：换上来的超过剩下的一半就是，几首歌旁边的台本删掉了，再放进来几张扫描图、补上一首，歌还是大头，只是整理过。不到一篇说明那么大的不算。没有别的，是删掉了。
    /// 压缩包不算剩下的：它和小说、歌放在一起时多半是附赠的工具，每一部里都一样。没有了的差不多都是压缩包的，是解开了。
    /// </summary>
    public bool IsReplaced()
    {
        var (all, lost) = (body.Values.Sum(), gone.Values.Sum());
        if (lost * 2 > all && gone.Any(kind => added.GetValueOrDefault(kind.Key) is var again && (kind.Key == TopCategory.Unknown ? again * 10 > kind.Value : again > 0))) return true;
        var (archives, unpacked) = (body.GetValueOrDefault(TopCategory.Unknown), gone.GetValueOrDefault(TopCategory.Unknown));
        if ((lost - unpacked) * 2 <= all - archives || (lost - unpacked) * 10 <= lost) return false;
        var fresh = added.Values.Sum() + more;
        return fresh > SourceContent.Short && fresh * 2 > kept + all - archives - lost + unpacked;
    }
}
