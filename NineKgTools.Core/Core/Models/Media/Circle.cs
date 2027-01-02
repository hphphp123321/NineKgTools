namespace NineKgTools.Core.Models.Media;

/// <summary>
/// 社团、开发商、发行商
/// </summary>
public class Circle
{
    public int Id { get; set; }
    public required string Name { get; set; }
    
    /// <summary>
    /// 别名列表
    /// </summary>
    public List<string> AliasNames { get; set; } = new();
    
    public Image? Avatar { get; set; }
    
    public string? Description { get; set; }
    
    public string? DescriptionTranslated { get; set; }
    
    public List<MediaBase> Medias { get; set; } = new();
    
    #region Methods方法

    public Circle Copy()
    {
        return new Circle
        {
            Name = Name,
            AliasNames = new List<string>(AliasNames),
            Avatar = Avatar?.Copy(),
            Description = Description,
            DescriptionTranslated = DescriptionTranslated,
        };
    }

    public string GetCircleLink()
    {
        return $"/circle/{Id}";
    }
    
    /// <summary>入库时遇到已有社团，只补充空缺，保留已维护的名称、别名和描述。</summary>
    public void Merge(Circle incoming)
    {
        AliasNames = AliasNames.Union(incoming.AliasNames.Append(incoming.Name))
            .Where(alias => !string.IsNullOrWhiteSpace(alias) && alias != Name).ToList();
        Avatar ??= incoming.Avatar;
        if (string.IsNullOrWhiteSpace(Description)) Description = incoming.Description;
        if (string.IsNullOrWhiteSpace(DescriptionTranslated)) DescriptionTranslated = incoming.DescriptionTranslated;
    }

    /// <inheritdoc cref="Creator.Update"/>
    public void Update(Circle edited, Circle shown)
    {
        Name = Edited.Text(Name, shown.Name, edited.Name)!;
        Avatar = Edited.Value(Avatar, shown.Avatar, edited.Avatar);
        AliasNames = Edited.Items(AliasNames, shown.AliasNames, edited.AliasNames);
        Description = Edited.Text(Description, shown.Description, edited.Description);
        DescriptionTranslated = Edited.Text(DescriptionTranslated, shown.DescriptionTranslated, edited.DescriptionTranslated);
    }

    #endregion
    
}