using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NineKgTools.Core.Models.Media;

namespace NineKgTools.Core.DbContexts;

/// <summary>新媒体按职责建立创作者汇总。已有媒体由编辑服务合并直接关联，避免改标题时清空手工关联。</summary>
public class CreatorSyncInterceptor : SaveChangesInterceptor
{
    public override InterceptionResult<int> SavingChanges(
        DbContextEventData eventData,
        InterceptionResult<int> result)
    {
        SyncNewMediaCreators(eventData.Context);
        return base.SavingChanges(eventData, result);
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        SyncNewMediaCreators(eventData.Context);
        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    private static void SyncNewMediaCreators(DbContext? context)
    {
        if (context == null) return;
        foreach (var entry in context.ChangeTracker.Entries<MediaBase>().Where(e => e.State == EntityState.Added).ToList())
            entry.Entity.SyncCreators();
    }
}
