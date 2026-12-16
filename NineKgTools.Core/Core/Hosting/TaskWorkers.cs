using Hangfire;
using NineKgTools.Core.Services.Configs;

namespace NineKgTools.Core.Hosting;

/// <summary>两个宿主各自启动两组工作线程，批次、监控和定时任务只占用普通线程。</summary>
public static class TaskWorkers
{
    public const string IdentificationQueue = "identification";

    public static void ConfigureGeneral(BackgroundJobServerOptions options, string host)
    {
        options.ServerName = $"{Environment.MachineName}:{host}";
        options.Queues = ["critical", "high", "default", "low", "background"];
        options.WorkerCount = Environment.ProcessorCount * 2;
    }

    public static void ConfigureIdentification(BackgroundJobServerOptions options, string host, TaskConfig? config)
    {
        options.ServerName = $"{Environment.MachineName}:{host}-Identification";
        options.Queues = [IdentificationQueue];
        options.WorkerCount = IdentificationLimit(config);
    }

    public static int IdentificationLimit(TaskConfig? config) =>
        Math.Max(1, config?.MaxConcurrentIdentificationTasks ?? 5);
}
