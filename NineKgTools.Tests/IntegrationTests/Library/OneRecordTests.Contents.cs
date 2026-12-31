using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Source;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>文件夹里有几种文件的，哪些换掉了才算换过内容。</summary>
public sealed partial class OneRecordTests
{
    /// <summary>一部作品里的一个文件。</summary>
    /// <param name="size">一共多少个字，一个字三个字节。</param>
    private static string Fill(string folder, string name, int size, string work = "第一张") => Write(Path.Combine(folder, name), work + new string('长', size - work.Length));

    /// <summary>
    /// 小说、压缩包旁边放着封面、说明、一首歌的，按里面有什么算是图片、文字、声音，正文换掉了也要看得出来：用户核对过的、整个放了回来过的，换掉一个就要再核对，什么都没有记过的，全都换掉了的要核对。
    /// </summary>
    /// <param name="how">accepted 是核对过现在这一份的，back 是原来的整个放了回来，loose 是从来没有换过。</param>
    /// <param name="beside">旁边放着什么。</param>
    /// <param name="replaced">换掉的是哪些。alike 是都换成大小和时间一样的，标识说得清是另一个。</param>
    [Theory]
    [InlineData("accepted", ".rar", "封面.jpg", "02.rar")]
    [InlineData("accepted", ".rar", "说明.txt", "02.rar")]
    [InlineData("accepted", ".rar", "试听.mp3", "02.rar")]
    [InlineData("accepted", ".rar", "预告.mp4", "02.rar")]
    [InlineData("accepted", ".epub", "封面.jpg", "02.epub")]
    [InlineData("accepted", ".epub", "封面.jpg", "02.epub", true)]
    [InlineData("accepted", ".epub", "主题曲.mp3", "02.epub")]
    [InlineData("accepted", ".pdf", "主题曲.mp3", "02.pdf")]
    [InlineData("accepted", ".txt", "很长的主题曲.mp3", "02.txt")]
    [InlineData("back", ".png", "广告.mp4", "02.png")]
    [InlineData("accepted", ".txt", "封面.jpg", "02.txt")]
    [InlineData("accepted", ".txt", "很大的封面.jpg", "02.txt")]
    [InlineData("back", ".rar", "封面.jpg", "02.rar")]
    [InlineData("back", ".epub", "封面.jpg", "02.epub")]
    [InlineData("back", ".txt", "很大的封面.jpg", "02.txt", true)]
    [InlineData("loose", ".rar", "封面.jpg", "all")]
    [InlineData("loose", ".rar", "说明.txt", "all", true)]
    [InlineData("loose", ".rar", "试听.mp3", "all")]
    [InlineData("loose", ".epub", "封面.jpg", "all")]
    [InlineData("loose", ".txt", "封面.jpg", "all")]
    [InlineData("loose", ".epub", "比书还大的封面.jpg", "all")]
    [InlineData("loose", ".mp3", "广告.mp4", "all")]
    [InlineData("loose", ".jpg", "广告.mp4", "all")]
    [InlineData("loose", ".jpg", "广告.mp4", "all", true)]
    [InlineData("loose", ".pdf", "主题曲.mp3", "all")]
    [InlineData("loose", ".rar", "封面.jpg", "alike")]
    [InlineData("loose", ".rar", "封面.jpg", "alike", true)]
    public async Task ContentBesideACover_IsWhatHasToStay(string how, string extension, string beside, string replaced, bool isWriting = false)
    {
        if (!CanProve) return;
        var folder = At("作品");
        foreach (var i in new[] { 1, 2, 3 }) Fill(folder, $"{i:00}{extension}", 7000 - i);
        Fill(folder, beside, beside.StartsWith("很") ? 900000 : beside.StartsWith("比书") ? 60000 : 1000);
        var draft = await OpenAsync("form", folder);
        if (how != "loose")
        {
            var away = await RefillWithLookAlikesAsync(folder);
            Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
            if (how == "back") PutBack(folder, away);
            else draft.IsFileAccepted = true;
        }
        await Task.Delay(20);
        if (isWriting) _beforeWriting = () => { Replace(); return Task.CompletedTask; };
        else Replace();
        Assert.Contains("没有入库", await CommitAsync(draft));
        Assert.Equal(0, await CountMediasAsync());

        void Replace()
        {
            foreach (var file in Directory.GetFiles(folder).Where(file => replaced is "all" or "alike" ? Path.GetExtension(file) == extension : Path.GetFileName(file) == replaced))
            {
                var (content, modified) = (File.ReadAllText(file), File.GetLastWriteTimeUtc(file));
                File.Move(file, Folder + "-换下来的 " + Path.GetFileName(file));
                if (replaced == "alike") File.SetLastWriteTimeUtc(Write(file, content.Replace("第一张", "第二张")), modified);
                else Fill(folder, Path.GetFileName(file), 6500, "完全不同的另一部");
            }
        }
    }

