using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Components;
using MudBlazor;
using NineKgTools.Components.Common;
using NineKgTools.Components.Medias;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.AI;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Media.QueryParameters;
using NineKgTools.Utils;
using Serilog;

namespace NineKgTools.Pages.Creators;

public partial class CreatorPage : ComponentBase
{
    [Parameter] public int Id { get; set; }

    [Inject] ScopedOperation<CreatorService> CreatorService { get; set; }
    [Inject] ISnackbar Snackbar { get; set; }
    [Inject] IDialogService DialogService { get; set; }
    [Inject] OpenaiService OpenaiService { get; set; }
    [Inject] Config AppConfig { get; set; }

    private string _name = string.Empty;
    private List<string> _aliasNames = new();
    private string _description = string.Empty;
    private string _descriptionTranslated = string.Empty;
    private List<CreatorType> _types = new();
    private ImageSelection? _avatar;
    private Creator? _shown; // 页面上次读取或保存时的内容，保存时只写和它不同的
    private List<MediaBase> _associatedMedias = new();

    // 关联作品是选好就保存的，不算在内。头像只看有没有换过，不比较图片内容。
    private readonly SavedContent _saved = new();
    private object GetContent() => new
    {
        _aliasNames, _description, _descriptionTranslated, Types = _types.Order(), Avatar = _avatar == null ? 0 : RuntimeHelpers.GetHashCode(_avatar.Image)
    };

    // MediaShownView 组件引用（用于刷新关联作品列表）
    private MediaShownView? _mediaShownView;

    // 初始查询参数（用于MediaShownView）
    private MediaQueryParameters _initialParams = new();

    // UI状态控制
    private bool _saveProcessing = false;
    private bool _isLoading = false;
    private bool _isOriginalExpanded = true;
    private bool _isTranslatedExpanded = false;
    private bool _translating = false;
    private bool _translatingName = false;

    private int _shownId; // 页面上是哪一个人物的资料

    // 从一个人物跳到另一个时还是同一个页面，编号变了要重新读取，不然会把前一个的资料存到后一个上。
    protected override async Task OnParametersSetAsync()
    {
        if (_shownId == Id) return;
        _shownId = Id;
        _isLoading = true;
        _name = string.Empty;
        await GetCreator();
    }

    /// <summary>
    /// 获取Creator信息
    /// </summary>
    private async Task GetCreator()
    {
        var id = _shownId;
        var creator = await CreatorService.RunAsync(service => service.GetCreatorAsync(id));
        var medias = await CreatorService.RunAsync(service => service.GetCreatorMediasAsync(id));
        if (id != _shownId) return; // 读取期间又换成了另一个
        _isLoading = false;
        _shown = creator;
        if (creator == null)
        {
            return;
        }

        _name = creator.Name;
        _aliasNames = new List<string>(creator.AliasNames);
        _description = creator.Description ?? string.Empty;
        _descriptionTranslated = creator.DescriptionTranslated ?? string.Empty;
        _types = [.. creator.Types];
        _avatar = creator.Avatar is { } avatar ? new ImageSelection(avatar, avatar.GetImageUrl()) : null;
        _saved.Remember(GetContent());

        _associatedMedias = medias;

        // 设置初始查询参数：筛选该创作者的媒体
        // 注意：这需要MediaFilterSpecification中有正确的CreatorId筛选逻辑
        _initialParams = new MediaQueryParameters
        {
            CreatorId = creator.Id,
            SortOption = MediaSortOption.ReleaseDateDesc
        };
    }

