using System.Net;
using Microsoft.AspNetCore.Identity;
using NineKgTools.Core.Models.Auth;
using NineKgTools.Core.Hosting;
using NineKgTools.Core.Services.Configs;
using NineKgTools.HostFiles;
using MudBlazor.Services;
using Hangfire;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.RateLimiting;
using System.Threading.RateLimiting;
using NineKgTools.Controllers;
using Microsoft.AspNetCore.Components.Authorization;
using MudBlazor;
using NineKgTools;
using NineKgTools.Auth;
using NineKgTools.Components.Common;
using Serilog;

// dotnet run 的工作目录是 Web 项目，源码运行与发布运行各有一个明确的配置目录。
var configDirectory = File.Exists("NineKgTools.Web.csproj") ? Path.Combine("..", "Config") : "Config";
ConfigStore store;
try
{
    store = await ConfigStore.OpenAsync(configDirectory);
}
catch (Exception ex) when (ex is InvalidDataException or IOException)
{
    // 需要用户改配置或权限，只打印说明，不输出堆栈。
    Console.Error.WriteLine(ex.Message);
    return 1;
}
var config = store.Current;
var logger = AppBootstrap.ConfigureLogger(config);

var builder = WebApplication.CreateBuilder(args);
builder.Host.UseSerilog();
builder.Host.UseDefaultServiceProvider(options =>
{
    options.ValidateScopes = true;
    options.ValidateOnBuild = true;
});

// 配置端口等信息
builder.WebHost.ConfigureKestrel(serverOptions =>
{
    serverOptions.Listen(IPAddress.Parse(config.App.WebHost), config.App.WebPort);
});

// 注册 Config / Logger / MediaDbContext / 业务服务
AppBootstrap.ConfigureCoreServices(builder.Services, store, logger);

builder.Services.AddTaskWorkers("NineKgTools", config.Tasks);

builder.Services.AddControllers();

// 登录 Cookie 的加密密钥随数据库目录保存。重建容器或重装程序后，已登录的浏览器不必重新登录。
builder.Services.AddDataProtection()
    .SetApplicationName("NineKgTools")
    .PersistKeysToFileSystem(new DirectoryInfo(
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(config.Database.Path))!, "keys")));

// 系统只有一个账号。按来源地址限制登录尝试的频率，反向代理后的访问者共用同一额度。
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy(AuthController.LoginRateLimit, http => RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) }));
});

builder.Services.AddFileExplorer();

// 添加认证服务
builder.Services.AddScoped<IPasswordHasher<User>, PasswordHasher<User>>();
builder.Services.AddScoped<UserInitializationService>();
builder.Services.AddScoped<AuthService>();
builder.Services.AddScoped<NineKgTools.Components.Medias.IdentificationDialogService>();
builder.Services.AddScoped<NineKgTools.Components.Medias.ManualAddMediaHelper>();
builder.Services.AddScoped<AuthenticationStateProvider, CookieAuthenticationStateProvider>();
builder.Services.AddAuthorizationCore();

// 配置Cookie认证
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = "NineKgTools.Auth";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.LoginPath = "/login";
        options.LogoutPath = "/api/auth/logout";
        options.ExpireTimeSpan = TimeSpan.FromDays(1); // 默认1天
        options.SlidingExpiration = true;

        // 密钥落盘之后，Cookie 不会再因为重启或重建容器而失效，所以要自己核对它是否仍然有效：
        // 改过密码或用户名、账号被重建之后，此前在其他浏览器登录的会话一并作废。
        options.Events.OnValidatePrincipal = async context =>
        {
            var auth = context.HttpContext.RequestServices.GetRequiredService<AuthService>();
            if (context.Principal != null && await auth.IsSessionCurrentAsync(context.Principal)) return;
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        };

        // API请求未认证时返回401，而不是重定向到登录页
        options.Events.OnRedirectToLogin = context =>
        {
            if (context.Request.Path.StartsWithSegments("/api"))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Task.CompletedTask;
            }
            context.Response.Redirect(context.RedirectUri);
            return Task.CompletedTask;
        };
    });

// 添加MudBlazor服务到容器
builder.Services.AddMudServices(config =>
{
    config.SnackbarConfiguration.PositionClass = Defaults.Classes.Position.TopCenter;
    config.SnackbarConfiguration.PreventDuplicates = true;
    config.SnackbarConfiguration.NewestOnTop = false;
    config.SnackbarConfiguration.VisibleStateDuration = 3000;
    config.SnackbarConfiguration.HideTransitionDuration = 500;
    config.SnackbarConfiguration.ShowTransitionDuration = 500;
    config.SnackbarConfiguration.SnackbarVariant = Variant.Filled;
});
builder.Services.AddScoped<ISnackbar, AppSnackbar>();
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

// Health check 端点，用于 Docker / K8s / 反向代理探测存活
//   - /healthz       基础存活探针，无依赖检查，永远返回 Healthy（除非整个进程挂了）
//   - 想加更细的就绪探针（如 SQLite 可连）后续在这里 .AddCheck<...>()
builder.Services.AddHealthChecks();

var app = builder.Build();

// =====================================================================================================
// 配置 HTTP 请求管道
// =====================================================================================================

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}

app.UseHttpsRedirection();

// 配置静态文件中间件
app.UseStaticFiles();

app.UseAntiforgery();

// 认证和授权中间件
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

// 控制器路由必须在 Blazor 组件之前
app.MapControllers();

// 健康检查端点 — 必须可匿名访问（在 UseAuthentication 之后映射，但端点本身不要求 [Authorize]）
// 容器/反代/监控以 GET /healthz 探测；返回 "Healthy" + HTTP 200 即视为存活
app.MapHealthChecks("/healthz").AllowAnonymous();

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

// 任务面板与应用共用登录。清空 Hangfire 默认的“仅本机请求”过滤器，统一由端点授权判断，
// 这样反向代理后的访问者不会被当成本机，远程登录的管理员也能打开面板。
app.MapHangfireDashboard("/hangfire", new DashboardOptions { Authorization = [] }).RequireAuthorization();

// 数据库 schema 迁移 + Core 业务初始化（标签/分类/收藏夹/媒体源/向量库等）
// 全部分支逻辑见 NineKgTools.Core.Hosting.AppBootstrap.RunStartupAsync 与 MediaDbContextMigrator.EnsureSchemaAsync
await AppBootstrap.RunStartupAsync(app.Services);

// Web 端独有：初始化默认用户（认证服务）
using (var scope = app.Services.CreateScope())
{
    var userInitService = scope.ServiceProvider.GetRequiredService<UserInitializationService>();
    await userInitService.InitializeDefaultUserAsync();
}


app.Lifetime.ApplicationStarted.Register(async void () =>
{
    // 停机回调按注册的逆序执行。等队列启动后再登记，让监控先停止投递。
    app.Lifetime.ApplicationStopping.Register(() => AppBootstrap.StopFolderMonitors(app.Services));
    try
    {
        await AppBootstrap.RunAfterStartupAsync(app.Services);

        Log.Information("网页服务运行在 {WebHost}:{WebPort}", config.App.WebHost, config.App.WebPort);
        Log.Information("应用已启动...");
    }
    catch (Exception e)
    {
        Log.Error(e, "应用启动失败");
    }
});

app.Lifetime.ApplicationStopped.Register(Log.CloseAndFlush);

app.Run();
return 0;
