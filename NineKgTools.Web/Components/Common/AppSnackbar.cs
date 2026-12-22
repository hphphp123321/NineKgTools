using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Options;
using MudBlazor;

namespace NineKgTools.Components.Common;

/// <summary>弹出提示：报错停到用户关闭，警告和带操作按钮的提示停久一些，其余按默认时长消失。</summary>
public sealed class AppSnackbar(NavigationManager navigation, IOptions<SnackbarConfiguration> configuration)
    : SnackbarService(navigation, configuration), ISnackbar
{
    Snackbar? ISnackbar.Add(string message, Severity severity, Action<SnackbarOptions>? configure, string? key) =>
        Add(message, severity, options =>
        {
            configure?.Invoke(options);
            if (severity == Severity.Error) options.RequireInteraction = true;
            else if (severity == Severity.Warning || options.Action != null) options.VisibleStateDuration = 8000;
        }, key);
}
