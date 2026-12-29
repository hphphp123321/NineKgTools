using NineKgTools.Core.Services.Files;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>用户点识别的时候取的内容样本，之后靠它认出还是那一个，见 <see cref="ContentPrint.ReadBrief"/>。</summary>
public sealed class ContentPrintTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("ninekg-print-");

    public void Dispose() => _folder.Delete(recursive: true);

    /// <summary>取样本的时候先占好了全部的地方，只写到了一小半，后面的都是 0。之后又变成了各种样子。</summary>
    /// <param name="expected">还是不是那一份，为空是说不清。</param>
    [Theory]
    [InlineData("nothing", true)]
    [InlineData("written", true)]
    [InlineData("written, then more", true)]
    [InlineData("another", false)]
    [InlineData("only the start is another", false)]
    [InlineData("shorter", null)]
    [InlineData("it had not been written at all", null)]
    public void Sample_OnlyComparesWhatHadBeenWritten(string what, bool? expected)
    {
        const int size = 100_000, written = 40_000;
        var (path, content) = (Path.Combine(_folder.FullName, "歌.mp3"), Fill(1, size));
        File.WriteAllBytes(path, what.StartsWith("it had not") ? new byte[size] : [.. content[..written], .. new byte[size - written]]);
        var before = ContentPrint.ReadBrief(path, size);
        Assert.NotNull(before);
        if (what is "written" || what.StartsWith("it had not")) File.WriteAllBytes(path, content);
        if (what == "written, then more") File.WriteAllBytes(path, [.. content, .. Fill(2, 5000)]);
        if (what == "another") File.WriteAllBytes(path, Fill(3, size));
        if (what == "only the start is another") File.WriteAllBytes(path, [.. Fill(3, 5000), .. content[5000..]]);
        if (what == "shorter") File.WriteAllBytes(path, content[..90_000]);
        Assert.Equal(expected, ContentPrint.IsSame(before, ContentPrint.ReadBrief(path, size)));
    }

    /// <summary>很小的文件从头到尾都看，只有几个字节不一样也看得出来。</summary>
    [Theory]
    [InlineData(3)]
    [InlineData(4096)]
    [InlineData(10_000)]
    public void SmallFile_IsSampledAsAWhole(int size)
    {
        var (path, content) = (Path.Combine(_folder.FullName, "歌.mp3"), Fill(1, size));
        File.WriteAllBytes(path, content);
        var before = ContentPrint.ReadBrief(path, size);
        Assert.True(ContentPrint.IsSame(before, ContentPrint.ReadBrief(path, size)));
        content[^1]++;
        File.WriteAllBytes(path, content);
        Assert.False(ContentPrint.IsSame(before, ContentPrint.ReadBrief(path, size)));
    }

    private static byte[] Fill(int seed, int size)
    {
        var content = new byte[size];
        new Random(seed).NextBytes(content);
        return content;
    }
}
