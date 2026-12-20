# AI 系统架构文档

本文档详细说明 NineKgTools 项目中的 AI 功能和向量数据库系统的架构设计。

## 1. 系统概述

### 1.1 功能列表

NineKgTools 的 AI 系统提供以下核心功能：

| 功能 | 说明 | 核心服务 |
|------|------|----------|
| **文本嵌入** | 将文本转换为1536维向量，用于语义搜索 | VectorEmbeddingService |
| **智能关键词切分** | 从媒体文件名中提取结构化信息 | OpenaiService |
| **文本翻译** | AI驱动的多语言翻译 | OpenaiService |
| **向量相似度搜索** | 基于向量的语义搜索媒体和标签 | VectorService |
| **定时同步** | 自动同步媒体/标签到向量数据库 | MediaVectorSyncTask, TagVectorSyncTask |

### 1.2 技术架构图

```
┌─────────────────────────────────────────────────────────────────┐
│                        应用层 (Pages/Components)                 │
│              搜索页面、标签匹配、媒体识别等                        │
└─────────────────────────────────────────────────────────────────┘
                                │
                                ▼
┌─────────────────────────────────────────────────────────────────┐
│                     业务服务层                                   │
│   MediaService      TagService      GlobalSearchService          │
│   (媒体管理)        (标签管理)       (全局搜索)                   │
└─────────────────────────────────────────────────────────────────┘
                                │
                                ▼
┌─────────────────────────────────────────────────────────────────┐
│                        AI 服务层                                 │
│  ┌─────────────────┐  ┌─────────────────┐  ┌─────────────────┐  │
│  │  OpenaiService  │  │VectorEmbedding  │  │  MediaName      │  │
│  │  (API交互)      │  │    Service      │  │  SplitterService│  │
│  │                 │  │  (向量生成)      │  │  (分词服务)     │  │
│  └─────────────────┘  └─────────────────┘  └─────────────────┘  │
└─────────────────────────────────────────────────────────────────┘
                                │
                                ▼
┌─────────────────────────────────────────────────────────────────┐
│                      向量存储层                                  │
│  ┌─────────────────┐  ┌─────────────────┐  ┌─────────────────┐  │
│  │  VectorService  │  │  TagVector      │  │  MediaVector    │  │
│  │  (SQLite向量库) │  │  Collection     │  │  Collection     │  │
│  └─────────────────┘  └─────────────────┘  └─────────────────┘  │
└─────────────────────────────────────────────────────────────────┘
                                │
                                ▼
┌─────────────────────────────────────────────────────────────────┐
│                      外部服务                                    │
│           OpenAI API (text-embedding-ada-002, gpt-4o-mini)       │
└─────────────────────────────────────────────────────────────────┘
```

### 1.3 技术栈

| 组件 | 技术 | 说明 |
|------|------|------|
| SDK | Betalgo.Ranul.OpenAI | OpenAI API 客户端 |
| 向量存储 | Microsoft.SemanticKernel.Connectors.SqliteVec | SQLite向量扩展 |
| 向量抽象 | Microsoft.Extensions.VectorData.Abstractions | 向量数据抽象层 |
| 数值计算 | System.Numerics.Tensors | 向量相似度计算 |
| 缓存 | Microsoft.Extensions.Caching.Memory | 嵌入向量缓存 |

---

## 2. 配置项说明

AI 配置统一放在 `ai` 下。向量库使用固定的 1536 维模型。开启总开关和向量功能后，可以分别控制媒体和标签。下列片段对应[配置模板](../../Config/config.example.yaml)。

```yaml
ai:
  use_ai: true
  use_ai_for_keyword_splitting: false
  open_ai:
    api_key: ""
    api_version: "v1"
    base_domain: "https://api.openai.com/"
    default_model: "gpt-4o-mini"
  vector:
    enable: true
    media:
      enable: true
      min_similarity: 0.7
    tag:
      enable: true
      similarity_threshold: 0.05
      search_top_k: 3
    search:
      weight: 0.6
    db:
      provider: sqlite
      connection_string: Data Source=Database/vectors.db
      dimension: 1536
      batch_size: 100
```

密钥留空时读取环境变量 `OPENAI_API_KEY`。启用向量会将索引文本和语义查询词发送给配置的端点。向量开关与 AI 分词开关分开设置。

## 3. 核心服务

### 3.1 OpenaiService

