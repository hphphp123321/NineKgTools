using Microsoft.AspNetCore.Components;
using NineKgTools.Utils;

namespace NineKgTools.Components.Medias;

public partial class DescriptionEditor : ComponentBase
{
    [Parameter] public string Description { get; set; } = string.Empty;
    [Parameter] public EventCallback<string> DescriptionChanged { get; set; }

    [Parameter] public string DescriptionTranslated { get; set; } = string.Empty;
    [Parameter] public EventCallback<string> DescriptionTranslatedChanged { get; set; }

    [Parameter] public EventCallback OnTranslateRequested { get; set; }
    [Parameter] public bool IsTranslating { get; set; }
    /// <summary>改动要随作品一起保存，所以只在作品的编辑状态下可以改。</summary>
    [Parameter] public bool IsEditable { get; set; } = true;

    private bool _isEditing;
    private bool _isTranslating;
    private string _originalDescription = string.Empty;

    // 简介来自站点页面或手工输入，渲染前只保留排版标签。按原文缓存，避免每次重绘都重新解析。
    private (string Source, MarkupString Html) _safeDescription, _safeTranslated;
    private MarkupString SafeDescription => Safe(ref _safeDescription, Description);
    private MarkupString SafeTranslated => Safe(ref _safeTranslated, DescriptionTranslated);

    private static MarkupString Safe(ref (string Source, MarkupString Html) cache, string html)
    {
        if (!ReferenceEquals(cache.Source, html) && cache.Source != html)
            cache = (html, new MarkupString(HtmlSanitizer.Sanitize(html)));
        return cache.Html;
    }

    public bool IsEditing => _isEditing;

    protected override void OnParametersSet()
    {
        _isTranslating = IsTranslating;
    }

    /// <summary>
    /// 切换编辑模式（公开方法，供外部调用）
    /// </summary>
    public void ToggleEditMode()
    {
        // 内容在输入时已经交给作品的草稿，切回预览不用再保存
        if (_isEditing) _isEditing = false;
        else StartEditing();
        // 由外面的按钮触发，参数没有变化，要自己请求重绘
        StateHasChanged();
    }

    /// <summary>
    /// 开始编辑
    /// </summary>
    private void StartEditing()
    {
        _isEditing = true;
        _originalDescription = Description;
    }

    /// <summary>
    /// 保存描述
    /// </summary>
    private async Task SaveDescription()
    {
        _isEditing = false;
        await DescriptionChanged.InvokeAsync(Description);
    }

    /// <summary>
    /// 取消编辑
    /// </summary>
    private async Task CancelEditing()
    {
        _isEditing = false;
        Description = _originalDescription; // 恢复原始内容
        // 输入时已经交给了作品的草稿，那里也要改回来。
        await DescriptionChanged.InvokeAsync(Description);
    }

    /// <summary>
    /// 描述变更事件处理
    /// </summary>
    private async Task OnDescriptionChanged()
    {
        await DescriptionChanged.InvokeAsync(Description);
    }

    /// <summary>
    /// 翻译描述变更事件处理
    /// </summary>
    private async Task OnDescriptionTranslatedChanged()
    {
        await DescriptionTranslatedChanged.InvokeAsync(DescriptionTranslated);
    }

    /// <summary>
    /// 翻译请求事件处理
    /// </summary>
    private async Task OnTranslateClicked()
    {
        await OnTranslateRequested.InvokeAsync();
    }

    /// <summary>
    /// 退出编辑模式（供外部调用）。作品刚保存或重新读取过，内容以作品的为准
    /// </summary>
    public void ExitEditMode()
    {
        _isEditing = false;
        StateHasChanged();
    }
}
