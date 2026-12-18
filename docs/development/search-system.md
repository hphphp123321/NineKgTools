# 全局搜索

[GlobalSearchService](../../NineKgTools.Core/Core/Services/Search/GlobalSearchService.cs) 是 Web 与桌面端共用的入口。搜索读本地媒体库。识别站点的作品检索走另一条链路，见[媒体识别流程](../architecture/media-identification-flow.md)。

```csharp
var result = await search.SearchAsync(new GlobalSearchOptions
{
    Query = "Orbit",
    EntityTypes = SearchEntityTypes.Media | SearchEntityTypes.Tag,
    EnableVectorSearch = true,
    MaxResultsPerType = 10
}, cancellationToken);
```

## 返回值与取消

| 返回状态 | 触发条件 | 客户端行为 | 结果缓存 |
|---|---|---|---|
| `SearchMode.Text` | 请求未启用语义搜索，或没有启用向量的查询类型 | 显示关键词结果 | 可写入 |
| `SearchMode.Hybrid` | 嵌入有效，所有选中的向量查询均已完成 | 显示合并结果。向量可以没有命中 | 可写入 |
| `SearchMode.TextFallback` | 嵌入请求断连、超时、响应无效或向量库读取失败 | 舍弃本次向量分数，提示已按关键词搜索，允许立即重试 | 跳过 |
| `ErrorMessage` 有值 | 全局搜索关闭、空查询、整体超时或主库查询失败 | 优先显示错误 | 跳过 |
| `OperationCanceledException` | 调用方主动取消 | 丢弃迟到的响应，保持较新请求的状态 | 跳过 |

一次搜索只接收一个调用方令牌。进程内的并发上限由 `search.max_concurrent_searches` 决定，默认 10，重启后调整生效。排队、读取媒体、计算和排序都计入 `search.search_timeout_seconds`。进入向量阶段时最多给它剩余时间的一半，上限 5 秒。未设置正数总时限时，向量阶段仍有 5 秒上限。计时通过取消令牌协作完成。

## 从输入到结果

1. [SearchRequest](../../NineKgTools.Core/Core/Services/Search/SearchRequest.cs) 在首次等待前复制查询、类型、各项筛选、向量开关和相关阈值。上限与最低分留空才使用配置默认值，显式指定的 `20` 和 `0.3` 原样生效。
2. 缓存未命中时创建一次作用域。一个 `MediaDbContext` 顺序执行只读查询。分类按任意所选分类匹配，标签支持任一或全部，评分上下界均包含。筛选仅限媒体。
3. [SearchVectors](../../NineKgTools.Core/Core/Services/Search/SearchVectors.cs) 为媒体和标签共用一个查询嵌入。社团和创作者只匹配文本。未筛选的媒体使用 sqlite-vec 最近邻，候选上限为每类结果上限的两倍。标签取 `ai.vector.tag.search_top_k` 个候选。sqlite-vec 的 cosine 表返回距离，相似度为 `1 - 距离`。过滤媒体时按主库候选编号每批读取 128 条向量，计算余弦相似度，避免全库最近邻挤掉筛选范围内的条目。
4. [SearchReader](../../NineKgTools.Core/Core/Services/Search/SearchReader.cs) 只为主库中存在的记录合并分数。媒体匹配标题、别名、简介和描述。社团和创作者匹配名称、别名和描述。标签匹配名称和描述，启用标签语义搜索时还读取有效映射和本地模糊匹配结果。搜索不会创建映射或修改命中次数。
5. 精确名称或标题保持满分。只有一项达标时保留较高分，两项同时达标时按 `ai.vector.search.weight` 加权。按分数降序，社团同分时作品多的优先，创作者同分时按首个角色排序，最后按编号稳定排序。每类截取后再加载命中媒体的封面。
6. 返回的 `SearchHighlight` 只描述名称或标题中的起点和长度。[Web 预览](../../NineKgTools.Web/Components/Search/SearchResultPreview.razor.cs) 将内容作为文本渲染。Web 搜索框和结果页使用同一个 [SearchUrl](../../NineKgTools.Web/Components/Search/SearchUrl.cs) 传递筛选条件。`limit` 限制每种类型的总数，预览截取和网格分页由界面处理。

## 缓存与恢复

[SearchCacheManager](../../NineKgTools.Core/Core/Services/Search/SearchCacheManager.cs) 以本进程的版本、查询、筛选和有效配置建立缓存键。关键词查询忽略大小写。语义查询保留原始大小写，并区分端点和 API 版本。读写均复制实体，命中时重新计算耗时。主库变更、映射变更和向量发布都会让已有结果失效，迟到的搜索只能写入旧版本。

[VectorEmbeddingService](../../NineKgTools.Core/Core/Services/Vectors/VectorEmbeddingService.cs) 单独缓存有效嵌入。索引更新失败时主库数据依然可查。按需执行 `MediaVectorSync` 或 `TagVectorSync` 补建索引，无需重复导入作品或标签。同一库被多个进程访问时，各自的内存缓存独立失效。

## 验证

```bash
dotnet test NineKgTools.Tests -c Release --filter 'FullyQualifiedName~SearchRecoveryTests|FullyQualifiedName~MediaSearchCacheTests|FullyQualifiedName~MediaVectorRecoveryTests|FullyQualifiedName~VectorDatabaseTests|FullyQualifiedName~SimpleVectorDbTest|FullyQualifiedName~TagMatchingServiceTests'
```

[搜索恢复测试](../../NineKgTools.Tests/IntegrationTests/Library/SearchRecoveryTests.cs) 在回环地址模拟嵌入端点，使用隔离的 SQLite 主库和真实 sqlite-vec。固定向量可验证距离、排序和恢复行为。真实模型的语义质量需要单独评估。
