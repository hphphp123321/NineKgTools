using NineKgTools.Core.Services.Configs;
using Xunit;

namespace NineKgTools.Tests.Services.Configs;

public sealed class ConfigStoreTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("ninekg-config-");
    private string Folder => Path.Combine(_root.FullName, "Config");
    public void Dispose() => _root.Delete(recursive: true);

    [Fact]
    public async Task ConcurrentFirstRunPublishesTwoCompleteFiles()
    {
        var stores = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => ConfigStore.OpenAsync(Folder)));
        Assert.All(stores, store => Assert.Equal(23333, store.Current.App.WebPort));
        Assert.Equal(["config.yaml", "tags.yaml"], Directory.GetFiles(Folder).Select(Path.GetFileName).Order());
        Assert.NotEmpty(await File.ReadAllTextAsync(stores[0].TagsPath));
    }

    [Fact]
    public async Task OpenSucceedsWhileThePublisherStillHoldsTheFile()
    {
        var store = await ConfigStore.OpenAsync(Folder);
        // Windows 改名后会短暂持有带删除权限的句柄。DeleteOnClose 申请同样的权限，可以稳定复现。
        using var publisher = new FileStream(store.ConfigPath, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.DeleteOnClose);
        var other = await ConfigStore.OpenAsync(Folder);
        Assert.Equal(store.Current.App.WebPort, other.Current.App.WebPort);
    }

    [Fact]
    public async Task RestartPreservesBothFilesAndOnlyRestoresMissingOnes()
    {
        var store = await ConfigStore.OpenAsync(Folder);
        var originalTags = await File.ReadAllTextAsync(store.TagsPath);
        var customConfig = "# keep this comment\n" + await File.ReadAllTextAsync(store.ConfigPath);
        const string customTags = "# custom tags\n[]\n";
        await File.WriteAllTextAsync(store.ConfigPath, customConfig);
        await File.WriteAllTextAsync(store.TagsPath, customTags);

        await ConfigStore.OpenAsync(Folder);
        Assert.Equal(customConfig, await File.ReadAllTextAsync(store.ConfigPath));
        Assert.Equal(customTags, await File.ReadAllTextAsync(store.TagsPath));

        File.Delete(store.ConfigPath);
        await ConfigStore.OpenAsync(Folder);
        Assert.Equal(customTags, await File.ReadAllTextAsync(store.TagsPath));
        await File.WriteAllTextAsync(store.ConfigPath, customConfig);
        File.Delete(store.TagsPath);
        await ConfigStore.OpenAsync(Folder);
        Assert.Equal(customConfig, await File.ReadAllTextAsync(store.ConfigPath));
        Assert.Equal(originalTags, await File.ReadAllTextAsync(store.TagsPath));
    }

    // 配置解析是严格的：文档里多写一个不存在的键，照着抄的用户就无法启动；少写的键则等于没有文档。
    [Fact]
    public async Task DocumentedFullExampleIsAcceptedAndListsTheSameSettingsAsTheShippedTemplate()
    {
        var doc = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "docs", "config.md"));
        var section = doc[doc.IndexOf("## 完整配置示例", StringComparison.Ordinal)..];
        const string fence = "```yaml";
        var start = section.IndexOf(fence, StringComparison.Ordinal) + fence.Length;
        var example = section[start..section.IndexOf("\n```", start, StringComparison.Ordinal)];

        Directory.CreateDirectory(Folder);
        await File.WriteAllTextAsync(Path.Combine(Folder, "config.yaml"), example);
        var documented = await ConfigStore.OpenAsync(Folder);
        var defaults = await ConfigStore.OpenAsync(Path.Combine(_root.FullName, "Defaults"));

        // 示例值可以和模板不同（代理、密钥、监控目录都是举例），但设置项本身必须一一对应。
        Assert.Equal(SettingPaths(await File.ReadAllTextAsync(defaults.ConfigPath)), SettingPaths(example));
        Assert.Equal(defaults.Current.Tasks.ScheduledTasks.Select(t => (t.Type, t.CronExpression)),
            documented.Current.Tasks.ScheduledTasks.Select(t => (t.Type, t.CronExpression)));
    }

    private static string[] SettingPaths(string yaml)
    {
        var stream = new YamlDotNet.RepresentationModel.YamlStream();
        stream.Load(new StringReader(yaml));
        var paths = new SortedSet<string>(StringComparer.Ordinal);
        void Walk(YamlDotNet.RepresentationModel.YamlNode node, string prefix)
        {
            if (node is not YamlDotNet.RepresentationModel.YamlMappingNode map) return;
            foreach (var (key, value) in map.Children)
            {
                var path = prefix + ((YamlDotNet.RepresentationModel.YamlScalarNode)key).Value;
                paths.Add(path);
                Walk(value, path + ".");
            }
        }
        Walk(stream.Documents[0].RootNode, "");
        return [.. paths];
    }

    [Theory]
    [InlineData("")]
    [InlineData("app: {}")]
    [InlineData("invalid: [sensitive-value")]
    [InlineData("app:\n  web_port: sensitive-value")]
    public async Task InvalidUserConfigFailsWithoutResetOrSecretInError(string contents)
    {
        Directory.CreateDirectory(Folder);
        var path = Path.Combine(Folder, "config.yaml");
        await File.WriteAllTextAsync(path, contents);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => ConfigStore.OpenAsync(Folder));
        Assert.Contains(path, error.Message);
        Assert.DoesNotContain("sensitive-value", error.ToString());
        Assert.Equal(contents, await File.ReadAllTextAsync(path));
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")] // Windows 上保存的配置
    public async Task RetiredQueuePathIsRejectedAndNeverSerialized(string newLine)
    {
        var store = await ConfigStore.OpenAsync(Folder);
        await store.SaveAsync();
        var yaml = await File.ReadAllTextAsync(store.ConfigPath);
        Assert.DoesNotContain("hangfire_path", yaml);
        var retired = yaml.Replace("database:", "database:\n  hangfire_path: jobs.db").ReplaceLineEndings(newLine);
        await File.WriteAllTextAsync(store.ConfigPath, retired);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => ConfigStore.OpenAsync(Folder));
        Assert.Equal(retired, await File.ReadAllTextAsync(store.ConfigPath));

        // 旧配置升级时会遇到：要说清删哪一行、保留哪一行。
        var line = Array.IndexOf(retired.Split(newLine), "  hangfire_path: jobs.db") + 1;
        Assert.NotEqual(0, line);
        Assert.Contains($"第 {line} 行的 hangfire_path", error.Message);
        Assert.Contains("path 是媒体库数据库的位置，要保留", error.Message);
    }

    [Fact]
    public async Task UnknownSettingIsNamedWithoutItsValue()
    {
        Directory.CreateDirectory(Folder);
        await File.WriteAllTextAsync(Path.Combine(Folder, "config.yaml"), "ai:\n  api_kee: sensitive-value");
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => ConfigStore.OpenAsync(Folder));
        Assert.Contains("第 2 行的 api_kee", error.Message);
        Assert.DoesNotContain("sensitive-value", error.ToString());
    }

    [Fact]
    public async Task UnusableMountNamesDirectoryAndRequiredPermissions()
    {
        await File.WriteAllTextAsync(Folder, "blocking file");
        var error = await Assert.ThrowsAsync<IOException>(() => ConfigStore.OpenAsync(Folder));
        Assert.Contains(Folder, error.Message);
        Assert.Contains("读写权限", error.Message);
        Assert.Equal("blocking file", await File.ReadAllTextAsync(Folder));
    }

    [Fact]
    public async Task SaveAndResetAreScopedToTheOpenedDirectoryAndBackUpExactContent()
    {
        var store = await ConfigStore.OpenAsync(Folder);
        var other = await ConfigStore.OpenAsync(Path.Combine(_root.FullName, "other"));
        var config = store.Current;
        config.App.WebPort = 42001;
        await store.SaveAsync();
        var saved = await File.ReadAllBytesAsync(store.ConfigPath);
        Assert.Equal(42001, (await ConfigStore.OpenAsync(Folder)).Current.App.WebPort);
        Assert.Equal(23333, (await ConfigStore.OpenAsync(Path.GetDirectoryName(other.ConfigPath)!)).Current.App.WebPort);

        await File.WriteAllTextAsync(store.TagsPath, "# custom");
        await File.WriteAllTextAsync(Path.Combine(Folder, "config.example.yaml"), "stale template");
        var backup = await store.ResetAsync();
        Assert.Equal(saved, await File.ReadAllBytesAsync(backup));
        Assert.Equal(23333, config.App.WebPort);
        Assert.Equal(23333, (await ConfigStore.OpenAsync(Folder)).Current.App.WebPort);
        Assert.Equal("# custom", await File.ReadAllTextAsync(store.TagsPath));
        Assert.NotEqual(backup, await store.ResetAsync());
        Assert.Equal(saved, await File.ReadAllBytesAsync(backup));
    }

    // 这些内容在 YAML 里另有含义，保存时少了引号，重启后就会变成空值或缺字。
    [Theory]
    [InlineData("null")]
    [InlineData("~")]
    [InlineData("\ttab\t")]
    [InlineData("a: b #c 'd' \"e\"")]
    public async Task SavedSecretsAreReadBackUnchanged(string secret)
    {
        var store = await ConfigStore.OpenAsync(Folder);
        store.Current.App.Proxy.ProxyPassword = secret;
        store.Current.Ai.OpenAi.ApiKey = secret;
        await store.SaveAsync();
        var reopened = (await ConfigStore.OpenAsync(Folder)).Current;
        Assert.Equal(secret, reopened.App.Proxy.ProxyPassword);
        Assert.Equal(secret, reopened.Ai.OpenAi.ApiKey);
    }

    [Fact]
    public async Task FailedReplacementKeepsReadOnlyOriginalAndRemovesTemporaryFile()
    {
        var store = await ConfigStore.OpenAsync(Folder);
        var original = await File.ReadAllBytesAsync(store.ConfigPath);
        store.Current.App.WebPort = 42002;
        var file = new FileInfo(store.ConfigPath) { IsReadOnly = true };
        try
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => store.SaveAsync());
            Assert.Equal(original, await File.ReadAllBytesAsync(store.ConfigPath));
            Assert.Empty(Directory.GetFiles(Folder, "*.tmp"));
        }
        finally
        {
            file.IsReadOnly = false;
        }
        await store.SaveAsync();
        Assert.Equal(42002, (await ConfigStore.OpenAsync(Folder)).Current.App.WebPort);
    }

    [Fact]
    public async Task CopyDoesNotShareTaskOrSearchSettings()
    {
        var original = (await ConfigStore.OpenAsync(Folder)).Current;
        var copy = original.Copy();
        Assert.NotSame(original.Tasks.CacheCleanup, copy.Tasks.CacheCleanup);
        Assert.NotSame(original.TagMatching, copy.TagMatching);
        Assert.NotSame(original.Search.TextSearch, copy.Search.TextSearch);
    }
}
