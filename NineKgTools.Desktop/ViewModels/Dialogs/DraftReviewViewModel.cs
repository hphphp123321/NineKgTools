using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Source;
using NineKgTools.Desktop.ViewModels.Components;

namespace NineKgTools.Desktop.ViewModels.Dialogs;

/// <summary>核对识别结果的界面状态。处理过程在 Core 的 <see cref="DraftReview"/> 里，和 Web 端共用。</summary>
public sealed partial class DraftReviewViewModel : ObservableObject, IDisposable
{
    private readonly CancellationTokenSource _closing = new();
    private MediaDraft _shown;

    public DraftReview Review { get; }
    public WorkSearchViewModel Search { get; }

    /// <summary>当前作品的资料，改选之后换成新的一份。</summary>
    public PendingMediaPreviewDialogContext Work { get; private set; }

    /// <summary>用户想看库里已有的那部作品。</summary>
    public event Action<int>? OpenRequested;

    public DraftReviewViewModel(DraftReview review, WorkSearchViewModel search)
    {
        (Review, Search, _shown) = (review, search, review.Draft);
        Work = new PendingMediaPreviewDialogContext(review.Work, review.Draft.Source);
        ShowOthers = review.Draft.Match is { IsCertain: false };
        search.Show(review.Candidates, review.Selected);
        search.Chosen += work => _ = Review.ChooseAsync(work, _closing.Token);
        review.Changed += Refresh;
    }

    public Task StartAsync() => Review.CheckTitleAsync(_closing.Token);

    private void Refresh()
    {
        if (_shown != Review.Draft)
        {
            _shown = Review.Draft;
            Work = new PendingMediaPreviewDialogContext(Review.Work, _shown.Source);
            Search.Show(Review.Candidates, Review.Selected);
        }
        OnPropertyChanged(string.Empty); // 全部重新读取
    }

    public string SourceKind => _shown.Source.IsFolder ? "文件夹" : "文件";
    public string SourceName => _shown.Source.GetFileName();
    public string SourceFolder => Path.GetDirectoryName(_shown.Source.FullPath) ?? "";
    public bool HasMatch => _shown.Match != null;
    public string MatchTitle => _shown.Match?.Title ?? Review.Work.Title;
    public string MatchText => _shown.Match is not { } match ? "" : match.Describe() + (match.IsCertain ? "" : "，请核对");
    public bool IsDoubtful => _shown.Match is { IsCertain: false };

    /// <summary>名称不完全一致时，一开始就把其他候选展开。</summary>
    public bool ShowOthers { get; }

    public string Title
    {
        get => Review.Title;
        set
        {
            Review.Title = value;
            OnPropertyChanged(string.Empty);
        }
    }

    public string? Error => Review.Error;
    public bool HasError => Review.Error != null;
    public bool IsLoading => Review.IsLoading;
    public bool IsIdle => !Review.IsBusy;
    public bool CanImport => Review.CanImport;

    public bool IsRefresh => Review.IsRefresh;
    public string? RefreshNotice => _shown.RefreshNotice;
    public bool CanUseSuggestion => IsRefresh && !string.IsNullOrWhiteSpace(_shown.SuggestedTitle) && _shown.SuggestedTitle != Title;

    [RelayCommand]
    private void UseSuggestion() => Title = _shown.SuggestedTitle!;

    public bool HasConflict => Review.Conflict != null;
    public bool ConflictChecked => HasConflict && Review.ConflictLocation != null;
    public string ConflictText => Review.Conflict is not { } conflict ? ""
        : Review.ConflictLocation is { } location ? conflict.Describe(location) : $"库里已有同名作品“{conflict.Title}”，正在检查它的原位置…";
    public string OriginalPath => Review.Conflict?.Path ?? "没有登记";
    public string NewPath => _shown.Source.FullPath;

    [RelayCommand]
    private Task RecheckAsync() => Review.CheckTitleAsync(_closing.Token);

    [RelayCommand]
    private void OpenExisting()
    {
        if (Review.Conflict is { } conflict) OpenRequested?.Invoke(conflict.MediaId);
    }

    public void Dispose()
    {
        _closing.Cancel();
        Review.Changed -= Refresh;
        Search.Dispose();
    }
}
