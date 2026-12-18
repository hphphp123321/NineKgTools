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
        Assert.True(Monitor.TryStart(Folder, "watch", new IdentificationOptions { AutoAddToDatabase = true }));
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
        Assert.True(Monitor.TryStart(Folder, "watch", null));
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

    [Fact]
    public async Task OfflineMove_SameWorkFollowsToTheNewPathInsteadOfTitleConflict()
    {
        Respond("Online", Page, OfficialSite);
        var id = await ImportEditedAsync("A.mp3");
        var oldPath = Path.Combine(Folder, "A.mp3");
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OriginalOutsideAnyWatchFolder_FollowsOnlyWhileItsOwnFolderIsStillReadable(bool folderPresent)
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

            // 目录还在、只是这个文件没了：确实被移走了。整个目录都不见了：可能只是硬盘没接上。
            if (folderPresent) File.Delete(original);
            else Directory.Delete(outside, recursive: true);

            var newPath = Source("B.mp3").FullPath;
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
}
