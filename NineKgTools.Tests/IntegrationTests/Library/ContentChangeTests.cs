using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Models.Tasks;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Source;
using NineKgTools.Core.Services.Tasks;
using NineKgTools.Core.Services.Tasks.IdentificationTasks;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>用户平时会整理文件：删掉不要的版本、编辑标签、改名、搬到新硬盘。这些不能当成换了另一部作品，真的换掉了又要看得出来。</summary>
public sealed class ContentChangeTests : LibraryFixture, IDisposable
{
    private static readonly Uri Page = new("https://works.example/item/1");
    private readonly HungStorage _storage = new() { PatientLimit = TimeSpan.FromSeconds(3), RetryAfter = TimeSpan.FromMilliseconds(500) };

    private ScopedOperation<T> Use<T>() where T : notnull => Root.GetRequiredService<ScopedOperation<T>>();
    private ScopedOperation<MediaDbContext> Database => Use<MediaDbContext>();
    private ScopedOperation<PendingIdentificationService> Pending => Use<PendingIdentificationService>();
    private ScopedOperation<SourceService> Sources => Use<SourceService>();
    private MonitorService Monitor => Root.GetRequiredService<MonitorService>();
    private UnifiedTaskService Tasks => Root.GetRequiredService<UnifiedTaskService>();

    protected override void ConfigureServices(IServiceCollection services, Config config)
    {
        services.RemoveAll<StorageProbe>();
        services.AddSingleton<StorageProbe>(_storage);
    }

    public void Dispose() => _storage.Recover();

    private async Task<MediaDraft> StageAsync(string path, string title = "作品", Uri? page = null)
    {
        var audio = Audio("unused.mp3", title);
        (audio.Source, audio.Links) = (new MediaSource(path), [page ?? Page]);
        await Use<FilesService>().RunAsync(s => s.SavePendingAsync(new MediaDraft(audio, WorkMatch.ById("Test", "1") with { Title = title })));
        return (await Pending.RunAsync(s => s.LoadDraftAsync(audio.Source.Id)))!;
    }

    /// <summary>识别之后直接入库。</summary>
    private async Task ImportAsync(string path, string title)
    {
        var draft = await StageAsync(path, title, new($"https://works.example/{Uri.EscapeDataString(title)}"));
        await Use<FilesService>().RunAsync(s => s.CommitAsync(draft));
    }

    private async Task<PendingItemResult> ApproveAsync(MediaDraft draft) =>
        Assert.Single((await Root.GetRequiredService<PendingBatchService>().ApproveAsync([draft])).Items);

    private DraftReview Review(MediaDraft draft) => new(draft, Use<FilesService>(), Use<MediaService>(), Sources);

    private Task<string[]> PathsAsync() => Database.RunAsync(db => db.MediaSources.OrderBy(s => s.Id).Select(s => s.FullPath).ToArrayAsync());

