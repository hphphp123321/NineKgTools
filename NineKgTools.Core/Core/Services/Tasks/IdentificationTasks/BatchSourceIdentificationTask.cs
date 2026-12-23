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
    private readonly bool _startMonitoringAfterCompletion;
    private readonly IdentificationOptions? _monitorOptions;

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
        TaskPriority priority = TaskPriority.Normal,
        bool startMonitoringAfterCompletion = true,
        IdentificationOptions? monitorOptions = null)
    {
        _serviceScopeFactory = serviceScopeFactory;
        _folderPath = folderPath;
        _options = options;
        _maxDepth = maxDepth;
        _extensions = extensions;
        _startMonitoringAfterCompletion = startMonitoringAfterCompletion;
        _monitorOptions = monitorOptions;
        Priority = priority;
        TaskId = Guid.NewGuid().ToString();
        TaskName = $"批量识别: {Path.GetFileName(folderPath)}";
    }

    #region IParentTask 接口实现

    /// <param name="IsUnchecked">里面现在读不到，还不知道是不是作品。</param>
    private sealed record Found(string Path, bool IsUnchecked = false);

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
        var found = await FindSourcesAsync(filesService, scope.ServiceProvider.GetRequiredService<StorageProbe>(), cancellationToken);

        if (found.Count == 0)
        {
            Log.Warning("文件夹 {FolderPath} 中没有找到需要识别的文件", _folderPath);
            // 存储没有接上时，挂载点往往还在，只是里面空了。等它真的接上之后再扫描一遍。
            filesService.ScanWhenReady(_folderPath, _options, SkipKnownUnmatched, afterRecovery: true);
            return new List<IExecutableTask>();
        }

        // 为每个文件创建独立的子任务
        var childTasks = new List<IExecutableTask>();
        foreach (var (path, isUnchecked) in found.Where(f => !discovery.IsDismissedSince(f.Path, requestedAt)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var childTask = new SingleSourceIdentificationTask(
                _serviceScopeFactory,
                path,
                _options,
                Priority // 子任务继承父任务的优先级
            )
            {
                ParentTaskId = TaskId,
                IsDiscovery = true,
                IsUnchecked = isUnchecked,
                SkipKnownUnmatched = SkipKnownUnmatched,
                RequestedAt = requestedAt
            };

            childTasks.Add(childTask);
        }

        Log.Information("为文件夹 {FolderPath} 创建了 {Count} 个子任务", _folderPath, childTasks.Count);

        return childTasks;
    }

    /// <summary>
    /// 部分文件识别失败仍可以启动监控，取消批次或子任务时跳过。
    /// </summary>
    public async Task OnAllChildTasksCompletedAsync(List<TaskResult> childResults)
    {
        if (_startMonitoringAfterCompletion && !childResults.Any(r => r.Cancelled)) await StartMonitoringAsync();
    }

    private async Task StartMonitoringAsync()
    {
        try
        {
            using var scope = _serviceScopeFactory.CreateScope();
            var monitorService = scope.ServiceProvider.GetRequiredService<MonitorService>();
            var taskService = scope.ServiceProvider.GetRequiredService<UnifiedTaskService>();

            // 检查是否已在监控
            if (monitorService.GetStatus(_folderPath) is null)
            {
                // 创建FolderMonitorTask
                var monitorTask = new MonitorTasks.FolderMonitorTask(
                    _serviceScopeFactory,
                    _folderPath,
                    _monitorOptions ?? _options,
                    TaskPriority.Low,
                    reconcileOnStart: true
                );

                await taskService.SubmitTaskAsync(monitorTask);
                Log.Information("已提交文件夹监控任务: {Path}", _folderPath);
            }
            else
            {
                Log.Information("文件夹已在监控中，跳过创建新监控任务: {Path}", _folderPath);
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "启动文件夹监控任务失败: {Path}", _folderPath);
        }
    }

    #endregion

    #region 辅助方法

    private async Task<List<Found>> FindSourcesAsync(FilesService filesService, StorageProbe storage, CancellationToken cancellationToken)
    {
        // 排队期间网络盘可能断开了
        if (await filesService.FindFolderObstacleAsync(_folderPath, cancellationToken) is { } obstacle)
        {
            await ScanLaterAsync();
            throw new IOException($"没有扫描：{obstacle}。");
        }
        var found = new List<Found>();
        try
        {
            await ScanDirectoryAsync(_folderPath, 0, filesService, storage, found, cancellationToken);
        }
        catch (IOException)
        {
            // 列到一半断开。文件夹还读得到的话是别的问题，重新扫描一样会失败，不能反复地补
            if (await filesService.FindFolderObstacleAsync(_folderPath, cancellationToken) != null) await ScanLaterAsync();
            throw;
        }
        // 上次没识别成的，扫描的规则不收（例如用户单独加进来的、媒体文件都在下一层的专辑），也一起再试
        var known = found.Select(f => f.Path).ToHashSet(SourceDiscovery.PathComparer);
        found.AddRange((await filesService.FindFailedAsync(_folderPath, known, cancellationToken)).Select(path => new Found(path)));
        return found;

        // 漏掉的扫描由监控补上。本来要等扫描完成才开始的监控，现在就登记，恢复后自动开始
        async Task ScanLaterAsync()
        {
            filesService.ScanWhenReady(_folderPath, _options, SkipKnownUnmatched);
            if (_startMonitoringAfterCompletion) await StartMonitoringAsync();
        }
    }

    // 未能枚举的目录必须报告失败，不能当作一次成功的空扫描。
    private async Task ScanDirectoryAsync(string path, int depth, FilesService filesService, StorageProbe storage, List<Found> results, CancellationToken cancellationToken)
    {
        var (answered, entries) = await storage.ListAsync(path, () => (Files: Directory.EnumerateFiles(path).Where(filesService.IsValidMediaSource).ToArray(),
            Folders: Directory.GetDirectories(path)), cancellationToken);
        if (!answered) throw new IOException($"没有扫描：{StorageProbe.NoAnswer}。");
        results.AddRange(entries.Files.Select(file => new Found(file)));

        // 里面可能单独挂载着别的存储，每个文件夹分开限时查看。没有答复的那个留到最后单独重试，不能拖住其余的。
        var folders = new Found?[entries.Folders.Length];
        await Parallel.ForEachAsync(Enumerable.Range(0, folders.Length), new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken },
            async (i, ct) => folders[i] = await CheckFolderAsync(entries.Folders[i], storage, ct));
        foreach (var folder in folders)
            if (folder != null) results.Add(folder);

        if (_maxDepth != -1 && depth >= _maxDepth) return;
        foreach (var folder in entries.Folders.Where((_, i) => folders[i] is not { IsUnchecked: true }))
            await ScanDirectoryAsync(folder, depth + 1, filesService, storage, results, cancellationToken);
    }

    /// <returns>不是作品时为空。</returns>
    private static async Task<Found?> CheckFolderAsync(string path, StorageProbe storage, CancellationToken ct)
    {
        try
        {
            var (answered, isWork) = await storage.ReadAsync(path, () => IsWorkFolder(path), ct, patient: true);
            if (answered) return isWork ? new Found(path) : null;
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

        // 检查是否包含典型的媒体标识符（如RJ号等）
        if (dirName.Contains("RJ", StringComparison.OrdinalIgnoreCase) ||
            dirName.Contains("VJ", StringComparison.OrdinalIgnoreCase) ||
            dirName.Contains("BJ", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // 检查文件夹内是否包含媒体文件
        return Directory.EnumerateFiles(dirPath).Any(f => IsMediaFileExtension(Path.GetExtension(f)));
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
