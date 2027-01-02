using AngleSharp.Dom;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Source;
using NineKgTools.HostFiles;
using NineKgTools.Pages.Medias;
using NineKgTools.Pages.Sources;

namespace NineKgTools.Web.Tests;

/// <summary>不真的启动程序，只记下打开过什么。</summary>
internal sealed class Launcher : IFileExplorerService
{
    public List<string> Opened { get; } = [];
    public bool IsLocalAccessSupported => true;

    public void Install(IServiceCollection services, StorageProbe storage)
    {
        services.RemoveAll<StorageProbe>();
        services.AddSingleton(storage);
        services.AddScoped<IFileExplorerService>(sp => new TimedFileExplorerService(this, sp.GetRequiredService<StorageProbe>()));
    }

    private Task<FileOperationResult> OpenAsync(string path)
    {
        Opened.Add(path);
        return Task.FromResult(FileOperationResult.Ok());
    }

    public Task<FileOperationResult> ShowFileInExplorerAsync(string filePath) => OpenAsync(filePath);
    public Task<FileOperationResult> OpenFolderInExplorerAsync(string folderPath) => OpenAsync(folderPath);
    public Task<FileOperationResult> OpenFileWithDefaultAppAsync(string filePath) => OpenAsync(filePath);
    public Task<FileOperationResult> RunExecutableAsync(string executablePath, string? arguments = null) => OpenAsync(executablePath);
}

/// <summary>点了打开之后等着磁盘的时候，位置或者入口变了。</summary>
public sealed class OpenEntryTests : WebTest
{
    private readonly SilentStorage _storage = new(patience: 20000);
    private readonly Launcher _launcher = new();

    protected override void ConfigureServices(IServiceCollection services) => _launcher.Install(services, _storage);

    private Task<MediaDbContext> DbAsync() => Services.GetRequiredService<IDbContextFactory<MediaDbContext>>().CreateDbContextAsync();

    /// <summary>两部都选好了启动程序的游戏。</summary>
    /// <returns>前一部的来源和作品编号。</returns>
    private async Task<(int Source, int Media)> AddGamesAsync(string mine, string other)
    {
        await using (var db = await DbAsync())
        {
            var works = await db.Medias.OrderBy(m => m.Id).Take(2).ToListAsync();
            foreach (var (work, folder) in new[] { (works[0], mine), (works[1], other) })
            {
                var entry = Path.Combine(folder, "game.exe");
                await File.WriteAllTextAsync(entry, folder);
                work.Source = new()
                {
                    FullPath = folder, IsFolder = true, Identified = true, InDatabase = true, PossibleTopCategory = TopCategory.Game, FileKey = await _storage.SeeAsync(folder, default),
                    EntryFilePath = entry, EntryFileKey = FileMark.Read(entry, _storage.Inspect)!.TakePrint(entry).ToString()
                };
            }
            await db.SaveChangesAsync();
        }
        await using (var db = await DbAsync())
            return await db.MediaSources.Where(s => s.FullPath == mine).Select(s => new ValueTuple<int, int>(s.Id, s.MediaBase!.Id)).SingleAsync();
    }

    private static IElement? FindOpenButton(IRenderedComponent<IComponent> page) => page.FindAll("button").SingleOrDefault(b => b.TextContent.Trim() is "启动游戏" or "启动" or "打开文件");

    private async Task<IRenderedComponent<IComponent>> ShowAsync((int Source, int Media) id, bool onTheWorkPage, string place)
    {
        IRenderedComponent<IComponent> page = onTheWorkPage ? Render<MediaPage>(p => p.Add(x => x.Id, id.Media)) : Render<SourceDetailPage>(p => p.Add(x => x.Id, id.Source));
        page.WaitForAssertion(() => Assert.False(FindOpenButton(page)?.HasAttribute("disabled") ?? true));
        page.WaitForAssertion(() => Assert.Contains(place, page.Markup));
        await Task.Delay(300); // 页面上别的读取先做完
        return page;
    }

