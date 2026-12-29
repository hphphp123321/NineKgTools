using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Files;

namespace NineKgTools.Tests.Services.Files;

/// <summary>来源上记着的是哪个文件。它保存在库里，改了名、换了硬盘之后还要拿来比，见 <see cref="SeenFile"/>。</summary>
public sealed class SeenFileTests
{
    private const string Folder = "linux:10:1:60000001:0", Shelf = "linux:10:2:60000002:0", OtherDisk = "linux:20:1:60000009:0", OtherShelf = "linux:20:2:60000008:0";
    private static readonly DateTime Time = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

    private static string Song(int i) => $"linux:10:{100 + i:x}:6000000{i}:0";

    /// <param name="print">内容的样本，没有取的为空。</param>
    /// <param name="identities">里面三首的标识。</param>
    private static string Album(string? print = null, string identity = Folder, string prefix = "", params string?[] identities) => SeenFile.Describe(identity, new SourceContent(600, new Dictionary<TopCategory, int> { [TopCategory.Audio] = 3 })
    {
        MainFiles = [.. Enumerable.Range(1, 3).Select(i => new MainFile($"{prefix}0{i}, 歌|曲.mp3", new FileStamp(210 - i, Time), identities.Length > 0 ? identities[i - 1] : Song(i)))],
        Home = Shelf,
        Print = print
    })!;

    /// <summary>取过样本的连同样本一起保存，读出来的和没有取过的一样。没有挪过的原样写回去。</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("A1-B2--D4")]
    public void Record_IsReadBackAsItWasWritten(string? print)
    {
        var (seen, plain) = (Album(print), Album());
        Assert.Equal(print, SeenFile.ReadSample(seen));
        Assert.Equal((Folder, TopCategory.Audio, 600L), (SeenFile.ReadIdentity(seen), SeenFile.ReadCategory(seen), SeenFile.ReadSize(seen)));
        Assert.Equal(SeenFile.ReadLargest(plain), SeenFile.ReadLargest(seen));
        Assert.Equal(("01, 歌|曲.mp3", new FileMark(Song(1), new FileStamp(209, Time))), SeenFile.ReadLargest(seen));
        Assert.True(SeenFile.HasSameFiles(seen, plain));
        Assert.Equal(seen, SeenFile.Follow(seen, default));
        Assert.Equal(seen, SeenFile.Follow(seen, new(Folder, Shelf, Song(1))));
    }

    /// <summary>改了名、挪了位置的，记下现在的标识和放着它的文件夹。整个库拷到了新硬盘上的，里面的标识也都换了，以前记的不能留着，不然会当成里面都换过了。FAT 上只是文件夹自己的编号变了，里面的没有变。</summary>
    [Fact]
    public void FollowedRecord_OnlyKeepsIdentitiesThatStillHold()
    {
        var seen = Album("A1");
        Assert.Equal(seen.Replace(Shelf, OtherShelf), SeenFile.Follow(seen, new(Folder, OtherShelf)));
        Assert.Equal(seen.Replace(Shelf, OtherShelf), SeenFile.Follow(seen, new(Own: null, OtherShelf))); // 看不出还是不是它，只换放着它的文件夹
        Assert.Equal(seen.Replace(Folder, OtherDisk), SeenFile.Follow(seen, new(OtherDisk, Main: Song(1)))); // 文件夹重新建过，里面的还是那些

        var copied = SeenFile.Follow(seen, new(OtherDisk, OtherShelf, "linux:20:5:60000005:0"))!;
        Assert.Equal("linux:20:5:60000005:0", SeenFile.ReadLargest(copied)!.Value.File.Identity);
        Assert.DoesNotContain("linux:10", copied);
        Assert.Equal("A1", SeenFile.ReadSample(copied));
        Assert.True(SeenFile.HasSameFiles(seen, copied));

        const string before = "win:1:20:1dc0a7b20000000", now = "win:1:40:1dc0a7b20000000";
        Assert.Equal(Album(identity: now), SeenFile.Follow(Album(identity: before), new(now)));
        Assert.Equal(Folder, SeenFile.Follow(null, new(Folder, Shelf))); // 没有记过里面有什么的，只记下它自己
        Assert.Null(SeenFile.Follow(null, default));
    }

    /// <summary>已经看出换过一次、又没有取到样本的记下来，以后不能只凭大小和时间一样就当作它回来了。取到过样本的不用，核对清楚之后去掉。</summary>
    [Fact]
    public void RecordThatWasReplacedOnce_IsMarkedUnlessItHasASample()
    {
        var (seen, unread) = (Album(), Album(""));
        Assert.Equal(Album("A1"), SeenFile.Distrust(Album("A1")));
        Assert.NotEqual(seen, SeenFile.Distrust(seen));
        Assert.Equal(SeenFile.Distrust(seen), SeenFile.Distrust(unread));
        Assert.Equal("", SeenFile.ReadSample(SeenFile.Distrust(seen))); // 对别的来说，和没能取到样本的一样
        Assert.True(SeenFile.IsLike(SeenFile.Distrust(seen), Album("A1", identity: "linux:10:9:60000001:0")));
        Assert.Equal((seen, unread), (SeenFile.Trust(SeenFile.Distrust(seen)), SeenFile.Trust(unread)));
        Assert.Null(SeenFile.Distrust(null));
    }

