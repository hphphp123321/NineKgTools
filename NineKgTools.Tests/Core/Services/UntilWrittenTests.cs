using NineKgTools.Core.Services;

namespace NineKgTools.Tests.Core.Services;

/// <summary>保存写好就让界面接着用，见 <see cref="UntilWritten"/>。</summary>
public sealed class UntilWrittenTests
{
    /// <summary>界面线程：一次只做一件，其余的按先后排队。</summary>
    private sealed class Screen : SynchronizationContext
    {
        private readonly Queue<(SendOrPostCallback Work, object? State)> _waiting = [];

        public override void Post(SendOrPostCallback d, object? state) { lock (_waiting) _waiting.Enqueue((d, state)); }

        public void Run(Func<Task> work)
        {
            var before = Current;
            SetSynchronizationContext(this);
            try
            {
                var running = work();
                while (!running.IsCompleted)
                {
                    (SendOrPostCallback Work, object? State) next;
                    lock (_waiting) if (!_waiting.TryDequeue(out next)) continue;
                    next.Work(next.State);
                }
                running.GetAwaiter().GetResult();
            }
            finally { SetSynchronizationContext(before); }
        }
    }

    /// <summary>保存从头到尾没有让出过界面线程时，期间的输入排在后面。写好之后也要先轮到它，再由界面决定退不退出编辑。</summary>
    /// <param name="isIndexSlow">写好之后更新搜索索引，要等很久的网络。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InputDuringABlockingSave_ComesBeforeItReturns(bool isIndexSlow)
    {
        var (screen, order, index) = (new Screen(), new List<string>(), new TaskCompletionSource<string>());
        screen.Run(async () =>
        {
            order.Add(await UntilWritten.RunAsync<string>(written =>
            {
                screen.Post(_ => order.Add("输入"), null);
                written("写好了");
                return isIndexSlow ? index.Task : Task.FromResult("索引也好了");
            }));
        });
        Assert.Equal(["输入", "写好了"], order);
    }

    [Fact]
    public async Task FailedSave_ThrowsTheReason() =>
        Assert.Equal("重名", (await Assert.ThrowsAsync<InvalidOperationException>(() => UntilWritten.RunAsync(_ => throw new InvalidOperationException("重名")))).Message);
}