    /// <summary>点的时候入口不在，核对到一半才出现，却是另一部的。不管是在哪一步，都不能启动它，再点一次说得出是谁的。放回来之后照常启动。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EntryThatAppearsWhileItIsBeingOpened_IsNotStartedForTheOtherWork(bool onTheWorkPage)
    {
        var (mine, other) = (Folder("库", "月下旅馆"), Folder("库", "星海旅人"));
        var page = await ShowAsync(await AddGamesAsync(mine, other), onTheWorkPage, mine);
        var (entry, its, away) = (Path.Combine(mine, "game.exe"), Path.Combine(other, "game.exe"), Path.Combine(Folder("挪开的"), "game.exe"));
        async Task<string?> OpenAsync()
        {
            Toasts.Clear();
            _launcher.Opened.Clear();
            page.WaitForAssertion(() => Assert.False(FindOpenButton(page)?.HasAttribute("disabled") ?? true)); // 上次没有打开的，页面正在重新读取
            await page.InvokeAsync(() => FindOpenButton(page)!.Click());
            page.WaitForAssertion(() => Assert.True(_launcher.Opened.Count > 0 || Toasts.ShownSnackbars.Any()));
            return _launcher.Opened.Count > 0 ? null : Toasts.ShownSnackbars.First().Message;
        }
        for (var step = 1; ; step++)
        {
            File.Move(entry, away);
            var visits = 0;
            _storage.Touching = path => { if (path == entry && Interlocked.Increment(ref visits) == step) File.Move(its, entry); };
            var message = await OpenAsync();
            _storage.Touching = null;
            Assert.StartsWith("没有打开：", message);
            Assert.Empty(_launcher.Opened);
            if (message!.Contains("找不到入口文件")) // 核对完了都没有出现
            {
                Assert.True(step > 2);
                return;
            }
            Assert.StartsWith("没有打开：入口文件现在是“", await OpenAsync());
            File.Move(entry, its);
            File.Move(away, entry);
            Assert.Null(await OpenAsync());
            Assert.Equal([entry], _launcher.Opened);
        }
    }

    /// <summary>两个文件夹互换了名字，后台把记录也对了过来。不管等在哪一步，都不能打开原来那个位置上的，那里现在是另一部的程序。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkMovedWhileItIsBeingOpened_IsNotOpenedAtItsOldPlace(bool onTheWorkPage)
    {
        var (root, mine, other) = (Folder("库"), Folder("库", "月下旅馆"), Folder("库", "星海旅人"));
        var id = await AddGamesAsync(mine, other);

        // 第一次访问入口时停下，改完再继续。下一轮在第二次访问时停，直到打开了都没有再停下
        for (var stop = 1; ; stop++)
        {
            var place = stop % 2 == 1 ? mine : other;
            var page = await ShowAsync(id, onTheWorkPage, place);
            var (visits, reached, proceed) = (0, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new ManualResetEventSlim());
            _storage.Touching = path =>
            {
                if (path != Path.Combine(place, "game.exe") || Interlocked.Increment(ref visits) != stop) return;
                reached.SetResult();
                proceed.Wait();
            };
            Toasts.Clear();
            await page.InvokeAsync(() => FindOpenButton(page)!.Click());
            await Task.WhenAny(reached.Task, Task.Run(() => SpinWait.SpinUntil(() => _launcher.Opened.Count > 0, TimeSpan.FromSeconds(20))));
            if (_launcher.Opened.Count > 0)
            {
                Assert.Equal([Path.Combine(place, "game.exe")], _launcher.Opened);
                Assert.Contains("月下旅馆", await File.ReadAllTextAsync(_launcher.Opened[0])); // 打开的是自己的
                Assert.True(stop > 1);
                return;
            }
            foreach (var (from, to) in new[] { (mine, root + "-临时"), (other, mine), (root + "-临时", other) }) Directory.Move(from, to);
            await Services.GetRequiredService<ScopedOperation<UnnoticedRenames>>().RunAsync(s => s.FollowAsync(root, _ => false, default));
            proceed.Set();
            page.WaitForAssertion(() => Assert.Equal(["没有打开：它的位置或者入口刚刚变过，这里已经换成现在的。请核对之后再打开一次。"], Toasts.ShownSnackbars.Select(s => s.Message)));
            Assert.Empty(_launcher.Opened);
        }
    }
}
