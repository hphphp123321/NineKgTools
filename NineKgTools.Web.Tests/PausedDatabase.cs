using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NineKgTools.Core.Models.Media;
using NineKgTools.Core.Models.Tags;

namespace NineKgTools.Web.Tests;

/// <summary>把数据库提交停在半路，模拟很慢的保存。</summary>
internal sealed class PauseCommit : DbTransactionInterceptor
{
    public bool Armed { get; set; }

    /// <summary>占住线程等待，不让出。SQLite 的异步方法实际是同步执行的，数据库繁忙时就是这样。</summary>
    public bool Blocking { get; set; }
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
        TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        if (!Armed) return result;
        Entered.TrySetResult();
        if (Blocking) Release.Task.Wait(TimeSpan.FromSeconds(10), cancellationToken);
        else await Release.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        return result;
    }
}

/// <summary>停在写入之前。只有一条语句的保存不经过事务，用这个。</summary>
internal sealed class PauseSave : SaveChangesInterceptor
{
    public bool Armed { get; set; }
    public TaskCompletionSource Entered { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Arm() => (Armed, Entered, Release) =
        (true, new(TaskCreationOptions.RunContinuationsAsynchronously), new(TaskCreationOptions.RunContinuationsAsynchronously));

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        if (!Armed) return result;
        Armed = false;
        Entered.TrySetResult();
        await Release.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        return result;
    }
}

/// <summary>停在写进数据库之后、更新搜索索引之前。开着向量搜索时，这一步实际要等网络。</summary>
internal sealed class PauseIndex : DbCommandInterceptor, ISaveChangesInterceptor
{
    private DbContext? _written; // 更新索引用的还是保存时的上下文。这时别的页面读数据库，不能停下来
    public bool Armed { get; set; }
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        if (Armed && eventData.Context!.ChangeTracker.Entries().Any(e => e.Entity is MediaBase or Tag)) _written = eventData.Context;
        return new(result);
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
        CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        if (_written == null || eventData.Context != _written) return result;
        (_written, Armed) = (null, false);
        Entered.TrySetResult();
        await Release.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        return result;
    }
}

/// <summary>把待处理列表的一次读取停在半路：来源已经读出来，还没有交给页面。</summary>
internal sealed class PauseInbox : DbCommandInterceptor
{
    public bool Armed { get; set; }
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
        CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        // 查找孤立记录排在读取来源之后。只停下一次，之后的读取照常进行。
        if (!Armed || !command.CommandText.Contains("NOT EXISTS")) return result;
        Armed = false;
        Entered.TrySetResult();
        await Release.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        return result;
    }
}
