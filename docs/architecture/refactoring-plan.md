# NineKgTools 重构计划

**状态**　`refactor/media-library-safety` 已完成 A0–A3 的首批修复、D1–D3 的调度改动、B1–B3 的数据库与作用域调整、C1 音频流程、C2 来源核对与批量操作，以及 C3 的交互入口迁移、字段合并、五类媒体转换、保存后恢复和扫描与监控并发保护。E1 已统一站点注册、ID 校验、识别策略和两端通用选项，站点查询、预览和任务调度均已移除旧接口。E2 已完成搜索故障降级、取消、分页、跨进程缓存校验、媒体与标签向量修复和回收，以及图片归属、恢复与安全回收。原始调研基于 `work` 分支 `678bb89`，风险和工时以该基线为准。实际覆盖范围见[搜索与向量验证](../development/refactoring-verification.md#阶段-e2-搜索与向量恢复)、[图片验证](../development/refactoring-verification.md#阶段-e2-图片归属与回收)和[跨进程验证](../development/refactoring-verification.md#阶段-e2-跨进程缓存与孤立向量)。

**接口演进原则**　允许破坏性重构。每批按当前业务需要设计一个明确的入口，同批迁移 Core、Web、桌面端、工具与测试，删除替代前的接口、重载、适配器和重复状态。外部扩展在升级时按变更说明迁移。测试直接验证新契约与用户可观察的结果。回退使用已验证的提交或发布包。

**数据边界**　接口可以删除。已有 SQLite 媒体库、待入库记录、本地文件和用户配置要有明确的读取或迁移路径。变更存储格式时，提供迁移、备份和恢复验证。

**E3 进度**　已完成共用配置入口、容器与便携包的首次启动和升级调整、后台队列注册、Web 与桌面端运行时拆分、[图片编解码库替换与桌面背景迁移](../development/refactoring-verification.md#阶段-e3-图片解码与桌面背景)。Linux Web 发布版、临时镜像和两种 Windows 打包脚本的结果见[部署验证](../development/refactoring-verification.md#阶段-e3-配置与部署)。正式 Dockerfile、Windows MSI、两种 Mac PKG 的升级与恢复结果见[预发布验收](../development/refactoring-verification.md#预发布验收与恢复演练)。

**发布前**　已复测 [Linux 文件事件溢出、跨文件系统切换及保存期间退出](../development/refactoring-verification.md#阶段-e3-监控恢复与桌面退出)。本轮通过 SMB 共享卸载与重挂、跨平台测试及安装回退。第 8 节仍需在授权的脱敏库和目标存储上核实实际故障与恢复。

[实施顺序](#1-先做什么) · [接口取舍](#2-范围与架构决定) · [数据保护](#3-a-第一版先保护数据) · [数据库](#4-b-数据库作用域与依赖升级) · [识别与保存](#5-c-让识别确认和保存有明确的契约) · [批量任务](#6-d-让批量任务在任意有效并发配置下结束) · [扩展与部署](#7-e-降低下一次功能变更的成本) · [上线与回滚](#8-上线观测和回滚)

## 1. 先做什么

保留共享 Core、两个独立宿主和 Tests。先让一次识别、一次保存、一个批次各自有清晰的完成条件，再缩小接口。**首个可发布版本只处理数据保护和缓存隔离，不改表、不搬目录。** 如果维护时间有限，可以在这个版本停下，后续重构仍可独立推进。

优先级依据是已复现的用户损失、故障影响范围和改动可逆性。

| 风险 | 在基线版本观察到的情况 | 第一处改动 |
|---|---|---|
| 数据丢失 | 离线目录触发清理后，3 条媒体、2 条收藏关联和 1 条待入库记录消失。磁盘文件仍在 | A1，暂停自动物理删除库记录 |
| 数据丢失 | 同标题新文件写入失败后，旧媒体和收藏仍被删除。同一路径换标题重新入库也会更换 ID、丢收藏 | A2，写入前检查冲突，保护原记录 |
| 识别串用 | 相同网站和作品 ID 下，B 收到 A 的路径和未保存标题 | A3，让每次预览拥有独立数据 |
| 批量任务停滞或误报 | 单个识别线程被父任务占用。允许重试时，子任务仍在重试，父任务曾显示成功 | D1、D2，可与 B、C 并行 |
| 两端行为不同 | 丢弃待入库结果时，Web 保留来源，桌面端还会删除来源 | C2，按用户指南统一语义 |
| 数据库生命周期与升级 | 三个桌面单例直接持有短生命周期服务。新库和迁移库的收藏时间列默认值不同 | B1–B3，分别处理上下文与迁移 |

### 里程碑与成本

按一位熟悉项目的开发者全职实施估算，含编写测试、修改和自验。区间用于安排优先级，尚无历史工时数据支撑交付日期。每一行可拆分发布。编号表示工作项，括号内的验收编号对应[验收清单](../development/refactoring-verification.md)。

| 里程碑 | 交付物 | 依赖 | 估计人日 |
|---|---|---|---:|
| A　保护现有媒体库 | 可单独发布的修复，含 SQLite 回归测试 | 从 A0 开始 | 4–7 |
| B　理清数据库生命周期 | 迁移预检、EF Core 升级、按操作创建作用域 | A0。正式切换依赖 A 通过 | 6–10 |
| C　统一识别与入库 | 两端和后台共用预览、保存、待确认逻辑 | A。写入切换依赖 B | 8–13 |
| D　修正任务调度 | 单线程可执行，重试、取消和汇总一致 | A0 后即可着手，最后与 C 联测 | 6–10 |
| E　收窄接口并交付 | 站点接入、搜索失效、部署与维护文档 | 站点迁移依赖 C，交付验证覆盖 A–D | 5–8 |
| 合计 | 不含可选的同名并存、一对多来源、跨重启恢复 | A 完成后用真实工时重估 | **29–48** |

**建议先合入 A0 → A1 → A2 → A3，然后投入 D1 与 B1。** 单人维护时先消除批量任务卡住的条件，再做 B 的剩余工作。不同开发者可同时推进 B 与 D，避免两人同时改 `FilesService` 的入库分支。每个提交只承担一种行为改变，修复与等价重构分开审查。

### 第一轮提交建议

| 顺序 | 提交主题 | 审查时看什么 |
|---|---|---|
| A0 | `test: 建立隔离媒体库与站点夹具` | 空库和演示库可独立创建及重复启动，基线测试不接触用户目录 |
| A1 | `fix: 目录暂不可用时保留媒体与收藏` | V01 覆盖定时清理、监控回调和用户主动移除三条路径 |
| A2a | `fix: 同名冲突保留原记录并返回冲突` | V02 覆盖五种类型、跨类型冲突和已有来源。界面显示具体原因 |
| A2b | `fix: 写入失败时恢复原有媒体关系` | V03 在插入前后分别注入故障，旧 ID、收藏时间、关联和草稿均保留 |
| A3a | `fix: 隔离不同来源的识别缓存并限制联网` | V04、V05 直接检查对象引用、嵌套集合和模拟调用次数 |
| A3b | `fix: 普通重扫保持已入库状态` | V06 对两种自动入库配置分别重扫两次，之后核对数据库 |

若 A2a 尚未具备安全更新能力，先保留已有记录并提示冲突，避免在 A2b 完成前允许覆盖。A1 可先行发布。A0 的迁移样本与 D 的任务夹具分别维护，避免旧阶段的业务假设成为新实现的验收条件。

## 2. 范围与架构决定

目前 [Web](../../NineKgTools.Web/Program.cs) 与 [Desktop](../../NineKgTools.Desktop/Program.cs) 都调用 [AppBootstrap](../../NineKgTools.Core/Core/Hosting/AppBootstrap.cs)，默认各自管理数据目录。维护两套界面有实际需要，共享数据库进程、远程 API 和微服务均不在本轮范围内。识别与入库逻辑集中在 `NineKgTools.Core/Core`，两个宿主直接使用同一份契约。

```text
Web 页面 / Avalonia ViewModel / 单项后台任务
            │  请求、操作意图、取消令牌
            ▼
      识别用例 ── 查询已有来源 ── 站点选择、缓存、匹配
            │  已有条目 / 新候选 / 未命中 / 暂不可用
            ▼
      界面确认或后台入库策略
            │  独立草稿、预期版本、目标来源
            ▼
      入库用例 ── 一个操作作用域、一个 SQLite 事务
            │  提交后返回稳定的 MediaId
            └── 安排图片和向量同步，下一次搜索核对提交版本

批量任务只负责拆分与汇总。站点、页面和进度报告器都不决定任务最终状态。
```

| 保留或调整 | 决定与理由 |
|---|---|
| 保留 [IFileExplorerService](../../NineKgTools.Web/HostFiles/IFileExplorerService.cs)、[`ISpecification<T>`](../../NineKgTools.Core/Core/Services/Media/QueryParameters/ISpecification.cs) | 一个隔离真实的平台差异，一个支持查询组合。保留收藏时间排序和现有筛选。 |
| 保留并简化 [IWebsite](../../NineKgTools.Core/Core/Services/Websites/IWebsite.cs) | 保留异步自动匹配、按站点 ID 查询、只读分类信息、取消和诊断。站点返回资料，内部可以使用自己的排序算法。 |
| 将 HTML 解析收回 [DLsite](../../NineKgTools.Core/Core/Services/Websites/DLsite/DLsiteWorkPage.cs) | 已移除只有 DLsite 使用的 `ScraperInterfaces` 及按媒体类型分派的扩展方法。页面读取与四类专有资料分文件实现。出现第二个真实复用方后再提取共享解析器。 |
| 任务按执行能力分开 | [IExecutableTask](../../NineKgTools.Core/Core/Services/Tasks/Interfaces/ITask.cs) 执行单项工作，[IParentTask](../../NineKgTools.Core/Core/Services/Tasks/Interfaces/IParentTask.cs) 枚举子任务和接收最终结果。删除了要求两者互相实现的 `IIdentificationTask`。 |
| 拆分 [IProgressReporter](../../NineKgTools.Core/Core/Services/Tasks/Interfaces/IProgressReporter.cs) 的权限 | 底层只报告阶段、数量和诊断。任务执行器持有写最终状态的权限，交互对话框独立处理关闭和取消。 |
| 直接使用 EF Core 和现有依赖注入 | 同一个事务里的多个服务共享一个上下文。保留现有查询规范，暂不引入通用仓储、MediatR、CQRS 或新的项目层级。 |

**评审标准**　新增站点时应能复用任务、确认和保存流程。新增入库规则时只改 Core 和测试。修改 UI 样式不应影响识别行为。除确有平台差异、外部依赖或替代实现的地方外，优先使用职责单一的具体类。

## 3. A 第一版先保护数据

### A0　把复现步骤固化为回归测试

在 [NineKgTools.Tests](../../NineKgTools.Tests/NineKgTools.Tests.csproj) 增加独立的临时目录、文件型 SQLite、模拟站点、可控时间和后台队列测试夹具。先固定当前正常行为，再把复现失败的测试与对应修复放在同一个 PR。保留真实迁移、约束和级联行为。禁用真实外站、AI、用户目录监视及无关定时任务。

[CI](../../.github/workflows/ci.yml) 增加 Linux Avalonia Release 构建和集成测试。现有 Tests 只引用 Core，桌面容器和 ViewModel 构造检查可放在独立的小型宿主测试项目中，避免生产项目相互引用。以同一 SDK、同一构建参数记录警告，新增代码不得引入新的可空引用警告。暂不把所有历史警告设为错误。

### A1　把磁盘缺失和用户删除分开

- 修改 [MediaCleanupTask](../../NineKgTools.Core/Core/Services/Tasks/ScheduledTasks/MediaCleanupTask.cs)、[MonitorService](../../NineKgTools.Core/Core/Services/Files/MonitorService.cs) 和 [FolderMonitor](../../NineKgTools.Core/Core/Services/Files/FolderMonitor.cs)。自动清理与监控回调共用缺失判断。首版只报告候选，不删除媒体、来源、收藏、图片或向量。用户明确执行的移除仍可用。
- 根目录不存在、无权枚举、挂载异常、目录意外为空或来源不属于当前监控根时，分别记录原因。单项缺失先复查，恢复后从候选中消失。缺失状态独立于入库状态，不借用 `Identified` 标记离线。
- 合并重复创建和删除事件。重命名、监控缓冲溢出时重新核对受影响范围，保留 [FileStabilityChecker](../../NineKgTools.Core/Core/Services/Files/FileStabilityChecker.cs)。区分启动扫描前已独立提交监控和手动批次结束后才开始监控两条路径。对后者补一次增量检查。对外分别报告检查数、疑似缺失数和真正删除数。
- 明确扫描深度。`IdentifyBatchMedia` 当前接收 `maxDepth` 却固定传 0，监控也只看第一层。先保持首层行为，对已有调用中的非默认值记录诊断。统一扫描与监控语义后再开放递归。

### A2　防止同名覆盖和失败后丢记录

基线中的 [MediaService](../../NineKgTools.Core/Core/Services/Media/MediaService.cs) 存在按来源先删再插、切换顶层分类先删再插两条路径。[AudioMediaService](../../NineKgTools.Core/Core/Services/Media/Audio/AudioMediaService.cs) 等五类服务还有按标题删除的路径。要同时检查手工添加、重新识别、详情编辑和后台保存。

1. 将来源路径、远端作品标识和本地媒体主键分开。先按来源查本地 ID，再查标题冲突。`FullPath` 沿用当前完整路径规则，避免全局小写或批量重写旧路径。标题仅用于展示、搜索及现有唯一索引的冲突检测。
2. 不同来源撞标题时保留旧条目，返回可展示的冲突结果。后台保留待处理材料并提示人工处理，禁止自动覆盖或反复重试。数据库唯一约束仍负责处理并发竞争，捕获约束冲突后在新作用域核对实际记录。
3. 同来源同类型按原主键更新。先保护原 ID、收藏时间、来源和用户编辑。不能安全转换类型时，先拒绝破坏性转换并明确告知用户。后续再实现可验证的类型迁移。
4. 将主库写入和待入库清理放入同一事务。逐一核对下层 `SaveChangesAsync` 是否共用同一上下文。首版可用显式事务包住现有多次保存，外部网络请求、删除文件及向量写入移出事务。事务完成前避免修改不可恢复的外部资源。

### A3　隔离缓存，修正普通重扫

[IdentificationCacheService](../../NineKgTools.Core/Core/Services/Cache/IdentificationCacheService.cs) 保存站点资料快照。读写两端均不能泄漏可变引用。保留五类专有字段，不使用会丢失派生信息的基类浅复制。若快照映射尚未覆盖某类型，暂时绕过该类型的共享缓存。已有媒体普通重扫时只允许按需修复本地派生资源，不重复入库、不创建待确认记录。`CacheOnly` 在自动搜索、按 ID 请求、图片补全和 AI 调用之前统一检查，缺少键也必须零外部调用。

**发布条件**　通过 V01–V06，两个宿主均能打开旧库。任一删除或误写回归立即停止发布。回退时保持自动清理关闭、监控删除回调停用，必要时暂时暂停后台写入，保留用户主动读取与导出能力。不要重新启用已知会覆盖旧记录的写入路径。

## 4. B 数据库、作用域与依赖升级

### B1　统一建库和迁移入口

**分支进展**　`c6dd65a` 和 `0003107` 已实现下表各项。[结构预检](../../NineKgTools.Core/Core/DbContexts/MediaDatabaseSchema.cs) 从迁移链构造参照库，[迁移器](../../NineKgTools.Core/Core/DbContexts/MediaDbContextMigrator.cs) 在一次事务中补登历史、升级、复核。保留现有两条迁移和 EF Core 9.0.7。没有新增迁移或重建原有业务表。

[AppBootstrap](../../NineKgTools.Core/Core/Hosting/AppBootstrap.cs) 在媒体库未就绪时终止启动。已有库需要升级但 `NINEKG_DB_AUTO_MIGRATE=false` 时，迁移器将抛出异常，原先的 `Skipped` 返回值已移除。该开关仍允许新建空库和补登已符合当前版本的旧库历史。详见[升级指南](../user-guide/15-upgrade.md)和[分支验证记录](../development/refactoring-verification.md#阶段-b1-分支验证)。

| 输入 | 处理方式 | 验收 |
|---|---|---|
| 路径不存在、可创建，或已确认空库 | 用现有迁移链创建新库。保留旧的首次初始化约定，明确提示自动迁移开关的适用范围 | 与全量迁移库比较列、默认值、唯一索引、外键和迁移 ID |
| 有业务表，无历史表 | 只读比对已知版本结构。匹配首版时登记首个迁移，再按顺序执行。已有收藏时间列的已知版本单独识别 | 旧收藏时间不被覆盖，启动两次不重复执行 |
| 已有历史且版本受支持 | 只执行缺少的迁移。已登记完整的新库允许已知的列默认值差异，单独评估是否值得重建表 | 迁移前后核对关系和内容，不能只比较行数 |
| 自动迁移关闭且存在必要的待执行迁移 | 预检后停止业务初始化，输出版本、备份和升级提示。保持开关含义，记录这项启动行为变化 | 监控、定时任务、业务写入均未启动 |
| 无法访问、结构不匹配、版本高于程序、迁移失败 | 终止启动，保留现场。禁止对未知库登记基线或重建 | 出错前后比较历史表、业务行和文件清单 |

固定已有两个迁移，后续只追加。预检联合检查表、列、主键、外键和关键索引，不能仅根据文件存在或 `CanConnectAsync` 的返回值推断库版本。迁移前先排除其他写入者，执行后核对 `integrity_check` 和 `foreign_key_check`。恢复遵循[升级指南](../user-guide/15-upgrade.md)，禁止用重置数据库代替恢复。

### B2　把 EF Core 升级作为独立交付

**分支进展**　`341dc8b` 修复同值分页，`4e0b966` 升级到 EF Core 10.0.16 并保留 SQLite 的单个集合参数，`e48f7e0` 明确媒体主键的自增策略，`d5d821b` 加入设计期和跨时区 CI 检查。已验证模型快照和两条原有迁移，数据库无需新增迁移。详见[升级验证](../development/refactoring-verification.md#阶段-b2-分支验证)。

**依赖安全**　`e531c09` 处理了 Semantic Kernel Core 和 Newtonsoft.Json 的已知公告。`839b455` 已移除 ImageSharp，六个项目的直接与传递依赖通过本轮 NuGet 审计。CI 还原时对中危及以上公告报错。详见[图片验证记录](../development/refactoring-verification.md#阶段-e3-图片解码与桌面背景)。

调研时项目为 .NET 10、C# 13，EF Core 为 9.0.7。微软公布的 EF Core 9 支持截止日为 2026-11-10，EF Core 10 为 2028-11-10。建议选择实施时受支持的 10.0 补丁版本。统一 Core、Sqlite、Design、Tests 的 InMemory 和开发工具版本，检查 Semantic Kernel、SqliteVec 及本机 SQLite 传递依赖。其余包先冻结。

审查模型快照差异，验证迁移设计工厂、已有迁移和发布包。在不同时区验证带偏移时间、已有本地收藏时间、UTC 待入库过期时间。对大列表的 `Contains` 筛选、分页排序和多表查询比较生成 SQL 与结果。若出现意外结构差异，单独定位，不把自动生成的迁移夹在依赖升级里。本步骤不同时升级 UI 框架或语言版本。

### B3　按一次读写操作划分作用域

**分支已实施**　[ScopedOperation](../../NineKgTools.Core/Core/Services/ScopedOperation.cs) 只持有 `IServiceScopeFactory`。每次执行创建作用域，等待回调完成后释放，异常和取消也走同一路径。[两个宿主](../../NineKgTools.Core/Core/Hosting/AppBootstrap.cs) 都启用依赖注入检查。上下文工厂可共享，直接注入的上下文仍在本次操作内共享。没有新增迁移。

- [桌面端](../../NineKgTools.Desktop/Program.cs)按操作解析图片、拖放、识别、搜索和手动入库服务。候选识别与确认写入分开，等用户决定时没有数据库连接需要保留。[导航历史](../../NineKgTools.Desktop/Services/NavigationService.cs)保留脱离跟踪的页面，返回时恢复订阅和定时器。[独立窗口](../../NineKgTools.Desktop/Services/WindowManager.cs)关闭后解除订阅。
- Web 组件和桌面详情都通过[编辑草稿](../../NineKgTools.Core/Core/Services/Media/MediaService.Editing.cs)读写。保存时在事务内重查原始值和关联 ID，旧草稿遇到冲突时保留输入。独立修改的打开时间、入口路径和双向关联不会被详情保存覆盖。没有修改收藏时沿用库内最新选择。
- [来源服务](../../NineKgTools.Core/Core/Services/Source/SourceService.cs)取消全量静态缓存。预设类别和默认收藏每次返回独立对象。待入库丢弃、未识别来源删除会重新核对当前状态。B3 当时保留两端原有交互，C1 已统一丢弃行为。
- 正常运行关闭 EF 敏感值记录。调试方式和测试命令见[开发说明](../development/README.md#数据库作用域与编辑草稿)。[验证记录](../development/refactoring-verification.md#阶段-b3-分支验证)区分了自动测试、临时宿主演练和仍需补测的平台。

**发布条件**　通过 V07–V09、V15。升级前留存工作版本和数据快照。包升级无数据结构变化时可撤回依赖提交。数据已更改时按第 8 节恢复。回退 B3 时同步恢复两个宿主和共享服务的调用签名。

## 5. C 让识别、确认和保存有明确的契约

### C1　用一个真实流程打通新接口

**已实现**　后台识别音频 → 暂存 → Web 或桌面端确认 → 查看收藏。两个宿主都已迁移待入库的预览、直接批准和丢弃操作。音频走通完整流程，另外四类已覆盖旧草稿读取和入库。详见[识别流程](media-identification-flow.md)和[回归测试](../../NineKgTools.Tests/IntegrationTests/Library/IdentificationWorkflowTests.cs)。

| 边界 | 实现与约束 |
|---|---|
| [FilesService.IdentifyAsync](../../NineKgTools.Core/Core/Services/Files/FilesService.cs) | 只读媒体库，返回 [IdentificationOutcome](../../NineKgTools.Core/Core/Services/Media/IdentificationOutcome.cs)。区分已入库、匹配、未匹配、缓存未命中和不可用。取消向上传播。 |
| [WorkMetadata](../../NineKgTools.Core/Core/Models/Identification/WorkMetadata.cs) | 所有站点直接返回不可变作品资料。[预览转换](../../NineKgTools.Core/Core/Services/Websites/WorkPreview.cs) 按当前来源生成独立预览，缓存不含本地路径、用户标题或收藏。Steam 缓存按地区和语言隔离。 |
| [MediaDraft](../../NineKgTools.Core/Core/Services/Media/MediaDraft.cs) | 每次识别或打开待入库列表时创建独立草稿。预览组件继续使用脱离跟踪的 `MediaBase`，写入使用独立保存的来源和联网策略。 |
| [SingleSourceIdentificationTask](../../NineKgTools.Core/Core/Services/Tasks/IdentificationTasks/SingleSourceIdentificationTask.cs) | 后台按结果决定登记来源、暂存或正式入库。手动模式需要确认。已入库来源的后台刷新不覆盖人工编辑。保存成功后才报告已入库或待确认。 |
| [PendingIdentificationService](../../NineKgTools.Core/Core/Services/Media/PendingIdentificationService.cs) | 事务中比较[来源及草稿版本](../../NineKgTools.Core/Core/Models/Media/Source/SourceRevision.cs)。批准、替换、丢弃、过期清理不能消费后来生成的草稿。损坏记录保留原文，C2 将其列入待核对。 |

交互识别调用 `IdentifyForPreviewAsync`，使用返回的 `MediaDraft` 进行 `SavePendingAsync` 或 `CommitAsync`。待入库页面用 `LoadDraftAsync` 或 `GetDraftsAsync` 取得版本化草稿。手动添加在打开表单时固定来源版本。

### C2　固定状态转换，统一两端

**已实现**　在 Core 中集中判断 [MediaSource](../../NineKgTools.Core/Core/Models/Media/Source/MediaSource.cs)、正式媒体和 [PendingIdentification](../../NineKgTools.Core/Core/Models/Media/Source/PendingIdentification.cs) 的关系。第一轮保留两个布尔列。下表的顺序为 `Identified / InDatabase`，只约束参与识别的来源，无来源的手工媒体不应被批量改写。

| 当前状态或事件 | 写入后的状态 | 用户可见结果 |
|---|---|---|
| 新文件确实未匹配 | `false / false`，无正式关联、无待入库 | 待识别 |
| 后台新匹配，自动入库关闭 | `true / false`，同一来源恰有一份待入库 | 待确认，重复运行不增加行 |
| 后台新匹配且自动入库，或用户确认保存 | `true / true`，关联正式媒体，无待入库 | 已入库，返回稳定 ID |
| 普通重扫已入库来源 | 原有正式记录不变，不受自动入库开关影响 | 显示已存在 |
| 已入库来源强制刷新 | 先生成独立预览。确认时按原 ID 更新，取消或失败保留原值 | 保留收藏时间、用户字段及已有关系 |
| 待入库重新识别 | 仅新结果成功且用户或策略允许替换时覆盖旧草稿 | 失败或取消仍可打开旧草稿 |
| 丢弃或正常过期 | 删除待入库记录，保留来源并设 `false / false` | 回到待识别。移除来源另设明确操作 |
| 缓存未命中、网络异常或用户取消 | 不覆盖现存记录，不清空待入库 | 区分未命中、可重试错误、取消。取消令牌向上传播 |
| 存在正式关联和待入库并存等矛盾数据 | 暂停该条自动更改，输出待核对清单 | 保留正式记录和原始 JSON，确认后才修复 |

[状态分类](../../NineKgTools.Core/Core/Models/Media/Source/SourceState.cs)和[待处理查询](../../NineKgTools.Core/Core/Services/Media/PendingInbox.cs)已用于两个宿主。首页和列表共用统计口径。两端均提供待核对清单，仅展示编号、路径和原因，不自动修复。`pending_retention_days=0` 继续表示永久保留。

[批量服务](../../NineKgTools.Core/Core/Services/Media/PendingBatchService.cs)已接入 [Web](../../NineKgTools.Web/Pages/Sources/UnknownPage.razor.cs) 和[桌面端](../../NineKgTools.Desktop/ViewModels/Pages/PendingMediaViewModel.cs)。入队、移除、批准和丢弃逐项处理，失败不回滚其他来源，汇总可展开核对。待识别列表的入队操作遵循自动入库设置，并在工作线程开始处理前再次核对来源。详见[用户指南](../user-guide/04-pending.md)。

### C3　写入规则和冲突处理

**第一批已实施**　[Web 识别对话框服务](../../NineKgTools.Web/Components/Medias/IdentificationDialogService.cs)和[桌面交互服务](../../NineKgTools.Desktop/Services/IdentificationFlowService.cs)都使用 `IdentifyForPreviewAsync`。普通命中只读，确认时提交原草稿。[手动添加](../../NineKgTools.Core/Core/Services/Media/ManualAddTarget.cs)在打开表单时固定来源，支持五种类型。已删除直接接收媒体实体的旧写入方法。

[字段合并规则](../../NineKgTools.Core/Core/Models/Media/RefreshFields.cs)同时用于提示和保存。除明确确认的标题外，只有打开预览时为空、保存时仍为空且站点有内容的字段才会写入。附图已有其他归属时另建图片行。来源分类和入口以事务中读取的记录为准。详见[识别流程](media-identification-flow.md#交互确认与字段合并)。

**第二批已实施**　[转换预览](../../NineKgTools.Core/Core/Services/Media/MediaConversion.cs)和[事务内转换](../../NineKgTools.Core/Core/Services/Media/MediaService.Conversion.cs)已接入两端详情页。普通编辑仅更换同类型下的分类，重新识别仍拒绝跨类型覆盖。见[用户操作指南](../user-guide/03-media-library.md#如何转换媒体类型)。

**第三批已实施**　[保存后的恢复](media-identification-flow.md#保存后的恢复)按媒体编号处理图片与向量，正常重扫无需重新入库。Web 发布版和 Avalonia Headless 的详情转换均在写事务中断后重新打开，旧数据完整，可再次提交。详见[中断演练](../development/refactoring-verification.md#阶段-c3-第三批分支验证)。

**第四批已实施**　同一宿主内的扫描和监控按路径串行识别，重扫保留待确认版本。停止监控会等待当前回调结束。五类媒体已分别验证模拟站点匹配、双端待入库确认和手动创建、编辑后重开。另在事务提交前关闭桌面详情窗口、在写入期间向 Web 发送停机信号。测试方法和限制见[第四批验收](../development/refactoring-verification.md#阶段-c3-第四批分支验证)。

1. **字段归属。** 来源路径、入口文件、收藏及收藏时间、用户关联和人工修改默认保留。站点信息只填空白或覆盖本次明确选择的字段。没有历史字段来源时不得猜测哪些字段由用户编辑。无法安全合并时展示差异，后台不静默覆盖。
2. **并发。** 用规范化来源与现有唯一索引保护首次写入。保存前在事务内比较数据库值与读取快照。发生并发写冲突时重新读库，已完成同一请求返回相同 ID，不同编辑则提示刷新。待入库批准、丢弃、超期清理须比较待入库 ID 及修改标记，旧请求不能消耗新草稿。若需要跨进程的显式版本列，另提迁移。
3. **事务。** 一个来源一次提交，覆盖媒体、子类型、作者关系、来源标志和待入库清理。耗时下载在事务外完成。提交后更新图片引用与 `media_{id}` 向量。搜索读取时核对数据库提交版本。派生资源失败时单独重试或重建，不能让已经成功的主库写入再次执行。
4. **类型转换。** 将变更顶层分类作为单独的保存操作。先审查基表与子表映射，展示将失去的专有字段，明确确认后在单一事务内切换子类型数据并保留基表 ID。重新加载校验派生类型、创作者关系与收藏。验证失败则完整回滚，保留原类型。
5. **旧草稿。** [MediaBaseJsonSerializer](../../NineKgTools.Core/Core/Services/Media/MediaBaseJsonSerializer.cs) 使用独立副本，保留旧 `$type` 和 `MediaTypeName`。缺失分类时按子类型补齐“其他”分类，继续写旧格式。新格式先部署双读，再决定是否启用新写入。损坏或未知类型保留原文并允许诊断，禁止自动覆盖。
6. **入口迁移。** 后台单项 → Web 待处理、来源详情、任务历史重试和手动添加 → 桌面交互识别、待处理和手动添加 → 两端详情编辑与入口文件修改。先迁写入，再抽出读模型。保留现有路由、桌面命令、快捷操作、筛选和编辑后跳转行为。

**发布条件**　通过 V02–V06、V10、V11、V14。先用音频进行小范围验证，再逐类启用。发布包回退前验证待入库记录可读取。

#### 五类媒体转换调研

已核对 [EF 模型快照](../../NineKgTools.Core/Core/DbContexts/Migrations/MediaDbContextModelSnapshot.cs)及迁移后 SQLite 的外键。五个子表以 `Id` 引用 `Medias`，删除基表记录会级联影响来源、收藏、附图、标签、关联作品和子表。因此转换需要保持 `Medias.Id`，只更新 `CategoryId` 和对应子表。子表删除也会级联删除角色关联，必须先读取原关系。

| 子表 | 专有数据 | 可按同名职责匹配的关系 |
|---|---|---|
| `Audios` | 只有共享主键 | 作者、插画、音乐、编剧、配音 |
| `Games` | `Platforms` 为序列化的平台列表 | 作者、插画、音乐、编剧、配音 |
| `Videos` | `Episodes` 和制作社团 `VideoMaker` | 演员、导演、插画、音乐、编剧 |
| `Pictures` | `PageNum` | 演员、作者、插画 |
| `Texts` | `BookNum`、`WordCount`、单值 `AuthorId` | 作者、插画 |

转换前列出将移除的已填字段、各职责对应的姓名和制作社团。多作者转文本由用户选择一名作者。演员和配音分别处理，制作社团不计入创作者汇总。角色表的列顺序和命名并不统一，例如 `TextIllustrators.IllustratorsId` 与 `AudioIllustrator.IllustratorId`。除文本作者外，角色关系由 EF 导航写入。

[内存库演练](../development/refactoring-verification.md#阶段-c3-第一批分支验证)核对了 SQLite 约束。后续[集成测试](../development/refactoring-verification.md#阶段-c3-第二批分支验证)通过实际服务执行全部 20 个方向，回读派生类型、分类、角色和保留的关联，并验证再次编辑、过期预览、并发确认和写入失败后的回滚。

## 6. D 让批量任务在任意有效并发配置下结束

涉及 [UnifiedTaskService](../../NineKgTools.Core/Core/Services/Tasks/UnifiedTaskService.cs)、[TaskMetadataStore](../../NineKgTools.Core/Core/Services/Tasks/TaskMetadataStore.cs)、[TaskProgressService](../../NineKgTools.Core/Core/Services/Progress/TaskProgressService.cs) 和 [BatchSourceIdentificationTask](../../NineKgTools.Core/Core/Services/Tasks/IdentificationTasks/BatchSourceIdentificationTask.cs)。

**分支进展**　`ffbb25d` 和 `74645d6` 已实现两端共用的双队列配置、同一宿主内的识别并发限制、派发后释放线程、按最终结果汇总、取消传播和超时清理。队列继续使用内存，已移除两端未启用的 Hangfire.SQLite 依赖。当前调用方式见[任务管理系统](task-management-system.md)。下方保留原始实施步骤以便核对。

[批次调度](task-management-system.md#接口体系)已拆分单项执行与批次派发。每批只有一份计数和终态，进度与历史均由调度器发布。定时任务通过 `AddScheduledTask<T>` 注册，每次运行创建并释放异步作用域。参见[调度验收](../development/refactoring-verification.md#阶段-d-分支验证)和[接口清理验收](../development/refactoring-verification.md#接口清理分支验证)。

### D1　先分离调度，再改接口

- 只让真正执行单项识别的任务占用识别并发名额。Web 保留独立队列。基线桌面端使用单个混合线程池，需在同一宿主内给识别执行设置独立上限，或与 Web 共用同一套双队列配置。保留普通任务和文件监控的执行能力。
- 立即执行、首次入队和延迟重试统一选队。基线的重试经 `ScheduleRetryAsync` 转向通用 `ExecuteTaskAsync`，测试必须记录实际消费队列与峰值并发。区分稳定的业务 `TaskId`、每次调度的 `JobId` 与尝试次数，更新取消映射。
- 去掉父任务无条件调用 `CompleteAsync` 的路径。把单线程对照实验固化，短期修复只缓解队列阻塞。两个宿主都通过 D2 后才视为解决。

### D2　派发完成就释放线程

1. 批次建立时先登记预期子任务 ID 和总数，再派发。用“派发已结束”标记防止首个子任务抢先触发汇总。派发失败要记录失败项，不能永远等待没有成功入队的任务。
2. 父任务派发后返回并保留业务状态。移除占用线程的 `WaitForChildTasksCompletionAsync`。`ITask` 只提供公共描述与校验。批次仅实现 `IParentTask`，立即执行入口要求 `IExecutableTask`。空目录也走一次汇总，按原请求决定是否启动目录监控。枚举失败须与空目录区分。
3. 单次尝试的失败先交给重试策略。站点超时等暂时错误按已有上限与退避规则重试。无匹配、输入错误、仅缓存未命中、人工冲突和用户取消均不盲目重试。保留尝试诊断，最后一次才通知父任务。
4. 以 `(ParentTaskId, ChildTaskId)` 去重。只有派发结束且所有子任务均有最终结果时，才能原子地取得一次汇总权。独立维护活动批次状态，不从最多 1,000 条的展示历史中反推。异常退出、超时和元数据丢失都要有明确失败路径与释放策略。
5. 取消操作先阻止新增和重试，再取消排队及运行中的工作。向站点、等待和写库传递令牌。已经提交的记录保留并计入成功数。批次结束后迟到的回调不能改写状态，监控注册最多一次。
6. 沿用 `Succeeded / Failed / Cancelled`。全部成功或合法空批次才成功，有最终失败则失败，仅取消且没有失败则取消。汇总展示成功、失败和取消数量。进度、历史、诊断与通知都消费同一结果。Hangfire 作业返回只表示该次调度已处理。

### D3　明确重启边界

本轮保留双端内存队列。重启后重新扫描已配置目录，已入库来源与已有草稿须支持重复扫描。修订 [README](../../README.md) 中持久化与重启不丢任务的描述，审查两端未使用的 Hangfire.SQLite 引用。若将来需要恢复手工队列，另行设计可序列化的任务参数、幂等提交、活动批次持久化与停机迁移。仅替换队列存储无法恢复进程内的任务对象。

**发布条件**　通过 V12–V14。在停止接收新任务、等待已有写入结束后切换版本。回退时可临时关闭批量入口，保留单项与已提交数据。需要重新扫描的目录单独列出，禁止承诺恢复所有运行中的任务。

## 7. E 降低下一次功能变更的成本

### E1　新增站点只改必要文件

**第一批已完成**　[站点声明](../../NineKgTools.Core/Core/Services/Websites/WebsiteDefinition.cs)提供名称、分类、ID 示例、验证规则和开关。每个宿主从自己的依赖注入容器生成[站点目录](../../NineKgTools.Core/Core/Services/Websites/WebsiteCatalog.cs)。[Web](../../NineKgTools.Web/Pages/Websites/WebsitePage.razor)和[桌面](../../NineKgTools.Desktop/Views/Pages/WebsitesPage.axaml)据此显示卡片、可用分类和识别选项，凭证与品牌素材留在各自的专属控件中。[第四个模拟站点](../../NineKgTools.Desktop.Tests/ExampleWebsite.cs)只在测试中注册。

**第二批已完成**　[Steam](../../NineKgTools.Core/Core/Services/Websites/Steam/SteamService.cs)和第四个测试站点实现 [IWebsite](../../NineKgTools.Core/Core/Services/Websites/IWebsite.cs)。按文件名搜索和按 ID 直查共用一份不可变作品资料契约。Steam 详情必须和请求的 AppID 一致。搜索结果可以按 AppID 复用，缓存使用请求时的语言和地区。清空缓存后，之前发出的请求无法回填新版本。参见 [Steam 离线回归用例](../../NineKgTools.Tests/IntegrationTests/Library/SteamWebsiteTests.cs)。

**第三批已完成**　[Bangumi](../../NineKgTools.Core/Core/Services/Websites/Bangumi/BangumiService.cs) 将条目请求、字段读取和人物关系分别处理。按文件名识别书籍时先从详情区分漫画与小说，再加载匹配条目的人物。每位参与者只查一次详情，同一作品中的多项职责分别保存。Steam 和 Bangumi 共用候选评分、标签解析和数字 ID 校验。[离线测试](../../NineKgTools.Tests/IntegrationTests/Library/BangumiWebsiteTests.cs)覆盖四类作品的缓存复用、暂存、确认入库与重读。

**第四批已完成**　[DLsite](../../NineKgTools.Core/Core/Services/Websites/DLsite/DLsiteService.cs) 按编号直查、从文件名提取编号和标题搜索都先核对详情页身份。表格读取兼容两套中文字段名，支持音频、游戏、视频和图片。站点缺少集数或页数时，[预览转换](../../NineKgTools.Core/Core/Services/Websites/WorkPreview.cs)按当前来源估算，缓存不保存估算值。[离线测试](../../NineKgTools.Tests/IntegrationTests/Library/DLsiteWebsiteTests.cs)复用仓库已有的四份 HTML 页面，并补充了视频与搜索样本。

**接口清理已完成**　站点只提供 `Definition` 和 `GetWorkAsync`。直查和搜索共用 `WebsiteQuery`，站点声明负责 ID 规范化和地区语言选择。路由器校验站点名与作品 ID，拒绝直查结果串号。站点内部按正分降序选择候选，诊断复用该顺序。已移除同步查询、候选队列、全局校验器注册表、实体反向转换和旧缓存入口。外部站点参见[接入步骤](../development/README.md#接入识别站点)。

| 现有识别选项 | 第一批已验证的行为 |
|---|---|
| `Auto` | 有指定站点时只查该站。未指定时按分类和配置顺序查询，跳过停用项 |
| `Manual` | 限定用户选择的目标。ID 不合法时直接反馈，确认前不入库 |
| `Hybrid` | 先按指定信息尝试，失败后按明示的允许范围回退，记录原因 |
| `ForceRefresh / SkipCache` | 绕过旧匹配结果，保留本地身份与原记录，确认后更新 |
| `CacheOnly` | 命中才返回，无键、未命中或与跳过缓存配置冲突时均不联网 |
| `Quick` | 按设置的单站超时顺序查询。快速构造方法默认 10 秒 |

现有站点保留 YAML 名称、枚举、开关和优先级。只有切换扩展站点才需要 `website.extensions`。回退旧版本前恢复备份的配置，或删除该键和优先级里旧版不认识的站点名。识别策略决定如何获取资料，调用来源与用户决定如何保存。

### E2　查找、图片与向量

- [全局搜索](../development/search-system.md) 统一管理并发、取消和超时。媒体与标签共用一个查询嵌入。嵌入不可用时保留关键词结果，降级结果不写入[缓存](../../NineKgTools.Core/Core/Services/Search/SearchCacheManager.cs)。用户主动取消会中断查询。Web 和桌面端均展示实际降级状态。
- [恢复测试](../../NineKgTools.Tests/IntegrationTests/Library/SearchRecoveryTests.cs) 覆盖断连、超时、无效向量、重新查询、筛选、数量限制和取消隔离。语义搜索先筛选媒体再截取，标签搜索不再创建映射。Web 使用独立的筛选参数和本次结果分页。
- [图片保存](../../NineKgTools.Core/Core/Services/Images/ImageService.cs)已移除标题与文件名参与匹配的规则。海报和头像共享记录，附图归单部作品所有。新缓存按 SHA-256 存放，旧库中的有效路径可继续读取。
- [图片回收](../../NineKgTools.Core/Core/Services/Images/ImageService.Maintenance.cs)先检查四种引用，提交数据库清理后才处理磁盘。已验证同名替换、共享文件、旧库交叉引用、删除回滚、过期恢复与不可读文件。用户原图和归属不明的旧缓存保留在原处。
- [媒体向量](../../NineKgTools.Core/Core/Services/Vectors/MediaVectorIndex.cs)继续使用 `media_{id}`，即时更新和分批同步都检查数据变化和向量有效性。已验证新增、过期修复、删除失败、迟到写入和转换。[标签向量](../../NineKgTools.Core/Core/Services/Vectors/TagVectorIndex.cs) 在保存后尝试更新，启动检查和定时任务可以修复失败记录。两类向量写入后，其他进程的下一次语义搜索也会核对向量库版本。
- [跨进程缓存](../development/search-system.md#缓存与恢复)已通过两个独立 .NET 进程共用 SQLite 主库与向量库的验证。清理[孤立向量](ai-system.md#53-孤立向量清理)须显式开启。同步失败或中途资料变化时跳过清理，删除前复核主库和向量键。

### E3　部署与维护收尾

**配置已统一**　`617b49c` 把模板嵌入 Core，`ConfigStore` 按宿主指定的目录分别补齐缺失文件。已移除配置搜索、旧的初始化和写回方法、外部默认模板、`AppBootstrapOptions` 与 `database.hangfire_path`。旧 YAML 需先备份，删除废弃字段，再用新版本启动。两个宿主调用 `TaskWorkers.AddTaskWorkers` 注册 Hangfire 内存队列。

**发布流程已调整**　`6e16ae6` 让 [Dockerfile](../../Dockerfile) 直接运行 Web。保留四个数据挂载，新增图片缓存挂载和宿主机绑定设置。发布工作流先加载并检查本地镜像，再推送验证过的标签。Windows Web 便携包用全新输出目录构建，避免误收录用户资料。[升级步骤](../operations/deployment.md#升级到新版本)包含取回旧容器图片、权限和配置迁移。

**宿主已拆分**　`20f2129` 将控制器、认证和 Web 本机操作移到 Web。桌面端移除 ASP.NET Core 运行时依赖。测试用的 HTTP 服务器显式引用对应框架。[开发者指南](../development/README.md#宿主边界)、[后台任务](task-management-system.md)、[配置参考](../reference/config.md)和[桌面端设计](../development/desktop-design.md)同步了新入口。

**已替换图片库**　`839b455` 将尺寸识别放在图片去重与归属判定之后，Core 保留原图和摘要。桌面端独立生成并缓存海报背景，演示工具使用同一版本的 SkiaSharp。CI 审计传递依赖，发布前检查容器内 PNG 上传入库和 Windows 便携包中的原生库。见[验证记录](../development/refactoring-verification.md#阶段-e3-图片解码与桌面背景)。

**已验证监控恢复与桌面退出**　`9fba11c` 合并监控状态接口，单目录独立重试并补扫。`d9fc3b2` 让桌面退出和更新等待已确认的媒体写入，失败时保留编辑器。验证范围见[故障演练](../development/refactoring-verification.md#阶段-e3-监控恢复与桌面退出)。

**尚待验证**　真实脱敏数据、目标 NAS 断电或长时间网络中断、系统集成与线上更新仍需验证。迁移数据库和启动 Web 时均使用隔离副本。保留旧版本、原始 YAML 及与其配套的数据库备份，回退时一起还原。

**发布条件**　通过 V05、V10、V14–V17。单站故障可禁用该站点，搜索有问题时可关闭搜索缓存，部署脚本保留现有挂载路径。

## 8. 上线、观测和回滚

**发布前**

- [ ] 每个工作项关联复现测试、改动文件、调用方迁移、验收记录和回退动作。按[贡献指南](../../CONTRIBUTING.md)区分 `fix`、`refactor`、`chore`。涉及产品行为的改动写入 [CHANGELOG](../../CHANGELOG.md)。
- [x] 已核对 Web、桌面两条发布线的 0.2.2 标签，[Directory.Build.props](../../Directory.Build.props) 统一为候选 `0.3.0-preview.1`。
- [ ] 打标签前，将 [CHANGELOG](../../CHANGELOG.md) 待发布条目归到目标版本，再核对 `web-v*`、`desktop-v*` 均未被占用。
- [ ] 用独立数据目录验证 Web、Docker、桌面安装版和便携版。先用演示库，再用授权的脱敏副本。临时验证禁止指向真实监控目录。备份各自数据库、配置、待处理数据和不可重建资源，记录版本、校验值和恢复演练结果。
- [ ] 分别记录正常与故障样本。可使用批次 ID、阶段、耗时、命中数、写入数、冲突数、重试数和跳过清理的原因。日志避免记录凭据、完整文件路径和用户编辑内容。

**建议的发布判断**

| 指标 | 放行条件 | 触发后的动作 |
|---|---|---|
| 数据完整性 | 无意外删除、错绑来源或丢失收藏。外键检查无结果 | 停止自动写入和清理，保留异常库与日志副本 |
| 识别与任务 | 仅缓存外部调用数为 0，终态矛盾为 0，完成数等于已登记总数 | 暂停相关策略或批量入口，保留单项和查询 |
| 跨端与升级 | 同一组样本在各自独立库得到相同业务结果，升级和再次启动通过 | 暂停受影响宿主发布，复核版本和迁移历史 |
| 性能 | 固定环境比较扫描吞吐、峰值内存、查询 P95。初始建议连续多轮退化超过 15% 时先剖析 | 排查额外查询、重复解析和图片加载。校准基线后再设硬门槛 |

**回滚步骤**　暂停新任务与目录监控，等待在途事务结束，停止宿主并另存故障现场。纯代码变更且写入格式兼容时换回上一个通过保护测试的包。发生不兼容结构或格式变更时，在独立目录恢复升级前的完整快照与匹配版本，先验证 SQL、收藏、待入库和打开文件，再恢复监控。备份后的新增记录须对账并另行恢复，禁止直接覆盖唯一副本。Web 与桌面端分别操作。

## 9. 暂缓的决定与完成定义

| 暂缓项 | 本轮默认 | 何时另立计划 |
|---|---|---|
| 同名作品并存 | 保留标题唯一索引，冲突时保留原条目并提示 | 明确允许同名后，先改标题模糊匹配关联、图片键、去重与结果展示，再把唯一索引改普通索引。回退旧版本前处理新产生的同名数据 |
| 一部作品对应多个来源 | 保留 [SourceDbContext](../../NineKgTools.Core/Core/DbContexts/SourceDbContext.cs) 一对一映射 | 需要多版本、跨盘副本时，单独定义主来源选择、删除最后一个来源及收藏的行为 |
| 自动删除缺失项 | 默认只报告，可由用户确认移除 | 有明确保留期、恢复入口及可靠根目录可用性判定后再评估 |
| 跨重启恢复、全项目分层、全面更换依赖 | 继续内存任务和模块化单体 | 有可量化的恢复或隔离需求再启动。依赖支持期问题单独处理 |

**完成定义**　A–E 的验收记录可重复，旧库完成升级及恢复演练，Web 与桌面端共用一条安全写入路径，识别接口不泄漏可编辑实体，父任务只结算一次，两端真实页面通过作用域检查。未通过的项目写明复现、影响和临时限制，不能仅凭现有单元测试全绿宣布重构完成。
