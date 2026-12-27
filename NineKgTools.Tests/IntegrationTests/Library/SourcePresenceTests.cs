using NineKgTools.Core.Services.Files;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>两个路径是什么关系。写法逐字比较，只有大小写不一样的到磁盘上看。</summary>
public sealed class SourcePresenceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ninekg-test-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string At(params string[] parts) => Path.Combine([_root, .. parts]);

    /// <param name="isInside">逐字比较在不在里面。</param>
    /// <param name="mayBeInside">只有大小写不一样的也算。</param>
    [Theory]
    [InlineData("Shelf", "Shelf", true, true)]
    [InlineData("Shelf", "Shelf/01.mp3", true, true)]
    [InlineData("Shelf/", "Shelf/01.mp3", true, true)]
    [InlineData("Shelf/", "Shelf", true, true)]
    [InlineData("Shelf", "SHELF", false, true)]
    [InlineData("Shelf", "SHELF/01.mp3", false, true)]
    [InlineData("Écho", "écho/01.mp3", false, true)]
    [InlineData("Shelf", "Shelf2/01.mp3", false, false)]
    [InlineData("Shelf/01", "Shelf", false, false)]
    [InlineData("Shelf", "别的/Shelf/01.mp3", false, false)]
    public void Path_IsInsideOnlyWhenSpelledTheSame(string folder, string path, bool isInside, bool mayBeInside)
    {
        folder = _root + Path.DirectorySeparatorChar + folder.Replace('/', Path.DirectorySeparatorChar);
        path = At(path.Split('/'));
        Assert.Equal((isInside, mayBeInside), (SourcePresence.IsInside(folder, path), SourcePresence.MayBeInside(folder, path)));
        Assert.Equal(isInside && path.Length > folder.TrimEnd(Path.DirectorySeparatorChar).Length, SourcePresence.IsNested(folder, path));
        var rest = isInside ? path[folder.TrimEnd(Path.DirectorySeparatorChar).Length..] : null;
        Assert.Equal(rest == null ? path : At("X") + rest, SourcePresence.Rebase(path, folder, At("X")));
        Assert.True(SourcePresence.IsInside(Path.GetPathRoot(path)!, path));
    }

    /// <summary>盘符和网络共享的名字从来不分大小写。别的系统没有。</summary>
    [Theory]
    [InlineData(@"D:\Media", @"d:\Media\01.mp3", @"D:\X\01.mp3")]
    [InlineData(@"D:\Media", @"d:\media\01.mp3", null)]
    [InlineData(@"D:\", @"d:\Media\01.mp3", @"D:\X\Media\01.mp3")]
    [InlineData(@"\\NAS\Share\Media", @"\\nas\SHARE\Media\01.mp3", @"D:\X\01.mp3")]
    [InlineData(@"\\NAS\Share\Media", @"\\nas\SHARE\media\01.mp3", null)]
    public void Path_InTheSameDrive_IsInsideWhateverTheDriveIsSpelled(string folder, string path, string? expected)
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.Equal(expected != null, SourcePresence.IsInside(folder, path));
        Assert.True(SourcePresence.MayBeInside(folder, path));
        Assert.Equal(expected ?? path, SourcePresence.Rebase(path, folder, @"D:\X"));
    }

    /// <summary>
    /// 只有大小写不一样的两种写法是不是同一个位置，看它自己：换一种写法还找不找得到。改了名、移走了的看不出来，旁边别的名字、上一级都说明不了它：
    /// 存储断开时露出来的挂载点，分不分大小写可能和原来的不一样，NTFS 上每个文件夹也都可以不一样。
    /// </summary>
    /// <param name="left">里面现在有什么。</param>
    [Theory]
    [InlineData(true, "Album/第一碟/01.mp3")]
    [InlineData(false, "改了名/第一碟/01.mp3", "Other.mp3")]
    [InlineData(false)]
    public void Spellings_AreToldApartOnlyWhileTheFolderIsThere(bool isThere, params string[] left)
    {
        Directory.CreateDirectory(At("架子"));
        foreach (var name in left)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(At("架子", name))!);
            File.WriteAllText(At("架子", name), "");
        }
        File.WriteAllText(At("a"), "");
        bool? expected = isThere ? File.Exists(At("A")) : null;
        Assert.Equal(expected, SourcePresence.AreSamePlace(At("架子", "Album"), At("架子", "ALBUM")));
        Assert.Equal(expected, SourcePresence.AreSamePlace(At("架子", "ALBUM", "第一碟", "01.mp3"), At("架子", "Album", "第一碟", "01.mp3")));
        Assert.True(SourcePresence.AreSamePlace(At("架子", "Album"), At("架子", "Album")));
    }

    /// <summary>两个都在的，不管是在哪一级不一样，都是两个。</summary>
    [Fact]
    public void Spellings_ThatAreBothListed_AreTwoPlaces()
    {
        foreach (var name in new[] { "Shelf", "SHELF" }) Directory.CreateDirectory(At(name, "Album"));
        if (Directory.GetDirectories(_root).Length == 1) return;
        Assert.False(SourcePresence.AreSamePlace(At("Shelf"), At("SHELF")));
        Assert.False(SourcePresence.AreSamePlace(At("Shelf", "Album", "01.mp3"), At("SHELF", "Album", "01.mp3")));
        Assert.False(SourcePresence.AreSamePlace(At("Shelf", "Album"), At("Shelf", "ALBUM"))); // 外面是同一个，里面的不在
    }
}
