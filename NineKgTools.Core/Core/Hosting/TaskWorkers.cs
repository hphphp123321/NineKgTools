using Hangfire;
using Hangfire.MemoryStorage;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.Services.Configs;

namespace NineKgTools.Core.Hosting;

/// <summary>两个宿主各自启动两组工作线程，批次、监控和定时任务只占用普通线程。</summary>
public static class TaskWorkers
{
    public const string IdentificationQueue = "identification";

    public static void AddTaskWorkers(this IServiceCollection services, string host, TaskConfig tasks)
    {
        services.AddHangfire(c => c
            .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
            .UseSimpleAssemblyNameTypeSerializer()
            .UseRecommendedSerializerSettings()
            .UseSerilogLogProvider()
            .UseMemoryStorage());

        // 由业务任务决定重试策略。Hangfire 的默认过滤器是进程级的。
        GlobalJobFilters.Filters.Remove<AutomaticRetryAttribute>();
        GlobalJobFilters.Filters.Add(new AutomaticRetryAttribute { Attempts = 0 });

        services.AddHangfireServer(o => ConfigureGeneral(o, host));
        services.AddHangfireServer(o => ConfigureIdentification(o, host, tasks));
    }

    internal static void ConfigureGeneral(BackgroundJobServerOptions options, string host)
    {
        options.ServerName = $"{Environment.MachineName}:{host}";
        options.Queues = ["critical", "high", "default", "low", "background"];
        options.WorkerCount = Environment.ProcessorCount * 2;
    }

    internal static void ConfigureIdentification(BackgroundJobServerOptions options, string host, TaskConfig? config)
    {
        options.ServerName = $"{Environment.MachineName}:{host}-Identification";
        options.Queues = [IdentificationQueue];
        options.WorkerCount = IdentificationLimit(config);
    }

    public static int IdentificationLimit(TaskConfig? config) =>
        Math.Max(1, config?.MaxConcurrentIdentificationTasks ?? 5);
}
