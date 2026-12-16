namespace NineKgTools.Core.Models.Media;

/// <summary>重新识别只允许补齐这些字段。标题需单独确认，关联和子类型资料不参与覆盖。</summary>
[Flags]
internal enum RefreshFields
{
    None = 0,
    ReleaseDate = 1 << 0,
    Summary = 1 << 1,
    SummaryTranslated = 1 << 2,
    Description = 1 << 3,
    DescriptionTranslated = 1 << 4,
    Size = 1 << 5,
    Rating = 1 << 6,
    Links = 1 << 7,
    AliasTitles = 1 << 8,
    Infos = 1 << 9,
    Poster = 1 << 10,
    Pictures = 1 << 11
}

internal static class MediaRefresh
{
    // 初次读取用 EXISTS 判断图片是否存在，避免为预览载入全部图片。
    public static RefreshFields Present(MediaBase media, bool? hasPoster = null, bool? hasPictures = null)
    {
        var fields = RefreshFields.None;
        if (media.ReleaseDate != null) fields |= RefreshFields.ReleaseDate;
        if (!string.IsNullOrWhiteSpace(media.Summary) && media.Summary != "暂无简介") fields |= RefreshFields.Summary;
        if (!string.IsNullOrWhiteSpace(media.SummaryTranslated)) fields |= RefreshFields.SummaryTranslated;
        if (!string.IsNullOrWhiteSpace(media.Description) && media.Description != "暂无描述") fields |= RefreshFields.Description;
        if (!string.IsNullOrWhiteSpace(media.DescriptionTranslated)) fields |= RefreshFields.DescriptionTranslated;
        if (media.Size != 0) fields |= RefreshFields.Size;
        if (media.Rating != 0) fields |= RefreshFields.Rating;
        if (media.Links.Count > 0) fields |= RefreshFields.Links;
        if (media.AliasTitles.Count > 0) fields |= RefreshFields.AliasTitles;
        if (media.Infos.Count > 0) fields |= RefreshFields.Infos;
        if (hasPoster ?? media.Poster != null) fields |= RefreshFields.Poster;
        if (hasPictures ?? media.Pictures.Count > 0) fields |= RefreshFields.Pictures;
        return fields;
    }

    public static IEnumerable<string> Describe(RefreshFields fields)
    {
        if (fields.HasFlag(RefreshFields.ReleaseDate)) yield return "发行日期";
        if (fields.HasFlag(RefreshFields.Summary)) yield return "简介";
        if (fields.HasFlag(RefreshFields.SummaryTranslated)) yield return "简介翻译";
        if (fields.HasFlag(RefreshFields.Description)) yield return "描述";
        if (fields.HasFlag(RefreshFields.DescriptionTranslated)) yield return "描述翻译";
        if (fields.HasFlag(RefreshFields.Size)) yield return "文件大小";
        if (fields.HasFlag(RefreshFields.Rating)) yield return "评分";
        if (fields.HasFlag(RefreshFields.Links)) yield return "链接";
        if (fields.HasFlag(RefreshFields.AliasTitles)) yield return "别名";
        if (fields.HasFlag(RefreshFields.Infos)) yield return "其他信息";
        if (fields.HasFlag(RefreshFields.Poster)) yield return "封面";
        if (fields.HasFlag(RefreshFields.Pictures)) yield return "图片";
    }
}
