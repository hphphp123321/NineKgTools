namespace NineKgTools.Core.Services.Media;

/// <summary>需要用户决定的媒体冲突。消息可直接展示，重复提交无法解决冲突。</summary>
public sealed class MediaConflictException(string message) : InvalidOperationException(message)
{
    /// <summary>因为库里已有同名作品而没有入库时，是哪一部。</summary>
    public LibraryConflict? Existing { get; init; }

    /// <summary>没有入库是因为这个位置上的文件在识别之后换过。用户核对过还是这部作品时可以接着入库。</summary>
    public bool IsFileReplaced { get; init; }

    /// <summary>看出了这个位置上现在的不是识别时的那一个，不管能不能接着入库。候选上要记下来，见 <see cref="Files.SeenFile.Distrust"/>。只是和库里原来的那一部对不上的不算。</summary>
    internal bool IsAnother { get; init; }

    /// <summary>没有登记是因为它多半是登记过的改了名，要等原来的记录跟过来，见 <see cref="Source.SourceService.FindBeingRenamedAsync(IEnumerable{string}, CancellationToken)"/>。</summary>
    internal bool IsBeingRenamed { get; init; }

    /// <summary>没有登记是因为它刚刚已经用另一种大小写登记过了，见 <see cref="Source.SourceService.EnsureNotKnownAsync(string, CancellationToken, IReadOnlyCollection{string})"/>。</summary>
    internal bool IsKnown { get; init; }

    /// <summary>没有写是因为后台这期间看过这里，光看记下的，分不出还是不是同一个文件，要到磁盘上核对。是库里记着的那一个，没有记着的是空的文字，见 <see cref="Files.Sight.Confirmed"/>。</summary>
    internal string? Unconfirmed { get; init; }

    /// <summary>同上，那里已经有了候选，写的话会换掉它。</summary>
    internal bool HasCandidate { get; init; }

    /// <summary>同上，那里还有后台识别出来的候选时，它说的是哪一个。</summary>
    internal Files.Sight? Candidate { get; init; }

    /// <summary>说明换过时看到的是哪个文件，见 <see cref="Files.SeenFile"/>。用户核对的就是它。</summary>
    internal string? FoundFile { get; init; }
}