**文件位置**: `NineKgTools.Core/Core/Services/AI/OpenaiService.cs`

OpenaiService 是与 OpenAI API 交互的核心服务类。

#### 初始化

```csharp
public OpenaiService(Config config, HttpService httpService)
{
    _config = config;
    _httpService = httpService;
    _ = Init();
}

public async Task Init()
{
    var aiConfig = _config.Ai.OpenAi;
    var apiKey = aiConfig.ApiKey;

    // 如果配置为空，尝试从环境变量获取
    if (string.IsNullOrEmpty(apiKey))
    {
        apiKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY") ?? "";
    }

    if (apiKey == "")
    {
        Log.Debug("OpenAI API Key 为空, 将无法使用 OpenAI 相关功能");
        return;
    }

    _openAiService = new OpenAIService(
        settings: new OpenAIOptions
        {
            ApiKey = apiKey,
            ApiVersion = aiConfig.ApiVersion,
            BaseDomain = aiConfig.BaseDomain,
            DefaultModelId = aiConfig.DefaultModel,
        },
        httpClient: _httpService.GetDefaultHttpClient()
    );
}
```

#### 核心方法

| 方法 | 功能 | 参数 | 返回值 |
|------|------|------|--------|
| `Chat(string text)` | 基本对话 | 用户输入文本 | 模型回复 |
| `Translate(string text, string targetLanguage)` | 文本翻译 | 原文本、目标语言 | 翻译结果 |
| `EmbedAsync(text, cancellationToken)` | 内部单条嵌入调用 | 文本及取消令牌 | 单条嵌入，响应异常时抛出错误 |
| `SplitKeywords(string fileName)` | 关键词切分 | 媒体文件名 | MediaKeywords结构 |
| `TestAvailable()` | 测试连接 | 无 | 是否可用 |
| `GetModelList()` | 获取模型列表 | 无 | 可用模型列表 |

#### SplitKeywords 详解

该方法使用AI从媒体文件名中提取结构化信息：

```csharp
public async Task<MediaKeywords?> SplitKeywords(string fileName, CancellationToken cancellationToken = default)
```

**输入示例**:
```
[社团名] RJ12345 作品标题 ver1.0.zip
```

**输出结构**:
```csharp
public class MediaKeywords
{
    public string? ProductCode { get; set; }      // "RJ12345"
    public string? CircleName { get; set; }       // "社团名"
    public string? CleanedTitle { get; set; }     // "作品标题"
    public string? PrimaryKeyword { get; set; }   // 主关键词
    public List<string>? SecondaryKeywords { get; set; }  // 副关键词
    public Language DetectedLanguage { get; set; } // 检测到的语言
    public string? Version { get; set; }          // "ver1.0"
    public string? Date { get; set; }             // 发布日期
}
```

### 3.2 VectorService

[VectorService](../../NineKgTools.Core/Core/Services/Vectors/VectorService.cs) 在进程内共享 SQLite 连接配置、初始化锁和写锁。两个集合分别保存媒体和标签。网络请求在写锁外执行，发布前在锁内重读主库。若记录已删除或资料已变化，放弃迟到的向量。搜索接口把 sqlite-vec 返回的余弦距离转换为相似度后再判断阈值，跳过无分数的记录。

### 3.3 VectorEmbeddingService

[VectorEmbeddingService](../../NineKgTools.Core/Core/Services/Vectors/VectorEmbeddingService.cs) 使用 `text-embedding-ada-002`。缓存键包含端点、API 版本和输入文本的 SHA-256，滑动过期时间为 24 小时。向量长度必须为 1536，平方和必须有限且大于零。无效响应和请求失败都会抛出异常，查询、即时更新和后台同步各自决定如何处理。取消令牌传递到 HTTP 请求。

### 3.4 MediaNameSplitterService

**文件位置**: `NineKgTools.Core/Core/Services/Websites/MediaNameSplitterService.cs`

整合 AI 和传统分词方法的媒体名称分词服务。

#### 分词策略

```
优先级从高到低：
1. AI关键词切分（如果启用）
2. 传统分词降级（如果AI失败或未启用）
   - Jieba（中文分词）
   - MeCab（日文分词）
   - 正则表达式分割
```

---

## 4. 向量数据库架构

### 4.1 SQLite 向量存储

