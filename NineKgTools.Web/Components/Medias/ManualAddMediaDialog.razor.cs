using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Media;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using MudBlazor;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Files;
using NineKgTools.Utils;
using Serilog;

namespace NineKgTools.Components.Medias;

/// <summary>
/// 手动添加媒体对话框（v2 改版）。
///
/// 交互要点：
/// - Hero 横幅显示文件名 / 路径 / 文件-夹标识，会随所选顶层分类变色（primary→success→warning...）。
/// - 核心字段：Title + TopCategory。用户可只填这两项就提交，原流程不变。
/// - 手风琴"填更多信息（可选）"：子分类、简介、评分。任何一个被填都会：
///     · 提交按钮从"入库并补资料"变"入库"
///     · 通过 <see cref="ManualAddMediaResult"/> 的 <c>FullyFilled=true</c> 通知调用方跳过 ?edit=true
/// - 错误消息脱敏（反模式 #3）：详细异常写 Serilog，用户只看到"入库失败，请稍后重试"。
///
/// 对话框成功关闭时通过 DialogResult 返回 <see cref="ManualAddMediaResult"/>。调用方根据 FullyFilled
/// 决定是否附加 ?edit=true。
/// </summary>
public partial class ManualAddMediaDialog : ComponentBase
{
    [CascadingParameter] private IMudDialogInstance MudDialog { get; set; } = null!;

    [Parameter, EditorRequired] public ManualAddTarget Target { get; set; } = null!;
    private MediaSource Source { get; set; } = null!;

    [Inject] private ScopedOperation<FilesService> FilesService { get; set; } = null!;
    [Inject] private ISnackbar Snackbar { get; set; } = null!;
    [Inject] private IJSRuntime JsRuntime { get; set; } = null!;
    [Inject] private StorageProbe Storage { get; set; } = null!;

    // 核心字段
    private string _title = string.Empty;
    private TopCategory? _selectedTopCategory;
    private bool _isSaving;
    private string? _errorMessage;
    private string? _sourceKindHint;

    // 选填字段（手风琴）
    private bool _optionalExpanded;
    private Category? _selectedSubCategory;
    private string _summary = string.Empty;
    private int _ratingInt; // MudRating 用 int，保存时转 float

    /// <summary>类型选择器可选项：五个有效 TopCategory，不含 Unknown。</summary>
    private static readonly TopCategory[] _topCategoryOptions =
    [
        TopCategory.Video, TopCategory.Audio, TopCategory.Picture,
        TopCategory.Text, TopCategory.Game
    ];

    /// <summary>当前 TopCategory 下可选的具体分类列表（随选择动态变化）。</summary>
    private List<Category> _availableSubCategories = new();

    private bool CanSubmit =>
        !string.IsNullOrWhiteSpace(_title) && _selectedTopCategory.HasValue && !_isSaving;

    private bool HasOptionalContent =>
        _selectedSubCategory is not null ||
        !string.IsNullOrWhiteSpace(_summary) ||
        _ratingInt > 0;

    private int OptionalFilledCount =>
        (_selectedSubCategory is not null ? 1 : 0) +
        (!string.IsNullOrWhiteSpace(_summary) ? 1 : 0) +
        (_ratingInt > 0 ? 1 : 0);

    private string ConfirmButtonText =>
        HasOptionalContent ? "入库" : "入库并补资料";

    // Hero 色跟随 —— 未选类型时给中性 default，避免强行染色
    private string IntentSuffix => _selectedTopCategory switch
    {
        TopCategory.Video => "primary",
        TopCategory.Audio => "secondary",
        TopCategory.Picture => "warning",
        TopCategory.Text => "tertiary",
        TopCategory.Game => "info",
        _ => "default"
    };

    private Color SelectedColor => _selectedTopCategory.HasValue
        ? MediaUIHelper.GetMediaColor(_selectedTopCategory.Value)
        : Color.Default;

    private string HeroIcon => _selectedTopCategory.HasValue
        ? MediaUIHelper.GetCategoryIcon(_selectedTopCategory.Value)
        : (Source.IsFolder
            ? Icons.Material.Filled.FolderOpen
            : Icons.Material.Filled.InsertDriveFile);

    private string FrameCssClass => $"nk-dialog-frame nk-dialog-frame--{IntentSuffix} manual-add-frame";
    private string HeroCssClass => $"nk-dialog-hero nk-dialog-hero--{IntentSuffix} manual-add-hero";