    /// <summary>
    /// AI翻译描述功能
    /// </summary>
    private async Task TranslateDescription()
    {
        if (string.IsNullOrEmpty(_description))
        {
            Snackbar.Add("原文描述为空，无法进行翻译", Severity.Warning);
            return;
        }

        try
        {
            _translating = true;

            var id = _shownId;
            var translatedText = await OpenaiService.Translate(_description);
            if (id != _shownId) return; // 等翻译时换成了另一个

            if (!string.IsNullOrEmpty(translatedText))
            {
                _descriptionTranslated = translatedText;
                Snackbar.Add("描述翻译完成", Severity.Success);
            }
            else
            {
                Snackbar.Add("翻译失败，请稍后重试", Severity.Error);
            }
        }
        catch (Exception ex)
        {
            Snackbar.Add($"翻译出错: {ex.Message}", Severity.Error);
        }
        finally
        {
            _translating = false;
        }
    }

    /// <summary>
    /// AI翻译姓名功能
    /// </summary>
    private async Task TranslateName()
    {
        if (string.IsNullOrEmpty(_name))
        {
            Snackbar.Add("原文姓名为空，无法进行翻译", Severity.Warning);
            return;
        }

        try
        {
            _translatingName = true;

            var id = _shownId;
            var translatedText = await OpenaiService.Translate(_name);
            if (id != _shownId) return;

            if (!string.IsNullOrEmpty(translatedText))
            {
                _aliasNames.Add(translatedText);
                Snackbar.Add("姓名翻译完成并已添加到别名中", Severity.Success);
            }
            else
            {
                Snackbar.Add("翻译失败，请稍后重试", Severity.Error);
            }
        }
        catch (Exception ex)
        {
            Snackbar.Add($"翻译出错: {ex.Message}", Severity.Error);
        }
        finally
        {
            _translatingName = false;
        }
    }

    private async Task OnAliasNamesChanged(List<string> newAliasNames)
    {
        _aliasNames = newAliasNames;
        StateHasChanged();
    }

