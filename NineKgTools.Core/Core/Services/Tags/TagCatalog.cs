using Microsoft.EntityFrameworkCore;
using NineKgTools.Core.DbContexts;
using NineKgTools.Core.Models.Tags;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace NineKgTools.Core.Services.Tags;

/// <summary>首次建库与演示库生成共用同一个标签导入入口。</summary>
public static class TagCatalog
{
    public static async Task SeedAsync(MediaDbContext db, string tagsPath)
    {
        if (await db.Tags.AnyAsync()) return;
        var groups = await GetTagsFromYamlAsync(tagsPath);
        var existing = await db.TopTags.ToListAsync();
        foreach (var group in groups)
        {
            var parent = existing.FirstOrDefault(t => t.Name == group.Name);
            if (parent == null)
            {
                db.TopTags.Add(group);
                continue;
            }

            foreach (var tag in group.Tags.ToArray())
                db.Tags.Add(new Tag { Name = tag.Name, Description = tag.Description, TopTag = parent });
        }
        await db.SaveChangesAsync();
    }

    private static async Task<List<TopTag>> GetTagsFromYamlAsync(string yamlFilePath)
    {
        var tagTypes = new List<TopTag>();

        var deserializer = new DeserializerBuilder()
            .WithNamingConvention(UnderscoredNamingConvention.Instance)
            .Build();

        var yamlData = await File.ReadAllTextAsync(yamlFilePath);
        var yamlTags = deserializer.Deserialize<YamlTags>(yamlData);

        foreach (var yamlTagType in yamlTags.Tags)
        {
            var tagType = new TopTag
            {
                Id = yamlTagType.Id,
                Name = yamlTagType.Name
            };

            tagTypes.Add(tagType);

            foreach (var yamlTag in yamlTagType.Tags)
            {
                var tag = new Tag(yamlTag.Id, yamlTag.Name, yamlTag.Description)
                {
                    TopTag = tagType,
                };
                tagType.Tags.Add(tag);
            }
        }

        return tagTypes;
    }
}
