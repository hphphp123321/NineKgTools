using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Media.Audio;

namespace NineKgTools.Core.Services.Media;

/// <summary>预览和确认分属不同的作用域。普通详情保存不能隐式执行类型转换。</summary>
public static class MediaTypeConversion
{
    public static Task<MediaConversion> BeginConversionAsync(this ScopedOperation<MediaService> services,
        MediaEdit edit, CancellationToken ct = default) =>
        services.RunAsync(service => service.ReadConversionAsync(edit, ct));

    /// <inheritdoc cref="MediaEditing.SaveEditAsync"/>
    public static Task<MediaEdit> ConfirmConversionAsync(this ScopedOperation<MediaService> services,
        MediaConversionPreview preview, Action<MediaEdit>? written = null, CancellationToken ct = default) =>
        services.RunAsync(service => service.ConvertAsync(preview, written, ct));
}

public partial class MediaService
{
    internal async Task<MediaConversion> ReadConversionAsync(MediaEdit edit, CancellationToken ct)
    {
        var media = await ReadConversionMediaAsync(edit.Id, ct);
        if (!edit.Matches(_dbContext.Entry(media)) || media.Source?.Id != edit.Draft.Source?.Id)
            throw new MediaConflictException("媒体已变更，请刷新详情后重新选择。");
        var categories = await _dbContext.Categories.AsNoTracking().ToListAsync(ct);
        return new MediaConversion(_dbContext.Entry(media), categories);
    }

    internal async Task<MediaEdit> ConvertAsync(MediaConversionPreview preview, Action<MediaEdit>? written, CancellationToken ct)
    {
        if (preview.NeedsAuthor) throw new MediaConflictException("文本只能保留一名作者，请先选择。");
        var id = preview.Source.MediaId;
        MediaBase saved;
        await using (var tx = await _dbContext.Database.BeginTransactionAsync(ct))
        {
            var original = await ReadConversionMediaAsync(id, ct);
            var category = await _dbContext.Categories.AsNoTracking().SingleOrDefaultAsync(c => c.Id == preview.Target.Id, ct);
            if (category == null || category.TopCategory != preview.Target.Type || category.Name != preview.Target.Name)
                throw new MediaConflictException("目标分类已变更，请重新选择。");
            var current = new MediaConversion(_dbContext.Entry(original), [category]);
            if (current.Version != preview.Source.Version)
                throw new MediaConflictException("转换预览已过期，请刷新详情并重新核对。");

            // 收藏、入口和关联作品允许在预览期间独立编辑。以写事务开始时的实际值为准。
            var protectedData = await ReadProtectedDataAsync(original, ct);
            int? author = preview.Target.Type == TopCategory.Text &&
                preview.Roles.TryGetValue(nameof(AudioMedia.Authors), out var authors) ? authors.Single().Id : null;
            await SwitchSubtypeAsync(id, original.Category, category, ct, author);
            _dbContext.ChangeTracker.Clear();
            var converted = await ReadConversionMediaAsync(id, ct);
            if (converted.GetType() != MediaConversion.Types[preview.Target.Type] ||
                converted.Category.Id != preview.Target.Id)
                throw new MediaConflictException("目标类型校验失败，已取消转换。");

            // 由 EF 写入各自的角色中间表，避免依赖不同版本、不同子表的列顺序。
            var creatorIds = preview.Roles.Values.SelectMany(r => r).Select(c => c.Id)
                .Union(current.IndependentCreators).Order().ToArray();
            var creators = (await ResolveAsync<Creator>(creatorIds)).ToDictionary(c => c.Id);
            foreach (var role in MediaEdit.CreatorRoles(_dbContext.Entry(converted)))
                if (preview.Roles.TryGetValue(role.Metadata.Name, out var people))
                    role.CurrentValue = people.Select(p => creators[p.Id]).ToList();
            converted.Creators = creatorIds.Select(key => creators[key]).ToList();
            await _dbContext.SaveChangesAsync(ct);

            _dbContext.ChangeTracker.Clear();
            saved = await ReadConversionMediaAsync(id, ct);
            var result = new MediaConversion(_dbContext.Entry(saved), []);
            if (result.From != preview.Target || result.SpecificFields.Length != 0 ||
                !creatorIds.SequenceEqual(saved.Creators.Select(c => c.Id).Order()) ||
                result.Roles.Count != preview.Roles.Count ||
                preview.Roles.Any(pair => !result.Roles.TryGetValue(pair.Key, out var actual) ||
                                          !pair.Value.SequenceEqual(actual)) ||
                protectedData != await ReadProtectedDataAsync(saved, ct))
                throw new MediaConflictException("转换后资料或关联校验失败，已取消转换。");

            ct.ThrowIfCancellationRequested();
            await tx.CommitAsync(ct);
        }

        return await FinishAsync(saved, written);
    }

