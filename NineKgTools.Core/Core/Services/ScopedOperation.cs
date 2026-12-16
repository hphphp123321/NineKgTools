using Microsoft.Extensions.DependencyInjection;

namespace NineKgTools.Core.Services;

/// <summary>
/// 长生命周期的界面持有此入口。每次调用解析一次服务，操作结束即释放整组依赖。
/// 回调须完成查询再返回，不得返回服务、延迟查询或依赖作用域的流。
/// </summary>
public sealed class ScopedOperation<TService>(IServiceScopeFactory scopes) where TService : notnull
{
    public TResult Run<TResult>(Func<TService, TResult> operation)
    {
        using var scope = scopes.CreateScope();
        return operation(scope.ServiceProvider.GetRequiredService<TService>());
    }

    public async Task RunAsync(Func<TService, Task> operation)
    {
        await using var scope = scopes.CreateAsyncScope();
        await operation(scope.ServiceProvider.GetRequiredService<TService>());
    }

    public async Task<TResult> RunAsync<TResult>(Func<TService, Task<TResult>> operation)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await operation(scope.ServiceProvider.GetRequiredService<TService>());
    }
}
