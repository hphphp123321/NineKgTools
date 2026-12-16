namespace NineKgTools.Core.Models.Categories;

public static class StaticCategories   
{
    public static Dictionary<string, TopCategory> TopCategoryNameMap { get; } = new()
    {
        { "unknown", TopCategory.Unknown },
        { "video", TopCategory.Video },
        { "audio", TopCategory.Audio },
        { "picture", TopCategory.Picture },
        { "text", TopCategory.Text },
        { "game", TopCategory.Game },
    };
    
    // 分类是可编辑的 EF 实体，每次取独立副本。入库时按 Id 解析本次操作的实体。
    public static Category Unknown => new(1, "未知", TopCategory.Unknown);
    
    #region 视频
    public static Category AdultVideo => new(201, "AV", TopCategory.Video);
    public static Category HAnime => new(202, "H动画", TopCategory.Video);
    public static Category Fc2Video => new(203, "FC2视频", TopCategory.Video);
    public static Category OtherVideo => new(299, "其他视频", TopCategory.Video);
    #endregion
    
    #region 音频
    public static Category Asmr => new(301, "ASMR", TopCategory.Audio);
    public static Category OtherAudio => new(399, "其他音频", TopCategory.Audio);
    #endregion
    
    #region 图片
    public static Category Manga => new(401, "漫画/本子", TopCategory.Picture);
    public static Category PictureSet => new(402, "图片集", TopCategory.Picture);
    public static Category OtherPicture => new(499, "其他图片", TopCategory.Picture);
    #endregion

    #region 文本
    public static Category Novel => new(501, "小说", TopCategory.Text);
    public static Category OtherText => new(599, "其他文本", TopCategory.Text);
    #endregion
    
    #region 游戏
    public static Category RpgGame => new(601, "角色扮演（RPG）", TopCategory.Game);
    public static Category ActGame => new(602, "动作（ACT/ACN）", TopCategory.Game);
    public static Category AvgGame => new(603, "冒险（AVG/ADV）", TopCategory.Game);
    public static Category StgGame => new(604, "射击（STG）", TopCategory.Game);
    public static Category SlgGame => new(605, "模拟（SLG/SLN）", TopCategory.Game);
    public static Category OtherGame => new(699, "其他游戏", TopCategory.Game);
    #endregion
    
    public static List<Category> CategoryList => new()
    {
        Unknown,
        AdultVideo,
        HAnime,
        Fc2Video,
        OtherVideo,
        Asmr,
        OtherAudio,
        Manga,
        PictureSet,
        OtherPicture,
        Novel,
        OtherText,
        RpgGame,
        ActGame,
        AvgGame,
        StgGame,
        SlgGame,
        OtherGame,
    };
}