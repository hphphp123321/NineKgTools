using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Serilog;

namespace NineKgTools.Desktop.Services;

/// <summary>
/// 桌面端独有的 UI 偏好持久化（不进 config.yaml，与 Web 端解耦）。
/// 落盘：`{dataDir}/desktop-preferences.json`。
/// 读：进程启动时同步加载；写：500ms 防抖，UI 线程触发后台 save。
/// </summary>
public class DesktopPreferences
{
    /// <summary>落盘路径——Load 后由静态方法塞值。`[JsonIgnore]` 不参与序列化。</summary>
    [JsonIgnore]
    private string? _filePath;

    [JsonIgnore]
    private readonly object _saveLock = new();

    [JsonIgnore]
    private readonly SemaphoreSlim _writer = new(1, 1);

    [JsonIgnore]
    private CancellationTokenSource? _saveDebounceCts;

    /// <summary>写不进去时给用户看的说明，前面接上什么没有做成。</summary>
    public const string NotSaved = "没能写进数据目录，请检查它能否写入，再试一次";

    /// <summary>
    /// 关闭主窗时的行为。
    /// </summary>
    public CloseAction CloseAction { get; set; } = CloseAction.MinimizeToTray;

    /// <summary>
    /// 主题选择（System / Light / Dark）。null = 不持久化。
    /// </summary>
    public string? Theme { get; set; }

    /// <summary>
    /// 是否已经向用户提示过"应用仍在托盘运行"InfoBar——只提示一次。
    /// </summary>
    public bool TrayHintShown { get; set; }

    /// <summary>
    /// 是否注册了 Windows 资源管理器右键菜单 verb。
    /// 仅 Windows 有效，其他平台保持 false。
    /// </summary>
    public bool ShellIntegrationRegistered { get; set; }

    /// <summary>
    /// 是否开机自启（HKCU Run）。真实状态以 <see cref="AutoStartService.IsEnabled"/> 注册表为准，
    /// 此字段仅作镜像（与 <see cref="ShellIntegrationRegistered"/> 同模式）。仅 Windows 有效。
    /// </summary>
    public bool AutoStartEnabled { get; set; }

    /// <summary>
    /// 各窗口的 size + position 记忆。key 形如 "main" / "media:42" / "diagnostics"。
    /// </summary>
    public ConcurrentDictionary<string, WindowState> WindowStates { get; set; } = new(); // 后台写文件时，窗口可能还在移动

    /// <summary>
    /// 媒体详情页是否使用"封面玻璃材质"沉浸式背景（默认 false，保守不变现有 Mica 体验）。
    /// 开启后 MediaDetailContent 在最外层套 5 层 Z-stack：原 Mica → 模糊封面 → 暗化层 → vignette → 内容层。
    /// </summary>
    public bool UseGlassBackground { get; set; } = false;

    /// <summary>全局搜索是否启用 AI 语义（向量）搜索。在 GlobalSearchFlyout 顶部 toggle 控制；
    /// 与 SearchResultPage 共享同一字段（保持入口 / 结果页一致体验）。需要 AI / Embedding 已配置才有效。</summary>
    public bool EnableVectorSearch { get; set; } = false;

    /// <summary>启动时是否静默检查更新（Velopack 安装版才实际生效）。默认开。</summary>
    public bool AutoCheckUpdates { get; set; } = true;

    /// <summary>上次检查更新的时间（UTC）。仅展示用，null = 从未检查。</summary>
    public DateTime? LastUpdateCheck { get; set; }

    /// <summary>首次启动引导是否已完成。false（默认）→ 下次启动弹 3 步向导；走完 / 跳过后置 true。</summary>
    public bool FirstRunCompleted { get; set; }

    /// <summary>UseGlassBackground 变化广播——MediaDetailViewModel 订阅实时切换 UI。
    /// event 默认不被 System.Text.Json 序列化，无需 JsonIgnore（特性不适用于 event 声明）</summary>
    public event EventHandler? UseGlassBackgroundChanged;

