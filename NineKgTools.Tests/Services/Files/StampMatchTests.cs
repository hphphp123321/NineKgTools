using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Files;

namespace NineKgTools.Tests.Services.Files;

/// <summary>只看大小和修改时间的时候，看到的那些现在还有哪些。</summary>
public sealed class StampMatchTests
{
    private static readonly DateTime Time = new(2026, 1, 2, 3, 4, 6, DateTimeKind.Utc);

    // 用逗号隔开的几个文件，每一个是“名字:大小:第几分钟改的”
    private static OtherFile[] Read(string files) => [.. files.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(file => file.Split(':'))
        .Select(parts => OtherFile.Named(new MainFile(parts[0], new(long.Parse(parts[1]), Time.AddMinutes(double.Parse(parts[2], System.Globalization.CultureInfo.InvariantCulture))))))];

    private static string ListGone(StampMatch match, string then) => string.Join(',', then.Split(',').Where((_, i) => match.IsGone(i)).Select(file => file.Split(':')[0]));

    /// <param name="then">那时有的，最大的在最前面。</param>
    /// <param name="gone">现在没有了的，写的是那时的名字。</param>
    [Theory]
    [InlineData("a:9:1,b:8:1,c:7:1", "c:7:1,b:8:1,a:9:1", "")] // 列出来的先后不一样
    [InlineData("a:9:1,b:8:1,c:7:1", "a:9:1,b:8:2,c:6:1", "b,c")] // 改过的
    [InlineData("a:9:1,b:8:1", "a:9:1.01", "b")] // 时间差一两秒
    [InlineData("a:9:1,b:9:1,c:9:1", "x:9:1,y:9:1", "a,b,c")] // 一样长的少了一首，分不清还在的是哪一首
    [InlineData("a:9:1,b:9:1", "x:9:1", "a,b")]
    [InlineData("a:9:1,b:5:1", "x:9:1,y:9:1", "a,b")]
    [InlineData("a:9:1,b:9:1,c:9:1", "x:9:1,y:9:1,z:9:1", "")] // 一首没有少，只是一起改了名
    [InlineData("a:9:1,b:9:1,c:7:1", "x:9:1,y:9:1,z:8:3", "a,b,c")] // 说得清的只有一样长的，换成另一张也还是那么长
    [InlineData("a:9:1,b:9:1,c:7:1,d:6:1", "x:9:1,y:9:1,z:7:1,w:8:3", "d")]
    [InlineData("a:9:1,b:9:1,c:7:1,d:6:1", "x:9:1,y:7:1,z:6:1,w:8:3", "b")] // 一样长的有一首改过，不知道是哪一首，还剩一首
    [InlineData("a:9:1", "x:9:1,y:9:1", "")] // 改了名，又拷了一份
    [InlineData("a.mp3:9:1,b.mp3:8:1", "a.mp3:9:1,x.jpg:8:1", "b.mp3")] // 封面不能顶替歌
    [InlineData("a.mp3:9:1,b.mp3:8:1", "x.mp3:8:1,y.jpg:9:9", "a.mp3,b.mp3")]
    [InlineData("a:9:1,b:8:1,c:7:1", "x:9:1,y:8:1,z:7:1", "")] // 一起改了名
    [InlineData("a:9:1,b:8:1,c:7:1", "x:10:1,y:8:1,z:7:1", "a")] // 一起改了名，最大的那一首又改过标签
    [InlineData("a:9:1,b:8:1,c:7:1", "x:10:1,y:9:1,z:8:1", "a,b,c")] // 名字都不一样的另一张，每一首正好和旁边那一首原来一样长
    [InlineData("a:9:1,b:8:1,c:7:1", "a:10:1,b:9:1,c:8:1", "a,b,c")] // 同上，名字一样
    [InlineData("a:9:1,b:8:1,c:7:1", "a:8:1,b:7:1", "a,b,c")] // 删掉了最大的那一首，后面的重新编过号，也可能是换成了少一首的另一张
    [InlineData("a:9:1,b:8:1,c:7:1", "a:6:1,b:9:1,c:8:1,d:7:1", "")] // 前面补上一首，后面的重新编过号
    [InlineData("a:9:1,b:8:1,c:7:1", "a:10:1,b:9:1,c:8:1,d:7:1", "a,b,c")] // 补上的比哪一首都长，也可能是换成了多一首的另一张
    [InlineData("a:9:1,b:8:1,c:7:1", "a:8:1,b:7:1,c:6:1", "a,b,c")] // 每一首都短了一点。也可能是删掉最大的那一首、又补上一首，都是同一个时间的说不清
    [InlineData("a:9:1,b:8:1,c:7:1", "x:8:1,y:7:1,z:6:1", "a,b,c")] // 同上，名字也都不一样
    [InlineData("a:90:1,b:70:1,c:50:1,d:30:1", "a:90:1,b:71:1,c:30:1,d:50:1", "b")] // 改过一首的标签，又有两首换了编号
    [InlineData("a:90:1,b:70:1,c:50:1,d:30:1", "x:91:1,y:71:1,z:50:1,w:30:1", "a,b")] // 改过两首的标签，又一起改了名
    [InlineData("a:60:1,b:50:1,c:40:1", "x:80:1,y:50:1,z:40:1", "a")] // 最大的那一首补了封面，留着原来的时间
    [InlineData("a:60:1,b:50:1,c:40:1", "x:130:1,y:50:1,z:40:1", "a,b,c")] // 大了一倍多，不像是补了封面
    [InlineData("a:90:1,b:70:1,c:50:1,d:30:1", "x:90:1,y:50:1,z:40:1,w:30:1", "b")] // 删掉一首、又补上一首，一起改了名：次序没有错开的占一大半，都算
    [InlineData("a:9:1,b:8:2,c:7:3", "a:8:2,b:7:3", "a")] // 时间各不相同的看得出来
    [InlineData("a:9:1,b:8:2,c:7:3", "a:8:2,b:7:3,c:6:4", "a")]
    [InlineData("a:9:1,b:8:2,c:7:3", "x:10:1,y:9:1,z:8:2,w:6:5", "c")] // 时间各不相同的，改过名字、又有别的也不要紧
    [InlineData("a:9:1,b:8:2,c:7:2", "x:10:1,y:9:1,z:8:2,w:6:5", "c")] // 有两首是同一个时间的，没有多出来那个时间的
    [InlineData("a:9:1,b:8:2,c:7:2", "x:10:1,y:9:1,z:8:2,w:9:2", "b,c")]
    [InlineData("a:9:1,b:8:1,c:7:1", "a:8:1,b:7:1,c:6:9", "a")] // 删掉了最大的那一首，后来又补上一首
    [InlineData("a:9:1,b:8:1,c:7:1", "x:8:1,y:7:1,z:9:9", "a")] // 最大的那一首改过标签，时间是新的
    [InlineData("a:9:5,b:8:5,c:7:5", "x:8:5,y:7:5,z:8:1", "a")] // 换成了另外下载的一首，留着它自己以前的时间
    [InlineData("a:9:5,b:8:5,c:7:5", "x:10:1,y:9:5,z:8:5", "a,b,c")] // 每一首都长了一点，最长的那一首时间更早
    [InlineData("a:9:5,b:5:5,c:2:5", "x:20:1,y:9:5,z:5:5", "a,b,c")]
    [InlineData("a:90:5,b:89:5,c:88:5", "x:89:5,y:88:5,z:87:1", "a,b,c")] // 每一首都短了一点，最短的那一首时间更早
    [InlineData("a:9:5,b:8:5,c:7:5", "x:10:1,y:9:5,z:8:5,w:7:5", "")] // 一首没有少，放进来一首以前下载的
    [InlineData("a:90:5,b:80:5,c:70:5", "x:100:1,y:90:5,z:80:5,w:75:9", "c")] // 改过最短的一首，又放进来一首以前下载的
    [InlineData("a:90:1,b:80:1,c:70:9,d:60:9,e:50:9", "x:91:1,y:80:1,z:70:9,w:60:9", "a,e")] // 两张碟先后解开的，一张改过一首的标签、留着原来的时间，另一张删掉了最短的
    [InlineData("a:90:1,b:80:1,c:70:1,d:60:9,e:50:9", "x:80:1,y:70:1,z:61:9,w:50:9", "a,b,c,d,e")] // 一张删掉了最长的，另一张改过标签的抵不了它
    [InlineData("a:9:1,b:8:1,c:7:1,d:6:1", "x:7:1,y:6:1,z:5:9", "a,b,c,d")] // 少了两首，补上的只有一首
    [InlineData("a:9:1,b:8:1,c:7:1", "x:8:1,y:7:1,z:6:1,w:5:9", "a,b,c")] // 每一首都短了一点，后来又放进来一首
    [InlineData("a:90:1,b:80:1", "x:90:1,y:95:5", "b")] // 小的那一首加了封面，比大的还大了
    [InlineData("a:140:1,b:9:1,c:8:1,d:7:1", "b:10:1,c:9:1,d:8:1", "a,b,c,d")] // 特别大的那一首没有了，别的都长了一点
    [InlineData("1.jpg:9:1,2.jpg:8:1,3.jpg:7:1", "1.webp:10:1,2.webp:9:1,3.webp:8:1", "1.jpg,2.jpg,3.jpg")] // 换成了另一种格式的另一套
    [InlineData("1.jpg:90:1,2.jpg:80:1,3.jpg:70:1", "封面.png:95:1,内页 1.jpg:90:1,内页 2.jpg:80:1", "1.jpg,2.jpg,3.jpg")] // 另一套里最大的那一张是别的格式
    [InlineData("合集.mp3:92:1,1.mp3:90:1,2.mp3:80:1,3.mp3:70:1", "1.mp3:91:1,2.mp3:90:1,3.mp3:80:1", "合集.mp3,1.mp3,2.mp3,3.mp3")] // 稍长一点的合集没有了，别的都长了一点
    [InlineData("1.jpg:90:1,2.jpg:80:1,3.jpg:70:1", "x.png:99:1,y.jpg:80:1,z.jpg:70:1", "1.jpg,2.jpg,3.jpg")]
    [InlineData("1.png:93:1,2.jpg:90:1,3.jpg:87:1", "1.jpg:92:1,2.jpg:90:1,3.jpg:87:1", "1.png")] // 名字没有变的两张还在，另存过的那一张不管
    [InlineData("1.png:93:1,2.jpg:90:1,3.jpg:87:1", "x.jpg:92:1,y.jpg:90:1,z.jpg:87:1", "1.png,2.jpg,3.jpg")] // 别的格式的抵不了
    [InlineData("a.flac:90:1,b.flac:80:1,a.mp3:30:1,b.mp3:20:1", "x.mp3:30:1,y.mp3:20:1", "a.flac,b.flac")] // 删掉了不要的格式
    [InlineData("a.mp3:90:1,b.mp3:80:1,c.mp3:70:1", "x.mp3:80:1,y.mp3:70:1,z.mp3:91:5,封面.jpg:300:1", "a.mp3")] // 封面不是歌，多出来不要紧
    [InlineData("1.jpg:9:1,2.jpg:8:1", "1.jpeg:9:1,2.jpeg:8:1", "")] // 只改了扩展名的写法
    [InlineData("1.jpg:90:1,2.jpg:80:1,3.jpg:70:1", "x.png:95:5,y.jpg:80:1,z.jpg:70:1", "1.jpg")] // 有一张另存成了别的格式
    [InlineData("a:9:1.001,b:8:2.001", "x:9:1,y:8:2,z:6:5", "")] // 拷到只精确到两秒的盘上，又改了名、补上一首
    [InlineData("a.exe:99:1,b.exe:98:1,1.png:9:1,2.png:8:1", "1.png:11:1,2.png:10:1,3.png:9:1,4.png:8:1", "a.exe,b.exe,1.png,2.png")] // 没有了两个程序，图片正好错开两位，不能拿它们来凑
    [InlineData("a.exe:11:1,1.png:9:1,2.png:8:1", "1.png:10:1,2.png:9:1,3.png:8:1", "a.exe,1.png,2.png")]
    [InlineData("a.exe:99:5,1.png:9:5,2.png:8:5", "x.png:9:5,y.png:8:5,z.png:10:1", "a.exe")] // 删掉了一个程序，又放进来一张以前的图片
    [InlineData("a.exe:99:1,b.exe:98:1,1.png:9:1,2.png:8:1", "x.png:9:1,y.png:8:1,新的.exe:97:1", "a.exe,b.exe")] // 程序更新过，图片一起改了名
    [InlineData("1.mp3:9:1,2.mp3:8:1,3.mp3:7:1,播放器.zip:90:1", "1.mp3:10:1,2.mp3:9:1,3.mp3:8:1,新的 播放器.zip:90:1", "1.mp3,2.mp3,3.mp3")] // 歌全换了，旁边很大的附件只是改了名
    [InlineData("广告.bmp:12:1,1.bmp:9:1,2.bmp:9:1,3.bmp:9:1", "x.bmp:12:1,y.bmp:9:1,z.bmp:9:1", "广告.bmp,1.bmp,2.bmp,3.bmp")] // 每一页都一样大，两部里一样的只有广告
    [InlineData("广告.bmp:12:1,1.bmp:9:1,2.bmp:9:1,3.bmp:9:1", "x.bmp:12:1,y.bmp:9:1,z.bmp:9:1,w.bmp:10:5", "3.bmp")] // 有一页改过
    [InlineData("1.bmp:9:1,2.bmp:9:1", "x.bmp:9:1,y.bmp:8:5", "1.bmp,2.bmp")] // 说得清的一个都没有
    [InlineData("1.bmp:9:1,2.bmp:9:1,3.bmp:9:1,4.bmp:5:1,5.bmp:4:1", "x.bmp:9:1,y.bmp:9:1,z.bmp:9:1,w.bmp:6:1,v.bmp:5:1", "1.bmp,2.bmp,3.bmp,4.bmp,5.bmp")] // 说得清的两页都换过
    [InlineData("a:9:1,b:8:1", "", "a,b")]
    public void FilesUnderOtherNames_CountWhenTheirTimesOrNamesExplainIt(string then, string now, string gone)
    {
        var (files, there) = (Read(then), Read(now));
        var match = new StampMatch(files, there);
        match.FindByStamp((_, _) => true);
        Assert.Equal(gone, ListGone(match, then));
        Assert.Equal(there.Length - files.Length + match.Gone.Count(), match.Left.Count());
    }

