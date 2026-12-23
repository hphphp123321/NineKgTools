using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Search;
using NineKgTools.Core.Models.Tags;
using NineKgTools.Core.Models.Tasks;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Progress;
using NineKgTools.Core.Services.Search;
using NineKgTools.Core.Services.Tags;
using NineKgTools.Core.Services.Tasks.Base;
using NineKgTools.Core.Services.Tasks.ScheduledTasks;
using NineKgTools.Core.Services.Vectors;

namespace NineKgTools.Tests.IntegrationTests.Library;

// 向量功能已启用，但向量库创建失败，或者被桌面端停用，这时拿不到向量服务。
public class VectorUnavailableTests : VectorLibraryFixture
{
    private readonly QueryRecorder _queries = new();

    protected override void ConfigureServices(IServiceCollection services, Config config) =>
        services.ConfigureDbContext<MediaDbContext>(options => options.AddInterceptors(_queries));

    [Fact]
    public async Task LibraryStaysEditable_SyncReadsNothing_AndCatchesUpAfterARestart()
    {
        var albums = new[] { Audio("1.mp3", "One"), Audio("2.mp3", "Two"), Audio("3.mp3", "Three") };
        await using (await StartAsync((_, _) => Task.FromResult(Valid())))
        {
            Root.GetRequiredService<Config>().Ai.Vector.Db.ConnectionString = "Data Source=vectors.db;Default Timeout=abc";
            foreach (var album in albums) await SaveAsync(album);
            var library = Root.GetRequiredService<ScopedOperation<MediaService>>();
            var edit = (await library.LoadEditAsync(albums[0].Id))!;
            edit.Draft.Title = "Changed";
            await library.SaveEditAsync(edit);
            var tags = Root.GetRequiredService<ScopedOperation<TagService>>();
            var group = await tags.RunAsync(s => s.AddTopTagAsync(new TopTag { Name = "Group" }));
            foreach (var name in new[] { "A", "B", "C" })
                await tags.RunAsync(s => s.AddTagAsync(new Tag { Name = name, TopTag = group }));
            var found = await Root.GetRequiredService<GlobalSearchService>().SearchAsync(new()
            {
                Query = "Changed",
                EnableVectorSearch = true,
                EntityTypes = SearchEntityTypes.Media
            });
            Assert.Null(found.ErrorMessage);
            Assert.Equal(SearchMode.TextFallback, found.Mode); // 退回关键词搜索
            Assert.Single(found.MediaResults);

            _queries.Clear();
            foreach (var result in new[] { await RunAsync<MediaVectorSyncTask>(), await RunAsync<TagVectorSyncTask>() })
            {
                Assert.False(result.Success);
                Assert.Contains("向量库不可用", result.ErrorMessage);
                Assert.Equal(0, result.FailedItems);
            }
            await Root.GetRequiredService<ScopedOperation<MediaVectorIndex>>().RunAsync(index => index.AfterCommitAsync(albums[0].Id));
            await Root.GetRequiredService<ScopedOperation<TagVectorIndex>>().RunAsync(async index =>
            {
                await index.InitializeAsync();
                await index.AfterCommitAsync(group.Id);
            });
            Assert.Empty(_queries);
            Assert.Equal(0, Requests);
        }

        // 改对连接串后重新启动
        await Root.DisposeAsync();
        await InitializeAsync();
        await using var server = await StartAsync((_, _) => Task.FromResult(Valid()));
        foreach (var result in new[] { await RunAsync<MediaVectorSyncTask>(), await RunAsync<TagVectorSyncTask>() })
        {
            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(3, result.ProcessedItems);
        }
        var vector = await Root.GetRequiredService<VectorService>().GetMediaVectorByMediaIdAsync(albums[0].Id);
        Assert.Equal("Changed", vector!.MediaTitle);
    }

    // 向量服务创建成功，文件却打不开，例如已经损坏。同步要先发现这一点，不能读完全库再逐条失败。
    [Fact]
    public async Task DamagedStore_FailsOnceBeforeRecordsAreRead()
    {
        await using var server = await StartAsync((_, _) => Task.FromResult(Valid()));
        await File.WriteAllTextAsync(Path.Combine(Folder, "vectors.db"), new string('x', 4096));
        foreach (var name in new[] { "One", "Two", "Three" }) await SaveAsync(Audio($"{name}.mp3", name));

        _queries.Clear();
        await Root.GetRequiredService<ScopedOperation<TagVectorIndex>>().RunAsync(index => index.InitializeAsync());
        foreach (var result in new[] { await RunAsync<MediaVectorSyncTask>(), await RunAsync<TagVectorSyncTask>() })
        {
            Assert.False(result.Success);
            Assert.Equal(1, result.FailedItems);
        }
        Assert.Empty(_queries);
        Assert.Equal(0, Requests);
    }

    private Task<TaskResult> RunAsync<T>() where T : ScheduledTaskBase =>
        Root.GetRequiredService<ScopedOperation<T>>().RunAsync(task => task.ExecuteAsync(
            Root.GetRequiredService<TaskProgressService>().CreateProgressReporter(task.TaskId, task.TaskName)));

    private sealed class QueryRecorder : DbCommandInterceptor, IEnumerable<string>
    {
        private readonly ConcurrentQueue<string> _queries = new();

        public override DbCommand CommandInitialized(CommandEndEventData eventData, DbCommand result)
        {
            _queries.Enqueue(result.CommandText);
            return result;
        }

        public void Clear() => _queries.Clear();
        public IEnumerator<string> GetEnumerator() => _queries.GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