    protected override void OnInitialized()
    {
        Source = Target.Source;
        // 预填标题为文件名（不含扩展名）
        _title = Path.GetFileNameWithoutExtension(Source.FullPath);
        if (string.IsNullOrWhiteSpace(_title))
            _title = Source.GetFileName();

        // 预选 TopCategory：若源的 PossibleTopCategory 是 Unknown 则不预选
        _selectedTopCategory = Source.PossibleTopCategory == TopCategory.Unknown
            ? null
            : Source.PossibleTopCategory;

        RefreshSubCategories();
    }

    protected override async Task OnInitializedAsync() =>
        _sourceKindHint = (await Storage.ReadAsync(Source.FullPath, ReadSourceKindHint)).Value;

    private void SelectTopCategory(TopCategory category)
    {
        if (_isSaving) return;

        if (_selectedTopCategory != category)
        {
            _selectedTopCategory = category;
            // 切换顶层分类后，原来的子分类选择可能已不属于新类型，清掉
            _selectedSubCategory = null;
            RefreshSubCategories();
        }
    }

    private void RefreshSubCategories()
    {
        if (_selectedTopCategory is null)
        {
            _availableSubCategories = new List<Category>();
            return;
        }

        _availableSubCategories = StaticCategories.CategoryList
            .Where(c => c.TopCategory == _selectedTopCategory.Value
                        && c.TopCategory != TopCategory.Unknown)
            .OrderBy(c => c.Id)
            .ToList();
    }

    private string? ReadSourceKindHint()
    {
        try
        {
            if (Source.IsFolder)
            {
                // 同级 top-level 项数（不递归，保证 UI 快）
                var count = new DirectoryInfo(Source.FullPath).GetFileSystemInfos().Length;
                return count > 0 ? $"{count} 个条目" : null;
            }

            var ext = Path.GetExtension(Source.FullPath);
            return string.IsNullOrEmpty(ext) ? null : ext.TrimStart('.').ToLowerInvariant();
        }
        catch
        {
            // 读取失败（权限/路径不存在）时静默 —— 只是 Hero 上的装饰 chip
            return null;
        }
    }

    private void Cancel()
    {
        if (_isSaving) return;
        MudDialog.Cancel();
    }

    private async Task CopyPathAsync()
    {
        try
        {
            await JsRuntime.InvokeVoidAsync("navigator.clipboard.writeText", Source.FullPath);
            Snackbar.Add("路径已复制", Severity.Info);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "复制路径失败 Path={Path}", Source.FullPath);
            Snackbar.Add("复制失败，请手动选取", Severity.Warning);
        }
    }

    private async Task OnPathKeyDown(KeyboardEventArgs e)
    {
        if (e.Key is "Enter" or " " or "Spacebar")
            await CopyPathAsync();
    }

    private async Task CreateAsync()
    {
        if (!CanSubmit) return;

        _errorMessage = null;
        _isSaving = true;
        StateHasChanged();

        try
        {
            var draft = Target.CreateDraft(_title, _selectedTopCategory!.Value, _selectedSubCategory, _summary, _ratingInt);
            var id = await FilesService.RunAsync(service => service.CommitAsync(draft));
            Log.Information("手动创建媒体成功: Id={Id}, Title={Title}", id, draft.Preview.Title);
            MudDialog.Close(DialogResult.Ok(new ManualAddMediaResult(id, HasOptionalContent)));
        }
        catch (Exception ex)
        {
            Log.Error(ex, "手动创建媒体失败: SourcePath={Path}", Source.FullPath);
            _errorMessage = ex is MediaConflictException ? ex.Message : "入库失败，请稍后重试。";
            _isSaving = false;
            StateHasChanged();
        }
    }

    private static string GetTopCategoryName(TopCategory category) => category switch
    {
        TopCategory.Video => "视频",
        TopCategory.Audio => "音频",
        TopCategory.Picture => "图片",
        TopCategory.Text => "文本",
        TopCategory.Game => "游戏",
        _ => "未知"
    };
}

/// <summary>
/// 手动添加媒体对话框成功时返回的结果。
/// </summary>
/// <param name="MediaId">新建媒体的 Id。</param>
/// <param name="FullyFilled">
/// 用户是否在对话框里展开手风琴并至少填了一个选填字段。
/// 为 true 时调用方应直接跳转 <c>/media/{id}</c>，不附加 <c>?edit=true</c>，避免立即进入编辑态打断流程。
/// </param>
public record ManualAddMediaResult(int MediaId, bool FullyFilled);
