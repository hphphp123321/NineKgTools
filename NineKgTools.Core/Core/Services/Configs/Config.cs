using YamlDotNet.Serialization;

namespace NineKgTools.Core.Services.Configs;

public sealed class Config
{
    [YamlMember(Alias = "app", Description = "Web应用设置")]
    public AppConfig App { get; set; } = null!;

    [YamlMember(Alias = "database", Description = "数据库配置")]
    public DatabaseConfig Database { get; set; } = new();

    [YamlMember(Alias = "log", Description = "日志配置")]
    public LogConfig Log { get; set; } = null!;

    [YamlMember(Alias = "cache", Description = "缓存相关配置（启动前通过 yaml 固定，不在前端暴露）")]
    public CacheConfig Cache { get; set; } = new();

    [YamlMember(Alias = "ai", Description = "AI相关配置")]
    public AIConfig Ai { get; set; } = null!;

    [YamlMember(Alias = "source", Description = "媒体源相关配置")]
    public SourceConfig Source { get; set; } = null!;

    [YamlMember(Alias = "website", Description = "网站相关配置")]
    public WebsiteConfig Website { get; set; } = null!;

    [YamlMember(Alias = "files", Description = "文件相关配置")]
    public FilesConfig Files { get; set; } = null!;

    [YamlMember(Alias = "tasks", Description = "任务相关配置")]
    public TaskConfig Tasks { get; set; } = new();

    [YamlMember(Alias = "tag_matching", Description = "标签匹配配置")]
    public TagMatchingConfig TagMatching { get; set; } = new();

    [YamlMember(Alias = "search", Description = "搜索配置")]
    public SearchConfig Search { get; set; } = new();

    [YamlMember(Alias = "identification", Description = "识别默认配置")]
    public IdentificationConfig Identification { get; set; } = new();

    internal void Apply(Config source)
    {
        App = source.App;
        Database = source.Database;
        Log = source.Log;
        Cache = source.Cache;
        Ai = source.Ai;
        Source = source.Source;
        Website = source.Website;
        Files = source.Files;
        Tasks = source.Tasks;
        TagMatching = source.TagMatching;
        Search = source.Search;
        Identification = source.Identification;
    }

    public Config Copy()
    {
        return new Config
        {
            App = App.Copy(),
            Database = Database?.Copy() ?? new DatabaseConfig(),
            Log = Log.Copy(),
            Cache = Cache?.Copy() ?? new CacheConfig(),
            Ai = Ai.Copy(),
            Source = Source.Copy(),
            Website = Website.Copy(),
            Files = Files.Copy(),
            Tasks = Tasks?.Copy() ?? new TaskConfig(),
            TagMatching = TagMatching?.Copy() ?? new TagMatchingConfig(),
            Search = Search?.Copy() ?? new SearchConfig(),
            Identification = Identification?.Copy() ?? new IdentificationConfig()
        };
    }
}
