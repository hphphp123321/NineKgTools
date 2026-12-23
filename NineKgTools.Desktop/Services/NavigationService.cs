using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Desktop.ViewModels;
using NineKgTools.Desktop.Views.Dialogs;
using Serilog;

namespace NineKgTools.Desktop.Services;

/// <summary>
/// 历史栈保留已脱离 EF 的页面及其筛选和草稿。返回时只恢复订阅和定时器。
/// 页面切换串行执行，防止快速连续导航时把同一页重复压栈或留下多个活动页面。
/// </summary>
public sealed class NavigationService(IServiceProvider services) : IAsyncDisposable
{
    private readonly Stack<PageViewModelBase> _history = new();
    private readonly SemaphoreSlim _transition = new(1, 1);

    public event EventHandler<PageViewModelBase?>? CurrentPageChanged;
    public event EventHandler? CanGoBackChanged;
    public PageViewModelBase? CurrentPage { get; private set; }
    public bool CanGoBack => _history.Count > 0;

    /// <summary>离开后不再保留的页面里有没保存的修改时先问一句，返回是否仍然离开。</summary>
    internal Func<IReadOnlyList<string>, Task<bool>> ConfirmDiscard { get; set; } =
        titles => UnsavedChangesDialog.ConfirmAsync(null, titles);

    /// <summary>历史里的页面和当前页，它们的草稿都还在。</summary>
    internal PageViewModelBase[] Pages => [.. _history, .. CurrentPage == null ? [] : new[] { CurrentPage }];

    /// <summary>等正在进行的保存写完，返回还没有保存的内容。没有保存成功的也在里面。</summary>
    internal static async Task<string[]> FindUnsavedAsync(IReadOnlyCollection<PageViewModelBase> pages)
    {
        await Task.WhenAll(pages.Select(page => page.Saving).OfType<Task>());
        return pages.Select(page => page.UnsavedChanges).OfType<string>().ToArray();
    }

    private async Task<bool> CanDiscardAsync(params PageViewModelBase[] pages)
    {
        var unsaved = await FindUnsavedAsync(pages);
        return unsaved.Length == 0 || await ConfirmDiscard(unsaved);
    }

    public Task NavigateToAsync<TViewModel>() where TViewModel : PageViewModelBase =>
        NavigateToAsync(typeof(TViewModel));

    public Task NavigateToAsync<TViewModel>(Action<TViewModel>? configureBeforeEnter)
        where TViewModel : PageViewModelBase =>
        NavigateAsync(typeof(TViewModel), page => configureBeforeEnter?.Invoke((TViewModel)page));

    public Task NavigateToAsync(Type viewModelType) => NavigateAsync(viewModelType);

    /// <returns>是否已经切换。用户选择继续编辑时为 false。</returns>
    public Task<bool> NavigateAsRootAsync(Type viewModelType) => NavigateAsync(viewModelType, asRoot: true);

    private async Task<bool> NavigateAsync(Type type, Action<PageViewModelBase>? configure = null, bool asRoot = false)
    {
        if (!typeof(PageViewModelBase).IsAssignableFrom(type))
            throw new ArgumentException("导航目标必须是页面。", nameof(type));

        await _transition.WaitAsync();
        try
        {
            // 普通跳转把当前页连同草稿留在历史里，只有清空历史时才会丢。
            if (asRoot && !await CanDiscardAsync(Pages)) return false;
            var page = (PageViewModelBase)services.GetRequiredService(type);
            configure?.Invoke(page);
            await LeaveCurrentAsync();
            if (asRoot) _history.Clear();
            else if (CurrentPage != null) _history.Push(CurrentPage);
            await ActivateAsync(page, resume: false);
            return true;
        }
        finally
        {
            _transition.Release();
        }
    }

    public async Task NavigateBackAsync()
    {
        await _transition.WaitAsync();
        try
        {
            if (!CanGoBack || CurrentPage != null && !await CanDiscardAsync(CurrentPage)) return;
            await LeaveCurrentAsync();
            await ActivateAsync(_history.Pop(), resume: true);
        }
        finally
        {
            _transition.Release();
        }
    }

    private async Task ActivateAsync(PageViewModelBase page, bool resume)
    {
        try
        {
            if (resume) await page.OnResumeAsync();
            else await page.OnEnterAsync();
        }
        catch (Exception ex) { Log.Error(ex, "页面加载失败：{Type}", page.GetType()); }

        CurrentPage = page;
        CurrentPageChanged?.Invoke(this, page);
        CanGoBackChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task LeaveCurrentAsync()
    {
        if (CurrentPage == null) return;
        try { await CurrentPage.OnLeaveAsync(); }
        catch (Exception ex) { Log.Error(ex, "离开页面失败：{Type}", CurrentPage.GetType()); }
    }

    public async ValueTask DisposeAsync()
    {
        await LeaveCurrentAsync();
        CurrentPage = null;
        _history.Clear();
        _transition.Dispose();
    }
}
