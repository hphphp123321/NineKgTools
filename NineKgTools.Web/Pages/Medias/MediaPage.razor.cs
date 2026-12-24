using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;
using NineKgTools.Components.Common;
using NineKgTools.Components.Medias;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Audio;
using NineKgTools.Core.Models.Media.Game;
using NineKgTools.Core.Models.Media.Picture;
using NineKgTools.Core.Models.Media.Text;
using NineKgTools.Core.Models.Media.Video;
using NineKgTools.Core.Models.Tags;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.AI;
using NineKgTools.Core.Services.Files;
using NineKgTools.HostFiles;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Source;
using NineKgTools.Core.Services.Tags;
using NineKgTools.Utils;
using Serilog;

namespace NineKgTools.Pages.Medias;

public partial class MediaPage : ComponentBase
{
    [Parameter] public int Id { get; set; }

    /// <summary>
    /// 查询参数 ?edit=true —— 用于外部入口（如"待识别"Tab 的手动添加流程）
    /// 跳转到本页时自动进入编辑模式，免去用户再点一次"编辑"按钮。
    /// 其它值或缺省时不启用。
    /// </summary>
    [SupplyParameterFromQuery(Name = "edit")]
    public bool? Edit { get; set; }

    [CascadingParameter] public bool IsDarkMode { get; set; }

    [Inject] private ScopedOperation<MediaService> MediaService { get; set; }
    [Inject] private ScopedOperation<SourceService> SourceService { get; set; } = null!;
    [Inject] private IDialogService DialogService { get; set; }
    [Inject] private ISnackbar Snackbar { get; set; }
    [Inject] private OpenaiService OpenaiService { get; set; }
    [Inject] private NavigationManager NavigationManager { get; set; }
    [Inject] private IFileExplorerService FileExplorerService { get; set; } = null!;
    [Inject] private IdentificationDialogService IdentificationDialogs { get; set; } = null!;

    [Inject] private IJSRuntime JsRuntime { get; set; }

    private MediaEdit? _edit;
    private MediaBase? _media => _edit?.Draft;
    private bool _isLoading = true;
    private bool _isEditMode = false;
    private bool _saveProcessing = false;
    private string? _saveError;
    private bool _justAdded; // 刚手动入库，接着补资料
    private bool _translating = false;
    private int _currentId; // 跟踪当前加载的媒体ID

    // 远程访问检测
    private bool IsRemoteAccess => !FileExplorerService.IsLocalAccessSupported;

    // 图片预览对话框相关
    private bool _isPreviewDialogVisible = false;
    private Image _previewImage;
    private readonly Dictionary<Image, string> _previews = [];

    // 日期选择器相关
    private bool _isDatePickerVisible = false;
    private string _datePickerTitle = string.Empty;
    private DateTime? _selectedDate = null;
    private string _dateFieldName = string.Empty;

    // 添加链接对话框相关
    private bool _isAddLinkDialogVisible = false;
    private string _newLinkUrl = string.Empty;

    // 折叠面板状态（默认全部展开）
    private bool _mediaDetailsExpanded = true;
    private bool _mediaImagesExpanded = true;
    private bool _descriptionExpanded = true;
    private bool _relatedMediaExpanded = true;

    // DescriptionEditor组件引用
    private DescriptionEditor? _descriptionEditor;
    private InfoEditor? _infoEditor;
    private FavoriteSelector? _favoriteSelector;

    private TaskCompletionSource<bool>? _saving; // 正在进行的保存，写进数据库或者没有成功时结束
    private string? _sent; // 正在保存的内容

    // 保存期间只有又改过的才算，正在写入的那部分由离开前的询问等结果，见 UnsavedChangesGuard。
    private bool HasUnsavedChanges => _isEditMode && _edit != null &&
        (_infoEditor?.HasInput == true || (_sent == null ? _edit.HasChanges : _edit.Content != _sent));

    // 标签颜色映射字典 - 根据标签类别分配不同颜色
    private readonly Dictionary<string, Color> _tagColorMap = new()
    {
        { "角色", Color.Primary },
        { "人物", Color.Primary },
        { "类型", Color.Secondary },
        { "题材", Color.Secondary },
        { "风格", Color.Warning },
        { "场景", Color.Info },
        { "内容", Color.Success },
        { "形式", Color.Tertiary }
    };

