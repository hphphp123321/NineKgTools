using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Xunit.Abstractions;

namespace NineKgTools.Tests;

/// <summary>
/// 一个测试期间写下的、说到它那个文件夹的日志，和失败的断言一起显示：收到了哪些通知，怎么处理的，是谁提交的识别。
/// macOS 和 Windows 上的失败只能从检查结果里看，没有这些就只能猜。
/// </summary>
internal sealed class TestLog : IDisposable
{
    private static readonly ConcurrentDictionary<string, TestLog> Open = new();
    private readonly ConcurrentQueue<(TimeSpan At, LogEvent Entry)> _entries = new(); // 最后才拼成文字，不打乱正在测的先后
    private readonly long _startedAt = Stopwatch.GetTimestamp();
    private readonly string _folder;
    private readonly ITestOutputHelper _output;

    /// <summary>刚写下一条，写的那一边等它返回。用来固定两边的先后。</summary>
    public Action<LogEvent>? Written { get; set; }

    public TestLog(string folder, ITestOutputHelper output)
    {
        (_folder, _output) = (folder, output);
        Open[folder] = this;
    }

    public void Dispose()
    {
        Open.TryRemove(_folder, out _);
        foreach (var (at, entry) in _entries) _output.WriteLine(Render(at, entry));
    }

    private void Add(LogEvent entry)
    {
        _entries.Enqueue((Stopwatch.GetElapsedTime(_startedAt), entry));
        Written?.Invoke(entry);
    }

    private string Render(TimeSpan at, LogEvent entry) => $"{at.TotalSeconds:0.000} {entry.RenderMessage().Replace(_folder + Path.DirectorySeparatorChar, "")}" +
        (entry.Exception is { } ex ? $" ({ex.GetType().Name}: {ex.Message})" : "");

    private sealed class Sink : ILogEventSink
    {
        public void Emit(LogEvent entry)
        {
            foreach (var (folder, log) in Open)
                if (entry.Properties.Values.Any(value => value is ScalarValue { Value: string text } && text.StartsWith(folder, StringComparison.Ordinal))) log.Add(entry);
        }
    }

    // 日志是整个进程共用的，在第一个测试之前装上，测试中途不再换
    [ModuleInitializer]
    internal static void Install() => Log.Logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(new Sink()).CreateLogger();
}
