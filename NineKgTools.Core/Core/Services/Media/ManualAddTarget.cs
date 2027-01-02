using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Audio;
using NineKgTools.Core.Models.Media.Game;
using NineKgTools.Core.Models.Media.Picture;
using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Models.Media.Text;
using NineKgTools.Core.Models.Media.Video;

namespace NineKgTools.Core.Services.Media;

/// <summary>打开表单时固定来源及待入库版本。取消表单不会新增来源。</summary>
public sealed class ManualAddTarget
{
    private MediaSource _source;
    private MediaDraft? _last; // 上一次提交的
    public MediaSource Source => _source.Copy();
    /// <summary>里面有几个文件。</summary>
    public int FileCount => _source.Content?.FileCount ?? 0;
    public int? ExistingMediaId => _source.Revision!.MediaId;
    public bool ReplacesPending => _source.Revision!.Pending != null;

    internal ManualAddTarget(MediaSource source)
    {
        if (source.Revision?.IsConsistent(source) != true)
            throw new MediaConflictException("来源状态不一致，请刷新后核对。");
        _source = source.Copy();
    }

    public MediaDraft CreateDraft(string title, TopCategory top, Category? category = null,
        string? summary = null, int rating = 0)
    {
        if (ExistingMediaId != null) throw new MediaConflictException("该来源已入库，请打开已有媒体。");
        if (string.IsNullOrWhiteSpace(title)) throw new MediaConflictException("请填写标题。");
        if (rating is < 0 or > 5) throw new MediaConflictException("评分应在 0 到 5 之间。");
        if (_last is { IsReturned: true, Source: var returned }) (returned.Content, _source) = (_source.Content, returned); // 上一次提交的入库时退回成了候选，接着用那一条

        (MediaBase Media, Category Fallback) defaults = top switch
        {
            TopCategory.Audio => (new AudioMedia(), StaticCategories.OtherAudio),
            TopCategory.Video => (new VideoMedia(), StaticCategories.OtherVideo),
            TopCategory.Picture => (new PictureMedia(), StaticCategories.OtherPicture),
            TopCategory.Text => (new TextMedia(), StaticCategories.OtherText),
            TopCategory.Game => (new GameMedia(), StaticCategories.OtherGame),
            _ => throw new MediaConflictException("请选择有效的媒体类型。")
        };
        var media = defaults.Media;
        var selected = category == null ? defaults.Fallback : StaticCategories.CategoryList
            .FirstOrDefault(c => c.Id == category.Id && c.TopCategory == top && category.TopCategory == top)
            ?? throw new MediaConflictException("子分类与媒体类型不匹配，请重新选择。");

        media.Source = Source;
        media.Title = title.Trim();
        media.Category = new Category(selected.Id, selected.Name, top);
        if (!string.IsNullOrWhiteSpace(summary)) media.Summary = summary.Trim();
        media.Rating = rating;
        media.Size = _source.Content?.Size ?? 0;
        // 上次说明过文件换掉了，双击的第二下不能算用户看过说明
        if (_last is { ReplacedNotice: { } notice } && !_last.HasBeenRead) throw new MediaConflictException(notice);
        var draft = new MediaDraft(media) { IsManual = true };
        if (_last != null) draft.Repeat(_last);
        return _last = draft;
    }
}
