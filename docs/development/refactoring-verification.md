# 重构调研记录与验收清单

配套[重构计划](../architecture/refactoring-plan.md)。基线为 `678bb89`。第 1、2 节为已观察到的事实，第 3 节为实施后的目标，第 4 节提供只读核对方法。单次实验时间仅用于说明事件顺序。

[预发布验收](#预发布验收与恢复演练) · [基线](#1-基线和范围) · [复现实验](#2-可复现的证据) · [验收矩阵](#3-目标验收矩阵) · [只读 SQL](#4-sqlite-只读核对) · [上游资料](#5-外部技术依据)

## 1. 基线和范围

- Linux x64，.NET SDK 10.0.405。按 `git ls-files` 统计四个项目的 C# 源文件，排除 `/Migrations/` 后共 427 个文件、68,628 行，含注释和空行，不含 Razor 和 AXAML 模板。Core 213 个文件，Web 70 个，Desktop 125 个，Tests 19 个。
- [共享属性](../../Directory.Build.props) 固定 C# 13。[Core](../../NineKgTools.Core/NineKgTools.Core.csproj) 使用 EF Core 9.0.7、Hangfire.Core 1.8.20、Hangfire.MemoryStorage 1.8.1.2。[桌面端](../../NineKgTools.Desktop/NineKgTools.Desktop.csproj) 使用 Avalonia 12.0.2、CommunityToolkit.Mvvm 与 Velopack。部分说明仍写 MAUI、.NET 9、EF Core 10 或队列持久化，实施前以实际注册和构建结果为准。
- 原版 Web 与 Linux 桌面端 Release 编译成功，有编译警告。xUnit 155 通过、0 失败、1 跳过，跳过的是向量匹配测试。原测试主要覆盖文件名分词、关键词、相关度、标签和向量。Web 在独立目录首次启动及重启后，`/healthz` 与 `/login` 均返回 200。
- 另一个隔离副本试验了精简接口、按任务类型选队列、给三个桌面服务创建操作作用域。能够构建且现有测试仍通过，但页面作用域与任务最终状态仍有问题。实验改动未合入仓库。
- 真实站点、外部 AI、实际 NAS 故障、桌面图形操作、Windows、macOS 和完整发布镜像未实测。调研时使用的临时验证程序未纳入 CI。首批已转成 xUnit 的场景列在下方分支验证记录中。

可在装有兼容 SDK 的干净副本中，从仓库根目录运行基线命令。Linux 上用单个 RID 限制桌面还原范围。本次使用本地 NuGet 包缓存，未做在线依赖审计。按下面的命令在干净副本复跑，Web 构建连同 Core 有 221 条警告，随后桌面端构建有 20 条警告，两次均为 0 个错误。警告数受还原方式和增量构建影响。

```bash
dotnet build NineKgTools.Web/NineKgTools.Web.csproj -c Release
dotnet build NineKgTools.Desktop/NineKgTools.Desktop.csproj -c Release -p:RuntimeIdentifiers=linux-x64
dotnet test NineKgTools.Tests/NineKgTools.Tests.csproj -c Release --logger "trx;LogFileName=baseline.trx" --results-directory ./TestResults
```

### 阶段 A 分支验证

基于 `refactor/media-library-safety` 的实现提交 `bd71dc4`。Linux x64 下 Web 和桌面端 Release 构建均为 0 错误，仍有编译警告。全量测试 **182 通过、0 失败、1 跳过**。跳过的是原有的 `TestVectorMatching_ShouldFindSimilarTags`。CI 已增加 Linux 桌面端构建，并沿用全量测试步骤运行新增用例。

从仓库根目录单独运行新增的 27 个测试用例。夹具为每个用例创建独立的 SQLite 文件、目录、模拟网站和内存队列。缺图测试在本机回环地址上临时监听，统计确认时发出的图片请求。

```bash
dotnet test NineKgTools.Tests -c Release --filter 'FullyQualifiedName~IntegrationTests.Library'
```

| 对应目标 | 已自动验证的部分 | 仍需补测 |
|---|---|---|
| A0 [库初始化](../../NineKgTools.Tests/IntegrationTests/Library/LibraryBaselineTests.cs) | 新库重复初始化、演示旧库迁移两次、收藏时间和旧草稿读取 | 异常结构或权限受限的旧库归入 B1 |
| V01 [来源保护](../../NineKgTools.Tests/IntegrationTests/Library/SourceSafetyTests.cs) | 根目录改名、单个文件临时移走及恢复、实际删除事件、主动移除 | 真实 NAS、空挂载、权限变化、重复事件及监控缓冲溢出 |
| V02 [来源与标题冲突](../../NineKgTools.Tests/IntegrationTests/Library/MediaWriteTests.cs) | 五类同名、跨类型同名、原位更新、入口文件和收藏时间、拒绝跨顶层分类 | 复杂标签、关联媒体和角色，两个宿主的手工编辑 |
| V03 [事务与重复提交](../../NineKgTools.Tests/IntegrationTests/Library/MediaTransactionTests.cs) | 写入前和清除草稿前分别中断并重试、无残留图片、并发批准、过时确认 | 带旧图的更新失败、磁盘满和窗口关闭时取消 |
| V04–V06 [识别与重扫](../../NineKgTools.Tests/IntegrationTests/Library/IdentificationTests.cs) | 独立路径和嵌套数据、五类快照、强制刷新、仅缓存缺键、直接和暂存后确认的图片请求均为零、两种自动入库设置、迟到候选、后台同名改名后入库 | 并发冷缓存、外部 AI 调用计数、待入库重扫取消和两端交互 |

另用两份演示库副本验证宿主启动，均使用临时数据目录、空的监控目录、禁用 AI 和定时任务。Web 连续启动两次，`/healthz` 和 `/login` 均返回 200。桌面端通过临时程序两次调用 Release 程序集的 `BootstrapAsync`，成功解析 `IdentificationFlowService`、`PendingMediaViewModel` 和 `MediaDetailViewModel`，未启动图形界面。两份库与演示库按原有列逐行对比，25 条媒体、8 条来源、18 条收藏关联和 4 条待入库记录均一致。`PRAGMA integrity_check` 返回 `ok`，`PRAGMA foreign_key_check` 均无结果。这组宿主检查未纳入 CI。

### 阶段 D 分支验证

调度核心 `ffbb25d`，两端接入 `74645d6`。在 Linux x64 上使用第 1 节的 Release 构建和测试命令。Web 和桌面端均为 0 错误，仍有编译警告。全量测试 **199 通过、0 失败、1 跳过**，跳过项仍是 `TestVectorMatching_ShouldFindSimilarTags`。本轮增加 [17 个调度用例](../../NineKgTools.Tests/IntegrationTests/Library/BatchSchedulingTests.cs)，可单独运行。

```bash
dotnet test NineKgTools.Tests -c Release --filter 'FullyQualifiedName~BatchSchedulingTests'
```

单线程对照实验先只启动普通工作线程。旧实现把批次也送入识别队列，队列断言失败。只改队列后父作业继续等待子任务，测试仍超时。当前实现中，普通线程完成派发时批次仍显示运行中。启动识别线程后，子任务的最终结果决定批次结果。

| 对应目标 | 分支上已验证 | 尚待验证 |
|---|---|---|
| V12 | 真实 Hangfire 内存队列。并发 1 和 2 下分别跑完 1,001 个模拟子任务，每批只汇总一次，历史保留 1,000 条。多批次和立即执行同时运行，峰值未超过设定值。空目录只启动一次监控，目录离线报告失败 | 两端都用真实大目录，覆盖深层扫描与持续文件变更 |
| V13 | 首次失败后恢复及重试耗尽，检查实际重试队列。覆盖无匹配、入队失败、无效子任务、重复或迟到投递、排队与运行中取消、退避时取消、保留已提交的成功项、兼容接口的失败清单。模拟时钟触发 24 小时超时并释放活动记录 | 真实站点超时和长时间负载，图形界面逐项操作和通知 |
| V14 | SQLite 触发器拒绝保存，观察者未收到成功，迟到通知无法改写失败状态。两个宿主分别启动两次，结果见下文 | 真实挂载故障待验证。队列溢出和应用退出见 [E3](#阶段-e3-监控恢复与桌面退出)。扫描重叠、关窗与重启见 [C3 第三批](#阶段-c3-第三批分支验证)和[第四批](#阶段-c3-第四批分支验证) |

另用两个独立的演示库副本，分别启动 Web 和桌面端后台服务，均设置 `tasks.max_concurrent_identification_tasks: 1`，关闭外部站点、AI 和定时任务。在各自的监控目录放入一个无法匹配的文件，等待批次结束，再正常退出并启动第二次。桌面端通过临时程序调用启动流程，未打开图形界面。四次批次均结束并报告 0 成功、1 失败。两份库各新增一条未识别来源，按演示库原有列核对，原有 25 条媒体、8 条来源、18 条收藏关联和 4 条待入库记录均未变化。两份库的 `integrity_check` 均返回 `ok`，`foreign_key_check` 均无结果。

上述宿主检查未纳入 CI，验证范围是配置目录的重复扫描。手动队列、活动批次和执行历史保存在当前进程，重启后不会续跑。

### 阶段 B1 分支验证

`c6dd65a`、`0003107`。Linux x64，EF Core 9.0.7，已发布的两条迁移保持原样。Web 和 Linux 桌面端 Release 构建均为 0 错误，仍有警告。全量测试 **228 通过、0 失败、1 跳过**，跳过项仍为 `TestVectorMatching_ShouldFindSimilarTags`。新增 [29 个迁移测试](../../NineKgTools.Tests/IntegrationTests/Library/DatabaseMigrationTests.cs)，首批 18 项在旧实现上全部失败。下面的命令连同原有的两个库初始化测试一起运行。

```bash
dotnet test NineKgTools.Tests -c Release --filter 'FullyQualifiedName~DatabaseMigrationTests|FullyQualifiedName~LibraryBaselineTests'
```

| V07 场景 | 验证结果 |
|---|---|
| 不存在的文件和零字节文件 | 自动迁移开关关闭时仍可首次建库。业务结构的建表与建索引 SQL、迁移 ID 与直接运行 EF 迁移相同。比较时忽略 EF 内部锁表。没有未登记的模型变更 |
| 无历史的首版、只有首个迁移、已有收藏时间 | 缺列时执行原有回填。带已知 SQL 默认值及旧版无默认值的库均保留已有时间。再次启动不重复执行 |
| 表、列、复合主键、外键、索引或历史异常 | 拒绝缺失或变形的结构、超前或断档的版本、带应用标记的空文件和非 SQLite 文件。旧库检查失败时对比文件内容 |
| 关闭自动迁移且仍有变更 | 宿主在解析首个业务初始化服务之前停止。日志包含版本、待执行迁移、备份和升级提示。数据库目录文件名与主库字节保持不变 |
| 只读连接、并发写入和迁移锁 | 只读旧库无法升级。另一写事务持锁时，测试得到 SQLite `BUSY`。已有 EF 锁记录时拒绝执行且保留记录 |
| 回填中断、外键不一致 | 通过 EF 命令拦截器中断回填，另用孤立的收藏关联触发提交前检查。两次均撤销新列、回填和历史登记，解除故障后可重新升级 |

EF Core 在检测到调用方创建事务时会提示其内部迁移锁未启用。此处使用 SQLite 的 `BEGIN IMMEDIATE`，从结构预检到提交持有写锁，覆盖原本独立于 EF 迁移的历史补登。测试验证了另一个连接无法在持锁期间升级。后续升级 EF 或引入禁止事务的迁移时需重新验证这条约束。

**宿主检查**　Web 和桌面端分别使用独立的演示库副本，关闭外部识别站点、AI 和定时任务，在监控目录加入一个无法匹配的文件。每端依次关闭自动迁移启动、开启后升级、再关闭后重启。第一次均在业务初始化前停止，数据库目录文件清单和哈希不变。第二次均返回 `Migrated`，第三次均返回 `AlreadyUpToDate`。两端按原列逐表核对，41 张业务表原有的 788 行均完整保留。18 条收藏补齐时间，重启后时间不变。两端各新增 1 条未识别来源，Web 另初始化 1 个用户。完整性检查均为 `ok`，外键检查无返回行。Web 成功启动时 `/healthz` 与 `/login` 均返回 200。桌面端通过临时程序调用启动和后台服务入口，未打开图形界面。

**其他核对**　用新版 `SeedDemoDb` 在临时路径生成新的演示库，以该文件替换临时测试输出中的样本后，上述 31 项测试均通过。仓库中的旧样本保持不变。通过 `docker compose config` 核对未设置、`true` 和 `false` 三种取值，重置开关仍固定关闭。宿主及 Compose 检查未纳入 CI。尚未验证真实磁盘写满、断电、网络挂载、Windows、macOS 或容器内实际升级。

### 阶段 B2 分支验证

`341dc8b`、`4e0b966`、`e48f7e0`、`d5d821b`。Linux x64，.NET SDK 10.0.405，C# 13。EF Core、Design、SQLite 提供程序、Microsoft.Data.Sqlite、测试用 InMemory 和仓库本地 `dotnet-ef` 统一到 **10.0.16**。SQLitePCLRaw 由 2.1.10 升至 2.1.14。运行时查询 `sqlite_version()`，结果由 3.46.1 变为 3.54.0。未更换 UI 框架。

**回归结果**　Release 全量测试 **235 通过、0 失败、1 跳过**。沿用需要 OpenAI API 的 `TestVectorMatching_ShouldFindSimilarTags` 跳过标记。[离线向量测试](../../NineKgTools.Tests/IntegrationTests/Vector/SimpleVectorDbTest.cs) 直接用固定的 1,536 维向量验证本地写入、最近邻检索、更新和删除。SqliteVec 仍为 1.53.0-preview，sqlite-vec 为 0.1.7-alpha.2.1。

| V08 对照项 | 观察及处理 |
|---|---|
| 拆分查询分页 | 在 EF 9 的样本副本上把收藏时间设为相同值，多选两个收藏夹、每页 4 条。第 4 条媒体原本关联 1 个收藏夹、3 个标签，拆分查询却返回两个空集合。[排序规范](../../NineKgTools.Core/Core/Services/Media/QueryParameters/MediaSortSpecification.cs) 对非唯一排序值追加 ID 升序。修复后两版均正确返回关联项，15 条多选收藏和 25 条按评分排序的媒体跨页顺序一致。另测未选中的收藏夹时间更新时不影响选中集合的最新收藏时间。 |
| `Contains` 与图片清理 | EF 9 的 `json_each` 为每个集合绑定 1 个参数。EF 10 默认对 3、4,096、40,000 个 ID 分别生成 3、4,200、40,000 个参数，最后一组在本机触发 `too many SQL variables`。[共享注册](../../NineKgTools.Core/Core/Hosting/AppBootstrap.cs) 对作用域上下文和工厂统一使用 `ParameterTranslationMode.Parameter`。三组结果均与 EF 9 一致。用真实清理服务保留 40,000 张有引用的图片，仅删除 1 条孤立记录。 |
| 跨时区时间 | 在 UTC、Asia/Shanghai 和 America/Los_Angeles 三个进程环境验证。带 `+08:00` 的 `2024-08-18 12:10:11` 在 EF 9 按主机本地时间读取，EF 10 统一读成 `04:10:11Z`，代表相同瞬间。界面直接格式化带偏移的历史值时，显示时间可能变化。没有偏移的本地收藏时间保留原值和 7 位小数。UTC 过期边界前后各 1 小时的两条待入库记录中，仅前者被清理，对应来源变回未识别。保留天数为 0 时不清理。 |
| 模型与历史 | 两条已发布迁移及其 Designer 文件未修改。EF 10 默认直接建库会省略 `Medias` 和五张派生表的 `AUTOINCREMENT`，首次全量回归中旧版 `EnsureCreated` 用例捕获差异。为 `MediaBase.Id` 显式设置 `UseAutoincrement()`，只同步[快照](../../NineKgTools.Core/Core/DbContexts/Migrations/MediaDbContextModelSnapshot.cs)。两版 `dotnet ef dbcontext script` 输出逐字一致，设计期报告无待迁移的模型变化，两版生成的演示库中 84 个非 `sqlite_*` 对象的 SQL 一致。 |

**替换演示库复测**　将新版 `SeedDemoDb` 生成的文件放到临时测试输出的 `seed/demo.db`，迁移、库初始化和兼容性测试共 38 项全部通过。仓库旧样本未修改。

**设计期验证**　用 [设计工厂](../../NineKgTools.Core/Core/DbContexts/MediaDbContextDesignFactory.cs) 在临时路径执行 `database update`，两条迁移均成功。与应用生成的库对照，仅额外存在 EF 的 `__EFMigrationsLock` 表。完整导出脚本除事务边界和历史版本字符串外一致。两版从零导出的 SQL 在回填收藏时间的 `UPDATE` 后均缺少分号，直接执行会在下一条 `INSERT` 失败。只在临时 SQL 副本中补分号后可通过完整性和外键检查。保留历史迁移原文，完整建库使用迁移命令，审查增量使用[开发说明](README.md#迁移的本地验证)中的命令。

**宿主验证**　Web 与桌面端均通过 Linux x64 Release 构建和自包含发布，仍有编译警告。Web 检查 `/healthz`、`/login` 和启动后的扫描，桌面端在无图形界面的驱动中调用发布程序集的启动、后台服务及停止流程。使用临时目录，关闭外部识别站点和 AI。未验证桌面窗口交互、Windows 或 macOS 发布包。

- 旧样本副本有 41 张表、788 行。关闭自动迁移会拒绝启动且文件名及字节保持不变。允许升级后重新关闭自动迁移再次启动，两次均保留旧列内容和 18 条收藏关联，回填时间保持不变。
- EF 9 已迁移样本有 42 张表、790 行。两次均关闭自动迁移，均返回 `AlreadyUpToDate`，保留旧历史的 `ProductVersion`。两类样本仅增加监控来源和 Web 初始用户。每轮 `integrity_check` 正常、`foreign_key_check` 无返回行。

**独立的依赖审计**　`e531c09` 移除没有调用点的 Semantic Kernel 主包及其 OpenAI 连接器。实际 [OpenAI 服务](../../NineKgTools.Core/Core/Services/AI/OpenaiService.cs) 使用 Betalgo，SQLite 向量连接器可单独引用。显式引用 Newtonsoft.Json 13.0.4，覆盖 Hangfire 与 jieba.NET 使两端解析到的 11.0.1。两个 Linux 发布目录均包含 `libe_sqlite3.so` 和 `vec0.so`。四个项目复查不再报告 [Semantic Kernel Core](https://github.com/advisories/GHSA-2ww3-72rp-wpp4) 和 [Newtonsoft.Json](https://github.com/advisories/GHSA-5crp-9r3c-p9vr) 的公告。

**当时的依赖风险**　B2 时 NuGet 报告 SixLabors.ImageSharp 3.1.11 有 4 条高危、2 条中危公告。试编 3.2.0 和 3.2.1 均要求 [Six Labors 许可证](https://sixlabors.com/pricing/)，当时的环境没有可用许可证。[E3](#阶段-e3-图片解码与桌面背景) 已移除该依赖。

复核时在仓库根目录执行以下命令。[CI](../../.github/workflows/ci.yml) 在 UTC 跑全量测试并在另外两个时区复跑时间用例。

```bash
dotnet tool restore
dotnet test NineKgTools.Tests -c Release --filter 'FullyQualifiedName~DatabaseCompatibilityTests|FullyQualifiedName~SimpleVectorDbTest'
for zone in UTC Asia/Shanghai America/Los_Angeles; do
  TZ="$zone" dotnet test NineKgTools.Tests -c Release --no-build \
    --filter 'FullyQualifiedName~LegacyTimestamps|FullyQualifiedName~PendingCleanup_UsesUtc'
done
for project in NineKgTools.Core NineKgTools.Web NineKgTools.Desktop NineKgTools.Tests; do
  dotnet list "$project" package --vulnerable --include-transitive
done
```

### 阶段 B3 分支验证

**测试环境**　Linux x64、.NET SDK 10.0.405、EF Core 10.0.16、Avalonia 12.0.2。使用临时 SQLite 库、演示库副本和本地任务队列。两端启用 `ValidateScopes` 和 `ValidateOnBuild`。测试默认关闭 EF 敏感数据日志，外部识别站点和 AI 关闭。

**回归结果**　Release 核心测试 252 通过、0 失败、1 跳过，桌面端测试 1 通过。跳过的仍为需要 OpenAI API 的向量匹配用例。两端构建通过，尚有编译警告。运行方法见[开发说明](README.md#测试)。

| 检查 | 结果和复现位置 |
|---|---|
| V09 操作隔离 | [OperationScopeTests](../../NineKgTools.Tests/IntegrationTests/Library/OperationScopeTests.cs) 检查根容器拒绝直接解析上下文、重叠操作各用不同上下文、异常及取消路径释放、默认实体隔离、标签移动和收藏时间保留。 |
| V09 编辑与写入 | 两个草稿先后保存，旧版本被拒绝。无效关联回滚新增图片，不移走其他媒体的附图。关联增删在一个事务中双向更新。保存详情时保留独立修改的收藏。旧页面无法丢弃或删除当前已入库的来源。 |
| V08 连续保存 | [MediaWriteTests](../../NineKgTools.Tests/IntegrationTests/Library/MediaWriteTests.cs) 覆盖音频、游戏、视频、图片、文本。首次实验中，写入本地发售日期后再次保存均误报冲突。SQLite 回读时没有 `DateTime.Kind`，现在快照按刻度比较。上海和洛杉矶各复跑日期、收藏时间、待入库过期共 7 项，均通过。 |
| V09 桌面窗口 | [DesktopLifetimeTests](../../NineKgTools.Desktop.Tests/DesktopLifetimeTests.cs) 使用生产服务注册，创建主窗 ViewModel、收藏和详情页面，打开两个实际的无界面详情窗口。验证返回时选中项与草稿保留、订阅恢复、关闭窗口后取消订阅、同 ID 复用窗口、并发读取 4 张封面、标题保存及旧稿冲突。拖入单文件验证任务提交，未启动后台识别。 |
| V09 Web 交互 | 在本机回环地址运行 Release 发布包，用两个独立的 Chromium 会话分别登录同一个临时账户，打开 `/media/1`，点击编辑并填写不同简介。先保存第一份再提交第二份。第二个会话显示冲突，仍在编辑状态，保留第二份文字。只读查询确认数据库保存第一份，点击取消后显示第一份。组件样式表和搜索脚本均返回 200。 |
| V07 迁移及 V15 部分宿主检查 | 两端分别用临时数据目录启动。对 41 张表、788 行旧数据，关闭自动迁移会拒绝启动且目录文件哈希不变。开启迁移后成功，再关闭迁移重启成功。对 EF 9 已完成迁移的 42 张表、790 行样本，连续两次关闭自动迁移启动成功。按原列核对所有旧行，完整性与外键检查通过。Web `/healthz` 和 `/login` 返回 200，后台扫描完成。桌面端通过临时程序调用便携模式启动与停止入口。EF 设计期检查无模型差异，临时空库能执行既有两条迁移。 |

**覆盖边界**　核心测试、Linux 桌面无界面测试、迁移检查和跨时区测试已接入 [CI](../../.github/workflows/ci.yml)，本次在本地执行。Web 双会话和宿主启动为独立演练，未接入 CI。浏览器仅允许访问本地服务，外部字体和图标资源未验证。尚未检查 Windows、macOS 安装包、真实托盘与系统拖放、写入中退出、网络挂载故障或完整恢复演练。V15 仍需在发布前补齐。

### 阶段 C1 分支验证

**环境与结果**　Linux x64、.NET SDK 10.0.405、SQLite 临时库和演示库副本。Release 核心测试 273 通过、0 失败、1 跳过。跳过项仍为需要 OpenAI API 的向量匹配。桌面端 2 项通过。Web 发布与演示库生成工具编译通过，宿主仍有编译警告。EF 未发现模型变化，临时空库顺利执行已有两条迁移。

| 检查 | 结果和复现位置 |
|---|---|
| V02–V03 保存与冲突 | [工作流测试](../../NineKgTools.Tests/IntegrationTests/Library/IdentificationWorkflowTests.cs) 用两个独立作用域提交同一版本的不同标题，只有一次成功。替换同名候选后，旧草稿的确认、重存和丢弃均被拒绝。模拟站点请求期间发生替换，迟到任务不能通过重试覆盖新结果。 |
| V04–V06 缓存与来源 | 冷缓存并发和预热后的多路径读取互不影响。嵌套标签、声优别名和海报字节可独立修改。缓存未命中、站点抛错和取消不新增待识别来源或覆盖原候选。普通重扫与后台强制刷新保留人工标题和收藏。来源状态矛盾时停止查询。 |
| V10 旧数据 | 音频、游戏、视频、图片和文本分别从缺少分类的旧 JSON 打开、改名并确认，重新读取的类型和简介一致。未知类型、类型名不符及空标题保留原文，不能被自动替换或过期清理。 |
| V11、V14 桌面 | [Avalonia Headless](../../NineKgTools.Desktop.Tests/DesktopLifetimeTests.cs) 预热音频缓存，立即执行后台单项任务。通过待入库页面命令确认，添加到默认收藏夹并从收藏页读取。未启动 Hangfire 工作线程。 |
| V11 Web | 在回环地址运行 Release 发布包，两个独立 Chromium 会话登录后访问 `/source/pending?tab=pending`。在临时库替换候选内容和识别时间，旧会话直接入库收到冲突，候选仍在。另一会话刷新、预览、改名入库后在详情页收藏。核对音频行、来源标志、候选清除、默认收藏夹关联及 SQLite 外键。 |
| 跨时区 | [CI](../../.github/workflows/ci.yml) 的跨时区筛选已加入识别工作流。按相同命令在 `Asia/Shanghai` 和 `America/Los_Angeles` 各运行 28 项，均通过。 |

**覆盖边界**　[运行命令](README.md#测试)可复现核心和桌面测试。Web 双会话为独立本地演练，未纳入 CI。测试使用站点替身或缓存，未访问真实站点，未验证 Windows、macOS 安装包和真实桌面交互。其他四类的双端完整流程、异常记录展示、批量部分失败以及无版本的手动添加仍待后续阶段覆盖。

### 阶段 C2 分支验证

**环境**　Linux x64、.NET SDK 10.0.405、临时 SQLite 库与演示库副本。核心 Release 测试 284 通过、0 失败、1 跳过，跳过项为需要 OpenAI API 的向量匹配。Web 发布成功，宿主仍有编译警告。EF 未发现模型差异，空库可执行原有两条迁移。上海、洛杉矶时区各通过 39 项，包含新加入 [CI](../../.github/workflows/ci.yml) 时区筛选的待处理用例。

| 检查 | 实际结果 |
|---|---|
| V06、V11 状态核对 | [PendingInboxTests](../../NineKgTools.Tests/IntegrationTests/Library/PendingInboxTests.cs) 覆盖识别标志、入库标志、正式关联、待入库关联的 16 种组合。3 种有效，13 种待核对。异常来源无法从待识别入口删除。损坏 JSON 和外键检查关闭时产生的孤立草稿均保留原文，核对信息不含原始 JSON。 |
| V03、V11 逐项提交 | 同批第一条标题冲突，第二条 SQLite 触发器拒绝写入，第三条成功。前两份草稿保留，结果含各自的来源编号和原因，未泄露触发器文本。丢弃和移除同样覆盖了成功与冲突混合的情形。 |
| V05、V06 排队 | 入队后分别移除来源、产生新候选或保持原样。前两种都未访问站点，最后一种按关闭自动入库的设置生成待入库结果。站点请求期间移除来源，迟到的未匹配结果也不会重新创建来源。类型和分类矛盾的草稿在请求站点前停止。 |
| V11 清理 | 保留天数为零、令牌已取消时均保留旧草稿。过期清理与批准并发时只能有一方消费原版本，来源最终处于待识别或已入库。 |
| V11 桌面 | [DesktopLifetimeTests](../../NineKgTools.Desktop.Tests/DesktopLifetimeTests.cs) 创建实际的待处理窗口和批量确认框，检查核对清单、全选、切换标签清空选择及取消后保留选择。确认前替换一份草稿，另一份正常丢弃，明细自动展开，来源和待入库计数正确。无界面环境的默认字体无法绘制半粗体，测试指定应用自带的 Inter 后，两轮完整桌面测试各 3 项通过。 |
| V11 Web | 通过本地 Chromium 展开待核对，验证来源编号和原因。勾选两个可用候选，在确认框打开时用临时库模拟替换其中一条，页面显示一项成功、一项冲突。关闭报告后再批量丢弃，检查来源退回待识别，首页显示两项待核对，数据库外键检查通过。另复跑 C1 双会话冲突、预览改名与收藏。 |

**覆盖边界**　测试在本机隔离目录执行。Web 演练未纳入 CI，未访问真实外站，未验证 Windows 或 macOS 原生桌面。待核对清单只读，异常记录需核实后另行修复。旧的手工添加入口仍需在 C3 中补齐版本保护。

### 阶段 C3 第一批分支验证

**环境**　Linux x64、.NET SDK 10.0.405、临时 SQLite 库和迁移后的演示库副本。`914a096` 和 `dd3198c` 的 Core Release 测试通过 297 项，依赖 OpenAI 的向量匹配跳过 1 项。上海和洛杉矶时区各通过 50 项。桌面 Headless 通过 4 项，Web Release 发布成功。宿主仍有既有编译警告。EF 未发现模型变化，空库可应用原有两条迁移。

| 检查 | 实际结果 |
|---|---|
| V02、V03、V10 手动添加 | [ManualAddTests](../../NineKgTools.Tests/IntegrationTests/Library/ManualAddTests.cs) 分别创建并回读五类媒体。取消、无效输入不落库。修改预览路径无法换源。两个表单只允许先提交的创建，旧表单不能移除后来新增或替换的待入库结果。 |
| V02、V06 重新识别 | 已入库结果只读。强制刷新默认保留本地标题，可明确改名，媒体 ID、收藏时间、入口文件不变。预览前已填写或预览期间被清空、补写的字段都保留。暂存不回写过期的来源分类和入口。待处理列表和来源详情的过期快照均在请求站点前停止。 |
| V03、V10 附图归属 | [MediaWriteTests](../../NineKgTools.Tests/IntegrationTests/Library/MediaWriteTests.cs) 使用相同图片内容测试首次导入和重新识别。修复前原媒体图库清空，修复后两条媒体保留各自的图片行，内容哈希相同，ID 和图片名不同。 |
| V03 桌面 | [DesktopLifetimeTests](../../NineKgTools.Desktop.Tests/DesktopLifetimeTests.cs) 在窗口中通过 Enter 确认手工录入。旧表单再次提交时显示冲突并保留输入，取消后数据库仍是第一次的标题和简介。Headless 改用共享工作线程，每次分派独立初始化应用和调度器，重复运行通过。 |
| V03、V11 Web | 本地 Chromium 两个独立会话打开同一音频，先提交的进入编辑页，过期表单保留输入。识别选项打开期间另一会话完成入库，开始识别时显示冲突并刷新列表。来源详情取消选项后原记录不变。复测过期批准、改名入库、收藏、批量部分失败和丢弃，外键检查通过。 |

**转换调研**　对迁移后的临时演示库做内存备份，开启外键。按[五类子表映射](../architecture/refactoring-plan.md#五类媒体转换调研)逐一模拟 20 个有向组合。在事务中保留主键，切换子表、分类和相同职责，核对来源、收藏及时间、双向关联、标签和图片。每个方向的 `integrity_check` 和 `foreign_key_check` 均通过，随后回滚。另做 20 次删除旧子表后触发非空或外键约束的失败演练，回滚后全表内容摘要与事务前一致。演练仅验证 SQLite 结构，未开放产品转换入口。

**覆盖边界**　Core 与桌面测试命令见[开发说明](README.md#测试)。Chromium 和 SQL 演练在独立临时目录完成，未纳入 CI。站点使用替身、离线配置或缓存。未验证真实外站、Windows 和 macOS 原生安装包、所有类型的双端交互或写入时强制关闭宿主。

### 阶段 C3 第二批分支验证

**环境**　Linux x64、.NET SDK 10.0.405、临时 SQLite 库和演示库副本。Core `91be2f8`，两端 `d9492c6`，桌面连续转换测试 `659df37`。UTC 下 Release 测试通过 328 项，跳过 1 项需要 OpenAI 的向量匹配测试。上海和洛杉矶时区的回归子集各通过 81 项。Avalonia Headless 通过 7 项，Web Release 发布成功。EF 未发现模型变化，空库可应用原有两条迁移。命令见[开发说明](README.md#测试)。

| 检查 | 实际结果 |
|---|---|
| V02、V10 五类转换 | [MediaConversionTests](../../NineKgTools.Tests/IntegrationTests/Library/MediaConversionTests.cs) 覆盖全部 20 个方向。核对目标派生类型、同名职责、专有字段、媒体编号、来源、入口、收藏时间及外键。每个方向都使用返回的草稿再改标题并回读。多作者转文本时未选择或选择无关作者均被拒绝。 |
| V02 关联保护 | 转换保留标签、附图、双向关联和预览后更新的收藏时间、入口。复现了保存新标题时直接关联的创作者丢失。修复后，转换为文本再编辑并移除作者，单独关联的创作者仍保留。另测强制刷新标题也保留这种关联。 |
| V03 事务回滚 | 用 SQLite 触发器分别拒绝目标子表写入、移除插画职责、删除收藏、改写入口和简介。五次失败后均读回原音频、原分类和受保护资料，目标子表无残留。移除触发器后可用原预览成功重试。 |
| V03 并发和取消 | 两个独立作用域同时提交不同目标时只有一个成功。预览后改动导演姓名或集数会使旧预览失效。提前取消、多个子表同时命中时均未切换类型。 |
| V10、V14 桌面 | [DesktopLifetimeTests](../../NineKgTools.Desktop.Tests/DesktopLifetimeTests.cs) 在详情窗口取消后重开预览，选择作者、勾选、改选后再次勾选。提交后界面和数据库均显示选中的文本作者。复现并修复预览期间关闭窗口导致命令持续等待的问题，关窗后原记录不变。同一个详情窗口连续执行 20 种转换，每次核对页面类型、分类名和库中的分类编号。 |
| V10 Web | 本地 Chromium 两个独立会话打开同一条音频，核对取消、改选作者后撤销勾选、转换为小说和拒绝另一会话的旧预览。媒体编号和收藏时间不变，作者正确，外键正常。另测 390 像素宽的弹窗和转换后普通编辑同类型分类。在首个会话继续转换，覆盖 20 个方向，每步核对分类、子表、来源、收藏时间和外键。 |

**如何复测连续转换**　将音频、文本、游戏、图片、视频依次编号为 0 至 4。从音频开始，先每次前进一位，绕一圈回到音频。再依次用步长 2、3、4 各走一圈。四圈覆盖全部 20 个方向。两端用同一条记录连续操作，Core 为每个方向独立准备带有专有字段和职责的数据。

**V14 进程中断**　在演示库副本上用独立的 .NET 进程调用 Core 服务，将含作者、来源和收藏的音频转为游戏。临时 EF 拦截器在指定命令执行成功后直接退出进程，跳过应用清理。每次启动新进程通过 `LoadEditAsync` 读取同一编号，另用 SQLite 比较全库各表内容并执行 `integrity_check` 和 `foreign_key_check`。

| 退出时点 | 重启后的结果 |
|---|---|
| 删除旧音频行后，尚未写入游戏 | 仍为音频，43 张表内容与操作前一致 |
| 更新基表分类后，尚未提交事务 | 仍为音频，43 张表内容与操作前一致 |
| 事务提交成功后，尚未返回详情页 | 读到游戏，作者正确。只有 `Audios`、`Games`、`Medias`、`AudioAuthor` 和 `GameAuthor` 的内容发生变化 |

**覆盖边界**　Chromium 和独立进程中断演练未纳入 CI。未访问真实外站，未测试 Windows 或 macOS 原生安装包。预览期间关闭窗口不涉及数据库写入，写入期间关闭实际宿主仍待验证。

### 阶段 C3 第三批分支验证

本轮从 E2 提前实施了与媒体保存直接相关的搜索、图片和向量恢复。向量 `0eda3f8`，图片 `9a1cacb`，搜索 `76c74ba`。在 Linux x64 和 .NET SDK 10.0.405 下运行 [Release 测试](README.md#测试)，使用独立媒体库和缓存目录。

**测试结果**　UTC 全量测试 342 项通过、0 项失败、1 项跳过。跳过项为依赖真实 OpenAI 的向量匹配。上海、洛杉矶两个时区的回归子集各通过 95 项，Avalonia Headless 通过 7 项，Web 发布成功。构建仍有既有警告。EF 没有发现待迁移的模型变化，临时空库可以应用原有两条迁移。

| 检查 | 实际结果 |
|---|---|
| V03、V05、V06 图片 | [ImageRecoveryTests](../../NineKgTools.Tests/IntegrationTests/Library/ImageRecoveryTests.cs) 用文件阻挡缓存目录创建，仍可从 BLOB 读图。恢复目录后重扫只补缺失或空文件。触发器拒绝第一张图片的引用更新时，第二张正常写入，修复时没有带出未保存的标题。并发读图能修复等长的损坏文件。仅缓存重扫不会请求 URL，原始文件保持不变。 |
| V03、V05、V17 向量 | [MediaVectorRecoveryTests](../../NineKgTools.Tests/IntegrationTests/Library/MediaVectorRecoveryTests.cs) 使用真实 sqlite-vec 和回环地址上的模拟嵌入接口。全零响应不入库，服务恢复后按原编号修复缺失和过期记录，标题、来源、收藏时间正确。单条批次可修复历史全零向量，正常记录不重复请求。改评分复用嵌入，转换后类型更新，取消可传播。主库删除失败时原向量仍在，成功后删除。迟到的嵌入不会覆盖新标题或复活已删除记录。 |
| V09、V17 搜索 | [MediaSearchCacheTests](../../NineKgTools.Tests/IntegrationTests/Library/MediaSearchCacheTests.cs) 通过不同作用域查询同一关键词。入库、改名、转换和删除后，已有结果和空结果都失效。旧查询无法回填新版本。标题、社团、创作者、标签、海报字节和高亮副本互不影响。独立修改标签、创作者和社团也会使旧结果失效。取消一项搜索不影响另一作用域。 |

**V14 写入中断与重启**　每个宿主单独使用一份迁移后的演示库副本，关闭真实站点、AI 和定时任务。只在临时副本中为删除旧音频行增加 SQLite 测试触发器。触发器在当前事务内扩大一张图片数据并延迟返回。观察到未提交的 WAL 写入超过 2 MiB，独立连接仍能读取旧音频及原图后，强制终止本次启动的测试子进程。

- Web Release 通过本地 Chromium 选择音频转小说，桌面端通过 Avalonia Headless 的真实详情窗口选择音频转游戏。两份库重新打开后，全部 43 张表的行内容各自与事务前一致。`integrity_check` 和 `foreign_key_check` 通过。
- 移除测试触发器并重启，原类型仍可打开。Web 再次确认后保留指定作者和收藏时间。另在重启前用等长错误数据替换临时缓存，重新读图与数据库原图一致。桌面端再次确认后读到游戏，旧音频行消失，收藏不变。

**覆盖边界**　两项中断演练使用临时测试程序，未纳入 CI。桌面使用 Linux 无界面环境，未测试 Windows 或 macOS 安装包。强制终止进程与正常关窗、物理断电属于不同场景。向量测试没有访问外部 API。搜索失效限定在同一进程，未验证多个宿主同时使用同一资料库。

### 阶段 C3 第四批分支验证

扫描与监控改动 `a4a0f4a`，五类媒体与关窗测试 `bd0f235`。在 Linux x64、.NET SDK 10.0.405 下运行 [Release 测试](README.md#测试)。所有媒体文件、缓存和数据库都在临时目录中。Web 和桌面各自使用演示库副本，未调用真实站点。

**测试结果**　UTC 全量 354 项通过、0 项失败、1 项跳过。跳过项为依赖真实 OpenAI 的向量匹配。上海、洛杉矶的 CI 回归子集各通过 100 项，Avalonia Headless 通过 12 项。Web 发布成功，仍有既有构建警告。EF 未发现模型变化，空库可应用原有两条迁移。

#### V14 扫描与监控

[BatchSchedulingTests.Discovery](../../NineKgTools.Tests/IntegrationTests/Library/BatchSchedulingTests.Discovery.cs) 使用实际文件事件、Hangfire 内存队列和模拟站点。可用以下命令单独运行。

```bash
dotnet test NineKgTools.Tests -c Release --filter 'FullyQualifiedName~WatcherAndFolderScan|FullyQualifiedName~Rescan_KeepsPendingSnapshot|FullyQualifiedName~CancelledWaiter|FullyQualifiedName~StoppingDuringReconciliation'
```

| 场景 | 修复前观察 | 修复后结果 |
|---|---|---|
| 监控启动后写入文件，立即扫描。保持第一个站点请求未返回，等文件稳定且两个识别任务都在运行后放行 | 开启和关闭自动入库时均调用站点两次 | 两种设置下各查询一次、保留一条来源。开启时一条正式媒体，关闭时一条待确认记录。父任务和两个单项任务均正常结束。 |
| 先打开待入库草稿，再扫描目录 | 自动入库开启时直接消耗候选，关闭时把原标题替换为站点标题 | 普通扫描与目录强制刷新均保留 ID、原始 JSON 和版本时间。未访问站点，原窗口仍可确认。 |

另测取消同一路径的等待者，第三个任务仍需等第一次写入结束。补扫启动后立即停止，再以带尾部分隔符的路径重启，旧监控不会投递任务，新监控可补交一次。释放监控服务后拒绝新注册，先前入队的任务仍由队列管理。

#### V10 五类媒体

| 入口 | 实际操作和检查 |
|---|---|
| [Core](../../NineKgTools.Tests/IntegrationTests/Library/IdentificationWorkflowTests.cs) | 指定模拟站点和作品 ID，分别识别音频、游戏、图片、文本和视频。从待入库 JSON 回读，改标题确认，再次编辑并重新读取。每种类型只调用一次站点，核对声优、平台、页数、作者、卷数、字数、集数和制作方等对应字段。 |
| [桌面](../../NineKgTools.Desktop.Tests/DesktopLifetimeTests.Media.cs) | 预热识别缓存并以仅缓存方式执行单项任务，逐类修改标题、批准、加入默认收藏。再用手动添加对话框创建第二条同类型作品。两条记录分别在详情窗口编辑、保存、关窗、重开。核对独立编号、标题、类型、专有字段、收藏及手动简介和来源。 |
| Web | 向临时演示库添加五条旧格式待确认记录和五条待识别来源。用本地 Chromium 在预览中改标题确认或手动选类型创建，进入详情改简介、保存并重新加载。十条记录均可按原编号重新打开。核对专有子表、来源状态、简介和外键，待确认路径另核对声优、平台、页数、卷数、字数和集数。 |

#### V14 正常关闭与重启

- 桌面详情窗口在 EF 事务即将提交时由测试拦截器暂停。关闭窗口后命令仍在执行，独立连接只能读到旧标题。放行提交后重新打开同一编号，显示新标题。
- 在 Web 演示库副本上，用本地 Chromium 将音频转为小说并选定作者。仅在临时库安装触发器，在删除旧类型行时向测试表写入 8 MiB 数据并延迟提交。观察到未提交 WAL 超过 2 MiB，独立连接仍读到原音频时向该测试进程发送 `SIGTERM`。监控先停止，进程正常退出，提交后的作者、收藏时间、类型及完整性检查均正确。
- 最初保留测试表重启时，结构校验按预期拒绝未知表。重新演练时在退出后移除临时触发器和测试表，保留已提交的业务数据。使用同一副本重启，原编号显示小说，作者、收藏时间和图片内容保持正确，`foreign_key_check` 无结果。

**覆盖边界**　站点匹配、桌面缓存和 Web 旧格式候选分层验证。浏览器与停机演练使用临时脚本，未纳入 CI。路径协调仅在同一宿主内生效，首次未匹配或失败时后续任务仍可重新查询。本轮未测多进程共享库、真实断开挂载及原生安装包。监控缓冲区溢出和保存期间应用退出见 [E3 的后续演练](#阶段-e3-监控恢复与桌面退出)。

### 阶段 E1 第一批分支验证

**V16 站点注册与策略**　Core `174b9aa`，Web、桌面及模拟站点 `76917c3`。环境为 Linux x64、.NET SDK 10.0.405、Release。测试使用临时配置、独立数据库和离线站点，未启用外部 AI。

| 验证 | 结果 |
|---|---|
| UTC 全量 | 370 通过，0 失败，1 跳过。跳过的是原有的 `TestVectorMatching_ShouldFindSimilarTags` |
| 上海、洛杉矶时区 | CI 选取的时间与数据库回归测试各 100 项通过 |
| Avalonia Headless | 13 项全部通过，含第四站点的窗口和入库测试 |
| EF Core | 未发现待迁移的模型变更。空库顺利应用原有两条迁移 |
| Web Release | 发布成功。正常构建仍有既有警告。以下两组浏览器检查均在本机回环地址运行 |

单独复测本阶段新增的测试可运行以下命令。

```bash
dotnet test NineKgTools.Tests -c Release --filter 'FullyQualifiedName~WebsiteRoutingTests'
dotnet test NineKgTools.Desktop.Tests -c Release -p:RuntimeIdentifiers=linux-x64 --filter 'FullyQualifiedName~FourthWebsite'
```

#### 路由与配置

[WebsiteRoutingTests](../../NineKgTools.Tests/IntegrationTests/Library/WebsiteRoutingTests.cs) 中先加入的四项在原实现上均失败。指定站点时仍访问其他站点，自动或直接查询未拦截无效 ID，混合模式对大小写不同的名称和映射匹配不一致，迟到结果仍被采用。上述四项及随后增加的用例共 16 项均通过。

- 旧 YAML 可读写，内置开关、Bangumi 密钥字段、Steam 语言和地区、DLsite 评分选项及优先级保持独立。配置副本中的修改不会提前作用到原对象。对扩展站点开关的查找忽略大小写。
- 同一站点至多按 ID 和按来源各查一次，命中后停止。未启用和分类不支持的站点有跳过记录。超时后即使站点吞掉取消异常并给出结果，也不写缓存。调用方取消则停止整个查询。
- 手动任务缺少所选站点 ID 时不能排队。通过直接查询入口单独传入站点和 ID 时，无需在选项中重复填写。

#### 第四个站点和双端检查

[ExampleWebsite](../../NineKgTools.Desktop.Tests/ExampleWebsite.cs) 仅支持音频，接受 `EA-` 加三位数字，默认关闭。[桌面用例](../../NineKgTools.Desktop.Tests/DesktopLifetimeTests.Websites.cs) 额外注册 `services.AddScoped<IWebsite, ExampleWebsite>()`。检查站点卡片、三个内置站点的专属控件、分类限制和 ID 提示。无效的单个 ID 和映射均被拦截。用有效映射识别、确认后按编号重读标题，禁用站点后原选项无法再访问它。优先级覆盖中失效的站点保留为不可用，避免自动放宽范围。

浏览器使用临时 Playwright 脚本和 Chromium，未纳入 CI。复测时关闭真实站点与 AI，使用演示库副本和临时音频来源。

1. 在独立的 Web 副本中加入同一份测试站点代码，并在共享服务注册之后追加同一行注册。进入 `/website`，检查四张卡片及三个内置设置对话框。开启扩展站点，拖入音频优先级并保存。刷新后仍已启用，YAML 中音频顺序为 `ExampleAudio`、`DLsite`。
2. 在 `/source/pending?tab=unidentified` 重新识别音频。选项中只显示已启用的模拟站点。输入无效值后保留输入并提示示例。改为 `EA-123` 后确认入库，按来源联查得到标题 `Example album EA-123`。`integrity_check` 返回 `ok`，`foreign_key_check` 无结果。
3. 单独发布未注册模拟站点的 Web 项目。检查 `/healthz`、三张内置卡片和各自的设置对话框。保存配置后没有 `website.extensions`。

**覆盖边界**　未验证真实站点、浏览器抓取、Windows 或 macOS 原生界面。超时依赖站点配合取消，无法保证同步阻塞的代码准时退出。后续逐站核对作品资料返回值和真实响应样本。配置回退步骤见[扩展站点开关](../reference/config.md#extensions)。

### 阶段 E1 第二批分支验证

**V05、V10、V16**　Steam 和第四个模拟站点迁移到作品资料接口的提交为 `3eeec43`，离线测试为 `e5846cb`。Linux x64，.NET SDK 10.0.405，Release。使用临时 SQLite 文件、手写的 Steam JSON 样本和本地 HTTP 消息处理器。测试不需要 Steam 账号或外部 AI。

| 验证 | 结果 |
|---|---|
| UTC 全量 | 393 项通过，0 失败，1 跳过。跳过项仍为依赖外部 OpenAI 的 `TestVectorMatching_ShouldFindSimilarTags` |
| 上海、洛杉矶时区 | 各通过 123 项，包括 CI 的 100 项时间与数据库回归和本批新增的 23 项 Steam 回归 |
| 桌面端 | Avalonia Headless 13 项通过。第四个测试站点改用新接口后，原有窗口、ID 映射、确认入库和禁用检查均通过 |
| Web | 正式项目 Release 发布成功，仍有既有警告。另用隔离副本运行下方 Chromium 检查 |
| EF Core | 未发现待迁移的模型变更。空库可应用原有两条迁移 |

#### Steam 离线用例

从仓库根目录执行以下命令。测试保留真实的 `SteamService`、关键词提取、候选评分、标签查找、识别路由和缓存，只替换测试宿主的 HTTP 客户端。

```bash
dotnet test NineKgTools.Tests -c Release --filter 'FullyQualifiedName~SteamWebsiteTests'
```

[SteamWebsiteTests](../../NineKgTools.Tests/IntegrationTests/Library/SteamWebsiteTests.cs) 首先在旧代码上运行四个用例。按 ID 读取正常游戏字段通过。其余三项分别复现未开启任务诊断时搜索结果缺失 AppID、请求中途切换语言地区后缓存串用、详情编号错误时仍接受结果。后续测试又复现了清空缓存后旧请求回填、缺少 `success` 时被判定为未匹配。修复后 23 项均通过。

- **搜索与诊断**　核对重复候选去重、相似度过滤、选中项与得分、按 AppID 命中缓存、混合模式保留失败记录并回退。调用方取消会传给 HTTP，不重试下一站。
- **详情与缓存**　覆盖中文、日文、英文日期和配置空值，核对 `00730` 和 `730` 共用缓存、强制刷新只影响当前地区和语言、清空后迟到的响应不能回填。合法的负响应和非游戏条目返回未匹配，损坏响应、错误编号和空游戏名返回站点错误。
- **预览与入库**　第一次识别后修改标题、社团和标签，再用另一个来源仅从缓存读取。待确认 JSON 保留 `GameMedia` 格式，未写入作品资料对象的 `ExternalId` 和 `Locale`。批准后重新读取平台、社团、标签、来源和 `SteamAppId`。直接调用旧接口且未提供来源时，预览不带虚构的文件路径。

#### Web 浏览器复测

隔离副本使用演示库副本和临时音频、游戏来源，关闭定时任务、AI 及真实外站访问。只替换 `HttpService` 的客户端，保留内置 Steam 注册，详情使用同一份手写样本并去掉远程图片和官网。临时 Playwright 脚本未加入 CI。

1. 进入 `/website`，只启用 Steam 并保存。打开 `/source/pending?tab=unidentified`，为临时游戏来源 `Orbit.exe` 选择重新识别。
2. 选 Steam 和手动模式。错误 ID 保留在表单中并显示示例。更正为 `730` 后，预览标题为 `Orbit`。确认入库，消息处理器只收到一次请求，参数为 `appids=730&cc=us&l=schinese`。
3. 按来源编号联查 `MediaSources`、`Medias` 和 `Games`。核对 Windows、Linux 两个平台及 `Infos` 中的 AppID、开发商、发行商和 Metacritic 分数。`integrity_check` 返回 `ok`，`foreign_key_check` 无结果。

**覆盖边界**　以上实验未连接真实 Steam，不覆盖上游响应变化、地区限制或线上图片下载。桌面窗口使用第四个模拟站点验证通用流程，尚未在 Windows 和 macOS 原生客户端实测 Steam。未迁移的站点继续走旧接口，仍可能在内部把网络异常转换为空结果。

### 阶段 E1 第三批分支验证

**V05、V10、V16**　Bangumi 迁移及与 Steam 共用的处理逻辑见 `bdf915b`，离线回归用例见 `fd6afe2`。环境为 Linux x64、.NET SDK 10.0.405、Release。使用临时 SQLite 数据库和手写 JSON 样本。

| 验证 | 结果 |
|---|---|
| UTC 全量 | 416 项通过，0 失败。原有 `TestVectorMatching_ShouldFindSimilarTags` 依赖外部 OpenAI，仍跳过 1 项 |
| 上海、洛杉矶时区 | 各通过 146 项，包含 CI 的 100 项时间与数据库用例、23 项 Steam 和 23 项 Bangumi 用例 |
| 站点与路由 | Bangumi、Steam 和路由测试合跑 62 项通过，已计入全量 |
| 桌面端 | Avalonia Headless 13 项通过，覆盖通用站点设置和识别流程。另在隔离副本中通过 1 项 Bangumi 窗口检查 |
| Web | 正式项目 Release 发布成功，仍有既有警告。另在隔离副本完成 Chromium 验收 |
| EF Core | 模型无待迁移变更。空库可应用原有两条迁移 |

#### Bangumi 离线用例

从仓库根目录运行以下命令。[离线 HTTP 客户端](../../NineKgTools.Tests/IntegrationTests/Library/OfflineWebsiteHttp.cs)只在测试容器中替代网络传输。站点解析、路由、评分、缓存、预览、暂存与确认入库均调用生产代码。

```bash
dotnet test NineKgTools.Tests -c Release --filter 'FullyQualifiedName~BangumiWebsiteTests|FullyQualifiedName~SteamWebsiteTests|FullyQualifiedName~WebsiteRoutingTests'
```

[BangumiWebsiteTests](../../NineKgTools.Tests/IntegrationTests/Library/BangumiWebsiteTests.cs) 的首批 7 项在 `c7228c5` 上只有动画基础资料和集数通过。另 6 项复现了漫画搜索漏选、条目编号不符仍命中、人物多重职责丢失，以及游戏、漫画、小说的专有字段读取错误。修复后扩展到 23 项，全部通过。

- **书籍查找**　让同一小说重复出现且分数高于漫画。图片来源先查小说详情，再选择漫画。核对小说详情只请求一次，未查其人物，缓存和诊断最终选择均指向漫画。
- **身份与异常**　核对条目与人物编号、损坏的响应、缺失的列表、空结果、相似度过滤及不支持的条目类型。加载人物时取消，后续人员和角色请求停止，缓存保持为空。
- **字段和职责**　混合字符串、数字、数组、重复键和带 `v` 的对象。用同一人物兼任导演、编剧及配音，核对各自职责和配音署名，人物详情只请求一次。未知职业不影响作品名单中的职责。
- **确认与重读**　四类作品均先修改首次预览，再换来源、给 ID 增加前导零并仅查缓存。核对独立预览、待入库 JSON、批准后来源和各类专有字段。暂存、确认和重新打开不增加网络请求。

#### Web 手动识别验收

在临时 Web 项目副本中替换 `HttpService` 的客户端，使用演示库副本与本地 Chromium。关闭 AI 和定时任务，屏蔽外部请求。以下步骤使用临时 Playwright 脚本，未加入 CI。

1. 在 `/website` 只启用 Bangumi 并保存。在 `/source/pending?tab=unidentified` 为临时来源 `Orbit.exe` 选择重新识别。
2. 选择手动模式，输入错误 ID。确认显示校验提示且保留输入，再改为带首尾空格的 `22905`。核对预览标题 `Orbit` 并确认入库。
3. 离线处理器共收到条目、人员名单、两份人物详情和角色名单五次请求。原画和配音共用同一人物编号。库中来源关联正确，游戏平台为 `Windows` 与 `Linux`，发行商为 `Publisher A`。SQLite 外键检查无异常，完整性检查返回 `ok`。

#### 桌面手动识别验收

在桌面测试项目临时副本中使用相同的离线游戏样本和正式桌面项目。Avalonia Headless 打开首次引导第三步，核对令牌可选提示。启用 Bangumi 后打开识别选项窗口，验证示例编号、无效输入和带空格及前导零的 `0022905`。通过窗口生成的选项获取作品资料，核对编号为 `22905`，再调用确认服务入库。重新打开后，平台、发行商、开发方、原画与配音署名均与样本一致。这项临时检查未加入 CI。

**覆盖边界**　未使用真实 Bangumi 账号或访问线上接口，未验证访问权限、限流、真实图片下载和原生桌面客户端的 Bangumi 操作。样本只覆盖已列出的响应格式。书籍详情缺少漫画标记时仍归为小说，动画沿用现有分类。音乐与三次元条目暂不支持。

### 阶段 E1 第四批分支验证

**V05、V10、V16**　DLsite 资料接口及 HTML 解析迁移见 `69d9aa1`，离线回归见 `9a8f4ea`。最后一个内置站点完成迁移后，旧 `IWebsite` 的两个异步重载仍可使用，移除的 HTML 接口与替代入口见[DLsite 作品识别](../architecture/media-identification-flow.md#dlsite-作品识别)。环境为 Linux x64、.NET SDK 10.0.405、Release。

| 验证 | 结果 |
|---|---|
| UTC 全量 | 453 项通过，0 失败。原有 `TestVectorMatching_ShouldFindSimilarTags` 依赖外部 OpenAI，仍跳过 1 项 |
| 上海和洛杉矶时区 | 各通过 183 项，包括 CI 的 100 项时间与数据库用例和 83 项内置站点用例 |
| 站点与路由 | DLsite 37 项、Steam 23 项、Bangumi 23 项、路由 16 项，共 99 项通过，已计入全量 |
| 桌面端 | Avalonia Headless 13 项通过，另在临时副本中完成 1 项 DLsite 窗口检查 |
| Web | 正式项目 Release 发布成功，仍有既有警告。临时副本通过本地 Chromium 验收 |
| EF Core | 无待迁移的模型变更，空库应用原有两条迁移成功 |

首次洛杉矶回归有 1 项 Steam 取消测试失败。HTTP 等待结束时会释放额外注册的回调，回调与取消通知存在竞争。`b88c9ba` 改为直接检查 HTTP 处理器收到的令牌，保留原有的异常、诊断、不写缓存及不换站断言。未改动 Steam 生产代码。修正后该用例在洛杉矶时区单独连续通过 5 次，站点与路由、UTC 全量和两个时区的回归也均通过。

#### DLsite 离线用例

[DLsiteWebsiteTests](../../NineKgTools.Tests/IntegrationTests/Library/DLsiteWebsiteTests.cs) 通过测试项目将[归档页面](../../NineKgTools.Core/Core/Services/Websites/DLsite/html-examples)复制到测试输出目录。只在测试宿主替换 HTTP 处理器，保留生产站点、分词、评分、标签、缓存和 SQLite 读写。从仓库根目录运行以下命令。

```bash
dotnet test NineKgTools.Tests -c Release --filter 'FullyQualifiedName~DLsiteWebsiteTests|FullyQualifiedName~SteamWebsiteTests|FullyQualifiedName~BangumiWebsiteTests|FullyQualifiedName~WebsiteRoutingTests'
```

在 `237b82c` 上运行首批 8 项，只有使用“作品形式”和“发售日”的视频样本通过。四份归档页均使用“作品类型”和“贩卖日”。另外三项失败分别涉及小写编号、首个分区无结果时漏查图书和错误编号仍被接受。

- **字段与职责**　音频样本含重复页面，声优和样图均只保留一份。漫画从 `work_maker` 读到两位作者，从 `work_outline` 读到 204 页。两份游戏分别识别为模拟与角色扮演，后者包含 10 位插画师和 15 位声优。视频补测制作方、导演、编剧、配音、插画和本地标签。
- **查询与诊断**　直查、文件名提取和搜索都核对编号。覆盖前导零、过长数字、重复和跨站链接、候选分类不符、404、503、损坏响应、混合模式回退和用户取消。未通过详情核对的候选不写缓存。
- **来源与保存**　四类作品分别更换来源，仅从缓存读取、暂存、确认并重新打开，检查专有字段和职责。图片与视频分别用 2 个和 3 个文件的目录读取同一作品，预览随来源变化，未绑定来源的缓存副本数量保持为零。

#### 双端离线验收

在两个独立临时副本中使用相同的游戏 HTML、演示库副本和本地文件 `Orbit.exe`。关闭 Selenium 评分和外部 AI。临时脚本未加入 CI。

1. Web 的 `/website` 仅启用 DLsite。通过 `/source/pending?tab=unidentified` 选择重新识别，手动输入错误编号并检查输入仍在。更正为带空格的 `rj01081508` 后确认入库。只收到一次 `/maniax/work/=/product_id/RJ01081508.html?locale=zh-CN` 请求。平台为 Windows 和 Linux，来源关联正确，SQLite 外键和完整性检查通过。
2. 桌面识别选项窗口显示正确的示例并拦截错误编号。用窗口生成的选项识别并调用确认服务。重新打开后编号对应的游戏标题、社团、原画、声优、平台和发售日期均与样本一致。

**覆盖边界**　未连接在线 DLsite，未实际启动 Selenium 抓取动态评分或下载远程图片。样本未覆盖所有语言和页面变体。桌面测试使用 Linux 无头窗口，未测试 Windows 和 macOS 原生安装包。

### 接口清理分支验证

本批直接迁移仓库内的调用方，删除站点、识别缓存、草稿写入、批次和定时任务的旧接口。外部扩展迁移见[站点接入](README.md#接入识别站点)和[任务接口](../architecture/task-management-system.md#接口体系)。

| 范围 | 验证结果 |
|---|---|
| Release 全量 | UTC 下通过 465 项，跳过 1 项需要 OpenAI 的 `TestVectorMatching_ShouldFindSimilarTags`。没有使用真实密钥 |
| 站点与时区 | Asia/Shanghai、America/Los_Angeles 各通过 207 项，含 CI 时区集、三个站点、路由、定时任务和分类筛选 |
| [站点路由](../../NineKgTools.Tests/IntegrationTests/Library/WebsiteRoutingTests.cs) | 错站、漏号、串号、非法 ID 均不缓存。扩展站点支持规范化 ID 和运行期间调整优先级 |
| [调度](../../NineKgTools.Tests/IntegrationTests/Library/BatchSchedulingTests.cs)与[定时任务](../../NineKgTools.Tests/IntegrationTests/Library/ScheduledTaskTests.cs) | 批次取消分别统计失败和取消。手动触发的定时任务每次创建独立实例，执行后异步释放，参数字典彼此隔离 |
| 媒体与数据库 | 五类媒体从作品资料生成独立预览。单选、多选和仅顶层分类在临时 SQLite 中验证。EF 无待生成的模型变更，空库迁移到最新版本 |
| Web 与桌面 | Web Release 发布成功。Linux x64 的 Avalonia Headless 测试通过 13 项 |

在隔离副本中以离线响应替代外站 HTTP。Chromium 检查站点配置、拦截无效编号、DLsite 直查、确认入库、平台字段、SQLite 完整性和外键，还打开定时任务页并验证音频分类多选和重置。桌面端另跑一次 DLsite 离线识别与确认。以上检查未访问真实站点，未运行 Selenium 评分和原生桌面安装包。

### 阶段 E2 搜索与向量恢复

实现提交 `f9eb687`。旧版首次运行 6 项新用例均失败。连接中断、超时、全零及维度错误仍被标记为启用语义搜索，跨类型查询漏掉匹配标签，相同向量被记为 0 分。直接检查临时库的 `vec0` 表，确认使用 `distance_metric=cosine`，相同向量和正交向量的原始返回值依次为 0 和 1。修复后按 `1 - 距离` 计算相似度。

| 检查 | 实测结果 |
|---|---|
| UTC Release 全量 | `NineKgTools.Tests` 通过 479 项，0 失败，0 跳过。搜索、缓存、向量和标签匹配相关 36 项包含在内 |
| 时区回归 | CI 时间用例加上述 36 项，在 `Asia/Shanghai` 和 `America/Los_Angeles` 下各通过 126 项 |
| [搜索恢复](../../NineKgTools.Tests/IntegrationTests/Library/SearchRecoveryTests.cs) | 回环端点模拟断连、超时和无效向量。保留文本结果和高亮，恢复后同词可重试。核对分类、标签交并、评分、数量限制、稳定排序、请求参数快照、并发与排队取消、映射只读、补建后清除空结果 |
| [向量近邻](../../NineKgTools.Tests/IntegrationTests/Vector/VectorDatabaseTests.cs) | 原先依赖外部密钥的跳过项改用 5 组固定向量，要求每组都以向量方式匹配到预期标签，且相似度为 1。向量库、标签读取和匹配逻辑均走生产实现 |
| [Linux x64 桌面端](../../NineKgTools.Desktop.Tests/DesktopLifetimeTests.cs) | Avalonia Headless 通过 14 项，0 失败，0 跳过。向量端点拒绝连接时核对快速搜索与结果页的关键词命中和提示，关闭语义开关后恢复普通结果 |
| Web Release 发布包 | 在两个隔离的演示库副本上运行本地 Chromium。故障查询核对分类、标签交集、评分、上限、空结果和开关切换。输入框快速换词、关键词高亮和回车跳转通过。另用 25 条匹配记录核对两页分别展示 24 条和 1 条，前后翻页不重复查询。修复预渲染重复请求后，直接打开结果页只记录一次向量故障 |
| SQLite 与演示库 | EF Core 模型无待迁移变更，新临时库应用两条迁移成功。演示库生成器写入另一份临时数据库，得到 375 个标签、25 条媒体 |

复跑命令见[搜索测试](search-system.md#验证)。Web 浏览器检查使用临时脚本，未纳入 CI。测试没有调用真实厂商 API，未衡量真实模型的检索质量。构建仍有已有警告。跨进程失效和孤立向量清理的后续结果见[本阶段补测](#阶段-e2-跨进程缓存与孤立向量)。

### 阶段 E2 图片归属与回收

实现提交 `b22a7fa`。在改动前，首批 6 个用例全部失败。同名图片误合并，附图与封面共用一条记录，删除附图所属作品时触发外键错误。清理任务还会删除用户原图，或在数据库拒绝删除后留下缺失文件。后续补测发现，只剩摘要的记录无法通过重新上传恢复，直接修改草稿字节会把缓存扩展名带到公开地址。这两项也已修复。

| 检查 | 实测结果 |
|---|---|
| UTC Release 全量 | `NineKgTools.Tests` 通过 494 项，0 失败，0 跳过。下列 15 项新测试已计入全量 |
| [图片归属](../../NineKgTools.Tests/IntegrationTests/Library/ImageOwnershipTests.cs) | 15 项覆盖同名不同图、不同远端地址、封面与两类头像共享、附图独立、旧库交叉引用、替换原图、改名保留已有记录、删除回滚、缺失元数据、过期与取消。Linux 上验证了链接目录不会被写入或清理 |
| [离线恢复](../../NineKgTools.Tests/IntegrationTests/Library/ImageRecoveryTests.cs) | 4 项覆盖不可写目录、缓存引用更新失败、同长度损坏时并发读取、禁止联网的重扫和用户原图保留 |
| [数据库](../../NineKgTools.Tests/IntegrationTests/Library/DatabaseCompatibilityTests.cs) | 4 万条归属记录和 1 条孤立记录，清理后仅移除孤立记录。EF Core 无模型变更，新临时 SQLite 库应用现有两条迁移成功 |
| 时区与桌面端 | CI 时间用例加图片、媒体写入、事务、数据库及搜索缓存用例，在 `Asia/Shanghai` 和 `America/Los_Angeles` 各通过 134 项。Linux x64 Avalonia Headless 通过 14 项 |
| Web Release 发布包 | 在演示库副本上通过 HTTP 依次上传 16、32、16 像素的 PNG，均使用 `cover.png`。前两次返回不同地址，第三次复用第一个地址。三次读回内容与 MIME 类型均正确。数据库中的尺寸、摘要目录和文件存在性符合预期，`foreign_key_check` 无结果 |

复跑命令见[开发者指南](README.md)。测试仅使用临时目录和独立数据库，Web 接口检查使用临时脚本。未在浏览器中逐项操作选图、取消和保存，也未模拟 Windows 目录联接、真实挂载中断或两台机器同时回收文件。构建仍有已有警告。旧缓存路径只供读取，未对其进行批量删除或迁移。

### 阶段 E2 跨进程缓存与孤立向量

实现提交 `28b307f` 和 `66ed827`。旧实现上的首批 5 项用例全部失败。独立连接提交改名后仍能搜到旧标题，另一向量存储实例补建索引后仍返回空结果。两类同步都忽略清理开关，并允许单一媒体类型筛选和全库清理同时启用。

| 检查 | 实测结果 |
|---|---|
| UTC Release 全量 | `NineKgTools.Tests` 通过 504 项，0 失败，0 跳过。其中[搜索与向量相关的 46 项](search-system.md#验证)包含本轮新增的 10 项 |
| [搜索快照](../../NineKgTools.Tests/IntegrationTests/Library/MediaSearchCacheTests.cs)与[向量修复](../../NineKgTools.Tests/IntegrationTests/Library/SearchRecoveryTests.cs) | 独立连接提交、回滚和删除，主库文件不可用后恢复，迟到结果，外部向量更新及关键词缓存隔离均通过。版本不可读时不会新建空库 |
| 两个独立 .NET 进程 | 一端持有原来的搜索服务，另一端手动入库、改名并补建向量。依次验证空结果变为命中、旧名称失效、新名称命中及语义命中恢复。写入端未启用 AI，删除作品后留下孤立向量。读取端重新查询得到空结果。再由读取端执行清理，确认孤立记录和近邻命中均消失 |
| [向量回收](../../NineKgTools.Tests/IntegrationTests/Library/VectorCleanupTests.cs) | 真实 SQLite 与 sqlite-vec 分批处理，每批 1 条。验证两类向量独立回收、重复运行、未知键、归属不符、主库表不可读、同步失败后重试、未提交事务、取消和参数校验。通过事务拦截器在候选初筛后、复核前插入相同编号的媒体，确认刚写入的向量得到保留 |
| 时区与宿主 | CI 时间用例加上述 46 项，在 `Asia/Shanghai` 和 `America/Los_Angeles` 各通过 136 项。Web Release 发布成功，Linux x64 Avalonia Headless 通过 14 项 |
| 数据库 | EF Core 模型无待迁移变更，在新临时库应用已有两条迁移成功。连接字符串中带分号的向量库路径测试通过。新库、双进程测试的主库与向量库均通过 `integrity_check`，`foreign_key_check` 均无结果 |

双进程检查使用临时脚本和回环嵌入端点，两个进程复用 Core 服务，未实际同时操作 Web 与桌面界面。测试覆盖同机 SQLite 文件，未测试跨机器挂载、运行中替换数据库文件或断电。主库和向量库分别提交，清理中断后可重跑。构建仍有既有警告。

### 阶段 E3 配置与部署

对应 `617b49c`、`6e16ae6`、`20f2129`。验证使用 Linux x64、.NET SDK 10.0.405、运行时与 EF Core 10.0.16。Avalonia 12.0.2 和 FluentAvaloniaUI 3.0.0-preview2 沿用当前桌面依赖。两个宿主共用 Hangfire 1.8.20 和 MemoryStorage 1.8.1.2。测试使用临时数据库、临时账户与空媒体目录。

| 范围 | 验证结果 |
|---|---|
| 主测试与桌面端 | Release 主测试 514 项、Avalonia Headless 14 项通过。桌面端 `runtimeconfig.json` 只要求 `Microsoft.NETCore.App`，Web 通过共享框架获得 MVC 与 Identity。 |
| V15 配置 | [ConfigStoreTests](../../NineKgTools.Tests/Services/Configs/ConfigStoreTests.cs) 覆盖并发首次启动、独立目录、缺一文件、保留自定义内容、无效配置、只读替换失败与临时文件清理、重置备份及深复制。旧 `hangfire_path` 会被拒绝。Linux 发布版拒绝该配置时，主库与配置字节不变。 |
| V15 迁移与重启 | EF 无待生成的模型变更。两条迁移在新 SQLite 库执行成功。发布版空目录启动后 `/healthz` 正常，标签 375 个、用户 1 个。换用新生成的演示库副本后 25 条媒体、18 条收藏关联、4 条待入库记录、375 个标签均保留。SQLite 完整性检查通过。 |
| V15 HTTP | [宿主检查](../../scripts/publish/smoke-hosts.sh) 实测错误密码、登录、当前用户、五个页面返回 200、修改用户名与密码、原密码失效、退出后返回 401。匿名图片读写均被拒绝，登录后上传的 PNG 与读回数据逐字节一致。额外用临时程序覆盖无上下文、远端、回环与代理头等 8 种本机操作判定。 |
| V15 Windows Web 便携包 | Linux 分别用 Bash 和 PowerShell 7.6.0 交叉发布 `win-x64` 自包含 ReadyToRun 包。已有输出目录时两者都拒绝覆盖，原文件保留。两份 ZIP 通过完整性检查，排除目录项后文件清单一致，均有入口 EXE 且没有 YAML、数据库、日志或缓存目录。尚未在 Windows 上启动。 |
| V17 容器 | Docker 构建上下文的 `Config` 仅有两个模板。用该上下文按 Dockerfile 参数发布 Linux ReadyToRun。将发布文件与本机 .NET 10 运行时装入临时镜像，使用 [Compose 检查](../../scripts/publish/smoke-docker.sh) 两轮验证。非 root 用户在空挂载首次启动和重建后均通过 `/healthz`。自定义文件 SHA-256 不变，单独移除任一文件可补齐，空目录只读时进程非零退出并提示权限。 |

**复核命令**　在仓库根还原并构建两个 Release 宿主后执行。最后两条需要可访问的微软镜像源与 Docker 引擎。

```bash
dotnet test NineKgTools.Tests -c Release
dotnet test NineKgTools.Desktop.Tests -c Release -p:RuntimeIdentifiers=linux-x64
bash scripts/publish/smoke-hosts.sh
docker buildx build --load --platform linux/amd64 -t ninekg:verify .
bash scripts/publish/smoke-docker.sh ninekg:verify
```

**覆盖边界**　微软容器仓库的镜像元数据请求两次返回 HTTP 403，未在此环境执行官方基础镜像中的安装与完整多阶段构建。正式镜像在 [Docker 发布工作流](../../.github/workflows/docker.yml) 推送前执行同一冒烟检查。HTTP 路由检查只验证响应和会话，没有操作浏览器界面。原生安装器、跨版本恢复、macOS/Windows 运行和真实挂载故障仍待单独验证。

### 阶段 E3 图片解码与桌面背景

对应 `839b455`，以 `f6899fc` 为对照。在 Linux x64 上使用 .NET SDK 10.0.405 验证。Release 下主测试项目 523 项、桌面端 20 项全部通过，均无跳过。宿主检查通过登录、页面访问、图片上传与逐字节下载、退出和桌面运行时检查。Core、桌面端和演示工具共用 SkiaSharp 3.119.4。移除 Core 的背景渲染入口，桌面直接接收 Avalonia 位图。已有图片内容和数据库结构保持不变。

| 检查 | 验证结果 |
|---|---|
| NuGet 审计 | 用同一组 CI 规则还原对照版本的 Core，因 ImageSharp 3.1.11 触发 2 条 NU1902 和 4 条 NU1903。替换后对 Core、Web、桌面端、两个测试项目和 SeedDemoDb 分别查询 NuGet.org，直接和传递依赖均未命中已知公告。 |
| 图片入库与恢复 | JPEG、PNG、WebP、GIF 和 BMP 按内容读取尺寸。新增两项回归分别复现本地可读原图、重复上传旧记录时 47×29 被保存为 0×0 的问题，修复后核对数据库尺寸、原图字节和复用的 ID。回环 HTTP 下载 WebP 后断开服务仍可读。无法识别的文件保留原始字节，尺寸为零。 |
| 桌面背景 | 用 Avalonia Headless 从最终位图读取像素，检查横图、竖图和小图的比例、边缘与模糊过渡。覆盖同时请求、失效后重新加载、解码失败、按像素预算驱逐和驱逐后继续显示。 |
| 演示库 | 写入临时 SQLite，用 ImageMagick 独立确认 25 张 JPEG 均为 600×800，共 5 种图像内容。逐张核对 SHA-256 与数据库摘要。仓库中的演示库未改写。 |
| 发布 | Linux x64 发布物包含 `libSkiaSharp.so`，`ldd` 可解析 `libfontconfig.so.1`。Windows x64 便携包通过 ZIP 完整性检查，包含 Web 可执行文件和 `libSkiaSharp.dll`，未混入 Linux 原生库、ImageSharp 或运行数据。 |
| 容器 | 用本机 .NET 运行时、系统库和 Linux 发布物构建临时镜像。执行[容器冒烟检查](../../scripts/publish/smoke-docker.sh)，登录并上传 PNG 后停机，直接查询 SQLite 确认尺寸为 1×1，同时复测挂载、重建和只读目录。 |

**复核方法**　执行上节两组测试、宿主和容器检查。完成还原后，可在 Bash 中逐项目查询最新公告并生成独立的演示库。

```bash
for project in NineKgTools.Core NineKgTools.Web NineKgTools.Desktop NineKgTools.Tests NineKgTools.Desktop.Tests scripts/seed/SeedDemoDb
do
    dotnet package list --project "$project/${project##*/}.csproj" --include-transitive --vulnerable --source https://api.nuget.org/v3/index.json --no-restore
done
dotnet run --project scripts/seed/SeedDemoDb -c Release -- --output "$(mktemp -d)/demo.db"
bash scripts/publish/build-windows.sh --zip
```

**覆盖边界**　NuGet 审计反映查询时的公告。微软容器仓库两次返回 HTTP 403，正式 Dockerfile 的基础镜像拉取、安装依赖和多阶段构建仍待验证。Windows 仅检查跨平台发布包，尚未在 Windows 和 macOS 上运行或执行原生安装升级。桌面背景的像素预算只约束缓存，不代表整个进程的内存上限。

### 阶段 E3 监控恢复与桌面退出

监控恢复对应 `9fba11c`，桌面退出对应 `d9fc3b2`。在 Linux x64 上使用 .NET SDK 10.0.405、临时文件夹和 SQLite 副本。Release 全量测试通过主项目 525 项、桌面端 24 项，均无跳过。Web 宿主和桌面运行时检查通过。普通回归由[调度测试](../../NineKgTools.Tests/IntegrationTests/Library/BatchSchedulingTests.Discovery.cs)和[桌面退出测试](../../NineKgTools.Desktop.Tests/DesktopLifetimeTests.Shutdown.cs)覆盖。系统队列溢出、跨文件系统切换和完整应用退出使用独立测试进程，未放入常规 CI。

| 场景 | 观察结果 |
|---|---|
| 根目录消失 | 原实现只补扫一次，目录恢复后等待 16 秒仍未发现新增文件。现有注册在根目录不可用时进入恢复状态。并发请求补扫后可在重试期间停止，相同路径可重新注册。旧任务编号不能取消新任务。 |
| 快速替换目录 | 只检查路径存在性时，原目录移走后立即同名重建，等待 22 秒仍没有提交。加入目录身份检查后，补扫只提交遗漏的新文件，随后添加的文件由新监听器提交。原作品的收藏关联保留。 |
| Linux 通知队列溢出 | 仅暂停隔离测试进程，在临时目录反复创建、删除同一文件，超过本机 16,384 条 inotify 队列上限，再写入一个媒体文件。恢复进程后捕获 `InternalBufferOverflowException`。遗漏的媒体和重连后新建的媒体分别提交一次。未改系统队列配置。 |
| 跨文件系统切换 | 保持监控路径不变，将符号链接从 tmpfs 切到工作区文件系统，确认设备号改变。补交遗漏文件和后续新增文件，跳过已有来源，收藏保持原关联。 |
| 保存成功和失败 | 在 EF 事务提交前暂停，其他连接只能读到旧标题。成功后只执行一次退出。注入提交异常后取消退出，保留编辑器和原数据库内容，修正重试后保存成功。另测两个并发写入、等待期间拒绝新写入以及批量部分失败。 |
| 完整桌面生命周期 | 三个独立进程分别启动 Avalonia Headless 和 `ClassicDesktopStyleApplicationLifetime`。事务暂停时分别触发主窗关闭、`TryShutdown` 和托盘共用的 `RequestExit`。此时主窗、详情窗均保持打开，放行事务后主窗关闭且应用循环返回。释放服务和连接池后只读重开数据库，新标题正确，`integrity_check` 返回 `ok`，`foreign_key_check` 无结果。 |

**边界**　隔离挂载命名空间中的绑定挂载与 tmpfs 挂载均被系统拒绝。符号链接切换覆盖了目录指向不同设备的情况，仍需在可用环境验证盘符掉线、真实卸载、网络文件系统阻塞和恢复。Headless 演练未点击系统托盘或安装更新，未覆盖强制结束进程或断电。退出等待范围见[桌面端设计](desktop-design.md#关闭主窗和退出应用)。

### 预发布验收与恢复演练

候选为 `0.3.0-preview.1`。应用最后一次修改是 `46bc603`，此后的提交只更新发布和验证流程及说明。下表各任务按路径触发，已核对存储与性能任务使用的 Core 和主测试项目与候选一致。全部使用隔离目录和演示数据，未推送镜像或创建版本标签。

| 场景 | 本轮证据 |
|---|---|
| [四平台测试](https://github.com/hphphp123321/NineKgTools/actions/runs/50788051711) | Windows x64、Linux x64、macOS x64 和 arm64 各通过主项目 667 项、桌面 31 项，无失败或跳过。包括迁移锁竞争后释放连接、监控根目录替换、IPC 冷启动、图片加载期间退出。 |
| [真实 SMB 3.1.1 挂载](https://github.com/hphphp123321/NineKgTools/actions/runs/50784966764) | Linux CIFS 客户端卸载 Samba 共享，原挂载点只剩 README。相同作品的另一个来源在自动入库、手动批准时均不能接管旧记录。重新挂载后可读原文件，重扫得到原 ID，手工编辑、入口和待确认内容保留，无站点请求。 |
| 监控与编辑冲突 | Linux 隔离进程触发 16,384 条上限的 inotify 队列溢出，补扫遗漏文件和后续新文件各提交一次，收藏不变。两个独立 Chromium 会话提交同一媒体，后提交者收到冲突并保留输入，数据库保持首次提交。 |
| [正式 Dockerfile 和便携包](https://github.com/hphphp123321/NineKgTools/actions/runs/50789601404) | Linux amd64 非 root 启动、健康检查、登录、PNG 上传、重建保留配置、模板补齐与只读空挂载拒绝。Windows Web ZIP 解包后两次启动、登录，单文件桌面 ZIP 启动两次并转发命令、正常退出。 |
| [桌面安装与恢复](https://github.com/hphphp123321/NineKgTools/actions/runs/50789601404) | Windows MSI 和两种 Mac PKG 均验证旧版 0.2.2 安装包的 SHA-256、原生覆盖升级、两次启动及 IPC、保留升级现场、恢复原配置和旧库、重装旧版。确认原主程序集逐字节还原，旧程序可启动，旧表结构与数据一致。 |
| Linux 桌面 | 普通版、单文件便携版及 AppImage 解包运行各通过两轮。FUSE 直接挂载在当前环境被拒绝。 |
| 标签 | `bash scripts/verify/release-tags.sh` 验证 Web、桌面分类。本地用 docker/metadata-action 模拟 `web-v0.3.0-preview.1` 和 `web-v0.3.0-rc.2`，仅生成完整预发布号与短 SHA。稳定版本才自动生成 `latest` 及大版本、次版本别名。 |

**安装验收不能只看安装器退出码。** [首次 MSI 升级](https://github.com/hphphp123321/NineKgTools/actions/runs/50786808097/job/156726822980) 后启动缺少 Hosting.Abstractions。桌面移除 ASP.NET Core 依赖后有 9 个 DLL 版本降低。[修复](https://github.com/hphphp123321/NineKgTools/commit/46bc603) 只在桌面项目明确 Hosting.Abstractions、Http 和 AI.Abstractions 的版本。安装后逐一核对候选目录的顶层 DLL，Windows 280 个，两种 Mac 各 261 个。

**升级前**　停服并完整备份。旧版默认配置中的 `database.hangfire_path` 会被拒绝，安装器可能自动启动应用，须在安装前从工作副本移除此行并保留 `database.path`。详见[升级指南](../user-guide/15-upgrade.md)。演练验证拒绝时数据库主文件及原配置未被改写，改配置后保留 25 条媒体、18 条收藏关系、4 条待确认、8 条来源及手工修改，完整性和外键检查通过。

**性能复测**　[首次对照](https://github.com/hphphp123321/NineKgTools/actions/runs/50786497515) 与 [按 global.json 选用 SDK 的对照](https://github.com/hphphp123321/NineKgTools/actions/runs/50790088537) 使用相同探针，分别在同一台托管机交替运行基线 `b61c12c` 和候选。每轮各版本 4 个独立进程，共执行 72,000 次已入库任务、8,480 次计时查询。Intel 与 AMD 主机上稳定重扫吞吐分别下降 1.38% 和 1.40%，八对中候选均略慢。默认池化收藏查询 P95 分别增加 0.018 和 0.006 ms，峰值工作集增幅均小于 1%。未稳定重现超过 15% 的退化。

本地分段测试观察到分层编译、宿主 CPU 竞争、非池化测量及 GC 暂停影响尾延迟。另用项目 SQLite 3.54.0 对照新旧来源 SQL，[来源查询](../../NineKgTools.Core/Core/Services/Source/SourceService.cs) 命中路径索引后仍需扫描媒体表并关联五张子表。保持同一连接复用命令，演示规模从 125 条增到 2,000 条时，候选单次查询中位耗时从 0.48 ms 升到 2.04 ms，旧查询也从 0.46 ms 升到 2.02 ms。后续优先研究精简已入库路径的逐项读取，保留冲突和文件身份检查。

**边界**　受控卸载未覆盖用户 NAS 断电或长时间网络挂起。仍需在授权的脱敏库和目标存储上演练，检查用户资源打开、系统集成、签名公证与在线更新。Windows 安装测试使用 MSI，Setup.exe 仅检查打包。在预发布前将 [Unreleased](../../CHANGELOG.md) 条目归到拟发布版本并核对两条产品线的标签。

### 改动会触及哪些入口

| 场景 | 应一起检查的现有文件 |
|---|---|
| 扫描或监控 | [FilesService](../../NineKgTools.Core/Core/Services/Files/FilesService.cs)、[MonitorService](../../NineKgTools.Core/Core/Services/Files/MonitorService.cs)、[批量任务](../../NineKgTools.Core/Core/Services/Tasks/IdentificationTasks/BatchSourceIdentificationTask.cs)、[单项任务](../../NineKgTools.Core/Core/Services/Tasks/IdentificationTasks/SingleSourceIdentificationTask.cs) |
| 站点作品资料 | [站点接口](../../NineKgTools.Core/Core/Services/Websites/IWebsite.cs)、[作品资料](../../NineKgTools.Core/Core/Models/Identification/WorkMetadata.cs)、[预览转换](../../NineKgTools.Core/Core/Services/Websites/WorkPreview.cs)、[Steam 游戏字段](../../NineKgTools.Core/Core/Services/Websites/Steam/SteamService.Game.cs)、[Bangumi 作品分类](../../NineKgTools.Core/Core/Services/Websites/Bangumi/BangumiService.Base.cs)、[人物职责](../../NineKgTools.Core/Core/Services/Websites/Bangumi/BangumiCredits.cs)、[DLsite 页面](../../NineKgTools.Core/Core/Services/Websites/DLsite/DLsiteWorkPage.cs) |
| 指定站点识别 | [WebsiteDefinition](../../NineKgTools.Core/Core/Services/Websites/WebsiteDefinition.cs)、[WebsiteCatalog](../../NineKgTools.Core/Core/Services/Websites/WebsiteCatalog.cs)、[IdentificationOptions](../../NineKgTools.Core/Core/Models/Identification/IdentificationOptions.cs)、[WebsiteService](../../NineKgTools.Core/Core/Services/Websites/WebsiteService.cs)、[识别缓存](../../NineKgTools.Core/Core/Services/Cache/IdentificationCacheService.cs)、[识别设置](../../NineKgTools.Core/Core/Services/Configs/IdentificationConfig.cs) |
| Web 识别、暂存与确认 | [来源列表](../../NineKgTools.Web/Pages/Sources/SourcesPage.razor.cs)、[来源详情](../../NineKgTools.Web/Pages/Sources/SourceDetailPage.razor.cs)、[待处理](../../NineKgTools.Web/Pages/Sources/UnknownPage.razor.cs)、[任务历史](../../NineKgTools.Web/Pages/Tasks/TaskExecutionHistoryPage.razor.cs)、[手动添加](../../NineKgTools.Web/Components/Medias/ManualAddMediaDialog.razor.cs) |
| 桌面识别、暂存与确认 | [交互识别](../../NineKgTools.Desktop/Services/IdentificationFlowService.cs)、[待处理](../../NineKgTools.Desktop/ViewModels/Pages/PendingMediaViewModel.cs)、[手动添加](../../NineKgTools.Desktop/Views/Dialogs/ManualAddMediaDialog.axaml.cs)、[拖放](../../NineKgTools.Desktop/Services/DragDropDispatcher.cs) |
| 详情、关联与派生资源 | [Web 详情](../../NineKgTools.Web/Pages/Medias/MediaPage.razor.cs)、[桌面详情](../../NineKgTools.Desktop/ViewModels/Pages/MediaDetailViewModel.cs)、[MediaService](../../NineKgTools.Core/Core/Services/Media/MediaService.cs)、[图片](../../NineKgTools.Core/Core/Services/Images/ImageService.cs)、[媒体向量同步](../../NineKgTools.Core/Core/Services/Tasks/ScheduledTasks/MediaVectorSyncTask.cs) |

## 2. 可复现的证据

### 2.1 文件和数据库

在临时工作目录用 `AppBootstrap.ConfigureCoreServices` 注册服务。将主库路径和监控位置指向该目录，挂载 Hangfire.MemoryStorage。站点集合替换为可计数的模拟实现。每次写入结束后都从新的 DI 作用域重新查询 SQLite，避免只读到还在内存里跟踪的对象。

| 操作 | 原版结果 | 对计划的影响 |
|---|---|---|
| 导入并收藏 A.mp3，随后导入同标题 Song 的 B.mp3 | 媒体只剩 B，ID 从 1 变成 2，收藏关联从 1 变为 0 | 五种媒体类型都要检查按标题删旧逻辑。此次实测音频 |
| 单独建库并收藏 A，用同路径和新标题构造新的音频对象调用 `AddMediaToDatabase` | 仅剩新 ID 2，收藏关联由 1 变为 0 | 同来源更新与不同来源冲突要分别验证 |
| 另建库并收藏 A，令 SQLite 拒绝插入同名 B，再从新作用域读库 | 报 SQLite Error 19，媒体、收藏关联、来源均为 0 | 删除已提前提交。写入失败后必须核对旧数据 |
| 对已有 C.mp3 关闭自动入库并执行单项重扫 | 保留正式媒体，同时新增待入库记录，来源 `InDatabase=false` | 区分正式库命中与新识别结果 |
| 暂时改名监控目录后手动触发 `MediaCleanup`，再恢复原目录 | 3 条媒体、2 条收藏关联、1 条待入库记录全部消失，5 个磁盘文件仍在 | 清理和监控删除回调均需保护。这次运行的是清理任务 |
| 对未入库文件选择 `CacheOnly`，未指定网站或 ID | 模拟站点收到 1 次调用 | 检查策略必须早于所有联网分支 |
| 不同作用域依次自动识别 A、B，指定同一模拟站点和 ID 123。手动修改 A 的返回标题 | 站点调用共 1 次，B 返回 A 的路径和编辑值，引用相同。没有把 B 提交到数据库 | 缓存只存站点快照，每次创建独立草稿 |
| 用 `SearchCacheManager` 写入非空搜索结果，调用 `ClearAll` 后重读 | 仍命中，且引用相同 | 搜索缓存需真实失效并隔离每次请求 |

失败注入只在测试新建的独立 SQLite 文件中进行。先成功写入第一条音频，再用测试拦截器或临时 SQLite 触发器拒绝下一次插入 `Medias`。断言源文件、旧记录、关联和收藏时间原样保留。测试结束释放连接并销毁该临时夹具。

### 2.2 建库和迁移

[仓库演示库](../assets/seed/README.md) 来自截图流程，无迁移历史、无收藏时间列。复制后对副本直接执行 [EnsureSchemaAsync](../../NineKgTools.Core/Core/DbContexts/MediaDbContextMigrator.cs) 两次，不启动目录监控。首轮结果为 `Migrated`，第二轮为 `AlreadyUpToDate`。以下为迁移前后旧列的整行集合对比。

| 表 | 行数 | 旧列内容变化 |
|---|---:|---:|
| Medias | 25 | 0 |
| MediaFavorite | 18 | 0 |
| MediaSources | 8 | 0 |
| PendingIdentifications | 4 | 0 |
| MediaTag | 109 | 0 |
| MediaCreator | 77 | 0 |
| MediaRelationship | 0 | 0 |

18 条收藏关联均获得非最小时间，四条旧 JSON 均反序列化为 `GameMedia`。迁移前后完整性检查正常，外键检查均无返回行。演示库中的 25 条媒体没有来源，8 个独立来源分别处于待识别和待入库状态。需要额外构造已入库来源、完整关联关系以及另外四类旧草稿，不能只靠这份样本。

另建四个文件分别验证。以下差异中，列默认值差异不等于已有收藏时间错误。

| 夹具 | 当前结果 |
|---|---|
| 从空路径调用当前迁移器 | `DatabaseCreated`，第二次为 `AlreadyUpToDate`。收藏时间列无 SQL 默认值 |
| 从空路径直接执行 `Database.MigrateAsync` | 迁移 ID 一致，收藏时间列默认值为 `0001-01-01 00:00:00`。额外有 EF 迁移锁表。两库的 `integrity_check`、`foreign_key_check` 均正常 |
| 只有首个迁移，`NINEKG_DB_AUTO_MIGRATE=false` | 两次均返回 `Skipped`，只保留首个历史条目。此实验只执行迁移器，未启动完整宿主 |
| 只有一张无关表，没有迁移历史 | 当前迁移器已写入首个基线，然后因缺少 `MediaFavorite` 表失败。需在写入任何历史记录之前校验结构 |

### 2.3 调度、生命周期与部署

队列实验使用 Core 真实注册和两个 Hangfire 内存服务器，普通池 8 个工作线程，专用识别池按下表配置。一个目录内只有一个测试文件，禁用站点以制造确定的识别失败。该实验测调度和状态，未对真实站点测速。

| 识别线程 / 允许重试次数 | 观察结果 |
|---|---|
| 1 / 0 | 第 42 秒仍为 0/1，父任务正在运行，单项任务在同队列等待 |
| 2 / 0 | 第 16 秒父子进度均失败，第 17 秒父任务显示成功，父子执行历史均为失败 |
| 2 / 1 | 第 16 秒父任务失败，第 17 秒成功，子任务仍为 `Retrying`。第 30 秒父任务又显示失败，重试使用通用 `ExecuteTaskAsync` |
| 1 / 0，实验原型 | 父任务进入普通队列后，子任务可运行并按预期失败。父任务进度和历史仍不一致 |

[UnifiedTaskService](../../NineKgTools.Core/Core/Services/Tasks/UnifiedTaskService.cs) 在决定是否重试之前已在内部执行方法中更新历史并通知父任务。父任务等待的是调度作业，汇总从展示历史读取。与此同时 [TaskProgressService](../../NineKgTools.Core/Core/Services/Progress/TaskProgressService.cs) 根据子进度改写父状态。两个入口都能决定结果，重试窗口中容易发生矛盾。

对桌面实际注册开启 `ValidateOnBuild`、`ValidateScopes`，发现 `ImageCacheService → ImageService`、`DragDropDispatcher → FilesService` 和 `IdentificationFlowService → FilesService` 三组作用域冲突。原始交互识别使用的数据库上下文与根容器解析出的对象引用相同。原型调整三处后构建检查通过，但从根容器解析 `FavoritesViewModel` 仍因 `FavoriteService` 失败。这是作用域风险，未实际复现并发崩溃。

静态对照还发现 Web 丢弃草稿后显式将两个标志归零，桌面端调用 `RemoveMediaSourceAsync`。两端验收需比较最终数据库关系。部署实验仅验证原始启动脚本的模板复制步骤，空目录挂载会遮住模板并导致复制失败。仍需完整镜像测试。

## 3. 目标验收矩阵

下表均为**待实现或待纳入自动化**的验收要求。优先做临时文件库的集成测试，状态机和策略用参数化单元测试，宿主生命周期和实际界面另做运行检查。一次覆盖一个业务动作，授权删除和自动缺失检测使用不同测试。

| 编号 | 场景与输入 | 必须观察到的结果 |
|---|---|---|
| V01 | 根目录改名、无权限、空挂载、单项暂缺、删除后重建、重复事件、监控溢出 | 无自动删除和错误降级。恢复后来源、收藏、待入库仍可用。用户明确移除只影响目标记录 |
| V02 | 同名不同路径、同名跨分类、同一路径换标题、切换顶层类型 | 冲突可见，无误覆盖。同类型更新保留原 ID、收藏时间、入口文件、标签和关联。类型转换不支持时拒绝并保留原数据 |
| V03 | 插入被拒、写完媒体但清理草稿前失败、双击确认、两个作用域同时保存 | 失败前后业务行和旧图一致，无新孤立行。重复提交返回同一 ID 或明确冲突，无部分提交 |
| V04 | 同站同 ID 先 A 后 B，编辑标题及嵌套标签，同时请求，再次读取 | 顺序请求一次站点即可。路径及编辑值互不传播，缓存无跟踪对象。并发返回值各自正确 |
| V05 | `CacheOnly` 有键、无键、禁用站点、缺图、冲突选项。另测强制刷新 | 仅缓存路径的站点、图片下载、AI 调用计数均为 0。强制刷新按配置真正访问模拟站点 |
| V06 | 已入库、待入库来源重复扫描，分别开关自动入库并模拟取消 | 已入库不降级，原待入库在无新有效结果时保留。不会二次添加收藏或覆盖人工编辑 |
| V07 | 空库、演示库、只有首迁移、当前库、未知结构、超前版本、禁用自动迁移 | 已知结构迁移后再次启动无额外变更。未知结构不写基线。必要迁移被跳过时宿主不启动写操作 |
| V08 | EF 升级前后，收藏多选排序、跨页同分排序、大列表筛选、分时区读写、待入库过期 | 相同样本查询 ID、顺序、收藏时间与过期结果符合预期。模型变更与迁移脚本均经审查 |
| V09 | 容器严格检查、打开收藏页、返回、双窗口、并发加载图片、Web 两个会话同时编辑 | 页面可创建和关闭。无根作用域长持有或并发共享上下文。编辑冲突有反馈，不影响另一窗口 |
| V10 | 五种类型分别做站点匹配、手动录入、旧 JSON 读取、编辑、提交、再次打开 | 类型与专有字段保留，取消不污染预览，损坏 JSON 可定位且未被清空 |
| V11 | 两端分别执行批准、丢弃、批量部分失败、保留天数为零、过期与批准并发 | 来源状态符合主计划表。旧请求不能删除新草稿。手动识别始终需要确认 |
| V12 | 识别并发 1、2，各提交空目录、单文件、多个批次、1,001 个子任务 | 无占线程等待，所有批次能结束。重试也遵守并发限制。对账不依赖历史容量，监控最多启动一次 |
| V13 | 首次失败后成功、重试耗尽、派发中断、重复和迟到回调、父任务取消 | 最终结果未定前父任务不能完成。计数不重复，进度、通知和执行历史一致。取消后停止重试 |
| V14 | 识别成功但保存失败、重启、扫描与监控重叠、窗口中途关闭 | 保存失败不显示成功，结束后的状态不被改写。重扫不重复入库，不承诺续跑内存作业 |
| V15 | 两端旧配置升级、Web 路由与登录、桌面导航及拖放、安装版和便携版启动、旧版恢复演练 | 配置和独立数据目录不串用。恢复后的浏览、收藏和待处理可用。覆盖 Linux、Windows 和 macOS 对应发布目标 |
| V16 | 第四个模拟站点、优先级、禁用、ID 校验、策略回退、超时和取消 | 通用选项两端可见。新增站点不改保存与调度。保留原站点的正常结果、诊断及取消语义 |
| V17 | 搜索后变更数据并清缓存、向量不可用、相同原图名、Compose 空目录及已有配置 | 搜索无旧值，任务元数据不被清除，关键字检索可用。图片不串用。空目录建齐模板，已有文件字节不变，不可写时明确失败 |

**自动化落点**　建议在 `NineKgTools.Tests/IntegrationTests` 下按 `Library`、`Identification`、`Migrations`、`Tasks` 分组。真实队列测试单独隔离 Hangfire 全局配置，用可观察条件和超时等待，避免按第几秒断言。大批量先测纯汇总器，再做真实队列专项。涉及环境变量、静态字典和宿主启动的用例用独立进程或串行测试集合，每轮恢复原状态。

**性能与发布记录**　首次建立性能基线时固定 SDK、机器、缓存状态和数据种子。分别测冷启动、1,000 个来源的重复扫描、1,001 项批次和带收藏筛选的分页查询。预热一次，扫描至少重复五轮，记录中位吞吐与峰值内存，分页查询至少采集 100 次并记录 P95。比较前后必须使用相同站点模拟和并发参数。当前没有可用的生产性能基线。

## 4. SQLite 只读核对

三组 SQL 已在迁移后的演示库、新建库、全量迁移库和带已入库及待处理来源的临时库上验证。执行时在已停止写入的测试副本上打开只读连接。先检查表结构。以下检查按现有两次迁移后的结构编写，旧库缺列时不要直接运行依赖该列的语句。

```sql
PRAGMA integrity_check;
PRAGMA foreign_key_check;
PRAGMA table_info('MediaFavorite');
PRAGMA index_list('Medias');
PRAGMA index_list('MediaSources');
SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId;
SELECT COUNT(*) AS invalid_favorite_time FROM MediaFavorite
WHERE CreatedTime IS NULL OR CreatedTime LIKE '0001-%';
```

完整性检查应只返回 `ok`，外键检查应无记录，最小时间计数应为 0。已存在的历史异常单独记录。以下查询应在正常样本上返回零行。输出是核对线索，禁止据此自动删除。

```sql
SELECT s.Id, s.Identified, s.InDatabase, s.MediaBaseId, p.Id AS PendingId
FROM MediaSources AS s
LEFT JOIN PendingIdentifications AS p ON p.MediaSourceId = s.Id
WHERE NOT (
       (s.Identified = 0 AND s.InDatabase = 0 AND s.MediaBaseId IS NULL AND p.Id IS NULL)
    OR (s.Identified = 1 AND s.InDatabase = 0 AND s.MediaBaseId IS NULL AND p.Id IS NOT NULL)
    OR (s.Identified = 1 AND s.InDatabase = 1 AND s.MediaBaseId IS NOT NULL AND p.Id IS NULL)
);
```

第一次写入前和最后一次写入后分别导出下列查询结果，在测试程序里按主键比较。对于只改变架构的操作，除计划新增或转换的字段外，差异应为空。比对清单保存在临时测试目录，真实文件路径和 JSON 不上传到公共 CI 日志。

```sql
SELECT Id, Title FROM Medias ORDER BY Id;
SELECT Id, FullPath, MediaBaseId, Identified, InDatabase FROM MediaSources ORDER BY Id;
SELECT MediaBaseId, FavoriteId, CreatedTime FROM MediaFavorite ORDER BY 1, 2;
SELECT MediaBaseId, TagId FROM MediaTag ORDER BY 1, 2;
SELECT MediaBaseId, CreatorId FROM MediaCreator ORDER BY 1, 2;
SELECT Id, MediaSourceId, MediaTypeName, IdentifiedAt, MediaBaseJson
FROM PendingIdentifications ORDER BY Id;
```

## 5. 外部技术依据

下列链接指向已经查阅的上游文档源文件和与项目依赖相同版本的 Hangfire 源码。项目观测与上游建议分开判断。

| 资料 | 与本项目的关系 |
|---|---|
| [EF Core 支持周期](https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/what-is-new/index.md) 与 [EF Core 10 破坏性变更](https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/what-is-new/ef-core-10.0/breaking-changes.md) | 决定独立安排 EF 升级，特别回归集合参数与 SQLite 时间读写 |
| [建库 API](https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/managing-schemas/ensure-created.md) 与 [SQLite 迁移限制](https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/providers/sqlite/limitations.md) | 新库应沿用迁移链。SQLite 部分结构变更依赖重建表，旧库必须先预检再登记基线 |
| [EF Core 事务](https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/saving/transactions.md) 与 [测试策略](https://github.com/dotnet/EntityFramework.Docs/blob/main/entity-framework/core/testing/choosing-a-testing-strategy.md) | 默认事务保证单次保存。跨多次保存要显式协调，用真实 SQLite 检查约束和回滚 |
| [.NET 服务生命周期](https://github.com/dotnet/docs/blob/main/docs/core/extensions/dependency-injection/service-lifetimes.md) 与 [Blazor 使用 EF Core](https://github.com/dotnet/AspNetCore.Docs/blob/main/aspnetcore/blazor/blazor-ef-core.md) | 单例需要显式作用域。长期交互的组件适合按操作创建上下文 |
| [Hangfire 1.8.20 自动重试说明](https://github.com/HangfireIO/Hangfire/blob/v1.8.20/src/Hangfire.Core/AutomaticRetryAttribute.cs) | 即使禁用自动重试，作业仍可能再次执行，入库与汇总都需去重 |
| [FileSystemWatcher 行为说明](https://github.com/dotnet/dotnet-api-docs/blob/main/xml/System.IO/FileSystemWatcher.xml) | 文件操作可能产生多个事件，缓冲溢出也会遗漏变化。监控回调需要复核和补扫 |
