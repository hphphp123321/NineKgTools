using Avalonia.Controls;
using Avalonia.Input;
using NineKgTools.Desktop.ViewModels.Components;

namespace NineKgTools.Desktop.Views.Components;

public partial class WorkSearchPanel : UserControl
{
    public WorkSearchPanel()
    {
        InitializeComponent();
        // 回车只用来查找。不拦下来的话，所在的对话框会把它当成按了主按钮。
        Query.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            if (DataContext is WorkSearchViewModel search && search.SearchCommand.CanExecute(null)) search.SearchCommand.Execute(null);
        };
        Query.KeyUp += (_, e) => e.Handled |= e.Key == Key.Enter;
    }
}
