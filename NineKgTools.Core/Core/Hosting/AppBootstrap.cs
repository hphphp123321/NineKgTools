using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Logger;
using Serilog;

namespace NineKgTools.Core.Hosting;

/// <summary>Web 与 Desktop 共用的日志、服务注册和应用生命周期。</summary>
public static class AppBootstrap
{
    public static LoggerService ConfigureLogger(Config config)
    {
        var logger = new LoggerService(config);
        logger.ConfigureLogger();
        Log.Information("初始化日志完成");
        return logger;
    }

    /// <summary>
    /// 注册 Config / Logger / MediaDbContext / 业务服务到 DI 容器。
    /// </summary>
    public static void ConfigureCoreServices(IServiceCollection services, ConfigStore store, LoggerService logger)
    {
        var config = store.Current;
        Directory.CreateDirectory(config.Cache.Path);
        services.AddSingleton(store);
        services.AddSingleton(config);
        services.AddSingleton(logger);
        // 日志级别跟随每次保存的配置，Web 和桌面端的设置界面都不需要单独通知。
        store.Saved += logger.ApplyLevel;

        var connectionString = config.Database.GetConnectionString();
        var dbPath = config.Database.Path;
        var dbDir = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrEmpty(dbDir))
        {
            Directory.CreateDirectory(dbDir);
        }

        // 只有配置和工厂在进程内共享。直接注入的上下文仍为 scoped，工厂创建的上下文由调用方释放。
        var sensitiveLogging = Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT") == "Development"
            && Environment.GetEnvironmentVariable("NINEKG_EF_SENSITIVE_LOGGING") == "true";
        services.AddDbContextFactory<MediaDbContext>(options =>
            options.UseSqlite(connectionString, sqlite => sqlite
                    .UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery)
                    // EF 10 默认逐项传参。大媒体库的 ID 列表会超过 SQLite 的变量上限。
                    .UseParameterizedCollectionMode(ParameterTranslationMode.Parameter))
                .EnableSensitiveDataLogging(sensitiveLogging));

        services.AddNineKgToolsService();
    }

    /// <summary>
    /// 启动期：DB schema 迁移 + Core 业务初始化（标签/分类/收藏夹/向量库等）。
    /// 调用方应在 ConfigureCoreServices 之后、应用启动监听前调用。
    /// </summary>
    public static async Task RunStartupAsync(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var sp = scope.ServiceProvider;

        var dbContext = sp.GetRequiredService<MediaDbContext>();
        try
        {
            await MediaDbContextMigrator.EnsureSchemaAsync(dbContext);
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "媒体库未就绪，已停止业务初始化。{Reason}", ex.Message);
            throw;
        }

        await sp.InitNineKgToolsService();
    }

    /// <summary>
    /// 应用启动后调用：拉起文件夹监控、定时任务等需要 ApplicationStarted 后才能跑的工作。
    /// </summary>
    public static async Task RunAfterStartupAsync(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        await scope.ServiceProvider.AfterAppStartup();
    }

    /// <summary>
    /// 应用停止时清理资源（停止文件夹监控 + 刷日志）。
    /// </summary>
    public static void ShutdownCleanup(IServiceProvider services)
    {
        StopFolderMonitors(services);
        Log.CloseAndFlush();
    }

    public static void StopFolderMonitors(IServiceProvider services)
    {
        Log.Information("应用正在停止...");

        try
        {
            services.GetRequiredService<MonitorService>().Dispose();
            Log.Information("已停止所有文件夹监控");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "停止文件夹监控时发生错误");
        }
    }
}
