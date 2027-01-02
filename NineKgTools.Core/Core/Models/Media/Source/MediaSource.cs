using NineKgTools.Core.Models.Categories;
using NineKgTools.Core.Models.Identification;
using NineKgTools.Core.Services.Files;
using Serilog;

namespace NineKgTools.Core.Models.Media.Source;

/// <summary>
/// 媒体源，包含了媒体的文件路径等信息
/// </summary>
public class MediaSource
{
    /// <summary>
    /// 自增主键 ID
    /// </summary>
    public int Id { get; set; }

    // 旧预览组件传递 MediaSource 时也要保留读取版本。内部属性不参与 EF 映射和旧 JSON。
    internal SourceRevision? Revision { get; set; }
    internal RefreshFields? FieldsAtRead { get; set; }

    // 仅由识别和入库服务从本机文件系统采集。旧库、草稿 JSON 和客户端均不能提供移动凭证。
    // 已入库的来源记的是入库时的文件，用来确认移动。还没入库的见 SeenFile，只用来发现它换成了另一个。
    internal string? FileKey { get; set; }
    internal string? EntryFileKey { get; set; }

    /// <summary>识别时读到的内容，不保存。从数据库读出的来源没有，要用时通过 StorageProbe 重新读取。</summary>
    internal SourceContent? Content { get; set; }

    /// <summary>库里只有大小写和它不一样、识别时到磁盘上看过不是同一个的，不保存。登记的时候只用再看这之后新登记的、变过的。没有看过时为空。</summary>
    internal IReadOnlyCollection<RegisteredSpelling>? Distinct { get; set; }

    /// <summary>什么时候看过用户没有移除它，不保存。登记的那一下只用再看之后移除的，见 <see cref="Services.Source.SourceService.EnsureNotDismissed"/>。用户自己在界面上保存的不看，为空。</summary>
    internal long? CheckedAt { get; set; }

    /// <summary>用户点的识别，不是后台自己识别的，不保存。见 <see cref="Services.Source.SourceService.ValidateSnapshot"/>。</summary>
    internal bool IsRequested { get; set; }

    /// <summary>登记之前最后看到的，存好之后再看一眼时用，不保存。</summary>
    internal Sight? Sight { get; set; }

    /// <summary>
    /// 文件或者文件夹的全路径
    /// </summary>
    public string FullPath { get; set; } = "";

    /// <summary>
    /// 是否是文件夹
    /// </summary>
    public bool IsFolder { get; set; }

    /// <summary>
    /// 可能的顶层分类，决定了媒体的类型是视频、音频、图片、文本还是游戏
    /// </summary>
    public TopCategory PossibleTopCategory { get; set; }

    /// <summary>
    /// 入口文件路径（游戏的exe、视频的mp4等可直接打开的文件）
    /// </summary>
    public string? EntryFilePath { get; set; }

    /// <summary>
    /// 是否已执行过识别流程（无论结果是否入库）
    /// </summary>
    public bool Identified { get; set; } = false;

    /// <summary>
    /// 识别结果是否已作为 MediaBase 写入数据库
    /// </summary>
    public bool InDatabase { get; set; } = false;

    /// <summary>
    /// 最近一次识别因为站点没能答复而中断的原因，下次扫描会再试。
    /// 为空表示站点都答复过，没有匹配结果，或者已经有了识别结果。
    /// </summary>
    public IReadOnlyList<SiteFailure>? SiteFailures { get; set; }

    /// <summary>
    /// 关联的媒体
    /// </summary>
    public MediaBase? MediaBase { get; set; }

    /// <summary>
    /// 无参数构造函数（EF Core 需要）
    /// </summary>
    public MediaSource()
    {
    }

    /// <summary>读不到磁盘时先按名字登记。类型是猜的，下次识别时再更正，见 <see cref="CorrectType"/>。</summary>
    internal static MediaSource Guess(string path)
    {
        var category = MediaSourceExtensions.GetMediaTopCategory(path);
        var isFolder = category == TopCategory.Unknown;
        return new MediaSource { FullPath = path, IsFolder = isFolder, PossibleTopCategory = category, EntryFilePath = isFolder ? null : path };
    }

    /// <summary>
    /// 根据路径创建媒体源，自动判断是文件还是文件夹
    /// </summary>
    public MediaSource(string path)
    {
        if (string.IsNullOrEmpty(path))
            return;

        FullPath = Path.GetFullPath(path);
        IsFolder = Directory.Exists(FullPath);
        Content = SourceContent.Read(FullPath, IsFolder);
        PossibleTopCategory = IsFolder ? Content.Category : MediaSourceExtensions.GetMediaTopCategory(path);

        // 单文件时自动设置入口文件
        if (!IsFolder)
            EntryFilePath = FullPath;
    }

