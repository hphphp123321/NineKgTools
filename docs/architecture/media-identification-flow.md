# 媒体识别流程文档

## 目录
1. [架构概述](#架构概述)
2. [前端入口](#前端入口)
3. [服务层](#服务层)
4. [任务层](#任务层)
5. [网站层](#网站层)
6. [识别策略](#识别策略)
7. [流程图](#流程图)

## 架构概述

从后台识别一份音频到用户确认入库，关键是区分三个动作。`IdentifyAsync` 只查询媒体库、缓存和站点，`SavePendingAsync` 保存可供确认的候选，`CommitAsync` 才会写入正式媒体。见[音频流程测试](../../NineKgTools.Tests/IntegrationTests/Library/IdentificationWorkflowTests.cs)与[双端验证记录](../development/refactoring-verification.md#阶段-c1-分支验证)。

下图按调用职责分层。完整签名以链接中的实现为准。

```
┌─────────────────────────────────────────────────────────────────┐
│                         前端层 (Web/UI)                          │
│  SourcesPage.razor.cs                                           │
│  ├─ HandleIdentifyMedia()      → 同步识别，等待结果             │
│  ├─ HandleAddToIdentificationQueue() → 异步识别，提交后返回     │
│  └─ _addSourceFolder()         → 批量识别，添加监控             │
└────────────────────────────────────┬────────────────────────────┘
                                     │
                                     ▼
┌─────────────────────────────────────────────────────────────────┐
│                       服务层 (FilesService)                      │
│  对外接口（前端调用）：                                          │
│  ├─ IdentifyForPreviewAsync() → 交互预览，保留可提交草稿         │
│  ├─ BeginManualAddAsync() → 打开手动添加表单，固定来源版本        │
│  ├─ IdentifyBatchMedia()   → 批量识别，返回 TaskId              │
│  └─ IdentifySingleMedia()  → 单个识别，返回 TaskId              │
│  对内接口（任务层调用）：                                        │
│  └─ IdentifyAsync()        → 返回识别结果                       │
└────────────────────────────────────┬────────────────────────────┘
                                     │
                                     ▼
┌─────────────────────────────────────────────────────────────────┐
│                         任务层 (Tasks)                           │
│  UnifiedTaskService                                             │
│  ├─ SubmitTaskAsync()        → 提交普通任务到 Hangfire          │
│  ├─ SubmitParentTaskAsync()  → 提交父任务（创建子任务）          │
│  └─ CancelTask() / CancelTaskTree() → 取消任务                  │
│                                                                  │
│  任务类型：                                                      │
│  ├─ SingleSourceIdentificationTask → 单文件识别                 │
│  └─ BatchSourceIdentificationTask  → 批量识别（父任务模式）      │
└────────────────────────────────────┬────────────────────────────┘
                                     │
                                     ▼
┌─────────────────────────────────────────────────────────────────┐
│                       网站层 (WebsiteService)                    │
│  WebsiteService                                                 │
│  ├─ IdentifyAsync()                  → 按优先级遍历网站识别     │
│  └─ IdentifyBySpecificWebsiteAsync() → 特定网站识别             │
│                                                                  │
│  具体网站：                                                      │
│  ├─ DLsiteService   → DLsite 音频、游戏、视频和图片识别          │
│  ├─ BangumiService  → Bangumi 动画、游戏、漫画和小说识别         │
│  └─ SteamService    → Steam 游戏识别                             │
└─────────────────────────────────────────────────────────────────┘
```

## 前端入口

[Web 来源页](../../NineKgTools.Web/Pages/Sources/SourcesPage.razor.cs) 提供三种入口。桌面端的[交互识别](../../NineKgTools.Desktop/Services/IdentificationFlowService.cs)和 Web 共用 Core 的识别与写入逻辑。

### 1. 尝试识别 (`HandleIdentifyMedia`)

[Web 识别对话框服务](../../NineKgTools.Web/Components/Medias/IdentificationDialogService.cs)统一处理来源浏览、来源详情、待处理和任务历史重试。用户选择选项后可以取消等待。桌面端保留独立的进度和诊断窗口。两端均通过 `IdentifyForPreviewAsync` 区分已入库的只读结果、可提交草稿和未能匹配的原因。

### 2. 加入识别队列 (`HandleAddToIdentificationQueue`)

页面通过 `IdentifySingleMedia` 提交任务。用户可在任务页面跟踪进度，后台按识别策略决定是否需要再确认。

### 3. 添加监控文件夹 (`_addSourceFolder`)

先由 [WatchFolderService](../../NineKgTools.Core/Core/Services/Files/WatchFolderService.cs) 写进配置文件，写不进去时说明原因，列表和监控都不变。然后调用 `IdentifyBatchMedia` 开始监控，由批量任务派发每个来源的识别工作。

## 服务层

### 对外接口（前端调用）

[FilesService](../../NineKgTools.Core/Core/Services/Files/FilesService.cs) 提供以下入口。

- `IdentifyBatchMedia` 提交父任务，默认扫描第一层。在监视列表里的文件夹先开始监控再扫描，扫描有没有成功都不影响监控。
- `IdentifySingleMedia` 校验文件过滤规则，提交单个高优先级识别任务。
- 以上两种调用返回应用层 `TaskId`，用于进度和取消。Hangfire 作业 ID 可能随重试改变。
- `IdentifyForPreviewAsync` 返回 `IdentificationPreview`。非手动模式下明确未匹配、或站点没能答复时登记新来源，后者一并记下原因。取消和缓存未命中不会触发登记。
- `BeginManualAddAsync` 返回 [ManualAddTarget](../../NineKgTools.Core/Core/Services/Media/ManualAddTarget.cs)。已有正式媒体时可直接打开详情，否则由 `CreateDraft` 校验类型、子分类、标题与评分。
- `LoadDraftAsync` 和 `GetDraftsAsync` 读取待入库草稿。确认或暂存时传回持有来源版本的原草稿。

### 对内接口（任务层调用）

`IdentifyAsync` 在一次查询中读取当前路径的来源、正式媒体和待入库信息。它返回 [IdentificationOutcome](../../NineKgTools.Core/Core/Services/Media/IdentificationOutcome.cs)，由调用方决定后续操作。

| 结果 | 后台动作 |
|---|---|
| `Existing` | 返回正式媒体 ID、标题及类型。普通重扫无需联网。 |
| `Pending` | 扫描和监控在库中找到可读取的待确认版本，沿用标题和来源编号，保留 JSON 与版本时间。 |
| `Matched` | [WorkMetadata](../../NineKgTools.Core/Core/Models/Identification/WorkMetadata.cs) 保存可共享的作品资料，[MediaDraft](../../NineKgTools.Core/Core/Services/Media/MediaDraft.cs) 持有本次操作的来源、版本、联网策略和独立预览。 |
| `NoMatch` | 站点都答复了，但没有这部作品。非手动模式可以登记尚未出现的来源，并清掉之前记下的失败原因。 |
| `SitesFailed` | 至少一个站点没能答复，而其他站点也没找到。[SiteFailure](../../NineKgTools.Core/Core/Models/Identification/SiteFailure.cs) 写明站点和问题（连不上、超时、被拒绝、内容无法识别），存进 `MediaSources.SiteFailures`。来源留在待识别，下次启动自动再试，用户也可以全部重试。 |
| `CacheMiss` | 返回仅缓存未命中，不发出网络请求，不新增来源。 |
| `Unavailable` | 来源状态矛盾、指定的站点不可用、参数无效等，重试没有用，需要先处理。 |

取消通过 `OperationCanceledException` 向上传播。站点必须把网络和解析错误抛给上层。在内部捕获后返回空值的话，会被当成没有匹配结果，用户就不知道要检查网络。

### 待入库和确认

[待入库服务](../../NineKgTools.Core/Core/Services/Media/PendingIdentificationService.cs) 按来源暂存一条记录。两端用 `LoadInboxAsync` 读取独立的待识别列表、带版本的草稿和只读核对信息。版本包含待入库 ID、识别时间刻度、类型和 JSON 摘要。版本只保存在内存中，每次读取由现有数据重新计算。

- `CommitAsync` 在事务里核对当前来源和版本，写入媒体、来源及关联并清除已批准的待入库记录，返回正式 ID。
- `DiscardAsync` 要求调用者传入原草稿。它删除该版本并将来源退回待识别，磁盘文件保持不变。过期清理同样在事务内复核版本。
- 替换识别结果后旧窗口的批准和丢弃都会失败。损坏的草稿保留原文并记录警告。正常过期清理会跳过此类记录。

### 交互确认与字段合并

1. 从待处理列表或来源详情发起识别时，先核对来源 ID、状态和列表携带的待入库版本。用户在配置选项时若另一端已替换候选，本次操作在站点访问前停止。手动添加在窗口打开前读取来源，只在确认时建库记录。路径已有候选时，表单会提示确认创建将消耗该候选。资料是对着打开表单时的那个文件填的，所以 `ManualAddTarget` 记着它，提交时和识别出来的一样[核对](#来源改名与移动)。换掉了的不入库，填写的内容和原来的候选都留着，用户看过说明再提交一次，才按说明时的那个文件入库。
2. 重新识别默认沿用已有标题，显示站点建议，也可以主动选择建议或输入新标题。手动识别已填写的自定义标题优先。提交绑定读取时的来源和联网策略，不能通过修改预览对象换路径。已入库媒体若顶层类型不同，保存会被拒绝。
3. 两端用同一个 [DraftReview](../../NineKgTools.Core/Core/Services/Media/DraftReview.cs) 处理核对过程：改选候选、检查同名作品、改标题和确认。改选只换预览，确认之前待入库的结果不变。
4. [MediaRefresh](../../NineKgTools.Core/Core/Models/Media/RefreshFields.cs)记录查询时已有内容的字段。候选中有值、读取和写入时均为空的字段才参与补齐。包括发行日期、简介、描述及译文、文件大小、评分、链接、别名、其他信息、封面和附图。空白文字、默认的“暂无简介”和“暂无描述”、零评分、零大小及空集合按缺失处理。预览期间另一个窗口补写或清空的资料均保留。
5. 正式媒体 ID、来源路径和入口、收藏时间、标签、创作者、关联作品及专有字段不由站点刷新改写。附图是带有 `MediaId` 的一对多记录，匹配到属于其他媒体的附图时为当前媒体新建图片行，避免移走原关联。
6. `CommitAsync` 使用单独的作用域和事务。重复提交已确认的同一草稿返回原 ID。其他窗口变更标题、删除来源或替换待入库结果后，旧请求须重新核对。手工表单出现冲突时保留输入。本次接口调整沿用 SQLite 模型和待入库 JSON 格式。

### 同名作品和原位置

标题需要唯一。写事务里发现同名时整体回滚，释放写锁之后才检查库里那一部的原位置，因为断开的网络盘可能很久没有答复。等待有上限，见[限时访问存储](#限时访问存储)。[LibraryConflict](../../NineKgTools.Core/Core/Services/Media/LibraryConflict.cs) 按三种状态给出说明：

| 状态 | 判断 | 说明 |
|---|---|---|
| `Present` | 路径还在 | 另一份同名作品，请换候选或改标题 |
| `Missing` | 存储读得到，路径不在 | 不能确认新位置就是原来那一份，可以再试一次入库，由[移动检查](#来源改名与移动)决定 |
| `Unavailable` | 没有权限、挂载点为空、没有答复 | 保留原关联和候选，请恢复连接后重新检查，不要改标题 |

单条、批量和后台入库使用同一段说明，候选始终保留。同名或暂时不可见都不会改绑、丢弃或覆盖原记录。

### 限时访问存储

断开的网络盘可能让系统调用一直不返回，也没有办法中止。入库、加入识别队列、后台识别和启动扫描对文件系统的访问都经过 [StorageProbe](../../NineKgTools.Core/Core/Services/Files/StorageProbe.cs)：

- 在单独的线程上执行，可以随时取消。只是给用户看状态时最多等 5 秒，要入库或加入识别队列时最多等 15 秒，休眠的硬盘转起来常常要十秒左右。超时当作没有答复：原位置按 `Unavailable` 处理，来源自己没有答复时不入库、不排队。批量入库和全部重试接着处理下一项。
- 任务的 `ValidateParameters` 只看参数，不访问磁盘。文件在不在、会不会被过滤，提交前检查一次，执行时再检查一次，都有时限。监控已经检查过的不再检查，直接交给任务。
- 识别先看库里的记录，已经有结论的不访问磁盘。其余的在查询站点之前就读好标识、大小和各类文件的数量（[SourceContent](../../NineKgTools.Core/Core/Models/Media/Source/SourceContent.cs)），文件夹要列出里面的全部文件，两分钟没有列出新的才当作没有答复，文件再多、网络盘再慢也不会中途放弃。查询之后不再访问磁盘，站点可能很久才有答复，存储多半就在这段时间里断开。列到一半出错时再看一眼来源：读不到就是存储断开了，读得到就用看到的部分判断类型，大小算作未知，不把一部分当成全部。
- 存储读不到时和站点没有答复一样处理，记为 `SiteProblem.Storage`：任务先重试，仍然读不到的来源留在待识别并写明原因，存储恢复后由监控补扫时再试，或者等下次启动。上一级目录读得到、里面也还有别的内容，或者监控一直看着那个目录、没有断开过，才认为文件真的不在了，或者文件夹真的空了，这两种不再重试，也不登记。登记时读不到磁盘的，类型只能按名字猜，读得到之后更正。
- 扫描监视文件夹时，里面的每个文件夹分开限时查看，因为它们可能单独挂载着别的存储。读不到的那个单独重试，见 [BatchSourceIdentificationTask](#batchsourceidentificationtask)。
- 启动时读不到的监视文件夹照样登记，恢复后再开始监听和补扫，见[监控中断与恢复](task-management-system.md#文件监控中断与恢复)。
- 存储断开后挂载点往往还在，只是里面空了，系统会马上回答找不到。所以新来源入库前还要确认文件读得到、文件夹里不是空的、类型和识别时一样、没有换过，否则不入库，候选保留。文件系统不提供文件标识时只看内容有没有变。已入库的作品只补资料，不检查文件。
- 从上往下逐级访问，卡住时就知道没有答复的是哪个目录。它下面的其他位置接着等同一个调用，等够时间就按没有答复处理，不再占用新的线程，一整批都在断开的网络盘上时合起来只等一次。别的存储不受影响。
- 卡住的调用返回就说明存储恢复了，下一次照常访问。强制卸载后重新挂载时它可能永远不返回，所以 30 秒后允许再试一次，仍然没有答复就把间隔加倍，最长 5 分钟。

### 换成另一部作品

认错作品时用 [MediaReplacement](../../NineKgTools.Core/Core/Services/Media/MediaService.Replacement.cs) 整体替换，和只补空缺的刷新是两个动作。

1. `BeginReplacementAsync` 读取当前记录和新作品，按 [MediaFields](../../NineKgTools.Core/Core/Services/Media/MediaFields.cs) 的清单逐项比较，列出会覆盖的内容。比较的是实际会写入的值：社团和创作者先按名称、别名对应到库里已有的记录。去掉格式、合并换行后的文字只用来展示，看起来一样也可能不同，不能用来判断要不要列。
2. 入库时把站点给出的各项原值的摘要写进 `Medias.SiteValues`。之后和当前值不同的就是手工改过的，不需要在每个编辑入口分别登记。手动添加的作品全部算手工填写。旧版本入库的没有摘要，只能说明分不出来。
3. `ConfirmReplacementAsync` 在一个事务里核对版本和标题，必要时切换子类型，写入新作品的全部资料，新作品没有的内容清空。来源、入口文件、收藏及时间、相关作品和入库日期在写入前后各读一次，不一致就回滚。
4. 核对期间内容被改过时拒绝替换。收藏、相关作品和入口的变化不影响，因为它们会保留。

### 已入库媒体的类型转换

普通编辑只能选择同类型的分类。重新识别若返回不同类型，保留现有记录。用户可退出编辑，从详情页[转换媒体类型](../user-guide/03-media-library.md#如何转换媒体类型)。这一操作不改来源的类型提示，也不消耗待入库候选。

1. `BeginConversionAsync` 在独立作用域读取最新记录，检查编辑版本、子表唯一性、SQLite 外键设置和已有来源的状态。返回的[转换数据](../../NineKgTools.Core/Core/Services/Media/MediaConversion.cs)不持有数据库上下文。
2. `Preview` 按[五类子表映射](refactoring-plan.md#五类媒体转换调研)计算目标类型支持的同名职责、将移除的资料和多作者选项。两端对有损失的预览要求勾选确认。更改选择会清除确认。文本只有一个作者外键，多作者时服务也会拒绝未选作者的请求。
3. [确认方法](../../NineKgTools.Core/Core/Services/Media/MediaService.Conversion.cs)在 SQLite 写事务中复查目标分类和原始快照。资料、职责或预览中展示的姓名变化会使旧预览失效。允许单独调整的收藏、入口文件和关联作品按事务开始时的最新数据保留。
4. 保留 `Medias.Id`，切换子表并更新分类。清空 EF 跟踪状态，按新类型加载并写入保留的职责。`MediaCreator` 的汇总包含当前职责和原先没有对应职责的直接关联。旧表没有记录同一人兼具两种关联的来源，已有明确职责时按职责处理。
5. 再次清空跟踪状态并回读，核对派生类型、分类、角色、基表字段、来源、标签、附图、双向作品关联以及收藏时间。验证失败回滚整个事务。提交后按原媒体 ID 更新已启用的向量存储，返回新的编辑草稿。

### 保存后的恢复

正式媒体、来源和待入库状态在主库事务中提交。提交后按以下规则处理，图片或向量故障不会重新执行入库，也不会把已确认的作品重新送回待处理列表。

- [搜索缓存](../development/search-system.md#缓存与恢复)在命中和回填前核对 SQLite 提交版本。关键词结果依赖主库，语义结果同时依赖向量库。另一进程新增、改名、删除作品或修复向量后，下一次搜索会重新核对受影响的结果。
- [图片保存](../../NineKgTools.Core/Core/Services/Images/ImageService.cs)先按实际字节计算 SHA-256。只有远端地址时按完整 URL 匹配。新记录使用随机访问名，保留扩展名。封面与头像可以共用记录，每条附图只属于一部作品。两端在保存编辑时统一提交图片和关联。Web 选图后沿用弹窗缩略图，取消编辑不会留下新记录。
- [图片恢复](../../NineKgTools.Core/Core/Services/Images/ImageService.Cache.cs)优先读取原路径，有摘要时核对 SHA-256。遇到缺失或损坏时，先尝试库内原始字节和同摘要缓存。允许联网且本地没有可用内容时才尝试 URL。新缓存位于 `Images/sha256/<摘要前两位>/<十六进制摘要>.img`。相同内容只需要一份缓存。媒体提交后，先写同目录临时文件，再原子替换目标并核对原记录后更新引用。写缓存失败时仍可返回本次已读到的字节。
- 删除作品时先解除附图归属，再在同一事务删除作品。其他作品或头像仍可引用旧记录。[定时清理](../../NineKgTools.Core/Core/Services/Images/ImageService.Maintenance.cs)只删除已无附图、封面、社团头像或人物头像引用的行。语句提交后才回收受管文件，删除前再次核对引用。保留规则见[配置参考](../reference/config.md#cache_cleanup)。
- 后台命中已入库来源时按媒体 ID 重查当前封面和附图，只为缺失或空文件加载原始内容，不联网。正常读图时还会检查长度相同但内容已损坏的缓存。旧路径存在且有效时继续使用。库内没有原始字节、可用文件和有效 URL 时无法自动还原。
- 启用 AI 和媒体向量功能时，入库、编辑及类型转换后尝试更新 `media_{id}`。失败由已有的 [MediaVectorSync 任务](ai-system.md#51-mediavectorsynctask)再次核对。`CacheOnly` 入库不下载或生成向量，独立的向量同步任务仍按自身配置运行。

### 来源核对和批量操作

[SourceStates](../../NineKgTools.Core/Core/Models/Media/Source/SourceState.cs) 对照来源的两个标志、正式媒体和待入库关联。[PendingInbox](../../NineKgTools.Core/Core/Services/Media/PendingInbox.cs) 在同一条来源查询中读取两个可操作列表，另外查找缺少来源的孤立结果。首页使用同一套分类和 JSON 校验，只累计数量。无法读取的资料、标志矛盾和孤立记录只返回编号、路径和原因。

[PendingBatchService](../../NineKgTools.Core/Core/Services/Media/PendingBatchService.cs) 为入队、移除来源、批准和丢弃提供逐项结果。宿主在确认前固定选项，服务在每个来源独立的作用域内操作。用户可以看到冲突原因，底层数据库错误写入日志。批次只汇总已执行的动作，入队成功不代表识别成功。

从待识别列表入队时，服务检查来源 ID、路径和未处理状态。单项任务开始时按同一 ID 再次核对，随后使用识别时的版本完成写入。未匹配结果带有查询时的来源编号，仅初次发现的新文件需要登记。普通重扫及交互式重新识别不受这项入队条件限制。

### 文件验证逻辑

`IsValidMediaSource` 先检查忽略文件名和通配符规则，对现存文件及目录再检查隐藏与系统属性。文件还会检查最小大小及扩展名，目录必须包含文件。手动模式可在不满足自动扫描规则时直接通过指定站点和 ID 查询。

## 任务层

### UnifiedTaskService

[UnifiedTaskService](../../NineKgTools.Core/Core/Services/Tasks/UnifiedTaskService.cs) 维护应用任务和 Hangfire 作业之间的映射。`SubmitTaskAsync` 和 `SubmitParentTaskAsync` 返回作业 ID。调用方保留 `task.TaskId` 查询进度。`ExecuteTaskImmediatelyAsync` 与排队执行共用识别并发限制。

### SingleSourceIdentificationTask

[单项任务](../../NineKgTools.Core/Core/Services/Tasks/IdentificationTasks/SingleSourceIdentificationTask.cs) 为每次执行创建作用域并记录识别诊断。它判断是否应登记未匹配来源、暂存结果或执行入库事务。

- 已入库来源在后台任务中直接保留原记录，不查询站点（后台没有用户确认，查询结果无处可用）。请求忽略缓存或强制刷新时，只把缺失的图片缓存按图片记录的原地址补回来。交互界面仍可显示预览，由用户确认更新。
- 启动时的例行扫描带有 `SkipKnownUnmatched`：来源已登记为待识别（此前没有匹配结果）时不再联网，结果为 `KnownUnmatched`。用户主动扫描、从待识别列表入队、配置了 `skip_cache` 或强制刷新时照常查询。
- 只有按编号找到或名称一致的匹配（`WorkMatch.IsCertain`）才自动入库。名称只是相近、自动入库关闭或使用手动模式时，识别成功后暂存，等用户确认。遇到同名作品时保留候选，任务按原位置的状态说明冲突。
- 站点没能答复时任务报告失败并记下原因，来源留在待识别。监视文件夹里的由下一次扫描带上，包括扫描的规则不会收的文件夹。别处的在启动时重新提交任务。登记时存储可能没有接上，记下的类型不准，所以按磁盘上现在的样子判断。
- 任务记住提交时来源的状态（`SourceBaseline`，来源编号、待入库结果和提交的时刻）。排队或等待重试期间，用户改选、丢弃或另外得到了结果，来源被移除或重新登记，旧任务就此结束，不再查询，也不写入。这个状态在访问磁盘之前读取，检查磁盘可能要等很久，这期间的改动同样算后来的。监控发现的、恢复之后补扫的也从开始处理时算起，不是从提交任务时算起。同一个新文件排了两个任务时，第一个登记的来源被用户移除之后，第二个同样不会把它加回来。扫描派发的任务都以接受扫描请求的时刻为准，排队和列出文件夹期间用户移除、丢弃的不会又回来。
- 标题和版本冲突需要人工核对，队列不自动重试。成功时 `ResultData["outcome"]` 为 `Existing`、`Pending`、`Imported`、`Relinked` 或 `KnownUnmatched`，只有在完成相应操作后才报告成功。

### BatchSourceIdentificationTask

[批量任务](../../NineKgTools.Core/Core/Services/Tasks/IdentificationTasks/BatchSourceIdentificationTask.cs) 枚举文件并创建单项任务。父任务派发结束后释放工作线程。每个子任务最终结束时更新计数，重试中的任务仍未结束。最后一个子任务结束后汇总结果。监控在扫描之前就已经开始，和扫描的结果无关。

- 文件夹自己和里面的每个文件夹分开限时查看，同时查看 4 个。里面的某一个读不到时派发一个标着 `IsUnchecked` 的子任务，由它重试并判断是不是作品，不是的结果为 `Skipped`，一直读不到也不登记，下次扫描再看。没有权限的跳过并记日志。
- 列到一半出错、文件夹却还读得到的，可能只是偶然，再列一次，总是这样才报告失败。读不到的用 `ScanWhenReady` 记下来，恢复后由监控补上。
- 上次因为站点或存储的问题没能识别的来源，只要在这个文件夹里，就由扫描带上一起再试，每个只提交一次。现在看不到的按来源编号交给监控，文件夹恢复之后看得到了各再试一次，正在排队的、期间有了结果或者被移除的不再试，看磁盘要等一会儿，所以提交之前再确认一次还是不是那一条，轮到执行时也一样。挂载点里放着别的东西时，扫描会正常结束，看不出存储没有接上。
- 什么都没有找到时，监视的可能是还没有接上存储的空挂载点。用 `ScanWhenReady` 记下来，监控发现文件夹换了内容之后再扫描一遍。

### 扫描与文件监控重叠

[SourceDiscovery](../../NineKgTools.Core/Core/Services/Files/SourceDiscovery.cs) 在同一宿主内按完整路径协调扫描子任务和监控提交的单项任务。两者各自报告进度。先执行的一项完成读取、识别和保存后，等待者再读库。普通重扫遇到已有媒体或待确认版本时无需查询站点。取消等待不会取消正在执行的识别，前一次失败也不会让路径永久占用。

- 目录任务即使继承了自动入库或强制刷新选项，也不会替换或批准现有候选。用户仍可在单项入口重新识别、确认或丢弃。
- 不同路径可以并行。路径去掉尾部分隔符，在 Windows 忽略大小写。软链接、挂载别名和多个进程不共用等待状态。跨窗口写入仍需事务内的来源版本检查。
- [监控服务](../../NineKgTools.Core/Core/Services/Files/MonitorService.cs) 为每次启动分别跟踪创建、删除和补扫回调。停止时拒收新事件，取消稳定性检测和补扫，等已登记的回调结束后释放资源。已经入队的任务保留各自的取消入口。应用退出时同时禁止重新启动监控，内存队列不会跨进程恢复。

### 来源改名与移动

来源按完整路径登记。只有移动证据充分时才更新原记录。

- **监控目录内的改名**　[FolderMonitor](../../NineKgTools.Core/Core/Services/Files/FolderMonitor.cs) 把系统的改名事件作为一个事件交给 `MonitorService.OnFileRenamedAsync`，由 `SourceService.MoveAsync` 在与识别相同的路径窗口内改写路径。媒体、待确认结果和入口文件一并跟随。旧路径没有记录或新路径已有记录时，这个路径本身退回“旧路径缺失 + 新路径新增”两条独立流程。移动后仍是待识别状态的来源会按新名字提交一次识别。
- **处理之前又有变化**　处理可能晚于通知，存储断开时要晚很多。[Renaming](../../NineKgTools.Core/Core/Services/Files/Renaming.cs) 记着之后又收到的通知。又改了名的，到最后的名字那里去核对。有别的东西放到这个名字上，或者监听中断过的，那里的不一定还是改名的那一个，只认标识和内容。和同一个名字有关的通知按先后处理，几个文件夹接连换名字、互换名字时不会跟错。macOS 会把挨得很近的几次改名合并成一条通知，看不出谁变成了谁，这时记录留在原处。旧路径上又有了文件时，那是十分钟以前就有的另一个才跟随：改标签、存文档的软件常常先把原文件改名留作备份，再把刚写好的改成原来的名字，这时记录留在原处。
- **改名时怎样核对**　文件编号和创建时间都一样的，就是原来那一个。Windows 上的 FAT 和 exFAT 改名后文件编号会变，只看创建时间。没有别的东西放到新名字上时相信系统的通知，改名之前就在那里的都跟随，不管识别之后重新保存过没有、换过更好的版本没有。先后差不到三秒的分不清，还要看内容：大小和修改时间没有变的候选跟随，已入库的不跟随，刚拷出来的另一份不能接管原来的记录。改名之后又有别的东西放到这个名字上的，FAT 和 exFAT 上标识一样也证明不了，内容也没有变才跟随。
- **改名的是文件夹**　里面单独登记的来源也跟到新路径，不论文件夹自己有没有记录。记录原地改写，目标路径已有记录的那一条保持原样。文件夹没有换，不代表里面的文件也没有换，所以每条来源都在事务之前分开限时核对，同时核对 8 个，写入时再确认记录没有变过。改名之后它所在的各级文件夹里都没有放进或拿走过东西的，还是改名时的那些，其余的按上面的规则逐个比较。通知只说文件夹改了名，没有提到里面的，所以文件系统不提供标识、文件夹又动过时，内容没有变才跟随。换成了别的文件、不在了或者说不清的留在原路径。改名的时间取自上一级文件夹的修改时间，和里面的时间来自同一块存储，不受两边时钟不一致的影响。
- **核对时读不到**　改名的通知只有一次。新位置暂时读不到的，不论文件夹有没有动过，都等恢复之后再核对（同一块存储上的空文件夹不算读不到，里面是真的空了）。存储恢复、重新监听之后马上再核对，排在补扫和扫描之前，免得新名字先被当成没见过的作品登记。其余时候 30 秒后再核对，仍然读不到就把间隔加倍，最长 5 分钟，不影响其余的先跟过去。文件夹里单独挂载的存储没有接上时，系统对它上面的文件回答的是“没有这个名字”，要往上看到空的挂载点或者断开的链接才分得出来，同样按读不到处理。收到了通知的改名，退出程序时会先做完，最多等 10 秒。
- **没有在监听时改的名**　存储断开、程序没有运行时改的名，系统不会再通知。互换名字之后路径都还在，里面也可能都有同名的文件，光看路径看不出来，收藏却已经指向了另一部作品。所以开始监听、重新监听之后，以及用户让它扫描之前，由 [UnnoticedRenames](../../NineKgTools.Core/Core/Services/Source/UnnoticedRenames.cs) 把登记过的来源对到现在的位置上：逐个限时读标识，同时读 8 个，和登记时一样的不动。不一样的，到别的登记过的位置和它原来所在的文件夹里去找，只找到一处才算。文件夹改了名，里面单独登记的跟着。新的位置上有别的记录时，那一条也要能走开，互换的几条在同一个事务里一起改，写入时再确认记录没有变过。文件夹还是那一个，里面的作品内容却全都换过的，说不清还是不是它，留在原处。FAT32 上改一次名，文件夹自己的编号就可能变，里面的文件不会。这时看里面最大的那个：标识和内容都没有变，登记过的一个不少，只在一处找得到，就是搬到了那里，专辑和里面单独登记的歌一起走。证明不了的专辑留在原处，打开时说明，里面认得准的照样跟过去。系统只通知第一层，里面几层的改名同样靠它。现在没有在监听的（存储刚刚接上还没有发现，或者系统的监听数量用完了），每次扫描之前都要对，不然新的名字先被当成没见过的作品登记，同一个标识有了两条记录，就再也对不过来了。
- **单个文件的名字又给了别的文件**　那个文件没有登记过时分不清：改标签的软件常常先把原文件改名留作备份，再把写好的改成原来的名字。这时记录留在原处。
- **正在对的时候又改了名**　改记录之前要占一个名额，整个对一遍时占满，从订阅之前一直占到对完（`FolderMonitor.HoldAsync`）。这期间收到的通知等着。对的时候改过记录的话，等着的通知之后只认标识和内容，因为磁盘上的结果已经对过了，照着再改一遍会跟到别的文件夹上。
- **没能对过来的**　文件系统不提供标识、原来的那个已经拿走了、入库之后另写一份替换过的，记录留在原处。打开之前由 [FileOwners](../../NineKgTools.Core/Core/Services/Source/FileOwners.cs) 看一眼，会打开另一部作品的文件时说明原因，不打开，来源详情页也写出来。要看三处：
  - 入口文件自己。就是登记的那个文件时，别的不用再看。两个文件夹都没有动，只互换了里面的启动程序的，也只有看它才知道。
  - 它所在的文件夹。先看标识，认不出来的再看内容：最大的那个和一多半的内容都一样，而且比登记在这里的那一条更像。用同一个引擎做的游戏带着一模一样的运行库，只看最大的会认错。
  - 上级文件夹。专辑互换了名字，里面单独登记的单曲也就不是原来那首了，它自己说不清时看上级。没有整张登记过的也看，一直看到监视的文件夹，或者文件多到不像一部作品的那一级。

  和另一部登记过的一样，可能是换过名字，也可能只是拷过来的（备份、换上音质更好的一份）；登记的那些在别处，也可能是用户挪走留着的旧版。平常的用法比换过名字多得多，所以标识说得清的听它的，其余的要两边都对得上才算换过。没有标识可以比较，或者重新挂载之后变过的，到那一部自己的位置上去看现在是谁的，两部都带着的文件（同一个引擎的运行库）不算在内：
  - 还是它自己的。登记的大部分还在，或者名字没有变、大小只差一点（改过标签、更新过一版）。这里的是拷过来的，照常打开。读不到时说不清，也照常打开。
  - 是应该在这里的。登记的大部分在那里，或者每个文件的大小都只差一点，而且比和那一部的更接近。两边换过了。那一部登记时自己就有这样一份的不算。只有一部分在那里时，再看一眼是不是更像第三部的，几个游戏可能用了同一个引擎。
  - 是第三部的，第三部也不在它自己的位置上。几部一起轮换，或者删掉了第一部、后面的依次往前改了名。这一部自己的大部分还在时不算，多出来的可能是用户放进来的。
  - 是不认识的。可能是换过之后又改过，也可能是拷完之后那一部又换了新版，说不清，照常打开。
  - 已经没有了。也可能是用户删掉了多余的一份，所以要在同一个监视文件夹里，它的一个不少都在这里，并且记过这里应该是什么。

  后三种没有直接的凭据，标识没有变的，或者这里的看得出是另一部一个不少地拷过来的，就不再往下猜。

  反过来也看一眼。换过名字的那一部又改过标签时，单看这里认不出来。应该在这里的在旁边那一部的位置上，这里的又和那一部登记的差不多大，同样是两边都对得上，说明里写出现在在哪里。只有一边对得上的不算：把旧版挪到“旧版”文件夹里留着，原来的位置上放新版，登记的那些也在旁边。换名字的只会是其中一级，所以只看那一级旁边登记过的。两张专辑都没有整张登记、各自登记的又不是同一首时，看它们所在的文件夹，这时同一个文件夹里登记过的别的只要还在自己的位置上，就不是换过。最多看 2 秒，登记得很多时也不会让用户一直等。

  没有入库的，是用户拿新版换掉了这里的，只有互换了才算。0.3.0 之前入库的没有记过是哪些文件，除了标识，还有入库时一共多大可以比，两边都要一点不差才算。入口文件更严，一模一样的启动程序太多，还会各自更新，只有顺着找下去找到了应该在这里的，或者标识能证明就是另一部的那一个才算。证明不了，但是内容和另一部登记的入口一样、那边的却不见了，可能是挪过来的，也可能是先拷过来、再把那边的删掉的，这时不说是谁的，只说看到了什么，请用户决定要不要用它。几个启动程序碰巧一样大、时间也一样时，先听标识的，标识能证明是另一部的那一个就算。标识说不清的再看[内容样本](../../NineKgTools.Core/Core/Services/Files/ContentPrint.cs)，选入口时从头到尾均匀地取了 64 KB 记下来。两样都一样的，打开哪一个都没有区别。确实要用另一部的，重新选择一次，之后就认它。两部都改过内容又互换的，三部以上轮换、其中又有改过的，没有凭据，看不出来。

  Windows 上只有 NTFS 的标识能当作证据，它的编号带着第几次使用。FAT 和 exFAT 的编号是目录项的位置，空出来之后会给别的文件用，刚空出来的名字马上再用时，创建时间也会沿用。换上去的另一个可能两样都和原来的一样，所以内容也没有变才算是它。对改过的名、入库前核对候选、判断是不是移动过的时候都一样，见 `FileIdentity.IsProof`。
- **页面早就打开了**　这期间后台可能把记录对到了别的位置，另一个窗口可能换过入口。`SourceService.CheckEntryAsync` 按来源编号读一次记录，核对和启动用的都是这一份，页面不用自己记着的路径。和页面上显示的不一样时不打开，先把页面换成现在的，由用户看过再点一次。入口在不在也在这里看，等存储答复都在核对的时候等完。核对前后各看一眼，中间又变过的，例如入口刚刚才出现，对着现在的再核对一遍，还没有看过是谁的不能打开。最后文件和记录都没有变过，拿到路径就马上启动，中间不再等磁盘，不然等的时候又可能换成了另一部的程序。
- **照说明改回来**　程序开着的时候，用户把名字改回来也会有通知。改了名的如果是另一部作品的文件，记录不跟着走，留在原处正好对上。和打开时用同样的规则，说得出是另一部的才不跟，不然照说明改回来，收藏反而会互相指到对方的文件上。改名的是文件夹时，里面单独登记的认不出来的看十条，多半是别处的就都不跟，只是换在它里面的照旧一起跟着走。原来的名字上放着的已经是它自己（改回来改到一半），或者改成的那个名字下登记过的正好都对上了，同样不跟。说不清的照旧跟过去，系统说改了名的就是它，通知也只有这一次：备份的硬盘断开了、多余的一份删掉了，都不能让收藏和评分跟不过去。认不出来的跟过去之后，不记成那里现在的那一个，不然换过的就再也看不出来了。
- **持久化身份**　[FileIdentity](../../NineKgTools.Core/Core/Services/Files/FileIdentity.cs) 从操作系统读取卷或设备、文件编号和创建时间。Linux 使用 statx 的出生时间，监听器另用挂载 ID 检测目录切换。Windows 通过文件句柄读取信息，NTFS 的文件编号带着第几次使用，在一个卷上不会重复，创建时间变了也还是它（互换两个文件的名字时，它们会沿用那个名字原来的创建时间）。macOS 读取 64 位 inode。身份信息只用于辅助判定移动，不能用于鉴权。文件系统未提供有效信息时返回空，仍可正常入库。
- **数据库**　迁移 `V0_3_0_SourceFileIdentity` 给 `MediaSources` 增加可空的 `FileKey` 与 `EntryFileKey`。前者标识来源本身，后者用于文件夹的入口文件。旧记录保留空值。只从文件系统获取身份，不信任预览或旧 JSON。
- **识别时看到的内容**　`FileKey` 由 [SeenFile](../../NineKgTools.Core/Core/Services/Files/SeenFile.cs) 读写，记着来源的身份，以及最能代表作品的那些文件的大小和修改时间：决定作品类型的那一类文件（游戏看全部文件），每种扩展名取最大的 10 个，一共不超过 30 个。封面和扫描图不影响它。另外记下最大的那个的身份和相对路径。来源是符号链接时，大小和修改时间看它指向的文件。入库之后继续保留，用来在改名和移动时认出它。
- **待入库期间换过没有**　内容没有变，或者标识能证明是同一个文件，就没有换过。FAT 和 exFAT 的标识证明不了，只看内容。两样都说明不了的不入库，候选保留，请用户核对。不能只看其中一样：编辑标签会改变大小和修改时间，把整个库拷到新硬盘后标识全都会变，有的网络盘重新挂载后文件编号会变，Samba 把访问时间或文件夹的修改时间当作创建时间。只有创建时间一样也不够：Windows 上刚空出来的名字马上再用时，新文件会沿用原来的创建时间。文件夹看里面的内容，最大的那个还在，或者大部分还在，就没有换过。算还剩多少时一对一地找，几个大小和时间都一样的只剩一个，就只算剩一个。删掉不要的格式、补上缺的曲目、改名、挪位置都不算换过。有的软件改标签时另写一份再替换，整张专辑都这样改过的和换了一张分不清，也要核对一次。最大的那个原来在单独挂载的另一块存储上，那里现在是空的，或者链接断开了，按存储没有接上处理。
- **用户认定还是这部作品**　打开核对之后可以认定，按现在的内容入库，批量和后台不会替用户认定。认定的是核对时看到的那一个，入库时再比较一次，之后又变了就要求重新核对，不管换上来的和最初识别的那个像不像。只有能证明最初的那个又放了回来（标识一样，内容也没有变）时不用再问。这里比识别之后的核对严：大小和修改时间都一样，标识却明确不同的，是换上来的另一个，同样要重新核对。标识只变了一半的不一定是另一个：Samba 上播放一次，创建时间就变成了修改时间；有的网络盘没有固定的文件编号，重新挂载之后会变。Windows 上文件编号变了就是另一个。文件夹看里面最大的那个，它没有换时，文件夹自己的标识变了没有关系。看过说明之后改选了别的作品，也算核对过现在的这一个。写入之前的最后一次核对先读完里面的内容再比较，入库的大小和记录都来自这一份，之后不再读磁盘，不然会把刚换上来的大小记到他核对过的那一个上。代表作品的文件有一个不一样，或者没能读全，都不入库。
- **扫描和待入库批准**　`MediaService` 先按站点作品页和媒体类型查找候选。先比较文件身份，要求唯一匹配。网络盘重新挂载之后只有设备号变了、内容也没有变的，同样认得出来。FAT 和 exFAT 上身份一样的，内容也要没有变。只有创建时间一样不算，访达和 robocopy 拷出来的另一份会保留它。同一作品的不同拷贝、旧记录缺少身份时禁止推断移动，走普通入库和标题冲突流程。身份吻合后再由 [SourcePresence](../../NineKgTools.Core/Core/Services/Files/SourcePresence.cs) 检查旧路径确实缺失、父目录和最近的监视目录可检查。目录非空不能证明原卷在线，所以两项都要满足。移动的是文件夹时，还要拿旧记录记着的内容和里面现在的比较，办法和[待入库期间换过没有](#来源改名与移动)一样：新的候选是在新位置上识别出来的，它自己和磁盘当然对得上，看不出里面的早就换成了另一张。换过的、读不到的都不迁移，原记录和候选都保留，用户核对之后认定还是这部作品，收藏才跟过去。身份吻合但旧路径读不到时不能确认，原关联和候选都保留，也不另存一份。只有用户已经看到和库里哪一部冲突、之后又改了标题来入库，才算明确要另存。原样再点一次、看到之前就改过标题，或者旧候选没有匹配信息，都不能这样推断。
- **入口文件**　文件到文件、目录到目录的移动比较来源身份。单文件整理进文件夹时，核对新目录里实际入口与原文件的身份。文件夹变成单文件时，比较原入口与新文件的身份。选择新入口时一并更新入口身份。`EntryFileKey` 除了身份还记着大小、修改时间和内容样本，文件系统不提供身份时靠它们认。
- **并发**　文件系统探测都在写事务之前进行，并且[有时限](#限时访问存储)，避免慢速存储占用 SQLite 写锁或卡住整批入库。确认是不是移动可能要等很久，所以开始写事务之前，把要入库的内容和入口文件从头再核对一遍，这期间变过的不入库，候选保留。锁内复核候选媒体、来源 ID、原路径、文件身份、入口和待处理版本，再由同一事务完成换绑与待处理清理。文件系统和数据库没有跨系统事务，发生并发替换时需重新扫描核对。

## 网站层

### WebsiteService

[WebsiteService](../../NineKgTools.Core/Core/Services/Websites/WebsiteService.cs) 负责站点顺序、取消、超时、诊断及缓存。每个 [IWebsite](../../NineKgTools.Core/Core/Services/Websites/IWebsite.cs) 提供 `Definition` 和 `GetWorkAsync(WebsiteQuery, …)`。查询只包含文件名、推测的顶层分类和可选作品 ID。站点返回 [WorkMetadata](../../NineKgTools.Core/Core/Models/Identification/WorkMetadata.cs) 和 [WorkMatch](../../NineKgTools.Core/Core/Models/Identification/WorkMatch.cs)，后者说明凭什么认定是这部作品，并带上同一次搜索的其他候选，只描述这一次识别，不进缓存。创建预览时再绑定当前来源、大小、入库时间和用户标题。

[识别缓存](../../NineKgTools.Core/Core/Services/Cache/IdentificationCacheService.cs) 使用版本、站点、规范化的作品 ID 和请求时的语言地区作为键。站点名必须匹配，直查结果必须与请求的编号一致。搜索结果没有编号时仍可预览，跳过缓存。清空缓存会切换版本，迟到的请求无法回填新版本。

`SearchAsync` 供用户自己查找作品。输入作品编号或作品页地址时直接给出那一部，否则同时问所有已启用的站点。推测的分类可能不对，这里只用来排序，不筛掉结果，类型写在每个候选上。没能答复的站点单独列出，不影响其他站点的结果。

### 名称是否一致

[TitleMatch](../../NineKgTools.Core/Core/Services/Websites/Search/TitleMatch.cs) 比较文件名和站点标题。忽略括号里的格式、语言等标签、作品编号、版本号、标点、大小写和全半角。续作编号、副标题、季数和版本名（例如“完全版”）算不同的作品。视频文件名里的集数忽略。条目有中文名时两个名字都比较，取更接近的一个。

开头的括号可能是社团，也可能是另一个版本，按依据处理：

| 括号里的内容 | 处理 |
|---|---|
| 季数、前传、外传、重制版、体验版等，或以“篇”“版”等字结尾 | 算作品名的一部分，和原作不是同一个名称。和字幕组写在同一个括号里也一样 |
| 汉化组、字幕组、展会编号、格式和语言等标签 | 整个括号都认得出来才忽略。字幕组靠“字幕组”“Raws”“Sub”这样的结尾和几个常见的名字来认 |
| 其余内容 | 比较名称时先不算。名称一致后由 `WebsiteService` 核对站点返回的社团、开发商、作者和标题，都对不上就记入 `WorkMatch.Doubt`，交给用户确认 |

站点上有几部作品的名称都对得上时，写法最接近的优先，连标点都相同的排在最前。写法同样接近的（例如旧版和新版同名）再读取详情，不止一部说得通就记 `WorkMatch.HasNamesake`，交给用户确认。漫画和小说这类详情能分清的不受影响。

站点先按搜索列表判断名称是否一致。列表可能还没有更新，所以读到作品页之后，`WebsiteService` 再用作品页给出的标题和别名核对一遍，都对不上就记 `WorkMatch.IsListedDifferently`，交给用户确认。Steam 的列表多半给出英文名，作品页给出设置里那种语言的名字，对不上时再读一次英文名，写进别名。

同名的另一部和英文名只用来核对，单独限时（站点时限的三分之一）。没有读到时留着已经读到的作品，交给用户确认，不能整个当作站点没有答复。

视频文件名后面有集数或画质，不能证明开头的括号是字幕组。单独的数字放在开头，分不清是集数还是季数，也要确认。

[RelevanceScorer](../../NineKgTools.Core/Core/Services/Websites/Search/RelevanceScorer.cs) 把名称一致的排在最前，其余按相关度和长度比例排序，匹配度最高 99%。只有名称一致或按编号找到时才是 100%。

### IWebsite 接口

每个站点通过 [WebsiteDefinition](../../NineKgTools.Core/Core/Services/Websites/WebsiteDefinition.cs) 声明唯一名称、适用分类、ID 规则和配置开关。名称匹配忽略大小写，重复注册会在创建服务时失败。内置站点保留原有配置，扩展站点默认关闭。`Unknown` 作为通用分类可容纳所有站点。

[WebsiteCatalog](../../NineKgTools.Core/Core/Services/Websites/WebsiteCatalog.cs) 按依赖注入顺序收集这些声明。设置页读取完整目录，识别对话框读取已启用目录。两端只保留声明，不持有作用域内的站点服务。单个 ID 和多站点映射使用相同的示例与校验器，执行时再次校验。校验失败不发请求。手动任务在入队前要求所选站点有对应的 ID。

`WebsiteIdRule.Normalize` 将合法输入转成统一 ID，无效时返回 `null`。未指定规则时只去除两端空白。候选按 ID 去重，按分数降序排列，同分时保持站点返回顺序。诊断展示其中前五项。新增站点可参考[开发指南](../development/README.md#接入识别站点)。

### Steam 游戏识别

1. [SteamService](../../NineKgTools.Core/Core/Services/Websites/Steam/SteamService.cs) 在请求开始时读取语言和地区。直查使用正整数 AppID。文件名查询通过 [SteamSearch](../../NineKgTools.Core/Core/Services/Websites/Steam/SteamSearch.cs) 提取一次关键词，供多次搜索和候选评分复用。诊断记录关键词、排序、分值和选择结果。
2. `appdetails` 明确返回 `success=false` 或条目为非游戏时，按未匹配处理。缺少成功标识、响应无法解析、详情编号与请求不符或游戏没有名称时，记录站点异常，不写缓存。只有识别策略允许时才回退到后续站点。
3. [游戏资料映射](../../NineKgTools.Core/Core/Services/Websites/Steam/SteamService.Game.cs) 将平台、开发商、发行商、评分、发售日期、标签和图片地址放入作品资料。首个开发商作为社团，全部开发商、发行商和 AppID 仍写入 `Infos`。待入库 JSON 继续保存 `GameMedia` 预览。
4. 搜索命中的 AppID 来自详情本身，无需开启任务诊断。`00730` 和 `730` 对应同一缓存键。请求期间修改语言或地区时，原结果只进入原配置的缓存。后续仅缓存查询可按 AppID 读取，文件名本身不作为作品键。

### Bangumi 动画、游戏、漫画和小说识别

[BangumiService](../../NineKgTools.Core/Core/Services/Websites/Bangumi/BangumiService.cs) 在每次识别开始时读取一次凭证。[BangumiApi](../../NineKgTools.Core/Core/Services/Websites/Bangumi/BangumiApi.cs) 在本次搜索、详情和人物请求中沿用该凭证。未设置时不发送授权头。凭证不进入作品资料和待入库记录。

1. 直查只接受正整数编号，按详情确定分类。按文件名查询时，[BangumiSearch](../../NineKgTools.Core/Core/Services/Websites/Bangumi/BangumiSearch.cs) 提取一次关键词，过滤不适用的条目类型，再与 Steam 共用[按编号去重、评分和记录候选的逻辑](../../NineKgTools.Core/Core/Services/Websites/Search/RelevanceScorer.cs)。
2. 搜索列表中的书籍可能是漫画或小说。图片和文本都保留书籍候选。详情中标签、元标签或平台标明“漫画”时归为漫画，其他书籍归为小说。推测分类已知且与详情不符时继续检查下一项，只为匹配项加载人物。未指定来源分类时接受四类中的任意一种。
3. [人物关系](../../NineKgTools.Core/Core/Services/Websites/Bangumi/BangumiCredits.cs) 取自作品名单。人物详情提供姓名、头像和简介。每次识别按人物编号复用详情，按编号与职责去重，角色名单中的配音署名可以单独保留。未知职责跳过。
4. [字段读取](../../NineKgTools.Core/Core/Services/Websites/Bangumi/BangumiFields.cs) 支持标量、数组和带 `v` 的对象。同名字段按返回顺序合并。未解析的数量保留在 `Infos` 中，集数可回退到 `total_episodes` 或 `eps`，册数可回退到 `volumes`。

| 条目 | 预览类型 | 专有资料 |
|---|---|---|
| 动画 | `VideoMedia` | 集数、企画、制作方、导演、编剧、配音、美术、音乐 |
| 游戏 | `GameMedia` | 子分类、平台、开发方、作者、剧本、配音、原画、音乐 |
| 漫画 | `PictureMedia` | 页数、出版社、作者、插画 |
| 小说 | `TextMedia` | 册数、字数、出版社、作者、插画 |

条目详情返回 HTTP 404 或类型为音乐、三次元时按未匹配处理。响应损坏、缺少必需字段、条目或人物编号不符时报告异常，不写缓存。搜索和直查共用经核对的条目编号，`0022905` 与 `22905` 命中同一份资料。验证步骤见[第三批分支验证](../development/refactoring-verification.md#阶段-e1-第三批分支验证)。

### DLsite 作品识别

[DLsiteService](../../NineKgTools.Core/Core/Services/Websites/DLsite/DLsiteService.cs) 处理三种入口。

1. 指定 ID 时先做完整校验。文件名包含合法编号时也可以直查。`RJ`、`BJ`、`VJ` 后接 6 到 8 位数字，前缀统一为大写，数字保留前导零。三种前缀分别使用 `maniax`、`books` 和 `pro` 分区。
2. 没有编号时，[DLsiteSearch](../../NineKgTools.Core/Core/Services/Websites/DLsite/DLsiteSearch.cs) 提取一次关键词，最多尝试五个不同查询。按分区查询时，空列表不会阻止后续分区。过滤明显不匹配的分类，按作品编号去重、评分并检查详情。列表未标明分类时也会检查详情。按标题识别时，详情分类不符会继续检查下一候选。
3. [页面解析器](../../NineKgTools.Core/Core/Services/Websites/DLsite/DLsiteWorkPage.cs) 要求 `og:url` 或 `canonical` 至少有一项可核对的本站作品链接。两者同时存在时都须匹配请求编号。页面缺少链接、标题或类型信息，或者编号不符时，记录站点异常，不写缓存。作品页返回 404 或类型暂不支持时按未匹配处理。

[分类与人物映射](../../NineKgTools.Core/Core/Services/Websites/DLsite/DLsiteWorkPage.Details.cs) 读取 `work_outline` 与 `work_maker`，兼容“作品形式”和“作品类型”、“发售日”和“贩卖日”。同一职责下的重复署名只保留一次。

| 类型 | 专有资料 |
|---|---|
| 音频 | 作者、声优、编剧、插画、音乐 |
| 游戏 | 支持的平台、作者、声优、编剧、插画、音乐 |
| 视频 | 集数、制作方、导演、演员与配音、编剧、插画、音乐 |
| 图片 | 页数、作者、演员、插画 |

[预览转换](../../NineKgTools.Core/Core/Services/Websites/WorkPreview.cs) 优先保留站点集数和页数。站点通过 `EstimateCountFromSource` 允许估算且数量为零时，转换器按本次来源计算。更换目录后即使命中缓存也会重新估算。待确认记录仍保存媒体预览。启用 `use_selenium_for_rating` 时，[请求客户端](../../NineKgTools.Core/Core/Services/Websites/DLsite/DLsiteClient.cs) 才会为已核对的作品额外打开浏览器读取评分，普通评分错误不影响其余资料。

调用方需要独立资料时使用 `DLsiteService.GetWorkAsync`，需要本地预览时使用 `FilesService.IdentifyForPreviewAsync`。参见[离线验收](../development/refactoring-verification.md#接口清理分支验证)。

## 识别策略

### IdentificationOptions

[IdentificationOptions](../../NineKgTools.Core/Core/Models/Identification/IdentificationOptions.cs) 包含首选站点、站点 ID、是否自动入库、是否跳过缓存和优先级覆盖等参数。

### IdentificationStrategy 枚举

| 策略 | 行为 |
|---|---|
| `Auto` | 指定站点后只查询该站。留空时按覆盖列表或分类优先级查找。 |
| `Manual` | 仅按指定站点和对应 ID 直查，不做名称搜索。自定义标题只写入本次预览。 |
| `Hybrid` | 先查指定站点，未命中时再按覆盖列表或分类优先级回退。 |
| `CacheOnly` | 仅使用已有记录和有效缓存。没有键、未命中或同时跳过缓存时不联网。入库时也限制下载和向量写入。 |
| `ForceRefresh` | 绕过已有记录和匹配缓存，重新生成预览。指定站点后也只查该站。 |
| `Quick` | 顺序与自动模式相同。`CreateQuick()` 的单站超时为 10 秒，界面和 YAML 使用各自设置的秒数。 |

未指定站点也未覆盖顺序时，先读本分类，再按未知、音频、视频、游戏、文本、图片补充配置中的其他站点。跳过禁用站点，自动选择时还会过滤不支持该分类的站点。显式指定可覆盖推测的分类。按名称去重，每站最多直查一次、按来源查一次，首个匹配即结束。

同一站点的直查与搜索共用超时。超时后忽略迟到结果，不写入缓存，若策略允许则继续下一站。调用方取消会停止整个请求。取消依赖站点主动响应令牌，阻塞的第三方代码可能晚于设定时间返回。

## 流程图

### 完整识别流程

```mermaid
sequenceDiagram
    participant Task as 单项任务
    participant FS as FilesService
    participant WS as WebsiteService
    participant DB as 媒体库
    participant UI as Web 或桌面端
    Task->>FS: IdentifyAsync
    FS->>DB: 读取来源和版本
    opt 需要识别
        FS->>WS: IdentifyAsync
        WS-->>FS: 匹配、未匹配、未命中或不可用
    end
    FS-->>Task: IdentificationOutcome
    alt 新匹配且需要确认
        Task->>FS: SavePendingAsync
        FS->>DB: 保存候选并更新来源
        UI->>DB: 通过待入库服务加载带版本的草稿
        UI->>FS: CommitAsync
        FS->>DB: 核对版本、写入媒体、清除候选
        FS-->>UI: 正式媒体 ID 或冲突
    else 新匹配且允许自动入库
        Task->>FS: CommitAsync
        FS->>DB: 校验并写入
    else 其他结果
        Task->>Task: 保留已有记录、登记未匹配来源或报告原因
    end
```

### 批量识别流程

```mermaid
sequenceDiagram
    participant User as 用户
    participant UI as SourcesPage
    participant FS as FilesService
    participant TS as UnifiedTaskService
    participant Parent as BatchTask
    participant Child as SingleTask
    participant WS as WebsiteService

    User->>UI: 添加监控文件夹
    UI->>FS: IdentifyBatchMedia(folder)
    FS->>Parent: new BatchSourceIdentificationTask(...)
    FS->>TS: SubmitParentTaskAsync(parentTask)

    TS->>Parent: CreateChildTasksAsync()
    Parent->>Parent: GetFilesToIdentifyAsync()
    Parent-->>TS: List<SingleSourceIdentificationTask>

    par 并发执行子任务
        TS->>Child: ExecuteAsync(reporter, ct)
        Child->>FS: IdentifyAsync(...)
        FS->>WS: IdentifyAsync(...)
    and
        TS->>Child: ExecuteAsync(reporter, ct)
        Child->>FS: IdentifyAsync(...)
        FS->>WS: IdentifyAsync(...)
    and
        TS->>Child: ExecuteAsync(reporter, ct)
        Child->>FS: IdentifyAsync(...)
        FS->>WS: IdentifyAsync(...)
    end

    TS->>Parent: OnChildTaskCompletedAsync(childTaskId, result)
    TS->>Parent: OnAllChildTasksCompletedAsync(results)
    Parent->>FS: StartMonitorFolder(folder)
```

### 网站识别流程

```mermaid
graph TD
    A[收到来源] --> B{仅缓存模式}
    B -->|是| C{缓存命中}
    C -->|是| D[Matched]
    C -->|否| E[CacheMiss]
    B -->|否| M{选项和 ID 有效}
    M -->|否| K[Unavailable]
    M -->|是| F{手动模式}
    F -->|是| G[仅按所选站点与 ID 直查]
    F -->|否| H[在策略允许的站点中依次尝试缓存、直查和搜索]
    H --> I{匹配成功}
    G --> I
    I -->|是| D
    I -->|否| J{有上报的异常或参数错误}
    J -->|是| K
    J -->|否| L[NoMatch]
```

## 取消机制

### CancellationToken 传递链

任务或界面 → `FilesService.IdentifyAsync` → `WebsiteService.IdentifyAsync` → 链接调用方取消与单站超时 → `IWebsite.GetWorkAsync`。单项任务将同一取消令牌传入暂存和入库服务。

### 取消检查点

站点选择前、请求返回后以及开始写入前检查取消。事务提交前再次核对取消令牌。

### 取消任务

```csharp
// 取消单个任务
bool success = taskService.CancelTask(taskId);

// 取消任务树（父任务及所有子任务）
int canceledCount = taskService.CancelTaskTree(parentTaskId);
```

## 总结

| 入口 | 方法 | 特点 | 返回值 |
|------|------|------|--------|
| 尝试识别 | `HandleIdentifyMedia` | 等待识别并预览 | IdentificationPreview |
| 加入队列 | `HandleAddToIdentificationQueue` | 异步提交，立即返回 | TaskId |
| 批量识别 | `_addSourceFolder` | 创建父任务，并发执行 | TaskId |

| 接口类型 | 方法 | 调用者 | 说明 |
|----------|------|--------|------|
| 对外 | `IdentifyBatchMedia` | 前端 | 批量识别，返回TaskId |
| 对外 | `IdentifySingleMedia` | 前端 | 单个识别，返回TaskId |
| 交互 | `IdentifyForPreviewAsync` | 两端识别选项 | 返回已有媒体、草稿或失败原因 |
| 手动 | `BeginManualAddAsync` | 两端手动添加 | 固定来源版本或打开已有记录 |
| 识别 | `IdentifyAsync` | 单项任务 | 返回 `IdentificationOutcome` |
| 写入 | `SavePendingAsync`、`CommitAsync` | 后台与双端 | 返回来源 ID 或正式媒体 ID |