    private async Task<MediaBase> ReadConversionMediaAsync(int id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // TPT 查询在多张子表同时命中时也可能返回一个派生对象。先显式检查唯一性和级联条件。
        var valid = await _dbContext.Database.SqlQuery<int>($"""
            SELECT count(*) AS Value FROM (
                SELECT Id FROM Audios WHERE Id = {id} UNION ALL
                SELECT Id FROM Games WHERE Id = {id} UNION ALL
                SELECT Id FROM Pictures WHERE Id = {id} UNION ALL
                SELECT Id FROM Texts WHERE Id = {id} UNION ALL
                SELECT Id FROM Videos WHERE Id = {id}
            ) WHERE (SELECT foreign_keys FROM pragma_foreign_keys) = 1
            """).SingleAsync(ct);
        if (valid != 1) throw new MediaConflictException("请核对媒体的子类型记录和数据库外键设置。");

        var media = await GetMediaAsync(id) ?? throw new MediaConflictException("媒体已删除，请刷新详情。");
        if (media.Source is { } source && (!source.InDatabase || !source.Identified ||
            await _dbContext.PendingIdentifications.AnyAsync(p => p.MediaSourceId == source.Id, ct)))
            throw new MediaConflictException("来源状态不一致，请先核对待入库记录。");
        return media;
    }

    // 只有这一步直接写入 SQLite。EF 无法把已跟踪的派生对象就地变成另一种 CLR 类型。
    private async Task SwitchSubtypeAsync(int id, Category from, Category target, CancellationToken ct, int? author = null)
    {
        FormattableString remove = from.TopCategory switch
        {
            TopCategory.Audio => $"DELETE FROM Audios WHERE Id = {id}",
            TopCategory.Game => $"DELETE FROM Games WHERE Id = {id}",
            TopCategory.Picture => $"DELETE FROM Pictures WHERE Id = {id}",
            TopCategory.Text => $"DELETE FROM Texts WHERE Id = {id}",
            TopCategory.Video => $"DELETE FROM Videos WHERE Id = {id}",
            _ => throw new MediaConflictException("无法转换未知类型。")
        };
        FormattableString insert = target.TopCategory switch
        {
            TopCategory.Audio => $"INSERT INTO Audios (Id) VALUES ({id})",
            TopCategory.Game => $"INSERT INTO Games (Id, Platforms) VALUES ({id}, '')",
            TopCategory.Picture => $"INSERT INTO Pictures (Id, PageNum) VALUES ({id}, 0)",
            TopCategory.Text => $"INSERT INTO Texts (Id, BookNum, WordCount, AuthorId) VALUES ({id}, 0, 0, {author})",
            TopCategory.Video => $"INSERT INTO Videos (Id, Episodes) VALUES ({id}, 0)",
            _ => throw new MediaConflictException("无法转换为未知类型。")
        };
        var db = _dbContext.Database;
        if (await db.ExecuteSqlInterpolatedAsync(remove, ct) != 1 ||
            await db.ExecuteSqlInterpolatedAsync(insert, ct) != 1 ||
            await db.ExecuteSqlInterpolatedAsync(
                $"UPDATE Medias SET CategoryId = {target.Id} WHERE Id = {id} AND CategoryId = {from.Id}", ct) != 1)
            throw new MediaConflictException("未能切换类型，已取消转换。");
    }

    private async Task<string> ReadProtectedDataAsync(MediaBase media, CancellationToken ct)
    {
        var id = media.Id;
        var favorites = await _dbContext.MediaFavorites.AsNoTracking().Where(f => f.MediaBaseId == id)
            .OrderBy(f => f.FavoriteId).Select(f => new { f.FavoriteId, f.CreatedTime }).ToListAsync(ct);
        var incoming = await ReadIncomingRelationsAsync(id, ct);
        return JsonSerializer.Serialize(new
        {
            Values = _dbContext.Entry(media).Properties.Where(p => p.Metadata.DeclaringType.ClrType == typeof(MediaBase)
                    && p.Metadata.Name != "CategoryId")
                .OrderBy(p => p.Metadata.Name).ToDictionary(p => p.Metadata.Name, p => p.CurrentValue),
            Source = media.Source?.Copy(),
            Tags = media.Tags.Select(t => t.Id).Order(),
            Pictures = media.Pictures.Select(i => i.Id).Order(),
            Related = media.RelatedMedias.Select(m => m.Id).Order(),
            incoming, favorites
        });
    }

    /// <summary>把这部作品列为相关作品的其他作品。关联通常成对写入，但旧数据可能只有一个方向。</summary>
    private Task<List<int>> ReadIncomingRelationsAsync(int id, CancellationToken ct = default) =>
        _dbContext.Set<Dictionary<string, object>>("MediaRelationship")
            .Where(r => EF.Property<int>(r, "RelatedMediaId") == id)
            .Select(r => EF.Property<int>(r, "MediaBaseId")).OrderBy(key => key).ToListAsync(ct);
}
