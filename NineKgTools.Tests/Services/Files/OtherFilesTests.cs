using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Files;

namespace NineKgTools.Tests.Services.Files;

/// <summary>同一种格式里最长的十首之外的合起来记成一小段，用户核对过的，它们也要一个都没有变，见 <see cref="OtherFiles"/>。</summary>
public sealed class OtherFilesTests
{
    private static readonly DateTime Time = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

    private static MainFile Song(int i, string? identity = null) => new($"{i:00}.mp3", new FileStamp(200 - i, Time.AddMilliseconds(i)), identity ?? $"linux:10:{100 + i:x}:6000000{i}:0");

    private static OtherFiles Of(params MainFile[] files) => OtherFiles.Of(files)!;

    /// <summary>大小和时间都一样的，靠标识分清是不是换过。</summary>
    /// <param name="what">
    /// renumbered 是网络盘重新挂载之后编号都变了，创建时间没有变。played 是 Samba 上播放过一首，创建时间变了。both 是两样都变了的一首。unread 是现在有一首读不到标识，unknown 是那时就有一首读不到。
    /// </param>
    /// <param name="isFirm">标识自己不会变的磁盘，不一样的就是另一个。</param>
    [Theory]
    [InlineData("", true, true)]
    [InlineData("renamed", true, true)]
    [InlineData("rewritten", true, false)]
    [InlineData("rewritten", false, false)]
    [InlineData("one more", false, false)]
    [InlineData("one less", false, false)]
    [InlineData("renumbered", true, false)]
    [InlineData("renumbered", false, true)]
    [InlineData("played", true, false)]
    [InlineData("played", false, true)]
    [InlineData("both", true, false)]
    [InlineData("both", false, false)]
    [InlineData("unread", true, false)]
    [InlineData("unread", false, false)]
    [InlineData("unknown", true, true)]
    [InlineData("unknown", false, true)]
    public void SongsBeyondTheLongest_AreComparedTogether(string what, bool isFirm, bool expected)
    {
        MainFile[] songs = [Song(1), Song(2), Song(3)];
        var then = Of(what == "unknown" ? [songs[0] with { Identity = null }, songs[1], songs[2]] : songs);
        MainFile[] now = what switch
        {
            "renamed" => [songs[2], songs[0] with { Path = "改过名.mp3" }, songs[1]],
            "rewritten" => [songs[0], songs[1] with { Stamp = new(500, Time) }, songs[2]],
            "one more" => [.. songs, Song(4)],
            "one less" => songs[..2],
            "renumbered" => [.. songs.Select((song, i) => song with { Identity = $"linux:20:{200 + i:x}:6000000{i + 1}:0" })],
            "played" => [songs[0], songs[1] with { Identity = "linux:10:66:60000009:0" }, songs[2]],
            "both" => [songs[0], songs[1] with { Identity = "linux:10:77:60000009:0" }, songs[2]],
            "unread" => [songs[0], songs[1] with { Identity = null }, songs[2]],
            _ => songs
        };
        Assert.Equal(expected, OtherFiles.AreSame(then, Of(now), isFirm));
    }

    /// <summary>NTFS 上编号就说得清是哪一个。换上来的会沿用原来那个名字的创建时间，只有创建时间一样的不算没有变。FAT 上改过名的编号会变，创建时间一样就算。</summary>
    [Theory]
    [InlineData("500020000", "600020000", false)]
    [InlineData("40", "60", true)]
    public void SongThatInheritedTheCreationTime_IsAnotherOnlyWhereNumbersAreReliable(string before, string after, bool expected)
    {
        var (then, now) = (Song(1, $"win:1:{before}:1dc0a7b20000000"), Song(1, $"win:1:{after}:1dc0a7b20000000"));
        Assert.Equal(expected, OtherFiles.AreSame(Of(then), Of(now), isFirm: false));
        Assert.True(OtherFiles.AreSame(Of(then), Of(then), isFirm: false));
    }

    /// <summary>标识要一个个去读，多的时候慢：识别时五十首以内才读，用户核对的时候多一些也读，再多的只看大小和修改时间。没有读过标识的一边也只比这些。</summary>
    [Fact]
    public void IdentitiesOfManySongs_AreOnlyReadWhenTheUserChecksThem()
    {
        var folder = Directory.CreateTempSubdirectory("ninekg-test-").FullName;
        try
        {
            var storage = new StorageProbe();
            void Add(int from, int to) { for (var i = from; i <= to; i++) File.WriteAllText(Path.Combine(folder, $"{i}.mp3"), new string('。', i)); }
            bool HasIdentities(bool isWhole) => OtherFiles.Of(storage.DescribeWithIdentity(folder, isWhole).Content!.Rest)!.Keys.Length > 0;
            if (FileIdentity.Read(folder) == null) return; // 不提供标识的存储

            Add(1, 10 + OtherFiles.Few);
            Assert.Equal((true, true), (HasIdentities(isWhole: false), HasIdentities(isWhole: true)));
            Add(11 + OtherFiles.Few, 11 + OtherFiles.Few);
            Assert.Equal((false, true), (HasIdentities(isWhole: false), HasIdentities(isWhole: true)));
            var (seen, whole) = (OtherFiles.Of(storage.DescribeWithIdentity(folder).Content!.Rest), OtherFiles.Of(storage.DescribeWithIdentity(folder, isWhole: true).Content!.Rest));
            Assert.True(OtherFiles.AreSame(seen, whole, isFirm: true));
            Assert.False(OtherFiles.AreSame(whole, seen, isFirm: true)); // 核对的时候标识证明得了，现在读不到了的确认不了
            Add(12 + OtherFiles.Few, 11 + OtherFiles.Many);
            Assert.Equal((false, false), (HasIdentities(isWhole: false), HasIdentities(isWhole: true)));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    /// <summary>保存在来源上，读出来的和写进去的一样。整个库拷到了新硬盘上的，标识也都换了，只留下大小和修改时间。</summary>
    [Fact]
    public void Digest_IsReadBackAsItWasWritten()
    {
        foreach (var one in new[] { Of(Song(1), Song(2)), Of(Song(1) with { Identity = null }), Of(Song(1), Song(2)).ForgetIdentities() })
            Assert.Equal(one, OtherFiles.Parse(one.ToString()));
        Assert.Null(OtherFiles.Of([]));
        Assert.Null(OtherFiles.Parse(null));
        Assert.Null(OtherFiles.Parse("坏掉的"));
        Assert.True(OtherFiles.AreSame(null, null, isFirm: true));
        Assert.False(OtherFiles.AreSame(Of(Song(1)), null, isFirm: false));
        Assert.False(OtherFiles.AreSame(null, Of(Song(1)), isFirm: false));
        var moved = Of(Song(1, "linux:20:900:60000090:0"));
        Assert.False(OtherFiles.AreSame(Of(Song(1)), moved, isFirm: false));
        Assert.True(OtherFiles.AreSame(Of(Song(1)).ForgetIdentities(), moved, isFirm: false));
    }
}
