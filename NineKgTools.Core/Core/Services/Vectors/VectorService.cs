using Microsoft.Data.Sqlite;
using Microsoft.SemanticKernel.Connectors.SqliteVec;
using NineKgTools.Core.Models.Vectors;
using NineKgTools.Core.Services.Configs;
using Serilog;

namespace NineKgTools.Core.Services.Vectors;

/// <summary>
/// SQLite 向量数据库服务（Singleton，线程安全）
/// </summary>
public sealed partial class VectorService : IDisposable
{
    private readonly SqliteVectorStore _vectorStore;

    // 具体的集合实例
    private SqliteCollection<string, TagVector>? _tagCollection;
    private SqliteCollection<string, MediaVector>? _mediaCollection;

    // 写操作信号量：SQLite 不支持并发写入，需串行化所有写操作
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    // 初始化信号量：保证 InitializeAsync 线程安全
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private volatile bool _isInitialized;

    /// <summary>打开向量库时实际使用的连接串，相对路径已经转成绝对路径。</summary>
    public string ConnectionString { get; }

    public VectorService(VectorDbConfig config)
    {
        var options = new SqliteConnectionStringBuilder(config.ConnectionString);
        if (options.Mode != SqliteOpenMode.Memory && options.DataSource is not ("" or ":memory:") &&
            !options.DataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            options.DataSource = Path.GetFullPath(options.DataSource);
            Directory.CreateDirectory(Path.GetDirectoryName(options.DataSource)!);
        }
        ConnectionString = options.ToString();
        _vectorStore = new SqliteVectorStore(ConnectionString);
    }

    /// <summary>
    /// 初始化数据库（创建所有必要的集合）
    /// </summary>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        // 双重检查锁定
        if (_isInitialized) return;

        await _initLock.WaitAsync(cancellationToken);
        try
        {
            if (_isInitialized) return;

            // 初始化标签集合
            _tagCollection = _vectorStore.GetCollection<string, TagVector>("Tags");
            await _tagCollection.EnsureCollectionExistsAsync(cancellationToken);

            // 初始化媒体集合
            _mediaCollection = _vectorStore.GetCollection<string, MediaVector>("Media");
            await _mediaCollection.EnsureCollectionExistsAsync(cancellationToken);

            _isInitialized = true;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "向量数据库初始化失败");
            throw;
        }
        finally
        {
            _initLock.Release();
        }
    }

    private static async Task<List<VectorSearchResult<T>>> SearchAsync<T>(
        SqliteCollection<string, T> collection, ReadOnlyMemory<float> query, int topK, double threshold,
        CancellationToken ct) where T : BaseVector
    {
        ct.ThrowIfCancellationRequested();
        if (!VectorEmbeddingService.IsUsable(query.Span)) throw new ArgumentException("查询向量无效。", nameof(query));

        var options = new Microsoft.Extensions.VectorData.VectorSearchOptions<T> { VectorProperty = r => r.Embedding };
        var results = new List<VectorSearchResult<T>>();
        await foreach (var hit in collection.SearchAsync(query, topK, options, ct))
        {
            ct.ThrowIfCancellationRequested();
            // sqlite-vec 的 cosine 表返回距离。相同向量的距离是 0，相似度是 1。
            if (hit.Score is not double distance || !double.IsFinite(distance)) continue;
            var similarity = Math.Clamp(1 - distance, -1, 1);
            if (similarity >= threshold) results.Add(new(hit.Record, similarity));
        }
        return results;
    }

    // 慢请求返回后在写锁内核对主库，避免覆盖更晚的编辑或恢复已删除的记录。
    private async Task<bool> PublishAsync<T>(SqliteCollection<string, T> collection, T record,
        Func<Task<bool>> isCurrent, CancellationToken ct) where T : BaseVector
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            if (!await isCurrent()) return false;
            await collection.UpsertAsync(record, cancellationToken: ct);
            return true;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public void Dispose()
    {
        _vectorStore.Dispose();
        _initLock.Dispose();
        _writeLock.Dispose();
    }
}
