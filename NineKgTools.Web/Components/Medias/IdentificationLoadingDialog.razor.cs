using Microsoft.AspNetCore.Components;
using MudBlazor;
using NineKgTools.Core.Models.Tasks;

namespace NineKgTools.Components.Medias;

public partial class IdentificationLoadingDialog : ComponentBase
{
    /// <summary>
    /// 进度百分比 (0-100)
    /// </summary>
    [Parameter]
    public double Progress { get; set; } = 0;

    /// <summary>
    /// 当前消息
    /// </summary>
    [Parameter]
    public string Message { get; set; } = "正在准备...";

    /// <summary>
    /// 当前处理项
    /// </summary>
    [Parameter]
    public string? CurrentItem { get; set; }

    /// <summary>
    /// 取消回调
    /// </summary>
    [Parameter]
    public EventCallback OnCancel { get; set; }

    /// <summary>
    /// 处理统一的进度条目
    /// </summary>
    /// <param name="entry">进度条目</param>
    public void HandleProgress(TaskLogEntry entry)
    {
        Progress = entry.Progress ?? Progress;
        if (!string.IsNullOrEmpty(entry.Message))
            Message = entry.Message;
        if (!string.IsNullOrEmpty(entry.CurrentItem))
            CurrentItem = entry.CurrentItem;
        InvokeAsync(StateHasChanged);
    }

    private bool _cancelRequested;

    // 等待识别退出后统一关闭，避免用户再次操作尚未结束的请求。
    private async Task HandleCancel()
    {
        if (_cancelRequested) return;
        _cancelRequested = true;
        await OnCancel.InvokeAsync();
    }
}
