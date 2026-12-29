using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Files;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>识别的时候还没有写完，之后再看一次：记下的那些都还在、只是写长了的，才能换成现在的样子，见 <see cref="SeenFile.HasOnlyGrown"/>。</summary>
public sealed class GrownContentTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("ninekg-grown-");
    private readonly Dictionary<string, string?> _identities = []; // 相对路径，和它现在是哪一个
    private string? _place = Of(1); // 文件夹自己是哪一个
    private DateTime _time = DateTime.UtcNow.AddHours(-1);

    public void Dispose() => _folder.Delete(recursive: true);

    private static string Of(int number) => $"linux:1:{number:x}:5f5e100:{number:x}";

    private void Put(string name, int size, int? number)
    {
        File.WriteAllBytes(Path.Combine(_folder.FullName, name), new byte[size]);
        File.SetLastWriteTimeUtc(Path.Combine(_folder.FullName, name), _time = _time.AddSeconds(10));
        _identities[name] = number is { } n ? Of(n) : null;
    }

    private FoundFile Inspect(string path) => path == _folder.FullName ? new(PathState.Present, IsFolder: true, _place)
        : new(File.Exists(path) ? PathState.Present : PathState.Missing, IsFolder: false, _identities.GetValueOrDefault(Path.GetFileName(path)));

    /// <summary>识别时看到的样子。</summary>
    private string Remember() => new MediaSource(_folder.FullName).Content! is var content
        ? SeenFile.Describe(_place, content with { MainFiles = content.MainFiles.Select(file => file with { Identity = _identities[file.Path] }).ToArray() })! : "";

    private bool HasOnlyGrown(string seen) => SeenFile.HasOnlyGrown(seen, _place, _folder.FullName, Inspect);

    private void Rename(string name, string to)
    {
        File.Move(Path.Combine(_folder.FullName, name), Path.Combine(_folder.FullName, to));
        (_identities[to], _identities[name]) = (_identities[name], null);
    }

    /// <summary>01 是最大的一首，02 只写了一半。识别之后又变成了各种样子。</summary>
    [Theory]
    [InlineData("nothing", true)]
    [InlineData("rest written, another added", true)]
    [InlineData("rest written, and it is the largest now", true)]
    [InlineData("largest was the half", true)]
    [InlineData("rest written, then renamed", true)]
    [InlineData("largest was the half, then renamed", true)]
    [InlineData("progress file deleted", true)] // 下载工具自己放的，很小
    [InlineData("half replaced by a longer one", false)]
    [InlineData("half became shorter", false)]
    [InlineData("half deleted", false)]
    [InlineData("half deleted, another one added", false)]
    [InlineData("largest replaced by a longer one", false)]
    [InlineData("largest became shorter", false)]
    [InlineData("largest deleted", false)]
    [InlineData("another folder with the same files", false)]
    public void Album_IsStillTheSameOnlyIfWhatWasSeenIsStillThere(string what, bool expected)
    {
        Put("01.mp3", what.StartsWith("largest was") ? 2000 : 1000, 1);
        Put("02.mp3", 500, 2);
        if (what.StartsWith("progress")) Put("进度.mp3", 5, 9);
        var seen = Remember();
        if (what.StartsWith("progress")) File.Delete(Path.Combine(_folder.FullName, "进度.mp3"));
        if (what.StartsWith("rest written")) Put("02.mp3", what.EndsWith("now") ? 1500 : 900, 2);
        if (what.EndsWith("added")) Put("03.mp3", 700, 3);
        if (what.StartsWith("largest was")) Put("01.mp3", 5000, 1);
        if (what.EndsWith("renamed")) Rename(what.StartsWith("rest") ? "02.mp3" : "01.mp3", "完整的.mp3");
        if (what == "half replaced by a longer one") Put("02.mp3", 900, 4);
        if (what == "half became shorter") Put("02.mp3", 400, 2);
        if (what.StartsWith("half deleted")) File.Delete(Path.Combine(_folder.FullName, "02.mp3"));
        if (what == "largest replaced by a longer one") Put("01.mp3", 1200, 4);
        if (what == "largest became shorter") Put("01.mp3", 900, 1);
        if (what == "largest deleted") File.Delete(Path.Combine(_folder.FullName, "01.mp3"));
        if (what.StartsWith("another folder")) (_place, _identities["01.mp3"], _identities["02.mp3"]) = (Of(5), Of(6), Of(7));
        Assert.Equal(expected, HasOnlyGrown(seen));
    }

    /// <summary>存储不提供标识时，变过的证明不了还是它。没有变过、只是又放进来了几首的不用证明。</summary>
    [Theory]
    [InlineData("another added", true)]
    [InlineData("half written on", false)]
    [InlineData("largest written on", false)]
    public void AlbumWithoutIdentities_IsOnlyTheSameIfNothingChanged(string what, bool expected)
    {
        _place = null;
        Put("01.mp3", 1000, null);
        Put("02.mp3", 500, null);
        var seen = Remember();
        if (what == "another added") Put("03.mp3", 700, null);
        if (what == "half written on") Put("02.mp3", 900, null);
        if (what == "largest written on") Put("01.mp3", 1200, null);
        Assert.Equal(expected, HasOnlyGrown(seen));
    }

    /// <summary>几首一起往里写，识别的时候各写了一些，之后都写完了。少了哪一首都看得出来，换上来的正好一样长也不行。</summary>
    [Fact]
    public void SeveralHalves_AreAllAccountedFor()
    {
        foreach (var (name, size) in new[] { ("01.mp3", 1000), ("02.mp3", 300), ("03.mp3", 500) }) Put(name, size, name[1] - '0');
        var seen = Remember();
        Put("02.mp3", 1100, 2);
        Put("03.mp3", 600, 3);
        Assert.True(HasOnlyGrown(seen));
        File.Delete(Path.Combine(_folder.FullName, "03.mp3"));
        Assert.False(HasOnlyGrown(seen));
        Put("03.mp3", 500, 4);
        Assert.False(HasOnlyGrown(seen));
    }

    /// <summary>记下的只有最大的十首。那时还很短、没有记下的那一首后来写长了，不能替删掉的那一首抵账。</summary>
    [Fact]
    public void SongThatWasNotRecorded_DoesNotStandInForOneThatWas()
    {
        for (var i = 1; i <= 10; i++) Put($"{i:00}.mp3", 1000 + i, i);
        Put("11.mp3", 10, 11);
        var seen = Remember();
        Put("11.mp3", 5000, 11);
        Assert.True(HasOnlyGrown(seen));
        File.Delete(Path.Combine(_folder.FullName, "05.mp3"));
        Assert.False(HasOnlyGrown(seen));
    }

    /// <summary>从磁盘上读的时候，记下的每一首都有自己的标识，不只是最大的那一首。</summary>
    [Fact]
    public async Task EverySongThatIsRecorded_HasItsOwnIdentity()
    {
        void Write(string name, int size)
        {
            using var file = new FileStream(Path.Combine(_folder.FullName, name), FileMode.OpenOrCreate);
            file.SetLength(size);
        }
        for (var i = 1; i <= 12; i++) Write($"{i:00}.mp3", 1000 + i);
        var storage = new StorageProbe();
        bool Check(string? seen) => SeenFile.HasOnlyGrown(seen, storage.Identify(_folder.FullName), _folder.FullName, storage.Inspect);
        var seen = await storage.SeeAsync(_folder.FullName, default);
        foreach (var name in new[] { "11.mp3", "12.mp3" }) Write(name, 3000);
        Assert.Equal(FileIdentity.IsProof(storage.Identify(_folder.FullName)), Check(seen)); // FAT 和 exFAT 的标识证明不了
        File.Delete(Path.Combine(_folder.FullName, "11.mp3"));
        Assert.False(Check(seen));
    }

    /// <summary>
    /// 三首里有两首一样长，时间也可能一样。没有变过的那一首是它自己，不能替另一首抵账。
    /// </summary>
    [Theory]
    [InlineData("02 deleted", false)]
    [InlineData("02 deleted, written at the same time as 03", false)]
    [InlineData("02 replaced", false)]
    [InlineData("02 replaced by an older one", false)]
    [InlineData("02 replaced by a copy of it", false)]
    [InlineData("02 deleted, 03 written on", false)]
    [InlineData("02 replaced, 03 written on", false)]
    [InlineData("02 written on", true)]
    [InlineData("02 written on, begun at the same time as 03", true)]
    [InlineData("02 and 03 written on", true)]
    [InlineData("02 written on, then renamed", true)]
    public void SongOfTheSameLength_DoesNotStandInForAnother(string what, bool expected)
    {
        Put("01.mp3", 1000, 1);
        Put("02.mp3", 500, 2);
        Put("03.mp3", 500, 3);
        if (what.Contains("same time")) File.SetLastWriteTimeUtc(Path.Combine(_folder.FullName, "03.mp3"), _time.AddSeconds(-10));
        var (seen, second) = (Remember(), Path.Combine(_folder.FullName, "02.mp3"));
        if (what.StartsWith("02 deleted")) File.Delete(second);
        if (what.StartsWith("02 replaced")) Put("02.mp3", 500, 4);
        if (what.EndsWith("older one")) File.SetLastWriteTimeUtc(second, _time.AddDays(-1));
        if (what.EndsWith("copy of it")) File.SetLastWriteTimeUtc(second, _time.AddSeconds(-20));
        if (what.StartsWith("02 written on") || what.StartsWith("02 and 03")) Put("02.mp3", 800, 2);
        if (what.EndsWith("03 written on")) Put("03.mp3", 800, 3);
        if (what.EndsWith("renamed")) Rename("02.mp3", "完整的.mp3");
        Assert.Equal(expected, HasOnlyGrown(seen));
    }

    /// <summary>最大的有两首，大小和时间都一样。少了一首的，剩下的那一首也只能算一首。</summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void LargestSong_DoesNotStandInForItsTwin(bool isDeleted, bool expected)
    {
        foreach (var (name, number) in new[] { ("01.mp3", 1), ("02.mp3", 2) })
        {
            Put(name, 1000, number);
            File.SetLastWriteTimeUtc(Path.Combine(_folder.FullName, name), _time = _time.AddSeconds(-10));
        }
        var seen = Remember();
        if (isDeleted) File.Delete(Path.Combine(_folder.FullName, "02.mp3"));
        Put("说明.txt", 500, 3);
        Assert.Equal(expected, HasOnlyGrown(seen));
    }

    /// <summary>二十首的专辑，记下的只有最大的十首。后来放进来的把它们挤出了前十，它们还在，不能当成没有了。</summary>
    [Fact]
    public void LargerSongsAddedLater_DoNotHideTheOnesThatWereSeen()
    {
        for (var i = 1; i <= 10; i++) Put($"{i:00}.mp3", 1000 + i, i);
        var seen = Remember();
        for (var i = 11; i <= 20; i++) Put($"{i}.mp3", 5000 + i, i);
        Assert.True(HasOnlyGrown(seen));
    }

    /// <summary>一千多张差不多大的图片，识别的时候只写了一半的那一张，写完之后比别的都小，一张张看过去才找得到。</summary>
    [Fact]
    public void HalfPictureAmongManyOthers_IsFound()
    {
        for (var i = 1; i <= 3; i++) Put($"{i}.jpg", 3000 + i, i);
        Put("一半.jpg", 1000, 4);
        var seen = Remember();
        Put("一半.jpg", 2500, 4);
        for (var i = 5; i <= 1100; i++) Put($"{i}.jpg", 3000 + i % 100, i);
        Assert.True(HasOnlyGrown(seen));
    }

    /// <summary>存储很慢，图又很多，一张张看过去要很久。还在往下看的不能当作没有答复。</summary>
    [Fact]
    public async Task PicturesOnASlowStorage_AreLookedAtOneByOne()
    {
        for (var i = 1; i <= 3; i++) Put($"{i}.jpg", 3000 + i, i);
        Put("一半.jpg", 1000, 4);
        var seen = Remember();
        Put("一半.jpg", 2500, 4);
        for (var i = 5; i <= 300; i++) Put($"{i}.jpg", 3000 + i, i);
        var storage = new StorageProbe { ListLimit = TimeSpan.FromSeconds(1) };
        Assert.Equal((true, true), await storage.ListAsync(_folder.FullName, () => SeenFile.HasOnlyGrown(seen, _place, _folder.FullName, path =>
        {
            Thread.Sleep(10);
            return Inspect(path);
        })));
    }

    /// <summary>用户点了识别的文件夹里换了一个小文件，大部分都还在就够了。里面可能有几千个，不能一个个去看，网络盘上要好几分钟。</summary>
    [Fact]
    public void BigFolder_IsNotLookedAtOneByOneWhenMostOfItIsStillThere()
    {
        for (var i = 1; i <= 1000; i++) Put($"{i}.jpg", 3000 + i % 100, i);
        Put("缩略图.png", 10, 1001);
        var (seen, looks) = (Remember(), 0);
        Put("缩略图.png", 12, 1002);
        Assert.True(SeenFile.HasStayed(seen, print: null, _place, _folder.FullName, path =>
        {
            looks++;
            return Inspect(path);
        }, isFirm: true));
        Assert.InRange(looks, 1, 50);
    }

    [Theory]
    [InlineData(1500, 1, true)]
    [InlineData(1000, 1, true)]
    [InlineData(900, 1, false)] // 变短了
    [InlineData(1500, 2, false)] // 是另一个
    [InlineData(1500, null, false)] // 不知道是哪一个
    public void SingleFile_HasToBeProvenAndNotShorter(int size, int? number, bool expected)
    {
        Put("歌.mp3", 1000, 1);
        var path = Path.Combine(_folder.FullName, "歌.mp3");
        var seen = SeenFile.Describe(Of(1), new MediaSource(path).Content);
        Put("歌.mp3", size, number);
        Assert.Equal(expected, SeenFile.HasOnlyGrown(seen, _identities["歌.mp3"], path, Inspect));
    }

    /// <summary>来源上记着的，和草稿里识别时看到的不一样，入库时用记得准的那一份。两份都不全对的，看哪一份说的还在的多。</summary>
    [Theory]
    [InlineData("half", "whole", true)]
    [InlineData("whole", "half", false)]
    [InlineData("half", "half", false)] // 一样的不用换
    [InlineData("three songs", "whole", true)] // 前三首都还在，也不如全部的
    [InlineData("cover", "whole", true)] // 类别也不一样，扫描图比歌还大
    [InlineData("whole", "cover", false)]
    [InlineData("without cover", "whole", true)] // 歌一样，一共的大小更接近
    [InlineData("old version", "half", true)] // 换过版本，以前的那一份一共的大小碰巧更接近
    public void RecordThatFitsBetter_IsTheOneToKeep(string draft, string recorded, bool isBetter)
    {
        var (seen, cover, elsewhere) = (new Dictionary<string, string>(), Path.Combine(_folder.FullName, "00.jpg"), _folder.FullName + ".jpg");
        Put("00.jpg", 9000, 9);
        seen["cover"] = Remember();
        File.Move(cover, elsewhere);
        Put("01.mp3", 14000, 8);
        seen["old version"] = Remember();
        Put("01.mp3", 1000, 1);
        Put("02.mp3", 50, 2);
        seen["half"] = Remember();
        for (var i = 2; i <= 3; i++) Put($"0{i}.mp3", 1000 + i, i);
        seen["three songs"] = Remember();
        for (var i = 4; i <= 6; i++) Put($"0{i}.mp3", 1000 + i, i);
        seen["without cover"] = Remember();
        File.Move(elsewhere, cover);
        seen["whole"] = Remember();
        Assert.Equal(isBetter, SeenFile.IsMoreAccurate(seen[recorded], seen[draft], new(_folder.FullName, isFolder: true)));
    }

    /// <summary>换过内容的，看放着它的还是不是登记时的那个文件夹。设备号每次挂载都可能不一样，也会给另一块盘用，不看。</summary>
    [Theory]
    [InlineData("linux:1:a:5:0 linux:1:2:1:0", "linux:7:b:6:0 linux:7:2:1:0", true)]
    [InlineData("linux:1:a:5:0 linux:1:2:1:0", "linux:1:b:6:0 linux:1:2:3:0", false)] // 另一块盘的根目录，编号一样，创建时间不一样
    [InlineData("linux:1:a:5:0 ", "linux:1:b:6:0 linux:1:2:1:0", null)] // 登记时不知道
    [InlineData("linux:1:a:5:0 linux:1:2:1:0", "linux:1:b:6:0 ", null)]
    [InlineData("linux:9:a:5:0 linux:1:2:1:0", "linux:1:b:6:0 linux:1:2:1:0", null)] // 它自己就是一个挂载点，存储断开了
    [InlineData("linux:1:a:5:0 linux:1:2:1:0", "linux:9:b:6:0 linux:1:2:1:0", null)]
    [InlineData("win:1:50000:5 win:1:20000:1", "win:1:60000:6 win:1:20000:3", true)] // NTFS 上创建时间会变
    [InlineData("win:1:50000:5 win:1:20000:1", "win:1:60000:6 win:1:30000:1", false)] // 同一个卷上换成了另一个文件夹
    [InlineData("win:1:5:5 win:1:2:1", "win:1:6:6 win:1:2:3", true)] // Samba 上往文件夹里放东西，它的创建时间就变了
    [InlineData("win:1:5:5 win:1:2:1", "win:1:6:6 win:1:3:3", false)]
    [InlineData("win:1:5:5 ", "win:1:6:6 ", true)] // exFAT 的根目录没有标识
    [InlineData("win:1:5:5 win:1:2:1", "win:2:6:6 win:2:3:1", false)]
    public void Place_IsTheSameIfTheFolderIs(string then, string now, bool? expected)
    {
        static (string File, string? Folder) Read(string text) => text.Split(' ') is [var file, var folder] ? (file, folder.Length > 0 ? folder : null) : default;
        var (before, after) = (Read(then), Read(now));
        Put("歌.mp3", 1000, 1);
        var content = new MediaSource(Path.Combine(_folder.FullName, "歌.mp3")).Content! with { Home = before.Folder };
        Assert.Equal(expected, SeenFile.IsAtHome(SeenFile.Describe(before.File, content), after.File, after.Folder));
    }
}
