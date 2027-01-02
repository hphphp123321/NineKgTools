using AngleSharp.Dom;
using Bunit;
using Hangfire;
using Hangfire.Common;
using Hangfire.MemoryStorage;
using Hangfire.States;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.AspNetCore.Components.Server.ProtectedBrowserStorage;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using MudBlazor;
using MudBlazor.Services;
using NineKgTools.Components.Common;
using NineKgTools.Components.FileExplorer;
using NineKgTools.Components.Medias;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Hosting;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Logger;
using NineKgTools.HostFiles;

namespace NineKgTools.Web.Tests;

/// <summary>在内存里渲染页面和对话框，不需要浏览器。每个测试独占演示库副本、配置、文件夹、浏览器存储和任务队列。</summary>
public abstract class WebTest : BunitContext, IAsyncLifetime
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("ninekg-web-");
    private string DatabasePath => Path.Combine(_root.FullName, "library.db");

    protected BrowserStore Browser { get; } = new();
    protected JobQueue Jobs { get; } = new();
    protected PageNavigation Navigation { get; }
    protected ConfigStore Settings { get; private set; } = null!;

    protected WebTest() => Navigation = new PageNavigation(this);

    /// <summary>配置文件现在的内容。可能正在保存，Windows 上普通方式打开着的文件换不掉，会让那次保存失败。</summary>
    protected string SavedConfig
    {
        get
        {
            if (!File.Exists(Settings.ConfigPath)) return "";
            using var reader = new StreamReader(new FileStream(Settings.ConfigPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            return reader.ReadToEnd();
        }
    }

    // 和 MainLayout 一样，菜单、提示和对话框渲染在页面之外的这两个组件里
    protected IRenderedComponent<MudPopoverProvider> Popovers { get; private set; } = null!;
    protected IRenderedComponent<MudDialogProvider> Dialogs { get; private set; } = null!;
    protected ISnackbar Toasts => Services.GetRequiredService<ISnackbar>();

    /// <summary>选择框读取或检查一个路径之前先执行它，可以卡住或抛出异常，模拟很慢或没有权限的网络盘。</summary>
    protected Func<string, Task>? BeforeRead { get; set; }

    protected virtual void ConfigureServices(IServiceCollection services) { }

    /// <summary>在测试目录下建一个文件夹，返回完整路径。</summary>
    protected string Folder(params string[] names) =>
        Directory.CreateDirectory(Path.Combine([_root.FullName, "media", .. names])).FullName;

    public virtual async Task InitializeAsync()
    {
        DefaultWaitTimeout = TimeSpan.FromSeconds(10);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "seed", "demo.db"), DatabasePath);
        var config = new Config
        {
            App = new() { Proxy = new() },
            Database = new() { Path = DatabasePath },
            Log = new(),
            Cache = new() { Path = Path.Combine(_root.FullName, "cache") },
            Ai = new() { OpenAi = new() },
            Source = new() { WatchFolders = [] },
            Files = new() { MinimumFileSize = 0 },
            Tasks = new(),
            TagMatching = new(),
            Search = new(),
            Identification = new(),
            Website = new() { Priority = new(), DLsite = new(), Bangumi = new() }
        };
        Settings = new ConfigStore(_root.CreateSubdirectory("Config").FullName, config);
        AppBootstrap.ConfigureCoreServices(Services, Settings, new LoggerService(config));
        Services.AddSingleton<IBackgroundJobClient>(Jobs);
        Services.AddSingleton<NavigationManager>(Navigation);
        Services.AddSingleton<IRecurringJobManager>(new RecurringJobManager(new MemoryStorage()));
        Services.AddFileExplorer();
        Services.AddScoped<IdentificationDialogService>();
        Services.AddScoped<ManualAddMediaHelper>();
        Services.AddMudServices();
        Services.AddScoped<ISnackbar, AppSnackbar>();
        Services.AddSingleton<IDataProtectionProvider, EphemeralDataProtectionProvider>();
        Services.AddScoped(sp => new ProtectedLocalStorage(Browser, sp.GetRequiredService<IDataProtectionProvider>()));
        ConfigureServices(Services);
        JSInterop.Mode = JSRuntimeMode.Loose;
        ComponentFactories.Add<FileExplorer>(() => new NetworkExplorer(path => BeforeRead?.Invoke(path)));

        await using var db = await Services.GetRequiredService<IDbContextFactory<MediaDbContext>>().CreateDbContextAsync();
        await MediaDbContextMigrator.EnsureSchemaAsync(db);

        Popovers = Render<MudPopoverProvider>();
        Dialogs = Render<MudDialogProvider>();
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        await DisposeAsync();
        using var connection = new SqliteConnection($"Data Source={DatabasePath}");
        // Windows 上还开着的文件删不掉。测试结束时放开的后台更新，要过一会儿才关上数据库
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                SqliteConnection.ClearPool(connection);
                _root.Delete(recursive: true);
                break;
            }
            catch (IOException) when (attempt < 50) { await Task.Delay(100); }
        }
    }

    /// <summary>测试可能以 root 运行，改文件权限模拟不出无权访问，所以在读取之前插入一段代码。</summary>
    private sealed class NetworkExplorer(Func<string, Task?> beforeRead) : FileExplorer
    {
        protected override (string[] Folders, string[] Files) ListDirectory(string path)
        {
            beforeRead(path)?.GetAwaiter().GetResult();
            return base.ListDirectory(path);
        }

        protected override string? Check(string path)
        {
            beforeRead(path)?.GetAwaiter().GetResult();
            return base.Check(path);
        }
    }

    /// <summary>页面现在的地址。</summary>
    protected string Location => Uri.UnescapeDataString(new Uri(Navigation.Uri).AbsolutePath);

    /// <summary>
    /// 有没保存的修改时去别的页面，在询问框里选一个。询问框关上、去没去成也有了结果才返回，之后才能换成下一页的资料。
    /// 一直没有结果时说明停在了哪里：没有点到、没有让走，还是询问框没有关上。
    /// </summary>
    protected async Task AnswerLeavingAsync(string target, string answer, bool leaves)
    {
        var (before, tries) = (Location, Navigation.History.Count);
        await Dialogs.InvokeAsync(() => Navigation.NavigateTo(target));
        await Dialogs.ClickAsync("button", answer);
        string[] Open() => [.. Dialogs.FindAll(".mud-dialog-title").Select(title => title.TextContent.Trim())];
        bool IsDone() => Navigation.History.Count > tries && Location == (leaves ? target : before) && Open().Length == 0;
        for (var i = 0; i < 200 && !IsDone(); i++) await Task.Delay(50);
        Assert.True(IsDone(), $"选了“{answer}”，现在在 {Location}，要去过 {string.Join("、", Navigation.History)}，还没有关上的有 {string.Join("、", Open())}");
    }

    /// <summary>
    /// 页面跳转。bUnit 自带的在别的线程上通知地址变了，对话框的容器收到后要重新渲染，和正在关的对话框撞上时，那个对话框就一直留在页面上。
    /// 真正运行时是在界面的线程上通知的，这里也一样。
    /// </summary>
    protected sealed class PageNavigation : NavigationManager
    {
        private readonly WebTest _test;

        /// <summary>要去过的地方，包括页面没有让走的。</summary>
        public List<(string Uri, bool ForceLoad, bool Succeeded)> History { get; } = [];

        public PageNavigation(WebTest test)
        {
            _test = test;
            Initialize("http://localhost/", "http://localhost/");
        }

        protected override void NavigateToCore(string uri, NavigationOptions options) => _ = _test.Renderer.Dispatcher.InvokeAsync(async () =>
        {
            var succeeded = await NotifyLocationChangingAsync(uri, options.HistoryEntryState, isNavigationIntercepted: false);
            var target = ToAbsoluteUri(uri).AbsoluteUri;
            History.Add((target, options.ForceLoad, succeeded));
            if (!succeeded) return;
            Uri = target;
            NotifyLocationChanged(isInterceptedLink: false);
        });

        protected override void SetNavigationLockState(bool value) { }
        protected override void HandleLocationChangingHandlerException(Exception ex, LocationChangingContext context) => throw ex;
    }

    /// <summary>浏览器的 localStorage。<see cref="Answer"/> 没完成之前不答复读取，用来模拟很慢的连接。</summary>
    protected sealed class BrowserStore : IJSRuntime
    {
        private readonly Dictionary<string, string> _items = [];
        public Task Answer { get; set; } = Task.CompletedTask;

        public async ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args)
        {
            var key = (string)args![0]!;
            if (identifier == "localStorage.setItem")
            {
                _items[key] = (string)args[1]!;
                return default!;
            }
            Assert.Equal("localStorage.getItem", identifier);
            await Answer;
            return (T)(object?)_items.GetValueOrDefault(key)!;
        }

        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            InvokeAsync<T>(identifier, args);
    }

    /// <summary>只记录提交的后台任务，不执行。</summary>
    protected sealed class JobQueue : IBackgroundJobClient
    {
        public List<Job> Submitted { get; } = [];

        public string Create(Job job, IState state)
        {
            Submitted.Add(job);
            return Submitted.Count.ToString();
        }

        public bool ChangeState(string jobId, IState state, string expectedState) => true;
    }
}

internal static class Acting
{
    /// <summary>
    /// 等元素出现，再在同一轮里查找并操作它。分成两步写时，中间可能插进一次重新渲染，事件会发给已经换掉的元素。
    /// </summary>
    /// <param name="name">元素的文字或 aria-label。</param>
    public static Task ActAsync<T>(this IRenderedComponent<T> root, string selector, string name, Action<IElement> act)
        where T : IComponent
    {
        bool Matches(IElement e) => e.TextContent.Trim() == name || e.GetAttribute("aria-label") == name;
        root.WaitForAssertion(() => Assert.Single(root.FindAll(selector), Matches));
        return root.InvokeAsync(() => act(root.FindAll(selector).Single(Matches)));
    }

    public static Task ClickAsync<T>(this IRenderedComponent<T> root, string selector, string name) where T : IComponent =>
        root.ActAsync(selector, name, e => e.Click());
}
