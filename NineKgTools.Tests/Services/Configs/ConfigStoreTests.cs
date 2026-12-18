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

    [Theory]
    [InlineData("")]
    [InlineData("app: {}")]
    [InlineData("invalid: [sensitive-value")]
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

    [Fact]
    public async Task RetiredQueuePathIsRejectedAndNeverSerialized()
    {
        var store = await ConfigStore.OpenAsync(Folder);
        await store.SaveAsync();
        var yaml = await File.ReadAllTextAsync(store.ConfigPath);
        Assert.DoesNotContain("hangfire_path", yaml);
        var retired = yaml.Replace("database:", "database:\n  hangfire_path: jobs.db");
        await File.WriteAllTextAsync(store.ConfigPath, retired);
        await Assert.ThrowsAsync<InvalidDataException>(() => ConfigStore.OpenAsync(Folder));
        Assert.Equal(retired, await File.ReadAllTextAsync(store.ConfigPath));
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
