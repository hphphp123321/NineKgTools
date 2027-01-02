using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Files;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>增删监视文件夹：配置文件、内存里的列表和实际的监视始终一致。</summary>
public sealed class WatchFolderTests : LibraryFixture
{
    private ConfigStore Store => Root.GetRequiredService<ConfigStore>();
    private WatchFolderService Watch => Root.GetRequiredService<WatchFolderService>();
    private MonitorService Monitor => Root.GetRequiredService<MonitorService>();
    private Task<string> SaveAsync() => File.ReadAllTextAsync(Store.ConfigPath);

    /// <summary>从没有监视任何文件夹、配置文件可写的状态开始。</summary>
    private async Task<string> ReadyAsync()
    {
        Store.Current.Source.WatchFolders = [];
        Directory.CreateDirectory(Path.GetDirectoryName(Store.ConfigPath)!);
        await Store.SaveAsync();
        return await SaveAsync();
    }

    // 两个界面都是这两步
    private async Task AddAsync(string folder)
    {
        folder = await Watch.AddAsync(folder);
        await Root.GetRequiredService<ScopedOperation<FilesService>>().RunAsync(s => s.IdentifyBatchMedia(folder));
    }

    [Fact]
    public async Task Adding_SavesAndWatchesOnce_RemovingUndoesBoth()
    {
        var before = await ReadyAsync();
        await AddAsync(Folder + Path.DirectorySeparatorChar);
        Assert.Contains(Folder, await SaveAsync());
        var task = Assert.Single(Monitor.GetStatuses()).TaskId;

        // 换一种写法再加一次，仍然只有一条
        await AddAsync(Path.GetRelativePath(".", Folder));
        Assert.Equal([Folder], Store.Current.Source.WatchFolders);
        Assert.Equal(task, Assert.Single(Monitor.GetStatuses()).TaskId);

        await Watch.RemoveAsync(Folder);
        Assert.Empty(Monitor.GetStatuses());
        Assert.Empty(Store.Current.Source.WatchFolders);
        Assert.Equal(before, await SaveAsync());
    }

    [Fact]
    public async Task ChangeThatCannotBeWritten_LeavesTheListAndTheWatchingAsTheyWere()
    {
        await ReadyAsync();
        var other = Directory.CreateDirectory(Path.Combine(Folder, "另一个")).FullName;
        await AddAsync(Folder);
        var saved = await SaveAsync();

        File.SetAttributes(Store.ConfigPath, FileAttributes.ReadOnly);
        await Assert.ThrowsAnyAsync<Exception>(() => Watch.AddAsync(other));
        await Assert.ThrowsAnyAsync<Exception>(() => Watch.RemoveAsync(Folder));
        Assert.Equal([Folder], Store.Current.Source.WatchFolders);
        Assert.Equal(Folder, Assert.Single(Monitor.GetStatuses()).FolderPath);

        // 修好权限后，别处的保存不会带上刚才没存成功的改动，重试即可
        File.SetAttributes(Store.ConfigPath, FileAttributes.Normal);
        await Store.SaveAsync();
        Assert.Equal(saved, await SaveAsync());
        await AddAsync(other);
        await Watch.RemoveAsync(Folder);
        Assert.Equal([other], Store.Current.Source.WatchFolders);
        Assert.Equal(other, Assert.Single(Monitor.GetStatuses()).FolderPath);
    }

    [Fact]
    public async Task AddingAndRemovingAtTheSameTime_NeverWatchesAFolderOutsideTheList()
    {
        await ReadyAsync();
        for (var i = 0; i < 50; i++)
        {
            await Task.WhenAll(Task.Run(() => AddAsync(Folder)), Task.Run(() => Watch.RemoveAsync(Folder)));
            Assert.Equal(Watch.Contains(Folder), Monitor.GetStatus(Folder) != null);
        }
    }

    [Fact]
    public async Task ResettingTheConfig_WatchesWhatIsListedNow()
    {
        await ReadyAsync();
        await AddAsync(Folder);
        await Store.ResetAsync();
        await Watch.ApplyAsync();
        Assert.False(Watch.Contains(Folder));
        Assert.Equal(Store.Current.Source.WatchFolders.Select(Path.GetFullPath), Monitor.GetStatuses().Select(s => s.FolderPath));
    }
}
