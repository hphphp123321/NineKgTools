using Microsoft.Extensions.DependencyInjection;
using NineKgTools.Core.Models.Tags;
using NineKgTools.Core.Services;
using NineKgTools.Core.Services.Tags;
using NineKgTools.Tests.IntegrationTests.Library;
using MatchType = NineKgTools.Core.Models.Tags.MatchType;

namespace NineKgTools.Tests;

public class VectorDatabaseTests : VectorLibraryFixture
{
    private ScopedOperation<TagService> Tags => Root.GetRequiredService<ScopedOperation<TagService>>();

    private async Task AddTagsAsync()
    {
        var group = await Tags.RunAsync(s => s.AddTopTagAsync(new TopTag { Name = "类型" }));
        foreach (var name in new[] { "动作游戏", "角色扮演", "恐怖游戏", "像素风格", "写实风格" })
            await Tags.RunAsync(s => s.AddTagAsync(new Tag { Name = name, TopTag = group }));
    }

    [Fact]
    public async Task VectorMatching_SelectsNearestTagInsteadOfOrthogonalCandidates()
    {
        // 每对词使用同一坐标轴，其他候选与查询正交。中文、日文等内容会被客户端编码为 JSON。
        var pairs = new[]
        {
            ("动作类游戏", "动作游戏"), ("RPG游戏", "角色扮演"), ("恐怖惊悚", "恐怖游戏"),
            ("8位像素", "像素风格"), ("真实画面", "写实风格")
        };
        await using var server = await StartAsync((text, _) =>
        {
            var axis = Array.FindIndex(pairs, pair => text.Contains(pair.Item1) || text.Contains(pair.Item2));
            return Task.FromResult(Valid(axis));
        });
        await AddTagsAsync();
        var matching = Root.GetRequiredService<ScopedOperation<TagMatchingService>>();
        foreach (var (query, expected) in pairs)
        {
            var result = await matching.RunAsync(s => s.FindBestMatchAsync(query));
            Assert.Equal(MatchType.Vector, result!.MatchType);
            Assert.Equal(expected, result.Tag!.Name);
            Assert.Equal(1, result.Confidence, 5);
        }
    }

    [Fact]
    public async Task ExactMatch_WorksWithoutVectors()
    {
        await AddTagsAsync();
        var result = await Root.GetRequiredService<ScopedOperation<TagMatchingService>>()
            .RunAsync(s => s.FindBestMatchAsync("动作游戏"));
        Assert.Equal("动作游戏", result!.Tag!.Name);
        Assert.Equal(MatchType.Exact, result.MatchType);
        Assert.Equal(1, result.Confidence);
    }

    [Fact]
    public async Task Tags_RoundTripWithTheirGroup()
    {
        await AddTagsAsync();
        var all = await Tags.RunAsync(s => s.GetAllTagsAsync());
        Assert.Equal(5, all.Count);
        Assert.All(all, tag => Assert.Equal("类型", tag.TopTag.Name));
    }
}
