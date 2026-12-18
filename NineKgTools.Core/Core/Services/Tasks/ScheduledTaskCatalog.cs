using System.Collections.Frozen;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.Services.Tasks.Base;

namespace NineKgTools.Core.Services.Tasks;

/// <summary>注册表只保存定义。每次执行都在独立的异步作用域中创建任务。</summary>
public sealed class ScheduledTaskCatalog(IEnumerable<ScheduledTaskRegistration> definitions)
{
    private readonly FrozenDictionary<string, ScheduledTaskRegistration> _byKey =
        definitions.ToFrozenDictionary(item => item.Key, StringComparer.OrdinalIgnoreCase);

    public int Count => _byKey.Count;
    public ScheduledTaskRegistration? Find(string key) => _byKey.GetValueOrDefault(key);
}

public sealed record ScheduledTaskRegistration(string Key, string DisplayName,
    Func<IServiceProvider, ScheduledTaskBase> Create);

public static class ScheduledTaskRegistrationExtensions
{
    public static IServiceCollection AddScheduledTask<T>(this IServiceCollection services, string key, string displayName)
        where T : ScheduledTaskBase
    {
        services.AddTransient<T>();
        return services.AddSingleton(new ScheduledTaskRegistration(key, displayName, sp => sp.GetRequiredService<T>()));
    }
}
