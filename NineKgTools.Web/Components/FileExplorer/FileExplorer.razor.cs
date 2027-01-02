using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Server.ProtectedBrowserStorage;
using Microsoft.JSInterop;
using MudBlazor;
using NineKgTools.Core.Services.Configs;
using Serilog;

namespace NineKgTools.Components.FileExplorer;

public static class FileSelectMode
{
    public const string File = "file";
    public const string Folder = "folder";
}

public enum FileExplorerSortField
{
    Name,
    Date,
    Type
}

public partial class FileExplorer : ComponentBase, IDisposable
{
    [CascadingParameter]
    private IMudDialogInstance MudDialog { get; set; } = null!;

    [Inject] private ConfigStore SettingsStore { get; set; } = null!;
    [Inject] private ProtectedLocalStorage BrowserStorage { get; set; } = null!;

    /// <summary>打开选择框，返回选中的完整路径，取消时返回 null。</summary>
    public static async Task<string?> ShowAsync(IDialogService dialogs, string mode)
    {
        var parameters = new DialogParameters<FileExplorer> { { x => x.SelectFolderMode, mode } };
        var options = new DialogOptions
        {
            MaxWidth = MaxWidth.Medium,
            FullWidth = true,
            CloseButton = true,
            CloseOnEscapeKey = true
        };

        var dialog = await dialogs.ShowAsync<FileExplorer>(null, parameters, options);
        return await dialog.Result is { Canceled: false, Data: string path } ? path : null;
    }

    /// <summary>文件选择模式：file = 选文件（默认）；folder = 选文件夹</summary>
    [Parameter] public string SelectFolderMode { get; set; } = FileSelectMode.File;
    [Parameter] public string? StartingDirectory { get; set; }

    [Parameter] public FilenameFilter[]? Filters { get; set; } =
    {
        FilenameFilter.Any()
    };

    private int _filterIndex;
    private string? _selectedFilterName;

    private FilenameFilter? Filter =>
        Filters != null && _filterIndex >= 0 && _filterIndex < Filters.Length
            ? Filters[_filterIndex]
            : null;

    private async Task OnFilterChanged(string? filterName)
    {
        _selectedFilterName = filterName;
        if (Filters != null && filterName != null)
        {
            _filterIndex = Array.IndexOf(Filters, Filters.FirstOrDefault(f => f.Name == filterName));
        }

        await LoadAsync();
    }

    private string _currentDirectory = ""; // 默认位置确定之前是空的
    private string _pathInput = ""; // 地址栏里的文字，跳转成功后才成为当前目录
    private string? _currentSelectedName;

    // 没有单击子文件夹时，要选的就是当前目录
    private string FullPath =>
        _currentSelectedName == null ? _currentDirectory : Path.Combine(_currentDirectory, _currentSelectedName);

    // 当前目录已经读出来，并且有东西可选
    private bool HasSelection => !_isLoading && _directoryAccessError == null &&
                                 (SelectFolderMode == FileSelectMode.Folder || !string.IsNullOrEmpty(_currentSelectedName));

    private bool CanConfirm => HasSelection && _confirming == null;

    // 正在进行的那次确认，每次点击是一个新对象。它要等磁盘，期间用户去了别的目录、改选或关掉选择框，
    // 这里就会清空，等回来的旧确认发现不是自己，就此作废。
    private object? _confirming;

    // 确认时才发现用不了的路径。换了选择就不再提示，仍可以再点一次重试
    private (string Path, string Reason)? _rejected;
    private string? SelectionError => _rejected is { } rejected && rejected.Path == FullPath ? rejected.Reason : null;

    // 没有上一级可去：已在根目录，或者还没有打开任何目录
    private bool _isAtRoot = true;

    // 排序相关
    private FileExplorerSortField _sortField = FileExplorerSortField.Name;
    private bool _sortAscending = true;

    // 正在读取目录，此时不能确认，也不能按当前目录导航。
    // 打开后要先读浏览器里的记录、探测默认位置，网络盘可能很慢，所以一开始就是 true。
    private bool _isLoading = true;
    private int _loadId; // 每次读取加一，用来认出已经过期的结果

    protected override async Task OnInitializedAsync()
    {
        RefreshSystemDirectories();
        await LoadRecentAsync();
        var start = StartingDirectory ?? await Task.Run(DefaultDirectory);
        // 等待期间用户可能已经从侧栏或地址栏去了别的目录，不要再跳回默认位置。地址栏里写好了还没有按回车的也留着
        if (_loadId == 0) await OpenDirectoryAsync(start, keepInput: _pathInput.Length > 0);
    }

