using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Http;
using NineKgTools.Core.Services.Logger;
using NineKgTools.Core.Services.Tags;
using NineKgTools.Tests.IntegrationTests.Library;
using Serilog;
using Serilog.Events;

namespace NineKgTools.Tests.Services.Configs;

// 设置界面改完就应该生效或至少不出错的几项配置。
public class RuntimeConfigTests : LibraryFixture
{
    [Fact]
    public void ProxyCopy_IsIndependentAndTreatsBlankAddressAsNotConfigured()
    {
        var app = new AppConfig { WebHost = "::", Proxy = new ProxyConfig { ProxyAddr = "http://127.0.0.1:7890" } };
        var editing = app.Copy();
        editing.Proxy.ProxyAddr = "http://unsaved.example:1";
        // 设置页直接绑定副本：没保存的输入不能影响正在使用的配置。
        Assert.Equal("http://127.0.0.1:7890", app.Proxy.ProxyAddr);

        editing.Proxy.ProxyAddr = "   ";
        editing.Proxy.ProxyUser = "";
        var saved = editing.Copy();
        Assert.Null(saved.Proxy.ProxyAddr);
        Assert.Null(saved.Proxy.ProxyUser);
        Assert.False(saved.Proxy.IsConfigured);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(null)]
    public void BlankProxyAddress_DoesNotBreakOutgoingRequests(string? address)
    {
        var config = Root.GetRequiredService<Config>();
        config.App.Proxy = new ProxyConfig { ProxyAddr = address };
        // 清空代理输入框后保存的是空字符串，之前每个请求都会在解析代理地址时失败。
        using var client = new HttpService(config).GetDefaultHttpClient();
        Assert.NotNull(client);
    }

    [Fact]
    public async Task LogLevel_FollowsTheSavedConfigWithoutARestart()
    {
        var store = Root.GetRequiredService<ConfigStore>();
        Directory.CreateDirectory(Path.GetDirectoryName(store.ConfigPath)!);
        var config = store.Current;
        config.Log = new LogConfig
        {
            LogTypes = [], LogPath = "", LogServer = "", LogTemplate = "{Message}", LogLevel = LogEventLevel.Warning
        };
        var (service, others) = (Root.GetRequiredService<LoggerService>(), Log.Logger); // 同时在跑的别的测试用的
        try
        {
            service.ConfigureLogger();
            var logger = Log.Logger;
            Assert.False(logger.IsEnabled(LogEventLevel.Debug));

            // 设置页保存时整体替换 Config.Log，日志服务不能还盯着启动时的那份。
            var edited = config.Log.Copy();
            edited.LogLevel = LogEventLevel.Debug;
            config.Log = edited;
            await store.SaveAsync();
            Assert.True(logger.IsEnabled(LogEventLevel.Debug));

            config.Log.LogLevel = LogEventLevel.Error;
            await store.SaveAsync();
            Assert.False(logger.IsEnabled(LogEventLevel.Warning));
        }
        finally
        {
            Log.CloseAndFlush();
            Log.Logger = others;
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("# 只有注释\n")]
    [InlineData("tags:\n")]
    [InlineData("tags:\n- name: 空分组\n")]
    public async Task EmptyTagsFile_MeansNoPresetTagsInsteadOfAStartupCrash(string contents)
    {
        var path = Path.Combine(Folder, "tags.yaml");
        await File.WriteAllTextAsync(path, contents);
        using var scope = Root.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDbContext>();
        await TagCatalog.SeedAsync(db, path);
        Assert.False(await db.Tags.AnyAsync());
    }
}
