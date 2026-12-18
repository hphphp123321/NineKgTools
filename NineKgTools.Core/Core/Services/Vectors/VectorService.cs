using Microsoft.SemanticKernel.Connectors.SqliteVec;
using NineKgTools.Core.Models.Vectors;
using NineKgTools.Core.Services.Configs;
using Serilog;

namespace NineKgTools.Core.Services.Vectors;

/// <summary>
/// SQLite 向量数据库服务（Singleton，线程安全）
/// </summary>
public partial class VectorService
{
    private readonly VectorDbConfig _config;
    private readonly SqliteVectorStore _vectorStore;

    // 具体的集合实例
    private SqliteCollection<string, TagVector>? _tagCollection;
    private SqliteCollection<string, MediaVector>? _mediaCollection;

    // 写操作信号量：SQLite 不支持并发写入，需串行化所有写操作
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    // 初始化信号量：保证 InitializeAsync 线程安全
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private bool _isInitialized;

    public VectorService(VectorDbConfig config)
    {
        _config = config;

        try
        {
            // 确保数据库文件路径是绝对路径
            var connectionString = EnsureAbsolutePath(_config.ConnectionString);

            // 确保数据库目录存在
            EnsureDatabaseDirectoryExists(connectionString);

            // 创建 SQLite 向量存储
            _vectorStore = new SqliteVectorStore(connectionString);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "初始化 SQLite 向量数据库失败");
            throw;
        }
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

    private string EnsureAbsolutePath(string connectionString)
    {
        var dataSourcePattern = @"Data Source=([^;]+)";
        var match = System.Text.RegularExpressions.Regex.Match(connectionString, dataSourcePattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        
        if (match.Success && match.Groups.Count > 1)
        {
            var dbPath = match.Groups[1].Value.Trim().Trim('"', '\'');
            
            // 跳过内存数据库
            if (dbPath == ":memory:")
            {
                return connectionString;
            }
            
            // 如果不是绝对路径，转换为绝对路径
            if (!Path.IsPathRooted(dbPath))
            {
                var absolutePath = Path.GetFullPath(dbPath);
                var newConnectionString = connectionString.Replace(match.Groups[1].Value, absolutePath);
                return newConnectionString;
            }
        }
        
        return connectionString;
    }
    
    private void EnsureDatabaseDirectoryExists(string connectionString)
    {
        try
        {
            var dataSourcePattern = @"Data Source=([^;]+)";
            var match = System.Text.RegularExpressions.Regex.Match(connectionString, dataSourcePattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            
            if (match.Success && match.Groups.Count > 1)
            {
                var dbPath = match.Groups[1].Value.Trim().Trim('"', '\'');
                
                // 跳过内存数据库
                if (dbPath == ":memory:")
                {
                    return;
                }
                
                // 获取目录路径
                var directory = Path.GetDirectoryName(dbPath);
                
                if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                {
                    Directory.CreateDirectory(directory);
                    Log.Information("创建向量数据库目录: {Directory}", directory);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "创建数据库目录时出错");
            throw;
        }
    }
}