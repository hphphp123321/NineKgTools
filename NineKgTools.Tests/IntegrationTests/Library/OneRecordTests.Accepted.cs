using NineKgTools.Core.Services.Files;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>文件在识别之后换过，用户看着换上来的那一个点了“还是这部作品”。他点头的只是那一份，之后又变过的都要再核对一次。</summary>
public sealed partial class OneRecordTests
{
    /// <summary>
    /// 用户核对过换上来的第二首，还没有入库又换了一次，大小和时间正好和识别时的那一首一样。FAT 和 exFAT 上空出来的编号、创建时间会给新放进来的用，标识一样也说明不了是原来的放了回来。
    /// </summary>
    /// <param name="then">third 是第三首，后台识别的没有取过样本，分不清它是不是识别时的那一首。first 是原来的放了回来，用户点的识别取过样本，认得出来。second 是没有再换过。</param>
    [Theory]
    [InlineData("third", false)]
    [InlineData("third", true)]
    [InlineData("first", false)]
    [InlineData("first", true)]
    [InlineData("second", false)]
    [InlineData("second", true)]
    public async Task AcceptedFileReplacedByOneWithTheNumberOfTheFirst_HasToBeCheckedAgain(string then, bool isFolder)
    {
        Mount("reused place");
        var path = isFolder ? At("专辑") : At("A.mp3");
        var song = Write(isFolder ? At("专辑", "01.mp3") : path, "作品");
        Write(At("说明.txt"), "这里还有别的");
        var modified = File.GetLastWriteTimeUtc(song);
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched"));
        await IdentifyAsync(path, isScan: then != "first");
        var draft = await LoadAsync(path);
        Assert.Equal(then == "first", SeenFile.ReadSample(draft.Source.FileKey) != null);
        Write(song, "换上来的另一首，长得多");
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        if (then != "second") File.SetLastWriteTimeUtc(Write(song, then == "first" ? "作品" : "别的"), modified);
        if (then == "third")
        {
            draft.IsFileAccepted = true;
            Assert.Contains("你核对之后", await CommitAsync(draft));
            Assert.Equal(0, await CountMediasAsync());
            Assert.Equal([$"{Path.GetFileName(path)} = A"], await RowsAsync());
        }
        draft.IsFileAccepted = true;
        Assert.Null(await CommitAsync(draft));
        Assert.Equal(1, await CountMediasAsync());
    }
}