    public MediaSource Copy()
    {
        return new MediaSource
        {
            Id = Id,
            Revision = Revision,
            FieldsAtRead = FieldsAtRead,
            FileKey = FileKey,
            Content = Content,
            Distinct = Distinct,
            CheckedAt = CheckedAt,
            IsRequested = IsRequested,
            Sight = Sight,
            FullPath = FullPath,
            IsFolder = IsFolder,
            PossibleTopCategory = PossibleTopCategory,
            EntryFilePath = EntryFilePath,
            Identified = Identified,
            InDatabase = InDatabase,
            SiteFailures = SiteFailures
        };
    }

    /// <summary>
    /// 获取文件名
    /// </summary>
    public string GetFileName()
    {
        return Path.GetFileName(FullPath);
    }

    /// <summary>不含扩展名的名字，用来按名称查找作品。文件夹没有扩展名，名字里的点要保留。</summary>
    public string GetWorkName() => IsFolder ? GetFileName() : Path.GetFileNameWithoutExtension(FullPath);

    /// <summary>
    /// 登记之后文件换成了同名的文件夹（或者反过来），或者登记时存储断开、分不出是哪一种时，改成 <paramref name="found"/> 的样子。
    /// 不改的话名称、分类和入口都不对，入库时也永远对不上磁盘。登记时不知道分类的也补上，否则会到所有站点上去找，认成别的类型的作品。
    /// 登记时里面只有封面、后来才放进来音频的，也按现在的内容改。用户自己选过分类的和那时的内容不一样，不动；这次没能读全的说明不了，也不动。
    /// </summary>
    internal void CorrectType(MediaSource found)
    {
        if (IsFolder != found.IsFolder)
            (IsFolder, PossibleTopCategory, EntryFilePath, EntryFileKey) = (found.IsFolder, found.PossibleTopCategory, found.EntryFilePath, null);
        else if (PossibleTopCategory == TopCategory.Unknown || IsFolder && found.FileKey != null && PossibleTopCategory == SeenFile.ReadCategory(FileKey)) PossibleTopCategory = found.PossibleTopCategory;
    }

    /// <summary>用户给它选过入口。没有选过的，单个文件的入口就是它自己，文件夹没有。</summary>
    internal bool HasChosenEntry => EntryFilePath != (IsFolder ? null : FullPath);

    /// <summary>用户给它选过入口，或者改过类型。登记的时候，单个文件的入口就是它自己，类型是照扩展名、里面的内容认的。</summary>
    internal bool HasChoice => HasChosenEntry || PossibleTopCategory != (IsFolder ? SeenFile.ReadCategory(FileKey) ?? PossibleTopCategory : MediaSourceExtensions.GetMediaTopCategory(FullPath));

    public void Update(MediaSource target)
    {
        FullPath = target.FullPath;
        IsFolder = target.IsFolder;
        PossibleTopCategory = target.PossibleTopCategory;
        EntryFilePath = target.EntryFilePath;
        Identified = target.Identified;
        InDatabase = target.InDatabase;
    }

    /// <summary>
    /// 获取媒体源详情页链接
    /// </summary>
    public string GetSourceLink() => $"/source/{Id}";
}

public static class MediaSourceExtensions
{
    public static readonly List<string> VideoExtensions;
    public static readonly List<string> AudioExtensions;
    public static readonly List<string> PictureExtensions;
    public static readonly List<string> TextExtensions;
    public static readonly List<string> GameExtensions;

    static MediaSourceExtensions()
    {
        VideoExtensions = TopCategoryExtensions.Extensions[TopCategory.Video];
        AudioExtensions = TopCategoryExtensions.Extensions[TopCategory.Audio];
        PictureExtensions = TopCategoryExtensions.Extensions[TopCategory.Picture];
        TextExtensions = TopCategoryExtensions.Extensions[TopCategory.Text];
        GameExtensions = TopCategoryExtensions.Extensions[TopCategory.Game];
    }

    /// <summary>
    /// 根据媒体后缀名获取顶层分类
    /// </summary>
    /// <param name="mediaPath">媒体的路径</param>
    /// <returns>媒体的顶层分类</returns>
    public static TopCategory GetMediaTopCategory(string mediaPath)
    {
        string extension = Path.GetExtension(mediaPath).ToLower();

        if (VideoExtensions.Contains(extension))
            return TopCategory.Video;

        if (AudioExtensions.Contains(extension))
            return TopCategory.Audio;

        if (PictureExtensions.Contains(extension))
            return TopCategory.Picture;

        if (TextExtensions.Contains(extension))
            return TopCategory.Text;

        if (GameExtensions.Contains(extension))
            return TopCategory.Game;

        return TopCategory.Unknown;
    }
}
