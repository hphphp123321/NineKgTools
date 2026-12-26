using Microsoft.AspNetCore.Components;
using MudBlazor;
using NineKgTools.Components.Medias;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Source;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.HostFiles;
using Serilog;

namespace NineKgTools.Pages.Sources;

public partial class SourceDetailPage : ComponentBase, IDisposable
{
    [Parameter]
    public int Id { get; set; }

    [Inject] private IdentificationDialogService IdentificationDialogs { get; set; } = null!;
    [Inject] private ScopedOperation<SourceService> SourceService { get; set; } = default!;
    [Inject] private ISnackbar Snackbar { get; set; } = default!;
    [Inject] private IFileExplorerService FileExplorerService { get; set; } = default!;
    [Inject] private StorageProbe Storage { get; set; } = default!;

    private MediaSource? _source;
    private bool _isLoading = true;
    private string? _errorMessage;

    // 入口文件相关
    private string? _selectedEntryFile;

    // 磁盘上的内容，读完之前为空。断开的网络盘可能一直没有答复，页面先显示库里的资料
    private SourceContent? _content;
    private bool _isSilent;
    private Occupant? _occupant; // 这个位置上现在是另一部作品的文件
    private readonly CancellationTokenSource _leaving = new();
    private readonly CancellationToken _left;

    public SourceDetailPage() => _left = _leaving.Token; // 离开页面之后，正在保存的还会接着往下走，这时不能再从已经释放的那里取

    private int RelevantFiles => _source is not { IsFolder: true } ? 1 : _content?.Files.GetValueOrDefault(_source.PossibleTopCategory) ?? 0;
    private string SizeText => _content != null ? FormatFileSize(_content.Size) : _isSilent ? "存储没有答复" : "正在读取…";

    // 远程访问检测
    private bool IsRemoteAccess => !FileExplorerService.IsLocalAccessSupported;

    protected override async Task OnInitializedAsync()
    {
        await LoadSourceAsync();
    }

    protected override async Task OnParametersSetAsync()
    {
        if (_source?.Id != Id)
        {
            await LoadSourceAsync();
        }
    }

    /// <summary>
    /// 加载媒体源数据
    /// </summary>
    private async Task LoadSourceAsync()
    {
        _isLoading = true;
        _errorMessage = null;
        StateHasChanged();

        try
        {
            _source = await SourceService.RunAsync(service => service.GetDetailsAsync(Id));

            if (_source == null)
            {
                _errorMessage = "媒体源不存在";
            }
            else
            {
                _selectedEntryFile = _source.EntryFilePath;
                _ = ReadContentAsync(_source);
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "加载媒体源失败: Id={Id}", Id);
            _errorMessage = $"加载失败: {ex.Message}";
        }
        finally
        {
            _isLoading = false;
            StateHasChanged();
        }
    }

    private async Task ReadContentAsync(MediaSource source)
    {
        (_content, _isSilent, _occupant) = (null, false, null);
        try
        {
            var (answered, content) = await Storage.ListAsync(source.FullPath, () => SourceContent.Read(source.FullPath, source.IsFolder), _left);
            if (_source != source) return; // 已经换到另一个来源
            (_content, _isSilent) = answered && !content!.IsPartial ? (content, false) : (null, true); // 只读到一部分的数量和大小都不对
            StateHasChanged();
            await CheckOccupantAsync(source);
        }
        catch (OperationCanceledException) { }
    }

    private async Task CheckOccupantAsync(MediaSource source)
    {
        try
        {
            var occupant = await SourceService.RunAsync(service => service.FindOccupantAsync(source.Id, _left));
            if (occupant == _occupant || _source != source) return;
            _occupant = occupant;
            StateHasChanged();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.Warning(ex, "没能核对来源是谁的文件: {Path}", source.FullPath); }
    }

