using Microsoft.Data.Sqlite;
using NineKgTools.Core.Models.Vectors;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Vectors;

namespace NineKgTools.Tests;

public class SimpleVectorDbTest
{
    [Fact]
    public async Task QuotedPath_StoresRetrievesAndRejectsLateUpdates()
    {
        var folder = Directory.CreateTempSubdirectory("vector-");
        try
        {
            var path = Path.Combine(folder.FullName, "quoted;directory", "test.db");
            var config = new VectorDbConfig
            {
                ConnectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()
            };
            using var store = new VectorService(config);
            var values = new float[BaseVector.Dimensions];
            values[0] = 1;
            var tag = new TagVector { TagId = 1, Id = "tag_1", Text = "测试标签", Embedding = values };

            Assert.True(await store.PublishTagAsync(tag, () => Task.FromResult(true), default));
            Assert.True(File.Exists(path));
            Assert.NotNull(await store.GetTagAsync(1, default));
            var hit = Assert.Single(await store.SearchTagsAsync(values, topK: 1, threshold: 0));
            Assert.Equal(tag.Id, hit.Record.Id);

            tag.Description = "更新后的描述";
            Assert.True(await store.PublishTagAsync(tag, () => Task.FromResult(true), default));
            tag.Description = "过时的结果";
            Assert.False(await store.PublishTagAsync(tag, () => Task.FromResult(false), default));
            Assert.Equal("更新后的描述", (await store.GetTagAsync(1, default))!.Description);
        }
        finally { folder.Delete(recursive: true); }
    }
}
