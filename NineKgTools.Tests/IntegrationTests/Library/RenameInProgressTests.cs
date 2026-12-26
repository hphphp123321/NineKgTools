using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Source;
using Xunit.Abstractions;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>
/// 专辑改了名，记录还没有跟过去。从收到通知起，到写进库里为止，里面单独登记过的都不能在新的位置上又登记一条：原来的记录就跟不过去了，收藏会留在一个已经没有了的位置上。
/// 通知由测试来说，在每个系统上都一样。
/// </summary>
public sealed class RenameInProgressTests(ITestOutputHelper output) : RenameFixture(patience: 30, settle: 0.4, check: 1, output)
{
    private const string Waiting = "要等原来的记录跟过来";
    private string Song => At("B", "02.mp3");

    /// <summary>专辑和里面单独登记过的一首。磁盘上已经改成了 B，里面又放进来一首新的，通知还没有说。</summary>
    private async Task<Registered[]> RenameAlbumAsync(bool isImported)
    {
        Write(At("专辑", "01.mp3"), "专辑里的");
        Write(At("专辑", "02.mp3"), "单独登记过的");
        await ImportAsync(At("专辑"), "专辑");
        if (isImported) await ImportAsync(At("专辑", "02.mp3"), "单曲");
        else await StageAsync(At("专辑", "02.mp3"), "单曲");
        await FavoriteAllAsync();
        _storage.IsSilent = true;
        Assert.True(await Monitor.StartAsync(Folder, "watch", new IdentificationOptions()));
        await Monitor.AlignAsync(Folder, again: false, default);
        MoveFolder(At("专辑"), At("B"));
        Write(At("B", "03.mp3"), "新放进来的");
        return await ReadSourcesAsync(2);
    }

    /// <summary>记录都跟过来了，编号、收藏和候选都还在，没有另外登记。</summary>
    private async Task AssertFollowedAsync(Registered[] before, params string[] others)
    {
        Assert.Null(Monitor.GetStatus(At("B")));
        await UntilAsync(async () => (await FindBeingRenamedAsync()).Count == 0);
        Assert.Equal(before.Select(source => source with { Path = source.Path.Replace("专辑", "B"), Entry = source.Entry?.Replace("专辑", "B") }), await ReadSourcesAsync(2));
        Assert.Equal(new[] { "B = 专辑", "B/02.mp3 = 单曲" }.Concat(others).Order(), await RowsAsync());
        await Monitor.StopAsync(Folder);
    }

    /// <summary>用户这时去识别、添加里面登记过的那一首，或者只扫描一次新的专辑文件夹，都不能登记它，也不能因为站点没有匹配、没有答复就留一条待识别的。确实新放进来的照常登记。</summary>
    /// <param name="how">manual 是这时才打开手动添加，draft 是收到通知之前就打开了，queued 是那时已经排着队。scan 是扫描 B 自己。后面是站点的结果，没有写的是没有匹配。</param>
    [Theory]
    [InlineData("preview", true)]
    [InlineData("preview", false)]
    [InlineData("queue", true)]
    [InlineData("manual", true)]
    [InlineData("manual", false)]
    [InlineData("draft", true)]
    [InlineData("draft", false)]
    [InlineData("draft imported", true)]
    [InlineData("queued", true)]
    [InlineData("queued", false)]
    [InlineData("queued, matched", true)]
    [InlineData("queued, no answer", true)]
    [InlineData("scan", true)]
    [InlineData("scan", false)]
    [InlineData("scan, matched", true)]
    [InlineData("scan, no answer", true)]
    public async Task RegisteredSong_IsNotTakenBeforeItIsLookedAt(string how, bool isImported)
    {
        var before = await RenameAlbumAsync(isImported);
        var asked = new ConcurrentBag<string>();
        Website.RespondAsync = (query, _) =>
        {
            asked.Add(query.FileName);
            return how.EndsWith("no answer") ? throw new HttpRequestException("站点没有答复") : Task.FromResult(how.EndsWith("matched") ? AudioWork("站点上的作品", "1") : null);
        };
        var target = how.StartsWith("draft") ? await Use<FilesService>().RunAsync(s => s.BeginManualAddAsync(Song)) : null;
        if (how.StartsWith("queued")) await Use<FilesService>().RunAsync(s => s.IdentifySingleMedia(Song));
        var hold = new TaskCompletionSource();
        var holding = Root.GetRequiredService<SourceDiscovery>().RunAsync(At("B"), async () => // 别的任务正在处理 B，改名要等它
        {
            await hold.Task;
            return true;
        }, default);
        try
        {
            _storage.Silent!.Rename("专辑", "B");
            await UntilAsync(async () => (await FindBeingRenamedAsync()).Contains(At("B")));
            await TryAsync(how, target);
            Assert.Equal(before, await ReadSourcesAsync(2));
            if (how.StartsWith("scan")) Assert.Equal(["01", "03"], asked.Select(name => Path.GetFileNameWithoutExtension(name)).Distinct().Order()); // 不用白问一次站点
            await StageAsync(At("B", "03.mp3"), "新的");
        }
        finally { hold.SetResult(); }
        await holding;
        await AssertFollowedAsync(before, how.StartsWith("scan") ? ["B/01.mp3 = " + (how.EndsWith("matched") ? "站点上的作品" : ""), "B/03.mp3 = 新的"] : ["B/03.mp3 = 新的"]);
    }

