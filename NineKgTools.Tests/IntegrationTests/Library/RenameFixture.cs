using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Files;
using NineKgTools.Core.Services.Tasks;

namespace NineKgTools.Tests.IntegrationTests.Library;

/// <summary>在监视文件夹里登记好作品，再改名，看记录跟到了哪里。</summary>
/// <param name="patience">存储没有答复时等几秒。</param>
public abstract class RenameFixture(double patience) : LibraryFixture, IDisposable
{
    protected static readonly bool IsMac = OperatingSystem.IsMacOS(); // 通知来得慢，挨得很近的几次改名还会合并成一条

    // 再看一次的间隔设得很长，测试里能跟过去就说明不是碰巧等到的
    private protected readonly HungStorage _storage = new() { Limit = TimeSpan.FromSeconds(1), PatientLimit = TimeSpan.FromSeconds(patience), RetryAfter = TimeSpan.FromMinutes(5) };

    private protected ScopedOperation<T> Use<T>() where T : notnull => Root.GetRequiredService<ScopedOperation<T>>();
    private protected MonitorService Monitor => Root.GetRequiredService<MonitorService>();

    protected override void ConfigureServices(IServiceCollection services, Config config)
    {
        services.RemoveAll<StorageProbe>();
        services.AddSingleton<StorageProbe>(_storage);
        Website.RespondAsync = (_, _) => Task.FromResult<WorkMetadata?>(null);
    }

    public void Dispose() => _storage.Recover();

    private protected string At(params string[] parts) => Path.Combine([Folder, .. parts]);

    private protected static string Write(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private protected async Task ImportAsync(string path, string title) =>
        await Use<FilesService>().RunAsync(async s => await s.CommitAsync((await s.BeginManualAddAsync(path)).CreateDraft(title, TopCategory.Audio)));

    private protected async Task StageAsync(string path, string title) =>
        await Use<FilesService>().RunAsync(async s => await s.SavePendingAsync((await s.BeginManualAddAsync(path)).CreateDraft(title, TopCategory.Audio)));

    /// <summary>登记的位置和标题，待入库的候选也算。</summary>
    private protected Task<string[]> RowsAsync() => Use<MediaDbContext>().RunAsync(async db =>
    {
        var pending = (await db.PendingIdentifications.AsNoTracking().ToListAsync()).ToDictionary(p => p.MediaSourceId, p => JsonDocument.Parse(p.MediaBaseJson).RootElement.GetProperty("Title").GetString());
        return (await db.MediaSources.AsNoTracking().Include(s => s.MediaBase).ToListAsync())
            .Select(s => $"{Path.GetRelativePath(Folder, s.FullPath).Replace('\\', '/')} = {s.MediaBase?.Title ?? pending.GetValueOrDefault(s.Id)}").Order().ToArray();
    });

    private protected static async Task UntilAsync(Func<Task<bool>> condition, int seconds = 30)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        while (!await condition()) await Task.Delay(50, timeout.Token);
    }

    private protected Task UntilAsync(Func<bool> condition) => UntilAsync(() => Task.FromResult(condition()));

    private protected async Task UntilRowsAsync(params string[] rows)
    {
        try { await UntilAsync(async () => (await RowsAsync()).SequenceEqual(rows.Order())); }
        catch (OperationCanceledException) { Assert.Equal(rows.Order(), await RowsAsync()); }
    }

    /// <summary>测试里的文件都是刚建好的，当作一小时以前就有了。刚建好的和改名之后才换上的分不清。</summary>
    private protected void PretendTheyAreOld() =>
        _storage.Alter = (_, found) => found.Identity is { } identity ? found with { Identity = Shift(identity, TimeSpan.FromHours(-1)) } : found;

    /// <summary>一个接一个地改名。macOS 上等通知到了再改下一个，已经处理完的看不到，等一秒。</summary>
    private protected async Task RenameAsync(params (string From, string To)[] names)
    {
        foreach (var (from, to) in names)
        {
            Directory.Move(At(from), At(to));
            for (var i = 0; IsMac && i < 20 && !Monitor.FindBeingRenamed().Contains(At(to)); i++) await Task.Delay(50);
        }
    }

    private protected static string Shift(string identity, TimeSpan by, string? index = null)
    {
        var parts = identity.Split(':');
        parts[2] = index ?? parts[2];
        parts[3] = (Convert.ToInt64(parts[3], 16) + (parts[0] == "win" ? by.Ticks : (long)by.TotalSeconds)).ToString("x");
        return string.Join(':', parts);
    }

    private protected Task StartUpAsync() => Use<FilesService>().RunAsync(s => s.StartProcessConfiguredFolders());

    private protected static void Move(params (string From, string To)[] names)
    {
        foreach (var (from, to) in names) Directory.Move(from, to);
    }

    /// <summary>作品、它的来源编号和入口文件。编号不变，收藏、评分和相关作品就都还在。</summary>
    private protected Task<string[]> LinksAsync() => Use<MediaDbContext>().RunAsync(async db =>
        (await db.MediaSources.AsNoTracking().Include(s => s.MediaBase).Where(s => s.MediaBase != null).ToListAsync())
            .Select(s => $"{s.MediaBase!.Title} #{s.Id} {(s.EntryFilePath == null ? "" : Path.GetRelativePath(Folder, s.EntryFilePath).Replace('\\', '/'))}").Order().ToArray());
}