    public void Dispose() => _confirming = null;

    // 依次尝试上次选择的位置、已监控的文件夹、用户目录
    private string DefaultDirectory() => _recent
        .Concat(SettingsStore.Current.Source.WatchFolders)
        .Append(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify))
        .FirstOrDefault(Directory.Exists) ?? Path.GetPathRoot(Directory.GetCurrentDirectory())!;

    // 用户去别的目录。上一个目录还没读完也可以去，以最后一次为准
    private Task SetDirectoryAsync(string path, bool clearHistory = true)
    {
        _confirming = null;
        return OpenDirectoryAsync(path, clearHistory);
    }

    private async Task OpenDirectoryAsync(string path, bool clearHistory = true, bool keepInput = false)
    {
        // 地址栏可以被清空或填入无法解析的内容。这里不拦住的话，异常会一路抛到 Blazor 回路，整个页面都得刷新。
        string fullPath;
        try
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("路径为空", nameof(path));
            // 去掉末尾的分隔符，同一个目录只有一种写法
            fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim()));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException
                                       or System.Security.SecurityException)
        {
            Log.Debug(ex, "忽略无法解析的路径输入");
            _loadId++;
            _isLoading = false;
            _directoryAccessError = "路径无效，请输入完整的目录路径。";
            _subDirs = [];
            _files = [];
            return;
        }

        if (clearHistory)
            PopHistory();

        _currentDirectory = fullPath;
        if (!keepInput) _pathInput = fullPath;
        _isAtRoot = Directory.GetParent(_currentDirectory) == null;

        if (clearHistory)
            PushHistory(fullPath);

        _nameFilter = null; // Clear filter when changing directories
        _currentSelectedName = null; // Deselect file when changing directories

        await LoadAsync();
    }

    // 读取当前目录。文件 I/O 都放到线程池，否则慢盘、网络盘会冻结整个 Blazor Server circuit
    private async Task LoadAsync()
    {
        if (_currentDirectory.Length == 0) return;

        var id = ++_loadId;
        _isLoading = true;
        StateHasChanged();

        var directory = _currentDirectory;
        var (folders, files, error) = await Task.Run(() => Read(directory));
        if (id != _loadId) return; // 读完之前又去了别的目录，或者换了排序

        (_subDirs, _files, _directoryAccessError) = (folders, files, error);
        _isLoading = false;
    }

    private string? _nameFilter;

    private bool MatchesNameFilter(string filename)
    {
        if (string.IsNullOrEmpty(_nameFilter))
        {
            return true;
        }

        return filename.IndexOf(_nameFilter, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private List<string> _subDirs = [];
    // 权限拒绝 / 路径无效等 I/O 失败的用户可见提示
    private string? _directoryAccessError;

    private List<string?> _files = [];

    /// <summary>
    /// 列出目录里的文件夹和文件，返回完整路径。断开的网络盘可能很久才有结果，只在后台线程调用。
    /// 测试重写它来模拟很慢或没有权限的目录。
    /// </summary>
    protected virtual (string[] Folders, string[] Files) ListDirectory(string path) =>
        (Directory.GetDirectories(path), Directory.GetFiles(path));

    private (List<string> Folders, List<string?> Files, string? Error) Read(string directory)
    {
        try
        {
            var (folders, files) = ListDirectory(directory);
            var names = files.Select(Path.GetFileName).Where(name => Filter == null || Filter.Matches(name));
            return (SortFolders(folders).ToList(), SortFileNames(names, directory).ToList(), null);
        }
        catch (Exception ex)
        {
            return ([], [], Explain(ex, directory));
        }
    }

    /// <summary>检查文件夹现在能不能读。能读时返回 null，否则返回给用户看的原因。</summary>
    public static string? CheckFolder(string path)
    {
        try
        {
            _ = Directory.EnumerateFileSystemEntries(path).Any();
            return null;
        }
        catch (Exception ex)
        {
            return Explain(ex, path);
        }
    }

    private static string Explain(Exception ex, string directory)
    {
        if (ex is DirectoryNotFoundException) return "找不到这个目录，请检查路径。";
        Log.Warning(ex, "读取目录失败 Directory={Dir}", directory);
        return ex is UnauthorizedAccessException ? "无权访问此目录。" : "无法读取此目录。";
    }

    // 对文件夹进行排序
    private IEnumerable<string> SortFolders(IEnumerable<string> folders)
    {
        return _sortField switch
        {
            FileExplorerSortField.Name => _sortAscending
                ? folders.OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                : folders.OrderByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase),
            FileExplorerSortField.Date => _sortAscending
                ? folders.OrderBy(f => Directory.GetLastWriteTime(f))
                : folders.OrderByDescending(f => Directory.GetLastWriteTime(f)),
            FileExplorerSortField.Type => _sortAscending
                ? folders.OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                : folders.OrderByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase),
            _ => folders.OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
        };
    }

    // 对文件名进行排序
    private IEnumerable<string?> SortFileNames(IEnumerable<string?> files, string directory)
    {
        return _sortField switch
        {
            FileExplorerSortField.Name => _sortAscending
                ? files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                : files.OrderByDescending(f => f, StringComparer.OrdinalIgnoreCase),
            FileExplorerSortField.Date => _sortAscending
                ? files.OrderBy(f => f != null ? System.IO.File.GetLastWriteTime(Path.Combine(directory, f)) : DateTime.MinValue)
                : files.OrderByDescending(f => f != null ? System.IO.File.GetLastWriteTime(Path.Combine(directory, f)) : DateTime.MinValue),
            FileExplorerSortField.Type => _sortAscending
                ? files.OrderBy(f => Path.GetExtension(f), StringComparer.OrdinalIgnoreCase).ThenBy(f => f, StringComparer.OrdinalIgnoreCase)
                : files.OrderByDescending(f => Path.GetExtension(f), StringComparer.OrdinalIgnoreCase).ThenByDescending(f => f, StringComparer.OrdinalIgnoreCase),
            _ => files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
        };
    }

    // 设置排序字段。按日期排序要读取文件元数据，所以整个目录重新读一遍
    private async Task SetSortField(FileExplorerSortField field)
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

        await LoadAsync();
    }

    // 获取排序图标
    private string GetSortIcon(FileExplorerSortField field)
    {
        if (_sortField != field)
            return Icons.Material.Filled.UnfoldMore;
        return _sortAscending ? Icons.Material.Filled.ArrowUpward : Icons.Material.Filled.ArrowDownward;
    }

    // Key = 显示名 / Value = 路径；Windows 是驱动器，Linux/macOS 是 / 下的常用目录
    private readonly Dictionary<string, string> _systemFolders = new();

    // Linux/macOS 下跳过的系统伪目录，这些对普通用户没有浏览价值且可能触发访问拒绝
    private static readonly HashSet<string> LinuxSystemDirs = new(StringComparer.Ordinal)
    {
        "proc", "sys", "dev", "run", "boot", "lost+found", "snap"
    };

    private void RefreshSystemDirectories()
    {
        _systemFolders.Clear();

        if (OperatingSystem.IsWindows())
        {
            try
            {
                foreach (var drive in DriveInfo.GetDrives())
                {
                    try
                    {
                        if (!drive.IsReady) continue;
                        var label = string.IsNullOrEmpty(drive.VolumeLabel) ? "本地磁盘" : drive.VolumeLabel;
                        var name = $"{drive.Name.TrimEnd('\\')} ({label})";
                        _systemFolders.Add(name, drive.RootDirectory.FullName);
                    }
                    catch (Exception ex)
                    {
                        Log.Warning(ex, "枚举驱动器失败 Drive={Drive}", drive.Name);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "GetDrives 调用失败");
            }
        }
        else
        {
            try
            {
                foreach (var dir in Directory.GetDirectories("/"))
                {
                    var name = Path.GetFileName(dir);
                    if (string.IsNullOrEmpty(name) || LinuxSystemDirs.Contains(name))
                        continue;
                    _systemFolders.Add(name, dir);
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "枚举根目录失败");
            }
        }
    }

    private readonly List<string> _history = new();
    private int _historyIndex;
    private const int MaxHistory = 100;

    private void PushHistory(string path)
    {
        if (_history.LastOrDefault() == path) return;
        _history.Add(path);
        while (_history.Count > MaxHistory)
        {
            _history.RemoveAt(0); // remove oldest
        }

        _historyIndex = _history.Count - 1;
    }

    private void PopHistory()
    {
        var index = _historyIndex + 1;
        if (index < _history.Count)
            _history.RemoveRange(index, _history.Count - index);
    }

    private async Task Back()
    {
        if (_historyIndex > 0)
        {
            _historyIndex--;
        }

        if (_historyIndex >= 0 && _historyIndex < _history.Count)
        {
            await SetDirectoryAsync(_history[_historyIndex], clearHistory: false);
        }
    }

    private async Task Forward()
    {
        if (_historyIndex < (_history.Count - 1))
        {
            _historyIndex++;
        }

        if (_historyIndex >= 0 && _historyIndex < _history.Count)
        {
            await SetDirectoryAsync(_history[_historyIndex], clearHistory: false);
        }
    }

    private async Task Parent()
    {
        var parent = Directory.GetParent(_currentDirectory)?.FullName;
        if (parent != null)
        {
            await SetDirectoryAsync(parent);
        }
    }

    private async Task Refresh()
    {
        RefreshSystemDirectories();
        _pathInput = _currentDirectory;
        await LoadAsync();
    }

    // 最近选过的目录，最新的在前。加密后存在浏览器里，不能用 static 字段：那会被所有连接共享。
    private readonly List<string> _recent = [];
    private const int MaxRecent = 4;
    private const string RecentStorageKey = "file-explorer-recent";

    private async Task LoadRecentAsync()
    {
        try
        {
            var stored = await BrowserStorage.GetAsync<string[]>(RecentStorageKey);
            if (stored.Value != null) _recent.AddRange(stored.Value);
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or JSException or OperationCanceledException)
        {
            Log.Debug(ex, "读不出最近选过的目录，按没有记录处理");
        }
    }

    private async Task SaveRecentAsync(string directory)
    {
        _recent.Remove(directory);
        _recent.Insert(0, directory);
        try
        {
            await BrowserStorage.SetAsync(RecentStorageKey, _recent.Take(MaxRecent).ToArray());
        }
        catch (Exception ex) when (ex is JSException or OperationCanceledException)
        {
            Log.Debug(ex, "浏览器不允许保存最近选过的目录");
        }
    }

    // ==================== 交互事件处理 ====================

    private Task GoToTypedPathAsync() => SetDirectoryAsync(_pathInput);

    private void Select(string name)
    {
        if (_isLoading) return; // 列表已经换掉，这是点在旧列表上的
        _confirming = null;
        _currentSelectedName = name;
        _pathInput = _currentDirectory; // 已经从列表里选了，地址栏里没跳转的输入作废
    }

    // 列表项选择回调由 OnClick 直接处理，
    // MudList 的 SelectedValueChanged 无需额外逻辑
    private static void OnListItemSelected(object? value)
    {
    }

    // 手工改了地址栏或文件名，也算改选
    private void OnTyped() => _confirming = null;

    // ==================== Dialog 生命周期 ====================

    private void Cancel() => MudDialog.Cancel();

    private async Task ConfirmAsync()
    {
        if (!CanConfirm) return;
        var confirming = _confirming = new object();
        try
        {
            // 地址栏里改了路径但没有按回车：以写着的路径为准，打不开就留在选择框里提示
            if (_pathInput != _currentDirectory) await OpenDirectoryAsync(_pathInput);
            if (_confirming != confirming || !HasSelection) return;

            // 单击选中的文件夹还没打开过，当前目录也可能刚断开，确认前再查一次
            var path = FullPath;
            var reason = await Task.Run(() => Check(path));
            if (_confirming != confirming) return;
            if (reason != null)
            {
                _rejected = (path, reason);
                return;
            }

            // 发出写入后马上关闭，两步之间不等待，用户没有机会再去别处
            var saving = SaveRecentAsync(SelectFolderMode == FileSelectMode.Folder ? path : Path.GetDirectoryName(path)!);
            MudDialog.Close(DialogResult.Ok(path));
            await saving;
        }
        finally
        {
            if (_confirming == confirming) _confirming = null;
        }
    }

    /// <summary>检查选中的路径现在能不能用，返回不能用的原因。和 <see cref="ListDirectory"/> 一样只在后台线程调用。</summary>
    protected virtual string? Check(string path) =>
        SelectFolderMode == FileSelectMode.Folder ? CheckFolder(path)
        : File.Exists(path) ? null : "找不到这个文件，请重新选择。";
}
