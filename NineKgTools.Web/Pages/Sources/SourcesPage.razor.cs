using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;
using NineKgTools.Components.Common;
using NineKgTools.Components.FileExplorer;
using NineKgTools.Components.Medias;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Media.QueryParameters;
using NineKgTools.Core.Services.Source;
using NineKgTools.Utils;
using Serilog;

namespace NineKgTools.Pages.Sources;

/// <summary>
/// 文件排序字段
/// </summary>
public enum FileSortField
{
    Name,       // 名称
    Date,       // 修改日期
    Type        // 类型（扩展名）
}

public partial class SourcesPage : ComponentBase
{
    [Inject] private ManualAddMediaHelper ManualAdd { get; set; } = null!;
    [Inject] private IdentificationDialogService IdentificationDialogs { get; set; } = null!;
    [Inject] private ConfigStore SettingsStore { get; set; } = null!;
    private Config Config => SettingsStore.Current;
    [Inject] private ISnackbar Snackbar { get; set; }
    [Inject] private ScopedOperation<FilesService> FilesService { get; set; }
    [Inject] private WatchFolderService WatchFolders { get; set; } = null!;
    [Inject] private ScopedOperation<MediaService> MediaService { get; set; }
    [Inject] private ScopedOperation<SourceService> SourceService { get; set; }
    [Inject] private IDialogService DialogService { get; set; }
    [Inject] private NavigationManager NavigationManager { get; set; } = null!;
    [Inject] private IJSRuntime JS { get; set; } = null!;
    [Inject] private StorageProbe Storage { get; set; } = null!;

    /// <summary>空库引导的“导入文件夹”会带上这个参数，进来就打开选择框。</summary>
    [SupplyParameterFromQuery(Name = "add")] private bool AddOnOpen { get; set; }

    // 直接看当前的设置，不留副本：别的窗口可能也在增删，用旧的副本保存会把它们改的盖掉
    private List<string> Watched => Config.Source.WatchFolders;

    // 文件浏览相关
    private DirectoryInfo? _currentPathInfo;
    private List<DirectoryInfo> _directories = new();
    private List<FileInfo> _files = new();
    private List<BreadcrumbItem> _breadcrumbs = new();
    private IReadOnlyList<Drive> _drives = [];
    private bool _isReading;
    private int _readId; // 每次读取加一，用来认出已经过期的结果

    /// <param name="Space">已用和总容量。查询它要访问磁盘，读好之后才显示，渲染时不能再去读。</param>
    private sealed record Drive(string Name, string Root, string Space);

    // 当前目录中已识别（数据库存在 MediaSource 记录）的路径 → MediaSource.Id 映射
    // RefreshCurrentDirectory 末尾 fire-and-forget 异步加载，加载完后通过 InvokeAsync(StateHasChanged) 重渲。
    // 仅用于"查看详情"按钮的条件渲染：有映射则显示按钮直跳 SourceDetailPage，无映射则不显示。
    private Dictionary<string, int> _identifiedSourceIds = new();

    // 排序相关
    private FileSortField _sortField = FileSortField.Name;
    private bool _sortAscending = true;

    // 最近识别的媒体列表
    private List<MediaBase> _recentIdentifiedMedia = new();

    // 目录读取错误信息（内联显示在文件列表区域）
    private string? _directoryError;

    // 加载状态
    private bool _isLoadingRecent = true;

    protected override void OnInitialized()
    {
        LoadRecentIdentifiedMedia();
        _ = OpenStartFolderAsync(); // 页面先显示出来，不等磁盘
    }

