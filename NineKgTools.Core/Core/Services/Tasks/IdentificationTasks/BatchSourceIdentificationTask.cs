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

    /// <summary>
    /// 创建子任务列表 - 为每个文件创建独立的 SingleSourceIdentificationTask
    /// </summary>
    public async Task<List<IExecutableTask>> CreateChildTasksAsync(CancellationToken cancellationToken = default)
    {
        Log.Information("开始为文件夹 {FolderPath} 创建子任务", _folderPath);

        // 获取所有待识别的文件
        var files = await GetFilesToIdentifyAsync(cancellationToken);

        if (files.Count == 0)
        {
            Log.Warning("文件夹 {FolderPath} 中没有找到需要识别的文件", _folderPath);
            return new List<IExecutableTask>();
        }

        // 为每个文件创建独立的子任务
        using var scope = _serviceScopeFactory.CreateScope();
        var discovery = scope.ServiceProvider.GetRequiredService<SourceDiscovery>();
        var childTasks = new List<IExecutableTask>();
        foreach (var filePath in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var childTask = new SingleSourceIdentificationTask(
                _serviceScopeFactory,
                filePath,
                _options,
                Priority // 子任务继承父任务的优先级
            )
            {
                ParentTaskId = TaskId,
                IsDiscovery = true,
                SkipKnownUnmatched = SkipKnownUnmatched,
                DismissalsWhenQueued = discovery.CountDismissals(filePath)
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

    private async Task<List<string>> GetFilesToIdentifyAsync(CancellationToken cancellationToken)
    {
        using var scope = _serviceScopeFactory.CreateScope();
        var filesService = scope.ServiceProvider.GetRequiredService<FilesService>();
        // 排队期间网络盘可能断开了，扫描没有时限，先确认它有答复。
        if (await filesService.FindFolderObstacleAsync(_folderPath, cancellationToken) is { } obstacle)
        {
            await ScanLaterAsync();
            throw new IOException($"没有扫描：{obstacle}。");
        }
        try
        {
            return await Task.Run(() =>
            {
                var files = new List<string>();
                ScanDirectoryWithDepth(_folderPath, 0, filesService, files, cancellationToken);
                return files;
            }, cancellationToken).WaitAsync(cancellationToken); // 扫描中途存储断开时，取消任务就不再等
        }
        catch (IOException)
        {
            // 列到一半断开。文件夹还读得到的话是别的问题，重新扫描一样会失败，不能反复地补
            if (await filesService.FindFolderObstacleAsync(_folderPath, cancellationToken) != null) await ScanLaterAsync();
            throw;
        }

        // 漏掉的扫描由监控补上。本来要等扫描完成才开始的监控，现在就登记，恢复后自动开始
        async Task ScanLaterAsync()
        {
            filesService.ScanWhenReady(_folderPath, _options, SkipKnownUnmatched);
            if (_startMonitoringAfterCompletion) await StartMonitoringAsync();
        }
    }

    // 未能枚举的目录必须报告失败，不能当作一次成功的空扫描。
    private void ScanDirectoryWithDepth(string path, int depth, FilesService filesService,
        List<string> results, CancellationToken cancellationToken)
    {
        foreach (var file in Directory.EnumerateFiles(path))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (filesService.IsValidMediaSource(file)) results.Add(file);
        }

        foreach (var dir in Directory.EnumerateDirectories(path))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsWorkFolder(dir)) results.Add(dir);
            if (_maxDepth == -1 || depth < _maxDepth)
                ScanDirectoryWithDepth(dir, depth + 1, filesService, results, cancellationToken);
        }
    }

    // 只看参数，能不能读由提交前和扫描前的限时检查负责。
    public bool ValidateParameters() => !string.IsNullOrEmpty(_folderPath);

    /// <summary>
    /// 检查文件夹是否可能是媒体源
    /// </summary>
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
        try
        {
            var hasMediaFiles = Directory.GetFiles(dirPath, "*.*", SearchOption.TopDirectoryOnly)
                .Any(f => IsMediaFileExtension(Path.GetExtension(f)));
            return hasMediaFiles;
        }
        catch
        {
            return false;
        }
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