    /// <summary>
    /// 十首以外的合起来记着，看不出有哪些。最长的那一首后来改过标签、又一起改了名的，剩下的正好是合起来记着的那些，就都还在；剩下的不是了的说不清，可能每一首都换成了短一点的。
    /// 比最大的几个都大的，那时要是就有，早就挑进来了，所以说得清是多出来的。
    /// </summary>
    /// <param name="rest">合起来记着的那些各有多大。</param>
    [Theory]
    [InlineData("a:9:1,b:8:1", "x:8:1,y:7:1,z:10:5", "7", "a")]
    [InlineData("a:9:1,b:8:1", "x:8:1,y:7:3,z:10:5", "7", "a")] // 两张碟先后解开的，时间本来就不一样
    [InlineData("a:9:1,b:8:1", "x:8:1,y:7:1,z:10:5", "6", "a,b")]
    [InlineData("a:9:1,b:8:1,c:7:1", "x:7:1,y:6:1,z:10:5,w:11:6", "6", "a,b")] // 改过两首
    [InlineData("a:9:1,b:8:1,c:7:1", "x:7:1,y:6:1,z:10:5", "6", "a,b,c")]
    [InlineData("a:9:1,b:8:1,c:7:1", "x:7:1,y:6:1,z:5:9,w:4:6", "6", "a,b")] // 补上的比哪一首都短，看不出是不是本来就有的
    [InlineData("a:9:1,b:8:1,c:7:1", "x:7:1,y:6:1,z:5:9", "6", "a,b,c")]
    [InlineData("a:9:5,b:8:5,c:7:5", "x:8:5,y:7:5,z:2:3,w:1:1", "1", "a,b,c")] // 多出来的时间更早，抵不了
    [InlineData("a:9:5,b:8:5", "x:10:1,y:9:5,z:8:5,w:7:5", "7,6", "a,b")] // 每一首都长了一点，最长的那一首时间更早
    [InlineData("a:9:5,b:8:5", "x:10:1,y:9:5,z:8:5,w:7:5,v:6:5", "7,6", "")] // 一首没有少，放进来一首以前下载的
    [InlineData("a:9:1,b:9:1", "x:9:1,y:9:1,z:9:1,w:9:1", "9,9", "")]
    [InlineData("a:9:1,b:9:1", "x:9:1,y:9:1,z:9:1,w:8:1", "9,9", "a,b")]
    [InlineData("a:9:1,b:8:1", "x:9:1,y:8:1,z:7:1,w:6:1", "5,4", "")] // 最大的几个都在，别的换过几个不要紧
    [InlineData("a:9:1,b:8:1", "x:10:1,y:9:1,z:8:1,w:7:1", "7", "a,b")]
    [InlineData("a.mp3:90:1,b.mp3:80:1", "x.flac:95:1,y.mp3:90:1,z.mp3:80:1,w.mp3:70:1", "70,60", "a.mp3,b.mp3")]
    public void FilesRecordedTogether_AreOnlyComparedAsAWhole(string then, string now, string rest, string gone)
    {
        var there = Read(now);
        var match = new StampMatch(Read(then), there, _ => null, left => string.Join(',', left.Select(at => there[at].Stamp.Size).OrderDescending()) == rest);
        match.FindByStamp((_, _) => true);
        Assert.Equal(gone, ListGone(match, then));
    }

