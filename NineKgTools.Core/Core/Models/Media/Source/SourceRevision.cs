using System.Security.Cryptography;
using System.Text;

namespace NineKgTools.Core.Models.Media.Source;

/// <summary>只比较入库会消费或改写的值，入口和收藏等独立修改由写入时的数据库记录决定。</summary>
internal sealed record SourceRevision(int SourceId, int? MediaId, string? Title, string? MediaType, PendingRevision? Pending)
{
    public bool IsConsistent(MediaSource source) =>
        source.Classify(MediaId != null, Pending != null) != SourceState.NeedsReview;

    public static SourceRevision Read(MediaSource? source, PendingIdentification? pending) =>
        new(source?.Id ?? 0, source?.MediaBase?.Id, source?.MediaBase?.Title,
            source?.MediaBase?.GetType().Name, PendingRevision.Read(pending));
}

internal sealed record PendingRevision(int Id, long Ticks, string Type, string Digest)
{
    public static PendingRevision? Read(PendingIdentification? pending) => pending == null ? null :
        new(pending.Id, pending.IdentifiedAt.Ticks, pending.MediaTypeName,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(pending.MediaBaseJson))));
}

/// <summary>后台任务提交时来源的样子。排队和等着重试期间变过的，旧任务就此结束。</summary>
/// <param name="SourceId">还没有登记过时为 0。</param>
/// <param name="Moment">提交的时刻，见 <see cref="Services.Files.SourceDiscovery.Now"/>。还没有登记过时没有编号，靠它发现登记之后又被移除。</param>
internal sealed record SourceBaseline(int SourceId, PendingRevision? Pending, long Moment);

/// <summary>登记过的一条，写法和要登记的只有大小写不一样。看过不是同一个的，说的是这一条、这个文件：它移除之后，同样的写法可能又登记了别的。</summary>
/// <param name="FileKey">登记的是哪个文件，见 <see cref="MediaSource.FileKey"/>。</param>
internal sealed record RegisteredSpelling(int Id, string FullPath, string? FileKey);