    /// <summary>大小和时间一点没有变，内容和取过的样本不一样的，不是登记的那一个。没有取过样本、现在读不到内容的说不清，照旧只看大小和时间。</summary>
    [Theory]
    [InlineData("same", true)]
    [InlineData("other", false)]
    [InlineData("empty", false)]
    [InlineData("other, no sample", true)]
    [InlineData("other, in use", true)]
    public void FileOfTheSameSizeAndTime_IsComparedWithTheSample(string what, bool expected)
    {
        var folder = Directory.CreateTempSubdirectory("ninekg-test-").FullName;
        try
        {
            var (path, content) = (Path.Combine(folder, "01.mp3"), "原来的一首"u8.ToArray());
            Write(content);
            const string identity = "win:1:20:1dc0a7b20000000"; // exFAT 上空出来的编号会给别的文件用
            var read = SourceContent.Read(folder, isFolder: true);
            var seen = SeenFile.Describe("win:1:40:1dc0a7b20000000", read with { MainFiles = [read.MainFiles[0] with { Identity = identity }], Print = what.EndsWith("no sample") ? null : ContentPrint.ReadBrief(path, content.Length) })!;
            if (what.StartsWith("other")) Write("换上的一首"u8.ToArray());
            if (what == "empty") Write(new byte[content.Length]);
            using (what.EndsWith("in use") ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None) : null)
            {
                Assert.True(SeenFile.HasSameStamp(seen, folder));
                Assert.Equal(expected, SeenFile.HasSameContent(seen, folder));
                Assert.Equal(expected, SeenFile.HasWholeContent(seen, folder, isFolder: true));
                Assert.Equal(expected, SeenFile.IsMovedTo(seen, folder, _ => new(PathState.Present, IsFolder: false, identity)));
            }

            void Write(byte[] bytes)
            {
                File.WriteAllBytes(path, bytes);
                File.SetLastWriteTimeUtc(path, Time);
            }
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    /// <summary>大小和时间都没有变，只有开头、结尾的样本不一样的，是改过标签。中间的两段没有取到、自己就一模一样的说明不了什么。</summary>
    [Theory]
    [InlineData("A-B-C-D", "A-B-C-D", true)]
    [InlineData("A-B-C-D", "X-B-C-Y", true)]
    [InlineData("A-B-C-D", "A-X-C-D", false)]
    [InlineData("A-B-B-D", "X-B-B-D", false)]
    [InlineData("A--C-D", "X--C-D", false)]
    [InlineData("A-B", "X-B", false)]
    [InlineData("A-B-C-D", "A", false)]
    [InlineData("A-B-C-D", "", null)]
    [InlineData(null, "A-B-C-D", null)]
    public void TagsAtBothEnds_DoNotMakeItAnotherFile(string? then, string? now, bool? expected) => Assert.Equal(expected, ContentPrint.IsStill(then, now));

    /// <summary>两次在同一个文件夹里看到的，光看记下的能不能确认里面还是那些。</summary>
    [Theory]
    [InlineData("same", true)]
    [InlineData("other songs", false)] // 名字、大小和时间都一样，标识是另外几首
    [InlineData("one other song", false)]
    [InlineData("unknown songs", true)] // 那时没能读到标识，没有对不上的
    [InlineData("other sample", false)]
    [InlineData("same sample", true)]
    [InlineData("same sample, no identity", true)]
    [InlineData("no sample, no identity", false)]
    [InlineData("same sample, other songs", false)]
    public void AlbumSeenTwice_IsOnlyTheSameWhenNothingContradictsIt(string what, bool expected)
    {
        var (identity, one) = (what.Contains("no identity") ? "" : Folder, what.StartsWith("no") || !what.Contains("sample") ? null : "A1-B2");
        string?[] songs = what.Contains("no identity") ? [null, null, null] : [Song(1), Song(2), Song(3)];
        string?[] others = what.Contains("other songs") ? [Song(4), Song(5), Song(6)] : what == "one other song" ? [Song(1), Song(5), Song(3)] : what == "unknown songs" ? [null, null, null] : songs;
        Assert.Equal(expected, SeenFile.IsSame(Album(one, identity, "", songs), Album(what == "other sample" ? "A1-C3" : one, identity, "", others)));
    }
}
