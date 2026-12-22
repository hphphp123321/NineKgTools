using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using NineKgTools.Utils;

namespace NineKgTools.Pages.Auth;

public partial class Login
{
    [Inject] private NavigationManager NavigationManager { get; set; } = null!;
    [Inject] private IJSRuntime JsRuntime { get; set; } = null!;

    [SupplyParameterFromQuery]
    [Parameter]
    public string? ReturnUrl { get; set; }

    private ElementReference _form;
    private bool _rememberMe;
    private bool _isPasswordVisible;
    private bool _isLoading;
    private string? _errorMessage;

    private async Task HandleLoginAsync()
    {
        if (_isLoading) return;
        _isLoading = true;
        _errorMessage = null;

        try
        {
            // 由浏览器发出请求，登录 Cookie 才会存进浏览器
            var result = await JsRuntime.InvokeAsync<LoginResult>("authInterop.login", _form, _rememberMe);
            if (result.Success)
            {
                // ReturnUrl 来自地址栏，只接受站内路径。页面跳转前保持“登录中”，避免重复提交。
                NavigationManager.NavigateTo(LocalUrl.IsLocal(ReturnUrl) ? ReturnUrl! : "/", true);
                return;
            }

            _errorMessage = result.Status switch
            {
                0 => "请输入用户名和密码",
                401 => "用户名或密码错误，请重新输入",
                429 => "尝试次数过多，请稍后再试",
                _ => "登录遇到问题，请稍后重试"
            };
        }
        catch (JSException)
        {
            _errorMessage = "无法连接服务器，请检查网络后重试";
        }

        _isLoading = false;
    }

    private record LoginResult(bool Success, int Status);
}
