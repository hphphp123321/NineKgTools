using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media.Audio;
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

// 来源改名或移动后，原记录（收藏、手工编辑、入口文件）要跟随到新路径，而不是报标题冲突或另建一条。
public class SourceMoveTests : LibraryFixture
{
    private static readonly Uri Page = new("https://works.example/item/1");
    private static readonly Uri OfficialSite = new("https://studio.example/");

    private ScopedOperation<T> Use<T>() where T : notnull => Root.GetRequiredService<ScopedOperation<T>>();
    private ScopedOperation<MediaDbContext> Database => Use<MediaDbContext>();
    private ScopedOperation<SourceService> Sources => Use<SourceService>();
    private ScopedOperation<FilesService> Files => Use<FilesService>();
    private MonitorService Monitor => Root.GetRequiredService<MonitorService>();

    private Task<TaskResult> IdentifyAsync(string path, bool autoAdd = true) =>
        Root.GetRequiredService<UnifiedTaskService>().ExecuteTaskImmediatelyAsync(
            new SingleSourceIdentificationTask(Root.GetRequiredService<IServiceScopeFactory>(), path,
                new IdentificationOptions { AutoAddToDatabase = autoAdd }));

    private void Respond(string title, params Uri[] links) =>
        Website.RespondAsync = (query, _) =>
            Task.FromResult<WorkMetadata?>(AudioWork(title, query.ExternalId) with { Links = [.. links] });

    private string Move(string from, string to)
    {
        var target = Path.Combine(Folder, to);
        File.Move(Path.Combine(Folder, from), target);
        return target;
    }