    /// <summary>同上，已经核对完了，正在写进库里。保存的时候记录可能还没有跟过来，要等一等；也可能刚好跟过来了，用的就是原来那一条。</summary>
    [Theory]
    [InlineData("preview")]
    [InlineData("queue")]
    [InlineData("manual")]
    [InlineData("draft")]
    [InlineData("draft imported")]
    [InlineData("queued")]
    public async Task RegisteredSong_IsNotTakenBeforeItIsWritten(string how)
    {
        var before = await RenameAlbumAsync(isImported: true);
        var target = how.StartsWith("draft") ? await Use<FilesService>().RunAsync(s => s.BeginManualAddAsync(Song)) : null;
        if (how == "queued") await Use<FilesService>().RunAsync(s => s.IdentifySingleMedia(Song));
        Task trying;
        await using (await OccupyDatabaseAsync())
        {
            _storage.Silent!.Rename("专辑", "B");
            await UntilAsync(async () => (await FindBeingRenamedAsync()).Contains(At("B")));
            await Task.Delay(1500);
            Assert.Equal(before, await ReadSourcesAsync(2));
            trying = Task.Run(() => TryAsync(how, target, isWritten: true)); // SQLite 等的时候会占着线程
            if (target == null && how != "queued") await trying.WaitAsync(TimeSpan.FromSeconds(10)); // 不用等着写
            else await Task.Delay(1000);
        }
        await trying;
        await AssertFollowedAsync(before);
    }

    /// <summary>核对完了要写的时候，别的操作一直占着库，等不到。过一会儿再写，不能就当作新放进来的，记录留在原处。</summary>
    [Fact]
    public async Task RenameThatCannotBeWritten_IsTriedAgain()
    {
        var before = await RenameAlbumAsync(isImported: true);
        _storage.RetryAfter = TimeSpan.FromSeconds(1);
        _busyLimit = 1;
        await using (await OccupyDatabaseAsync())
        {
            _storage.Silent!.Rename("专辑", "B");
            await Task.Delay(4000);
            Assert.Equal(new[] { At("B"), Song }, (await FindBeingRenamedAsync()).Order());
            Assert.Equal(before, await ReadSourcesAsync(2));
        }
        await AssertFollowedAsync(before);
        Assert.Empty(QueuedNames());
    }

    /// <summary>新的名字已经有了，原来的名字却读不到，不知道它是不是真的改走了。恢复之后再看，不能就此认定没有改名。</summary>
    [Fact]
    public async Task RenameWhoseOldNameCannotBeRead_IsLookedAtLater()
    {
        Write(At("B", "01.mp3"), "专辑里的");
        var look = new Renaming(At(new string('x', 300)), At("B")).LookNow(); // 这么长的名字，系统说的不是没有，是出错
        Assert.Null(await Use<SourceService>().RunAsync(s => s.MoveAsync(look.Renaming.OldPath, look.Renaming.NewPath, default, look)));
        Assert.Equal([At("B")], look.Unread);
    }

    private volatile int _busyLimit = 30; // 库被占着时等几秒

    protected override void ConfigureServices(IServiceCollection services, Config config)
    {
        base.ConfigureServices(services, config);
        services.ConfigureDbContext<MediaDbContext>(options => options.AddInterceptors(new BusyLimit(() => _busyLimit)));
    }

    private sealed class BusyLimit(Func<int> read) : DbConnectionInterceptor
    {
        public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData) => ((SqliteConnection)connection).DefaultTimeout = read();
        public override Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken ct = default)
        {
            ConnectionOpened(connection, eventData);
            return Task.CompletedTask;
        }
    }

    /// <summary>别的操作正在写，占着库，释放之后才轮到后面的。</summary>
    private async Task<SqliteConnection> OccupyDatabaseAsync()
    {
        var other = new SqliteConnection(new SqliteConnectionStringBuilder(Root.GetRequiredService<Config>().Database.GetConnectionString()) { Pooling = false }.ToString());
        await other.OpenAsync();
        await using var begin = other.CreateCommand();
        begin.CommandText = "BEGIN IMMEDIATE";
        await begin.ExecuteNonQueryAsync();
        return other;
    }

    /// <param name="isWritten">轮到保存的时候，记录可能已经写进去了。</param>
    private async Task TryAsync(string how, ManualAddTarget? target, bool isWritten = false)
    {
        switch (how.Split(',')[0])
        {
            case "preview":
                Assert.Contains(Waiting, (await Use<FilesService>().RunAsync(s => s.IdentifyForPreviewAsync(Song, new IdentificationOptions()))).FailureMessage);
                break;
            case "queue":
                Assert.Contains(Waiting, (await Assert.ThrowsAsync<MediaConflictException>(() => Use<FilesService>().RunAsync(s => s.IdentifySingleMedia(Song)))).Message);
                break;
            case "manual":
                Assert.Contains(Waiting, (await Assert.ThrowsAsync<MediaConflictException>(() => StageAsync(Song, "又一首"))).Message);
                Assert.Contains(Waiting, (await Assert.ThrowsAsync<MediaConflictException>(() => ImportAsync(Song, "又一首"))).Message);
                break;
            case "draft":
                await AssertRefusedAsync(s => s.SavePendingAsync(target!.CreateDraft("又一首", TopCategory.Audio)));
                break;
            case "draft imported":
                await AssertRefusedAsync(s => s.CommitAsync(target!.CreateDraft("又一首", TopCategory.Audio)));
                break;
            case "queued":
                await ExecuteQueuedAsync();
                break;
            case "scan":
                await ScanAllAsync(At("B"));
                break;
        }

        async Task AssertRefusedAsync(Func<FilesService, Task<int>> save)
        {
            var error = await Record.ExceptionAsync(() => Use<FilesService>().RunAsync(save));
            if (isWritten && error is null) return;
            var refused = Assert.IsType<MediaConflictException>(error);
            if (!isWritten) Assert.Contains(Waiting, refused.Message);
        }
    }
}