    protected override async Task OnInitializedAsync()
    {
        _currentId = Id;
        _isLoading = true;
        await LoadMedia();

        // 若通过 ?edit=true 进入（如手动添加媒体后的跳转），自动进入编辑模式
        if (Edit == true && _media != null)
            _isEditMode = _justAdded = true;
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        // 从地址里去掉 edit=true，否则取消或保存后刷新页面，又会回到编辑模式。
        if (firstRender && Edit == true)
            await JsRuntime.InvokeVoidAsync("replaceUrl", $"/media/{Id}");
    }

    protected override async Task OnParametersSetAsync()
    {
        // 检测路由参数变化，重新加载数据
        if (Id != _currentId && _currentId != 0)
        {
            _currentId = Id;
            _isLoading = true;
            // 换成了另一部作品，上一部的编辑状态和提示不再适用。
            _isEditMode = _justAdded = false;
            _saveError = null;
            StateHasChanged();
            await LoadMedia();
            StateHasChanged();
        }
    }

    private async Task LoadMedia()
    {
        var id = Id;
        try
        {
            var edit = await MediaService.LoadEditAsync(id);
            if (id != Id) return; // 读取期间又换成了另一部，由那一次读取来显示
            _edit = edit;
            _previews.Clear();
        }
        catch (Exception ex)
        {
            if (id != Id) return;
            Snackbar.Add($"载入媒体信息时出错: {ex.Message}", Severity.Error);
        }
        _isLoading = false;
    }

