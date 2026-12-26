using System.Diagnostics;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>站点先不答复，等测试放行，见 <see cref="LibraryFixture.HoldSite"/>。</summary>
/// <param name="limit">两边都最多等这么久。</param>
/// <param name="findEnded">有没有识别已经结束了，是怎么结束的。还没有时为空。</param>
internal sealed class SlowSite(TimeSpan limit, Func<string?> findEnded)
{
    private readonly long _startedAt = Stopwatch.GetTimestamp();
    private readonly TaskCompletionSource _asked = new(TaskCreationOptions.RunContinuationsAsynchronously), _answered = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>站点收到了请求，等到可以答复。</summary>
    public async Task HoldAsync(CancellationToken ct)
    {
        _asked.TrySetResult();
        await _answered.Task.WaitAsync(limit, ct);
    }

    /// <summary>等到站点收到请求。没有请求站点、识别就结束了的，马上说是怎么结束的，不会等到期限。</summary>
    /// <param name="meanwhile">等的时候隔一会儿做一次。</param>
    public async Task UntilAskedAsync(Action? meanwhile = null)
    {
        while (!_asked.Task.IsCompleted)
        {
            if (findEnded() is { } ended && !_asked.Task.IsCompleted) Assert.Fail($"没有请求站点，识别就结束了：{ended}");
            if (Stopwatch.GetElapsedTime(_startedAt) > limit) Assert.Fail($"等了 {limit.TotalSeconds} 秒，站点还没有收到请求，识别也没有结束。");
            meanwhile?.Invoke();
            await Task.WhenAny(_asked.Task, Task.Delay(200));
        }
    }

    public void Answer() => _answered.TrySetResult();
}
