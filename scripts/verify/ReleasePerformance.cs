using System.Diagnostics;
using System.Runtime;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services.Media;
using NineKgTools.Core.Services.Media.QueryParameters;
using NineKgTools.Core.Services.Tasks;
using NineKgTools.Core.Services.Tasks.IdentificationTasks;

namespace NineKgTools.Tests.IntegrationTests.Library;

// 仅由 performance-check.yml 注入两个独立的测试副本。保留逐轮结果，不以单次计时判定失败。
public sealed class ReleasePerformance : LibraryFixture
{
    private static long StealTicks() => File.ReadLines("/proc/stat")
        .Where(line => line.StartsWith("cpu0 ") || line.StartsWith("cpu1 "))
        .Sum(line => long.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[8]));

    [Fact]
    public async Task RescanAndFavorites()
    {
        const int items = 1000;
        for (var i = 1; i <= items; i++)
            await SaveAsync(Audio($"sample-{i:D4}.mp3", $"sample-{i:D4}", favorite: i % 2 == 0));

        using var scope = Root.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MediaDbContext>();
        Assert.Equal(items / 2, await db.MediaFavorites.CountAsync());
        var path = db.Database.GetDbConnection().DataSource;
        void Pooling(bool enabled) => db.Database.SetConnectionString(
            new SqliteConnectionStringBuilder { DataSource = path, Pooling = enabled }.ToString());

        Pooling(false);
        var filter = new MediaQueryParameters { FavoriteNames = ["默认收藏夹", "正在游玩"] };
        var sort = new MediaSortSpecification(MediaSortOption.FavoriteTimeDesc, db.MediaFavorites, filter.FavoriteNames);
        var page = sort.Apply(new MediaFilterSpecification(filter).Apply(db.Medias.AsNoTracking()
            .Include(m => m.Favorites).Include(m => m.Tags))).Take(4);
        var reference = (await page.ToListAsync()).Select(m => m.Id).ToArray();
        Assert.Equal(4, reference.Length);
        var measurements = new List<string>();
        async Task QueryAsync(string mode, int count)
        {
            var samples = new double[count];
            for (var i = 0; i < count; i++)
            {
                var start = Stopwatch.GetTimestamp();
                var result = await page.ToListAsync();
                samples[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                Assert.Equal(reference, result.Select(m => m.Id).ToArray());
            }
            measurements.Add(mode + "," + string.Join(",", samples.Select(t => FormattableString.Invariant($"{t:F4}"))));
        }
        await QueryAsync("early", 100);

        var tasks = Root.GetRequiredService<UnifiedTaskService>();
        using var process = Process.GetCurrentProcess();
        for (var round = 0; round < 9; round++)
        {
            var steal = StealTicks();
            var jit = JitInfo.GetCompilationTime();
            var pause = GC.GetTotalPauseDuration();
            var start = Stopwatch.GetTimestamp();
            var scan = new BatchSourceIdentificationTask(Root.GetRequiredService<IServiceScopeFactory>(), Folder,
                new IdentificationOptions { SkipCache = false }, maxDepth: 0, startMonitoringAfterCompletion: false);
            var children = await scan.CreateChildTasksAsync();
            Assert.Equal(items, children.Count);
            foreach (var task in children)
            {
                var result = await tasks.ExecuteTaskImmediatelyAsync(task);
                Assert.True(result.Success, result.ErrorMessage);
                Assert.Equal("Existing", result.ResultData!["outcome"]);
            }
            var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            jit = JitInfo.GetCompilationTime() - jit;
            pause = GC.GetTotalPauseDuration() - pause;
            var delta = StealTicks() - steal;
            process.Refresh();
            measurements.Add(FormattableString.Invariant(
                $"scan,{round},{elapsed:F3},{delta},{jit.TotalMilliseconds:F3},{pause.TotalMilliseconds:F3},{process.PeakWorkingSet64}"));
            Assert.Equal(0, Website.Calls);
        }

        for (var round = 0; round < 8; round++)
        {
            foreach (var pool in new[] { round % 2 == 0, round % 2 != 0 })
            {
                Pooling(pool);
                await QueryAsync(pool ? "pool" : "unpooled", 60);
            }
        }
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = true }.ToString());
        SqliteConnection.ClearPool(connection);
        await File.WriteAllLinesAsync(Environment.GetEnvironmentVariable("MEASUREMENTS")!, measurements);
    }
}
