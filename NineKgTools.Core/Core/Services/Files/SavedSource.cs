using NineKgTools.Core.Models.Media.Source;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Source;

namespace NineKgTools.Core.Services.Files;

/// <summary>登记之前最后看到的是什么。存好之后再看一眼时和它比，见 <see cref="FilesService.SettleAsync"/>。跟着来源走，不保存。</summary>
/// <param name="FileKey">是哪个文件，见 <see cref="SeenFile"/>。</param>
/// <param name="Moment">什么时候看的，见 <see cref="SourceDiscovery.Tick"/>。</param>
internal sealed record Sight(FilesService.Look Look, string? FileKey, long Moment);

/// <summary>刚刚写进库里的一条，见 <see cref="FilesService.SettleAsync"/>。</summary>
/// <param name="Source">写进去的样子，带着编号、那时的版本，还有登记之前看到的。</param>
/// <param name="Removal">直接入了库的才有，撤回时靠它确认还没有人改过。</param>
/// <param name="IsDiscovery">扫描、监视自己识别的，不是用户点的。</param>
/// <param name="HasResult">识别出了结果，还没有存进去的也算。</param>
/// <param name="IsNew">识别之前没有登记过。</param>
/// <param name="MustStay">不能撤回：识别之前就有结果的，库里原来那一部跟过来的，用户自己入库的，刚刚又改过的。</param>
/// <param name="Moment">什么时候请求的识别，见 <see cref="SourceBaseline.Moment"/>，之后用户移除过的不能又加回来。</param>
internal sealed record SavedSource(MediaSource Source, MediaRemoval? Removal, bool IsDiscovery, bool HasResult, bool IsNew, bool MustStay, long Moment)
{
    public bool IsImported => Removal != null || Source.InDatabase;

    /// <summary>撤回了也没有可丢的。登记过的，用户可能给它选过入口、改过类型。</summary>
    public bool CanWithdraw => !MustStay && !Source.HasChoice;

    /// <summary>和同一个文件的另外几条比，有多要紧。</summary>
    public Worth Worth => !HasResult ? Worth.Blank : IsDiscovery ? Worth.Automatic : Worth.Requested;

    /// <summary>改到了新的名字上，还是这一条。</summary>
    public SavedSource MoveTo(string path)
    {
        var moved = Source.Copy();
        (moved.FullPath, moved.EntryFilePath) = (path, SourcePresence.Rebase(Source.EntryFilePath, Source.FullPath, path));
        return this with { Source = moved, Removal = Removal?.MoveTo(path) };
    }

    /// <summary>不带识别结果的，登记成了 <paramref name="id"/>。</summary>
    public static MediaSource Unidentified(MediaSource found, int id)
    {
        var saved = found.Copy();
        (saved.Id, saved.Revision) = (id, new(id, MediaId: null, Title: null, MediaType: null, Pending: null));
        return saved;
    }
}
