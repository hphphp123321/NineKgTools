using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace NineKgTools.Web.Tests;

/// <summary>把数据库提交停在半路，模拟很慢的保存。</summary>
internal sealed class PauseCommit : DbTransactionInterceptor
{
    public bool Armed { get; set; }
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
        TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        if (!Armed) return result;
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