    /// <summary>
    /// 修改媒体源类别
    /// </summary>
    private async Task HandleChangeCategoryAsync(TopCategory newCategory)
    {
        if (_source is not { } source) return; // 等保存的时候可能已经换到另一个来源

        try
        {
            await SourceService.RunAsync(service => service.SetCategoryAsync(source, newCategory));
            source.PossibleTopCategory = newCategory;

            Snackbar.Add("类型已更新", Severity.Success);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "修改类别失败");
            Snackbar.Add($"修改失败: {ex.Message}", Severity.Error);
        }
    }

    /// <summary>
    /// 选择入口文件
    /// </summary>
    private async Task HandleSelectEntryFileAsync(string filePath)
    {
        if (_source is not { } source) return;

        try
        {
            filePath = await SourceService.RunAsync(service => service.SetEntryFileAsync(source, filePath));
            source.EntryFilePath = filePath;
            if (_source == source) _selectedEntryFile = filePath;
            Snackbar.Add("入口文件已保存", Severity.Success);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "保存入口文件失败");
            Snackbar.Add($"保存失败: {ex.Message}", Severity.Error);
            return;
        }
        await CheckOccupantAsync(source); // 按说明重新选过之后，就不用再提醒了
    }

    /// <summary>
    /// 打开/运行入口文件
    /// </summary>
    private async Task HandleOpenEntryFileAsync()
    {
        if (_source is not { EntryFilePath.Length: > 0 } source)
        {
            Snackbar.Add("请先选择入口文件", Severity.Warning);
            return;
        }

        if (IsRemoteAccess)
        {
            Snackbar.Add("远程访问时无法打开本地文件", Severity.Warning);
            return;
        }

        _isOpening = true;
        try
        {
            var now = source.Copy(); // 变过的话，页面整个换成现在的。只换位置的话，旁边的“保存”会把原来的入口存到新的位置上
            var (path, problem) = await SourceService.RunAsync(service => service.CheckEntryAsync(now));
            if (path == null)
            {
                Snackbar.Add($"没有打开：{problem}。", Severity.Error);
                if (_source == source && problem != StorageProbe.NoAnswer) await LoadSourceAsync(); // 没有答复时重新读取只会什么都看不到
                return;
            }
            var result = source.PossibleTopCategory == TopCategory.Game
                ? await FileExplorerService.RunExecutableAsync(path)
                : await FileExplorerService.OpenFileWithDefaultAppAsync(path);

            if (!result.Success)
            {
                Snackbar.Add(result.ErrorMessage ?? "打开文件失败", Severity.Error);
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "打开入口文件失败: {Path}", source.EntryFilePath);
            Snackbar.Add($"打开失败: {ex.Message}", Severity.Error);
        }
        finally { _isOpening = false; }
    }

    private bool _isOpening; // 网络盘没有答复时要等一会儿，这期间按钮不能再点

    /// <summary>
    /// 打开文件位置
    /// </summary>
    private async Task HandleOpenLocationAsync()
    {
        if (_source is not { } source) return;

        if (IsRemoteAccess)
        {
            Snackbar.Add("远程访问时无法打开本地文件位置", Severity.Warning);
            return;
        }

        try
        {
            var now = source.Copy();
            var exists = await SourceService.RunAsync(service => service.RefreshAsync(now));
            if (_source == source && (!exists || (now.FullPath, now.EntryFilePath) != (source.FullPath, source.EntryFilePath))) await LoadSourceAsync();
            if (!exists) return;
            var result = now.IsFolder
                ? await FileExplorerService.OpenFolderInExplorerAsync(now.FullPath)
                : await FileExplorerService.ShowFileInExplorerAsync(now.FullPath);

            if (!result.Success)
            {
                Snackbar.Add(result.ErrorMessage ?? "打开文件位置失败", Severity.Warning);
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "打开文件位置失败: {Path}", source.FullPath);
            Snackbar.Add($"打开失败: {ex.Message}", Severity.Error);
        }
    }

    /// <summary>
    /// 重新识别
    /// </summary>
    private async Task HandleReidentifyAsync()
    {
        if (_source != null && await IdentificationDialogs.IdentifyAsync(_source.FullPath, _source, refresh: true))
            await LoadSourceAsync();
    }

    /// <summary>
    /// 自己指出是哪一部作品。已入库的来源整个换掉，其余的核对后入库
    /// </summary>
    private async Task HandleRematchAsync()
    {
        if (_source is { } source && await IdentificationDialogs.RematchAsync(source,
                source.InDatabase ? IdentificationGoal.Replace : IdentificationGoal.Import))
            await LoadSourceAsync();
    }

    /// <summary>
    /// 获取类型图标
    /// </summary>
    private string GetCategoryIcon(TopCategory category) => category switch
    {
        TopCategory.Video => Icons.Material.Filled.SmartDisplay,
        TopCategory.Audio => Icons.Material.Filled.Headphones,
        TopCategory.Picture => Icons.Material.Filled.Image,
        TopCategory.Text => Icons.Material.Filled.LibraryBooks,
        TopCategory.Game => Icons.Material.Filled.VideogameAsset,
        _ => Icons.Material.Filled.QuestionMark
    };

    /// <summary>
    /// 获取类型显示名称
    /// </summary>
    private string GetCategoryName(TopCategory category) => category switch
    {
        TopCategory.Video => "视频",
        TopCategory.Audio => "音频",
        TopCategory.Picture => "图片",
        TopCategory.Text => "文本",
        TopCategory.Game => "游戏",
        _ => "未知"
    };

    /// <summary>
    /// 获取类型颜色
    /// </summary>
    private Color GetCategoryColor(TopCategory category) => category switch
    {
        TopCategory.Video => Color.Primary,
        TopCategory.Audio => Color.Secondary,
        TopCategory.Picture => Color.Success,
        TopCategory.Text => Color.Warning,
        TopCategory.Game => Color.Info,
        _ => Color.Default
    };

    /// <summary>
    /// 根据文件扩展名获取文件类型图标
    /// </summary>
    private string GetFileTypeIcon(string filePath)
    {
        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        return ext switch
        {
            // 视频
            ".mp4" or ".mkv" or ".avi" or ".mov" or ".wmv" or ".flv" or ".webm" => Icons.Material.Filled.VideoFile,
            // 音频
            ".mp3" or ".wav" or ".flac" or ".aac" or ".ogg" or ".m4a" or ".wma" => Icons.Material.Filled.AudioFile,
            // 图片
            ".jpg" or ".jpeg" or ".png" or ".gif" or ".bmp" or ".webp" or ".svg" => Icons.Material.Filled.Image,
            // 文档
            ".pdf" => Icons.Material.Filled.PictureAsPdf,
            ".doc" or ".docx" => Icons.Material.Filled.Description,
            ".txt" or ".md" => Icons.Material.Filled.Article,
            // 可执行文件
            ".exe" or ".msi" => Icons.Material.Filled.Terminal,
            // 压缩包
            ".zip" or ".rar" or ".7z" or ".tar" or ".gz" => Icons.Material.Filled.FolderZip,
            // 默认
            _ => Icons.Material.Filled.InsertDriveFile
        };
    }

    /// <summary>
    /// 格式化文件大小
    /// </summary>
    private string FormatFileSize(long bytes)
    {
        string[] sizes = { "B", "KB", "MB", "GB", "TB" };
        int order = 0;
        double size = bytes;
        while (size >= 1024 && order < sizes.Length - 1)
        {
            order++;
            size /= 1024;
        }
        return $"{size:0.##} {sizes[order]}";
    }

    /// <summary>
    /// 获取相对路径（用于入口文件下拉列表显示）
    /// </summary>
    private string GetRelativePath(string fullPath)
    {
        if (_source == null || string.IsNullOrEmpty(_source.FullPath))
            return fullPath;

        if (fullPath.StartsWith(_source.FullPath))
        {
            var relative = fullPath.Substring(_source.FullPath.Length).TrimStart(Path.DirectorySeparatorChar);
            return string.IsNullOrEmpty(relative) ? Path.GetFileName(fullPath) : relative;
        }

        return Path.GetFileName(fullPath);
    }

    public void Dispose()
    {
        _leaving.Cancel();
        _leaving.Dispose();
    }
}