    /// <summary>链接、校验文件这些本来就不记，旁边有一个，不能当作是多出来的，也不能用来抵没有了的。</summary>
    [Theory]
    [InlineData("x.zip:95:9,y.zip:80:1,z.zip:70:1,下载地址.url:2:1", "1.zip")]
    [InlineData("x.zip:80:1,y.zip:70:1,下载地址.url:2:9", "1.zip,2.zip,3.zip")]
    public void FilesThatAreNeverRecorded_AreNotTakenForNewOnes(string now, string gone)
    {
        const string then = "1.zip:90:1,2.zip:80:1,3.zip:70:1";
        var match = new StampMatch(Read(then), Read(now), at => !now.Split(',')[at].Contains(".url"));
        match.FindByStamp((_, _) => true);
        Assert.Equal(gone, ListGone(match, then));
    }

    /// <summary>最大的几个已经挑满了，别的格式就算没有记着，那时也可能有，和别的合起来记着，不能当作是多出来的。整套换成了那种格式、每一个都长了一点的，也就看不出多了什么，所以换了格式的不算还在。</summary>
    [Fact]
    public void FormatThatWasNotRecorded_MayHaveBeenThereWhenTheListWasFull()
    {
        const string cover = "x.wav:500:1";
        var songs = Enumerable.Range(1, 30).Select(i => $"{i}.mp3:{100 - i}:1").ToArray();
        foreach (var isFull in new[] { true, false })
        {
            var then = string.Join(',', isFull ? songs : songs[..10]);
            var match = new StampMatch(Read(then), Read(cover + ",新 " + then.Replace(",", ",新 ")), _ => null, _ => false);
            match.FindByStamp((_, _) => true);
            Assert.Equal(isFull ? "" : string.Join(',', songs[..10].Select(song => song.Split(':')[0])), ListGone(match, then));
        }
        var other = new StampMatch(Read(string.Join(',', songs)), Read(string.Join(',', Enumerable.Range(1, 30).Select(i => $"{i}.flac:{101 - i}:1"))), _ => null, _ => false);
        other.FindByStamp((_, _) => true);
        Assert.Equal(30, other.Gone.Count());
    }

    /// <summary>一样大、时间只差两秒的几个（分卷压缩包在 FAT 上就是这样），一点不差的先对上，不然前面的占了后面的，最后一个就找不到了。</summary>
    [Fact]
    public void FilesTwoSecondsApart_AreAllFound()
    {
        OtherFile File(string name, int seconds) => OtherFile.Named(new MainFile(name, new(9, Time.AddSeconds(seconds))));
        var match = new StampMatch([File("a", 0), File("b", 2), File("c", 4)], [File("x", 2), File("y", 4), File("z", 0)]);
        match.FindAlike((_, _) => true);
        Assert.Empty(match.Gone);
    }

    /// <summary>标识说得清是另一个的，大小和时间一样也不是它。</summary>
    [Fact]
    public void FileWhoseIdentitySaysOtherwise_IsNotTaken()
    {
        const string files = "a:9:1,b:9:1";
        var match = new StampMatch(Read(files), Read(files));
        match.FindAlike((i, at) => i == 0 && at == 1);
        Assert.Equal((1, "b"), (match.Gone.Count(), ListGone(match, files)));
        Assert.Equal([0], match.Left);
    }
}
