using System.Diagnostics;
using NineKgTools.Core.Services.Configs;
using NineKgTools.Desktop.Services;
using Xunit;

namespace NineKgTools.Desktop.Tests;

// 真实启动时的表现见 SingleInstanceTests。这里核对检查哪些文件，以及不该拦的情况。
public sealed class HardLinkedDatabaseTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ninekg-links-").FullName;
    private readonly Config _config = new() { Database = new(), Ai = new() };

    private string Library => Path.Combine(_root, "library.db");
    private string Vectors => Path.Combine(_root, "vectors.db");

    public HardLinkedDatabaseTests()
    {
        _config.Database.Path = Library;
        _config.Ai.Vector.Db.ConnectionString = $"Data Source={Vectors}";
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static void Link(string target, string link)
    {
        using var ln = Process.Start("ln", [target, link]);
        ln.WaitForExit();
        Assert.Equal(0, ln.ExitCode);
    }

    [Fact]
    public void FirstRunAndOrdinaryCopiesMayStart()
    {
        if (OperatingSystem.IsWindows()) return;
        HardLinkedDatabase.ThrowIfAny(_config); // 还没有数据库

        File.WriteAllText(Library, "");
        File.WriteAllText(Vectors, "");
        File.Copy(Library, Path.Combine(_root, "copy.db"));
        // 符号链接不是第二份文件，SQLite 会按真实路径存放 WAL。
        File.CreateSymbolicLink(Path.Combine(_root, "symlink.db"), Library);
        HardLinkedDatabase.ThrowIfAny(_config);
        _config.Database.Path = Path.Combine(_root, "symlink.db");
        HardLinkedDatabase.ThrowIfAny(_config);
    }

    [Fact]
    public void EveryLinkedDatabaseIsReportedAtOnce()
    {
        if (OperatingSystem.IsWindows()) return;
        File.WriteAllText(Library, "");
        File.WriteAllText(Vectors, "");
        Link(Vectors, Path.Combine(_root, "vectors-copy.db"));
        var error = Assert.Throws<InvalidOperationException>(() => HardLinkedDatabase.ThrowIfAny(_config));
        Assert.Contains(Vectors, error.Message);
        Assert.DoesNotContain(Library, error.Message);

        Link(Library, Path.Combine(_root, "library-copy.db"));
        File.CreateSymbolicLink(Path.Combine(_root, "symlink.db"), Library);
        _config.Database.Path = Path.Combine(_root, "symlink.db");
        error = Assert.Throws<InvalidOperationException>(() => HardLinkedDatabase.ThrowIfAny(_config));
        Assert.Contains(Vectors, error.Message);
        Assert.Contains("symlink.db", error.Message);

        // 按提示删掉副本后就能启动。
        File.Delete(Path.Combine(_root, "vectors-copy.db"));
        File.Delete(Path.Combine(_root, "library-copy.db"));
        HardLinkedDatabase.ThrowIfAny(_config);
    }

    [Theory]
    [InlineData("Data Source=:memory:")]
    [InlineData("Data Source=file:vectors.db?cache=shared")]
    [InlineData("Unknown Keyword=1")] // 写错的连接串以前也能启动，只是没有向量功能
    [InlineData("")]
    [InlineData(null)]
    public void VectorSettingsWithoutAFileDoNotStopTheApp(string? connectionString)
    {
        _config.Ai.Vector.Db.ConnectionString = connectionString!;
        HardLinkedDatabase.ThrowIfAny(_config);
        _config.Ai.Vector = null!;
        HardLinkedDatabase.ThrowIfAny(_config);
    }
}