    /// <summary>封面旁边的小说、广告旁边的图集，用户核对过之后又多了一本、多了一张，要再核对。</summary>
    [Theory]
    [InlineData(".txt", "封面.jpg")]
    [InlineData(".pdf", "主题曲.mp3")]
    [InlineData(".jpg", "广告.mp4")]
    public async Task AnotherOneAddedBesideACover_IsAChange(string extension, string beside)
    {
        if (!CanProve) return;
        var folder = At("作品");
        foreach (var i in new[] { 1, 2, 3 }) Fill(folder, $"{i:00}{extension}", 7000 - i);
        Fill(folder, beside, 1000);
        var draft = await OpenAsync("form", folder);
        await RefillWithLookAlikesAsync(folder);
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        draft.IsFileAccepted = true;
        Fill(folder, $"04{extension}", 6500, "后来放进来的");
        Assert.Contains("又变了，没有入库", await CommitAsync(draft));
        draft.IsFileAccepted = true;
        Assert.Null(await CommitAsync(draft));
    }

    /// <summary>旁边放着封面的小说，在原处改过几处，标识证明得了还是那一个：没有换过，照常入库。</summary>
    [Fact]
    public async Task NovelEditedBesideItsCover_IsStillTheSame()
    {
        if (!CanProve) return;
        var folder = At("作品");
        var novel = Fill(folder, "小说.txt", 7000);
        Fill(folder, "封面.jpg", 1000);
        var draft = await OpenAsync("form", folder);
        File.AppendAllText(novel, "又补了一段");
        Assert.Null(await CommitAsync(draft));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>一本小说分成很多个文件，每个都不长，合起来记着。改过其中一个的还是那一本，不能当作正文在别处。</summary>
    [Fact]
    public async Task NovelInManyShortChapters_IsStillTheSameOnceOneIsEdited()
    {
        var folder = At("作品");
        Mount("none");
        for (var i = 1; i <= 70; i++) Fill(folder, $"{i:00}.txt", 2000 - i);
        var draft = await OpenAsync("form", folder);
        File.AppendAllText(Path.Combine(folder, "70.txt"), "又补了一段");
        Assert.Null(await CommitAsync(draft));
    }

    /// <summary>旁边附带的不算：字幕、歌词、说明、链接、站点资料、封面，系统和 NAS 自己放的。用户核对过的、整个放了回来过的，之后放进来、改掉、删掉这些，不用再问一次。</summary>
    /// <param name="what">added 是之后才放进来的，别的本来就有。</param>
    [Theory]
    [InlineData(".mp3", "封面.jpg", "added")]
    [InlineData(".mp3", "封面.jpg", "replaced")]
    [InlineData(".mp3", "台本.pdf", "replaced")]
    [InlineData(".mp3", "01.lrc", "deleted")]
    [InlineData(".mp3", "._01.mp3", "added")]
    [InlineData(".mp3", "._01.mp3", "deleted")]
    [InlineData(".mp3", "@eaDir/01.mp3", "added")]
    [InlineData(".mp3", "#recycle/删掉的.mp3", "added")]
    [InlineData(".mp4", "01.ass", "added")]
    [InlineData(".mp4", "01.ass", "replaced")]
    [InlineData(".mp4", "剧照.jpg", "replaced")]
    [InlineData(".mp4", "剧照.jpg", "deleted")]
    [InlineData(".rar", "作品.nfo", "added")]
    [InlineData(".rar", "作品.nfo", "replaced")]
    [InlineData(".rar", "官网.url", "deleted")]
    [InlineData(".rar", "@eaDir/01.rar/缩略图.jpg", "replaced")]
    [InlineData(".rar", "官网.url", "added")]
    [InlineData(".rar", "攻略.txt", "added")]
    [InlineData(".rar", "很大的封面.jpg", "added")]
    [InlineData(".jpg", "ComicInfo.xml", "added")]
    [InlineData(".jpg", "官网.url", "deleted")]
    [InlineData(".jpg", "说明.txt", "added")]
    [InlineData(".jpg", "说明.txt", "replaced")]
    [InlineData(".jpg", "很长的说明.html", "added")]
    [InlineData(".jpg", "从短改长的说明.txt", "replaced")]
    [InlineData(".jpg", ".DS_Store", "replaced")]
    [InlineData(".epub", "很大的封面.jpg", "added")]
    [InlineData(".epub", "metadata.opf", "replaced")]
    [InlineData(".txt", "插图/01.png", "added")]
    public async Task WhatOnlyAccompaniesAWork_IsNotAChange(string extension, string beside, string what)
    {
        if (!CanProve) return;
        foreach (var isBack in new[] { false, true })
        {
            var folder = At(isBack ? "放回来的" : "核对过的");
            foreach (var i in new[] { 1, 2, 3 }) Fill(folder, $"{i:00}{extension}", 7000 - i);
            if (what != "added") Fill(folder, beside, 1000);
            var draft = (await Use<FilesService>().RunAsync(s => s.BeginManualAddAsync(folder))).CreateDraft(isBack ? "放回来的" : "核对过的", TopCategory.Audio);
            var away = await RefillWithLookAlikesAsync(folder);
            Assert.Contains("没有入库", await CommitAsync(draft));
            if (isBack) PutBack(folder, away);
            else draft.IsFileAccepted = true;
            if (what == "deleted") File.Delete(Path.Combine(folder, beside));
            else Fill(folder, beside, beside.StartsWith("很") ? 900000 : beside.StartsWith("从短改长") ? 6000 : 1500, "新的");
            Assert.Null(await CommitAsync(draft));
        }
        Assert.Equal(2, await CountMediasAsync());
    }

    // 竖线前面的是作品，后面的是旁边的。“70 本.epub”“70 张图”是七十个，多得不逐个读标识
    private static (string[] Names, string[] Beside) SplitWork(string what) => what.Split('|') is [var work, var beside]
        ? (work is "70 本.epub" or "70 张图" ? [.. Enumerable.Range(1, 70).Select(i => i.ToString("00") + (work == "70 张图" ? ".jpg" : ".epub"))] : work.Split(';'), beside.Split(';')) : throw new ArgumentException(what);

    private static int SizeOf(string beside) => beside is "工具.zip" or "特典.zip" or "很大的广告.jpg" ? 60000 : beside == "特别大的广告.jpg" ? 300000 : 1500;

    /// <summary>整个文件夹换成了同一个发布者的另一部，只有旁边附带的那一份还一模一样。从来没有看出换过的，不能因为它还在就入库。</summary>
    /// <param name="what">里面有什么，竖线后面的是没有换的。名字像临时文件、日志的也是作品。</param>
    [Theory]
    [InlineData("1.jpg;2.jpg;3.jpg|说明.txt")]
    [InlineData("1.jpg|说明.txt")]
    [InlineData("1.jpg;2.jpg;3.jpg;4.jpg;5.jpg|工具.zip")]
    [InlineData("01.mp3;02.mp3|特典.zip")]
    [InlineData("作品.zip|说明.txt")]
    [InlineData("作品.zip|说明.txt;安装.txt;更新.txt;版权.txt")]
    [InlineData("作品.epub|封面.jpg")]
    [InlineData("作品.epub|很大的广告.jpg")]
    [InlineData("1.mp3;2.mp3;3.mp3;4.mp3|广告.mp4")]
    [InlineData("1.jpg;2.jpg;3.jpg;4.jpg|广告.mp4")]
    [InlineData("画集.pdf|广告.mp3")]
    [InlineData("70 本.epub|很大的广告.jpg")]
    [InlineData("~小说~.epub|官网.url")]
    [InlineData(".作品.zip|官网.url")]
    [InlineData("作品.log|官网.url")]
    public async Task WholeWorkReplacedButWhatIsBesideIt_IsNotImported(string what)
    {
        var (names, beside) = SplitWork(what);
        foreach (var storage in new[] { "", "none", "reused place" })
        {
            if (storage != "") Mount(storage);
            foreach (var isStaged in new[] { false, true })
            {
                var folder = At($"作品 {storage}{(isStaged ? "，待入库" : "")}");
                foreach (var name in names) Fill(folder, name, 9000);
                foreach (var name in beside) Fill(folder, name, SizeOf(name));
                if (isStaged) await StageAsync(folder, "A");
                var draft = isStaged ? await LoadAsync(folder) : await OpenAsync("form", folder);
                foreach (var name in names) File.Delete(Path.Combine(folder, name));
                foreach (var name in names) Fill(folder, name, 9500, "另一部");
                Assert.Contains("没有入库", await CommitAsync(draft));
            }
            _storage.Alter = null;
        }
        Assert.Equal(0, await CountMediasAsync());
    }

    /// <summary>
    /// 旁边放着说明的压缩包，监视看到又写过一遍。接着写完的，候选记的换成写完之后的；换成了另一部的不换，不然拿旧资料也能入库。
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CandidateWhoseArchiveWasWrittenAgain_IsOnlyRefreshedWhenItIsTheSame(bool isSame)
    {
        if (!CanProve) return;
        var folder = At("作品");
        var archive = Fill(folder, "作品.zip", 9000);
        Fill(folder, "说明.txt", 1500);
        await StageAsync(folder, "A");
        var before = (await ReadRowAsync(folder)).FileKey;
        if (isSame) File.AppendAllText(archive, new string('长', 5000));
        else
        {
            File.Move(archive, Folder + "-换下来的.zip");
            Fill(folder, "作品.zip", 9500, "另一部");
        }
        Assert.True(await Use<SourceService>().RunAsync(s => s.RefreshSeenAsync(folder, default)));
        Assert.Equal(isSame, (await ReadRowAsync(folder)).FileKey != before);
        var result = await CommitAsync(await LoadAsync(folder));
        if (isSame) Assert.Null(result);
        else Assert.Contains("没有入库", result);
        Assert.Equal(isSame ? 1 : 0, await CountMediasAsync());
    }

    /// <summary>入了库的小说，旁边放着封面。用软件改过书的资料，另写了一份再换上：还是那一部，监视看到之后照现在的记，大小也跟着改。</summary>
    [Fact]
    public async Task ImportedNovelThatWasSavedAgain_IsRecordedAsItIsNow()
    {
        if (!CanProve) return;
        var folder = At("作品");
        var novel = Fill(folder, "小说.epub", 9000);
        Fill(folder, "封面.jpg", 1500);
        await ImportAsync(folder, "A");
        File.Move(novel, Folder + "-原来的.epub");
        Fill(folder, "小说.epub", 9900, "改过资料的");
        Assert.True(await Use<SourceService>().RunAsync(s => s.RefreshSeenAsync(folder, default)));
        Assert.Equal((9900 + 1500) * 3, SeenFile.ReadSize((await ReadRowAsync(folder)).FileKey));
    }

    /// <summary>用户给旁边放着说明的压缩包填了编号，排队的时候换成了同一个发布者的另一部，说明一模一样：编号不能用在它上面。</summary>
    [Theory]
    [InlineData("")]
    [InlineData("none")]
    [InlineData("reused place")]
    public async Task ArchiveReplacedWhileQueued_TheNumberIsNotUsedForTheNewOne(string storage)
    {
        if (storage != "") Mount(storage);
        else if (!CanProve) return;
        var folder = At("作品");
        var archive = Fill(folder, "作品.zip", 9000);
        Fill(folder, "说明.txt", 1500);
        Write(At("说明.txt"), "这里还有别的");
        var task = await SubmitAsync(folder, options: new() { Strategy = IdentificationStrategy.Auto, PreferredWebsite = Website.Definition.Name, WebsiteSpecificId = "1", AutoAddToDatabase = true });
        File.Move(archive, Folder + "-换下来的.zip");
        Fill(folder, "作品.zip", 9500, "另一部");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "用户选的"));
        await Runner.ExecuteTaskAsync(task, null);
        Assert.False(IsSuccessful(task));
        Assert.DoesNotContain("作品 = 用户选的", await WorksAsync());
        Assert.Equal(0, await CountMediasAsync());
    }

    /// <summary>
    /// 程序没有开着的时候，库里的作品删掉了，又放进来同一个发布者的另一部，说明、封面一模一样，文件夹拿到的正好是刚空出来的编号。看上去像是重新挂载之后改了名，里面的正文却不是它：收藏不能跟过去。
    /// </summary>
    [Theory]
    [InlineData("1.jpg;2.jpg;3.jpg|说明.txt")]
    [InlineData("作品.zip|说明.txt")]
    [InlineData("上.epub;下.epub|封面.jpg")]
    [InlineData("作品.epub|很大的广告.jpg")]
    [InlineData("作品.zip|很大的广告.jpg")]
    [InlineData("作品.epub|特别大的广告.jpg")]
    [InlineData("70 本.epub|很大的广告.jpg")]
    [InlineData("1.mp3;2.mp3;3.mp3;4.mp3|广告.mp4")]
    [InlineData("1.jpg;2.jpg;3.jpg;4.jpg|广告.mp4")]
    [InlineData("画集.pdf|广告.mp3")]
    public async Task AnotherWorkWithTheSameNotes_DoesNotInheritTheFavourites(string what)
    {
        if (!CanProve || OperatingSystem.IsWindows()) return; // NTFS 的编号不会给别的用
        var ((names, beside), old, other) = (SplitWork(what), At("作品 A"), At("作品 B"));
        foreach (var name in names) Fill(old, name, 9000);
        var written = beside.Select(name => File.GetLastWriteTimeUtc(Fill(old, name, SizeOf(name)))).ToArray();
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("unmatched"));
        await ImportAsync(old, "作品 A");
        await FavoriteAllAsync();
        var number = _storage.Identify(old)!.Split(':')[2];
        DeleteFolder(old);
        foreach (var name in names) Fill(other, name, 9500, "另一部");
        for (var i = 0; i < beside.Length; i++) File.SetLastWriteTimeUtc(Fill(other, beside[i], SizeOf(beside[i])), written[i]);
        _storage.Alter = (path, found) => path == other && found.Identity is { } identity ? found with { Identity = Shift(identity, TimeSpan.FromHours(1), number) } : found;
        await ScanAllAsync();
        Assert.Equal(["作品 A = 作品 A", "作品 B = "], await WorksAsync());
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>
    /// 程序没有开着的时候，库里的作品在它自己的文件夹里换了正文，旁边的一首歌一模一样，文件夹也改了名。还没有扫描，用户就识别、入库，认出来的还是那一部：文件夹证明得了还是那一个，正文却不是了，
    /// 和整张专辑换过的一样，先请他核对，他说是的，收藏才跟过来。
    /// </summary>
    [Theory]
    [InlineData("作品.zip|试听.mp3")]
    [InlineData("画集.pdf|广告.mp3")]
    [InlineData("上.epub;下.epub|主题曲.mp3")]
    public async Task WorkReplacedInItsOwnFolder_InheritsTheFavouritesOnlyOnceChecked(string what)
    {
        if (!CanProve) return;
        var ((names, beside), old, renamed) = (SplitWork(what), At("作品 A"), At("作品 B"));
        foreach (var name in names) Fill(old, name, 9000);
        foreach (var name in beside) Fill(old, name, 1500);
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(Linked("A"));
        await IdentifyAsync(old, isImported: true);
        await FavoriteAllAsync();
        foreach (var name in names)
        {
            File.Move(Path.Combine(old, name), Folder + "-换下来的 " + name);
            Fill(old, name, 9500, "另一部");
        }
        MoveFolder(old, renamed);
        var draft = await OpenAsync("dialog", renamed);
        Assert.Contains("库里的“A”移到了这里，但是", await CommitAsync(draft));
        Assert.Contains("作品 A = A", await RowsAsync());
        draft.IsFileAccepted = true;
        Assert.Null(await CommitAsync(draft));
        Assert.Equal(["作品 B = A"], await RowsAsync());
        Assert.Equal([(1, 1)], await FavoritesAsync());
    }

    /// <summary>
    /// 入了库之后，里面改过一点：删掉一张图、重新存过、拷到只精确到两秒的盘上。程序没有开着的时候改了名，或者和另一部互换了名字，文件夹还是那一个，照样跟得过去，收藏不能指到另一部。
    /// </summary>
    /// <param name="what">70 张图旁边一段花絮，合起来比花絮大。</param>
    [Theory]
    [InlineData("70 张图|花絮.mp4", "deleted")]
    [InlineData("70 张图|花絮.mp4", "added")]
    [InlineData("70 张图|花絮.mp4", "copied")]
    [InlineData("70 本.epub|封面.jpg", "deleted")]
    [InlineData("小说.epub|封面.jpg", "resaved")]
    [InlineData("作品.zip|说明.txt", "resaved")]
    [InlineData("1.jpg;2.jpg;3.jpg|很长的说明.html", "beside")]
    [InlineData("1.mp4|花絮;1.jpg;2.jpg;3.jpg;4.jpg", "beside")]
    public async Task WorkChangedALittleSinceItWasImported_FollowsItsNewName(string what, string change)
    {
        if (!CanProve) return;
        var (names, beside) = SplitWork(what);
        foreach (var isWatched in new[] { false, true })
        {
            var works = new[] { "作品 A", "作品 B" }.Select(work => isWatched ? $"看过的{work}" : work).ToArray();
            Website.RespondAsync = (_, _) => Task.FromResult(Answer("unmatched"));
            foreach (var (work, i) in works.Select((work, i) => (work, i)))
            {
                foreach (var name in names) Fill(At(work), name, 7000 + i);
                foreach (var name in beside) Fill(At(work), name, 9000 + i);
                await ImportAsync(At(work), work);
                await Task.Delay(20);
                var one = At(work, change == "beside" ? beside[^1] : names[^1]);
                if (change is not "added" and not "copied") File.Move(one, $"{Folder}-{work} {change}");
                if (change is "resaved" or "beside") Fill(At(work), Path.GetFileName(one), 7300 + i, "改过的");
                if (change == "added") File.SetLastWriteTimeUtc(Fill(At(work), "以前的.jpg", 7300 + i), DateTime.UtcNow.AddDays(-400));
                if (change == "copied") foreach (var file in Directory.GetFiles(At(work))) File.SetLastWriteTimeUtc(file, new DateTime(File.GetLastWriteTimeUtc(file).Ticks / 20000000 * 20000000, DateTimeKind.Utc));
                if (isWatched) await Use<SourceService>().RunAsync(s => s.RefreshSeenAsync(At(work), default));
            }
            Swap(At(works[0]), At(works[1]));
            await ScanAllAsync();
            Assert.Equal([$"{works[0]} = {works[1]}", $"{works[1]} = {works[0]}"], (await WorksAsync()).Where(row => row.StartsWith(works[0][..^1])));
        }
    }

    /// <summary>
    /// 压缩包解开之后删掉了、说明改过了，还是那一部作品：没有换过的照常入库，库里的在重新挂载之后又改了名，照样认得出来。
    /// </summary>
    /// <param name="change">删掉、改掉、放进来的是什么。unpacked 是解开成了一本小说。</param>
    /// <param name="isBefore">入库之前就变了的。</param>
    [Theory]
    [InlineData(".jpg", 30, "作品.zip", "deleted")]
    [InlineData(".jpg", 3, "作品.zip", "deleted")]
    [InlineData(".jpg", 3, "说明.txt", "deleted")]
    [InlineData(".jpg", 3, "说明.txt", "replaced")]
    [InlineData(".jpg", 5, "作品.zip", "added")]
    [InlineData(".mp3", 5, "作品.zip", "deleted")]
    [InlineData(".mp3", 5, "作品.zip", "added")]
    [InlineData(".txt", 1, "插图.png", "added")]
    [InlineData(".jpg", 30, "作品.zip", "deleted", true)]
    [InlineData(".jpg", 3, "作品.zip", "deleted", true)]
    [InlineData(".jpg", 3, "说明.txt", "deleted", true)]
    [InlineData(".jpg", 3, "说明.txt", "replaced", true)]
    [InlineData(".mp3", 5, "作品.zip", "deleted", true)]
    [InlineData(".jpg", 1, "小说.zip", "unpacked")]
    [InlineData(".jpg", 1, "小说.zip", "unpacked", true)]
    [InlineData(".mp3", 2, "特典.zip", "replaced", true)]
    [InlineData(".mp3", 5, "作品.zip", "replaced", true)]
    public async Task WorkWhoseArchiveWasRemoved_IsStillTheSame(string extension, int count, string beside, string change, bool isBefore = false)
    {
        if (!CanProve || !isBefore && (IsMac || OperatingSystem.IsWindows())) return; // 那两种系统上编号变了就是另一个文件
        var (folder, renamed) = (At("作品"), At("改了名字"));
        for (var i = 1; i <= count; i++) Fill(folder, $"{i:00}{extension}", 7000 - i);
        if (change != "added") Fill(folder, beside, beside is "作品.zip" or "小说.zip" ? 7000 * count + 9000 : 1000);
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("unmatched"));
        var draft = await OpenAsync("form", folder);
        if (isBefore) Change();
        Assert.Null(await CommitAsync(draft));
        if (isBefore) return;
        Change();
        ForgetIdentities("number");
        MoveFolder(folder, renamed);
        await ScanAllAsync();
        Assert.Equal(["改了名字 = A"], await WorksAsync());

        void Change()
        {
            if (change != "added") File.Delete(Path.Combine(folder, beside));
            if (change is "added" or "replaced") Fill(folder, beside, beside == "作品.zip" ? 90000 : 1200, "新的");
            if (change == "unpacked") Fill(folder, "小说.txt", 30000);
        }
    }
}
