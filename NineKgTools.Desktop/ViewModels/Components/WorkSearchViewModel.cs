using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Websites;
using Serilog;

namespace NineKgTools.Desktop.ViewModels.Components;

/// <summary>列表里可以改选的一部作品。</summary>
public sealed record WorkChoice(WorkCandidate Work, bool IsCurrent)
{
    public string Title => Work.DisplayTitle;
    public string Detail => Work.Describe() + (IsCurrent ? " · 当前结果" : "");
}

/// <summary>让用户自己指出是哪一部作品：从候选里挑，或者按名称、编号、作品页地址查找。</summary>
public sealed partial class WorkSearchViewModel(ScopedOperation<WebsiteService> websites, MediaSource source) : ObservableObject, IDisposable
{
    private CancellationTokenSource? _search;
    private WorkCandidate? _current;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SearchCommand))]
    private string _text = source.GetWorkName();

    [ObservableProperty]
    private bool _isSearching;

    /// <summary>没有结果，或者有站点没能答复时的说明。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNote))]
    private string? _note;
    public bool HasNote => !string.IsNullOrEmpty(Note);

    [ObservableProperty]
    private IReadOnlyList<WorkChoice> _works = [];

    public event Action<WorkCandidate>? Chosen;

    /// <summary>直接列出已经知道的候选，不查找。</summary>
    public void Show(IEnumerable<WorkCandidate> works, WorkCandidate? current)
    {
        Cancel();
        _current = current;
        Note = null;
        Works = Mark(works);
    }

    private WorkChoice[] Mark(IEnumerable<WorkCandidate> works) =>
        works.Select(work => new WorkChoice(work, work.Site == _current?.Site && work.Id == _current?.Id)).ToArray();

    private bool CanSearch => !string.IsNullOrWhiteSpace(Text);

    [RelayCommand(CanExecute = nameof(CanSearch), AllowConcurrentExecutions = true)]
    private async Task SearchAsync()
    {
        // 又查了别的名字时，前一次的结果作废。
        Cancel();
        var search = _search = new CancellationTokenSource();
        IsSearching = true;
        Note = null;
        Works = [];
        try
        {
            var found = await websites.RunAsync(service => service.SearchAsync(Text, source.PossibleTopCategory, search.Token));
            if (search != _search) return;
            Works = Mark(found.Works);
            Note = found.EmptyNote + (found.Failures.Count > 0 ? SiteFailure.Describe(found.Failures) : "");
        }
        catch (Exception) when (search.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Log.Error(ex, "查找作品失败: {Text}", Text);
            Note = "查找时出错，请稍后重试。";
        }
        finally
        {
            if (search == _search) IsSearching = false;
        }
    }

    [RelayCommand]
    private void Choose(WorkChoice choice) => Chosen?.Invoke(choice.Work);

    private void Cancel()
    {
        _search?.Cancel();
        _search = null;
        IsSearching = false;
    }

    public void Dispose() => Cancel();
}