    private async Task OpenStartFolderAsync()
    {
        // 和媒体库无关的网络盘断开时也可能一直没有答复，逐个限时查询
        var drives = LoadDrivesAsync();
        // 优先从用户主目录开始，没有就从第一个磁盘开始。主目录也可能在网络盘上，取路径时不能去看它在不在
        var start = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify);
        if (start.Length == 0 || !(await Storage.ReadAsync(start, () => Directory.Exists(start))).Value)
        {
            await drives;
            start = _drives.FirstOrDefault()?.Root ?? Environment.GetFolderPath(Environment.SpecialFolder.Desktop, Environment.SpecialFolderOption.DoNotVerify);
        }
        await NavigateToPath(start);
        await drives;
    }

    private async Task LoadDrivesAsync()
    {
        try
        {
            var drives = await Task.WhenAll(DriveInfo.GetDrives().Select(async drive => (await Storage.ReadAsync(drive.Name, () => Describe(drive))).Value));
            _drives = drives.OfType<Drive>().ToList();
            StateHasChanged();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "获取驱动器列表失败");
        }
    }

    private static Drive? Describe(DriveInfo drive)
    {
        try
        {
            return !drive.IsReady ? null : new Drive(drive.Name, drive.RootDirectory.FullName,
                $"{FormatDriveSize(drive.TotalSize - drive.TotalFreeSpace)}/{FormatDriveSize(drive.TotalSize)}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender || !AddOnOpen) return;
        // 先把参数从地址里去掉，刷新页面时不会再弹一次。这里不能用 NavigateTo，它会连带关掉刚打开的对话框。
        await JS.InvokeVoidAsync("replaceUrl", "/sources");
        await OnAddFolder();
        StateHasChanged();
    }

    // 加载最近识别的媒体
    private void LoadRecentIdentifiedMedia()
    {
        _isLoadingRecent = true;
        try
        {
            var parameters = new MediaQueryParameters
            {
                PageNumber = 1,
                PageSize = 5,
                SortOption = MediaSortOption.StoreDateDesc
            };

            var mediaList = MediaService.Run(service => service.GetPagedMediaList(parameters));
            _recentIdentifiedMedia = mediaList.ToList();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "加载最近识别的媒体失败");
            Snackbar.Add("加载最近识别的媒体失败", Severity.Error);
        }
        finally
        {
            _isLoadingRecent = false;
        }
    }

    /// <summary>
    /// 手动添加媒体 —— 跳过识别流程，为指定路径创建空 MediaBase 并直接入库。
    /// 若路径已有关联媒体则导航到现有详情；若对应 MediaSource 已存在于数据库（但未入库）则复用该源。
    /// 场景：识别源搜不到该作品（个人录制、冷门资源、还未扫描入库的源）。
    /// </summary>
    private Task HandleManualAddFromPathAsync(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return Task.CompletedTask;
        return ManualAdd.OpenByPathAsync(path);
    }

    // 尝试识别媒体（立即返回结果，并且默认不添加到数据库）
    private async Task HandleIdentifyMedia(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path) && await IdentificationDialogs.IdentifyAsync(path))
            LoadRecentIdentifiedMedia();
    }

    // 加入识别队列（提交任务后立即返回）
    private async Task HandleAddToIdentificationQueue(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;

        var identificationOptions = await IdentificationDialogs.ChooseOptionsAsync(path);
        if (identificationOptions == null) return;

        try
        {
            var taskId = await FilesService.RunAsync(service => service.IdentifySingleMedia(path, identificationOptions));
            var fileName = Path.GetFileName(path);
            Snackbar.Add($"已将 {fileName} 加入识别队列，任务ID: {taskId}", Severity.Success);
            Log.Information("媒体识别任务已提交: {Path}, TaskId: {TaskId}", path, taskId);
        }
        catch (MediaConflictException ex)
        {
            Snackbar.Add(ex.Message, Severity.Warning);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "提交识别任务失败: {Path}", path);
            Snackbar.Add($"提交任务失败: {ex.Message}", Severity.Error);
        }
    }

    private async Task _deleteSourceFolder(string folder)
    {
        try
        {
            await WatchFolders.RemoveAsync(folder);
            Snackbar.Add("删除成功", Severity.Success);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "移除监控文件夹失败: {Folder}", folder);
            Snackbar.Add($"没有删除，仍然在监控：{ConfigStore.NotSaved}。", Severity.Error);
        }
    }

    private async Task _addSourceFolder(string folder)
    {
        // 网络盘可能刚断开，页面上列出的文件夹也可能已经删除。先确认能读，再改监控列表
        var (answered, reason) = folder.Length == 0 ? (true, "没有选择文件夹。")
            : await Storage.ReadAsync(folder, () => FileExplorer.CheckFolder(folder), patient: true);
        if (!answered) reason = StorageProbe.NoAnswer + "。";
        if (reason != null)
        {
            Snackbar.Add($"没有添加监控：{reason}", Severity.Error);
            return;
        }

        if (WatchFolders.Contains(folder))
        {
            Snackbar.Add("目录已存在", Severity.Warning);
            return;
        }

        try
        {
            var before = Config.Source.WatchFolders; // 每次加入都换成新的列表
            folder = await WatchFolders.AddAsync(folder);
            if (before.Contains(folder)) // 只是大小写的写法不一样，换成了列表里的
            {
                Snackbar.Add("目录已存在", Severity.Warning);
                return;
            }
        }
        catch (MediaConflictException ex)
        {
            Snackbar.Add($"没有添加监控：{ex.Message}", Severity.Error);
            return;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "保存监控文件夹失败: {Folder}", folder);
            Snackbar.Add($"没有添加监控：{ConfigStore.NotSaved}。", Severity.Error);
            return;
        }

        try
        {
            await FilesService.RunAsync(service => service.IdentifyBatchMedia(folder));
            var name = Path.GetFileName(folder); // 盘符和根目录没有名称，直接显示路径
            Snackbar.Add($"已添加“{(name.Length > 0 ? name : folder)}”，正在识别里面的作品", Severity.Success, options =>
            {
                options.Action = "查看进度";
                options.OnClick = _ =>
                {
                    NavigationManager.NavigateTo("/tasks");
                    return Task.CompletedTask;
                };
            });
        }
        catch (MediaConflictException ex)
        {
            Snackbar.Add($"目录已添加，但{ex.Message}", Severity.Warning);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "批量识别任务提交失败: {Folder}", folder);
            Snackbar.Add($"目录已添加，但批量识别任务提交失败: {ex.Message}", Severity.Warning);
        }
    }

    private async Task _saveConfig()
    {
        Log.Debug("保存媒体源配置项");
        try
        {
            await SettingsStore.SaveAsync();
            Snackbar.Add("保存媒体源成功", Severity.Success);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "保存媒体源配置项失败");
            Snackbar.Add($"没有保存：{ConfigStore.NotSaved}。", Severity.Error);
        }
    }

    // 导航到指定路径
    private Task NavigateToPath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return Task.CompletedTask;
        _currentPathInfo = new DirectoryInfo(path);
        UpdateBreadcrumbs();
        return RefreshCurrentDirectory();
    }

    // 导航到父级目录
    private Task NavigateToParent() => NavigateToPath(_currentPathInfo?.Parent?.FullName);

    // 读取当前目录。断开的网络盘可能一直没有答复，所以有时限，期间还可以去别的目录
    private async Task RefreshCurrentDirectory()
    {
        if (_currentPathInfo is not { } folder) return;
        var id = ++_readId;
        (_isReading, _directoryError) = (true, null);
        StateHasChanged();
        try
        {
            var (answered, found) = await Storage.ListAsync(folder.FullName, () => ReadDirectory(folder));
            if (id != _readId) return; // 读完之前又去了别的目录
            (_directories, _files, _directoryError) = answered ? found : ([], [], StorageProbe.NoAnswer + "。");
        }
        catch (Exception ex)
        {
            if (id != _readId) return;
            Log.Error(ex, "读取目录失败: {Path}", folder.FullName);
            (_directories, _files, _directoryError) = ([], [], $"读取目录失败: {ex.Message}");
        }
        _isReading = false;

        // 部分成功：有数据但也有权限问题 — 只在 Snackbar 提示，不阻塞列表
        if (_directoryError != null && (_directories.Count > 0 || _files.Count > 0))
        {
            Snackbar.Add(_directoryError, Severity.Warning);
            _directoryError = null; // 清除内联错误，因为有部分数据可显示
        }

        // 切换/刷新目录时清空旧缓存，避免上一目录的按钮在新目录里错误显示
        _identifiedSourceIds = new Dictionary<string, int>();
        StateHasChanged();
        await LoadIdentifiedSourceIdsAsync();
    }

    private (List<DirectoryInfo> Directories, List<FileInfo> Files, string? Error) ReadDirectory(DirectoryInfo folder)
    {
        folder.Refresh();
        if (!folder.Exists) return ([], [], "目录不存在或已被删除");
        List<DirectoryInfo> directories = [];
        List<FileInfo> files = [];
        string? error = null;
        // 跳过无权访问的条目
        try { directories.AddRange(SortDirectories(StorageProbe.Reporting(folder.EnumerateDirectories()))); }
        catch (UnauthorizedAccessException) { error = "没有权限读取此目录的子文件夹"; }
        try { files.AddRange(SortFiles(StorageProbe.Reporting(folder.EnumerateFiles()))); }
        catch (UnauthorizedAccessException) { error = error != null ? "没有权限读取此目录" : "没有权限读取此目录的文件"; }
        return (directories, files, error);
    }

    /// <summary>
    /// 异步批量查询当前目录中已被数据库识别的路径，更新 _identifiedSourceIds 缓存并触发重渲。
    /// fire-and-forget 调用：失败仅 Log.Warning，不阻塞主流程；查询前快照本次目录路径集，
    /// 完成后比对快照防止用户已切走目录后写入过期数据（race condition）。
    /// </summary>
    private async Task LoadIdentifiedSourceIdsAsync()
    {
        try
        {
            var allPaths = _directories.Select(d => d.FullName)
                .Concat(_files.Select(f => f.FullName))
                .ToList();

            if (allPaths.Count == 0)
                return;

            // 快照当前目录的第一个路径作为 race condition 检测信号
            var snapshotKey = _currentPathInfo?.FullName;
            var ids = await SourceService.RunAsync(service => service.GetIdsForPathsAsync(allPaths));

            // 用户在查询期间切换了目录 → 丢弃过期结果
            if (_currentPathInfo?.FullName != snapshotKey)
                return;

            _identifiedSourceIds = ids;
            await InvokeAsync(StateHasChanged);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "加载已识别媒体源 ID 映射失败");
        }
    }

    /// <summary>
    /// 给指定路径返回 SourceDetailPage 的链接；未识别返回 null（调用方据此决定是否渲染按钮）
    /// </summary>
    private string? GetSourceDetailLink(string fullPath)
        => _identifiedSourceIds.TryGetValue(fullPath, out var id) ? $"/source/{id}" : null;

    // 对文件夹进行排序
    private IEnumerable<DirectoryInfo> SortDirectories(IEnumerable<DirectoryInfo> directories)
    {
        return _sortField switch
        {
            FileSortField.Name => _sortAscending
                ? directories.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                : directories.OrderByDescending(d => d.Name, StringComparer.OrdinalIgnoreCase),
            FileSortField.Date => _sortAscending
                ? directories.OrderBy(d => d.LastWriteTime)
                : directories.OrderByDescending(d => d.LastWriteTime),
            FileSortField.Type => _sortAscending
                ? directories.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                : directories.OrderByDescending(d => d.Name, StringComparer.OrdinalIgnoreCase),
            _ => directories.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
        };
    }

    // 对文件进行排序
    private IEnumerable<FileInfo> SortFiles(IEnumerable<FileInfo> files)
    {
        return _sortField switch
        {
            FileSortField.Name => _sortAscending
                ? files.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                : files.OrderByDescending(f => f.Name, StringComparer.OrdinalIgnoreCase),
            FileSortField.Date => _sortAscending
                ? files.OrderBy(f => f.LastWriteTime)
                : files.OrderByDescending(f => f.LastWriteTime),
            FileSortField.Type => _sortAscending
                ? files.OrderBy(f => f.Extension, StringComparer.OrdinalIgnoreCase).ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                : files.OrderByDescending(f => f.Extension, StringComparer.OrdinalIgnoreCase).ThenByDescending(f => f.Name, StringComparer.OrdinalIgnoreCase),
            _ => files.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
        };
    }

    // 设置排序字段
    private Task SetSortField(FileSortField field)
    {
        if (_sortField == field)
        {
            _sortAscending = !_sortAscending;
        }
        else
        {
            _sortField = field;
            _sortAscending = true;
        }
        return RefreshCurrentDirectory();
    }

    // 获取排序图标
    private string GetSortIcon(FileSortField field)
    {
        if (_sortField != field)
            return Icons.Material.Filled.UnfoldMore;
        return _sortAscending ? Icons.Material.Filled.ArrowUpward : Icons.Material.Filled.ArrowDownward;
    }

    // 更新面包屑导航
    private void UpdateBreadcrumbs()
    {
        _breadcrumbs.Clear();

        if (_currentPathInfo == null) return;

        var pathParts = new List<DirectoryInfo>();
        var current = _currentPathInfo;

        while (current != null)
        {
            pathParts.Insert(0, current);
            current = current.Parent;
        }

        foreach (var part in pathParts)
        {
            _breadcrumbs.Add(new BreadcrumbItem(
                part.Name == "" ? part.FullName : part.Name,
                part.FullName,
                false));
        }
    }

    // 根据文件名获取文件图标
    private string GetFileIcon(string fileName)
    {
        var ext = Path.GetExtension(fileName);
        if (string.IsNullOrEmpty(ext))
            return Icons.Material.Filled.InsertDriveFile;

        return ext.ToLowerInvariant() switch
        {
            ".pdf" => Icons.Material.Filled.PictureAsPdf,
            ".doc" or ".docx" => Icons.Material.Filled.Description,
            ".xls" or ".xlsx" => Icons.Material.Filled.TableChart,
            ".zip" or ".rar" or ".7z" => Icons.Material.Filled.Archive,
            ".jpg" or ".jpeg" or ".png" or ".gif" or ".bmp" or ".webp" => Icons.Material.Filled.Image,
            ".mp3" or ".wav" or ".flac" or ".aac" or ".ogg" => Icons.Material.Filled.MusicNote,
            ".mp4" or ".avi" or ".mkv" or ".mov" or ".wmv" or ".webm" => Icons.Material.Filled.Movie,
            ".exe" or ".msi" => Icons.Material.Filled.Terminal,
            ".txt" or ".log" or ".md" => Icons.Material.Filled.TextSnippet,
            ".json" or ".xml" or ".yaml" or ".yml" => Icons.Material.Filled.DataObject,
            _ => Icons.Material.Filled.InsertDriveFile
        };
    }

    // 将文件夹添加到监视列表
    private async Task AddToWatchList(string folderPath)
    {
        if (WatchFolders.Contains(folderPath))
        {
            Snackbar.Add("此文件夹已在监视列表中", Severity.Warning);
            return;
        }

        await _addSourceFolder(folderPath);
    }
}
