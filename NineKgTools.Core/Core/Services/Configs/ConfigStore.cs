using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace NineKgTools.Core.Services.Configs;

/// <summary>宿主指定唯一的配置目录。首次启动只补缺失的文件，保存与重置只替换 config.yaml。</summary>
public sealed class ConfigStore
{
    private const string ConfigFile = "config.yaml";
    private const string TagsFile = "tags.yaml";
    private readonly SemaphoreSlim _writer = new(1, 1);

    /// <summary>写不进配置文件时给用户看的说明，前面接上什么没有做成。</summary>
    public const string NotSaved = "没能写进配置文件，请检查配置目录能否写入，再试一次";

    public string ConfigPath { get; }
    public string TagsPath { get; }
    public Config Current { get; }

    /// <summary>
    /// 配置写入磁盘（或重置）之后触发。日志级别、定时任务等需要立即跟随配置的部分在这里订阅，
    /// 不依赖每个设置界面各自记得去通知。
    /// </summary>
    public event Action? Saved;

    /// <summary>开始写文件之前在后台执行。测试用它模拟存储没有答复。</summary>
    internal Action? Writing { get; set; }

    private void NotifySaved()
    {
        foreach (var handler in Saved?.GetInvocationList() ?? [])
        {
            // 订阅方出错不能让一次已经成功的保存看起来失败，也不能挡住其他订阅方。
            try { ((Action)handler)(); }
            catch (Exception ex) { Serilog.Log.Warning(ex, "应用新配置时出错"); }
        }
    }

    internal ConfigStore(string directory, Config current)
    {
        var root = Path.GetFullPath(directory);
        ConfigPath = Path.Combine(root, ConfigFile);
        TagsPath = Path.Combine(root, TagsFile);
        Current = current;
    }

    public static async Task<ConfigStore> OpenAsync(string directory, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var root = Path.GetFullPath(directory);
        try
        {
            Directory.CreateDirectory(root);
            var path = Path.Combine(root, ConfigFile);
            await EnsureDefaultAsync(path, ct);
            var store = new ConfigStore(root, Parse(await ReadAsync(path, ct), path));
            await EnsureDefaultAsync(store.TagsPath, ct);
            return store;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            throw new IOException($"无法初始化配置目录 {root}。请检查挂载路径、文件类型和运行用户的读写权限。", ex);
        }
    }

    public async Task SaveAsync(CancellationToken ct = default)
    {
        await _writer.WaitAsync(ct);
        try
        {
            await WriteCurrentAsync(ct);
        }
        finally
        {
            _writer.Release();
        }
        NotifySaved();
    }

    /// <summary>
    /// 改一处配置并立即写盘，写不进去时恢复原样再抛出。改动、写盘和恢复都在写锁内，
    /// 别处同时保存时不会把没存成功的改动带进文件。
    /// </summary>
    /// <param name="change">执行改动并返回恢复用的动作。返回 null 表示没有什么要改，不写盘。</param>
    /// <returns>是否有改动。</returns>
    public async Task<bool> UpdateAsync(Func<Config, Action?> change, CancellationToken ct = default)
    {
        await _writer.WaitAsync(ct);
        try
        {
            if (change(Current) is not { } undo) return false;
            try
            {
                await WriteCurrentAsync(ct);
            }
            catch
            {
                undo();
                throw;
            }
        }
        finally
        {
            _writer.Release();
        }
        NotifySaved();
        return true;
    }

    private Task WriteCurrentAsync(CancellationToken ct)
    {
        var yaml = new SerializerBuilder()
            .WithNamingConvention(UnderscoredNamingConvention.Instance)
            .Build().Serialize(Current);
        return ReplaceAsync(yaml, ct);
    }

    // 打开文件、改名没有异步的版本，存储没有答复时一直不返回，不能占着界面的线程
    private Task ReplaceAsync(string yaml, CancellationToken ct, string? backup = null) => Task.Run(async () =>
    {
        Writing?.Invoke();
        await WriteAsync(ConfigPath, yaml, overwrite: true, ct, backup);
    }, ct);

