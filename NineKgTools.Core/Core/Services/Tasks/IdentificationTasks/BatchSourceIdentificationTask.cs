using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Tasks;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Source;
using NineKgTools.Core.Services.Tasks.Interfaces;
using Serilog;

namespace NineKgTools.Core.Services.Tasks.IdentificationTasks;

/// <summary>
/// 批量媒体源识别任务 - 使用并发子任务处理
/// 将每个文件作为独立的 SingleSourceIdentificationTask 子任务并行处理
/// </summary>
public class BatchSourceIdentificationTask : IParentTask
{
    private readonly IServiceScopeFactory _serviceScopeFactory;
    private readonly string _folderPath;
    private readonly IdentificationOptions? _options;
    private readonly int _maxDepth;
    private readonly string[]? _extensions;

    public string TaskId { get; }
    public string TaskName { get; }
    public TaskType TaskType => TaskType.BatchSourceIdentification;
    public string? Description => $"批量识别文件夹: {Path.GetFileName(_folderPath)}";
    public TaskPriority Priority { get; set; }

    public string? ParentTaskId { get; set; }

    /// <summary>例行扫描时为 true：此前没有匹配结果的来源不再联网重查。</summary>
    internal bool SkipKnownUnmatched { get; init; }

    /// <summary>
    /// 用户要求扫描的时刻，见 <see cref="SourceDiscovery.Now"/>。没有指定时是开始执行的时刻。排队和列出文件夹都可能要等很久，用户这期间移除、丢弃的不能又被扫描加回来。
    /// </summary>
    internal long? RequestedAt { get; init; }

    public BatchSourceIdentificationTask(
        IServiceScopeFactory serviceScopeFactory,
        string folderPath,
        IdentificationOptions? options = null,
        int maxDepth = -1,
        string[]? extensions = null,
        TaskPriority priority = TaskPriority.Normal)
    {
        _serviceScopeFactory = serviceScopeFactory;
        _folderPath = folderPath;
        _options = options;
        _maxDepth = maxDepth;
        _extensions = extensions;
        Priority = priority;
        TaskId = Guid.NewGuid().ToString();
        TaskName = $"批量识别: {Path.GetFileName(folderPath)}";
    }

    #region IParentTask 接口实现

    /// <param name="IsUnchecked">里面现在读不到，还不知道是不是作品。</param>
    /// <param name="IsBeingWritten">多半正在往里写，见 <see cref="IsBeingWritten"/>。</param>
    private sealed record Found(string Path, bool IsUnchecked = false, bool IsBeingWritten = false)
    {
        /// <summary>扫描到它的时候旁边有些什么，见 <see cref="Trail.Beside"/>。</summary>
        public Names? Beside { get; init; }
    }

    /// <summary>
    /// 创建子任务列表 - 为每个文件创建独立的 SingleSourceIdentificationTask
    /// </summary>
    public async Task<List<IExecutableTask>> CreateChildTasksAsync(CancellationToken cancellationToken = default)
    {
        Log.Information("开始为文件夹 {FolderPath} 创建子任务", _folderPath);

        using var scope = _serviceScopeFactory.CreateScope();
        var discovery = scope.ServiceProvider.GetRequiredService<SourceDiscovery>();
        var requestedAt = RequestedAt ?? discovery.Now;
        var filesService = scope.ServiceProvider.GetRequiredService<FilesService>();
        var monitor = scope.ServiceProvider.GetRequiredService<MonitorService>();
        await monitor.AlignAsync(_folderPath, again: !SkipKnownUnmatched, cancellationToken);
        var (others, watched) = (new List<string>(), monitor.FindWatched(_folderPath));
        var found = await FindSourcesAsync(filesService, monitor, scope.ServiceProvider.GetRequiredService<StorageProbe>(), watched, others, cancellationToken);
        await monitor.CheckScannedAsync(_folderPath, watched, found.Where(f => !f.IsUnchecked).Select(f => f.Path), others, requestedAt, cancellationToken,
            found.Where(f => f.IsBeingWritten).Select(f => f.Path));
        var sources = scope.ServiceProvider.GetRequiredService<SourceService>();
        var renamed = await sources.FindBeingRenamedAsync(found.Select(f => f.Path), cancellationToken);
        found.RemoveAll(f => renamed.Contains(f.Path)); // 改名的那一个有了结论之后，自己会接着识别，里面的等下次扫描

        if (found.Count == 0)
        {
            Log.Warning("文件夹 {FolderPath} 中没有找到需要识别的文件", _folderPath);
            // 存储没有接上时，挂载点往往还在，只是里面空了。等它真的接上之后再扫描一遍。
            filesService.ScanWhenReady(_folderPath, _options, SkipKnownUnmatched, afterRecovery: true);
            return new List<IExecutableTask>();
        }

        // 为每个文件创建独立的子任务
        var childTasks = new List<IExecutableTask>();
        foreach (var it in found)
        {
            var path = it.Path;
            cancellationToken.ThrowIfCancellationRequested();
            if (await sources.IsDismissedSinceAsync(path, requestedAt, cancellationToken)) continue;
            var childTask = new SingleSourceIdentificationTask(
                _serviceScopeFactory,
                path,
                _options,
                Priority // 子任务继承父任务的优先级
            )
            {
                ParentTaskId = TaskId,
                IsDiscovery = true,
                IsUnchecked = it.IsUnchecked,
                SkipKnownUnmatched = SkipKnownUnmatched,
                RequestedAt = requestedAt,
                Trail = it.Beside == null ? null : new(path, it.Beside, requestedAt)
            };

            childTasks.Add(childTask);
        }

        Log.Information("为文件夹 {FolderPath} 创建了 {Count} 个子任务", _folderPath, childTasks.Count);

        return childTasks;
    }

