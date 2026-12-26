using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Source;
using NineKgTools.Core.Services.Tasks;
using NineKgTools.Core.Services.Tasks.MonitorTasks;
using Serilog;

namespace NineKgTools.Core.Services.Files;

/// <summary>
/// 唯一修改监视文件夹列表的地方。总是先写进配置文件，再开始或停止监视。写不进去时抛出异常，列表和监视都保持原样。
/// </summary>
public sealed class WatchFolderService(ConfigStore store, MonitorService monitors, UnifiedTaskService tasks, IServiceScopeFactory scopes)
{
    /// <summary>列表里的文件夹，按配置里的顺序。取出来之后列表可能又变了。</summary>
    internal string[] Paths => [.. store.Current.Source.WatchFolders.Where(folder => !string.IsNullOrWhiteSpace(folder))];

    public bool Contains(string folder) => Paths.Any(path => IsSame(path, folder));

    // 逐字比较。只有大小写不一样的可能是旁边的另一个，加入的时候已经到磁盘上看过，是同一个的换成了列表里的写法
    private static bool IsSame(string a, string b) => SourceDiscovery.Normalize(a) == SourceDiscovery.Normalize(b);

    /// <summary>加入列表。接着用 <see cref="FilesService.IdentifyBatchMedia"/> 开始监视，并识别里面已有的。</summary>
    /// <returns>写进配置的路径。已经在列表里的就是列表里的那一项；里面有登记过的，照那种写法，见 <see cref="SourceService.UseKnownSpellingAsync"/>。</returns>
    /// <exception cref="MediaConflictException">有只有大小写不一样的，现在看不出是不是同一个。</exception>
    public async Task<string> AddAsync(string folder, CancellationToken ct = default)
    {
        while (true)
        {
            var (compared, path, isOutdated) = (Paths, folder, false);
            await using (var scope = scopes.CreateAsyncScope())
                try { path = await scope.ServiceProvider.GetRequiredService<SourceService>().UseKnownSpellingAsync(folder, isFolder: true, ct); }
                catch (IOException ex) { throw new MediaConflictException($"{ex.Message}。"); }
            await store.UpdateAsync(config =>
            {
                var current = config.Source.WatchFolders;
                if (Paths.FirstOrDefault(other => IsSame(other, path)) is { } listed)
                {
                    path = listed;
                    return null;
                }
                isOutdated = Paths.Except(compared).Any(); // 看的时候别的窗口又加了，可能和它只有大小写不一样，要重新看
                if (isOutdated) return null;
                config.Source.WatchFolders = [.. current, path]; // 后台可能正在读，不能改原来的列表
                return () => config.Source.WatchFolders = current;
            }, ct);
            if (!isOutdated) return path;
        }
    }

    /// <summary>移出列表并停止监视。已经入库的作品和磁盘上的文件都不动。</summary>
    public async Task RemoveAsync(string folder, CancellationToken ct = default)
    {
        await store.UpdateAsync(config =>
        {
            var current = config.Source.WatchFolders;
            var rest = current.Where(path => string.IsNullOrWhiteSpace(path) || !IsSame(path, folder)).ToList();
            if (rest.Count == current.Count) return null;
            config.Source.WatchFolders = rest;
            return () => config.Source.WatchFolders = current;
        }, ct);
        await monitors.StopAsync(folder);
        // 停下来之前可能又加了回来。加入的一方看到旧的还在监视，不会再启动，要由这里重新开始
        if (Contains(folder)) await StartAsync(folder, null, isNew: true);
    }

    /// <summary>让实际的监视和列表一致。配置整个恢复成默认之后调用。</summary>
    public async Task ApplyAsync()
    {
        await Task.WhenAll(monitors.GetStatuses().Where(status => !Contains(status.FolderPath)).Select(status => monitors.StopAsync(status.FolderPath)));
        foreach (var folder in Paths) await StartAsync(folder, null, isNew: false);
    }

    /// <summary>开始监视列表里的一个文件夹，等到已经在监听时返回。现在读不到的也登记，恢复后自动开始并补扫。</summary>
    internal async Task StartAsync(string folder, IdentificationOptions? options, bool isNew)
    {
        if (monitors.GetStatus(folder) is not null) return;
        try
        {
            options ??= store.Current.Identification.ToIdentificationOptions();
            await tasks.ExecuteTaskImmediatelyAsync(new FolderMonitorTask(scopes, folder, options) { IsWanted = () => Contains(folder), IsNew = isNew });
        }
        catch (Exception ex)
        {
            Log.Error(ex, "开始监视文件夹失败: {Folder}", folder);
        }
    }
}
