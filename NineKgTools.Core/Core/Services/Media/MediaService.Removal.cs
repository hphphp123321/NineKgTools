using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NineKgTools.Core.Models.Media;

namespace NineKgTools.Core.Services.Media;

/// <summary>请用户确认移除的那部作品。标题和会一起删除的内容，都以打开确认框时的数据库为准。</summary>
public sealed class MediaRemoval
{
    public int MediaId { get; }
    public string Title { get; }
    internal string Version { get; }

    internal MediaRemoval(MediaBase media, string version)
    {
        MediaId = media.Id;
        Title = media.Title;
        Version = version;
    }
}

/// <summary>读取和移除分属两次操作，中间等用户确认。期间有任何会被删除的内容变过，就抛出 <see cref="MediaConflictException"/>，不移除。</summary>
public static class MediaRemoving
{
    public static Task<MediaRemoval> BeginRemovalAsync(this ScopedOperation<MediaService> services, MediaEdit edit) =>
        services.RunAsync(service => service.ReadRemovalAsync(edit));

    public static Task ConfirmRemovalAsync(this ScopedOperation<MediaService> services, MediaRemoval removal) =>
        services.RunAsync(service => service.RemoveMediaAsync(removal.MediaId, removal));
}

public partial class MediaService
{
    internal async Task<MediaRemoval> ReadRemovalAsync(MediaEdit edit)
    {
        var media = await RequireForRemovalAsync(edit.Id);
        // 页面上显示的内容已经过时，先让用户看到最新的，再决定要不要移除。
        if (!edit.Matches(_dbContext.Entry(media))) throw ChangedBeforeRemoval();
        return new MediaRemoval(media, await ReadRemovalVersionAsync(media));
    }

    /// <summary>在移除的事务里调用，确认数据库里的内容和用户确认时一致。</summary>
    private async Task CheckRemovalAsync(MediaRemoval removal)
    {
        var media = await RequireForRemovalAsync(removal.MediaId);
        if (removal.Version != await ReadRemovalVersionAsync(media)) throw ChangedBeforeRemoval();
        // 核对时加载了全部关联，移除时仍按原来的方式只处理要删除的记录。
        _dbContext.ChangeTracker.Clear();
    }

    // 收藏、关联作品、创作者关联和来源可以在别处单独修改。保存详情时会保留它们，所以不在 MediaEdit 的比较范围里，
    // 移除却会把它们一起删掉，要另外核对。打开时间不算，另一个窗口只是看看不该拦住移除。
    private async Task<string> ReadRemovalVersionAsync(MediaBase media) => JsonSerializer.Serialize(new
    {
        Details = MediaEdit.Snapshot(_dbContext.Entry(media)),
        Favorites = media.Favorites.Select(f => f.Id).Order(),
        Related = media.RelatedMedias.Select(m => m.Id).Order(),
        RelatedFrom = await ReadIncomingRelationsAsync(media.Id),
        Creators = media.Creators.Select(c => c.Id).Order(),
        Source = media.Source == null ? null : new { media.Source.Id, media.Source.FullPath, media.Source.EntryFilePath }
    });

    private async Task<MediaBase> RequireForRemovalAsync(int id) => await GetMediaAsync(id)
        ?? throw new MediaConflictException("媒体记录已不存在，可能已在其他窗口移除。");

    private static MediaConflictException ChangedBeforeRemoval() =>
        new("媒体已被其他窗口或任务修改，没有移除。请核对最新内容后再试。");
}
