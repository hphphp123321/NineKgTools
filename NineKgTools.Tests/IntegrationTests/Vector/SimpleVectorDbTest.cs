using System.Collections.Generic;
using System.Threading.Tasks;
using NineKgTools.Core.Models.Vectors;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Core.Services.Vectors;
using Xunit;
using Xunit.Abstractions;

namespace NineKgTools.Tests;

/// <summary>
/// 简单的向量数据库测试
/// </summary>
public class SimpleVectorDbTest
{
    private readonly ITestOutputHelper _output;

    public SimpleVectorDbTest(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public async Task TestSqliteVectorDatabase_BasicOperations()
    {
        // 创建临时数据库文件配置
        var tempDbPath = Path.Combine(Path.GetTempPath(), $"test_vector_{Guid.NewGuid()}.db");
        var config = new VectorDbConfig
        {
            Provider = "sqlite",
            ConnectionString = $"Data Source={tempDbPath}", // 使用临时文件
            Dimension = 1536,
            BatchSize = 100
        };

        // 创建服务
        var vectorDb = new VectorService(config);
        
        // 初始化（确保集合被创建）
        await vectorDb.InitializeAsync();
        _output.WriteLine("向量数据库初始化成功");

        // 创建测试向量
        var testVector = new float[config.Dimension];
        for (int i = 0; i < testVector.Length; i++)
        {
            testVector[i] = (float)(i * 0.001); // 简单的测试向量
        }
        var embedding = new ReadOnlyMemory<float>(testVector);

        // 创建 TagVector 对象
        var tagVector = new TagVector
        {
            TagId = 1,
            Id = "tag_1", Text = "测试标签",
            Description = "这是一个测试标签",
            Embedding = embedding
        };
        
        var id = tagVector.Id;
        Assert.True(await vectorDb.PublishTagAsync(tagVector, () => Task.FromResult(true), CancellationToken.None));
        Assert.NotNull(await vectorDb.GetTagAsync(1, CancellationToken.None));

        // 用固定的本地向量执行 sqlite-vec 搜索，无需外部嵌入服务。
        var match = Assert.Single(await vectorDb.SearchTagsAsync(embedding, topK: 1, threshold: 0));
        Assert.Equal(id, match.Record.Id);

        // 更新向量
        tagVector.Description = "更新后的测试标签";
        Assert.True(await vectorDb.PublishTagAsync(tagVector, () => Task.FromResult(true), CancellationToken.None));
        Assert.Equal(tagVector.Description, (await vectorDb.GetTagAsync(1, CancellationToken.None))!.Description);
        _output.WriteLine("更新向量记录成功");

        // 删除向量
        await vectorDb.DeleteTagVectorAsync(id);
        Assert.Null(await vectorDb.GetTagAsync(1, CancellationToken.None));
        _output.WriteLine("删除向量记录成功");
        
        // 清理临时文件
        try
        {
            if (File.Exists(tempDbPath))
            {
                File.Delete(tempDbPath);
                _output.WriteLine($"清理临时数据库文件: {tempDbPath}");
            }
        }
        catch (Exception ex)
        {
            _output.WriteLine($"清理临时文件失败: {ex.Message}");
        }
    }
}