项目使用 `Microsoft.SemanticKernel.Connectors.SqliteVec` 实现向量存储，这是基于 SQLite 的向量扩展。

**特点**:
- 轻量级，无需额外部署
- 支持文件存储和内存存储
- 与 Microsoft Semantic Kernel 生态集成

**数据库文件位置**: `Database/vectors.db`

### 4.2 向量模型

[BaseVector](../../NineKgTools.Core/Core/Models/Vectors/BaseVector.cs) 包含键、原始文本、记录类型和嵌入。[TagVector](../../NineKgTools.Core/Core/Models/Vectors/TagVector.cs) 保存标签编号、描述及父级信息。[MediaVector](../../NineKgTools.Core/Core/Models/Vectors/MediaVector.cs) 保存媒体编号、标题、分类和用于判定资料过期的元数据。

### 4.3 ID 生成规则

向量记录的ID格式：`{entity_type}_{entity_id}`

- 标签向量: `tag_{tagId}` 例如 `tag_123`
- 媒体向量: `media_{mediaId}` 例如 `media_456`

### 4.4 向量文本构建策略

#### 媒体向量文本

[MediaVectorIndex](../../NineKgTools.Core/Core/Services/Vectors/MediaVectorIndex.cs) 按标题、别名、简介、分类、社团和标签构造文本。标签按 ID 排序，避免相同成员以不同顺序返回时触发重复生成。生成逻辑仅在向量索引内部使用。

#### 标签向量文本

[TagVectorIndex](../../NineKgTools.Core/Core/Services/Vectors/TagVectorIndex.cs) 将名称、非空描述和顶层标签名组合成文本。向量保存在 `tag_{id}`，不包含搜索映射的命中统计。

## 5. 定时同步任务

### 5.1 MediaVectorSyncTask

[媒体同步任务](../../NineKgTools.Core/Core/Services/Tasks/ScheduledTasks/MediaVectorSyncTask.cs)和保存后的即时更新共用 [MediaVectorIndex](../../NineKgTools.Core/Core/Services/Vectors/MediaVectorIndex.cs)。两者只修复向量，不再执行媒体入库。

#### 配置

```yaml
tasks:
  scheduled_tasks:
    - name: MediaVectorSync
      type: MediaVectorSync
      cron: "6 */6 * * *"
      enabled: true
      parameters:
        batch_size: 100
        force_update: false
        cleanup_orphans: false
```

#### 执行流程

1. 只有 `ai.use_ai`、`ai.vector.enable` 和 `ai.vector.media.enable` 都开启才运行。按主键递增分批读取，包含分类、社团和标签，跳过图片数据。可用 `media_type` 限定一种媒体。
2. 读取 `media_{id}` 的资料和嵌入。默认跳过资料一致、维度正确且包含非零值的有限向量。仅评分、发布日期等非文本元数据变化时复用原嵌入。`force_update` 为真时强制走生成流程，嵌入服务仍可命中内存缓存。
3. 新向量必须符合现有 1536 维模型，拒绝空值、全零和非有限值。生成失败时保留原向量。进入写锁后重新读取当前媒体，若已删除或资料变化则放弃本次发布，避免迟到结果覆盖较新的资料。
4. 各项独立处理，失败会记录在任务结果中。删除媒体时，先提交主库，再复查归属并尝试回收对应向量。同步任务可选择核对整套媒体向量。

### 5.2 TagVectorSyncTask

[标签同步任务](../../NineKgTools.Core/Core/Services/Tasks/ScheduledTasks/TagVectorSyncTask.cs)、启动检查和独立标签编辑都使用 `TagVectorIndex`。同步按主键分批读取主库标签，修复缺失、过期和无效的向量。`batch_size` 支持 1 到 1000，`force_update` 可跳过已有向量的检查。任务分别记录成功写入数和失败数，存在失败项时任务报告失败。