    public async Task<string> ResetAsync(CancellationToken ct = default)
    {
        string backup;
        await _writer.WaitAsync(ct);
        try
        {
            var yaml = await ReadDefaultAsync(ConfigFile, ct);
            var defaults = Parse(yaml, ConfigFile);
            backup = Path.Combine(Path.GetDirectoryName(ConfigPath)!,
                $"config.backup.{DateTime.UtcNow:yyyyMMddHHmmss}.{Guid.NewGuid():N}.yaml");
            await ReplaceAsync(yaml, ct, backup);
            // 已注入业务服务的 Config 实例必须继续反映重置后的值。
            Current.Apply(defaults);
        }
        finally
        {
            _writer.Release();
        }
        NotifySaved();
        return backup;
    }

    private static Config Parse(string yaml, string path)
    {
        try
        {
            var config = new DeserializerBuilder()
                .WithNamingConvention(UnderscoredNamingConvention.Instance)
                .Build().Deserialize<Config>(yaml);
            if (config?.App == null || config.Log == null || config.Ai == null || config.Source == null ||
                config.Website == null || config.Files == null || config.Database == null || config.Cache == null ||
                config.Search == null || config.Tasks == null || config.TagMatching == null || config.Identification == null)
                throw new InvalidDataException($"配置文件 {path} 为空或缺少必要分节，请对照 config.example.yaml 检查。");
            return config;
        }
        catch (YamlException ex)
        {
            // 解析器的原始错误可能包含密钥，启动日志只报告位置和不认识的配置项名称。
            var line = $"配置文件 {path} 第 {ex.Start.Line} 行";
            throw new InvalidDataException(Regex.Match(ex.Message, "Property '([a-z_]+)' not found").Groups[1].Value switch
            {
                "" => $"{line}第 {ex.Start.Column} 列有错误，请检查。",
                "hangfire_path" => $"{line}的 hangfire_path 已经停用，请删除这一行。" +
                                   "旁边的 path 是媒体库数据库的位置，要保留。",
                var key => $"{line}的 {key} 不是有效的配置项，请删除这一行，或对照 config.example.yaml 改正名称。"
            });
        }
    }

    // 几个进程竞争首次启动时，发布文件的一方改名后还会短暂持有带删除权限的句柄。
    // Windows 上读取方必须共享删除，否则报“文件被占用”，而 File.ReadAllText 只共享读取。
    private static async Task<string> ReadAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync(ct);
    }

    private static async Task<string> ReadDefaultAsync(string name, CancellationToken ct)
    {
        using var stream = typeof(ConfigStore).Assembly.GetManifestResourceStream($"NineKgTools.Defaults.{name}")
            ?? throw new InvalidOperationException($"缺少内置配置模板 {name}。");
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync(ct);
    }

    private static async Task EnsureDefaultAsync(string path, CancellationToken ct)
    {
        if (File.Exists(path)) return;
        var yaml = await ReadDefaultAsync(Path.GetFileName(path), ct);
        await WriteAsync(path, yaml, overwrite: false, ct);
    }

    private static async Task WriteAsync(string path, string yaml, bool overwrite, CancellationToken ct,
        string? backup = null)
    {
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Options = FileOptions.Asynchronous };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            await using (var writer = new StreamWriter(temp, options))
                await writer.WriteAsync(yaml.AsMemory(), ct);
            ct.ThrowIfCancellationRequested();
            if (overwrite)
            {
                var file = new FileInfo(path);
                if (file.LinkTarget != null || (file.Exists && file.IsReadOnly))
                    throw new UnauthorizedAccessException($"无法替换符号链接或只读配置 {path}。");
                if (file.Exists)
                    File.Replace(temp, path, backup);
                else if (backup == null)
                    File.Move(temp, path);
                else
                    throw new FileNotFoundException("无法备份原配置。", path);
            }
            else
            {
                // 竞争首次启动时，只有一个进程发布完整文件。
                try { File.Move(temp, path); }
                catch (IOException) when (File.Exists(path)) { }
            }
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