    private static string Write(string path, int length)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, new string('歌', length));
        return path;
    }

    // 不少软件这样保存：写好临时文件，再改名盖过去。文件编号和创建时间都是新的
    private static void SaveThroughATemporaryFile(string path, int length) => File.Move(Write(path + ".tmp", length), path, overwrite: true);

    [Theory]
    [InlineData("largest version deleted", null)] // 有 WAV 和 MP3 两种，删掉占地方的那种
    [InlineData("largest version deleted, empty folder left", null)]
    [InlineData("largest track saved again", null)]
    [InlineData("another version added, largest track gone", null)]
    [InlineData("download finished", null)] // 下载时给没下完的文件加后缀，下完再去掉
    [InlineData("every track renamed and tagged", null)]
    [InlineData("most tracks replaced", "和识别时不一样了")]
    [InlineData("every track converted", "在识别之后不见了")]
    public async Task TidiedAlbum_IsOnlyQuestionedWhenLittleOfItIsLeft(string change, string? reason)
    {
        var album = Directory.CreateDirectory(Path.Combine(Folder, "RJ123456")).FullName;
        string Wav(int i) => Path.Combine(album, "wav", $"0{i}.wav");
        string Mp3(int i) => Path.Combine(album, "mp3", $"0{i}.mp3");
        var suffix = change == "download finished" ? ".!qB" : "";
        int[] tracks = [1, 2, 3, 4];
        foreach (var i in tracks)
        {
            Write(Wav(i) + suffix, 1000 * i);
            Write(Mp3(i) + suffix, 100 * i);
        }
        Write(Path.Combine(album, "cover.jpg"), 20000);
        var draft = await StageAsync(album);
        await Task.Delay(20);
        switch (change)
        {
            case "largest version deleted": Directory.Delete(Path.Combine(album, "wav"), true); break;
            case "largest version deleted, empty folder left": foreach (var i in tracks) File.Delete(Wav(i)); break;
            case "largest track saved again": SaveThroughATemporaryFile(Wav(4), 4001); break;
            case "another version added, largest track gone":
                foreach (var i in tracks) Write(Path.Combine(album, "flac", $"0{i}.flac"), 3000 * i);
                File.Delete(Wav(4));
                break;
            case "download finished":
                foreach (var file in tracks.SelectMany(i => new[] { Wav(i), Mp3(i) }))
                {
                    await File.AppendAllTextAsync(file + suffix, "下完了");
                    File.Move(file + suffix, file);
                }
                break;
            case "most tracks replaced": foreach (var i in tracks.Skip(1)) { SaveThroughATemporaryFile(Wav(i), 1234 * i); SaveThroughATemporaryFile(Mp3(i), 123 * i); } break;
            case "every track renamed and tagged":
                foreach (var file in tracks.SelectMany(i => new[] { Wav(i), Mp3(i) }))
                {
                    await File.AppendAllTextAsync(file, "标签");
                    File.Move(file, Path.Combine(Path.GetDirectoryName(file)!, "曲 " + Path.GetFileName(file)));
                }
                break;
            case "every track converted": foreach (var file in tracks.SelectMany(i => new[] { Wav(i), Mp3(i) })) { File.Delete(file); Write(Path.ChangeExtension(file, ".flac"), 700); } break;
        }
        var result = await ApproveAsync(draft);
        if (reason == null) Assert.True(result.Success, result.Message);
        else Assert.Equal($"文件夹里的“{Path.Combine("wav", "04.wav")}”{reason}，没有入库。请核对还是不是这部作品。", result.Message);
    }

    [Theory]
    [InlineData("one of six left", false)]
    [InlineData("one of six left, times rounded", false)] // 拷过去再拷回来，时间只剩下整秒
    [InlineData("four of six left", true)]
    [InlineData("four of six left, times rounded", true)]
    [InlineData("one format deleted", true)]
    public async Task TracksThatLookTheSame_AreCountedOneByOne(string change, bool isSame)
    {
        // 切成一样长的无损音轨大小都一样，一次拷过来的修改时间也可能一样。只剩一首时，不能说每一首都还在
        var album = Path.Combine(Folder, "专辑");
        var isRounded = change.EndsWith("rounded");
        var time = DateTime.UnixEpoch.AddSeconds(DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeSeconds());
        foreach (var i in new[] { 1, 2, 3, 4, 5, 6 })
        {
            File.SetLastWriteTimeUtc(Write(Path.Combine(album, $"0{i}.wav"), 1000), time.AddMilliseconds(isRounded ? 100 * i : 0));
            if (change == "one format deleted") File.SetLastWriteTimeUtc(Write(Path.Combine(album, $"0{i}.mp3"), 100), time);
        }
        var draft = await StageAsync(album);
        var gone = change.StartsWith("one of six") ? 5 : change.StartsWith("four of six") ? 2 : 6;
        for (var i = 1; i <= 6; i++)
        {
            var track = Path.Combine(album, $"0{i}.wav");
            if (i <= gone) File.Delete(track);
            else File.SetLastWriteTimeUtc(track, time);
        }
        if (change != "one format deleted") Write(Path.Combine(album, "新曲.wav"), 10000);
        var result = await ApproveAsync(draft);
        if (isSame) Assert.True(result.Success, result.Message);
        else Assert.Equal("文件夹里的“01.wav”在识别之后不见了，没有入库。请核对还是不是这部作品。", result.Message);
    }

    [Theory]
    [InlineData("same storage", "在识别之后不见了")] // 删掉了，留下一个空文件夹
    [InlineData("nested storage", "暂时读不到")] // 单独挂载的存储断开了，挂载点是空的
    [InlineData("unknown", "在识别之后不见了")] // 文件系统不提供标识，分不出来
    public async Task EmptySubfolder_IsOnlyAnOutageWhenItWasAnotherStorage(string kind, string reason)
    {
        var album = Path.Combine(Folder, "专辑");
        var disc = Path.Combine(album, "Disc 1");
        var track = Write(Path.Combine(disc, "01.mp3"), 10);
        Write(Path.Combine(album, "cover.jpg"), 5);
        if (kind == "unknown") _storage.Alter = (_, found) => found with { Identity = null };
        if (kind == "nested storage") _storage.Alter = (at, found) => at == track && found.Identity is { } identity ? found with { Identity = Change(identity, device: true) } : found;
        var draft = await StageAsync(album);
        File.Delete(track);
        var review = Review(draft);
        Task<bool> ImportAsync() => review.ImportAsync(d => Use<FilesService>().RunAsync(s => s.CommitAsync(d)));
        Assert.False(await ImportAsync());
        Assert.Contains(reason, review.Error);
        await Task.Delay(1100);
        Assert.Equal(kind != "nested storage", await ImportAsync()); // 看过说明之后可以认定，不会一直卡在这里
    }

    private static string CreatedAt(string identity, DateTime time)
    {
        var parts = identity.Split(':');
        parts[3] = (parts[0] == "win" ? time.ToFileTimeUtc() : new DateTimeOffset(time).ToUnixTimeSeconds()).ToString("x");
        return string.Join(':', parts);
    }

    // 换掉标识里的一部分
    // NTFS 上创建时间变了也认得出来，所以连编号一起变
    private static string Change(string identity, bool device = false, bool created = false) =>
        string.Join(':', identity.Split(':').Select((part, i) => device && i == 1 || created && (i == 3 || i == 2 && identity.StartsWith("win")) ? "7f" : part));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangedContentWithoutCreationTimes_IsLeftToTheUser(bool folder)
    {
        // 有的网络盘不提供创建时间，分不出是编辑过还是换了一个。不能不说一声就用原来的资料入库。
        _storage.Alter = (_, found) => found with { Identity = null };
        var path = folder ? Path.Combine(Folder, "专辑") : Path.Combine(Folder, "作品.mp3");
        var file = Write(folder ? Path.Combine(path, "01.mp3") : path, 10);
        var other = await StageAsync(Write(Path.Combine(Folder, "没有变的.mp3"), 10), "另一部", new("https://works.example/item/2"));
        var draft = await StageAsync(path);
        Write(file, 11);
        Assert.True((await ApproveAsync(other)).Success);
        Assert.Contains("和识别时不一样了", (await ApproveAsync(draft)).Message);
        var review = Review(draft);
        await Task.Delay(1100);
        Assert.True(await review.ImportAsync(d => Use<FilesService>().RunAsync(s => s.CommitAsync(d))), review.Error);
    }

    [Fact]
    public async Task FilesCopiedInTheSameInstant_AreNotTakenForEachOther()
    {
        // 一下子拷进来的小文件，创建时间可能一模一样。大部分换掉之后，没有变过的那一首不能当成最大的那首改了名。
        var album = Path.Combine(Folder, "专辑");
        _storage.Alter = (at, found) => found.Identity == null ? found
            : found with { Identity = Path.GetFileName(at) is ['0', var index, ..] ? $"linux:1:{index}:5:5" : "linux:1:9:6:6" };
        foreach (var i in new[] { 1, 2, 3, 4 }) Write(Path.Combine(album, $"0{i}.mp3"), 1000 * i);
        var draft = await StageAsync(album);
        foreach (var i in new[] { 2, 3, 4 }) File.Delete(Path.Combine(album, $"0{i}.mp3"));
        Write(Path.Combine(album, "别的专辑.mp3"), 9000);
        Assert.Contains("文件夹里的“04.mp3”在识别之后不见了", (await ApproveAsync(draft)).Message);
    }

    [Fact]
    public async Task AnotherFileUnderTheSameNameAtOnce_IsNoticedOnWindows()
    {
        // Windows 上删掉之后很快用同一个名字新建，新文件沿用原来的创建时间，只有文件编号不同。
        var path = Write(Path.Combine(Folder, "作品.mp3"), 10);
        var index = 2;
        _storage.Alter = (at, found) => at == path ? found with { Identity = $"win:1:{index}:a" } : found;
        var draft = await StageAsync(path);
        Write(path, 20);
        index = 3;
        Assert.Contains("和识别时不一样了", (await ApproveAsync(draft)).Message);
    }

    [Theory]
    [InlineData(false)] // 用户还不知道文件换过，在候选里改选
    [InlineData(true)] // 说明过换成了 B，用户看着 B 改选，这时又换成了 C
    [InlineData(true, true)] // C 的大小和修改时间都和 B 一样
    public async Task ChoosingAnotherWork_StillComparesWithTheFileTheUserLookedAt(bool noticed, bool alike = false)
    {
        var path = Write(Path.Combine(Folder, "作品.mp3"), 10);
        var review = Review(await StageAsync(path));
        Task<bool> ImportAsync() => review.ImportAsync(d => Use<FilesService>().RunAsync(s => s.CommitAsync(d)));
        Website.RespondAsync = (query, _) => Task.FromResult<WorkMetadata?>(AudioWork("改选的作品", query.ExternalId));
        var size = 10;
        async Task ReplaceAsync(bool same = false)
        {
            var modified = File.GetLastWriteTimeUtc(path);
            File.Move(path, path + Guid.NewGuid().ToString("N"));
            await Task.Delay(20);
            Write(path, same ? size : size += 10);
            if (same) File.SetLastWriteTimeUtc(path, modified);
        }
        await ReplaceAsync();
        if (noticed)
        {
            Assert.False(await ImportAsync());
            await ReplaceAsync(alike);
        }
        await review.ChooseAsync(new WorkCandidate("Test", "2", "改选的作品", null, 90));
        Assert.Equal(("改选的作品", "入库"), (review.Title, review.ImportText));
        Assert.False(await ImportAsync());
        Assert.Equal(noticed ? "你核对之后，这个位置的内容又变了，没有入库。请再核对一次还是不是这部作品。" : "这个位置的文件和识别时不一样了，没有入库。请核对还是不是这部作品。", review.Error);

        // 看过现在这个之后再选，不用再问一遍
        await review.ChooseAsync(new WorkCandidate("Test", "3", "又改选的作品", null, 80));
        Assert.True(await ImportAsync(), review.Error);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)] // 看过说明之后改选了别的作品
    public async Task PlayingTheFileToCheckIt_DoesNotVoidTheAcceptance(bool folder, bool choose)
    {
        // Samba 没有真正的创建时间，播放一次之后报出来的就变成了修改时间。用户听过、确认是它，不能说内容又变了
        var path = folder ? Path.Combine(Folder, "专辑") : Path.Combine(Folder, "作品.mp3");
        var file = Write(folder ? Path.Combine(path, "01.mp3") : path, 10);
        var isPlayed = false;
        _storage.IsOnNetwork = true;
        _storage.Alter = (at, found) => at == file && isPlayed && found.Identity is { } identity ? found with { Identity = CreatedAt(identity, File.GetLastWriteTimeUtc(file)) } : found;
        Website.RespondAsync = (query, _) => Task.FromResult<WorkMetadata?>(AudioWork("改选的作品", query.ExternalId));
        var review = Review(await StageAsync(path));
        Task<bool> ImportAsync() => review.ImportAsync(d => Use<FilesService>().RunAsync(s => s.CommitAsync(d)));
        File.Move(file, Path.Combine(Folder, "旧版本.mp3"));
        await Task.Delay(1100); // 创建时间在修改时间之前
        await using (var better = File.Create(file))
        {
            await Task.Delay(1100);
            better.Write(new byte[100]);
        }
        Assert.False(await ImportAsync());
        Assert.Contains("请核对还是不是这部作品", review.Error);
        await Task.Delay(1100);
        isPlayed = true;
        if (choose) await review.ChooseAsync(new WorkCandidate("Test", "2", "改选的作品", null, 90));
        Assert.True(await ImportAsync(), review.Error);
        Assert.Equal([path], await PathsAsync());
    }

    [Theory]
    [InlineData(true)] // 用户改选过的候选
    [InlineData(false)] // 没有匹配上，用户自己选了分类
    public async Task TidiedFolder_StillFollowsItsNewName(bool matched)
    {
        var folder = Path.Combine(Folder, "RJ123456");
        Write(Path.Combine(folder, "01.wav"), 1000);
        Write(Path.Combine(folder, "01.mp3"), 100);
        if (matched) await StageAsync(folder, "用户改选的");
        else
        {
            Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(null);
            await Tasks.ExecuteTaskImmediatelyAsync(new SingleSourceIdentificationTask(Root.GetRequiredService<IServiceScopeFactory>(), folder, new IdentificationOptions()));
            await Sources.RunAsync(async s => await s.SetCategoryAsync(await Database.RunAsync(db => db.MediaSources.AsNoTracking().SingleAsync()), TopCategory.Game));
        }
        File.Delete(Path.Combine(folder, "01.wav"));
        var renamed = Path.Combine(Folder, "社团 - 专辑");
        Directory.Move(folder, renamed);
        Assert.Equal(matched ? SourceState.Pending : SourceState.Unidentified, await Sources.RunAsync(s => s.MoveAsync(folder, renamed, default)));
        Assert.Equal([renamed], await PathsAsync());
        if (matched) Assert.True((await ApproveAsync((await Pending.RunAsync(s => s.LoadInboxAsync())).Drafts.Single())).Success);
        else Assert.Equal(TopCategory.Game, await Database.RunAsync(db => db.MediaSources.Select(s => s.PossibleTopCategory).SingleAsync()));
    }

    /// <summary>
    /// 没有匹配上、或者放进待入库之后，又换过版本、放进来很多。重新识别再入库，记下的大小和内容是这次看到的，不是以前登记的，不然以后会当成换过，改名也跟不过去。
    /// </summary>
    [Theory]
    [InlineData("background")] // 后台识别之后自动入库
    [InlineData("page")] // 在页面上重新识别
    [InlineData("page, had a candidate")]
    [InlineData("by hand")] // 手动添加
    public async Task SourceRegisteredEarlier_IsImportedAsItIsNow(string how)
    {
        var folder = Path.Combine(Folder, "专辑");
        void Answer(bool isFound) => Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(isFound ? AudioWork("专辑", "1") : null);
        Task IdentifyAsync(bool isAutomatic) => Tasks.ExecuteTaskImmediatelyAsync(
            new SingleSourceIdentificationTask(Root.GetRequiredService<IServiceScopeFactory>(), folder, new IdentificationOptions { AutoAddToDatabase = isAutomatic }));
        Write(Path.Combine(folder, "01.mp3"), 10);
        Answer(how.EndsWith("candidate"));
        await IdentifyAsync(isAutomatic: false);
        Write(Path.Combine(folder, "01.mp3"), 1000);
        Write(Path.Combine(folder, "02.mp3"), 900);
        Answer(isFound: true);
        if (how == "background") await IdentifyAsync(isAutomatic: true);
        else await Use<FilesService>().RunAsync(async s => await s.CommitAsync(how == "by hand" ? (await s.BeginManualAddAsync(folder)).CreateDraft("专辑", TopCategory.Audio)
            : (await s.IdentifyForPreviewAsync(folder, new IdentificationOptions { SkipCache = true })).Draft!));
        var (source, now) = (await Database.RunAsync(db => db.MediaSources.AsNoTracking().Include(s => s.MediaBase).SingleAsync()), _storage.DescribeWithIdentity(folder).Content!);
        Assert.Equal(now.Size, source.MediaBase?.Size);
        Assert.True(SeenFile.HasSameFiles(source.FileKey, now));
    }

    /// <summary>
    /// 以前没有匹配上的那一部删掉了，正在往同一个名字里拷另一部。识别的时候写了一些，入库之前又写了一些，和以前的那一部碰巧差不多大。记下的要是识别时看到的这一部，不能是以前的。
    /// </summary>
    /// <param name="kind">same engine 是两部游戏里最大的都是同一个引擎的运行库，大小和时间一模一样。</param>
    [Theory]
    [InlineData("file")]
    [InlineData("folder")]
    [InlineData("same engine")]
    public async Task AnotherWorkThatGrowsAsLargeAsTheOneBefore_IsNotRememberedAsIt(string kind)
    {
        var (work, song) = kind == "file" ? (Path.Combine(Folder, "01.mp3"), Path.Combine(Folder, "01.mp3")) : (Path.Combine(Folder, "专辑"), Path.Combine(Folder, "专辑", "01.mp3"));
        var engine = Path.Combine(work, "运行库.mp3");
        Task IdentifyAsync() => Tasks.ExecuteTaskImmediatelyAsync(
            new SingleSourceIdentificationTask(Root.GetRequiredService<IServiceScopeFactory>(), work, new IdentificationOptions { AutoAddToDatabase = true }));
        void Put(int length)
        {
            Write(song, length);
            if (kind == "same engine") File.SetLastWriteTimeUtc(Write(engine, 600), new DateTime(2024, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        }
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(null);
        Put(500);
        await IdentifyAsync();
        if (kind == "file") File.Delete(work);
        else Directory.Delete(work, recursive: true);
        Put(200);
        var size = new MediaSource(work).Content!.Size;
        Website.RespondAsync = (_, _) =>
        {
            File.AppendAllText(song, new string('歌', 280));
            return Task.FromResult<WorkMetadata?>(AudioWork("另一部", "1"));
        };
        await IdentifyAsync();
        var source = await Database.RunAsync(db => db.MediaSources.AsNoTracking().Include(s => s.MediaBase).SingleAsync());
        Assert.Equal(("另一部", size), (source.MediaBase?.Title, source.MediaBase?.Size));
        Assert.Equal(FileIdentity.Read(kind == "same engine" ? engine : song), SeenFile.ReadLargest(source.FileKey)!.Value.File.Identity);
    }

    /// <summary>
    /// 专辑只拷了一半就打开了待入库的页面，监控看到它写完了，来源上记着的已经是整张的。再点入库，用来源上记着的。存储没有真正的创建时间时，往文件夹里放过东西，它的标识就变了，里面最大的那一首还证明得了。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AlbumRefreshedWhileThePageIsOpen_IsImportedAsAWhole(bool isDrifting)
    {
        var folder = Path.Combine(Folder, "专辑");
        if (!FileIdentity.IsProof(FileIdentity.Read(Write(Path.Combine(folder, "01.mp3"), 100)))) return; // 证明不了还是它的，监控不会更新
        var draft = await StageAsync(folder);
        Write(Path.Combine(folder, "02.mp3"), 60);
        Assert.True(await Sources.RunAsync(s => s.RefreshSeenAsync(folder, default)));
        if (isDrifting) _storage.Alter = (place, found) => place == folder && found.Identity?.Split(':', 4) is [var system, var device, var index, _] ? found with { Identity = $"{system}:{device}:{(OperatingSystem.IsWindows() ? "9" : index)}:1" } : found;
        var result = await ApproveAsync(draft);
        Assert.True(result.Success, result.Message);
        var source = await Database.RunAsync(db => db.MediaSources.AsNoTracking().Include(s => s.MediaBase).SingleAsync());
        var now = _storage.DescribeWithIdentity(folder).Content!;
        Assert.Equal((now.Size, true), (source.MediaBase!.Size, SeenFile.HasSameFiles(source.FileKey, now)));
    }

    /// <summary>入库之前核对完了，还没有写进去，监控看到它写完了，来源上记着的已经是写完之后的。这时写进去的话又成了写到一半的，所以先不入库，再点一次就好。</summary>
    [Fact]
    public async Task SourceRefreshedWhileItIsImported_IsNotPutBack()
    {
        var path = Write(Path.Combine(Folder, "作品.mp3"), 10);
        if (!FileIdentity.IsProof(FileIdentity.Read(path))) return; // 证明不了还是它的，监控不会更新
        var (draft, looks) = (await StageAsync(path), 0);
        _storage.Alter = (place, found) =>
        {
            if (place != path || ++looks != 2) return found; // 写进去之前最后一次核对
            File.AppendAllText(path, "写完了");
            Assert.True(Sources.RunAsync(s => s.RefreshSeenAsync(path, default)).GetAwaiter().GetResult());
            return found;
        };
        Assert.Contains("刚刚变化过", (await ApproveAsync(draft)).Message);
        Assert.Empty(await Database.RunAsync(db => db.Medias.ToListAsync()));
        var result = await ApproveAsync(draft);
        Assert.True(result.Success, result.Message);
        var source = await Database.RunAsync(db => db.MediaSources.AsNoTracking().Include(s => s.MediaBase).SingleAsync());
        Assert.Equal((new FileInfo(path).Length, true), (source.MediaBase!.Size, SeenFile.HasSameContent(source.FileKey, path)));
    }

    /// <summary>同一部作品在两个窗口里同时点了入库，这一边写进去之前，另一边刚刚写完。两边都算成功，库里只有一部。</summary>
    [Fact]
    public async Task WorkImportedTwiceAtOnce_IsImportedOnce()
    {
        var (mine, other, looks) = (Audio("作品.mp3", "作品"), Audio("作品.mp3", "作品"), 0);
        var path = mine.Source!.FullPath;
        _storage.Alter = (place, found) =>
        {
            if (place == path && ++looks == 2) SaveAsync(other).GetAwaiter().GetResult();
            return found;
        };
        await SaveAsync(mine);
        Assert.Equal([mine.Id], await Database.RunAsync(db => db.Medias.Select(m => m.Id).ToArrayAsync()));
        Assert.Equal(mine.Id, other.Id);
    }

    /// <summary>先拷完封面，停了一会儿就识别了，分类是按图片猜的。歌拷完之后再识别，要按现在的内容去找音声的站点。用户自己选过分类的不动。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FolderThatOnlyHadACover_IsLookedUpByWhatItHasNow(bool isChosen)
    {
        var folder = Path.Combine(Folder, "专辑");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(null);
        Task IdentifyAsync() => Tasks.ExecuteTaskImmediatelyAsync(new SingleSourceIdentificationTask(Root.GetRequiredService<IServiceScopeFactory>(), folder, new IdentificationOptions()));
        Task<MediaSource> FindAsync() => Database.RunAsync(db => db.MediaSources.AsNoTracking().SingleAsync());
        Write(Path.Combine(folder, "cover.jpg"), 10);
        await IdentifyAsync();
        Assert.Equal((TopCategory.Picture, 0), ((await FindAsync()).PossibleTopCategory, Website.Calls));
        if (isChosen) await Sources.RunAsync(async s => await s.SetCategoryAsync(await FindAsync(), TopCategory.Game));
        Write(Path.Combine(folder, "01.mp3"), 100);
        await IdentifyAsync();
        Assert.Equal(isChosen ? (TopCategory.Game, 0) : (TopCategory.Audio, 1), ((await FindAsync()).PossibleTopCategory, Website.Calls));
    }

    /// <summary>等着确认的也一样：监控在后台把记下的内容换成了写完之后的，类别要跟着换，之后重新识别才会去问音声的站点。用户自己选过的不动。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CandidateThatOnlyHadACover_IsLookedUpByWhatItHasNow(bool isChosen)
    {
        var folder = Path.Combine(Folder, "专辑");
        Write(Path.Combine(folder, "cover.jpg"), 10);
        var draft = await StageAsync(folder);
        if (isChosen) await Sources.RunAsync(async s => await s.SetCategoryAsync((await s.GetDetailsAsync(draft.Source.Id))!, TopCategory.Game));
        Write(Path.Combine(folder, "01.mp3"), 100);
        Assert.True(await Sources.RunAsync(s => s.RefreshSeenAsync(folder, default)));
        await Use<FilesService>().RunAsync(s => s.IdentifyForPreviewAsync(folder, new IdentificationOptions { SkipCache = true }));
        Assert.Equal(isChosen ? 0 : 1, Website.Calls);
    }

    /// <summary>没匹配上的专辑，有一次里面的一个文件夹读不出来，只看得到旁边的封面。不能按看到的这一部分改分类，读得到之后还是去问音声的站点。</summary>
    [Fact]
    public async Task FolderThatCannotBeReadInFullOnce_KeepsItsCategory()
    {
        var folder = Path.Combine(Folder, "专辑");
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(null);
        Task IdentifyAsync() => Tasks.ExecuteTaskImmediatelyAsync(new SingleSourceIdentificationTask(Root.GetRequiredService<IServiceScopeFactory>(), folder, new IdentificationOptions()));
        Write(Path.Combine(folder, "cover.jpg"), 10);
        Write(Path.Combine(folder, "Disc 1", "01.mp3"), 100);
        await IdentifyAsync();
        _storage.AlterListing = source =>
        {
            source.Content = new SourceContent(0, new Dictionary<TopCategory, int> { [TopCategory.Picture] = 1 }) { IsPartial = true };
            source.PossibleTopCategory = source.Content.Category;
            return source;
        };
        await IdentifyAsync();
        _storage.AlterListing = null;
        await IdentifyAsync();
        Assert.Equal((TopCategory.Audio, 3), (await Database.RunAsync(db => db.MediaSources.Select(s => s.PossibleTopCategory).SingleAsync()), Website.Calls));
    }

    /// <summary>识别的时候，标识和内容是分开读的，中间换成了另一个文件。记下来的要是同一个的，不能拼在一起：以后会跟到原来那个去了的地方。</summary>
    [Fact]
    public async Task FileReplacedWhileItIsLookedAt_IsRecordedAsOneFile()
    {
        var (path, isReplaced) = (Path.Combine(Folder, "作品.mp3"), false);
        Write(path, 10);
        Write(Path.Combine(Folder, "另一个.mp3"), 20);
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(null);
        _storage.AlterListing = source =>
        {
            if (isReplaced) return source;
            isReplaced = true;
            File.Move(Path.Combine(Folder, "另一个.mp3"), path, overwrite: true);
            return new MediaSource(path);
        };
        await Tasks.ExecuteTaskImmediatelyAsync(new SingleSourceIdentificationTask(Root.GetRequiredService<IServiceScopeFactory>(), path, new IdentificationOptions()));
        Assert.True(isReplaced);
        var seen = await Database.RunAsync(db => db.MediaSources.Select(s => s.FileKey).SingleAsync());
        Assert.Equal((FileIdentity.Read(path), new FileInfo(path).Length), (SeenFile.ReadIdentity(seen), SeenFile.ReadSize(seen)));
    }

    /// <summary>
    /// 每看一遍，读完内容就又换成了另一个。看三遍还说不清是哪一个的，不能把这一个的标识和那一个的内容拼在一起记下来，也不能当成识别过了，留着以后再试。不再换了之后，记下来的是同一个的。
    /// </summary>
    /// <param name="isFirstUnknown">第一次没能读到标识。</param>
    /// <param name="isNumberReused">编号还是原来那个的，只有创建时间不一样。Linux 上删掉之后马上再建一个，常常就是这样。</param>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task FileThatKeepsBeingReplaced_IsTriedAgainLater(bool isFirstUnknown, bool isNumberReused)
    {
        var (path, looks, times) = (Path.Combine(Folder, "作品.mp3"), 0, 0);
        string Next(int i) => Path.Combine(Folder, $"第 {i} 个.tmp");
        Write(path, 10);
        for (var i = 1; i <= 9; i++) Write(Next(i), 10 + i * 10);
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(AudioWork("作品", "1"));
        if (isFirstUnknown) _storage.Alter = (place, found) => place == path && looks == 0 ? found with { Identity = null } : found;
        if (isNumberReused) _storage.Alter = (place, found) => place == path ? found with { Identity = $"linux:1:2:{(times + 1) * 100:x}:0" } : found;
        _storage.AlterListing = source =>
        {
            looks++;
            File.Move(Next(++times), path, overwrite: true);
            return source;
        };
        Assert.Null(await _storage.SeeAsync(path, default));
        Assert.Equal(3, looks);
        var task = new SingleSourceIdentificationTask(Root.GetRequiredService<IServiceScopeFactory>(), path, new IdentificationOptions { AutoAddToDatabase = true });
        Assert.True((await Tasks.ExecuteTaskImmediatelyAsync(task)).Retryable);
        var failed = await Database.RunAsync(db => db.MediaSources.AsNoTracking().SingleAsync());
        Assert.Equal((null, SiteProblem.Storage, 0), (failed.FileKey, failed.SiteFailures!.Single().Problem, Website.Calls));

        _storage.AlterListing = null;
        await Tasks.ExecuteTaskImmediatelyAsync(new SingleSourceIdentificationTask(Root.GetRequiredService<IServiceScopeFactory>(), path, new IdentificationOptions { AutoAddToDatabase = true }));
        var saved = await Database.RunAsync(db => db.MediaSources.AsNoTracking().Include(s => s.MediaBase).SingleAsync());
        Assert.Equal((failed.Id, "作品", isNumberReused ? $"linux:1:2:{(times + 1) * 100:x}:0" : FileIdentity.Read(path), new FileInfo(path).Length),
            (saved.Id, saved.MediaBase?.Title, SeenFile.ReadIdentity(saved.FileKey), SeenFile.ReadSize(saved.FileKey)));
    }

    /// <summary>
    /// 看的时候换成了另一个，有的一样大、修改时间也一样，看不出换过，编号还可能重用。不管在哪一步换、换几次，记下来的标识、大小和时间都要是同一个的：
    /// 配错了的话，以后核对时标识一样，会当成没有换过，直接入库。
    /// </summary>
    /// <param name="isNumberReused">编号都一样，只有创建时间不同。</param>
    /// <param name="what">换的是什么：单个的文件，一整张专辑，专辑里面的一首。</param>
    [Theory]
    [InlineData(false, "file")]
    [InlineData(true, "file")]
    [InlineData(false, "album")]
    [InlineData(true, "album")]
    [InlineData(false, "song")]
    [InlineData(true, "song")]
    public async Task FilesThatLookTheSame_AreNeverMixedUp(bool isNumberReused, string what)
    {
        var (path, time, random, recorded) = (Path.Combine(Folder, what == "file" ? "作品.mp3" : "专辑"), DateTime.UtcNow.AddDays(-1), new Random(18), 0);
        string FileAt(string place) => what == "file" ? place : Path.Combine(place, "01.mp3");
        for (var round = 0; round < 600; round++)
        {
            var files = Enumerable.Range(0, 5).Select(Put).ToArray(); // 依次放进来的，有的一样，有的大一些，有的只有时间不一样
            var (now, step, changes) = (-1, 0, random.Next(1 << 12)); // 在哪几步换
            Replace();
            _storage.Alter = (place, found) =>
            {
                if (place != path && place != FileAt(path)) return found;
                ChangeNow();
                var read = found with { Identity = Identify(now, isInside: place != path), Stamp = place == FileAt(path) ? FileStamp.Read(place) : null };
                ChangeNow(); // 刚刚读完就换
                return read;
            };
            _storage.AlterListing = _ =>
            {
                ChangeNow();
                return new MediaSource(path);
            };
            var seen = await _storage.SeeAsync(path, default);
            while (now + 1 < files.Length) Replace();
            if (what == "song") foreach (var left in Directory.GetDirectories(Folder)) Directory.Delete(left, recursive: true);
            if (SeenFile.ReadLargest(seen) is not { File: { Stamp: { } stamp } largest }) continue;
            var which = new[] { (Identity: SeenFile.ReadIdentity(seen), IsInside: false), (largest.Identity, IsInside: what != "file") }.Where(one => one.Identity is { Length: > 0 } && (one.IsInside || what != "song"))
                .Select(one => Enumerable.Range(0, files.Length).Single(i => Identify(i, one.IsInside) == one.Identity)).Distinct().ToArray();
            Assert.True(which.Length < 2 && which.All(i => files[i] == stamp), $"第 {round} 组，标识是第 {string.Join('、', which)} 个的，大小和时间是 {stamp}，放进来的是 {string.Join('，', files)}");
            recorded += which.Length;

            void ChangeNow()
            {
                if ((changes >> step++ & 1) != 0 && random.Next(2) == 0 && now + 1 < files.Length) Replace();
            }
            void Replace()
            {
                if (what == "album" && Directory.Exists(path)) Directory.Delete(path, recursive: true);
                if (what == "album" || !Path.Exists(path)) Directory.Move(path + ++now, path);
                else File.Move(FileAt(path + ++now), FileAt(path), overwrite: true);
            }
        }
        Assert.InRange(recorded, 100, 600);

        string Identify(int file, bool isInside) => what == "song" && !isInside ? "linux:1:1:1:0" : $"linux:{(isInside ? 2 : 1)}:{(isNumberReused ? 7 : 100 + file):x}:{100 + file:x}:0";
        FileStamp Put(int i)
        {
            var kind = random.Next(4);
            File.SetLastWriteTimeUtc(Write(FileAt(path + i), kind == 1 ? 40 : 10), time.AddHours(kind == 2 ? 1 : 0));
            return FileStamp.Read(FileAt(path + i))!.Value;
        }
    }

    /// <summary>
    /// 同上，一样大、时间也一样的刚换上来就识别了，问站点的时候又换成了大一些的第三个。它从来没有核对过，不能自动入库。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FileReplacedAgainWhileTheSiteIsAsked_IsNotImported(bool isNumberReused)
    {
        var (path, time, times) = (Path.Combine(Folder, "作品.mp3"), DateTime.UtcNow.AddDays(-1), 0);
        foreach (var name in new[] { path, path + 1, path + 2 }) File.SetLastWriteTimeUtc(Write(name, name == path + 2 ? 40 : 10), time);
        var size = new FileInfo(path).Length;
        if (isNumberReused) _storage.Alter = (place, found) => place == path ? found with { Identity = $"linux:1:2:{100 + times:x}:0" } : found;
        void Replace()
        {
            if (times < 2) File.Move(path + ++times, path, overwrite: true);
        }
        _storage.AlterListing = source =>
        {
            if (times == 0) Replace();
            return source;
        };
        Website.RespondAsync = (_, _) =>
        {
            Replace();
            return Task.FromResult<WorkMetadata?>(AudioWork("作品", "1"));
        };
        await Tasks.ExecuteTaskImmediatelyAsync(new SingleSourceIdentificationTask(Root.GetRequiredService<IServiceScopeFactory>(), path, new IdentificationOptions { AutoAddToDatabase = true }));
        Assert.Equal((2, size * 4), (times, new FileInfo(path).Length));
        var source = await Database.RunAsync(db => db.MediaSources.AsNoTracking().Include(s => s.MediaBase).SingleAsync());
        Assert.Null(source.MediaBase);
        Assert.Equal((size, false), (SeenFile.ReadSize(source.FileKey), SeenFile.ReadIdentity(source.FileKey) == _storage.Inspect(path).Identity));
    }

    /// <summary>入库的时候还在往里写，每次核对都比上一次大。还是那一个文件，照常入库。</summary>
    [Fact]
    public async Task FileThatGrowsWhileItIsImported_IsImported()
    {
        var path = Write(Path.Combine(Folder, "作品.mp3"), 10);
        var draft = await Use<FilesService>().RunAsync(async s => (await s.BeginManualAddAsync(path)).CreateDraft("作品", TopCategory.Audio));
        _storage.Alter = (place, found) =>
        {
            if (place == path) File.AppendAllText(path, "又写了一些");
            return found;
        };
        await Use<FilesService>().RunAsync(s => s.CommitAsync(draft));
        _storage.Alter = null;
        var source = await Database.RunAsync(db => db.MediaSources.AsNoTracking().Include(s => s.MediaBase).SingleAsync());
        Assert.Equal(("作品", FileIdentity.Read(path)), (source.MediaBase?.Title, SeenFile.ReadIdentity(source.FileKey)));
    }

    /// <summary>列出文件夹之后、读里面每个文件的标识之前，最大的那个换成了另一个，或者又写了一些。大小和标识要是同一个文件的。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FileInsideThatChangesWhileItIsLookedAt_IsRecordedAsOneFile(bool isReplaced)
    {
        var album = Path.Combine(Folder, "专辑");
        var (song, isDone) = (Path.Combine(album, "01.mp3"), false);
        Write(song, 100);
        Write(Path.Combine(album, "02.mp3"), 50);
        Write(Path.Combine(Folder, "另一首.tmp"), 40);
        _storage.AlterListing = source =>
        {
            if (isDone) return source;
            isDone = true;
            if (isReplaced) File.Move(Path.Combine(Folder, "另一首.tmp"), song, overwrite: true);
            else File.AppendAllText(song, "又写了一些");
            return source;
        };
        var seen = await _storage.SeeAsync(album, default);
        Assert.True(isDone);
        var largest = SeenFile.ReadLargest(seen)!.Value;
        var file = Path.Combine(album, largest.Name);
        Assert.Equal((isReplaced ? "02.mp3" : "01.mp3", FileIdentity.Read(file), FileStamp.Read(file)), (largest.Name, largest.File.Identity, largest.File.Stamp));
        Assert.True(SeenFile.HasWholeContent(seen, album, isFolder: true));
        Assert.Equal(new DirectoryInfo(album).EnumerateFiles().Sum(f => f.Length), SeenFile.ReadSize(seen));
    }

    /// <summary>一直在往里写的，每次看大小都不一样。还是同一个文件，标识要记下来，不然写完之后证明不了是它，记着的一直是一半的内容。</summary>
    [Fact]
    public async Task FileInsideThatIsWrittenAllTheTime_KeepsItsIdentity()
    {
        var album = Path.Combine(Folder, "专辑");
        var song = Path.Combine(album, "01.mp3");
        Write(song, 100);
        _storage.Alter = (path, found) =>
        {
            if (path == song) File.AppendAllText(song, "又写了一些");
            return found;
        };
        var seen = await _storage.SeeAsync(album, default);
        _storage.Alter = null;
        Assert.Equal(FileIdentity.Read(song), SeenFile.ReadLargest(seen)!.Value.File.Identity);
        Assert.True(SeenFile.HasOnlyGrown(seen, FileIdentity.Read(album), album, _storage.Inspect));
    }

    /// <summary>
    /// 有的存储给的标识会变：往 Samba 的文件夹里放东西，它的创建时间就变了；有的每次给的编号都不一样。内容没有变的不能一直看下去，也不能永远识别不了。编号靠不住的当作没有标识。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task IdentityThatKeepsChanging_DoesNotHoldUpTheLook(bool isNumberChanging, bool isFolder = false)
    {
        var (path, count) = (Path.Combine(Folder, isFolder ? "专辑" : "作品.mp3"), 0);
        var file = Write(isFolder ? Path.Combine(path, "01.mp3") : path, 10);
        // 里面的文件的标识不会跟着变
        _storage.Alter = (place, found) => isFolder && place == file ? found : Interlocked.Increment(ref count) is var i && isNumberChanging ? found with { Identity = $"linux:1:{i:x}:1:0" } : found with { Identity = $"linux:1:2:{i:x}:0" };
        var seen = await _storage.SeeAsync(path, default).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal((new FileInfo(file).Length, isNumberChanging), (SeenFile.ReadSize(seen), SeenFile.ReadIdentity(seen) == null));
    }

    /// <summary>核对改名的时候，存储正好报了读写错误。和没有答复一样，过一会儿再核对，不能当作新放进来的另一个。</summary>
    [Fact]
    public async Task RenameCheckedWhileTheStorageFails_IsFollowedLater()
    {
        var (before, after, fails) = (Path.Combine(Folder, "原来的名字.mp3"), Path.Combine(Folder, "改过的名字.mp3"), 0);
        Write(before, 10);
        await ImportAsync(before, "作品");
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        _storage.Failing = path => path == after && Interlocked.Increment(ref fails) == 1 ? new IOException("网络断了一下") : null;
        File.Move(before, after);
        for (var i = 0; i < 100 && !(await PathsAsync()).SequenceEqual([after]); i++) await Task.Delay(100);
        Assert.Equal([after], await PathsAsync());
        Assert.True(fails > 1);
        await Monitor.StopAsync(Folder);
    }

    [Theory]
    [InlineData("copied to a new disk", true)] // 创建时间全变了，内容没有变
    [InlineData("saved again", true)] // 登记之后换过更好的版本，后来才改名
    [InlineData("identities no longer provided", true)]
    [InlineData("replaced after the rename", false)] // 处理通知之前里面的文件被换掉了
    public async Task RenamedFolder_CarriesImportedWorksThatChangedLongAgo(string change, bool follows)
    {
        var (before, after) = (Path.Combine(Folder, "社团"), Path.Combine(Folder, "社团 (2024)"));
        var (single, album) = (Write(Path.Combine(before, "单曲.mp3"), 10), Path.Combine(before, "专辑"));
        Write(Path.Combine(album, "01.mp3"), 20);
        await ImportAsync(single, "单曲");
        await ImportAsync(album, "专辑");
        if (change == "saved again")
        {
            Write(single, 11);
            await Task.Delay(4000); // 系统自己也记着文件夹什么时候改的名，那个改不了
        }
        if (change != "identities no longer provided") _storage.Alter = (_, found) => found.Identity is { } identity ? found with { Identity = Change(identity, created: true) } : found;
        else _storage.Alter = (_, found) => found with { Identity = null };
        Directory.Move(before, after);
        Directory.SetLastWriteTimeUtc(Folder, DateTime.UtcNow.AddDays(7)); // 一个星期之后才改的名
        if (change == "replaced after the rename")
        {
            Write(Path.Combine(after, "单曲.mp3"), 30);
            Write(Path.Combine(after, "专辑", "01.mp3"), 40);
            Directory.SetLastWriteTimeUtc(after, DateTime.UtcNow.AddDays(7));
        }
        Assert.Null(await Sources.RunAsync(s => s.MoveAsync(before, after, default)));
        Assert.All(await PathsAsync(), path => Assert.StartsWith((follows ? after : before) + Path.DirectorySeparatorChar, path));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // 刚拷出来的另一份，不能接管原来的记录
    public async Task ImportedWorkCopiedToANewDisk_FollowsItsNewName(bool longAgo)
    {
        var (path, renamed) = (Path.Combine(Folder, "专辑"), Path.Combine(Folder, "改过名的专辑"));
        Write(Path.Combine(path, "01.mp3"), 10);
        await ImportAsync(path, "专辑");
        var copiedAt = DateTime.UtcNow.AddSeconds(longAgo ? -60 : 1);
        _storage.Alter = (_, found) => found.Identity is { } identity ? found with { Identity = CreatedAt(Change(identity, device: true, created: true), copiedAt) } : found;
        Directory.Move(path, renamed);
        Assert.Equal(longAgo ? SourceState.Imported : null, await Sources.RunAsync(s => s.MoveAsync(path, renamed, default)));
        Assert.Equal([longAgo ? renamed : path], await PathsAsync());
    }

    [Theory]
    [InlineData("")] // 改名的文件夹自己就没有答复
    [InlineData("", true)] // 之后网络盘掉线了，系统对里面的东西回答的是没有这个名字
    [InlineData("慢的")] // 只是里面单独挂载的一块存储
    public async Task RenameWhileTheStorageIsSilent_IsFinishedOnceItAnswers(string silent, bool thenUnmounted = false)
    {
        // 系统的改名通知只有一次。这时读不到的，恢复之后要接着核对，不能让记录一直留在旧路径上。
        var (before, after) = (Path.Combine(Folder, "社团"), Path.Combine(Folder, "社团 (2024)"));
        string[] names = ["单曲.mp3", Path.Combine("慢的", "另一首.mp3")];
        foreach (var name in names) await ImportAsync(Write(Path.Combine(before, name), 10), Path.GetFileNameWithoutExtension(name));
        Assert.True(await Monitor.StartAsync(Folder, "watch", null));
        _storage.Hang(Path.Combine(after, silent));
        Directory.Move(before, after);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        async Task UntilAsync(Func<string[], bool> arrived)
        {
            while (!arrived(await PathsAsync())) await Task.Delay(50, timeout.Token);
        }
        if (silent.Length > 0) await UntilAsync(paths => paths[0] == Path.Combine(after, names[0])); // 其余的不用等它
        else while (_storage.Waiting == 0) await Task.Delay(50, timeout.Token);
        await Task.Delay(4000, timeout.Token); // 等够了，当作没有答复
        Assert.Equal(Path.Combine(before, names[1]), (await PathsAsync())[1]);
        if (thenUnmounted)
        {
            Directory.Move(Folder, Folder + "-detached");
            _storage.Recover();
            await Task.Delay(1500, timeout.Token);
            Directory.Move(Folder + "-detached", Folder);
        }
        else if (silent.Length == 0)
        {
            // 这时用户让它扫描。新的名字不能先被当成读不到的新作品登记，那样原来的记录就跟不过去了
            var scan = await Use<FilesService>().RunAsync(s => s.IdentifyBatchMedia(Folder, startMonitoring: false));
            await Tasks.ExecuteParentTaskAsync(scan, null).WaitAsync(timeout.Token);
            var tasks = Root.GetRequiredService<TaskMetadataStore>();
            Assert.DoesNotContain("识别: 社团 (2024)", tasks.GetActiveTaskIds().Select(id => tasks.Find(id)!.Task.TaskName));
        }
        _storage.Recover();
        await UntilAsync(paths => paths.SequenceEqual(names.Select(name => Path.Combine(after, name))));
        await Monitor.StopAsync(Folder).WaitAsync(timeout.Token);
    }

    [Theory]
    [InlineData(false)] // 原件在程序没有运行时改了名，先扫描到备份
    [InlineData(true)] // 原件好好的，只是它所在的网络盘没有接上，挂载点里还有别的残留文件
    public async Task BackupThatKeptItsTimes_DoesNotTakeOverTheRecord(bool offline)
    {
        // 访达、robocopy 和 rsync -N 拷出来的另一份，创建时间、修改时间和大小都一样，只有文件编号不同
        var (original, backup) = (Write(Path.Combine(Folder, "网盘", "作品.mp3"), 10), Write(Path.Combine(Folder, "备份", "作品.mp3"), 10));
        File.SetLastWriteTimeUtc(backup, File.GetLastWriteTimeUtc(original));
        _storage.Alter = (at, found) => found.Identity is null || found.IsFolder ? found : found with { Identity = $"mac:1:{(at == backup ? "14" : "a")}:5f000000:0" };
        Website.RespondAsync = (query, _) => Task.FromResult<WorkMetadata?>(AudioWork("作品") with { Links = [Page] });
        Task<TaskResult> IdentifyAsync(string path) => Tasks.ExecuteTaskImmediatelyAsync(
            new SingleSourceIdentificationTask(Root.GetRequiredService<IServiceScopeFactory>(), path, new IdentificationOptions { AutoAddToDatabase = true }));
        Assert.True((await IdentifyAsync(original)).Success);
        var (nas, renamed) = (Path.GetDirectoryName(original)!, Path.Combine(Folder, "网盘", "新名字.mp3"));
        Write(Path.Combine(nas, "残留.txt"), 1);
        if (offline) Directory.Move(nas, nas + "-detached");
        else File.Move(original, renamed);
        if (offline) Write(Path.Combine(nas, "残留.txt"), 1);

        await IdentifyAsync(backup);
        Task<string> LibraryPathAsync() => Database.RunAsync(db => db.Medias.Select(m => m.Source!.FullPath).SingleAsync());
        Assert.Equal(original, await LibraryPathAsync());
        if (offline) return;
        Assert.True((await IdentifyAsync(renamed)).Success); // 就是原来那个文件，只是改了名
        Assert.Equal(renamed, await LibraryPathAsync());
    }

    [Fact]
    public async Task RenameBeingProcessedAtExit_IsFinished()
    {
        // 逐个核对要一会儿。这时退出程序的话，以后再也收不到这个通知，记录会一直留在旧路径上。
        var (before, after) = (Path.Combine(Folder, "社团"), Path.Combine(Folder, "社团 (2024)"));
        for (var i = 0; i < 30; i++) await StageAsync(Write(Path.Combine(before, $"{i}.mp3"), 10), $"作品 {i}", new($"https://works.example/item/{i}"));
        Assert.True(await Monitor.StartAsync(Folder, "watch", null));
        var checking = new TaskCompletionSource();
        _storage.Failing = path =>
        {
            if (path.StartsWith(after + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                checking.TrySetResult();
                Thread.Sleep(50);
            }
            return null;
        };
        Directory.Move(before, after);
        await checking.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await Monitor.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20));
        Assert.All(await PathsAsync(), path => Assert.StartsWith(after + Path.DirectorySeparatorChar, path));
    }

    [Theory]
    [InlineData("imported", false)] // 已经入库，把作品移除
    [InlineData("imported", true)]
    [InlineData("unidentified", false)] // 从待识别列表里移除
    [InlineData("unidentified", true)]
    [InlineData("pending", false)] // 丢弃待入库的候选
    [InlineData("pending", true)]
    public async Task DismissedBeforeTheScanDispatched_IsNotBroughtBackByIt(string kind, bool listing)
    {
        // 用户要求扫描之后，它可能排着队，也可能正在慢慢列出文件夹。用户这时移除、丢弃的，不能又被它加回来。
        var path = Write(Path.Combine(Folder, "作品.mp3"), 10);
        Write(Path.Combine(Folder, "别的作品.mp3"), 20);
        Website.RespondAsync = (query, _) => Task.FromResult<WorkMetadata?>(kind == "unidentified" ? null : AudioWork(query.FileName.Contains("别的") ? "别的作品" : "作品"));
        var options = new IdentificationOptions { AutoAddToDatabase = kind == "imported" };
        await Tasks.ExecuteTaskImmediatelyAsync(new SingleSourceIdentificationTask(Root.GetRequiredService<IServiceScopeFactory>(), path, options));
        async Task DismissAsync()
        {
            if (kind == "imported") await Use<MediaService>().RunAsync(async s => await s.RemoveMediaAsync((await Database.RunAsync(db => db.Medias.SingleAsync())).Id));
            else if (kind == "unidentified") await Sources.RunAsync(async s => await s.RemoveUnidentifiedAsync((await Database.RunAsync(db => db.MediaSources.SingleAsync())).Id));
            else await Pending.RunAsync(async s => await s.DiscardAsync((await s.LoadInboxAsync()).Drafts.Single()));
        }

        var scan = await Use<FilesService>().RunAsync(s => s.IdentifyBatchMedia(Folder, new IdentificationOptions { AutoAddToDatabase = true }, startMonitoring: false));
        if (!listing) await DismissAsync();
        else
        {
            var dismissed = 0;
            _storage.Failing = at =>
            {
                if (at == Folder && Interlocked.Exchange(ref dismissed, 1) == 0) DismissAsync().GetAwaiter().GetResult();
                return null;
            };
        }
        await Tasks.ExecuteParentTaskAsync(scan, null);
        foreach (var id in Root.GetRequiredService<TaskMetadataStore>().GetActiveTaskIds().Where(id => id != scan).ToArray()) await Tasks.ExecuteTaskAsync(id, null);
        var rows = await Database.RunAsync(db => db.MediaSources.AsNoTracking().OrderBy(s => s.FullPath).ToListAsync());
        Assert.Contains(rows, s => s.FullPath.Contains("别的")); // 其余的照常
        if (kind == "pending") Assert.False(rows.Single(s => s.FullPath == path).Identified); // 退回待识别
        else Assert.DoesNotContain(rows, s => s.FullPath == path);
    }
}
