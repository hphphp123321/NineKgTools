using CommunityToolkit.Mvvm.ComponentModel;
using NineKgTools.Desktop.Views.Dialogs;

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

    /// <summary>没有保存的内容是什么，内容不变就一直一样，用来看出问过之后有没有又改过。没有时为 null。</summary>
    internal virtual string? UnsavedContent => UnsavedChanges;

    /// <summary>
    /// 正在进行的保存，写进数据库或者没有成功时结束，没有时为 null。它不抛出异常。
    /// 结束之前还不知道能不能成功，草稿也只在这个页面上，会丢掉页面的操作要先等它，再看 <see cref="UnsavedChanges"/>。
    /// </summary>
    public virtual Task? Saving => null;

    /// <summary>页面里有没保存的修改时询问，返回是否放弃。测试用它代替对话框。</summary>
    internal Func<IReadOnlyList<string>, Task<bool>> ConfirmDiscard { get; set; } =
        titles => UnsavedChangesDialog.ConfirmAsync(null, titles);

    /// <summary>页面自己的动作会丢掉草稿时（例如返回列表）先调用。等正在进行的保存结束，还有没保存的修改就询问。</summary>
    protected async Task<bool> CanDiscardAsync()
    {
        if (Saving is { } saving) await saving;
        return UnsavedChanges is not { } title || await ConfirmDiscard([title]);
    }

    /// <summary>导航进入时调用。默认空实现，子类按需 override。</summary>
    public virtual Task OnEnterAsync() => Task.CompletedTask;

    /// <summary>从历史栈返回。恢复活跃页面的订阅，保留原有界面状态。</summary>
    public virtual Task OnResumeAsync() => Task.CompletedTask;

    /// <summary>导航离开时调用。默认空实现，子类按需 override。</summary>
    public virtual Task OnLeaveAsync() => Task.CompletedTask;
}