删除标签也要先提交主库，再复核归属。发布或删除向量后，共用同一份向量库的进程在下次语义查询时会重新[核对缓存版本](../development/search-system.md#缓存与恢复)。

### 5.3 孤立向量清理

`MediaVectorSync` 与 `TagVectorSync` 分别控制媒体和标签的清理。`cleanup_orphans` 默认关闭。升级前如果曾把这个参数设为 `true`，请确认主库与向量库属于同一套资料，且两个文件均已备份。新版本会执行该选项。

1. 仅在对应类型的全量同步成功且没有检测到资料中途变更时清理。媒体的 `media_type` 应省略或设为 `All`，与单一媒体类型同时启用清理会导致参数校验失败。标签的启动检查只修复索引。
2. [清理流程](../../NineKgTools.Core/Core/Services/Vectors/VectorService.Cleanup.cs)按归属编号递增分批读取元数据。先排除主库中仍然存在的编号。只在有候选时获取主库的 SQLite 写锁，再复查一次归属。
3. 在向量写锁下重新读取 `media_{id}` 或 `tag_{id}`。只处理正整数编号、键名、归属字段和记录类型都吻合的条目。自定义键与归属矛盾的记录保留。调用连接器批量删除，覆盖元数据和近邻索引。
4. 主库读取失败时停止，已处理的批次不会撤销。取消后可再次运行，已删除的记录不会重复计数。任务处理数包含成功写入和清理的条数。两个数据库各自提交，未提供跨文件原子事务。

## 6. 搜索整合

全局搜索一次只请求一个查询嵌入，供媒体和标签使用。嵌入端点超时、返回无效向量或本地向量库无法读取时，客户端显示关键词结果。降级结果不缓存。用户取消会停止搜索。详见[全局搜索的返回值和取消](../development/search-system.md#返回值与取消)。

## 7. 使用指南

1. 在[配置文件](../reference/config.md)中设置嵌入端点、密钥和要启用的类型。重启后检查启动日志。
2. 在 `/tasks/scheduled` 触发 `MediaVectorSync` 或 `TagVectorSync`，检查任务中的写入数和失败数。
3. 打开 `/search` 并启用语义搜索。查询失败后先恢复端点再重试。若仍缺少历史作品，执行对应的向量同步任务。详见[搜索操作](../user-guide/07-search.md)。

## 8. 关键特性总结

| 特性 | 实现 |
|------|------|
| **向量数据库** | SQLite + SqliteVec |
| **嵌入模型** | OpenAI text-embedding-ada-002 |
| **向量维度** | 1536维 |
| **相似度计算** | 余弦相似度（Cosine Similarity） |
| **缓存机制** | 24小时滑动过期内存缓存 |
| **同步机制** | Hangfire定时任务 |
| **搜索策略** | 文本搜索 + 向量搜索混合 |
| **集合数量** | 2个（Tags, Media） |
| **ID生成规则** | `{entity_type}_{entity_id}` |
| **批处理** | 默认 100 条/批 |
| **容错机制** | API调用失败自动降级 |

---

## 9. 文件索引

### 配置文件
- `Config/config.yaml` - 主配置文件
- `NineKgTools.Core/Core/Services/Configs/AIConfig.cs` - AI配置类

### AI服务
- `NineKgTools.Core/Core/Services/AI/OpenaiService.cs` - OpenAI API服务
- `NineKgTools.Core/Core/Services/Vectors/VectorService.cs` - 向量数据库服务
- `NineKgTools.Core/Core/Services/Vectors/VectorService.Tags.cs` - 标签向量操作
- `NineKgTools.Core/Core/Services/Vectors/VectorService.Media.cs` - 媒体向量操作
- `NineKgTools.Core/Core/Services/Vectors/VectorEmbeddingService.cs` - 向量嵌入服务
- `NineKgTools.Core/Core/Services/Websites/MediaNameSplitterService.cs` - 分词服务

### 向量模型
- `NineKgTools.Core/Core/Models/Vectors/BaseVector.cs` - 向量基类
- `NineKgTools.Core/Core/Models/Vectors/MediaVector.cs` - 媒体向量
- `NineKgTools.Core/Core/Models/Vectors/TagVector.cs` - 标签向量

### 定时任务
- `NineKgTools.Core/Core/Services/Tasks/ScheduledTasks/MediaVectorSyncTask.cs` - 媒体同步任务
- `NineKgTools.Core/Core/Services/Tasks/ScheduledTasks/TagVectorSyncTask.cs` - 标签同步任务

### 搜索服务

- [GlobalSearchService](../../NineKgTools.Core/Core/Services/Search/GlobalSearchService.cs) 管理并发、取消与缓存
- [SearchVectors](../../NineKgTools.Core/Core/Services/Search/SearchVectors.cs) 查询向量并处理降级
- [SearchReader](../../NineKgTools.Core/Core/Services/Search/SearchReader.cs) 筛选、合并与排序
