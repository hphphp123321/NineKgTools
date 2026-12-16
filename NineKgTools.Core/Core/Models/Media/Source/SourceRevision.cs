using System.Security.Cryptography;
using System.Text;

namespace NineKgTools.Core.Models.Media.Source;

/// <summary>只比较入库会消费或改写的值，入口和收藏等独立修改由写入时的数据库记录决定。</summary>
internal sealed record SourceRevision(int SourceId, int? MediaId, string? Title, string? MediaType, PendingRevision? Pending)
{
    public bool IsConsistent(MediaSource source) =>
        source.InDatabase == (MediaId != null) &&
        source.Identified == (source.InDatabase || Pending != null) &&
        !(source.InDatabase && Pending != null);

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
