using CommunityToolkit.Mvvm.ComponentModel;

namespace NineKgTools.Desktop.ViewModels;

/// <summary>
/// 所有可导航页面 VM 的基类。提供生命周期钩子：
/// - OnEnterAsync：被导航到时调用（应在此加载数据）
/// - OnLeaveAsync：导航离开时调用（应在此释放订阅、保存状态）
/// </summary>
public abstract partial class PageViewModelBase : ObservableObject
{
    /// <summary>页面标题，显示在主窗口或 NavigationView 选中态</summary>
    public abstract string Title { get; }

    /// <summary>改过还没有保存的内容叫什么，没有时为 null。会丢掉它的操作要先问一句。</summary>
    public virtual string? UnsavedChanges => null;

    /// <summary>
    /// 正在进行的保存，写进数据库或者没有成功时结束，没有时为 null。它不抛出异常。
    /// 结束之前还不知道能不能成功，草稿也只在这个页面上，会丢掉页面的操作要先等它，再看 <see cref="UnsavedChanges"/>。
    /// </summary>
    public virtual Task? Saving => null;

    /// <summary>导航进入时调用。默认空实现，子类按需 override。</summary>
    public virtual Task OnEnterAsync() => Task.CompletedTask;

    /// <summary>从历史栈返回。恢复活跃页面的订阅，保留原有界面状态。</summary>
    public virtual Task OnResumeAsync() => Task.CompletedTask;

    /// <summary>导航离开时调用。默认空实现，子类按需 override。</summary>
    public virtual Task OnLeaveAsync() => Task.CompletedTask;
}
