using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using NineKgTools.Core.DbContexts;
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
    [InlineData(".mp3", "封面.jpg", "deleted")]
    [InlineData(".mp3", "台本.pdf", "replaced")]
    [InlineData(".mp3", "01.lrc", "deleted")]
    [InlineData(".mp3", "._01.mp3", "added")]
    [InlineData(".mp3", "._01.mp3", "deleted")]
    [InlineData(".mp3", "@eaDir/01.mp3", "added")]
    [InlineData(".mp3", "#recycle/删掉的.mp3", "added")]
    [InlineData(".mp3", ".Trash-1000/files/删掉的.mp3", "added")]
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
        ? (work.Split(' ') is [var count, "本.epub" or "张图"] ? [.. Enumerable.Range(1, int.Parse(count)).Select(i => i.ToString("00") + (work.EndsWith("图") ? ".jpg" : ".epub"))] : work.Split(';'), beside.Split(';', StringSplitOptions.RemoveEmptyEntries)) : throw new ArgumentException(what);

    private static int SizeOf(string beside) => beside is "工具.zip" or "特典.zip" or "很大的广告.jpg" ? 60000 : beside.StartsWith("特别大") ? 300000 : 1500;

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
    [InlineData("20 张图|特别大的广告.mp4")]
    [InlineData("12 张图|特别大的广告.mp4")]
    [InlineData("20 张图|广告 1.mp4;广告 2.mp4;广告 3.mp4;广告 4.mp4;广告 5.mp4")]
    [InlineData("70 本.epub|封面.jpg;封底.jpg;扉页.jpg;彩页.jpg")]
    [InlineData("作品.zip|广告 1.mp4;广告 2.mp4;广告 3.mp4;广告 4.mp4")]
    [InlineData("~小说~.epub|官网.url")]
    [InlineData(".作品.zip|官网.url")]
    [InlineData("作品.log|官网.url")]
    public async Task WholeWorkReplacedButWhatIsBesideIt_IsNotImported(string what)
    {
        var ((names, beside), checks) = (SplitWork(what), 0);
        foreach (var storage in new[] { "", "none", "reused place" })
        {
            if (storage != "") Mount(storage);
            foreach (var isStaged in new[] { false, true })
            {
                var folder = At($"作品{storage}{(isStaged ? "，待入库" : "")}"); // Windows 会去掉名字末尾的空格
                foreach (var name in names) Fill(folder, name, 9000);
                foreach (var name in beside) Fill(folder, name, SizeOf(name));
                if (isStaged) await StageAsync(folder, "A");
                var draft = isStaged ? await LoadAsync(folder) : await OpenAsync("form", folder);
                foreach (var name in names) File.Delete(Path.Combine(folder, name));
                foreach (var name in names) Fill(folder, name, 9500, "另一部");
                Assert.Contains("没有入库", await CommitAsync(draft));
                checks++;
            }
            _storage.Alter = null;
        }
        Assert.Equal((6, 0), (checks, await CountMediasAsync()));
    }

    /// <summary>
    /// 封面旁边放着压缩包和小说。压缩包删掉了，没有换成别的；小说小一些，换成了另一部，另一部可能还要短得多。少得最多的是压缩包，小说换没换过也要看。只删掉压缩包，小说没有动的不用核对，解开之后又露出来一个小压缩包的也是。
    /// </summary>
    /// <param name="now">小说现在有多少个字，30000 是没有动。</param>
    [Theory]
    [InlineData("form", 33000)]
    [InlineData("staged", 33000)]
    [InlineData("form", 2000)]
    [InlineData("staged", 2000)]
    [InlineData("form", 30000)]
    [InlineData("staged", 30000)]
    public async Task NovelReplacedOnceTheBiggerArchiveWasRemoved_IsNotImported(string by, int now)
    {
        foreach (var storage in new[] { "", "none", "reused place" })
        {
            if (storage != "") Mount(storage);
            else if (!CanProve) continue;
            var folder = At($"作品{storage}");
            Fill(folder, "封面.jpg", 1000);
            var (archive, novel) = (Fill(folder, "原稿.zip", 40000), Fill(folder, "正文.epub", 30000));
            var draft = await OpenAsync(by, folder);
            File.Delete(archive);
            if (now == 30000) Fill(folder, "原稿/特典.zip", 3000, "里面的");
            else
            {
                File.Move(novel, $"{folder}-换下来的.epub");
                Fill(folder, "正文.epub", now, "另一部");
                Assert.Contains("没有入库", await CommitAsync(draft));
                Assert.Equal(0, await CountMediasAsync());
                draft.IsFileAccepted = true; // 用户看过，说还是这部作品
            }
            Assert.Null(await CommitAsync(draft));
            Assert.Equal(1, await CountMediasAsync());
            await RemoveAsync(folder);
            _storage.Alter = null;
        }
    }

    /// <summary>
    /// 一段很短的广告旁边放着几千张图。广告没有动，图全换成了另一套，也要核对，记录、收藏和用户改过的候选不跟过去；只是改了名的照常入库，照样跟。5000 张以内的一张张记，再多的合起来记，都一样。
    /// </summary>
    [Theory]
    [InlineData(5000)]
    [InlineData(5001)]
    public async Task ThousandsOfPicturesBesideAnAd_AreToldApart(int count)
    {
        Mount("renumbered folders");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("unmatched"));
        foreach (var by in new[] { "form", "staged" })
        {
            var (one, other, third) = (At(by + "甲"), At(by + "乙"), At(by + "丙"));
            Draw(one, "第一套", 20);

            // 图全删掉了，没有换成别的，和压缩包解开之后删掉一样，不算换过
            var draft = await OpenAsync(by, one);
            foreach (var folder in Directory.GetDirectories(one)) DeleteFolder(folder);
            Assert.Null(await CommitAsync(draft));
            await RemoveAsync(one);

            // 图只是改了名，照常入库。整套换掉的要核对，核对过了才入库
            Draw(one, "第一套", 20);
            draft = await OpenAsync(by, one);
            foreach (var picture in Directory.GetFiles(one, "*.jpg", SearchOption.AllDirectories)) File.Move(picture, Path.Combine(Path.GetDirectoryName(picture)!, "新 " + Path.GetFileName(picture)));
            Assert.Null(await CommitAsync(draft));
            await RemoveAsync(one);
            draft = await OpenAsync(by, one);
            Draw(one, "第二套", 30);
            Assert.Contains("没有入库", await CommitAsync(draft));
            Assert.Equal(0, await CountMediasAsync());
            draft.IsFileAccepted = true;
            Assert.Null(await CommitAsync(draft));
            await RemoveAsync(one);

            // 程序没有开着的时候文件夹改了名，里面没有变的跟过去，又换成了另一套的不跟
            if (by == "staged") await StageAsync(one, "我改过的");
            else
            {
                await ImportAsync(one, "我改过的");
                await FavoriteAllAsync();
            }
            MoveFolder(one, other);
            await ScanAllAsync();
            Assert.Equal([$"{by}乙 = 我改过的"], (await RowsAsync()).Where(row => row.StartsWith(by)));
            Draw(other, "第三套", 25);
            MoveFolder(other, third);
            await ScanAllAsync();
            Assert.Equal([$"{by}丙 = ", $"{by}乙 = 我改过的"], (await RowsAsync()).Where(row => row.StartsWith(by)));
            if (by == "form") Assert.Equal([(1, 1)], (await FavoritesAsync()).Select(media => (1, media.Favorites)));
            await RemoveAsync(other);
        }

        void Draw(string folder, string work, int size) => OneRecordTests.Draw(folder, work, count, size);
    }

    /// <summary>
    /// 广告旁边的图全没有了，放进来的是另一部的歌、视频、书或者压缩包：不是同一种的也是换过了，要核对。程序没有开着的时候文件夹又改了名，标识证明不了的，记录、收藏和用户改过的候选都留在原处，新的名字另外识别，再扫描一遍也一样。
    /// </summary>
    [Theory]
    [InlineData(5000, ".mp3")]
    [InlineData(5001, ".mp3")]
    [InlineData(5001, ".mp4")]
    [InlineData(12, ".mp4")]
    [InlineData(12, ".epub")]
    [InlineData(12, ".zip")]
    public async Task PicturesReplacedByAnotherKind_AreNotTheSameWork(int count, string extension)
    {
        Mount("renumbered folders");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("unmatched"));
        foreach (var by in new[] { "form", "staged" })
        {
            var (one, other) = (At(by + "甲"), At(by + "乙"));
            Draw(one, "第一套", count, 20);
            var draft = await OpenAsync(by, one);
            Replace(one);
            Assert.Contains("没有入库", await CommitAsync(draft));
            draft.IsFileAccepted = true;
            Assert.Null(await CommitAsync(draft));
            await RemoveAsync(one);
            DeleteFolder(one);

            Draw(one, "第一套", count, 20);
            if (by == "staged") await StageAsync(one, "我改过的");
            else
            {
                await ImportAsync(one, "我改过的");
                await FavoriteAllAsync();
            }
            var seen = (await ReadRowAsync(one)).FileKey;
            Assert.Equal(Match.Exact, SeenFile.Compare(seen, new(one, isFolder: true)));
            MoveFolder(one, other);
            Replace(other, onlyDeletes: true);
            Assert.Equal(Match.Part, SeenFile.Compare(seen, new(other, isFolder: true))); // 删掉了的不算换过，也不能当作一点没有变
            Replace(other);
            Assert.Equal(Match.None, SeenFile.Compare(seen, new(other, isFolder: true)));
            for (var again = 0; again < 2; again++)
            {
                await ScanAllAsync();
                Assert.Equal([$"{by}乙 = ", $"{by}甲 = 我改过的"], (await RowsAsync()).Where(row => row.StartsWith(by)));
                if (by == "form") Assert.Equal([1], (await FavoritesAsync()).Select(media => media.Favorites));
            }
            await RemoveAsync(one);
        }

        void Replace(string folder, bool onlyDeletes = false)
        {
            foreach (var pictures in Directory.GetDirectories(folder)) DeleteFolder(pictures);
            for (var i = 1; i <= 12 && !onlyDeletes; i++) Fill(folder, $"{i:00}{extension}", 30000 + i, "另一部");
        }
    }

    /// <summary>
    /// 封面、主题曲旁边的小说没有了，换成了那时不会记下来的种类：歌旁边的图片、很短的文字。看不出那时有没有，一共多出来的不少，就要核对，没有小说那么大也一样。只是删掉了小说，那些本来就在的不用，又放进来一张小图的也不用。
    /// 还剩下一本的，是删掉了不要的：又换了一张很大的封面不用核对，放进来一整套别的才要。
    /// </summary>
    /// <param name="now">换成了什么。kept 是本来就有很多，之后只删掉了小说。left 是还剩下一本很短的。</param>
    [Theory]
    [InlineData("主题曲.mp3", "12 张图", true)]
    [InlineData("封面.jpg", "70 篇短文", true)]
    [InlineData("封面.jpg", "3 篇短文", true)]
    [InlineData("主题曲.mp3", "12 张图, kept", false)]
    [InlineData("封面.jpg", "70 篇短文, kept", false)]
    [InlineData("主题曲.mp3", "1 张图", false)]
    [InlineData("封面.jpg;特典.zip", "1 个压缩包", true)]
    [InlineData("封面.jpg", "9 张图, left", true)]
    [InlineData("主题曲.mp3", "9 张图, left", true)]
    [InlineData("封面.jpg", "1 张图, left", false)]
    [InlineData("主题曲.mp3", "1 张图, left", false)]
    public async Task NovelReplacedByWhatIsNotRecorded_IsCheckedWhenThereIsMuchOfIt(string beside, string now, bool isReplaced)
    {
        foreach (var storage in new[] { "", "none", "reused place" })
        {
            if (storage != "") Mount(storage);
            else if (!CanProve) continue;
            var folder = At($"作品{storage}");
            foreach (var name in beside.Split(';')) Fill(folder, name, 1000);
            var novel = Fill(folder, "小说.epub", 90000);
            if (now.EndsWith("left")) Fill(folder, "番外.epub", 9000);
            if (now.EndsWith("kept")) Put();
            var draft = await OpenAsync("form", folder);
            File.Delete(novel);
            if (!now.EndsWith("kept")) Put();
            var result = await CommitAsync(draft);
            if (isReplaced) Assert.Contains("没有入库", result);
            else Assert.Null(result);
            Assert.Equal(isReplaced ? 0 : 1, await CountMediasAsync());
            if (!isReplaced) await RemoveAsync(folder);
            _storage.Alter = null;

            void Put()
            {
                for (var i = 1; i <= int.Parse(now.Split(' ')[0]); i++) Fill(folder, now.Contains("压缩包") ? $"{i}.zip" : now.Contains("图") ? $"图/{i:00}.jpg" : $"{i:00}.txt", (now.Contains("压缩包") || now == "1 张图, left" ? 20000 : now.EndsWith("left") ? 4000 : 2000) + i, "另外的");
            }
        }
    }

    /// <summary>
    /// 视频、主题曲没有动，旁边的小说没有了，放进来的是另一部的一套图。视频比小说还大，图不到那么多张、平常当作剧照的也一样；旁边本来有插图，一起换掉了，加起来没有变多、连名字都一样的也是。
    /// 要核对，监视不能照写完之后的重记；标识证明不了的存储上改了名，记录和收藏也不能跟过去。
    /// </summary>
    /// <param name="old">旁边本来有几张插图。和换上来的一样多的，名字也一样。</param>
    [Theory]
    [InlineData("广告.mp4", 60000, 0, 12, 3000)]
    [InlineData("广告.mp4", 60000, 0, 9, 6000)]
    [InlineData("主题曲.mp3", 1000, 6, 12, 2000)]
    [InlineData("主题曲.mp3", 30000, 12, 12, 9000)]
    [InlineData("主题曲.mp3", 30000, 60, 60, 5050)]
    public async Task NovelReplacedByPictures_IsNotTheSameWork(string beside, int size, int old, int count, int picture)
    {
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("unmatched"));
        foreach (var storage in new[] { "", "none", "reused place" })
        {
            if (storage != "") Mount(storage);
            else if (!CanProve) continue;
            var folder = At($"作品{storage}");
            Put(folder);
            await StageAsync(folder, "我改过的");
            var (draft, before) = (await LoadAsync(folder), (await ReadRowAsync(folder)).FileKey);
            Replace(folder);
            await Use<SourceService>().RunAsync(s => s.RefreshSeenAsync(folder, default));
            Assert.Equal(before, (await ReadRowAsync(folder)).FileKey);
            Assert.Contains("没有入库", await CommitAsync(draft));
            _storage.Alter = null;
        }
        Mount("renumbered folders");
        var (one, other) = (At("甲"), At("乙"));
        Put(one);
        await ImportAsync(one, "我改过的");
        await FavoriteAllAsync();
        MoveFolder(one, other);
        Replace(other);
        await ScanAllAsync();
        Assert.Equal(["乙 = ", "甲 = 我改过的"], (await WorksAsync()).Where(row => row[0] is '甲' or '乙'));

        void Put(string folder)
        {
            Fill(folder, beside, size);
            Fill(folder, "小说.epub", 20000);
            for (var i = 1; i <= old; i++) Fill(folder, $"插图/{i}.jpg", 5000 + i);
        }

        void Replace(string folder)
        {
            File.Delete(Path.Combine(folder, "小说.epub"));
            if (old > 0) DeleteFolder(Path.Combine(folder, "插图"));
            for (var i = 1; i <= count; i++) Fill(folder, old == count ? $"插图/{i}.jpg" : $"图/{i:00}.jpg", picture + i, "另一部");
        }
    }

    /// <summary>
    /// 封面、广告旁边放着工具、发布说明，和同一个发布者的另一部一模一样，只有正文换成了另一部，或者换成了几首歌。工具再大也说明不了什么，没有了的是正文。
    /// 要核对；标识证明不了的存储上又给文件夹改了名，记录和收藏不能跟过去。
    /// </summary>
    [Theory]
    [InlineData("封面.jpg", 1000, "工具.zip", 60000, "小说.epub", 20000, "另一部.epub", 21000)]
    [InlineData("封面.jpg", 1000, "工具.zip", 300000, "小说.epub", 20000, "另一部.epub", 21000)]
    [InlineData("封面.jpg", 1000, "工具.zip", 60000, "小说.epub", 20000, "主题曲.mp3", 24000)]
    [InlineData("封面.jpg", 1000, "发布说明.pdf", 6000, "小说.epub", 300000, "主题曲.mp3", 20000)]
    [InlineData("广告.mp4", 30000, "工具.zip", 25000, "小说.epub", 20000, "另一部.epub", 22000)]
    [InlineData("广告.mp4", 30000, "发布说明.pdf", 6000, "漫画.zip", 100000, "另一部.zip", 110000)]
    [InlineData("广告.mp4", 100000, "发布说明.pdf", 6000, "小说.epub", 30000, "主题曲.mp3", 60000)]
    public async Task BodyReplacedBesideAnIdenticalExtra_IsNotTheSameWork(string beside, int besideSize, string extra, int extraSize, string body, int size, string now, int newSize)
    {
        foreach (var storage in new[] { "", "none", "reused place" })
        {
            if (storage != "") Mount(storage);
            else if (!CanProve) continue;
            var folder = At($"作品{storage}");
            Put(folder);
            var draft = await OpenAsync("form", folder);
            Replace(folder);
            Assert.Contains("没有入库", await CommitAsync(draft));
            _storage.Alter = null;
        }
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("unmatched"));
        foreach (var storage in new[] { "renumbered folders", "reused name" })
        {
            Mount(storage);
            var (one, other) = (At($"{storage}甲"), At($"{storage}乙"));
            Put(one);
            await ImportAsync(one, storage);
            MoveFolder(one, other);
            Replace(other);
            await ScanAllAsync();
            Assert.Contains($"{storage}甲 = {storage}", await WorksAsync());
        }

        void Put(string folder)
        {
            Fill(folder, beside, besideSize);
            Fill(folder, extra, extraSize);
            Fill(folder, body, size);
        }

        void Replace(string folder)
        {
            File.Move(Path.Combine(folder, body), $"{folder}-换下来的{Path.GetExtension(body)}");
            Fill(folder, now, newSize, "另一部");
        }
    }

    /// <summary>开头的广告没有动，第一部自己的预告片和几首歌删掉了，换成了另一部的一段视频，比预告片小一点、大一点，名字碰巧一样的也是，连大小和时间都一样的也是：要核对。</summary>
    [Theory]
    [InlineData(19000, "另一部.mp4")]
    [InlineData(21000, "另一部.mp4")]
    [InlineData(21000, "预告.mp4")]
    [InlineData(19000, "预告.mp4")]
    [InlineData(20000, "预告.mp4")]
    public async Task TrailerAndSongsReplacedByAnotherVideo_IsNotImported(int size, string now)
    {
        if (!CanProve) return;
        var folder = At("作品");
        Fill(folder, "广告.mp4", 30000);
        var trailer = Fill(folder, "预告.mp4", 20000);
        for (var i = 1; i <= 6; i++) Fill(folder, $"歌/{i:00}.mp3", 10000 + i);
        var (draft, time) = (await OpenAsync("form", folder), File.GetLastWriteTimeUtc(trailer));
        File.Move(trailer, Folder + "-原来的预告.mp4"); // 留着，编号不会马上给新的用
        DeleteFolder(Path.Combine(folder, "歌"));
        Fill(folder, now, size, "另一部");
        if (size == 20000) File.SetLastWriteTimeUtc(trailer, time);
        Assert.Contains("没有入库", await CommitAsync(draft));
    }

    /// <summary>同上，标识证明不了的存储上：名字一样的，大小差得多就是另一段，要核对；只差一点的多半是改过标签，当作还是它。</summary>
    [Theory]
    [InlineData("none", 60000, true)]
    [InlineData("reused place", 60000, true)]
    [InlineData("none", 20100, false)]
    public async Task TrailerOfTheSameNameOnAWeakStorage_IsJudgedByItsSize(string storage, int size, bool isAsked)
    {
        Mount(storage);
        var folder = At("作品");
        Fill(folder, "广告.mp4", 70000);
        var trailer = Fill(folder, "预告.mp4", 20000);
        for (var i = 1; i <= 6; i++) Fill(folder, $"歌/{i:00}.mp3", 30000 + i);
        var draft = await OpenAsync("staged", folder);
        File.Move(trailer, Folder + "-原来的预告.mp4");
        DeleteFolder(Path.Combine(folder, "歌"));
        Fill(folder, "预告.mp4", size, "另一部");
        var result = await CommitAsync(draft);
        if (isAsked) Assert.Contains("不一样了，没有入库", result);
        else Assert.Null(result);
    }

    // “12 张图”是十二张，别的是分号隔开的文件名。大小不够的填到 size 那么大
    private void Put(string folder, string what, int size, string work)
    {
        Directory.CreateDirectory(folder);
        var extension = what.Split(' ')[^1] switch { "张图" => ".jpg", "首歌" => ".mp3", "篇短文" or "本小说" => ".txt", _ => ".cbz" };
        var names = what.Split(' ') is [var count, _] && int.TryParse(count, out var number) ? Enumerable.Range(1, number).Select(i => $"{i:000}{extension}") : what.Split(';');
        foreach (var name in names)
        {
            File.Delete(Path.Combine(folder, name));
            Fill(folder, name, size, work);
        }
    }

    /// <summary>
    /// 整部换成了另一部，旁边附带的几个没有动，分类却是照它们定的：一套图、几十篇短文、一叠压缩的漫画旁边放着一首主题曲、几张封面、几段试听、几页说明。表单里填的、等着确认的都不能直接入库，标识证明得了、证明不了的存储上都是。
    /// </summary>
    [Theory]
    [InlineData("12 张图", "主题曲.mp3")]
    [InlineData("200 张图", "主题曲.mp3")]
    [InlineData("12 张图", "歌 1.mp3;歌 2.mp3;歌 3.mp3;歌 4.mp3")]
    [InlineData("70 篇短文", "封面.jpg")]
    [InlineData("70 篇短文", "主题曲.mp3")]
    [InlineData("作品.zip", "封面.jpg;封底.jpg;盘面.jpg;内页.jpg")]
    [InlineData("作品.zip", "1.jpg;2.jpg;3.jpg;4.jpg;5.jpg;6.jpg;7.jpg;8.jpg;9.jpg;10.jpg")]
    [InlineData("作品.zip", "试听 1.mp3;试听 2.mp3;试听 3.mp3;试听 4.mp3")]
    [InlineData("作品.zip", "说明.txt;安装.txt;更新.txt;版权.txt")]
    [InlineData("20 卷", "广告 1.jpg;广告 2.jpg;广告 3.jpg;广告 4.jpg")]
    public async Task WholeWorkReplacedBesideWhatStayed_IsNotImported(string what, string beside)
    {
        foreach (var storage in new[] { "", "none" })
            foreach (var how in new[] { "form", "staged" })
            {
                if (storage == "" && !CanProve) continue;
                _storage.Alter = null;
                if (storage != "") Mount(storage);
                var (folder, size) = (At($"作品{storage}{how}"), what.EndsWith("短文") ? 3000 : 20000);
                Put(folder, what, size, "第一部");
                Put(folder, beside, what.EndsWith(".zip") ? 150 : 1000, "一样的"); // 压缩包比试看、试听的大得多
                var draft = await OpenAsync(how, folder);
                Put(folder, what, size + 1000, "另一部");
                Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
            }
        Assert.Equal(0, await CountMediasAsync());
    }

    /// <summary>同上，填的编号是给原来那一套的，排队的时候图全换掉了：不能用在换上来的上面。</summary>
    [Fact]
    public async Task PicturesBesideASongReplacedWhileQueued_DoNotTakeTheNumber()
    {
        if (!CanProve) return;
        var folder = At("作品");
        Put(folder, "主题曲.mp3", 1500, "一样的");
        Put(folder, "12 张图", 9000, "第一部");
        Write(At("说明.txt"), "这里还有别的");
        var task = await SubmitAsync(folder, options: PickNumber());
        Put(folder, "12 张图", 9500, "另一部");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("matched", "用户选的"));
        await Runner.ExecuteTaskAsync(task, null);
        Assert.False(IsSuccessful(task));
        Assert.DoesNotContain("作品 = 用户选的", await RowsAsync());
    }

    /// <summary>
    /// 作品就是一两张、三张画，或者一篇很短的小说，整个换成了另一部，旁边的工具、字体、发布说明还一模一样：要核对，不能当作换了封面、说明。入了库的，程序没有开着的时候又给文件夹改了名，收藏不能跟过去。
    /// </summary>
    [Theory]
    [InlineData("插画.png", "工具.zip", 60000)]
    [InlineData("插画.png", "发布说明.pdf", 6000)]
    [InlineData("1.jpg;2.jpg;3.jpg", "工具.zip", 60000)]
    [InlineData("1.jpg;2.jpg;3.jpg", "发布说明.pdf", 6000)]
    [InlineData("短篇.txt", "字体.zip", 60000)]
    public async Task SmallWorkReplacedBesideItsTools_IsAnotherWork(string what, string beside, int size)
    {
        var (then, now) = what == "短篇.txt" ? (4000, 4300) : (9000, 9900);
        foreach (var storage in new[] { "", "none" })
            foreach (var how in new[] { "form", "staged" })
            {
                if (storage == "" && !CanProve) continue;
                _storage.Alter = null;
                if (storage != "") Mount(storage);
                var folder = At($"作品{storage}{how}");
                Put(folder, what, then, "第一部");
                Put(folder, beside, size, "一样的");
                var draft = await OpenAsync(how, folder);
                Put(folder, what, now, "另一部");
                Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
            }
        if (!CanProve) return;
        _storage.Alter = null;
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("unmatched"));
        Put(At("甲"), what, then, "第一部");
        Put(At("甲"), beside, size, "一样的");
        await ImportAsync(At("甲"), "我收藏的");
        foreach (var name in what.Split(';')) File.Move(At("甲", name), $"{Folder}-换下来的 {name}"); // 编号不会马上给新的用
        Put(At("甲"), what, now, "另一部");
        MoveFolder(At("甲"), At("乙"));
        await ScanAllAsync();
        Assert.Contains("甲 = 我收藏的", await WorksAsync());
    }

    /// <summary>一套图旁边的一首歌比所有的图加起来还大一点，无损的常常这样。整套换成了另一部的也要核对，和旁边放着一样大的广告时一样。</summary>
    [Theory]
    [InlineData("主题曲.flac")]
    [InlineData("广告.mp4")]
    public async Task PicturesReplacedBesideSomethingLarger_AreNotImported(string beside)
    {
        foreach (var storage in new[] { "", "none" })
        {
            if (storage == "" && !CanProve) continue;
            if (storage != "") Mount(storage);
            var folder = At("作品" + storage);
            Put(folder, "30 张图", 3000, "第一部");
            Put(folder, beside, 100000, "一样的");
            var draft = await OpenAsync("form", folder);
            Put(folder, "30 张图", 3100, "另一部");
            Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        }
    }

    /// <summary>歌、图、小说一个没动，旁边附带的特典、原图、说明换成了新的一版：不用核对。移动硬盘上入了库的，程序没有开着的时候又给文件夹改了名，收藏照样跟过去。</summary>
    [Theory]
    [InlineData("10 首歌", 8000, "特典.zip", 150000)]
    [InlineData("5 首歌", 8000, "特典.zip", 150000)]
    [InlineData("10 首歌", 8000, "特典.zip", 12000)]
    [InlineData("30 张图", 3000, "原图.zip", 250000)]
    [InlineData("5 本小说", 20000, "插图.zip", 250000)]
    [InlineData("8 张图", 9000, "说明.pdf", 8000)]
    [InlineData("12 张图", 9000, "说明.pdf", 12000)]
    public async Task ExtraUpdatedBesideTheUntouchedWork_IsStillTheSame(string what, int size, string extra, int large)
    {
        void Prepare(string folder)
        {
            Put(folder, what, size, "作品");
            Put(folder, extra, large, "作品");
        }
        foreach (var storage in new[] { "", "none" })
        {
            if (storage == "" && !CanProve) continue;
            if (storage != "") Mount(storage);
            Prepare(At("作品" + storage));
            var draft = await OpenAsync("form", At("作品" + storage));
            Put(At("作品" + storage), extra, large + 900, "新的一版");
            Assert.Null(await CommitAsync(draft));
            await RemoveAsync(At("作品" + storage));
        }
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("unmatched"));
        Mount("renumbered folders");
        Prepare(At("甲"));
        await ImportAsync(At("甲"), "我收藏的");
        Put(At("甲"), extra, large + 900, "新的一版");
        MoveFolder(At("甲"), At("乙"));
        await ScanAllAsync();
        Assert.Contains("乙 = 我收藏的", await WorksAsync());
    }

    /// <summary>扫描图比歌还大的专辑，扫描图有歌大半那么大的单曲，正文还是歌。用户核对过之后，只放进来一张封面、删掉一张扫描图，不算变过。</summary>
    [Theory]
    [InlineData("cover added")]
    [InlineData("scan deleted")]
    [InlineData("cover added", "01.flac;02.flac", 30000, 4000)]
    [InlineData("scan deleted", "01.flac;02.flac", 30000, 4000)]
    public async Task LargeScansBesideACheckedAlbum_AreStillNotItsBody(string what, string songs = "8 首歌", int size = 9000, int scan = 12000)
    {
        if (!CanProve) return;
        var folder = At("专辑");
        Put(folder, songs, size, "第一张");
        Put(At("专辑", "扫描图"), "12 张图", scan, "扫描图");
        var draft = await OpenAsync("form", folder);
        Put(folder, songs, size + 700, "另一张");
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        draft.IsFileAccepted = true;
        if (what == "cover added") Fill(folder, "封面.jpg", 2000);
        else File.Delete(At("专辑", "扫描图", "005.jpg"));
        Assert.Null(await CommitAsync(draft));
    }

    /// <summary>同上，移动硬盘上入了库的，扫描图转成了别的格式、删掉了大半又放进来一张封面，文件夹又改了名：收藏照样跟过去。</summary>
    [Theory]
    [InlineData("converted")]
    [InlineData("most deleted")]
    [InlineData("converted", "01.flac;02.flac", 30000, 4000)]
    public async Task LargeScansTidiedThenRenamedOnAPortableDrive_StillFollow(string what, string songs = "8 首歌", int size = 9000, int scan = 12000)
    {
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("unmatched"));
        Mount("renumbered folders");
        Put(At("甲"), songs, size, "歌");
        Put(At("甲", "扫描图"), "12 张图", scan, "扫描图");
        await ImportAsync(At("甲"), "我收藏的");
        for (var i = 1; i <= (what == "converted" ? 12 : 8); i++) File.Delete(At("甲", "扫描图", $"{i:000}.jpg"));
        if (what == "converted") for (var i = 1; i <= 12; i++) Fill(At("甲"), $"扫描图/{i:000}.webp", scan / 3 + i, "转换过的");
        else Fill(At("甲"), "封面.jpg", 2000);
        MoveFolder(At("甲"), At("乙"));
        await ScanAllAsync();
        Assert.Contains("乙 = 我收藏的", await WorksAsync());
    }

    /// <summary>不提供标识的存储上，三首歌旁边的台本删掉了，最长的一首没有动，另外两首嵌进了封面、大了一两成，名字没有变：只是整理过。</summary>
    [Theory]
    [InlineData(300)]
    [InlineData(6000)]
    public async Task SongsGivenACoverBesideWhatWasRemoved_AreStillTheSame(int cover)
    {
        Mount("none");
        var folder = At("专辑");
        foreach (var (name, size) in new[] { ("01.mp3", 40000), ("02.mp3", 30000), ("03.mp3", 29000), ("台本.pdf", 24000) }) Fill(folder, name, size);
        var draft = await OpenAsync("form", folder);
        File.Delete(At("专辑", "台本.pdf"));
        foreach (var song in new[] { "02.mp3", "03.mp3" }) File.AppendAllText(At("专辑", song), new string('封', cover));
        Assert.Null(await CommitAsync(draft));
    }

    /// <summary>几张一模一样的广告图、彩页旁边一本小一些的小说，小说才是正文：换掉了要核对。很小的说明、赠品，不到四分之一的不用，十几张图的是一套图，也不用。</summary>
    [Theory]
    [InlineData(5, "小说.epub", 15000, true)]
    [InlineData(10, "小说.epub", 15000, true)]
    [InlineData(10, "说明.pdf", 9000, false)]
    [InlineData(16, "说明.pdf", 15000, false)]
    public async Task SmallerBookBesidePictures_IsStillTheWork(int pictures, string book, int size, bool isAsked)
    {
        if (!CanProve) return;
        var folder = At("作品");
        Put(folder, $"{pictures} 张图", 48000 / pictures, "一样的");
        Put(folder, book, size, "第一本");
        var draft = await OpenAsync("form", folder);
        Put(folder, book, size + 1000, "另一本");
        var result = await CommitAsync(draft);
        if (isAsked) Assert.Contains("不一样了，没有入库", result);
        else Assert.Null(result);
    }

    /// <summary>同上，用户核对过现在这一套，点头之后又全换掉了：要再核对。几十篇短文只换掉一篇也是。</summary>
    [Theory]
    [InlineData("12 张图", "12 张图", "主题曲.mp3")]
    [InlineData("70 篇短文", "033.txt", "封面.jpg")]
    public async Task CheckedPicturesBesideASongReplacedAgain_HaveToBeCheckedAgain(string what, string again, string beside)
    {
        if (!CanProve) return;
        var folder = At("作品");
        Put(folder, beside, 1500, "一样的");
        Put(folder, what, 3000, "第一套");
        var draft = await OpenAsync("form", folder);
        Put(folder, what, 3500, "第二套");
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        draft.IsFileAccepted = true;
        Put(folder, again, 3800, "第三套");
        Assert.Contains("又变了，没有入库", await CommitAsync(draft));
        draft.IsFileAccepted = true;
        Assert.Null(await CommitAsync(draft));
    }

    /// <summary>不提供标识的存储上，两套图里的主题曲一模一样。程序没有开着的时候互换了名字：打开的时候说得出那里现在是谁的。</summary>
    [Fact]
    public async Task SwappedPictureSetsThatShareASong_AreToldApart()
    {
        Mount("none");
        foreach (var (name, size) in new[] { ("甲", 9000), ("乙", 9900) })
        {
            File.SetLastWriteTimeUtc(Fill(At(name), "主题曲.mp3", 1500, "一样的"), new DateTime(2026, 1, 2, 3, 4, 6, DateTimeKind.Utc));
            Put(At(name), "12 张图", size, name);
            await ImportAsync(At(name), name + "的资料");
        }
        Swap(At("甲"), At("乙"));
        Assert.Equal(("乙的资料", "甲的资料"), (await FindOccupantAsync(1), await FindOccupantAsync(2)));
    }

    /// <summary>标识证明不了的存储上，一套图、几十篇短文整个换成了另一部，旁边的一首歌、一张封面没有动，文件夹又改了名：收藏不能跟过去。</summary>
    [Theory]
    [InlineData("70 张图", "主题曲.mp3")]
    [InlineData("70 篇短文", "封面.jpg")]
    public async Task WholeWorkReplacedThenRenamedOnAWeakStorage_DoesNotFollow(string what, string beside)
    {
        Mount("renumbered folders");
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("unmatched"));
        Put(At("甲"), beside, 1500, "一样的");
        Put(At("甲"), what, 3000, "第一部");
        await ImportAsync(At("甲"), "我收藏的");
        Put(At("甲"), what, 4000, "另一部");
        MoveFolder(At("甲"), At("乙"));
        await ScanAllAsync();
        Assert.Contains("甲 = 我收藏的", await WorksAsync());
    }

    /// <summary>
    /// 用户只删掉了开头的广告、不要的 PV、说明，换了一张更清楚的封面，又补上了一话，正文一个没动：不用核对。入了库的，程序没有开着的时候又给文件夹改了名，收藏照样跟过去。
    /// </summary>
    [Theory]
    [InlineData("广告.mp4", "12 张图", "deleted")]
    [InlineData("PV.mp4", "1.mp3;2.mp3;3.mp3;4.mp3;5.mp3;6.mp3", "deleted")]
    [InlineData("说明.txt", "作品.zip", "deleted")]
    [InlineData("封面.jpg", "小说.epub", "replaced")]
    [InlineData("封面.jpg", "小说.epub", "deleted")]
    [InlineData("广告.mp4", "12 张图", "deleted, added")]
    public async Task OnlyWhatAccompaniesAWorkWasTidied_IsStillTheSame(string beside, string body, string what)
    {
        if (!CanProve) return;
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("unmatched"));
        void Tidy(string folder)
        {
            File.Move(Path.Combine(folder, beside), $"{folder}-换下来的{Path.GetExtension(beside)}");
            File.Delete($"{folder}-换下来的{Path.GetExtension(beside)}");
            if (what == "replaced") Put(folder, beside, 2500, "更清楚的");
            if (what == "deleted, added") for (var i = 13; i <= 16; i++) Fill(folder, $"{i:000}.jpg", 9000, "新的一话");
        }
        foreach (var name in new[] { "填着的", "收藏的" })
        {
            Put(At(name), beside, 3000, name);
            Put(At(name), body, 9000, name);
        }
        var draft = await OpenAsync("form", At("填着的"));
        Tidy(At("填着的"));
        Assert.Null(await CommitAsync(draft));
        await ImportAsync(At("收藏的"), "我收藏的");
        Tidy(At("收藏的"));
        MoveFolder(At("收藏的"), At("改了名字"));
        await ScanAllAsync();
        Assert.Contains("改了名字 = 我收藏的", await WorksAsync());
        Assert.DoesNotContain("收藏的 = 我收藏的", await WorksAsync());
    }

    /// <summary>
    /// 唯一的一首歌、一段短片没有了，或者换成了另一个，剩下的只有封面、扫描图、剧照、台本：说不清还是不是这部作品，要核对，不管剩下的有多大。
    /// </summary>
    [Theory]
    [InlineData("单曲.mp3", "封面.jpg")]
    [InlineData("单曲.mp3", "12 张图")]
    [InlineData("单曲.mp3", "台本.pdf")]
    [InlineData("短片.mp4", "封面.jpg;封底.jpg")]
    [InlineData("短片.mp4", "12 张图")]
    public async Task OnlyAccompanimentsAreLeft_HasToBeChecked(string work, string beside)
    {
        foreach (var storage in new[] { "", "none" })
            foreach (var what in new[] { "deleted", "replaced" })
            {
                if (storage == "" && !CanProve) continue;
                _storage.Alter = null;
                if (storage != "") Mount(storage);
                var folder = At($"作品{storage}{what}");
                Put(folder, work, 9000, "原来的");
                Put(folder, beside, beside != "12 张图" ? 15000 : work == "短片.mp4" ? 1400 : 4000, "一样的"); // 比短片大一倍的图，短片才是附带的
                var draft = await OpenAsync("staged", folder);
                File.Move(Path.Combine(folder, work), $"{folder}-拿走的{Path.GetExtension(work)}");
                if (what == "replaced") Put(folder, work, 12000, "另一个");
                Assert.Contains("没有入库", await CommitAsync(draft));
            }
    }

    /// <summary>开头的广告删掉了，正文也没有了一大半，或者又放进来一段有剩下的一半大的视频：说不清还是不是这部作品，要核对。</summary>
    [Theory]
    [InlineData("pictures deleted")]
    [InlineData("film added")]
    public async Task MoreThanTheAdWasChanged_HasToBeChecked(string what)
    {
        if (!CanProve) return;
        var folder = At("作品");
        Put(folder, "广告.mp4", 3000, "广告");
        Put(folder, "12 张图", 9000, "作品");
        var draft = await OpenAsync("form", folder);
        File.Delete(Path.Combine(folder, "广告.mp4"));
        if (what == "film added") Put(folder, "正片.mp4", 60000, "另一部");
        else for (var i = 1; i <= 8; i++) File.Delete(Path.Combine(folder, $"{i:000}.jpg"));
        Assert.Contains("没有入库", await CommitAsync(draft));
    }

    /// <summary>三张画整套换成了另一部的，旁边的说明比它们大一倍还多、一模一样，可能每一部里都是它：要核对，收藏也不能跟过去。小说只换了一张封面的只是整理过。</summary>
    [Theory]
    [InlineData(3, true)]
    [InlineData(1, false)]
    public async Task PicturesReplacedBesideALargerBook_AreAskedAboutUnlessItIsOneCover(int count, bool isAsked)
    {
        if (!CanProve) return;
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("unmatched"));
        void Prepare(string folder)
        {
            for (var i = 1; i <= count; i++) Fill(folder, $"{i}.jpg", 9000 + i, "原来的");
            Fill(folder, "书.pdf", 60000, "一样的");
        }
        void Replace(string folder)
        {
            for (var i = 1; i <= count; i++)
            {
                File.Move(Path.Combine(folder, $"{i}.jpg"), $"{folder}-换下来的{i}.bak");
                Fill(folder, $"{i}.jpg", 9900 + i, "另外的");
            }
        }
        Prepare(At("候选"));
        await StageAsync(At("候选"), "我改过的");
        Replace(At("候选"));
        var result = await CommitAsync(await LoadAsync(At("候选")));
        if (isAsked) Assert.Contains("没有入库", result);
        else Assert.Null(result);
        Prepare(At("甲"));
        await ImportAsync(At("甲"), "我收藏的");
        Replace(At("甲"));
        MoveFolder(At("甲"), At("乙"));
        await ScanAllAsync();
        Assert.Contains(isAsked ? "甲 = 我收藏的" : "乙 = 我收藏的", await WorksAsync());
    }

    /// <summary>平常的整理不用多问：单曲旁边比歌还大的封面换了一张，很大的扫描图删掉了、补上了、少了几张、改了名，一套图旁边差不多大的压缩包删掉了、重新打过包。比歌还大的一整套扫描图全换成了另外扫的，分不清是不是另一部，核对一次。</summary>
    [Theory]
    [InlineData("scans deleted", false)]
    [InlineData("scans added", false)]
    [InlineData("some scans deleted", false)]
    [InlineData("scans renamed", false)]
    [InlineData("zip deleted", false)]
    [InlineData("zip packed again", false)]
    [InlineData("large cover replaced", false)]
    [InlineData("scans replaced", true)]
    public async Task ScansAndArchivesTidied_AreAskedAboutOnlyWhenTheyAreMostOfIt(string what, bool isAsked)
    {
        if (!CanProve) return;
        var (folder, scans) = (At("作品"), At("作品", "扫描图"));
        if (what.StartsWith("zip"))
        {
            Put(folder, "30 张图", 3000, "作品");
            Put(folder, "打包.zip", 88000, "作品");
        }
        else
        {
            Put(folder, "1.mp3;2.mp3", 9000, "作品");
            if (what == "large cover replaced") Put(folder, "封面.jpg", 30000, "作品");
            else if (what != "scans added") Put(scans, "12 张图", 6000, "作品");
        }
        var draft = await OpenAsync("form", folder);
        switch (what)
        {
            case "scans deleted": DeleteFolder(scans); break;
            case "scans added": Put(scans, "12 张图", 6000, "后来的"); break;
            case "some scans deleted": foreach (var i in new[] { 1, 2, 3 }) File.Delete(Path.Combine(scans, $"{i:000}.jpg")); break;
            case "scans renamed": foreach (var file in Directory.GetFiles(scans)) File.Move(file, Path.Combine(scans, "BK " + Path.GetFileName(file))); break;
            case "scans replaced": Put(scans, "12 张图", 7000, "另外扫的"); break;
            case "large cover replaced": Put(folder, "封面.jpg", 36000, "更清楚的"); break;
            case "zip deleted": File.Delete(Path.Combine(folder, "打包.zip")); break;
            default: Put(folder, "打包.zip", 88500, "重新打的"); break;
        }
        var result = await CommitAsync(draft);
        if (isAsked) Assert.Contains("不一样了，没有入库", result);
        else Assert.Null(result);
    }

    /// <summary>用同一个引擎做的两个游戏，最大的运行库一模一样，大小和时间都是。标识证明不了的存储上，整个换成了另一个：要核对。只是删掉了一些、多出来存档、打过汉化补丁的照常入库。</summary>
    [Theory]
    [InlineData("none", "replaced", 40)]
    [InlineData("none", "replaced", 15)]
    [InlineData("reused place", "replaced", 40)]
    [InlineData("none", "voices deleted", 15)]
    [InlineData("none", "only the engine is left", 15)]
    [InlineData("none", "translated", 15)]
    [InlineData("none", "played", 15)]
    [InlineData("none", "played", 40)]
    public async Task AnotherGameOfTheSameEngineOnAWeakStorage_IsNotImported(string storage, string what, int count)
    {
        Mount(storage);
        var (folder, time) = (At("游戏"), new DateTime(2024, 1, 2, 3, 4, 6, DateTimeKind.Utc));
        void PutGame(string work, int size)
        {
            foreach (var (name, length) in new[] { ("nw.dll", 50000), ("node.dll", 12000), ("Game.exe", 3000) }) File.SetLastWriteTimeUtc(Fill(folder, name, length, "引擎"), time);
            for (var i = 1; i <= count; i++) Fill(folder, $"www/audio/{i:00}.ogg", size + i, work);
            for (var i = 1; i <= count; i++) Fill(folder, $"www/img/{i:00}.png", size + i, work);
        }
        PutGame("第一个游戏", 8000);
        var draft = await OpenAsync("staged", folder);
        if (what == "replaced")
        {
            DeleteFolder(folder);
            PutGame("另一个游戏", 9000);
            Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
            return;
        }
        if (what == "voices deleted") DeleteFolder(Path.Combine(folder, "www", "audio"));
        else if (what == "only the engine is left") DeleteFolder(Path.Combine(folder, "www"));
        else if (what == "translated") // 图和大半的语音都换了，剩下三分之一
            for (var i = 1; i <= count; i++)
            {
                Put(Path.Combine(folder, "www", "img"), $"{i:00}.png", 11000, "汉化过的");
                if (i <= 10) Put(Path.Combine(folder, "www", "audio"), $"{i:00}.ogg", 9000, "汉化过的");
            }
        else Fill(folder, "www/save/1.rpgsave", 900);
        Assert.Null(await CommitAsync(draft));
    }

    /// <summary>同上，预告片还是原来的那一个，只是改过标签，在原处写的：只是整理过，照常入库。</summary>
    [Theory]
    [InlineData("form")]
    [InlineData("staged")]
    public async Task SongsRemovedBesideARetaggedTrailer_IsStillTheSame(string how)
    {
        if (!CanProve) return;
        var folder = At("作品");
        Fill(folder, "广告.mp4", 30000);
        var trailer = Fill(folder, "预告.mp4", 20000);
        for (var i = 1; i <= 6; i++) Fill(folder, $"歌/{i:00}.mp3", 10000 + i);
        var draft = await OpenAsync(how, folder);
        File.AppendAllText(trailer, "标签长了一些");
        DeleteFolder(Path.Combine(folder, "歌"));
        Assert.Null(await CommitAsync(draft));
    }

    /// <summary>
    /// 几首歌、几段视频没有换，旁边的台本、原声删掉了，只是整理过，不用核对：歌又改过标签（又改了名的也是），视频也删掉了一段，NAS 和系统自己放了很大的缩略图，用户放了字幕和它用的字体、种子、几份歌词、一张高清的封面、几张扫描图、附赠的压缩包、一段 PV，补上了一首。旁边本来有几十张扫描图，一起删掉一张的也是。歌还是大头。
    /// 标识证明不了的存储上又给文件夹改了名，记录和收藏照样跟过去。
    /// </summary>
    /// <param name="what">又做了什么，别的是放进来的。</param>
    [Theory]
    [InlineData(".mp3", "台本.pdf", "tagged")]
    [InlineData(".mp3", "台本.pdf", "tagged and renamed")]
    [InlineData(".mp4", "原声.flac", "one deleted")]
    [InlineData(".mp3", "台本.pdf", "@eaDir/*.mp3/SYNOAUDIO_01APIC_03.jpg")]
    [InlineData(".mp3", "台本.pdf", "#recycle/台本.pdf")]
    [InlineData(".mp3", "台本.pdf", "Thumbs.db")]
    [InlineData(".mp3", "台本.pdf", "作品.torrent")]
    [InlineData(".mp3", "台本.pdf", "README")]
    [InlineData(".mp3", "台本.pdf", "歌词/*.txt")]
    [InlineData(".mp3", "台本.pdf", "扫描图/*.webp")]
    [InlineData(".mp3", "台本.pdf", "特典.zip")]
    [InlineData(".mp3", "台本.pdf", "PV.mp4")]
    [InlineData(".mp3", "台本.pdf", "封面.jpg")]
    [InlineData(".mp3", "台本.pdf", "one scan deleted")]
    [InlineData(".mp3", "台本.pdf", "04.mp3")]
    [InlineData(".mp4", "原声.flac", "01.ass")]
    [InlineData(".mp4", "原声.flac", "字体/黑体.ttf")]
    public async Task WorkTidiedBesideWhatWasRemoved_IsStillTheSame(string extension, string beside, string what)
    {
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("unmatched"));
        if (CanProve)
        {
            var folder = Put("作品");
            var draft = await OpenAsync("form", folder);
            Tidy(folder);
            Assert.Null(await CommitAsync(draft));
            Assert.Equal(1, await CountMediasAsync());
            await RemoveAsync(folder);
        }
        if (what.StartsWith("tagged") || what == "one deleted") return; // 大小变过的、少了的，光看内容认不准，留在原处
        foreach (var storage in new[] { "renumbered folders", "reused name" })
        {
            Mount(storage);
            var (one, other) = (Put($"{storage}甲"), At($"{storage}乙"));
            await ImportAsync(one, storage);
            Tidy(one);
            MoveFolder(one, other);
            await ScanAllAsync();
            Assert.Equal([$"{storage}乙 = {storage}"], (await WorksAsync()).Where(row => row.StartsWith(storage)));
        }

        string Put(string name)
        {
            for (var i = 1; i <= 3; i++) Fill(At(name), $"{i:00}{extension}", 60000 + i);
            for (var i = 1; i <= 12 && extension == ".mp4"; i++) Fill(At(name), $"剧照/{i:00}.jpg", 1500 + i);
            for (var i = 1; i <= 60 && what == "one scan deleted"; i++) Fill(At(name), $"扫描图/{i:00}.jpg", 3000 + i);
            Fill(At(name), beside, 24000);
            return At(name);
        }

        void Tidy(string folder)
        {
            File.Delete(Path.Combine(folder, beside));
            if (what.StartsWith("tagged"))
                foreach (var song in Directory.GetFiles(folder, "*.mp3"))
                {
                    File.AppendAllText(song, "新标签");
                    if (what != "tagged") File.Move(song, song.Replace(".mp3", " 曲名.mp3"));
                }
            else if (what == "one deleted") File.Delete(Path.Combine(folder, "01.mp4"));
            else if (what == "one scan deleted") File.Delete(Path.Combine(folder, "扫描图", "01.jpg"));
            else if (what.Contains('*')) for (var i = 1; i <= 5; i++) Fill(folder, what.Replace("*", $"{i}"), what.EndsWith("txt") ? 1400 : what.StartsWith('@') ? 30000 : 8000);
            else Fill(folder, what, what switch { "04.mp3" => 50000, "封面.jpg" or "特典.zip" or "PV.mp4" => 20000, "README" => 100, _ => 90000 });
        }
    }

    /// <summary>
    /// 旁边的台本删掉了，三首歌里又有一首改过标签，用的是会换掉文件的软件：标识说得清是另一个文件，和换成了另一部里同名的分不清，核对一次。只是一首短的，剩下的还是大头，不用。
    /// </summary>
    [Theory]
    [InlineData("02.mp3", true)]
    [InlineData("片尾.mp3", false)]
    public async Task SongSavedAgainBesideWhatWasRemoved_IsCheckedOnceWhenItIsMostOfTheWork(string song, bool isAsked)
    {
        if (!CanProve) return;
        var folder = At("作品");
        Fill(folder, "01.mp3", 60000);
        Fill(folder, "02.mp3", 50000);
        Fill(folder, "片尾.mp3", 20000);
        Fill(folder, "台本.pdf", 24000);
        var draft = await OpenAsync("form", folder);
        File.Delete(At("作品", "台本.pdf"));
        Retag(At("作品", song));
        Assert.Equal(isAsked, await CommitAsync(draft) != null);
        draft.IsFileAccepted = isAsked;
        if (isAsked) Assert.Null(await CommitAsync(draft));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>一段 PV 旁边的几首歌都改过标签，在原处写的，标识证明得了还是它们：不是换成了别的歌，不用核对。</summary>
    [Fact]
    public async Task SongsTaggedBesideATrailer_AreStillTheSame()
    {
        if (!CanProve) return;
        var folder = At("专辑");
        Fill(folder, "PV.mp4", 9000);
        for (var i = 1; i <= 6; i++) Fill(folder, $"{i:00}.mp3", 8000 + i);
        var draft = await OpenAsync("form", folder);
        foreach (var song in Directory.GetFiles(folder, "*.mp3")) File.AppendAllText(song, "新标签");
        Assert.Null(await CommitAsync(draft));
    }

    /// <summary>以前的版本登记的专辑，没有另外记旁边有哪些扫描图。只删掉了台本，那些图不能当作是换上来的：照常入库；标识证明不了的存储上又给文件夹改了名，记录照样跟过去。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BookletRemovedFromAnAlbumOfTheVersionBefore_IsStillTheSame(bool isRenamed)
    {
        if (isRenamed) Mount("reused name");
        else if (!CanProve) return;
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("unmatched"));
        var (one, other) = (At("甲"), At("乙"));
        for (var i = 1; i <= 3; i++) Fill(one, $"{i:00}.mp3", 30000 + i);
        for (var i = 1; i <= 12; i++) Fill(one, $"扫描图/{i:00}.jpg", 7000 + i);
        var booklet = Fill(one, "台本.pdf", 12000);
        await StageAsync(one, "我改过的");
        var key = (await ReadRowAsync(one)).FileKey!;
        var old = key[..key.IndexOf('&')] + key[key.IndexOfAny(['#', '|'], key.IndexOf('&'))..];
        await Use<MediaDbContext>().RunAsync(db => db.MediaSources.Where(source => source.FileKey == key).ExecuteUpdateAsync(set => set.SetProperty(source => source.FileKey, old)));
        File.Delete(booklet);
        if (isRenamed)
        {
            MoveFolder(one, other);
            await ScanAllAsync();
            Assert.Equal(["乙 = 我改过的"], await WorksAsync());
        }
        else Assert.Null(await CommitAsync(await LoadAsync(one)));
    }

    /// <summary>三首歌旁边有一本更大的画册。画册删掉了，歌只是改了标签、又补上了缺的一首，不用核对。标识证明不了的存储上只有一首改过标签、又给文件夹改了名的，记录和收藏照样跟过去。</summary>
    [Theory]
    [InlineData("tagged", 60000)]
    [InlineData("one more", 60000)]
    [InlineData("one tagged", 60000)]
    [InlineData("one tagged", 12000)]
    public async Task ArtbookRemovedBesideTaggedSongs_IsStillTheSame(string what, int size)
    {
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("unmatched"));
        if (CanProve)
        {
            var folder = Put("作品");
            var draft = await OpenAsync("form", folder);
            Tidy(folder);
            Assert.Null(await CommitAsync(draft));
        }
        if (what != "one tagged") return;
        Mount("reused name");
        var (one, other) = (Put("甲"), At("乙"));
        await ImportAsync(one, "我收藏的");
        Tidy(one);
        MoveFolder(one, other);
        await ScanAllAsync();
        Assert.Contains("乙 = 我收藏的", await WorksAsync());

        string Put(string name)
        {
            for (var i = 1; i <= 3; i++) Fill(At(name), $"{i:00}.mp3", 8000 + i);
            Fill(At(name), "画册.pdf", size);
            return At(name);
        }

        void Tidy(string folder)
        {
            File.Delete(Path.Combine(folder, "画册.pdf"));
            if (what == "one more") Fill(folder, "04.mp3", 7000);
            else foreach (var song in Directory.GetFiles(folder, what == "tagged" ? "*.mp3" : "02.mp3")) File.AppendAllText(song, "标签");
        }
    }

    /// <summary>
    /// 一段 PV、十首歌，旁边的歌词本换成了修正版、特典出了新的一版、剧照转成了别的格式；三首歌、很大的特典旁边的台本换成了修正版。旁边最多的那些一个都没有动，不是换成了另一部，不用核对。
    /// 标识证明不了的存储上又给文件夹改了名，记录和收藏照样跟过去。
    /// </summary>
    [Theory]
    [InlineData("PV.mp4", "歌词本.pdf", "歌词本 修正版.pdf")]
    [InlineData("PV.mp4", "歌词本.pdf", "歌词本.pdf")]
    [InlineData("PV.mp4", "特典.zip", "特典 第 2 版.zip")]
    [InlineData("PV.mp4", "剧照.jpg", "剧照.webp")]
    [InlineData("特典.zip", "台本.pdf", "台本 修正版.pdf")]
    public async Task ExtraUpdatedBesideTheSongs_IsStillTheSame(string beside, string extra, string now)
    {
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("unmatched"));
        var (count, songs) = (extra.StartsWith("剧照") ? 12 : 1, beside == "PV.mp4" ? 10 : 3);
        foreach (var storage in new[] { "", "none" })
        {
            if (storage != "") Mount(storage);
            else if (!CanProve) continue;
            var folder = Put($"专辑{storage}");
            var draft = await OpenAsync("form", folder);
            Update(folder);
            Assert.Null(await CommitAsync(draft));
            await RemoveAsync(folder);
            _storage.Alter = null;
        }
        foreach (var storage in new[] { "renumbered folders", "reused name" })
        {
            Mount(storage);
            var (one, other) = (Put($"{storage}甲"), At($"{storage}乙"));
            await ImportAsync(one, storage);
            Update(one);
            MoveFolder(one, other);
            await ScanAllAsync();
            Assert.Equal([$"{storage}乙 = {storage}"], (await WorksAsync()).Where(row => row.StartsWith(storage)));
        }

        string Put(string name)
        {
            for (var i = 1; i <= songs; i++) Fill(At(name), $"{i:00}.mp3", (songs == 10 ? 8000 : 30000) + i);
            Fill(At(name), beside, songs == 10 ? 30000 : 60000);
            for (var i = 1; i <= count; i++) Fill(At(name), Number(extra, i), 12000 / count);
            return At(name);
        }

        void Update(string folder)
        {
            for (var i = 1; i <= count; i++) File.Delete(Path.Combine(folder, Number(extra, i)));
            for (var i = 1; i <= count; i++) Fill(folder, Number(now, i), 11000 / count, "修正过的");
        }

        string Number(string name, int i) => count == 1 ? name : $"{Path.GetFileNameWithoutExtension(name)}{i:00}{Path.GetExtension(name)}";
    }

    /// <summary>封面旁边的压缩包解开成了几首歌，压缩包和旁边一份很小的台本一起删掉了：没有了的差不多都是压缩包，还是那一部，不用核对。</summary>
    [Theory]
    [InlineData("form")]
    [InlineData("staged")]
    public async Task ArchiveUnpackedAndSmallNotesRemoved_IsStillTheSame(string by)
    {
        foreach (var storage in new[] { "", "none", "reused place" })
        {
            if (storage != "") Mount(storage);
            else if (!CanProve) continue;
            var folder = At($"作品{storage}");
            Fill(folder, "封面.jpg", 1000);
            var (archive, notes) = (Fill(folder, "作品.zip", 40000), Fill(folder, "台本.pdf", 300));
            var draft = await OpenAsync(by, folder);
            File.Delete(archive);
            File.Delete(notes);
            for (var i = 1; i <= 3; i++) Fill(folder, $"{i}.mp3", 15000);
            Assert.Null(await CommitAsync(draft));
            await RemoveAsync(folder);
            _storage.Alter = null;
        }
    }

    /// <summary>
    /// 游戏的程序没有动，音乐都换成了大小和修改时间一样的视频，程序没有开着的时候文件夹又改了名：标识证明不了的，不能当作还是那些音乐跟过去。音乐只是一起改了名的照样跟。
    /// </summary>
    [Theory]
    [InlineData("form", ".mp4")]
    [InlineData("staged", ".mp4")]
    [InlineData("form", ".ogg")]
    [InlineData("staged", ".ogg")]
    public async Task GameWhoseMusicBecameVideos_DoesNotFollow(string by, string now)
    {
        Mount("renumbered folders");
        var (one, other, time) = (At("甲"), At("乙"), new DateTime(2026, 1, 2, 3, 4, 6, DateTimeKind.Utc));
        void Put(string folder, string name, int size) => File.SetLastWriteTimeUtc(Fill(folder, name, size), time);
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("unmatched"));
        Put(one, "Game.exe", 9000);
        for (var i = 1; i <= 3; i++) Put(one, $"{i}.ogg", 8000 + i);
        if (by == "staged") await StageAsync(one, "我改过的");
        else await ImportAsync(one, "我改过的");
        await FavoriteAllAsync();
        MoveFolder(one, other);
        for (var i = 1; i <= 3; i++)
            if (now == ".ogg") File.Move(Path.Combine(other, $"{i}.ogg"), Path.Combine(other, $"第 {i} 首.ogg"));
            else
            {
                File.Delete(Path.Combine(other, $"{i}.ogg"));
                Put(other, $"{i}{now}", 8000 + i);
            }
        for (var again = 0; again < 2; again++)
        {
            await ScanAllAsync();
            Assert.Equal(now == ".ogg" ? ["乙 = 我改过的"] : ["乙 = ", "甲 = 我改过的"], await WorksAsync());
            if (by == "form") Assert.Equal([1], (await FavoritesAsync()).Select(media => media.Favorites));
        }
    }

    /// <summary>
    /// 同上，两套图多得都合起来记，广告一模一样。程序没有开着的时候互换了名字，之后第一个名字又改了、监视收到了通知：各自的记录、收藏跟着自己的图走，不能换到另一套上。没有标识的存储上看不出来，都留在原来的名字上。
    /// </summary>
    /// <param name="ad">广告有多少个字。比所有的图加起来还大的也一样，它说明不了是哪一部。</param>
    [Theory]
    [InlineData("renumbered folders", 30, "丙 = 第二部|乙 = 第一部")]
    [InlineData("reused name", 200000, "丙 = 第二部|乙 = |甲 = 第一部")]
    [InlineData("none", 200000, "丙 = |乙 = 第二部|甲 = 第一部")]
    public async Task ThousandsOfPicturesThatShareAnAd_KeepTheirOwnRecords(string storage, int ad, string expected)
    {
        Mount(storage);
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("unmatched"));
        var (one, other, third) = (At("甲"), At("乙"), At("丙"));
        Draw(one, "第一套", OtherFiles.Most + 1, 20, ad);
        Thread.Sleep(15); // FAT 的创建时间只精确到 10 毫秒
        Draw(other, "第二套", OtherFiles.Most + 1, 25, ad);
        await ImportAsync(one, "第一部");
        await FavoriteAllAsync();
        await ImportAsync(other, "第二部");
        var before = await LinksAsync();
        MoveFolder(one, one + "临时");
        MoveFolder(other, one);
        MoveFolder(one + "临时", other);
        await RenameAndFollowAsync(one, third);
        await ScanAllAsync();
        Assert.Equal(expected.Split('|'), await WorksAsync());
        Assert.Equal(before, await LinksAsync());
        Assert.Equal([1, 0], (await FavoritesAsync()).Select(media => media.Favorites));
    }

    // 一段一样的广告，和这么多张图。分在几个文件夹里，FAT32 上一个文件夹里放几千个很慢。不一个个写日志
    private static void Draw(string folder, string work, int count, int size, int ad = 30)
    {
        if (!File.Exists(Path.Combine(folder, "广告.mp4"))) File.SetLastWriteTimeUtc(Fill(folder, "广告.mp4", ad, "一样的"), new DateTime(2026, 1, 2, 3, 4, 6, DateTimeKind.Utc));
        foreach (var old in Directory.GetFiles(folder, "*.jpg", SearchOption.AllDirectories)) File.Delete(old);
        foreach (var some in Enumerable.Range(1, count).GroupBy(i => Path.Combine(folder, $"第{i / 500 + 1}话")))
        {
            Directory.CreateDirectory(some.Key);
            foreach (var i in some) File.WriteAllText(Path.Combine(some.Key, $"{i:0000}.jpg"), work + new string('图', size + i % 7));
        }
    }

    /// <summary>
    /// 用户核对过的游戏，音乐换成了一段大小和修改时间都一样的视频，排在原来的位置上：不是同一类的，要再核对，不管旁边的图片是一个个记的还是合起来记的。音乐只是改了名的不用。
    /// </summary>
    [Theory]
    [InlineData(60, "片头.mp4")]
    [InlineData(61, "片头.mp4")]
    [InlineData(60, "片头.mp4", true)]
    [InlineData(61, "片头.mp4", true)]
    [InlineData(60, "改了名.ogg")]
    [InlineData(61, "改了名.ogg", true)]
    public async Task MusicSwappedForAVideoOnceTheGameWasChecked_HasToBeCheckedAgain(int count, string now, bool isWriting = false)
    {
        Mount("none");
        var (folder, time) = (At("作品"), new DateTime(2026, 1, 2, 3, 4, 6, DateTimeKind.Utc));
        void Put(string name, int size, string work) => File.SetLastWriteTimeUtc(Fill(folder, name, size, work), time);
        void PutAll(string work, int more)
        {
            Put("Game.exe", 9000 + more, work);
            Put("bgm.ogg", 8000 + more, work);
            for (var i = 1; i <= count; i++) Put($"图/{i:00}.png", 3000 - i + more, work);
        }
        PutAll("第一部", 0);
        var draft = await OpenAsync("form", folder);
        PutAll("另一部", 500);
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        draft.IsFileAccepted = true;
        if (isWriting) _beforeWriting = () => { Swap(); return Task.CompletedTask; };
        else Swap();
        var result = await CommitAsync(draft);
        if (now == "片头.mp4")
        {
            Assert.Contains("没有入库", result);
            Assert.Equal(0, await CountMediasAsync());
            draft.IsFileAccepted = true;
            result = await CommitAsync(draft);
        }
        Assert.Null(result);
        Assert.Equal(1, await CountMediasAsync());

        void Swap()
        {
            _beforeWriting = null;
            if (now == "改了名.ogg") File.Move(Path.Combine(folder, "bgm.ogg"), Path.Combine(folder, now));
            else
            {
                File.Delete(Path.Combine(folder, "bgm.ogg"));
                Put(now, 8500, "一段视频");
            }
        }
    }

    /// <summary>
    /// 里面的全都换过了，修改时间却都在同一秒：每一个都长了一点（或者短了一点），正好和旁边那一个原来一样大。不能因为大小和时间在别的名字上对得上就入库，正文在封面、花絮旁边的也一样。
    /// 只是整理过的还是原来的，照常入库：一起改了名，其中几首改过标签、补了封面、另存成别的格式，删掉几首、补上几首之后重新编过号。只删掉了最大的再重新编过号，又都在同一秒的，和换成了短一点、少一首的分不清，也要核对。
    /// </summary>
    /// <param name="what">
    /// 换成了另一部：shifted 是每一个都长一点，shrunk 是短一点。后面的 renamed 是名字也都换了，reformatted 是换了一种格式，fewer 是还少了几个，cut 是最大的两个没有了，huge 是特别大的一个没有了，led 是最大的那一个用的是别的格式，older 是头上或者末尾那一个的时间更早，moved 是旁边那个很大的附件没有换、只改了名，joined 是后来又放进来一个。
    /// 整理过的，依次做：tagged 是最大的那一个改过标签，swapped 是换成了以前下载的另一份，middle 是中间的两个改过，covered 是最小的那一个加了封面、成了最大的，converted 是最大的那一个另存成别的格式，deleted 是删掉了最大的，added 是前面补上一首，后面的重新编过号，
    /// closed 是只重新编过号，renamed 是一起改了名。改过、补上的时间是新的，以前下载的更早，kept 是改标签的软件留着原来的时间。own times 是本来就各不相同，不然都在同一秒。
    /// </param>
    /// <param name="how">scan 是后台识别的，没有取过样本。</param>
    /// <param name="beside">旁边放着什么，没有换过。</param>
    [Theory]
    [InlineData("shifted", "form", ".png", 70)]
    [InlineData("shifted", "form", ".png", 12)]
    [InlineData("shifted", "form", ".mp3", 14)]
    [InlineData("shifted", "form", ".mp3", 70)]
    [InlineData("shifted", "scan", ".mp3", 14)]
    [InlineData("shifted", "scan", ".mp3", 70)]
    [InlineData("shifted", "form", ".jpg", 70, "花絮.mp4")]
    [InlineData("shifted", "form", ".epub", 12, "封面.jpg")]
    [InlineData("shifted, renamed", "form", ".png", 70)]
    [InlineData("shifted, renamed", "form", ".mp3", 14)]
    [InlineData("shifted, renamed", "scan", ".mp3", 14)]
    [InlineData("shifted, renamed", "scan", ".mp3", 70)]
    [InlineData("shifted, renamed", "form", ".jpg", 70, "花絮.mp4")]
    [InlineData("shifted, renamed", "form", ".epub", 12, "封面.jpg")]
    [InlineData("shifted, reformatted", "scan", ".mp3", 14)]
    [InlineData("shifted, reformatted", "form", ".jpg", 12, "花絮.mp4")]
    [InlineData("shifted, reformatted", "form", ".epub", 12, "封面.jpg")]
    [InlineData("shifted, huge", "form", ".mp3", 14)]
    [InlineData("shifted, huge", "scan", ".mp3", 70)]
    [InlineData("shifted, huge", "form", ".epub", 5, "封面.jpg")]
    [InlineData("shifted, huge", "form", ".jpg", 70, "花絮.mp4")]
    [InlineData("shrunk", "form", ".png", 70)]
    [InlineData("shrunk", "form", ".png", 12)]
    [InlineData("shrunk", "form", ".mp3", 14)]
    [InlineData("shrunk", "form", ".mp3", 70)]
    [InlineData("shrunk", "scan", ".mp3", 14)]
    [InlineData("shrunk", "scan", ".mp3", 70)]
    [InlineData("shrunk", "form", ".jpg", 70, "花絮.mp4")]
    [InlineData("shrunk", "form", ".epub", 12, "封面.jpg")]
    [InlineData("shrunk, renamed", "form", ".png", 70)]
    [InlineData("shrunk, renamed", "form", ".mp3", 14)]
    [InlineData("shrunk, renamed", "scan", ".mp3", 14)]
    [InlineData("shrunk, renamed", "scan", ".mp3", 70)]
    [InlineData("shrunk, renamed", "form", ".jpg", 70, "花絮.mp4")]
    [InlineData("shrunk, renamed", "form", ".epub", 12, "封面.jpg")]
    [InlineData("shrunk, reformatted", "scan", ".mp3", 14)]
    [InlineData("shrunk, reformatted", "form", ".jpg", 12, "花絮.mp4")]
    [InlineData("shrunk, reformatted", "form", ".epub", 12, "封面.jpg")]
    [InlineData("shrunk, huge", "form", ".mp3", 14)]
    [InlineData("shrunk, huge", "scan", ".mp3", 70)]
    [InlineData("shrunk, huge", "form", ".epub", 5, "封面.jpg")]
    [InlineData("shrunk, huge", "form", ".jpg", 70, "花絮.mp4")]
    [InlineData("shifted", "list", ".mp3", 3)]
    [InlineData("shifted, led", "scan", ".mp3", 14)]
    [InlineData("shifted, led", "scan", ".mp3", 70)]
    [InlineData("shifted, led", "form", ".jpg", 24, "花絮.mp4")]
    [InlineData("shifted, older", "scan", ".mp3", 14)]
    [InlineData("shifted, older", "scan", ".mp3", 70)]
    [InlineData("shrunk, older", "form", ".jpg", 24, "花絮.mp4")]
    [InlineData("shifted, moved", "scan", ".mp3", 8, "播放器.zip")]
    [InlineData("shifted, fewer", "form", ".png", 70)]
    [InlineData("shifted, fewer", "scan", ".mp3", 14)]
    [InlineData("shifted, fewer", "form", ".epub", 12, "封面.jpg")]
    [InlineData("shifted, cut", "form", ".png", 70)]
    [InlineData("shifted, cut, renamed", "form", ".png", 12)]
    [InlineData("shrunk, joined", "form", ".mp3", 14)]
    [InlineData("shrunk, joined", "scan", ".mp3", 70)]
    [InlineData("shrunk, joined", "form", ".epub", 12, "封面.jpg")]
    [InlineData("deleted, closed", "form", ".mp3", 14)]
    [InlineData("deleted, closed", "scan", ".mp3", 70)]
    [InlineData("deleted, closed", "form", ".epub", 12, "封面.jpg")]
    [InlineData("renamed", "form", ".png", 70)]
    [InlineData("renamed", "scan", ".mp3", 14)]
    [InlineData("renamed", "form", ".jpg", 70, "花絮.mp4")]
    [InlineData("tagged", "form", ".mp3", 14)]
    [InlineData("tagged, renamed", "form", ".mp3", 14)]
    [InlineData("tagged, renamed", "form", ".mp3", 70)]
    [InlineData("tagged, renamed", "scan", ".mp3", 14)]
    [InlineData("tagged, renamed", "form", ".epub", 12, "封面.jpg")]
    [InlineData("middle, renamed", "scan", ".mp3", 14)]
    [InlineData("middle, renamed", "scan", ".mp3", 70)]
    [InlineData("tagged, middle, renamed", "form", ".mp3", 14)]
    [InlineData("tagged, middle, renamed", "form", ".epub", 12, "封面.jpg")]
    [InlineData("kept, tagged", "form", ".mp3", 14)]
    [InlineData("swapped, renamed", "form", ".mp3", 14)]
    [InlineData("tagged, renamed", "form", ".zip", 8, "下载地址.url")]
    [InlineData("swapped, renamed", "form", ".jpg", 70, "花絮.mp4")]
    [InlineData("kept, tagged, renamed", "form", ".mp3", 14)]
    [InlineData("kept, tagged, renamed", "form", ".mp3", 70)]
    [InlineData("kept, tagged, renamed", "scan", ".mp3", 14)]
    [InlineData("kept, tagged, renamed", "form", ".epub", 12, "封面.jpg")]
    [InlineData("kept, middle, renamed", "scan", ".mp3", 14)]
    [InlineData("kept, tagged, middle, renamed", "form", ".mp3", 14)]
    [InlineData("kept, tagged, middle, renamed", "form", ".epub", 12, "封面.jpg")]
    [InlineData("tagged", "scan", ".mp3", 70)]
    [InlineData("tagged, renamed", "form", ".mp3", 14, "#recycle/删掉的.mp3")]
    [InlineData("covered, renamed", "scan", ".mp3", 8)]
    [InlineData("covered, renamed", "form", ".epub", 2, "封面.jpg")]
    [InlineData("covered, renamed", "form", ".jpg", 70, "花絮.mp4")]
    [InlineData("converted, renamed", "scan", ".mp3", 14)]
    [InlineData("converted, renamed", "form", ".jpg", 12, "花絮.mp4")]
    [InlineData("deleted, added", "form", ".mp3", 14)]
    [InlineData("deleted, added", "scan", ".mp3", 14)]
    [InlineData("deleted, added", "form", ".jpg", 70, "花絮.mp4")]
    [InlineData("added", "form", ".mp3", 14)]
    [InlineData("added", "scan", ".mp3", 14)]
    [InlineData("added", "form", ".epub", 12, "封面.jpg")]
    [InlineData("tagged, added", "form", ".mp3", 14)]
    [InlineData("tagged, added, renamed", "scan", ".mp3", 14)]
    [InlineData("deleted, closed, own times", "form", ".mp3", 14)]
    [InlineData("deleted, closed, own times", "form", ".mp3", 70)]
    [InlineData("deleted, added, own times", "form", ".mp3", 14)]
    [InlineData("tagged, added, renamed, own times", "form", ".mp3", 70)]
    [InlineData("deleted, closed, own times", "scan", ".mp3", 14)]
    [InlineData("deleted, closed, own times", "scan", ".mp3", 70)]
    [InlineData("deleted, added, own times", "scan", ".mp3", 14)]
    [InlineData("tagged, added, renamed, own times", "scan", ".mp3", 70)]
    [InlineData("deleted, closed, own times", "form", ".epub", 12, "封面.jpg")]
    [InlineData("tagged, added, own times", "form", ".jpg", 70, "花絮.mp4")]
    public async Task FilesThatOnlyTradedTheirSizes_AreCheckedUnlessTheyWereTidied(string what, string how, string extension, int count, string beside = "")
    {
        var time = new DateTime(2026, 1, 2, 3, 4, 6, DateTimeKind.Utc);
        var steps = what.Split(", ");
        var (isKept, hasOwnTimes) = (steps.Contains("kept"), steps.Contains("own times"));
        var isUnclear = steps[0] is "shifted" or "shrunk" || what == "deleted, closed";
        foreach (var storage in new[] { "none", "reused place" })
        {
            Mount(storage);
            var folder = At($"作品，{storage}");
            string NameOf(int i) => $"{i:0000}{extension}";
            var names = Enumerable.Range(1, count).Select(NameOf).Concat(extension == ".png" ? ["Game.exe", "main.pak"] : Array.Empty<string>()).ToList();
            void Put(string name, int size, string work, int? minutes) => File.SetLastWriteTimeUtc(Fill(folder, name, size, work), time.AddMinutes(minutes ?? 0));
            void Rename(string from, string to) => File.Move(Path.Combine(folder, from), Path.Combine(folder, to));
            int SizeOf(int i) => i < count ? 2000 - i : 9000;
            for (var i = 0; i < names.Count; i++) Put(names[i], SizeOf(i), "第一部", hasOwnTimes ? i : null);
            if (beside != "") Put(beside, beside.EndsWith(".zip") ? 40000 : 5000, "旁边的", null);
            if (steps.Contains("huge")) Put("特别大的" + extension, 3100, "第一部", null);
            Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork(storage, storage.Length.ToString()));
            if (how == "scan") await IdentifyAsync(folder, isScan: true);
            var draft = how == "scan" ? await LoadAsync(folder) : await OpenAsync(how, folder);
            foreach (var step in steps)
                switch (step)
                {
                    case "shifted" or "shrunk":
                        var more = (step == "shrunk" ? -1 : 1) * (what.Contains("cut") ? 2 : what.Contains("led") || what.Contains("older") || how == "scan" ? 1 : 3);
                        for (var i = 0; i < names.Count; i++) Put(names[i], SizeOf(i) + more, "另一部", null);
                        break;
                    case "fewer": foreach (var name in names[(count - 3)..count]) File.Delete(Path.Combine(folder, name)); names.RemoveRange(count - 3, 3); break;
                    case "cut": foreach (var name in names[count..]) File.Delete(Path.Combine(folder, name)); names.RemoveRange(count, names.Count - count); break;
                    case "led": Rename(names[0], Path.ChangeExtension(names[0], extension == ".mp3" ? ".flac" : ".png")); break;
                    case "older": File.SetLastWriteTimeUtc(Path.Combine(folder, names[steps[0] == "shrunk" ? count - 1 : 0]), time.AddDays(-30)); break;
                    case "moved": Rename(beside, "新 " + beside); break;
                    case "huge": File.Delete(Path.Combine(folder, "特别大的" + extension)); break;
                    case "joined": Put("后来放进来的" + extension, 1200, "后来的", 300); break;
                    case "reformatted": foreach (var name in names) Rename(name, Path.ChangeExtension(name, extension switch { ".mp3" => ".flac", ".jpg" => ".webp", _ => ".mobi" })); break;
                    case "tagged": Put(names[0], SizeOf(0) + 50, "改过标签的第一部", isKept ? null : 100); break;
                    case "swapped": Put(names[0], SizeOf(0) + 50, "以前下载的另一份", -1000); break;
                    case "middle": foreach (var i in new[] { 5, 6 }) Put(names[i], SizeOf(i) + 60 + i, "改过标签的第一部", isKept ? null : 100 + i); break;
                    case "covered": Put(names[count - 1], SizeOf(0) + 60, "加了封面的第一部", 100); break;
                    case "converted":
                        File.Delete(Path.Combine(folder, names[0]));
                        Put(names[0] = Path.ChangeExtension(names[0], extension == ".mp3" ? ".m4a" : ".png"), SizeOf(0) + 60, "另存的第一部", 100);
                        break;
                    case "deleted": File.Delete(Path.Combine(folder, names[0])); names.RemoveAt(0); break;
                    case "added" or "closed":
                        foreach (var name in names) Rename(name, "临时 " + name);
                        if (step == "added") Put("临时 补上的" + extension, 1500, "补上的", 200);
                        names = [.. (step == "added" ? names.Prepend("补上的" + extension) : names).Select((name, i) => { Rename("临时 " + name, NameOf(i + 1)); return NameOf(i + 1); })];
                        break;
                    case "renamed": names = [.. names.Select(name => { Rename(name, "第一部 - " + name); return "第一部 - " + name; })]; break;
                }
            var result = await CommitAsync(draft);
            if (isUnclear)
            {
                Assert.Contains("没有入库", result);
                Assert.Equal(0, await CountMediasAsync());
                draft.IsFileAccepted = true; // 用户看过，说还是这部作品
                result = await CommitAsync(draft);
            }
            Assert.Null(result);
            Assert.Equal(1, await CountMediasAsync());
            await RemoveAsync(folder);
        }
    }

    /// <summary>短片旁边的剧照全都重新下载过，短片没有变，还是原来的：识别之后入库不用核对，入库之后给文件夹改了名，记录和收藏照样跟过去。标识证明不了的存储上只看内容，不能因为剧照有十几张、加起来有短片的六分之一，就当成换了另一部图集。</summary>
    [Theory]
    [InlineData("")]
    [InlineData("none")]
    [InlineData("reused name")]
    [InlineData("renumbered folders")]
    public async Task MovieWhoseStillsWereDownloadedAgain_IsStillTheSame(string storage)
    {
        if (storage == "" && !CanProve) return;
        if (storage != "") Mount(storage);
        var (movie, renamed) = (At("电影"), At("改了名字"));
        Write(At("说明.txt"), "这里还有别的");
        Fill(movie, "正片.mp4", 70000);
        DownloadStills("第一次");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("unmatched"));
        var draft = (await Use<FilesService>().RunAsync(s => s.BeginManualAddAsync(movie))).CreateDraft("A", TopCategory.Video);
        DownloadStills("第二次下载的");
        Assert.Null(await CommitAsync(draft));
        await FavoriteAllAsync();
        if (storage == "none") return; // 没有标识，没有监视的时候改了名的看不出来
        DownloadStills("又下载了一次");
        MoveFolder(movie, renamed);
        await ScanAllAsync();
        Assert.Equal(["改了名字 = A"], await WorksAsync());
        Assert.Equal([(1, 1)], await FavoritesAsync());

        void DownloadStills(string work)
        {
            for (var i = 1; i <= 12; i++) Fill(movie, $"extrafanart/{i:00}.jpg", 1000 + work.Length, work);
        }
    }

    /// <summary>图集里的每一张都一样大，修改时间也都一样，识别之后只是一起改了名，一张没有少，一张没有多：不用核对，几百张也不会卡住。</summary>
    [Theory]
    [InlineData("form", "花絮.mp4")]
    [InlineData("scan", "")]
    public async Task HundredsOfFilesOfTheSameSize_AreStillThereOnceRenamed(string how, string beside)
    {
        var extension = how == "scan" ? ".mp3" : ".bmp";
        foreach (var storage in new[] { "", "none", "reused place" })
        {
            if (storage != "") Mount(storage);
            var folder = At($"作品{storage}");
            foreach (var name in Enumerable.Range(1, 600).Select(i => $"{i:0000}{extension}").Append(beside).Where(name => name != ""))
                File.SetLastWriteTimeUtc(Fill(folder, name, name == beside ? 90000 : 300), new DateTime(2026, 1, 2, 3, 4, 6, DateTimeKind.Utc));
            Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork(storage + "一", $"{storage.Length + 1}"));
            if (how == "scan") await IdentifyAsync(folder, isScan: true);
            var draft = how == "scan" ? await LoadAsync(folder) : await OpenAsync(how, folder);
            foreach (var file in Directory.GetFiles(folder).Where(file => !file.EndsWith(".mp4"))) File.Move(file, Path.Combine(folder, "第一部 - " + Path.GetFileName(file)));
            Assert.Null(await CommitAsync(draft));
            Assert.Equal(1, await CountMediasAsync());
            await RemoveAsync(folder);
            _storage.Alter = null;
        }
    }

    /// <summary>
    /// 游戏里零碎的数据文件只记了最大的十个。识别之后更新过，程序和一个数据文件换成了新的，数据文件又一起改了名：没有记下来的那几个本来就有，不能当作是换上来的。
    /// </summary>
    [Theory]
    [InlineData("none")]
    [InlineData("reused place")]
    public async Task GameUpdatedAndTidied_IsStillTheSame(string storage)
    {
        Mount(storage);
        var (folder, time) = (At("游戏"), new DateTime(2026, 1, 2, 3, 4, 6, DateTimeKind.Utc));
        void Put(string name, int size, string work, int minutes = 0) => File.SetLastWriteTimeUtc(Fill(folder, name, size, work), time.AddMinutes(minutes));
        Put("Game.exe", 6000, "第一版");
        for (var i = 1; i <= 15; i++) Put($"{i:00}.dat", 2000 - i, "第一版");
        var draft = await OpenAsync("form", folder);
        Put("Game.exe", 6100, "第二版", 100);
        Put("02.dat", 2100, "第二版", 100);
        foreach (var file in Directory.GetFiles(folder, "*.dat")) File.Move(file, Path.Combine(folder, "数据 " + Path.GetFileName(file)));
        Assert.Null(await CommitAsync(draft));
        Assert.Equal(1, await CountMediasAsync());
    }

    /// <summary>
    /// 小说旁边放着封面，识别之后先把书都删掉，再写成另一部的，名字、大小和修改时间都一样，编号也马上用上了刚空出来的。标识自己不会变的磁盘上，和专辑一样，不一样的就是另一个文件，要先核对。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BooksWrittenOverTheOnesJustDeleted_AreNotImported(bool isStaged)
    {
        if (!CanProve) return;
        var (folder, names) = (At("作品"), Enumerable.Range(1, 12).Select(i => $"{i:000}.epub").ToArray());
        void Write(string work) { foreach (var name in names) File.SetLastWriteTimeUtc(Fill(folder, name, 9000, work), new DateTime(2026, 1, 2, 3, 4, 6, DateTimeKind.Utc)); }
        Fill(folder, "封面.jpg", 1500);
        Write("第一部");
        if (isStaged) await StageAsync(folder, "A");
        var draft = isStaged ? await LoadAsync(folder) : await OpenAsync("form", folder);
        foreach (var name in names) File.Delete(Path.Combine(folder, name));
        Write("另一部");
        Assert.Contains("没有入库", await CommitAsync(draft));
        Assert.Equal(0, await CountMediasAsync());
    }

    /// <summary>
    /// FAT、exFAT 上入了库的专辑，程序没有开着的时候整理过，又给文件夹改了名：删掉一首、补上一首、重新编过号，最长的那一首改过标签，记录和收藏照样跟过去。
    /// 正文在封面旁边的，整个换成了另一部，每一本都长了一点，正好和旁边那一本原来一样大，不能跟过去。
    /// </summary>
    [Theory]
    [InlineData("reused name", ".mp3", "", true)]
    [InlineData("reused name", ".epub", "封面.jpg", true)]
    [InlineData("reused name", ".epub", "封面.jpg", false)]
    [InlineData("renumbered folders", ".epub", "封面.jpg", true)]
    [InlineData("renumbered folders", ".epub", "封面.jpg", false)]
    [InlineData("renumbered folders", ".jpg", "花絮.mp4", false)]
    public async Task WorkTidiedOnAPortableDrive_FollowsUnlessAllOfItWasReplaced(string storage, string extension, string beside, bool isTidied)
    {
        Mount(storage);
        var (old, renamed, time) = (At("作品"), At("改了名字"), new DateTime(2026, 1, 2, 3, 4, 6, DateTimeKind.Utc));
        void Put(int i, int size, string work, int minute) => File.SetLastWriteTimeUtc(Fill(old, $"{i:00}{extension}", size, work), time.AddMinutes(isTidied ? minute : 0));
        for (var i = 1; i <= 12; i++) Put(i, 3000 - i, "第一部", i);
        if (beside != "") File.SetLastWriteTimeUtc(Fill(old, beside, 5000), time);
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("unmatched"));
        await ImportAsync(old, "A");
        await FavoriteAllAsync();
        if (isTidied)
        {
            File.Delete(Path.Combine(old, $"05{extension}"));
            for (var i = 6; i <= 12; i++) File.Move(Path.Combine(old, $"{i:00}{extension}"), Path.Combine(old, $"{i - 1:00}{extension}"));
            Put(12, 2500, "补上的", 90);
            Put(1, 3050, "改过标签的第一部", 91);
        }
        else for (var i = 1; i <= 12; i++) Put(i, 3001 - i, "另一部", 0);
        MoveFolder(old, renamed);
        await ScanAllAsync();
        Assert.Equal(isTidied ? ["改了名字 = A"] : ["作品 = A", "改了名字 = "], await WorksAsync());
        Assert.Equal([(1, 1)], await FavoritesAsync());
    }

    /// <summary>
    /// 用户核对过之后少了一个，旁边碰巧有一个大小和修改时间都一样的，却是另一类：少了一首歌，封面不能顶替它。确认之前少的、写进去的那一下少的，都要再核对。
    /// </summary>
    /// <param name="lost">少了的那一个。</param>
    /// <param name="alike">和它一样大、时间也一样的。</param>
    [Theory]
    [InlineData("01.mp3;02.mp3", "02.mp3", "cover.jpg")]
    [InlineData("01.mp3;02.mp3", "02.mp3", "cover.jpg", true)]
    [InlineData("01.mp3;02.mp3", "02.mp3", "台本.txt")]
    [InlineData("上.zip;下.zip", "下.zip", "作品.nfo")]
    [InlineData("上.zip;下.zip", "下.zip", "封面.jpg", true)]
    [InlineData("01.mp3;特典.zip", "特典.zip", "台本.pdf")]
    [InlineData("Game.exe;data.pak;lib.dll", "lib.dll", "截图.png")]
    [InlineData("Game.exe;data.pak;bgm.ogg", "bgm.ogg", "save.dat", true)]
    public async Task FileMissingBesideOneOfAnotherKind_HasToBeCheckedAgain(string work, string lost, string alike, bool isWriting = false)
    {
        Mount("none");
        var (folder, names, time) = (At("作品"), work.Split(';'), new DateTime(2026, 1, 2, 3, 4, 6, DateTimeKind.Utc));
        foreach (var name in names) Fill(folder, name, 7000);
        var draft = await OpenAsync("form", folder);
        foreach (var name in names) File.SetLastWriteTimeUtc(Fill(folder, name, name == lost ? 6000 : 9000, "另一部"), time);
        File.SetLastWriteTimeUtc(Fill(folder, alike, 6000, "碰巧一样"), time);
        Assert.Contains("不一样了，没有入库", await CommitAsync(draft));
        draft.IsFileAccepted = true;
        if (isWriting) _beforeWriting = () => { File.Delete(Path.Combine(folder, lost)); return Task.CompletedTask; };
        else File.Delete(Path.Combine(folder, lost));
        Assert.Contains("没有入库", await CommitAsync(draft));
        Assert.Equal(0, await CountMediasAsync());
        draft.IsFileAccepted = true;
        Assert.Null(await CommitAsync(draft));
        Assert.Equal(1, await CountMediasAsync());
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
    /// FAT、exFAT 和不提供标识的存储上，标识证明不了是哪一个文件夹，改名、移动的时候要看内容。同一个发布者的两部，封面、说明、广告一模一样，收藏和改过的候选要跟着正文走：
    /// 正文换成了另一部的不跟过去，原来的名字上放进来另一部的不能留在那里，和没有封面的专辑一样。
    /// </summary>
    /// <param name="storage">renumbered folders 是改一次名文件夹的编号就变，reused name 是编号和创建时间都没有变，见 <see cref="RenameFixture.Mount"/>。</param>
    /// <param name="move">
    /// renamed 是只改了名。replaced 是换了正文再改名。swapped 是两部互换了名字。refilled 是改了名，原来的名字上又放进来另一部。后面的 noticed 是每一次改名监视都收到了通知，那是系统说的，不用看内容。
    /// swapped, missed 是互换名字时漏了第一次的通知，swapped, renamed 是互换的时候程序没有开着，之后第一部又改了名、收到了通知：说的是那里现在的那一部，要认出来是谁。
    /// </param>
    /// <param name="expected">最后哪些名字上登记着哪一部，没有匹配上的为空。</param>
    [Theory]
    [InlineData("renumbered folders", "renamed", "乙 = A")]
    [InlineData("renumbered folders", "replaced", "乙 = |甲 = A")]
    [InlineData("renumbered folders", "swapped", "乙 = A|甲 = B")]
    [InlineData("renumbered folders", "refilled", "乙 = A|甲 = ")]
    [InlineData("reused name", "renamed", "乙 = A")]
    [InlineData("reused name", "replaced", "乙 = |甲 = A")]
    [InlineData("reused name", "refilled", "乙 = A|甲 = ")]
    [InlineData("none", "renamed, noticed", "乙 = A")]
    [InlineData("none", "swapped, noticed", "乙 = A|甲 = B")]
    [InlineData("renumbered folders", "swapped, missed", "乙 = A|甲 = B")]
    [InlineData("renumbered folders", "swapped, renamed", "丙 = B|乙 = A")]
    [InlineData("reused name", "swapped, renamed", "丙 = B|乙 = |甲 = A")]
    [InlineData("none", "swapped, renamed", "丙 = |乙 = B|甲 = A")]
    public async Task WorksThatShareACover_AreToldApartByWhatIsBesideIt(string storage, string move, string expected)
    {
        Mount(storage);
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("unmatched"));
        var number = 10;
        foreach (var what in new[] { "作品.epub|封面.jpg", "作品.epub|比书大的封面.jpg", "作品.zip|说明.txt", "1.mp3;2.mp3;3.mp3;4.mp3|广告.mp4", "1.mp3;2.mp3;3.mp3|" })
            foreach (var isStaged in new[] { false, true })
            {
                var ((names, beside), id) = (SplitWork(what), $"{++number}");
                var (one, other, third) = (At(id + "甲"), At(id + "乙"), At(id + "丙"));
                await AddAsync(one, "A");
                if (move.StartsWith("swapped")) await AddAsync(other, "B");
                if (!isStaged) await FavoriteAllAsync();
                if (move == "replaced")
                {
                    foreach (var name in names) File.Delete(Path.Combine(one, name));
                    Fill("B", one, names);
                }
                foreach (var (from, to) in move.StartsWith("swapped") ? new[] { (one, one + "临时"), (other, one), (one + "临时", other) } : [(one, other)])
                    if (move.EndsWith("noticed") || move.EndsWith("missed") && from != one) await RenameAndFollowAsync(from, to);
                    else MoveFolder(from, to);
                if (move == "swapped, renamed") await RenameAndFollowAsync(one, third);
                if (move == "refilled") Fill("B", one, [.. names, .. beside]);
                await ScanAllAsync();
                Assert.Equal((what, isStaged, expected), (what, isStaged, string.Join('|', (await RowsAsync()).Where(row => row.StartsWith(id)).Select(row => row[id.Length..].Replace(id, "")))));

                async Task AddAsync(string folder, string work)
                {
                    Fill(work, folder, [.. names, .. beside]);
                    if (isStaged) await StageAsync(folder, work + id);
                    else await ImportAsync(folder, work + id);
                    Thread.Sleep(15); // FAT 的创建时间只精确到 10 毫秒，挨着建的两个文件夹会一样，就看不出创建时间换过了
                }

                // 旁边的一模一样，大小、时间也是
                void Fill(string work, string folder, string[] files)
                {
                    foreach (var name in files)
                    {
                        var isBeside = beside.Contains(name);
                        var path = OneRecordTests.Fill(folder, name, isBeside ? name.StartsWith("比书大") ? 30000 : 1500 : 9000 + (work == "A" ? 0 : 700) - Array.IndexOf(names, name) * 10, isBeside ? "一模一样" : work);
                        File.SetLastWriteTimeUtc(path, new DateTime(2026, 1, 2, 3, isBeside ? 4 : work == "A" ? 10 : 20, 6 + 2 * Math.Max(0, Array.IndexOf(names, name)), DateTimeKind.Utc));
                    }
                }
            }
    }

    /// <summary>
    /// 同上，甲乙两个文件夹的标识固定下来，不看运气。程序没有开着的时候互换了名字，之后甲（那里现在是第二部）又改名叫丙，监视收到了通知。第一部其实到了乙那里，第二部到了丙那里，跟不跟过去看凭据：
    /// 编号和创建时间都是它的，或者只剩创建时间是它的、正文也对得上，跟过去，只跟一次。创建时间不是它的，就算编号是也说不清，留在原来的名字上。哪一种都不能把用户改过的资料、收藏换到另一部上。
    /// </summary>
    /// <param name="same">换了名字之后，标识里还是它自己的有哪些。disk 是用磁盘自己的，storage-check 会在 NTFS、FAT32 和 exFAT 上各跑一遍，跟不跟看实际给的标识。</param>
    [Theory]
    [InlineData("number, creation time")]
    [InlineData("creation time")]
    [InlineData("number")]
    [InlineData("")]
    [InlineData("disk")]
    public async Task SwappedFoldersThatShareACover_FollowOnlyWhatIsTheirs(string same)
    {
        Write(At("说明.txt"), "这里还有别的");
        Website.RespondAsync = (_, _) => Task.FromResult(Answer("unmatched"));
        var folders = new ConcurrentDictionary<string, string>(); // 哪个名字上的文件夹，标识固定是什么
        var (number, followed) = (0, 0);
        _log!.Written = entry => { if (entry.RenderMessage() is var text && text.StartsWith("没有在监听的时候改过名") && text.Split("->") is [var from, var to] && from.Contains('甲') && to.Contains('乙')) Interlocked.Increment(ref followed); };
        if (same != "disk")
        {
            Mount("renumbered folders"); // 文件夹改了名，里面的文件的标识不变
            var mounted = _storage.Alter!;
            _storage.Alter = (path, found) => folders.TryGetValue(path, out var identity) && found.State == PathState.Present ? found with { Identity = identity } : mounted(path, found);
        }
        foreach (var isStaged in new[] { false, true })
        {
            var id = isStaged ? "候选" : "入库";
            var (one, other, third) = (At(id + "甲"), At(id + "乙"), At(id + "丙"));
            foreach (var (folder, work) in new[] { (one, "第一部"), (other, "第二部") })
            {
                folders[folder] = Renumber(null);
                Fill(folder, "作品.epub", work == "第一部" ? 9000 : 9700, work);
                File.SetLastWriteTimeUtc(Fill(folder, "封面.jpg", 1500, "一模一样"), new DateTime(2026, 1, 2, 3, 4, 6, DateTimeKind.Utc));
                if (isStaged) await StageAsync(folder, "我改过的" + work);
                else await ImportAsync(folder, "我改过的" + work);
                if (!isStaged && work == "第一部") await FavoriteAllAsync();
                Thread.Sleep(15); // FAT 的创建时间只精确到 10 毫秒
            }
            var (first, second, favorites) = (await ReadRowAsync(one), await ReadRowAsync(other), await FavoritesAsync());
            Move(one, one + "临时");
            Move(other, one);
            Move(one + "临时", other);
            Move(one, third);
            await Use<SourceService>().RunAsync(s => s.MoveAsync(one, third, default));
            var (isFirstKnown, isSecondKnown) = (IsKnown("第一部", first.FileKey, other), IsKnown("第二部", second.FileKey, third));
            if (same != "disk") Assert.Equal((same.Contains("creation"), same.Contains("creation")), (isFirstKnown, isSecondKnown));
            var follows = isFirstKnown && isSecondKnown; // 第二部还占着乙的话，第一部过不去
            for (var again = 0; again < 2; again++) // 再扫描一遍，不会又跟到别处去
            {
                await ScanAllAsync();
                Assert.Equal([$"{id}丙 = {(isSecondKnown ? "我改过的第二部" : "")}", $"{id}乙 = {(!isSecondKnown ? "我改过的第二部" : follows ? "我改过的第一部" : "")}", .. follows ? Array.Empty<string>() : [$"{id}甲 = 我改过的第一部"]],
                    (await RowsAsync()).Where(row => row.StartsWith(id)));
                Assert.Equal((first.Id, second.Id), ((await ReadRowAsync(follows ? other : one)).Id, (await ReadRowAsync(isSecondKnown ? third : other)).Id)); // 还是原来的那一条，收藏、改过的资料都在上面
                Assert.Equal(favorites, await FavoritesAsync());
            }
            Assert.Equal(follows ? 1 : 0, Interlocked.Exchange(ref followed, 0));
        }

        bool IsKnown(string work, string? seen, string place)
        {
            var (before, after) = (SeenFile.ReadIdentity(seen), _storage.Inspect(place).Identity);
            var (isSame, hasSameTime) = (FileIdentity.IsSame(before, after), FileIdentity.HasSameCreationTime(before, after));
            output.WriteLine($"{work}到了{Path.GetFileName(place)}，前后的标识：{before} → {after}，{(isSame ? "整个一样" : hasSameTime ? "创建时间一样，再看正文" : "创建时间不一样，留在原处")}");
            return isSame || hasSameTime;
        }

        void Move(string from, string to)
        {
            folders[to] = Renumber(folders[from]);
            MoveFolder(from, to);
            folders.TryRemove(from, out _);
        }

        // 改了名之后的标识，没有改过名的是新的一个
        string Renumber(string? before)
        {
            var (parts, next) = (before?.Split(':'), ++number);
            return $"win:1:{(parts != null && same.Contains("number") ? parts[2] : $"{next:x}")}:{(parts != null && same.Contains("creation") ? parts[3] : $"1dc0a7b2{next:x}000000")}";
        }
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