    /// <summary>由 SettingsViewModel 在用户 toggle 时调用：写入 + 持久化 + 通知订阅者</summary>
    public void SetUseGlassBackground(bool value)
    {
        if (UseGlassBackground == value) return;
        UseGlassBackground = value;
        RequestSave();
        UseGlassBackgroundChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 无参构造——给 System.Text.Json 反序列化用（构造参数必须能映射到 public property，
    /// 我们的 _filePath 是 JsonIgnore 的字段，所以反序列化时必须走无参构造）。
    /// </summary>
    public DesktopPreferences() { }

    /// <summary>
    /// 同步加载——构造在启动期，首次读为 null 时返回默认实例。
    /// </summary>
    public static DesktopPreferences Load(string dataDir)
    {
        var filePath = Path.Combine(dataDir, "desktop-preferences.json");
        DesktopPreferences? loaded = null;
        try
        {
            if (File.Exists(filePath))
            {
                var json = File.ReadAllText(filePath);
                loaded = JsonSerializer.Deserialize<DesktopPreferences>(json, JsonOpts);
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "DesktopPreferences 加载失败，回退默认值：{Path}", filePath);
        }
        var result = loaded ?? new DesktopPreferences();
        result._filePath = filePath;
        result.WindowStates ??= new();
        return result;
    }

    [JsonIgnore]
    private volatile bool _isSaveRequested;
    [JsonIgnore]
    private volatile bool _hasChoices; // 要写的里面有用户自己选的
    [JsonIgnore]
    private volatile bool _hasFailed; // 上一次没有写成

    /// <summary>写过一次之后触发，不管有没有写成。不一定在 UI 线程上。</summary>
    public event Action? Written;

    /// <summary>开始写文件之前在后台执行。测试用它模拟存储没有答复。</summary>
    internal Action? Writing { get; set; }

    /// <summary>用户自己选的没能写进去，还只在内存里。</summary>
    [JsonIgnore]
    public bool HasUnsavedChoices => _hasFailed && _hasChoices;

    /// <summary>用户选过几次。</summary>
    [JsonIgnore]
    public int Choices { get; private set; }

    /// <summary>刚改过、还没有写好的马上写。正在写的等它写完，那时才知道有没有写成。</summary>
    /// <returns>false 表示用户自己选的没能写进去。</returns>
    internal async Task<bool> FlushAsync()
    {
        await _writer.WaitAsync();
        try { return !_isSaveRequested || await WriteAsync() || !_hasChoices; }
        finally { _writer.Release(); }
    }

    /// <summary>500ms 防抖落盘。</summary>
    /// <param name="isChoice">是用户自己选的。窗口的位置、上次检查更新的时间这些不算，丢了也不用告诉他。</param>
    public void RequestSave(bool isChoice = true)
    {
        lock (_saveLock) (_isSaveRequested, _hasChoices, Choices) = (true, _hasChoices || isChoice, Choices + (isChoice ? 1 : 0));
        _saveDebounceCts?.Cancel();
        _saveDebounceCts = new CancellationTokenSource();
        var token = _saveDebounceCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(500, token);
                if (token.IsCancellationRequested) return;
                await SaveAsync();
            }
            catch (TaskCanceledException) { }
        }, token);
    }

    /// <summary>立即落盘。</summary>
    /// <returns>有没有写好。没有写好的，退出之前会再写一次。</returns>
    public async Task<bool> SaveAsync()
    {
        await _writer.WaitAsync();
        try { return await WriteAsync(); }
        finally { _writer.Release(); }
    }

    private async Task<bool> WriteAsync()
    {
        if (string.IsNullOrEmpty(_filePath))
        {
            Log.Warning("DesktopPreferences._filePath 未初始化，跳过落盘（应通过 Load 获取实例）");
            _isSaveRequested = false;
            return true;
        }
        try
        {
            string json;
            lock (_saveLock)
            {
                _isSaveRequested = false;
                json = JsonSerializer.Serialize(this, JsonOpts);
            }
            // 打开文件没有异步的版本，存储没有答复时一直不返回，不能占着界面的线程
            await Task.Run(() =>
            {
                Writing?.Invoke();
                if (Path.GetDirectoryName(_filePath) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
                File.WriteAllText(_filePath, json);
            });
            lock (_saveLock) (_hasFailed, _hasChoices) = (false, _hasChoices && _isSaveRequested); // 写的时候又改过的还没有写进去
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "DesktopPreferences 保存失败：{Path}", _filePath);
            (_isSaveRequested, _hasFailed) = (true, true);
        }
        Written?.Invoke();
        return !_hasFailed;
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };
}

/// <summary>
/// 关闭主窗时的行为枚举。
/// </summary>
public enum CloseAction
{
    /// <summary>最小化到系统托盘，应用继续在后台运行。</summary>
    MinimizeToTray,

    /// <summary>真正退出应用进程。</summary>
    Exit,
}

/// <summary>
/// 单个窗口的位置 + 大小记忆。
/// </summary>
public class WindowState
{
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }

    /// <summary>窗口是否最大化。最大化的窗口 X/Y/Width/Height 仍记录最大化前的值，方便恢复。</summary>
    public bool IsMaximized { get; set; }
}