    private static async Task UntilAsync(Func<Task<bool>> condition, int seconds = 30)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        while (!await condition()) await Task.Delay(50, timeout.Token);
    }

    // 入库一部作品并留下用户自己的修改，返回媒体 ID。
    private async Task<int> ImportEditedAsync(string file, string? personalTitle = null)
    {
        var result = await IdentifyAsync(Source(file).FullPath);
        Assert.True(result.Success, result.ErrorMessage);
        return await Database.RunAsync(async db =>
        {
            var media = await db.Medias.SingleAsync();
            media.Summary = "我自己写的简介";
            if (personalTitle != null) media.Title = personalTitle;
            await db.SaveChangesAsync();
            return media.Id;
        });
    }

    [Fact]
    public async Task MoveAsync_KeepsImportedRecordAndRebasesEntryFile()
    {
        var album = Audio("old.mp3", "Kept", favorite: true);
        await SaveAsync(album);
        var oldPath = album.Source!.FullPath;
        // 旧路径还在时不是改名，不能动记录。
        Assert.Null(await Sources.RunAsync(s => s.MoveAsync(oldPath, Path.Combine(Folder, "new.mp3"), default)));

        var newPath = Move("old.mp3", "new.mp3");
        Assert.Equal(SourceState.Imported, await Sources.RunAsync(s => s.MoveAsync(oldPath, newPath, default)));
        var source = await Database.RunAsync(db => db.MediaSources.Include(s => s.MediaBase).SingleAsync());
        Assert.Equal(newPath, source.FullPath);
        Assert.Equal(newPath, source.EntryFilePath);
        Assert.Equal(album.Id, source.MediaBase!.Id);
        Assert.Equal(album.Id, await Database.RunAsync(db => db.MediaFavorites.Select(f => f.MediaBaseId).SingleAsync()));

        // 原路径已经没有记录，重复的事件不产生任何效果。
        Assert.Null(await Sources.RunAsync(s => s.MoveAsync(oldPath, newPath, default)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // 区分大小写的磁盘上，这是两个不同的文件夹
    public async Task MoveAsync_OnlyTheCaseChanged_FollowsWhenBothNamesAreTheSameFolder(bool sameFolder)
    {
        var (path, renamed) = (Path.Combine(Folder, "album"), Path.Combine(Folder, "Album"));
        var album = Audio("unused.mp3", "Kept", favorite: true);
        await File.WriteAllTextAsync(Path.Combine(Directory.CreateDirectory(path).FullName, "01.mp3"), "test");
        album.Source = new MediaSource(path);
        await SaveAsync(album);
        if (sameFolder)
        {
            // Windows、macOS，还有 Linux 上挂载的 exFAT、SMB：改完大小写，旧名字仍然读得到。区分大小写的磁盘上用链接模拟
            Directory.Move(path, renamed);
            if (!Directory.Exists(path)) Directory.CreateSymbolicLink(path, renamed);
        }
        else
        {
            if (Directory.Exists(renamed)) return; // 这个磁盘不区分大小写
            await File.WriteAllTextAsync(Path.Combine(Directory.CreateDirectory(renamed).FullName, "01.mp3"), "test");
        }
        Assert.Equal(sameFolder ? SourceState.Imported : null, await Sources.RunAsync(s => s.MoveAsync(path, renamed, default)));
        Assert.Equal(sameFolder ? renamed : path, await Database.RunAsync(db => db.MediaSources.Select(s => s.FullPath).SingleAsync()));
    }

    [Fact]
    public async Task MoveAsync_IgnoresIncompleteNotificationsThatPointAtTheFolderItself()
    {
        var album = Audio("X.mp3", "Kept");
        await SaveAsync(album);
        var oldPath = album.Source!.FullPath;
        // 文件已被改名走，而系统通知里缺少新名字时，“新路径”就是监控目录本身。照着改会把记录指到整个目录上。
        File.Delete(oldPath);
        Source("other.mp3");
        Assert.Null(await Sources.RunAsync(s => s.MoveAsync(oldPath, Folder, default)));
        Assert.Null(await Sources.RunAsync(s => s.MoveAsync(oldPath, Folder + Path.DirectorySeparatorChar, default)));
        // 反过来缺少旧名字时，旧路径是监控目录，它当然还存在。
        Assert.Null(await Sources.RunAsync(s => s.MoveAsync(Folder, Path.Combine(Folder, "other.mp3"), default)));
        var source = await Database.RunAsync(db => db.MediaSources.Include(s => s.MediaBase).SingleAsync());
        Assert.Equal((oldPath, album.Id), (source.FullPath, source.MediaBase!.Id));
    }

    [Theory]
    [InlineData("remounted", true)] // 网络盘重新挂载过，设备号和文件编号都变了，文件还是原来那个
    [InlineData("played", true)] // Samba 上播放过之后，报出来的创建时间也会变
    [InlineData("another", false)] // 迟到的改名事件，新路径上已经是另一个文件
    public async Task MoveAsync_PendingSourceFollowsUnlessItIsAnotherFile(string kind, bool follows)
    {
        Respond("待确认的");
        var path = Source("old.mp3").FullPath;
        Assert.True((await IdentifyAsync(path, autoAdd: false)).Success);
        var seen = (await Database.RunAsync(db => db.MediaSources.Select(s => s.FileKey).SingleAsync()))!.Split('|');
        var key = seen[0].Split(':');
        if (kind == "remounted") (key[1], key[2]) = ("7f", "7f");
        else key[3] = "7f";
        if (kind == "another") (key[2], seen[4]) = ("7f", "1" + seen[4]); // 编号和大小也不一样
        seen[0] = string.Join(':', key);
        await Database.RunAsync(db => db.MediaSources.ExecuteUpdateAsync(set => set.SetProperty(s => s.FileKey, string.Join('|', seen))));

        var target = Move("old.mp3", "new.mp3");
        var state = await Sources.RunAsync(s => s.MoveAsync(path, target, default));
        Assert.Equal(follows ? SourceState.Pending : null, state);
        Assert.Equal(follows ? target : path, await Database.RunAsync(db => db.MediaSources.Select(s => s.FullPath).SingleAsync()));
    }

    /// <summary>正在核对改名的时候，监控看到它写完了，把记下的换成了写完之后的。还是那一个，照样跟过去，换过的也留着。</summary>
    [Fact]
    public async Task MoveAsync_FollowsASourceWhoseContentWasRefreshedMeanwhile()
    {
        Respond("待确认的");
        var path = Source("old.mp3").FullPath;
        Assert.True((await IdentifyAsync(path, autoAdd: false)).Success);
        var target = Move("old.mp3", "new.mp3");
        File.AppendAllText(target, "，写完了");
        var whole = SeenFile.Describe(FileIdentity.Read(target), new StorageProbe().DescribeWithIdentity(target).Content);
        var look = new Renaming(path, target).LookNow() with
        {
            IsHere = async () => await Database.RunAsync(db => db.MediaSources.ExecuteUpdateAsync(set => set.SetProperty(s => s.FileKey, whole))) == 1
        };
        Assert.Equal(SourceState.Pending, await Sources.RunAsync(s => s.MoveAsync(path, target, default, look)));
        var source = await Database.RunAsync(db => db.MediaSources.AsNoTracking().SingleAsync());
        Assert.Equal((target, whole), (source.FullPath, source.FileKey));
    }

    [Fact]
    public async Task MoveAsync_ReguessesTheCategoryOfAnUnmatchedFileWhenItsExtensionChanges()
    {
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(null);
        var first = Source("notes.txt").FullPath;
        var second = Source("draft.txt").FullPath;
        Assert.False((await IdentifyAsync(first)).Success);
        Assert.False((await IdentifyAsync(second)).Success);
        var rows = await Database.RunAsync(db => db.MediaSources.OrderBy(s => s.FullPath).ToListAsync());
        Assert.All(rows, row => Assert.Equal(TopCategory.Text, row.PossibleTopCategory));
        // 第二个来源的分类是用户自己改的，改名不能把它冲掉。
        await Sources.RunAsync(s => s.SetCategoryAsync(rows[0], TopCategory.Game));

        Assert.Equal(SourceState.Unidentified,
            await Sources.RunAsync(s => s.MoveAsync(first, Move("notes.txt", "RJ123456.mp4"), default)));
        Assert.Equal(SourceState.Unidentified,
            await Sources.RunAsync(s => s.MoveAsync(second, Move("draft.txt", "final.mp3"), default)));

        var moved = await Database.RunAsync(db => db.MediaSources.ToDictionaryAsync(s => Path.GetFileName(s.FullPath)));
        // 按扩展名猜出来的分类跟着新名字重新猜，接下来的识别才会去找对的站点。
        Assert.Equal(TopCategory.Video, moved["RJ123456.mp4"].PossibleTopCategory);
        Assert.Equal(TopCategory.Game, moved["final.mp3"].PossibleTopCategory);
    }

    [Fact]
    public async Task MoveAsync_NeverOverwritesARecordAlreadyOnTheNewPath()
    {
        await SaveAsync(Audio("first.mp3", "First"));
        await SaveAsync(Audio("second.mp3", "Second"));
        var first = Path.Combine(Folder, "first.mp3");
        File.Delete(first);
        Assert.Null(await Sources.RunAsync(s => s.MoveAsync(first, Path.Combine(Folder, "second.mp3"), default)));
        Assert.Equal(["First", "Second"], await Database.RunAsync(db =>
            db.MediaSources.OrderBy(s => s.FullPath).Select(s => s.MediaBase!.Title).ToListAsync()));
    }

    [Fact]
    public async Task MoveAsync_FolderCarriesSeparatelyRegisteredFilesAndPendingResults()
    {
        var folder = Directory.CreateDirectory(Path.Combine(Folder, "Album")).FullName;
        var inner = Path.Combine(folder, "disc.mp3");
        await File.WriteAllTextAsync(inner, "test");
        await SaveAsync(new AudioMedia
        {
            Source = new MediaSource(folder) { EntryFilePath = inner },
            Category = StaticCategories.OtherAudio, Title = "Album"
        });
        var staged = Assert.IsType<IdentificationOutcome.Matched>(await Files.RunAsync(s => s.IdentifyAsync(inner)));
        await Files.RunAsync(s => s.SavePendingAsync(staged.Draft));

        var renamed = Path.Combine(Folder, "Album (2024)");
        Directory.Move(folder, renamed);
        Assert.Equal(SourceState.Imported, await Sources.RunAsync(s => s.MoveAsync(folder, renamed, default)));

        var rows = await Database.RunAsync(db => db.MediaSources.OrderBy(s => s.FullPath).ToListAsync());
        Assert.Equal([renamed, Path.Combine(renamed, "disc.mp3")], rows.Select(r => r.FullPath));
        Assert.Equal(Path.Combine(renamed, "disc.mp3"), rows[0].EntryFilePath);
        // 待确认结果跟着来源记录走，仍然可以确认入库。
        var pending = await Use<PendingIdentificationService>().RunAsync(s => s.LoadDraftAsync(rows[1].Id));
        Assert.Equal(Path.Combine(renamed, "disc.mp3"), pending!.Source.FullPath);
    }

    [Fact]
    public async Task RenameInsideWatchedFolder_RecordFollowsWithoutAnotherLookup()
    {
        var album = Audio("before.mp3", "Kept", favorite: true);
        await SaveAsync(album);
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions { AutoAddToDatabase = true }));
        try
        {
            var newPath = Move("before.mp3", "after.mp3");
            await UntilAsync(() => Database.RunAsync(db => db.MediaSources.AnyAsync(s => s.FullPath == newPath)));
            var source = await Database.RunAsync(db => db.MediaSources.Include(s => s.MediaBase).SingleAsync());
            Assert.Equal(album.Id, source.MediaBase!.Id);
            Assert.Equal(newPath, source.EntryFilePath);
            Assert.True(source.InDatabase);
            Assert.Equal(1, await Database.RunAsync(db => db.MediaFavorites.CountAsync()));
            // 已入库的来源只改路径，不重新排队识别。
            Assert.Equal(0, Monitor.GetStatus(Folder)!.ProcessedCount);
            Assert.Equal(0, Website.Calls);
        }
        finally
        {
            await Monitor.StopAsync(Folder);
        }
    }

    [Fact]
    public async Task RenamingAnUnmatchedSource_MovesTheRowAndQueuesIdentificationUnderTheNewName()
    {
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(null);
        Assert.False((await IdentifyAsync(Source("mystery.mp3").FullPath)).Success);
        var row = await Database.RunAsync(db => db.MediaSources.SingleAsync());
        Assert.True(await Monitor.StartAsync(Folder, "watch", null));
        try
        {
            var newPath = Move("mystery.mp3", "RJ123456.mp3");
            // 换了名字值得再识别一次：记录先跟到新路径，再提交识别任务。
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            while (Monitor.GetStatus(Folder)?.ProcessedCount != 1) await Task.Delay(50, timeout.Token);
            var moved = await Database.RunAsync(db => db.MediaSources.SingleAsync());
            Assert.Equal(row.Id, moved.Id);
            Assert.Equal(newPath, moved.FullPath);
            Assert.False(moved.Identified);
        }
        finally
        {
            await Monitor.StopAsync(Folder);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // 期间网络盘重新挂载过，设备号变了
    public async Task OfflineMove_SameWorkFollowsToTheNewPathInsteadOfTitleConflict(bool remounted)
    {
        Respond("Online", Page, OfficialSite);
        var id = await ImportEditedAsync("A.mp3");
        var oldPath = Path.Combine(Folder, "A.mp3");
        if (remounted)
        {
            var seen = (await Database.RunAsync(db => db.MediaSources.Select(s => s.FileKey).SingleAsync()))!.Split(':', 4);
            var changed = string.Join(':', seen[0], "7f", seen[2], seen[3]);
            await Database.RunAsync(db => db.MediaSources.ExecuteUpdateAsync(set => set.SetProperty(s => s.FileKey, changed)));
        }
        var newPath = Move("A.mp3", "B.mp3");

        var result = await IdentifyAsync(newPath);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal("Relinked", result.ResultData!["outcome"]);
        Assert.Equal(id, result.ResultData["mediaId"]);
        var media = await Database.RunAsync(db => db.Medias.Include(m => m.Source).SingleAsync());
        Assert.Equal(id, media.Id);
        Assert.Equal("我自己写的简介", media.Summary);
        Assert.Equal(newPath, media.Source!.FullPath);
        Assert.Equal(newPath, media.Source.EntryFilePath);
        Assert.True(media.Source.InDatabase);
        Assert.False(await Database.RunAsync(db => db.MediaSources.AnyAsync(s => s.FullPath == oldPath)));
        Assert.False(await Database.RunAsync(db => db.PendingIdentifications.AnyAsync()));
    }

    [Fact]
    public async Task OfflineMove_RecordWithPersonalTitleIsFoundByItsWorkPage()
    {
        Respond("Online", Page);
        var id = await ImportEditedAsync("A.mp3", personalTitle: "我起的名字");
        var newPath = Move("A.mp3", "B.mp3");

        var result = await IdentifyAsync(newPath);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal("我起的名字", result.ResultData!["title"]);
        var media = await Database.RunAsync(db => db.Medias.Include(m => m.Source).SingleAsync());
        Assert.Equal((id, "我起的名字", newPath), (media.Id, media.Title, media.Source!.FullPath));
    }

    [Fact]
    public async Task OfflineMove_ConfirmingAPendingResultAlsoFollowsTheExistingRecord()
    {
        Respond("Online", Page);
        var id = await ImportEditedAsync("A.mp3");
        var oldPath = Path.Combine(Folder, "A.mp3");
        var newPath = Move("A.mp3", "B.mp3");
        // 未开启自动入库时先成为待确认结果，用户确认时同样不应卡在标题冲突上。
        Assert.True((await IdentifyAsync(newPath, autoAdd: false)).Success);
        var staged = await Database.RunAsync(db => db.PendingIdentifications.SingleAsync());
        var draft = await Use<PendingIdentificationService>().RunAsync(s => s.LoadDraftAsync(staged.MediaSourceId));

        Assert.Equal(id, await Files.RunAsync(s => s.CommitAsync(draft!)));
        Assert.Equal(oldPath, draft!.MovedFrom);
        Assert.Equal(id, draft.Preview.Id);
        Assert.False(await Database.RunAsync(db => db.PendingIdentifications.AnyAsync()));
        var source = await Database.RunAsync(db => db.MediaSources.Include(s => s.MediaBase).SingleAsync());
        Assert.Equal((newPath, id), (source.FullPath, source.MediaBase!.Id));
    }

    [Fact]
    public async Task SecondCopy_WhileTheOriginalStillExists_KeepsTheTitleConflict()
    {
        Respond("Online", Page);
        var id = await ImportEditedAsync("A.mp3");
        var result = await IdentifyAsync(Source("B.mp3").FullPath);
        Assert.False(result.Success);
        Assert.Contains("标题", result.ErrorMessage);
        var media = await Database.RunAsync(db => db.Medias.Include(m => m.Source).SingleAsync());
        Assert.Equal((id, Path.Combine(Folder, "A.mp3")), (media.Id, media.Source!.FullPath));
        Assert.EndsWith("B.mp3", await Database.RunAsync(db =>
            db.PendingIdentifications.Select(p => p.MediaSource!.FullPath).SingleAsync()));
    }

    [Fact]
    public async Task OriginalOnAnUnavailableWatchFolder_IsNotTreatedAsMoved()
    {
        Respond("Online", Page);
        // 第二个监控目录模拟断开的 NAS：挂载点还在，但里面是空的。
        var offline = Directory.CreateDirectory(Folder + "-nas").FullName;
        try
        {
            Root.GetRequiredService<Config>().Source.WatchFolders.Add(offline);
            var original = Path.Combine(offline, "A.mp3");
            await File.WriteAllTextAsync(original, "test");
            Assert.True((await IdentifyAsync(original)).Success);
            File.Delete(original);

            var result = await IdentifyAsync(Source("B.mp3").FullPath);
            Assert.False(result.Success);
            Assert.Contains("标题", result.ErrorMessage);
            Assert.Equal(original, await Database.RunAsync(db => db.Medias.Select(m => m.Source!.FullPath).SingleAsync()));
        }
        finally
        {
            Directory.Delete(offline, recursive: true);
        }
    }

    [Fact]
    public async Task OfflineMove_ThatCannotBeConfirmed_IsNotSavedAsASecondRecordOfTheSameFile()
    {
        Respond("Online", Page);
        // 原来的目录整个没有了，分不清是移走了还是存储没接上。库里那一部改过名字，没有标题冲突可以拦住它。
        Directory.CreateDirectory(Path.Combine(Folder, "旧目录"));
        var id = await ImportEditedAsync(Path.Combine("旧目录", "A.mp3"), personalTitle: "我起的名字");
        var newPath = Move(Path.Combine("旧目录", "A.mp3"), "B.mp3");
        Directory.Delete(Path.Combine(Folder, "旧目录"));

        var result = await IdentifyAsync(newPath);
        Assert.False(result.Success);
        Assert.Contains("“我起的名字”登记的就是这个文件，但原位置暂不可访问", result.ErrorMessage);
        Assert.Equal(id, await Database.RunAsync(db => db.Medias.Select(m => m.Id).SingleAsync()));
        Assert.Equal(newPath, await Database.RunAsync(db => db.PendingIdentifications.Select(p => p.MediaSource!.FullPath).SingleAsync()));

        // 目录恢复之后就能确认，原记录跟过来。
        await File.WriteAllTextAsync(Path.Combine(Directory.CreateDirectory(Path.Combine(Folder, "旧目录")).FullName, "别的.mp3"), "test");
        Assert.Equal("Relinked", (await IdentifyAsync(newPath)).ResultData!["outcome"]);
        Assert.Equal((id, "我起的名字", newPath), await Database.RunAsync(db =>
            db.Medias.Select(m => new ValueTuple<int, string, string>(m.Id, m.Title, m.Source!.FullPath)).SingleAsync()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OriginalOutsideAnyWatchFolder_RealMoveNeedsReadableParent(bool folderPresent)
    {
        Respond("Online", Page);
        // 不在监控目录里的来源（比如从移动硬盘拖入识别的）没有监控目录可参照，以它所在的目录为准。
        var outside = Directory.CreateDirectory(Folder + "-usb").FullName;
        try
        {
            var original = Path.Combine(outside, "A.mp3");
            await File.WriteAllTextAsync(original, "test");
            await File.WriteAllTextAsync(Path.Combine(outside, "another.mp3"), "keeps the folder non-empty");
            Assert.True((await IdentifyAsync(original)).Success);
            var id = await Database.RunAsync(db => db.Medias.Select(m => m.Id).SingleAsync());

            var newPath = Path.Combine(Folder, "B.mp3");
            File.Move(original, newPath);
            if (!folderPresent) Directory.Delete(outside, recursive: true);

            var result = await IdentifyAsync(newPath);
            var media = await Database.RunAsync(db => db.Medias.Include(m => m.Source).SingleAsync());
            Assert.Equal(id, media.Id);
            if (folderPresent)
            {
                Assert.True(result.Success, result.ErrorMessage);
                Assert.Equal("Relinked", result.ResultData!["outcome"]);
                Assert.Equal(newPath, media.Source!.FullPath);
            }
            else
            {
                Assert.False(result.Success);
                Assert.Contains("标题", result.ErrorMessage);
                Assert.Equal(original, media.Source!.FullPath);
            }
        }
        finally
        {
            if (Directory.Exists(outside)) Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public async Task DifferentWorksSharingOnlyAnOfficialSite_StaySeparate()
    {
        Respond("Season 1", Page, OfficialSite);
        await ImportEditedAsync("S1.mp3");
        File.Delete(Path.Combine(Folder, "S1.mp3"));

        Respond("Season 2", new Uri("https://works.example/item/2"), OfficialSite);
        var result = await IdentifyAsync(Source("S2.mp3").FullPath);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal("Imported", result.ResultData!["outcome"]);
        Assert.Equal(["Season 1", "Season 2"], await Database.RunAsync(db =>
            db.Medias.OrderBy(m => m.Title).Select(m => m.Title).ToListAsync()));
        Assert.EndsWith("S1.mp3", await Database.RunAsync(db =>
            db.Medias.Where(m => m.Title == "Season 1").Select(m => m.Source!.FullPath).SingleAsync()));
    }

    // 同名、官网也相同的两部作品（同一工作室的系列作、重制版）不是同一部。认定同一作品只看作品页。
    [Theory]
    [InlineData("https://works.example/item/2")] // 同一站点上的另一部作品
    [InlineData("https://other.example/work/1")] // 换了识别站点，无从确认是不是同一部
    public async Task SameTitleAndSharedOfficialSite_WithADifferentWorkPage_KeepsTheOriginalRecord(string otherPage)
    {
        Respond("Same title", Page, OfficialSite);
        var id = await ImportEditedAsync("A.mp3");
        var oldPath = Path.Combine(Folder, "A.mp3");
        File.Delete(oldPath);

        Respond("Same title", new Uri(otherPage), OfficialSite);
        var result = await IdentifyAsync(Source("B.mp3").FullPath);

        // 原记录、它的手工编辑和来源关联都不动。新来源按标题冲突提示并留作待确认，由用户处理。
        Assert.False(result.Success);
        Assert.Contains("标题", result.ErrorMessage);
        var media = await Database.RunAsync(db => db.Medias.Include(m => m.Source).SingleAsync());
        Assert.Equal((id, oldPath, "我自己写的简介"), (media.Id, media.Source!.FullPath, media.Summary));
        Assert.EndsWith("B.mp3", await Database.RunAsync(db =>
            db.PendingIdentifications.Select(p => p.MediaSource!.FullPath).SingleAsync()));
    }

    [Fact]
    public async Task WorkWithoutAWorkPage_IsNeverTakenOverByTitleAlone()
    {
        Respond("Same title");
        var id = await ImportEditedAsync("A.mp3");
        var oldPath = Path.Combine(Folder, "A.mp3");
        File.Delete(oldPath);

        var result = await IdentifyAsync(Source("B.mp3").FullPath);
        Assert.False(result.Success);
        Assert.Contains("标题", result.ErrorMessage);
        Assert.Equal((id, oldPath), await Database.RunAsync(async db =>
        {
            var media = await db.Medias.Include(m => m.Source).SingleAsync();
            return (media.Id, media.Source!.FullPath);
        }));
    }

    [Fact]
    public async Task OriginalInAnUnreadableSubfolder_IsNotTreatedAsMoved()
    {
        // Windows 的目录权限不是这套模型。
        if (OperatingSystem.IsWindows()) return;
        Respond("Same work", Page);
        var folder = Directory.CreateDirectory(Path.Combine(Folder, "volume")).FullName;
        var original = Source(Path.Combine("volume", "A.mp3")).FullPath;
        var id = await ImportEditedAsync(Path.Combine("volume", "A.mp3"));
        var mode = File.GetUnixFileMode(folder);
        TaskResult result;
        try
        {
            File.SetUnixFileMode(folder, UnixFileMode.None);
            // 特权进程（root）不受目录权限限制，无法模拟这种情形。
            if (File.Exists(original)) return;
            // 监控目录本身仍然列得出内容，但这个文件读不到：既不是“存在”，也不是“确认缺失”。
            Assert.Equal(PathState.Unknown, SourcePresence.Probe(original));
            Assert.False(SourcePresence.IsConfirmedMissing(original, [Folder]));
            Assert.Equal(PathState.Missing, SourcePresence.Probe(Path.Combine(Folder, "nothing.mp3")));
            result = await IdentifyAsync(Source("B.mp3").FullPath);
        }
        finally
        {
            File.SetUnixFileMode(folder, mode);
        }

        Assert.False(result.Success);
        Assert.Contains("标题", result.ErrorMessage);
        Assert.True(File.Exists(original));
        var media = await Database.RunAsync(db => db.Medias.Include(m => m.Source).SingleAsync());
        Assert.Equal((id, original), (media.Id, media.Source!.FullPath));
    }

    [Fact]
    public async Task MoveAsync_OldPathThatCannotBeRead_IsNotTreatedAsRenamed()
    {
        if (OperatingSystem.IsWindows()) return;
        var folder = Directory.CreateDirectory(Path.Combine(Folder, "volume")).FullName;
        var album = Audio(Path.Combine("volume", "A.mp3"), "Kept");
        await SaveAsync(album);
        var oldPath = album.Source!.FullPath;
        var newPath = Source("B.mp3").FullPath;
        var mode = File.GetUnixFileMode(folder);
        try
        {
            File.SetUnixFileMode(folder, UnixFileMode.None);
            if (File.Exists(oldPath)) return;
            Assert.Null(await Sources.RunAsync(s => s.MoveAsync(oldPath, newPath, default)));
        }
        finally
        {
            File.SetUnixFileMode(folder, mode);
        }
        Assert.Equal(oldPath, await Database.RunAsync(db => db.MediaSources.Select(s => s.FullPath).SingleAsync()));
    }

    [Fact]
    public async Task MoveAsync_RenamedFolderWithoutItsOwnRecord_StillCarriesTheSourcesInside()
    {
        var oldPath = Directory.CreateDirectory(Path.Combine(Folder, "before")).FullName;
        var newPath = Path.Combine(Folder, "after");
        // 只登记了文件夹里的文件：一条已入库、一条待确认、一条的目标路径已经被别的记录占用。文件夹自己没有记录。
        var song = Audio(Path.Combine("before", "track.mp3"), "song", favorite: true);
        await SaveAsync(song);
        var staged = Assert.IsType<IdentificationOutcome.Matched>(await Files.RunAsync(s =>
            s.IdentifyAsync(Source(Path.Combine("before", "draft.mp3")).FullPath)));
        await Files.RunAsync(s => s.SavePendingAsync(staged.Draft));
        await SaveAsync(Audio(Path.Combine("before", "taken.mp3"), "taken"));
        var occupied = Path.Combine(newPath, "taken.mp3");
        await Database.RunAsync(async db =>
        {
            db.MediaSources.Add(new MediaSource { FullPath = occupied, PossibleTopCategory = TopCategory.Audio });
            await db.SaveChangesAsync();
        });
        Directory.Move(oldPath, newPath);

        // 原路径没有记录，文件夹本身交回新增和缺失流程；里面的来源已经跟随完毕。
        Assert.Null(await Sources.RunAsync(s => s.MoveAsync(oldPath, newPath, default)));

        var rows = await Database.RunAsync(db =>
            db.MediaSources.Include(s => s.MediaBase).ToDictionaryAsync(s => s.FullPath));
        var track = rows[Path.Combine(newPath, "track.mp3")];
        Assert.Equal((song.Id, Path.Combine(newPath, "track.mp3")), (track.MediaBase!.Id, track.EntryFilePath));
        Assert.Equal(song.Id, await Database.RunAsync(db => db.MediaFavorites.Select(f => f.MediaBaseId).SingleAsync()));
        // 待确认结果跟着来源记录走，仍然可以确认入库。
        var draft = rows[Path.Combine(newPath, "draft.mp3")];
        var pending = await Use<PendingIdentificationService>().RunAsync(s => s.LoadDraftAsync(draft.Id));
        Assert.Equal(draft.FullPath, pending!.Source.FullPath);
        // 新路径上已有的记录不被覆盖，撞上它的那一条留在原处。
        Assert.Null(rows[occupied].MediaBase);
        Assert.Equal("taken", rows[Path.Combine(oldPath, "taken.mp3")].MediaBase!.Title);
        Assert.Equal(4, rows.Count);

        // 重复的事件不再产生任何效果。
        Assert.Null(await Sources.RunAsync(s => s.MoveAsync(oldPath, newPath, default)));
        Assert.Equal(rows.Keys.Order(), await Database.RunAsync(db =>
            db.MediaSources.Select(s => s.FullPath).OrderBy(p => p).ToListAsync()));
    }

    [Fact]
    public async Task RenamingAWatchedFolderWithoutItsOwnRecord_SourcesInsideFollow()
    {
        var oldPath = Directory.CreateDirectory(Path.Combine(Folder, "before")).FullName;
        var song = Audio(Path.Combine("before", "track.mp3"), "song", favorite: true);
        await SaveAsync(song);
        // 改名后的文件夹自己按新增来源处理，这里让它识别不出结果。
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(null);
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions { AutoAddToDatabase = true }));
        try
        {
            var newPath = Path.Combine(Folder, "after");
            Directory.Move(oldPath, newPath);
            var moved = Path.Combine(newPath, "track.mp3");
            await UntilAsync(() => Database.RunAsync(db => db.MediaSources.AnyAsync(s => s.FullPath == moved)));
            var source = await Database.RunAsync(db =>
                db.MediaSources.Include(s => s.MediaBase).SingleAsync(s => s.FullPath == moved));
            Assert.Equal((song.Id, moved), (source.MediaBase!.Id, source.EntryFilePath));
            Assert.False(await Database.RunAsync(db =>
                db.MediaSources.AnyAsync(s => s.FullPath == Path.Combine(oldPath, "track.mp3"))));
            Assert.Equal(1, await Database.RunAsync(db => db.MediaFavorites.CountAsync()));
        }
        finally
        {
            await Monitor.StopAsync(Folder);
        }
    }

    [Fact]
    public async Task OfflineMove_FileTidiedIntoAFolder_EntryPointsAtTheFileInsideIt()
    {
        Respond("Album", Page);
        var id = await ImportEditedAsync("A.mp3");
        var album = Directory.CreateDirectory(Path.Combine(Folder, "Album")).FullName;
        File.Move(Path.Combine(Folder, "A.mp3"), Path.Combine(album, "A.mp3"));

        var result = await IdentifyAsync(album);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal("Relinked", result.ResultData!["outcome"]);
        var source = await Database.RunAsync(db =>
            db.Medias.Where(m => m.Id == id).Select(m => m.Source!).SingleAsync());
        // 原入口就是那个文件本身。只替换路径会把入口写成文件夹，要在新文件夹里找回同一个文件。
        Assert.Equal((album, true, Path.Combine(album, "A.mp3")), (source.FullPath, source.IsFolder, source.EntryFilePath));
    }

    /// <summary>用户给单个文件选了外面的播放器，之后把文件整理进了专辑文件夹。认得出还是它，播放器不变。拷了一份进去、再把原来的删掉的，不能因为播放器没有变就当成是它。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OfflineMove_FileTidiedIntoAFolder_KeepsThePlayerOutside(bool isCopied)
    {
        Respond("Album", Page);
        var id = await ImportEditedAsync("A.mp3");
        var player = Path.Combine(Directory.CreateDirectory(Folder + "-播放器").FullName, "player.exe");
        await File.WriteAllTextAsync(player, "播放器");
        await Sources.RunAsync(async s => await s.SetEntryFileAsync((await s.GetDetailsAsync(1))!, player));
        var before = await Database.RunAsync(db => db.MediaSources.AsNoTracking().SingleAsync());
        Assert.NotNull(before.EntryFileKey);
        var album = Directory.CreateDirectory(Path.Combine(Folder, "Album")).FullName;
        var (from, to) = (Path.Combine(Folder, "A.mp3"), Path.Combine(album, "A.mp3"));
        if (isCopied) File.Copy(from, to);
        if (isCopied) File.Delete(from);
        else File.Move(from, to);

        var result = await IdentifyAsync(album);
        var after = await Database.RunAsync(db => db.MediaSources.AsNoTracking().SingleAsync(s => s.Id == before.Id));
        Assert.Equal((player, before.EntryFileKey), (after.EntryFilePath, after.EntryFileKey));
        if (isCopied)
        {
            Assert.False(result.Success);
            Assert.Equal(before.FullPath, after.FullPath);
            return;
        }
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal("Relinked", result.ResultData!["outcome"]);
        Assert.Equal((album, true), (after.FullPath, after.IsFolder));
        Assert.Equal((id, "我自己写的简介"), await Database.RunAsync(async db => await db.Medias.SingleAsync() is var media ? (media.Id, media.Summary) : default));
    }

    /// <summary>同上，反过来：专辑文件夹里只有一首，搬出来成了单个文件。不止一首的，搬出来的只是其中一首，不是这张专辑，记录留在原处。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OfflineMove_FolderReducedToASingleFile_KeepsThePlayerOutside(bool hasOthers)
    {
        Respond("Album", Page);
        var album = Directory.CreateDirectory(Path.Combine(Folder, "Album")).FullName;
        var inner = Path.Combine(album, "disc.mp3");
        await File.WriteAllTextAsync(inner, "test");
        if (hasOthers) await File.WriteAllTextAsync(Path.Combine(album, "2.mp3"), "2");
        Assert.True((await IdentifyAsync(album)).Success);
        var player = Path.Combine(Directory.CreateDirectory(Folder + "-播放器").FullName, "player.exe");
        await File.WriteAllTextAsync(player, "播放器");
        await Sources.RunAsync(async s => await s.SetEntryFileAsync((await s.GetDetailsAsync(1))!, player));
        var single = Path.Combine(Folder, "single.mp3");
        File.Move(inner, single);
        Directory.Delete(album, recursive: true);

        var result = await IdentifyAsync(single);
        if (hasOthers)
        {
            Assert.False(result.Success);
            Assert.Equal((album, player), await Database.RunAsync(db => db.MediaSources.Where(s => s.Id == 1).Select(s => new ValueTuple<string, string?>(s.FullPath, s.EntryFilePath)).SingleAsync()));
            return;
        }
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal("Relinked", result.ResultData!["outcome"]);
        var source = await Database.RunAsync(db => db.MediaSources.SingleAsync());
        Assert.Equal((single, false, player), (source.FullPath, source.IsFolder, source.EntryFilePath));
    }

    [Fact]
    public async Task OfflineMove_FolderReducedToASingleFile_EntryIsThatFile()
    {
        Respond("Album", Page);
        var album = Directory.CreateDirectory(Path.Combine(Folder, "Album")).FullName;
        var inner = Path.Combine(album, "disc.mp3");
        await File.WriteAllTextAsync(inner, "test");
        Assert.True((await IdentifyAsync(album)).Success);
        var imported = await Database.RunAsync(db => db.MediaSources.Include(s => s.MediaBase).SingleAsync());
        await Sources.RunAsync(s => s.SetEntryFileAsync(imported, inner));

        var single = Path.Combine(Folder, "single.mp3");
        File.Move(inner, single);
        Directory.Delete(album);
        var result = await IdentifyAsync(single);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal("Relinked", result.ResultData!["outcome"]);
        var source = await Database.RunAsync(db => db.MediaSources.Include(s => s.MediaBase).SingleAsync());
        Assert.Equal((imported.MediaBase!.Id, single, false, single),
            (source.MediaBase!.Id, source.FullPath, source.IsFolder, source.EntryFilePath));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OfflineMove_FolderToFolder_KeepsTheEntryOnlyWhileTheFileIsStillThere(bool entrySurvives)
    {
        Respond("Album", Page);
        var album = Directory.CreateDirectory(Path.Combine(Folder, "Album")).FullName;
        var inner = Path.Combine(Directory.CreateDirectory(Path.Combine(album, "disc1")).FullName, "start.mp3");
        await File.WriteAllTextAsync(inner, "test");
        await File.WriteAllTextAsync(Path.Combine(album, "other.mp3"), "test");
        Assert.True((await IdentifyAsync(album)).Success);
        var imported = await Database.RunAsync(db => db.MediaSources.SingleAsync());
        await Sources.RunAsync(s => s.SetEntryFileAsync(imported, inner));

        var renamed = Path.Combine(Folder, "Album (2024)");
        Directory.Move(album, renamed);
        if (!entrySurvives) Directory.Delete(Path.Combine(renamed, "disc1"), recursive: true);
        var result = await IdentifyAsync(renamed);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal("Relinked", result.ResultData!["outcome"]);
        var source = await Database.RunAsync(db => db.MediaSources.SingleAsync());
        Assert.Equal(renamed, source.FullPath);
        // 入口文件还在就跟到新位置；不在了就清空，由用户重新选择，不能留下一个打不开的路径。
        Assert.Equal(entrySurvives ? Path.Combine(renamed, "disc1", "start.mp3") : null, source.EntryFilePath);
    }

    // 监控目录本身读得到，里面单独挂载的存储却可能离线。原文件其实还在，不能把记录改挂到另一份拷贝上。
    [Theory]
    [InlineData("empty-mount-point")] // 挂载点还在，里面是空的
    [InlineData("broken-link")] // 存储经目录链接接入，链接的目标暂时不可达
    [InlineData("folder-on-the-volume")] // 来源在存储上的子文件夹里，那个文件夹跟着存储一起不见了
    public async Task OriginalOnAnOfflineVolumeInsideTheWatchFolder_IsNotTreatedAsMoved(string kind)
    {
        var link = kind == "broken-link";
        // 创建目录链接在 Windows 上需要额外的权限。
        if (link && OperatingSystem.IsWindows()) return;
        Respond("One work", Page);
        var mount = Path.Combine(Folder, "volume");
        var online = link ? Folder + "-remote" : mount;
        var detached = Folder + "-detached";
        Directory.CreateDirectory(online);
        if (link) Directory.CreateSymbolicLink(mount, online);
        var relative = Path.Combine("volume", "A.mp3");
        if (kind == "folder-on-the-volume")
        {
            Directory.CreateDirectory(Path.Combine(online, "Album"));
            relative = Path.Combine("volume", "Album", "A.mp3");
        }
        var original = Path.Combine(Folder, relative);
        var id = await ImportEditedAsync(relative);

        // 存储离线。监控目录和里面的另一份拷贝仍然读得到。
        Directory.Move(online, detached);
        if (!link) Directory.CreateDirectory(mount);
        TaskResult result;
        try
        {
            // 系统的回答和文件被移走时一样是“没有这个名字”，要看它的上一级目录才分辨得出来。
            Assert.Equal(PathState.Missing, SourcePresence.Probe(original));
            Assert.False(SourcePresence.IsConfirmedMissing(original, [Folder]));
            result = await IdentifyAsync(Source("B.mp3").FullPath);
        }
        finally
        {
            if (!link) Directory.Delete(mount);
            Directory.Move(detached, online);
        }

        // 存储恢复后原文件还在，记录仍然指向它。另一份拷贝按标题冲突留作待确认，由用户处理。
        Assert.True(File.Exists(original));
        Assert.False(result.Success);
        Assert.Contains("标题", result.ErrorMessage);
        var media = await Database.RunAsync(db => db.Medias.Include(m => m.Source).SingleAsync());
        Assert.Equal((id, original, "我自己写的简介"), (media.Id, media.Source!.FullPath, media.Summary));
        Assert.EndsWith("B.mp3", await Database.RunAsync(db =>
            db.PendingIdentifications.Select(p => p.MediaSource!.FullPath).SingleAsync()));
    }

    // 上面这种保守判断的代价：原来所在的文件夹已经空了时，无法和存储离线区分，不再自动跟随。
    // 文件夹里还有别的内容时照常跟随。
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OfflineMove_OutOfASubfolder_FollowsOnlyWhileThatFolderStillHasContent(bool folderKeepsContent)
    {
        Respond("Online", Page);
        var folder = Directory.CreateDirectory(Path.Combine(Folder, "inbox")).FullName;
        if (folderKeepsContent) await File.WriteAllTextAsync(Path.Combine(folder, "other.mp3"), "test");
        var id = await ImportEditedAsync(Path.Combine("inbox", "A.mp3"));
        var oldPath = Path.Combine(folder, "A.mp3");
        var newPath = Path.Combine(Folder, "B.mp3");
        File.Move(oldPath, newPath);

        var result = await IdentifyAsync(newPath);
        var media = await Database.RunAsync(db => db.Medias.Include(m => m.Source).SingleAsync());
        Assert.Equal(id, media.Id);
        if (folderKeepsContent)
        {
            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal("Relinked", result.ResultData!["outcome"]);
            Assert.Equal(newPath, media.Source!.FullPath);
        }
        else
        {
            Assert.False(result.Success);
            Assert.Contains("标题", result.ErrorMessage);
            Assert.Equal(oldPath, media.Source!.FullPath);
        }
    }

#if SMB_ACCEPTANCE
    // scripts/verify/smb.sh 在独立虚拟机里控制挂载，测试进程只以普通用户身份操作媒体库。
    private static readonly string SmbWork = Environment.GetEnvironmentVariable("SMB_WORK")!;

    private static async Task RequestAsync(string action, string argument = "")
    {
        var marker = Path.Combine(SmbWork, action);
        await File.WriteAllTextAsync(marker + ".new", argument);
        File.Move(marker + ".new", marker);
        await UntilAsync(() => Task.FromResult(File.Exists(marker + ".done")), 90);
    }

    /// <summary>别的电脑放进共享里的，系统不会通知这台。卸载之后马上又挂载上，监听就失效了，看上去还是原来那个。两种都要自己发现，不用等重启或者手动扫描。</summary>
    [Fact]
    public async Task SmbRemount_FilesPutInWithoutANotificationAreFound()
    {
        var volume = Path.Combine(SmbWork, "volume");
        var monitor = Root.GetRequiredService<MonitorService>();
        var tasks = Root.GetRequiredService<TaskMetadataStore>();
        var expected = new List<string>();
        Task PutOnTheServerAsync(string name) => RequestAsync("put-" + name, name);
        async Task QueuedAsync(params string[] names)
        {
            expected.AddRange(names);
            string[] Queued() => tasks.GetActiveTaskIds().Select(id => tasks.Find(id)?.Task).OfType<SingleSourceIdentificationTask>().Select(task => Path.GetFileName(task.SourcePath)).ToArray();
            await UntilAsync(() => Task.FromResult(names.All(Queued().Contains)), 90);
            Assert.All(expected, name => Assert.Single(Queued(), name)); // 以前的也没有又提交一遍
        }
        Task PutHereAsync(string name) => File.WriteAllTextAsync(Path.Combine(volume, name), "这台电脑放进来的");

        Assert.True(await monitor.StartAsync(volume, "watch", new IdentificationOptions()));
        await monitor.AlignAsync(volume, again: false, default);
        await PutOnTheServerAsync("remote.mp3");
        await QueuedAsync("remote.mp3");
        // 两边同时在放。这台电脑放的有通知，不能因此当作都知道了
        await PutOnTheServerAsync("remote-together.mp3");
        await PutHereAsync("local-together.mp3");
        await QueuedAsync("remote-together.mp3", "local-together.mp3");
        await Task.Delay(TimeSpan.FromSeconds(25)); // 刚补扫过，要歇一会儿才看
        await PutOnTheServerAsync("remote-before.mp3");
        await Task.Delay(TimeSpan.FromSeconds(6));
        await PutHereAsync("local-after.mp3");
        await QueuedAsync("remote-before.mp3", "local-after.mp3");
        await RequestAsync("remount");
        await PutHereAsync("remounted.mp3");
        await QueuedAsync("remounted.mp3");
        await monitor.StopAsync(volume);
        foreach (var name in expected) File.Delete(Path.Combine(volume, name));
    }

    [Fact]
    public async Task SmbRemount_OfflineApprovalMustNotReplaceOriginal()
    {
        Respond("One work", Page);
        var volume = Path.Combine(SmbWork, "volume");
        Root.GetRequiredService<Config>().Source.WatchFolders.Add(volume);
        var original = Path.Combine(volume, "A.mp3");
        var id = await ImportEditedAsync(original);
        var before = await Database.RunAsync(db => db.MediaSources.SingleAsync());
        var attached = WatchRoot.Read(volume);
        Assert.NotNull(attached);
        await RequestAsync("detach");
        var detached = WatchRoot.Read(volume);
        Assert.NotNull(detached);
        Assert.NotEqual(attached, detached);
        Assert.False(File.Exists(original));
        Assert.True(File.Exists(Path.Combine(volume, "README.txt")));

        var candidate = Source("B.mp3").FullPath;
        var result = await IdentifyAsync(candidate);
        Assert.False(result.Success);
        Assert.Contains("标题", result.ErrorMessage);
        var staged = await Database.RunAsync(db => db.PendingIdentifications.SingleAsync());
        var draft = await Use<PendingIdentificationService>().RunAsync(s => s.LoadDraftAsync(staged.MediaSourceId));
        await Assert.ThrowsAsync<MediaConflictException>(() => Files.RunAsync(s => s.CommitAsync(draft!)));
        Assert.Null(draft!.MovedFrom);

        await RequestAsync("reconnect");
        Assert.NotEqual(detached, WatchRoot.Read(volume));
        Assert.Equal("test", await File.ReadAllTextAsync(original));
        var calls = Website.Calls;
        var rescan = await IdentifyAsync(original);
        Assert.True(rescan.Success, rescan.ErrorMessage);
        Assert.Equal("Existing", rescan.ResultData!["outcome"]);
        Assert.Equal(id, rescan.ResultData["mediaId"]);
        Assert.Equal(calls, Website.Calls);
        var media = await Database.RunAsync(db => db.Medias.Include(m => m.Source).SingleAsync());
        Assert.Equal((id, "我自己写的简介"), (media.Id, media.Summary));
        Assert.Equal((before.Id, original, before.EntryFilePath, before.FileKey),
            (media.Source!.Id, media.Source.FullPath, media.Source.EntryFilePath, media.Source.FileKey));
        var pending = await Database.RunAsync(db => db.PendingIdentifications.Include(p => p.MediaSource).SingleAsync());
        Assert.Equal((candidate, staged.MediaBaseJson), (pending.MediaSource!.FullPath, pending.MediaBaseJson));
    }

    /// <summary>
    /// 作品的文件夹在本机上，里面只有一段广告，正文在单独挂载进来的共享里。共享还挂着、服务器上不让列里面的文件夹了，或者只卸载了共享，作品的文件夹照样读得到：不入库，候选留着，说清是哪一种。都恢复之后再入库，只有一条。
    /// </summary>
    [Fact]
    public async Task SmbRemount_WorkWhoseBodyIsOnTheShare_WaitsUntilItIsBack()
    {
        var (work, body, pages) = (Path.Combine(SmbWork, "work"), Path.Combine(SmbWork, "work", "body"), Path.Combine(SmbWork, "work", "body", "pages"));
        await RequestAsync("body-attach");
        await File.WriteAllTextAsync(Path.Combine(work, "ad.mp4"), "ad");
        Directory.CreateDirectory(pages);
        for (var i = 1; i <= 12; i++) await File.WriteAllTextAsync(Path.Combine(pages, $"{i:00}.jpg"), new string('x', 3000 + i));
        var manual = await Files.RunAsync(s => s.BeginManualAddAsync(work));
        await Files.RunAsync(s => s.SavePendingAsync(manual.CreateDraft("我改过的标题", TopCategory.Picture)));
        var staged = await Database.RunAsync(db => db.PendingIdentifications.Include(p => p.MediaSource).SingleAsync());
        Assert.Equal("body", Assert.Single(SeenFile.ReadApart(staged.MediaSource!.FileKey)).Path);
        async Task<MediaDraft> LoadAsync() => (await Use<PendingIdentificationService>().RunAsync(s => s.LoadDraftAsync(staged.MediaSourceId)))!;

        foreach (var (lose, restore, why) in new[] { ("body-deny", "body-allow", "没有权限读取作品里面的“body/pages”"), ("body-detach", "body-reattach", "作品里面的“body”所在的存储没有接上") })
        {
            await RequestAsync(lose);
            var waiting = await LoadAsync();
            Assert.Contains(why, (await Assert.ThrowsAsync<MediaConflictException>(() => Files.RunAsync(s => s.CommitAsync(waiting)))).Message);
            Assert.Equal(0, await Database.RunAsync(db => db.Medias.CountAsync()));
            var kept = await Database.RunAsync(db => db.PendingIdentifications.Include(p => p.MediaSource).SingleAsync());
            Assert.Equal((staged.Id, staged.MediaBaseJson, staged.MediaSource.FileKey), (kept.Id, kept.MediaBaseJson, kept.MediaSource!.FileKey));
            await RequestAsync(restore);
            Assert.Equal(12, Directory.GetFiles(pages).Length);
        }

        var draft = await LoadAsync();
        await Files.RunAsync(s => s.CommitAsync(draft));
        var media = await Database.RunAsync(db => db.Medias.Include(m => m.Source).SingleAsync());
        Assert.Equal(("我改过的标题", staged.MediaSourceId), (media.Title, media.Source!.Id));
        Assert.Equal(0, await Database.RunAsync(db => db.PendingIdentifications.CountAsync()));
    }

    /// <summary>专辑在本机上，只有一首歌链接到共享里。卸载之后链接还打得开，打开的是挂载点下面原来就有的同名小文件，不是那一首：不入库，候选留着，说清是哪一首。接回来再入库，只有一条。</summary>
    [Fact]
    public async Task SmbRemount_SongLinkedToTheShare_IsNotTheFileUnderTheMountPoint()
    {
        var (album, song) = (Directory.CreateDirectory(Path.Combine(SmbWork, "album")).FullName, Path.Combine(SmbWork, "volume", "07.mp3"));
        for (var i = 1; i <= 6; i++) await File.WriteAllTextAsync(Path.Combine(album, $"{i:00}.mp3"), new string('x', 9000 + i));
        await File.WriteAllTextAsync(song, new string('y', 3000));
        File.CreateSymbolicLink(Path.Combine(album, "07.mp3"), song);
        var manual = await Files.RunAsync(s => s.BeginManualAddAsync(album));
        await Files.RunAsync(s => s.SavePendingAsync(manual.CreateDraft("我改过的标题", TopCategory.Audio)));
        var staged = await Database.RunAsync(db => db.PendingIdentifications.Include(p => p.MediaSource).SingleAsync());
        async Task<MediaDraft> LoadAsync() => (await Use<PendingIdentificationService>().RunAsync(s => s.LoadDraftAsync(staged.MediaSourceId)))!;

        await RequestAsync("song-detach");
        Assert.InRange(new FileInfo(song).Length, 1, 100); // 露出来的是另一个
        var waiting = await LoadAsync();
        Assert.Contains("作品里面的“07.mp3”所在的存储没有接上", (await Assert.ThrowsAsync<MediaConflictException>(() => Files.RunAsync(s => s.CommitAsync(waiting)))).Message);
        var kept = await Database.RunAsync(db => db.PendingIdentifications.Include(p => p.MediaSource).SingleAsync());
        Assert.Equal((staged.Id, staged.MediaBaseJson, staged.MediaSource!.FileKey), (kept.Id, kept.MediaBaseJson, kept.MediaSource!.FileKey));
        await RequestAsync("song-reattach");
        Assert.Equal(3000, new FileInfo(song).Length);

        var draft = await LoadAsync();
        await Files.RunAsync(s => s.CommitAsync(draft));
        var media = await Database.RunAsync(db => db.Medias.Include(m => m.Source).SingleAsync());
        Assert.Equal(("我改过的标题", staged.MediaSourceId), (media.Title, media.Source!.Id));
        Assert.Equal(0, await Database.RunAsync(db => db.PendingIdentifications.CountAsync()));
        File.Delete(song);
    }
#endif

    [Theory]
    [InlineData(true, false, ".gitkeep")]
    [InlineData(true, false, "README.txt")]
    [InlineData(true, false, "other.mp3")]
    [InlineData(false, false, ".gitkeep")]
    [InlineData(false, true, ".gitkeep")]
    public async Task OfflineMountWithPlaceholder_OriginalRecordShouldStayOnVolume(
        bool autoAdd, bool approveWhileOffline, string placeholder)
    {
        Respond("One work", Page);
        var mount = Directory.CreateDirectory(Path.Combine(Folder, "volume")).FullName;
        var detached = Folder + "-detached";
        var original = Path.Combine(mount, "A.mp3");
        var id = await ImportEditedAsync(Path.Combine("volume", "A.mp3"));
        var before = await Database.RunAsync(db => db.MediaSources.SingleAsync());
        Directory.Move(mount, detached);
        Directory.CreateDirectory(mount);
        var marker = Path.Combine(mount, placeholder);
        await File.WriteAllTextAsync(marker, "");
        try
        {
            Assert.True(File.Exists(Path.Combine(detached, "A.mp3")));
            Assert.False(File.Exists(original));
            var result = await IdentifyAsync(Source("B.mp3").FullPath, autoAdd);
            Assert.Equal(!autoAdd, result.Success);
            if (autoAdd) Assert.Contains("标题", result.ErrorMessage);
            var staged = await Database.RunAsync(db => db.PendingIdentifications.SingleAsync());
            if (approveWhileOffline)
            {
                var draft = await Use<PendingIdentificationService>().RunAsync(s => s.LoadDraftAsync(staged.MediaSourceId));
                await Assert.ThrowsAsync<MediaConflictException>(() => Files.RunAsync(s => s.CommitAsync(draft!)));
                Assert.Null(draft!.MovedFrom);
                Assert.Equal(staged.MediaBaseJson, await Database.RunAsync(db =>
                    db.PendingIdentifications.Select(p => p.MediaBaseJson).SingleAsync()));
            }
        }
        finally
        {
            File.Delete(marker);
            Directory.Delete(mount);
            Directory.Move(detached, mount);
        }

        Assert.EndsWith("B.mp3", await Database.RunAsync(db =>
            db.PendingIdentifications.Select(m => m.MediaSource!.FullPath).SingleAsync()));
        Assert.True(File.Exists(original));
        var media = await Database.RunAsync(db => db.Medias.Include(m => m.Source).SingleAsync());
        Assert.Equal((id, "我自己写的简介"), (media.Id, media.Summary));
        Assert.Equal((before.Id, original, before.EntryFilePath, before.FileKey),
            (media.Source!.Id, media.Source.FullPath, media.Source.EntryFilePath, media.Source.FileKey));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SameDirectory_IdenticalCopyOrMissingIdentity_DoesNotTakeOver(bool legacy)
    {
        Respond("One work", Page);
        var id = await ImportEditedAsync("A.mp3");
        var original = Path.Combine(Folder, "A.mp3");
        var other = Path.Combine(Folder, "B.mp3");
        if (legacy)
        {
            await Database.RunAsync(db => db.MediaSources.ExecuteUpdateAsync(set =>
                set.SetProperty(s => s.FileKey, (string?)null)));
            File.Move(original, other);
        }
        else
        {
            File.Copy(original, other);
            File.Move(original, Folder + "-offline.mp3");
            Assert.Null(await Sources.RunAsync(s => s.MoveAsync(original, other, default)));
        }

        Assert.False((await IdentifyAsync(other)).Success);
        var media = await Database.RunAsync(db => db.Medias.Include(m => m.Source).SingleAsync());
        Assert.Equal((id, original), (media.Id, media.Source!.FullPath));
        Assert.Equal(1, await Database.RunAsync(db => db.PendingIdentifications.CountAsync()));
    }

    [Fact]
    public async Task PendingMove_TargetReplacedBeforeApproval_KeepsOriginalAndDraft()
    {
        Respond("One work", Page);
        var id = await ImportEditedAsync("A.mp3");
        var target = Move("A.mp3", "B.mp3");
        Assert.True((await IdentifyAsync(target, autoAdd: false)).Success);
        var staged = await Database.RunAsync(db => db.PendingIdentifications.SingleAsync());
        var draft = await Use<PendingIdentificationService>().RunAsync(s => s.LoadDraftAsync(staged.MediaSourceId));
        File.Move(target, Folder + "-offline.mp3");
        await File.WriteAllTextAsync(target, "test");

        await Assert.ThrowsAsync<MediaConflictException>(() => Files.RunAsync(s => s.CommitAsync(draft!)));
        Assert.Equal(staged.Id, await Database.RunAsync(db => db.PendingIdentifications.Select(p => p.Id).SingleAsync()));
        var media = await Database.RunAsync(db => db.Medias.Include(m => m.Source).SingleAsync());
        Assert.Equal((id, Path.Combine(Folder, "A.mp3")), (media.Id, media.Source!.FullPath));
    }
}
