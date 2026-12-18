namespace NineKgTools.Core.Models.Media;

/// <summary>
/// 相关人员，例如声优、音乐、画师等
/// </summary>
public class Creator
{
    public int Id { get; set; }
    public required string Name { get; set; }

    public Image? Avatar { get; set; }

    public required List<CreatorType> Types { get; set; }

    /// <summary>
    /// 别名列表
    /// </summary>
    public List<string> AliasNames { get; set; } = new();

    public string? Description { get; set; }

    public string? DescriptionTranslated { get; set; }

    /// <summary>
    /// 反向导航属性：该创作者关联的所有媒体
    /// </summary>
    public List<MediaBase> Medias { get; set; } = new();

    /// <summary>详情页保存，以提交的内容为准，取消勾选的职责类型也会移除。</summary>
    public void Update(Creator creator)
    {
        Name = creator.Name;
        Avatar = creator.Avatar;
        Types = creator.Types.Distinct().ToList();
        AliasNames = creator.AliasNames;
        Description = creator.Description;
        DescriptionTranslated = creator.DescriptionTranslated;
    }

    /// <summary>
    /// 入库或合并时遇到已有人物，只补充空缺。站点资料通常只有名字，不能覆盖已维护的名称、别名和描述。
    /// </summary>
    public void Merge(Creator incoming)
    {
        Types = Types.Union(incoming.Types).ToList();
        AliasNames = AliasNames.Union(incoming.AliasNames.Append(incoming.Name))
            .Where(alias => !string.IsNullOrWhiteSpace(alias) && alias != Name).ToList();
        Avatar ??= incoming.Avatar;
        if (string.IsNullOrWhiteSpace(Description)) Description = incoming.Description;
        if (string.IsNullOrWhiteSpace(DescriptionTranslated)) DescriptionTranslated = incoming.DescriptionTranslated;
    }

    public string GetCreatorLink()
    {
        return $"/creator/{Id}";
    }
}

public enum CreatorType
{
    Author, // 作者
    Illustrator, // 画师
    Musician, // 音乐
    ScreenWriter, // 编剧
    VoiceActor, // 声优
    Director, // 导演
    Actor, // 演员
}