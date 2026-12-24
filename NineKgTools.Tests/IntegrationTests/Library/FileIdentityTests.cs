using NineKgTools.Core.Services.Files;
using Xunit.Abstractions;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>在真实的磁盘上改名、换名字，看标识说的对不对。临时文件夹在哪种文件系统上，测的就是哪一种，storage-check 会在 FAT32 和 exFAT 上也跑一遍。</summary>
public sealed class FileIdentityTests(ITestOutputHelper output) : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("ninekg-identity-");

    public void Dispose() => _folder.Delete(recursive: true);

    private string At(string name) => Path.Combine(_folder.FullName, name);

    private string? Create(string name, bool isFolder)
    {
        if (isFolder) Directory.CreateDirectory(At(name));
        else File.WriteAllText(At(name), name);
        return FileIdentity.Read(At(name));
    }

    private void Move(params (string From, string To)[] names)
    {
        foreach (var (from, to) in names) Directory.Move(At(from), At(to));
    }

    private void Report(string what, string? before, string? now) => output.WriteLine($"{new DriveInfo(_folder.FullName).DriveFormat} {what}: {before} -> {now}");

    [Theory]
    [InlineData(false, "临时")]
    [InlineData(false, "一个长得多的临时名字")] // FAT 上名字变长时编号会变
    [InlineData(true, "临时")]
    [InlineData(true, "一个长得多的临时名字")]
    public void SwappedNames_AreNeitherProvenUnchangedNorTakenForCopies(bool isFolder, string away)
    {
        var (mine, its) = (Create("甲", isFolder), Create("乙", isFolder));
        for (var i = 0; i < 2; i++) // 换过去，再换回来
        {
            Move(("甲", away), ("乙", "甲"), (away, "乙"));
            var (first, second) = (FileIdentity.Read(At("甲")), FileIdentity.Read(At("乙")));
            Report("甲", mine, first);
            Report("乙", its, second);
            var isBack = i == 1;
            Assert.Equal((isBack, isBack), (FileIdentity.IsSurelySame(mine, first) || isBack && !FileIdentity.IsProof(mine), FileIdentity.IsSurelySame(its, second) || isBack && !FileIdentity.IsProof(its)));
            Assert.Equal((false, false), isBack ? (FileIdentity.IsCopy(mine, first), FileIdentity.IsCopy(its, second)) : (FileIdentity.IsCopy(mine, second), FileIdentity.IsCopy(its, first)));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnotherOneUnderAReusedName_IsNotProvenToBeTheSame(bool isFolder)
    {
        var before = Create("甲", isFolder);
        if (isFolder) Directory.Delete(At("甲"));
        else File.Delete(At("甲"));
        Thread.Sleep(50); // 创建时间没有那么细，再快的话两个分不开
        var now = Create("甲", isFolder);
        Report("删掉之后马上新建", before, now);
        Assert.False(FileIdentity.IsSurelySame(before, now));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RenamedOne_IsStillRecognised(bool isFolder)
    {
        var before = Create("甲", isFolder);
        Move(("甲", "一个长得多的新名字"));
        var now = FileIdentity.Read(At("一个长得多的新名字"));
        Report("改了名", before, now);
        Assert.True(FileIdentity.IsSame(before, now) || FileIdentity.CanBeRenamed(before, now));
        Assert.False(FileIdentity.IsCopy(before, now));
    }
}
