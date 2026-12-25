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
    private readonly ConcurrentQueue<string> _lines = new();
    private readonly long _startedAt = Stopwatch.GetTimestamp();
    private readonly string _folder;
    private readonly ITestOutputHelper _output;

    public TestLog(string folder, ITestOutputHelper output)
    {
        (_folder, _output) = (folder, output);
        Open[folder] = this;
    }

    public void Dispose()
    {
        Open.TryRemove(_folder, out _);
        foreach (var line in _lines) _output.WriteLine(line);
    }

    private void Add(LogEvent entry) => _lines.Enqueue($"{Stopwatch.GetElapsedTime(_startedAt).TotalSeconds:0.000} {entry.RenderMessage().Replace(_folder + Path.DirectorySeparatorChar, "")}" +
        (entry.Exception is { } ex ? $" ({ex.GetType().Name}: {ex.Message})" : ""));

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
