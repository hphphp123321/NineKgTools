using Microsoft.AspNetCore.Components;
using MudBlazor;
using NineKgTools.Components.Common;
using NineKgTools.Core.Models.Tags;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Tags;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Services.Media.QueryParameters;
using Serilog;

namespace NineKgTools.Pages.Tags;

public partial class TagPage : ComponentBase
{
    [Parameter] public int TagId { get; set; }

    [Inject] private ScopedOperation<TagService> TagService { get; set; } = null!;
    [Inject] private ISnackbar Snackbar { get; set; } = null!;
    [Inject] private NavigationManager Navigation { get; set; } = null!;

    private Tag? _tag;
    private Tag? _shown; // 页面上次读取或保存时的内容，保存时只写和它不同的
    private bool _isLoading = true;
    private bool _saveProcessing = false;
    private readonly SavedContent _saved = new();
    private object GetContent() => new { _tag!.Name, Description = _tag.Description ?? "" };

    // 初始查询参数（用于MediaShownView）
    private MediaQueryParameters _initialParams = new();

    protected override async Task OnParametersSetAsync()
    {
        await LoadTagData();
    }

    /// <summary>
    /// 加载标签数据
    /// </summary>
    private async Task LoadTagData()
    {
        var id = TagId;
        try
        {
            _isLoading = true;
            StateHasChanged();

            // 使用 Task.Run 避免阻塞 UI 线程
            var tag = await Task.Run(() => TagService.Run(service => service.GetTagById(id)));
            if (id != TagId) return; // 读取期间又换成了另一个，由那一次读取来显示
            (_tag, _shown) = (tag, tag?.Copy());

            if (_tag == null)
            {
                Log.Warning("未找到ID为 {TagId} 的标签", TagId);
            }
            else
            {
                _saved.Remember(GetContent());

                // 设置初始查询参数：筛选该标签的媒体
                _initialParams = new MediaQueryParameters
                {
                    TagNames = new List<string> { _tag.Name },
                    SortOption = MediaSortOption.StoreDateDesc
                };
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "加载标签 {TagId} 数据时发生错误", TagId);
            Snackbar.Add("加载标签数据失败", Severity.Error);
        }
        finally
        {
            if (id == TagId) _isLoading = false;
            StateHasChanged();
        }
    }

    /// <summary>
    /// 保存标签修改
    /// </summary>
    private async Task SaveTag()
    {
        if (_tag == null || _shown is not { } shown) return;

        _saveProcessing = true;

        try
        {
            // 验证标签名称不能为空
            if (string.IsNullOrWhiteSpace(_tag.Name))
            {
                Snackbar.Add("标签名称不能为空", Severity.Warning);
                return;
            }

            // 更新标签信息
            var edited = _tag.Copy();
            await _saved.SaveAsync(GetContent(), () => UntilWritten.RunAsync(written => TagService.RunAsync(service => service.UpdateTagAsync(edited, shown, written))));
            _shown = edited;

            Snackbar.Add("标签保存成功", Severity.Success);
            Log.Information("标签 {TagName} 保存成功", _tag.Name);

            // 更新查询参数
            _initialParams = new MediaQueryParameters
            {
                TagNames = new List<string> { _tag.Name },
                SortOption = MediaSortOption.StoreDateDesc
            };
        }
        catch (Exception ex)
        {
            Log.Error(ex, "保存标签 {TagId} 时发生错误", _tag.Id);
            Snackbar.Add(ex is MediaConflictException ? ex.Message : "保存标签失败", Severity.Error);
        }
        finally
        {
            _saveProcessing = false;
            StateHasChanged();
        }
    }
}