    private async Task ConvertTypeAsync()
    {
        if (_isEditMode || _saveProcessing || _edit is not { } edit) return;
        _saveProcessing = true;
        try
        {
            var conversion = await MediaService.BeginConversionAsync(edit);
            var parameters = new DialogParameters { { nameof(MediaConversionDialog.Conversion), conversion } };
            var dialog = await DialogService.ShowAsync<MediaConversionDialog>("转换媒体类型", parameters,
                new DialogOptions { FullWidth = true, MaxWidth = MaxWidth.Small, CloseOnEscapeKey = true });
            if (await dialog.Result is not { Canceled: false, Data: MediaConversionPreview preview } ||
                _edit != edit || Id != conversion.MediaId || _isEditMode) return;

            var saved = await UntilWritten.RunAsync<MediaEdit>(written => MediaService.ConfirmConversionAsync(preview, written));
            if (_edit != edit || Id != conversion.MediaId) return;
            _edit = saved;
            _previews.Clear();
            Snackbar.Add($"已转换为{preview.Target}", Severity.Success);
        }
        catch (MediaConflictException ex)
        {
            Snackbar.Add(ex.Message, Severity.Warning);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "转换媒体类型失败，媒体编号 {Id}", edit.Draft.Id);
            Snackbar.Add("未能完成转换，请刷新详情后核对。", Severity.Error);
        }
        finally
        {
            _saveProcessing = false;
        }
    }

    /// <summary>认错了作品时把资料整个换掉。来源、入口、收藏和相关作品保留。</summary>
    private async Task ReplaceWorkAsync()
    {
        if (_isEditMode || _saveProcessing || _edit is not { Draft.Source: { } source } edit) return;
        if (!await IdentificationDialogs.RematchAsync(source, IdentificationGoal.Replace)) return;
        // 核对期间可能已经打开了另一部作品，或者开始编辑，不要把页面换掉。
        if (_edit == edit && Id == edit.Draft.Id && !_isEditMode) await LoadMedia();
    }

    private async Task SaveMedia()
    {
        if (_edit is not { } edit || _saveProcessing) return;
        var saving = _saving = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try { saving.TrySetResult(await SaveAsync(edit)); }
        finally { saving.TrySetResult(false); }
    }

    /// <returns>是否保存成功。没有成功时原因已经显示在页面上。</returns>
    private async Task<bool> SaveAsync(MediaEdit edit)
    {
        _saveProcessing = true;
        _saveError = null;

        try
        {
            await Task.Yield(); // 先把表单锁住再保存。数据库操作可能同步完成，不让出就来不及显示
            // 扩展信息里填了一半、还没点确认的内容一起保存。填得不对时留在编辑状态，不能悄悄丢掉。
            if (_infoEditor != null && !await _infoEditor.CommitAsync()) return false;

            edit.Draft.Title = edit.Draft.Title?.Trim() ?? "";
            _sent = edit.Content;
            var saved = await UntilWritten.RunAsync<MediaEdit>(written => MediaService.SaveEditAsync(edit, written));
            if (Id == edit.Draft.Id && HasUnsavedChanges)
            {
                // 表单锁住之前输入的、先前开始的翻译才返回的内容，不能被保存的结果盖掉。
                _edit = edit.ContinueFrom(saved);
                Snackbar.Add(MediaEdit.ChangedWhileSaving, Severity.Warning);
                return true;
            }
            Snackbar.Add("保存成功", Severity.Success);
            if (Id != edit.Draft.Id) return true; // 等保存时已经打开了另一部作品，不要把它换回来

            _edit = saved;
            _previews.Clear();
            _isEditMode = false;
            _descriptionEditor?.ExitEditMode();
            return true;
        }
        catch (Exception ex)
        {
            if (ex is not MediaConflictException) Log.Error(ex, "保存媒体失败，媒体编号 {Id}", edit.Draft.Id);
            var reason = ex is MediaConflictException ? ex.Message : "保存失败，请稍后重试。";
            if (Id == edit.Draft.Id) _saveError = reason;
            else Snackbar.Add($"“{edit.Draft.Title}”没有保存。{reason}", Severity.Error);
            return false;
        }
        finally
        {
            _sent = null;
            _saveProcessing = false;
        }
    }

    private async Task TranslateSummary()
    {
        if (_translating) return;
        if (_media is not { } media || string.IsNullOrEmpty(media.Summary))
        {
            Snackbar.Add("简介为空，无法翻译", Severity.Warning);
            return;
        }

        try
        {
            _translating = true;
            
            var translatedText = await OpenaiService.Translate(media.Summary);
            if (media != _media) return; // 等翻译时打开了另一部作品，或者取消了编辑

            if (!string.IsNullOrEmpty(translatedText))
            {
                media.SummaryTranslated = translatedText;
                Snackbar.Add("简介翻译完成", Severity.Success);
            }
            else
            {
                Snackbar.Add("简介翻译失败，未获取到翻译结果", Severity.Error);
            }
        }
        catch (Exception ex)
        {
            Snackbar.Add($"简介翻译失败: {ex.Message}", Severity.Error);
        }
        finally
        {
            _translating = false;
        }
    }

    private string GetImageUrl(Image? image)
    {
        if (image == null) return StaticStrings.ImageNotFound;
        return _previews.TryGetValue(image, out var preview) ? preview : image.GetImageUrl();
    }

    private string GetFormattedSize(long bytes)
    {
        string[] sizes = { "B", "KB", "MB", "GB", "TB" };
        int order = 0;
        double len = bytes;
        while (len >= 1024 && order < sizes.Length - 1)
        {
            order++;
            len /= 1024;
        }
        return $"{len:0.##} {sizes[order]}";
    }

    private bool FileExists(string path)
    {
        try
        {
            return !string.IsNullOrEmpty(path) && File.Exists(path);
        }
        catch
        {
            return false;
        }
    }

    private string GetLinkDisplayName(Uri link)
    {
        if (link == null) return string.Empty;
        
        // 提取域名的主要部分，去除www.和顶级域名
        string host = link.Host.ToLower();
        
        // 移除开头的"www."
        if (host.StartsWith("www."))
        {
            host = host.Substring(4);
        }
        
        // 移除顶级域名(如.com, .org等)
        int lastDotIndex = host.LastIndexOf('.');
        if (lastDotIndex > 0)
        {
            // 检查是否有二级域名，如.co.jp
            int secondLastDotIndex = host.LastIndexOf('.', lastDotIndex - 1);
            if (secondLastDotIndex > 0 && lastDotIndex - secondLastDotIndex <= 4) // .co, .com.cn 等
            {
                host = host.Substring(0, secondLastDotIndex);
            }
            else
            {
                host = host.Substring(0, lastDotIndex);
            }
        }
        
        // 首字母大写以美化显示
        if (host.Length > 0)
        {
            host = char.ToUpper(host[0]) + host.Substring(1);
        }
        
        return host;
    }

    private string GetLinkFavicon(Uri link)
    {
        if (link == null) return Icons.Material.Filled.Link;
        
        string host = link.Host.ToLower();
        
        // 根据域名返回适当的图标
        return host switch
        {
            var h when h.Contains("dlsite") => Icons.Material.Filled.ShoppingCart,
            var h when h.Contains("twitter") || h.Contains("x.com") => Icons.Custom.Brands.Twitter,
            var h when h.Contains("pixiv") => Icons.Material.Filled.Draw,
            var h when h.Contains("youtube") => Icons.Custom.Brands.YouTube,
            var h when h.Contains("amazon") => Icons.Material.Filled.LocalMall,
            var h when h.Contains("fanbox") => Icons.Material.Filled.LocalActivity,
            var h when h.Contains("steam") => Icons.Material.Filled.SportsEsports,
            var h when h.Contains("wikipedia") => Icons.Material.Filled.MenuBook,
            var h when h.Contains("github") => Icons.Custom.Brands.GitHub,
            var h when h.Contains("patreon") => Icons.Material.Filled.Loyalty,
            var h when h.Contains("instagram") => Icons.Custom.Brands.Instagram,
            var h when h.Contains("facebook") => Icons.Custom.Brands.Facebook,
            var h when h.Contains("bilibili") => Icons.Material.Filled.LiveTv,
            var h when h.Contains("getchu") => Icons.Material.Filled.Style,
            var h when h.Contains("bangumi") => Icons.Material.Filled.Star,
            _ => Icons.Material.Filled.Link
        };
    }

    private async Task OpenUploadPosterDialog()
    {
        var media = _media;
        if (media == null) return;
        var selection = await ImageUploadDialog.SelectAsync(DialogService, "上传海报");
        if (selection == null || media != _media) return;
        if (media.Poster != null) _previews.Remove(media.Poster);
        media.Poster = selection.Image;
        _previews[selection.Image] = selection.PreviewUrl;
        Snackbar.Add("海报已更新，请保存更改", Severity.Success);
    }

    private async Task OpenUploadMediaImageDialog()
    {
        var media = _media;
        if (media == null) return;
        var selection = await ImageUploadDialog.SelectAsync(DialogService, "添加媒体图片");
        if (selection == null || media != _media) return;
        media.Pictures.Add(selection.Image);
        _previews[selection.Image] = selection.PreviewUrl;
        Snackbar.Add("图片已添加，请保存更改", Severity.Success);
    }

    private async Task CopySourceFilepath()
    {
        if (_media?.Source == null)
        {
            Snackbar.Add("无法复制源文件地址，源文件信息不存在", Severity.Warning);
            return;
        }

        var sourcePath = _media.Source.FullPath;
        if (string.IsNullOrEmpty(sourcePath))
        {
            Snackbar.Add("源文件路径为空", Severity.Warning);
            return;
        }
        try
        {
            await JsRuntime.InvokeVoidAsync("navigator.clipboard.writeText", sourcePath);
            Snackbar.Add("源文件路径已复制到剪贴板", Severity.Success);
        }
        catch (Exception ex)
        {
            Snackbar.Add($"复制失败: {ex.Message}", Severity.Error);
        }
    }

    /// <summary>
    /// 打开入口文件
    /// </summary>
    private async Task OpenEntryFile()
    {
        if (_media?.Source == null || string.IsNullOrEmpty(_media.Source.EntryFilePath))
        {
            Snackbar.Add("入口文件未设置", Severity.Warning);
            return;
        }

        _isOpening = true;
        try
        {
            var (source, isGame) = (_media.Source, _media.Category.TopCategory == TopCategory.Game);
            var (path, problem) = await SourceService.RunAsync(service => service.CheckEntryAsync(source));
            if (path == null)
            {
                Snackbar.Add($"没有打开：{problem}。", Severity.Error);
                return;
            }
            var result = isGame
                ? await FileExplorerService.RunExecutableAsync(path)
                : await FileExplorerService.OpenFileWithDefaultAppAsync(path);

            if (!result.Success)
            {
                Snackbar.Add(result.ErrorMessage ?? "打开文件失败", Severity.Error);
            }
        }
        catch (Exception ex)
        {
            Snackbar.Add($"打开失败: {ex.Message}", Severity.Error);
        }
        finally { _isOpening = false; }
    }

    private bool _isOpening; // 网络盘没有答复时要等一会儿，这期间按钮不能再点

    /// <summary>
    /// 打开媒体源所在目录
    /// </summary>
    private async Task OpenSourceLocation()
    {
        try
        {
            if (_media?.Source is not { } source || !await SourceService.RunAsync(service => service.RefreshAsync(source)))
            {
                Snackbar.Add("媒体源不存在", Severity.Warning);
                return;
            }
            var result = source.IsFolder
                ? await FileExplorerService.OpenFolderInExplorerAsync(source.FullPath)
                : await FileExplorerService.ShowFileInExplorerAsync(source.FullPath);

            if (!result.Success)
            {
                Snackbar.Add(result.ErrorMessage ?? "打开文件位置失败", Severity.Warning);
            }
        }
        catch (Exception ex)
        {
            Snackbar.Add($"打开失败: {ex.Message}", Severity.Error);
        }
    }

    /// <summary>
    /// 检查是否有入口文件
    /// </summary>
    private bool HasEntryFile => _media?.Source != null && !string.IsNullOrEmpty(_media.Source.EntryFilePath);

    private bool _deleteProcessing = false;

    private async Task DeleteMedia()
    {
        // 编辑中的标题还没保存，可能和另一部作品重名。先保存或取消，再决定要不要移除。
        if (_edit is not { } edit || _isEditMode || _saveProcessing || _deleteProcessing) return;
        _deleteProcessing = true;

        try
        {
            var removal = await MediaService.BeginRemovalAsync(edit);
            var confirmed = await NineKgConfirmDialog.ShowAsync(
                DialogService,
                "从库中移除",
                "资料、评分、标签和收藏记录会从数据库删除。磁盘上的文件不会删除，也不会移动。" +
                "如果它所在的文件夹还在监控，下次扫描可能会把它重新识别入库。",
                intent: ConfirmIntent.Destructive,
                confirmText: "移除",
                targetName: removal.Title,
                targetIcon: Icons.Material.Filled.MovieFilter,
                warningLine: "移除后，手工填写的资料无法恢复");
            if (!confirmed) return;

            // 确认框打开期间换了作品、开始编辑或重新读取过，刚才确认的就不是现在这份内容了
            if (_edit != edit || _isEditMode)
            {
                Snackbar.Add("页面内容已变化，没有移除。请核对后再试。", Severity.Warning);
                return;
            }

            await MediaService.ConfirmRemovalAsync(removal);
            Snackbar.Add("已从库中移除", Severity.Success);
            NavigationManager.NavigateTo("/");
        }
        catch (MediaConflictException ex)
        {
            Snackbar.Add(ex.Message, Severity.Warning);
            await LoadMedia();
            if (_favoriteSelector != null) await _favoriteSelector.ReloadAsync(); // 变的可能就是收藏
        }
        catch (Exception ex)
        {
            Log.Error(ex, "移除媒体失败，媒体编号 {Id}", edit.Draft.Id);
            Snackbar.Add("移除失败，请稍后重试。", Severity.Error);
        }
        finally
        {
            _deleteProcessing = false;
        }
    }

    private void OpenImagePreview(Image image)
    {
        _previewImage = image;
        _isPreviewDialogVisible = true;
    }
    
    private void CloseImagePreview()
    {
        _isPreviewDialogVisible = false;
    }
    
    // 根据标签获取颜色
    private Color GetTagColor(string tagName)
    {
        // 尝试根据标签内容分配合适的颜色
        foreach (var category in _tagColorMap.Keys)
        {
            if (tagName.Contains(category))
            {
                return _tagColorMap[category];
            }
        }
        
        // 如果没有匹配的类别，使用计算的颜色
        return CalculateTagColor(tagName);
    }
    
    // 计算标签的颜色（基于确定性哈希，不同会话结果一致）
    private Color CalculateTagColor(string tagName)
    {
        if (string.IsNullOrEmpty(tagName))
            return Color.Default;

        // 使用确定性的字符求和，避免GetHashCode在不同运行时产生不同结果
        int hash = 0;
        foreach (var c in tagName)
        {
            hash = hash * 31 + c;
        }

        // 颜色列表
        var colors = new[] {
            Color.Primary, Color.Secondary, Color.Info,
            Color.Success, Color.Warning, Color.Tertiary };

        // 使用哈希值选择一个颜色
        return colors[Math.Abs(hash) % colors.Length];
    }

    #region UI Helpers
    /// <summary>
    /// 获取平台对应的图标。使用 MudBlazor 自带的图标，页面不再依赖外部 CDN 上的图标字体。
    /// </summary>
    private static string GetPlatformIcon(Platform platform) => platform switch
    {
        Platform.Windows => Icons.Custom.Brands.MicrosoftWindows,
        Platform.Android => Icons.Material.Filled.Android,
        Platform.iOS => Icons.Custom.Brands.Apple,
        Platform.Mac => Icons.Custom.Brands.Apple,
        Platform.Linux => Icons.Custom.Brands.Linux,
        _ => Icons.Material.Filled.SportsEsports
    };


    private string GetMediaIcon(TopCategory category) => category switch
    {
        TopCategory.Video => Icons.Material.Filled.SmartDisplay,
        TopCategory.Audio => Icons.Material.Filled.Mic,
        TopCategory.Picture => Icons.Material.Filled.Image,
        TopCategory.Text => Icons.Material.Filled.MenuBook,
        TopCategory.Game => Icons.Material.Filled.SportsEsports,
        _ => Icons.Material.Filled.Help
    };

    private Color GetMediaColor(TopCategory category) => MediaUIHelper.GetMediaColor(category);
    
    private string GetMediaTypeName(TopCategory category) => category switch
    {
        TopCategory.Video => "视频",
        TopCategory.Audio => "音频",
        TopCategory.Picture => "图片",
        TopCategory.Text => "文本",
        TopCategory.Game => "游戏",
        _ => "媒体"
    };

    private string GetMediaColorClass(TopCategory category) => category switch
    {
        TopCategory.Video => "primary",
        TopCategory.Audio => "secondary",
        TopCategory.Picture => "warning",
        TopCategory.Text => "tertiary",
        TopCategory.Game => "info",
        _ => "primary"
    };

    private string GetHeaderCardClass(TopCategory category)
    {
        return "card-base card-header mb-4";
    }

    #endregion

    // 格式化时长显示
    private string FormatDuration(int seconds)
    {
        if (seconds <= 0) return "未知";
        
        var timeSpan = TimeSpan.FromSeconds(seconds);
        
        if (timeSpan.TotalHours >= 1)
        {
            return $"{(int)timeSpan.TotalHours}小时{timeSpan.Minutes}分钟";
        }
        
        return $"{timeSpan.Minutes}分钟{timeSpan.Seconds}秒";
    }

    // 添加一个翻译详情的方法
    private async Task TranslateDescription()
    {
        if (_translating) return;
        if (_media is not { } media || string.IsNullOrEmpty(media.Description))
        {
            Snackbar.Add("描述为空，无法翻译", Severity.Warning);
            return;
        }

        try
        {
            var content = media.Description;
            // 提取纯文本，去除HTML标签
            string plainText = System.Text.RegularExpressions.Regex.Replace(content, "<.*?>", " ");
            
            // 如果超过一定长度，截取前一部分进行翻译
            if (plainText.Length > 8000)
            {
                var totalLength = plainText.Length;
                plainText = plainText.Substring(0, 4000) + "...";
                Snackbar.Add($"原文共{totalLength}字，仅翻译前4000字", Severity.Info);
            }
            
            _translating = true;
            
            var translatedText = await OpenaiService.Translate(plainText);
            if (media != _media) return;

            if (!string.IsNullOrEmpty(translatedText))
            {
                // 设置翻译后的内容
                media.DescriptionTranslated = "<div class=\"translated-content\">" + translatedText + "</div>";
                Snackbar.Add("描述翻译完成", Severity.Success);
            }
            else
            {
                Snackbar.Add("描述翻译失败，未获取到翻译结果", Severity.Error);
            }
        }
        catch (Exception ex)
        {
            Snackbar.Add($"描述翻译失败: {ex.Message}", Severity.Error);
        }
        finally
        {
            _translating = false;
            StateHasChanged();
        }
    }

    private void OpenDatePicker(string fieldName)
    {
        _dateFieldName = fieldName;
        
        if (fieldName == "StoreDate")
        {
            _datePickerTitle = "修改入库日期";
            _selectedDate = _media.StoreDate;
        }
        else if (fieldName == "ReleaseDate")
        {
            _datePickerTitle = "修改发行日期";
            _selectedDate = _media.ReleaseDate;
        }
        
        _isDatePickerVisible = true;
    }

    private void CloseDatePicker()
    {
        _isDatePickerVisible = false;
    }

    private void SaveSelectedDate()
    {
        if (_dateFieldName == "StoreDate")
        {
            _media.StoreDate = _selectedDate;
        }
        else if (_dateFieldName == "ReleaseDate")
        {
            _media.ReleaseDate = _selectedDate;
        }
        
        CloseDatePicker();
    }

    // 进入编辑模式
    private void EnterEditMode()
    {
        _isEditMode = true;
        _justAdded = false;
    }

    // 取消编辑模式，丢弃所有未保存的变更
    private async Task CancelEditMode()
    {
        _isEditMode = false;
        _saveError = null;
        _descriptionEditor?.ExitEditMode();
        await LoadMedia();
    }

    private void CategoryChanged(Category newCategory)
    {
        if (_media == null) return;
        if (_media.Category.TopCategory != newCategory.TopCategory)
        {
            Snackbar.Add("请退出编辑后，使用分类旁的“转换类型”。", Severity.Warning);
            return;
        }
        _media.Category = newCategory;
    }

    // 打开添加链接对话框
    private void OpenAddLinkDialog()
    {
        _newLinkUrl = string.Empty;
        _isAddLinkDialogVisible = true;
    }
    
    // 关闭添加链接对话框
    private void CloseAddLinkDialog()
    {
        _isAddLinkDialogVisible = false;
    }
    
    // 添加新链接
    private void AddNewLink()
    {
        if (_media == null || string.IsNullOrWhiteSpace(_newLinkUrl)) return;
        
        try
        {
            var uri = new Uri(_newLinkUrl);
            
            // 检查是否已存在相同链接
            if (_media.Links.Any(l => l.ToString() == uri.ToString()))
            {
                Snackbar.Add("该链接已存在", Severity.Warning);
                return;
            }
            
            _media.Links.Add(uri);
            Snackbar.Add("链接已添加", Severity.Success);
            CloseAddLinkDialog();
        }
        catch
        {
            Snackbar.Add("无效的URL格式", Severity.Error);
        }
    }
    
    // 移除链接
    private void RemoveLink(Uri link)
    {
        if (_media == null || link == null) return;
        
        _media.Links.Remove(link);
        Snackbar.Add("链接已删除", Severity.Info);
    }
    
    // 验证是否为有效URL
    private bool IsValidUrl(string url)
    {
        return !string.IsNullOrWhiteSpace(url) && Uri.TryCreate(url, UriKind.Absolute, out Uri? _);
    }

    private Task OnAliasTitlesChanged(List<string> newAliasTitles)
    {
        if (_media != null)
        {
            _media.AliasTitles = newAliasTitles;
            StateHasChanged();
        }
        return Task.CompletedTask;
    }

    // 标签管理相关方法
    private Task OnTagsChanged(List<Tag> newTags)
    {
        if (_media != null)
        {
            _media.Tags = newTags;
            StateHasChanged();
        }
        return Task.CompletedTask;
    }

    // 扩展信息管理相关方法
    private Task OnInfosChanged(Dictionary<string, string> newInfos)
    {
        if (_media != null)
        {
            _media.Infos = newInfos;
            StateHasChanged();
        }
        return Task.CompletedTask;
    }

    // 描述管理相关方法
    private Task OnDescriptionChanged(string newDescription)
    {
        if (_media != null)
        {
            _media.Description = newDescription;
            StateHasChanged();
        }
        return Task.CompletedTask;
    }

    private Task OnDescriptionTranslatedChanged(string newDescriptionTranslated)
    {
        if (_media != null)
        {
            _media.DescriptionTranslated = newDescriptionTranslated;
            StateHasChanged();
        }
        return Task.CompletedTask;
    }

    #region 相关媒体管理

    /// <summary>
    /// 打开媒体选择对话框
    /// </summary>
    private async Task OpenMediaSelectorDialog()
    {
        if (_media == null) return;

        var options = new DialogOptions
        {
            CloseOnEscapeKey = true,
            MaxWidth = MaxWidth.Medium,
            FullWidth = true
        };

        var parameters = new DialogParameters<MediaSelectorDialog>
        {
            { nameof(MediaSelectorDialog.InitialSelectedMedias), _media.RelatedMedias.ToList() },
            { nameof(MediaSelectorDialog.ExcludeMediaId), _media.Id }
        };

        var dialog = await DialogService.ShowAsync<MediaSelectorDialog>("选择相关媒体", parameters, options);
        var result = await dialog.Result;

        if (!result.Canceled && result.Data is List<MediaBase> selectedMedias)
        {
            await ProcessRelatedMediasSelection(selectedMedias);
        }
    }

    /// <summary>
    /// 处理相关媒体选择结果（双向关联）
    /// </summary>
    private async Task ProcessRelatedMediasSelection(List<MediaBase> selectedMedias)
    {
        if (_media == null) return;

        try
        {
            // 找出新增的媒体（在选择中但不在当前列表中）
            var currentIds = _media.RelatedMedias.Select(m => m.Id).ToHashSet();
            var selectedIds = selectedMedias.Select(m => m.Id).ToHashSet();

            var toAdd = selectedIds.Except(currentIds).ToList();
            var toRemove = currentIds.Except(selectedIds).ToList();
            if (toAdd.Count == 0 && toRemove.Count == 0) return;
            _media.RelatedMedias = await MediaService.RunAsync(service =>
                service.UpdateRelatedMediasAsync(_media.Id, toAdd, toRemove));

            Snackbar.Add($"相关媒体已更新（添加 {toAdd.Count} 个，移除 {toRemove.Count} 个）", Severity.Success);
        }
        catch (Exception ex)
        {
            Snackbar.Add($"更新相关媒体失败: {ex.Message}", Severity.Error);
        }
    }

    /// <summary>
    /// 确认移除相关媒体
    /// </summary>
    private async Task ConfirmRemoveRelatedMedia(MediaBase relatedMedia)
    {
        var confirmed = await NineKgConfirmDialog.ShowAsync(
            DialogService,
            "移除相关媒体",
            "两个媒体之间的关联将被解除（双向），媒体本身不会被删除。",
            intent: ConfirmIntent.Destructive,
            confirmText: "移除",
            targetName: relatedMedia.Title,
            targetIcon: Icons.Material.Filled.LinkOff,
            warningLine: "可随时重新关联");

        if (confirmed)
        {
            await RemoveRelatedMedia(relatedMedia);
        }
    }

    /// <summary>
    /// 移除相关媒体（双向）
    /// </summary>
    private async Task RemoveRelatedMedia(MediaBase relatedMedia)
    {
        if (_media == null) return;

        try
        {
            _media.RelatedMedias = await MediaService.RunAsync(service =>
                service.UpdateRelatedMediasAsync(_media.Id, [], [relatedMedia.Id]));

            Snackbar.Add($"已移除相关媒体: {relatedMedia.Title}", Severity.Info);
        }
        catch (Exception ex)
        {
            Snackbar.Add($"移除相关媒体失败: {ex.Message}", Severity.Error);
        }
    }

    #endregion
}