    /// <summary>
    /// 保存Creator信息
    /// </summary>
    private async Task SaveCreator()
    {
        if (_saveProcessing || _shown is not { } shown) return;
        _saveProcessing = true;
        try
        {
            await Task.Yield(); // 先把表单锁住再保存
            var creator = new Creator
            {
                Id = _shownId,
                Name = _name,
                AliasNames = [.. _aliasNames],
                Description = _description,
                DescriptionTranslated = _descriptionTranslated,
                Types = [.. _types],
                Avatar = _avatar?.Image
            };
            await _saved.SaveAsync(GetContent(), () => CreatorService.RunAsync(service => service.FindAndUpdateCreatorAsync(creator, shown)));
            _shown = creator;
            Snackbar.Add("保存成功", Severity.Success);
            // 保存期间又有改动时（例如先前开始的翻译才返回）留着接着编辑，不能被重新读取的内容盖掉
            if (!_saved.Differs(GetContent())) await GetCreator();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "保存人物资料失败，编号 {Id}", Id);
            Snackbar.Add(ex is MediaConflictException ? ex.Message : "保存失败，请稍后重试。", Severity.Error);
        }
        finally
        {
            _saveProcessing = false;
        }
    }

    /// <summary>
    /// 打开媒体选择对话框，管理关联作品
    /// </summary>
    private async Task OpenMediaSelectorDialog()
    {
        var options = new DialogOptions
        {
            CloseOnEscapeKey = true,
            MaxWidth = MaxWidth.Large,
            FullWidth = true
        };

        var parameters = new DialogParameters<MediaSelectorDialog>
        {
            { nameof(MediaSelectorDialog.InitialSelectedMedias), _associatedMedias.ToList() }
        };

        var (id, before) = (_shownId, _associatedMedias.Select(m => m.Id).ToArray());
        var dialog = await DialogService.ShowAsync<MediaSelectorDialog>("选择关联作品", parameters, options);
        var result = await dialog.Result;

        if (id == _shownId && !result.Canceled && result.Data is List<MediaBase> selectedMedias)
        {
            try
            {
                // 只提交这次加入和移除的。打开页面之后新入库的作品不在名单里，不能跟着去掉。
                var after = selectedMedias.Select(m => m.Id).ToArray();
                await CreatorService.RunAsync(service => service.UpdateCreatorMediasAsync(id, [.. after.Except(before)], [.. before.Except(after)]));
                var medias = await CreatorService.RunAsync(service => service.GetCreatorMediasAsync(id));
                if (id != _shownId) return;
                _associatedMedias = medias;
                Snackbar.Add("关联作品已更新", Severity.Success);
                if (_mediaShownView != null)
                    await _mediaShownView.Refresh();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "更新人物的关联作品失败，编号 {Id}", id);
                Snackbar.Add(ex is MediaConflictException ? ex.Message : "关联作品没有更新成功，请稍后重试。", Severity.Error);
            }
        }
    }

    /// <summary>
    /// 打开上传头像对话框
    /// </summary>
    private async Task OpenUploadDialog()
    {
        var id = _shownId;
        var selection = await ImageUploadDialog.SelectAsync(DialogService, "上传人物头像");
        if (selection == null || id != _shownId) return;
        _avatar = selection;
        Snackbar.Add("头像已更新，请保存更改", Severity.Success);
    }

    private string GetAvatarUrl() => _avatar?.PreviewUrl ?? StaticStrings.ImageNotFound;

    /// <summary>
    /// 监控原始描述面板状态变化
    /// </summary>
    private void OnOriginalExpandedChanged(bool value)
    {
        _isOriginalExpanded = value;
        if (value && _isTranslatedExpanded)
        {
            _isTranslatedExpanded = false;
        }
    }

    /// <summary>
    /// 监控翻译描述面板状态变化
    /// </summary>
    private void OnTranslatedExpandedChanged(bool value)
    {
        _isTranslatedExpanded = value;
        if (value && _isOriginalExpanded)
        {
            _isOriginalExpanded = false;
        }
    }

    private void RemoveType(CreatorType type)
    {
        _types.Remove(type);
    }

    private void AddType(CreatorType type)
    {
        if (!_types.Contains(type))
            _types.Add(type);
    }

    private IEnumerable<CreatorType> GetAvailableTypes()
    {
        return Enum.GetValues<CreatorType>().Where(t => !_types.Contains(t));
    }

    /// <summary>
    /// 获取CreatorType的中文显示名称
    /// </summary>
    private string GetCreatorTypeDisplayName(CreatorType type)
    {
        return type switch
        {
            CreatorType.Author => "作者",
            CreatorType.Illustrator => "画师",
            CreatorType.Musician => "音乐",
            CreatorType.ScreenWriter => "编剧",
            CreatorType.VoiceActor => "声优",
            CreatorType.Director => "导演",
            CreatorType.Actor => "演员",
            _ => type.ToString()
        };
    }

    /// <summary>
    /// 获取CreatorType的图标
    /// </summary>
    private string GetCreatorTypeIcon(CreatorType type)
    {
        return type switch
        {
            CreatorType.Author => Icons.Material.Filled.Person,
            CreatorType.Illustrator => Icons.Material.Filled.Brush,
            CreatorType.Musician => Icons.Material.Filled.MusicNote,
            CreatorType.ScreenWriter => Icons.Material.Filled.Edit,
            CreatorType.VoiceActor => Icons.Material.Filled.RecordVoiceOver,
            CreatorType.Director => Icons.Material.Filled.MovieFilter,
            CreatorType.Actor => Icons.Material.Filled.TheaterComedy,
            _ => Icons.Material.Filled.Person
        };
    }

    /// <summary>
    /// 获取CreatorType的颜色
    /// </summary>
    private Color GetCreatorTypeColor(CreatorType type)
    {
        return type switch
        {
            CreatorType.Author => Color.Primary,
            CreatorType.Illustrator => Color.Secondary,
            CreatorType.Musician => Color.Tertiary,
            CreatorType.ScreenWriter => Color.Info,
            CreatorType.VoiceActor => Color.Success,
            CreatorType.Director => Color.Warning,
            CreatorType.Actor => Color.Error,
            _ => Color.Default
        };
    }


}