    public Task OnAllChildTasksCompletedAsync(List<TaskResult> childResults) => Task.CompletedTask;

    #endregion

    #region 辅助方法

    /// <param name="others">收下不像作品的文件夹，见 <see cref="IsWorkFolder"/>。</param>
    private async Task<List<Found>> FindSourcesAsync(FilesService filesService, MonitorService monitor, StorageProbe storage, WatchedFolder? watched, List<string> others, CancellationToken cancellationToken)
    {
        // 排队期间网络盘可能断开了
        if (await filesService.FindFolderObstacleAsync(_folderPath, cancellationToken) is { } obstacle)
        {
            ScanLater();
            throw new IOException($"没有扫描：{obstacle}。");
        }
        var found = new List<Found>();
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await ScanDirectoryAsync(_folderPath, 0, filesService, storage, watched, found, others, cancellationToken);
                break;
            }
            catch (IOException ex)
            {
                // 列到一半断开的，漏掉的扫描由监控补上。文件夹还读得到的话可能只是偶然出错，再列一次，总是这样就报告失败
                if (await filesService.FindFolderObstacleAsync(_folderPath, cancellationToken) != null) ScanLater();
                else if (attempt < 3)
                {
                    Log.Warning(ex, "没能列出文件夹里的内容，再试一次: {FolderPath}", _folderPath);
                    found.Clear();
                    others.Clear();
                    await Task.Delay(TimeSpan.FromSeconds(attempt), cancellationToken);
                    continue;
                }
                throw;
            }
        }
        // 上次没识别成的，扫描的规则不收（例如用户单独加进来的、媒体文件都在下一层的专辑），也一起再试
        var known = found.Select(f => f.Path).ToHashSet(SourceDiscovery.PathComparer);
        var (failed, unseen) = await filesService.FindFailedAsync(_folderPath, source => !known.Contains(source.FullPath), cancellationToken);
        found.AddRange(failed.Select(source => new Found(source.FullPath)));
        others.RemoveAll(path => failed.Any(source => source.FullPath == path));
        if (found.Count > 0) monitor.RetryWhenSeen(_folderPath, unseen.Select(source => source.Id)); // 什么都没有找到的，恢复之后会从头扫描
        return found;

        void ScanLater() => filesService.ScanWhenReady(_folderPath, _options, SkipKnownUnmatched);
    }

    // 未能枚举的目录必须报告失败，不能当作一次成功的空扫描。
    private async Task ScanDirectoryAsync(string path, int depth, FilesService filesService, StorageProbe storage, WatchedFolder? watched, List<Found> results, List<string> others, CancellationToken cancellationToken)
    {
        var (answered, entries) = await storage.ListAsync(path, () =>
        {
            var all = storage.ListEntries(path).ToArray();
            var files = all.OfType<FileInfo>().Select(file => Path.Combine(path, file.Name)).Where(filesService.IsValidMediaSource);
            return (Files: files.Select(file => new Found(file, IsBeingWritten: IsBeingWritten(file, isFolder: false, filesService, storage, watched))).ToArray(),
                Folders: all.OfType<DirectoryInfo>().Select(folder => Path.Combine(path, folder.Name)).ToArray(), Names: StorageProbe.ReadNames(all));
        }, cancellationToken);
        if (!answered) throw new IOException($"没有扫描：{StorageProbe.NoAnswer}。");
        results.AddRange(entries.Files.Select(file => file with { Beside = entries.Names }));

        // 里面可能单独挂载着别的存储，每个文件夹分开限时查看。没有答复的那个留到最后单独重试，不能拖住其余的。
        var folders = new Found?[entries.Folders.Length];
        await Parallel.ForEachAsync(Enumerable.Range(0, folders.Length), new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken },
            async (i, ct) => folders[i] = await CheckFolderAsync(entries.Folders[i], filesService, storage, watched, ct));
        results.AddRange(folders.OfType<Found>().Select(folder => folder with { Beside = entries.Names }));
        if (depth == 0) others.AddRange(entries.Folders.Where((_, i) => folders[i] == null));

        if (_maxDepth != -1 && depth >= _maxDepth) return;
        foreach (var folder in entries.Folders.Where((_, i) => folders[i] is not { IsUnchecked: true }))
            await ScanDirectoryAsync(folder, depth + 1, filesService, storage, watched, results, others, cancellationToken);
    }

    /// <returns>不是作品时为空。</returns>
    private static async Task<Found?> CheckFolderAsync(string path, FilesService filesService, StorageProbe storage, WatchedFolder? watched, CancellationToken ct)
    {
        try
        {
            var (answered, found) = await storage.ReadAsync(path, () => IsWorkFolder(path) ? new Found(path, IsBeingWritten: IsBeingWritten(path, isFolder: true, filesService, storage, watched)) : null, ct, patient: true);
            if (answered) return found;
        }
        catch (UnauthorizedAccessException)
        {
            // 系统自己用的文件夹（lost+found、System Volume Information）本来就读不了，不用每次都报错
            Log.Information("没有权限读取文件夹，扫描时跳过: {Path}", path);
            return null;
        }
        catch (IOException ex)
        {
            Log.Debug(ex, "扫描时读不到文件夹: {Path}", path);
        }
        Log.Warning("扫描时读不到文件夹，单独重试: {Path}", path);
        return new Found(path, IsUnchecked: true);
    }

    /// <summary>
    /// 开始监视时就在那里的，刚刚还变过，多半正在往里写。文件夹还要看第一层里的每一个：接着往已有的文件里写，文件夹自己的修改时间不会变。更里面的不看，一部游戏里可能有几万个文件。
    /// 一个月没有放进去过东西的不看里面。每次启动都把每一首的时间看一遍的话，作品多、放在网络盘上时要多等几分钟，这样的里面也很少还在写。
    /// 没有在监视的、后来才放进来的不用看，前者没有谁会接着看，后者监视本来就等它写完。
    /// </summary>
    private static bool IsBeingWritten(string path, bool isFolder, FilesService filesService, StorageProbe storage, WatchedFolder? watched)
    {
        if (watched?.IsOriginal(path) != true) return false;
        if (storage.IsRecent(path)) return true;
        if (!isFolder || !storage.IsRecent(path, TimeSpan.FromDays(30))) return false;
        try { return StorageProbe.Reporting(Directory.EnumerateFileSystemEntries(path)).Any(entry => !filesService.IsIgnoredInside(path, entry) && storage.IsRecent(entry)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    // 只看参数，能不能读由提交前和扫描前的限时检查负责。
    public bool ValidateParameters() => !string.IsNullOrEmpty(_folderPath);

    /// <summary>
    /// 检查文件夹是否可能是媒体源。要访问磁盘，通过 <see cref="StorageProbe"/> 调用。
    /// </summary>
    /// <exception cref="IOException">里面现在读不到，不能当成没有媒体文件。</exception>
    /// <exception cref="UnauthorizedAccessException">没有权限读取。</exception>
    internal static bool IsWorkFolder(string dirPath)
    {
        var dirName = Path.GetFileName(dirPath);
        if (FilesService.IsReserved(dirPath)) return false;

        // 检查是否包含典型的媒体标识符（如RJ号等）
        if (dirName.Contains("RJ", StringComparison.OrdinalIgnoreCase) ||
            dirName.Contains("VJ", StringComparison.OrdinalIgnoreCase) ||
            dirName.Contains("BJ", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // 检查文件夹内是否包含媒体文件
        return StorageProbe.Reporting(Directory.EnumerateFiles(dirPath)).Any(f => IsMediaFileExtension(Path.GetExtension(f)));
    }

    /// <summary>
    /// 检查是否为媒体文件扩展名
    /// </summary>
    private static bool IsMediaFileExtension(string extension)
    {
        return TopCategoryExtensions.Extensions
            .Where(kvp => kvp.Key != TopCategory.Unknown)
            .SelectMany(kvp => kvp.Value)
            .Any(ext => ext.Equals(extension, StringComparison.OrdinalIgnoreCase));
    }

    #endregion
}
