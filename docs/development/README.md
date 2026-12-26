# 开发者指南

本文档面向**想为 NineKgTools 修 bug、加功能或做实验的开发者**。如果你只是想用它管理媒体库，请看 [README](../../README.md) 的"快速开始"。

## 速览

```bash
git clone https://github.com/hphphp123321/NineKgTools.git
cd NineKgTools
dotnet run --project NineKgTools.Web                   # 浏览器开 http://localhost:23333
```

初始用户由 `UserInitializationService` 在首次启动时创建到 SQLite：用户名取 `NT_USER`（留空为 `admin`），密码取 `NT_PASSWORD`。没有设置密码时会生成随机密码并写入 `Config/initial-admin-password.txt`。本地开发可以直接 `NT_PASSWORD=dev-password dotnet run --project NineKgTools.Web`。

## 环境要求

| 必需 | 版本 | 用途 |
|---|---|---|
| **.NET 10 SDK** | 10.0.100 起 | [global.json](../../global.json) 使用 `latestMinor`，CI 读取同一文件 |
| **Git** | 任意现代版本 | 克隆与提交 |
| **Fontconfig** | 仅 Linux，需 `libfontconfig.so.1` | SkiaSharp 读取图片尺寸、渲染背景和生成演示海报。Debian 和 Ubuntu 安装 `libfontconfig1`，Arch 安装 `fontconfig` |
| **Chrome / Chromium** | 任意 | 仅 `dlsite.use_selenium_for_rating: true` 时需要 |

| 可选 | 版本 | 用途 |
|---|---|---|
| **Node.js** | 20+ | 跑 `scripts/screenshots/` Playwright 截图任务 |
| **Docker Desktop** | 4.x | 测试 Dockerfile 与 docker-compose |
| **JetBrains Rider / VS / VS Code** | 任意 | IDE 都能用，`.editorconfig` 已统一风格 |

[CI](../../.github/workflows/ci.yml) 在还原时审计直接和传递依赖，包含演示库工具，并在临时目录实际生成演示数据库。中危、高危和严重公告（`NU1902` 至 `NU1904`）会让还原失败。更新图片库时请统一修改 [Directory.Build.props](../../Directory.Build.props) 的 `SkiaSharpVersion`，并按[图片验证记录](refactoring-verification.md#阶段-e3-图片解码与桌面背景)检查原生库与发布包。

## 项目结构

```
NineKgTools/
├── NineKgTools.Core/         # 共享业务（DI 服务、模型、DbContext、识别源…）
│   └── Core/Services/        #   AI / Auth / Cache / Files / Media / Tasks / Websites
├── NineKgTools.Web/          # Blazor Server Web 端（启动项目）
│   ├── Pages/                #   20+ 路由（@page）
│   ├── Components/           #   可复用组件
│   └── wwwroot/              #   静态资源 + 模块化 CSS
├── NineKgTools.Desktop/      # Avalonia 桌面端
├── NineKgTools.Desktop.Tests/ # Avalonia Headless 窗口和导航测试
├── NineKgTools.Tests/        # xUnit、SQLite 集成测试和 EF Core InMemory 单元测试
├── NineKgTools.Web.Tests/    # bUnit 页面和对话框测试
├── Config/                   # config.example.yaml / tags.yaml
├── scripts/
│   ├── publish/              #   build-windows.ps1 / .sh —— 便携版打包
│   └── screenshots/          #   Playwright README 截图自动化
└── docs/                     # 你正在看的文件
```

界面约定见 [Web 设计指南](frontend-design.md)和[桌面设计指南](desktop-design.md)。架构演进见[重构计划](../architecture/refactoring-plan.md)。

## 宿主边界

Web 的 [Controllers](../../NineKgTools.Web/Controllers)、[Auth](../../NineKgTools.Web/Auth) 和 [HostFiles](../../NineKgTools.Web/HostFiles) 分别处理 HTTP 路由、账户认证和当前连接可用的文件操作。Core 保留用户实体、数据库和图片业务。桌面端只要求 .NET 10 基础运行时。主测试项目显式引用 ASP.NET Core，供回环测试服务器使用。

Linux 下构建两端 Release 后，运行 `bash scripts/publish/smoke-hosts.sh` 可检查桌面运行时清单、Web 登录和退出、凭据变更、图片接口与页面路由。脚本使用临时目录、随机本地端口和独立账户。镜像可用后运行 `bash scripts/publish/smoke-docker.sh 本地镜像名:标签` 检查首次部署和重建。

## 首次启动详解

### 1. 配置

`dotnet run --project NineKgTools.Web` 使用仓库根的 `Config`。数据库、日志、缓存和监控路径仍相对 Web 项目的工作目录。首次运行会补齐缺失文件。AI 默认关闭，开启时可设置 `OPENAI_API_KEY`。已有配置须先移除 `database.hangfire_path`，详见[配置参考](../reference/config.md)。

两端先用 [ConfigStore.OpenAsync](../../NineKgTools.Core/Core/Services/Configs/ConfigStore.cs) 打开明确的目录，再注册配置和服务。读取配置可注入 `Config`，写入方注入 `ConfigStore`，使用 `Current` 修改后调用 `SaveAsync`。测试应创建独立临时目录。修改仓库的示例或标签后需重新编译 Core，已有用户文件保持原样。

### 2. 启动

```bash
dotnet run --project NineKgTools.Web
```

首次会：

1. 读取媒体库路径并准备目录。向量库按配置初始化，Hangfire 使用内存队列
2. 校验媒体库结构和历史，根据需要建库或迁移。此步骤失败会阻止后续业务初始化
3. 从 `Config/tags.yaml` 灌入 375 个标签到 DB
4. 若库中没有用户，按 `NT_USER`（留空为 `admin`）和 `NT_PASSWORD` 创建用户。密码留空时生成随机密码，写入配置目录的 `initial-admin-password.txt`（仅所有者可读），日志只记录文件位置；修改密码后该文件被删除。
5. 启动 Kestrel 监听 `23333`
6. 启动两个 Hangfire BackgroundJobServer（主 + identification 专用）

启动日志看到 `应用已启动...` 即就绪。

### 3. 登录

浏览器开 `http://localhost:23333` → 用上一步的用户名和密码登录 → 进首页。同一地址每分钟最多尝试登录 10 次，超过后接口返回 429。

> 可在首次建库前通过环境变量 `NT_USER` 和 `NT_PASSWORD` 设置初始账号。已有账号请在 Web UI 的 Settings 页修改密码。

## 数据库迁移

Web 和桌面端都从 [AppBootstrap.RunStartupAsync](../../NineKgTools.Core/Core/Hosting/AppBootstrap.cs) 进入 [MediaDbContextMigrator.EnsureSchemaAsync](../../NineKgTools.Core/Core/DbContexts/MediaDbContextMigrator.cs)。脚本 `scripts/seed/SeedDemoDb` 建库时也使用此入口。只有媒体库就绪后，才会初始化标签、分类、收藏等业务数据。运行前先停止所有会写入该库的实例，并保留完整备份。

| 数据库状态 | 启动行为 |
|---|---|
| 可创建的新文件、已确认的空库 | 用 EF 迁移链建库，返回 `DatabaseCreated` |
| 无历史，结构匹配首个迁移 | 登记首个迁移，应用后续变更，返回 `Migrated` |
| 无历史，已有结构正确的收藏时间列 | 补登对应的两个版本，再执行之后的迁移（包括只改数据的 `V0_3_0_ListColumnsAsJson`），返回 `Migrated`，保留已有时间 |
| 历史是连续前缀，结构匹配 | 只补缺少的版本。没有待执行迁移时返回 `AlreadyUpToDate` |
| 未知结构、历史冲突、超前版本、未释放的迁移锁、文件不可用 | 停止启动，核对程序版本、路径、其他写入进程和备份 |

[MediaDatabaseSchema](../../NineKgTools.Core/Core/DbContexts/MediaDatabaseSchema.cs) 在独立的内存 SQLite 库逐个运行程序集中的迁移，缓存各版结构。预检核对表、列类型与可空性、默认值、复合主键、外键及索引。兼容旧版 `EnsureCreated` 缺少 `MediaFavorite.CreatedTime` 的 SQL 默认值这一差异。无历史库的推断范围限定为两个已知版本，后续新增迁移即使只修改数据，也不得凭结构自动登记。`V0_3_0_ListColumnsAsJson` 就是这样的迁移：它把别名、链接和附加信息从分号拼接改成 JSON 文本，表结构不变，所以不参与结构推断，补登历史之后照常执行。它把所有行都按旧格式解码，是否已经转换只看迁移历史，不看内容：旧库里字面写成 `[2024]`、`["A","B"]` 的别名碰巧也是合法的 JSON，凭内容判断会改掉它们的原意。

SQLite 写事务覆盖结构核对、历史补登、EF 迁移、版本复核及变更后的 `integrity_check` 和 `foreign_key_check`。迁移中断时回滚。需要在事务之外执行的后续迁移必须单独设计和验证。开发重置 `NINEKG_RESET_DB=true` 会先删除已识别的媒体库文件，无法随迁移事务撤销。

`NINEKG_DB_AUTO_MIGRATE=false` 时，已有库仍需执行迁移会抛出异常并停止启动。该开关允许首次建库，也允许给已符合当前版本的旧库补齐历史。详见[部署指南](../operations/deployment.md#数据库迁移)。

### 添加迁移

[Directory.Build.props](../../Directory.Build.props) 统一设置 EF Core、Microsoft.Data.Sqlite 和测试用 InMemory 的版本。同步更新 [dotnet-tools.json](../../dotnet-tools.json) 中的 `dotnet-ef`，从仓库根目录运行命令。

```bash
# 首次开发或拉取工具清单变更后执行
dotnet tool restore
dotnet ef dbcontext info --project NineKgTools.Core

# 加迁移（command 在仓库根目录运行；输出到 NineKgTools.Core/Core/DbContexts/Migrations/）
dotnet ef migrations add V0_2_0_AddXxx \
  --project NineKgTools.Core \
  --startup-project NineKgTools.Core \
  --output-dir Core/DbContexts/Migrations
```

- `MediaDbContextDesignFactory` 提供 design-time DbContext，dotnet ef 不会触发 Web 启动副作用
- `--startup-project` 指 `NineKgTools.Core` 而不是 `.Web`——避开 Program.cs 的 `ConfigStore.OpenAsync` / Hangfire / Kestrel 副作用
- **命名约定**：`V<Major>_<Minor>_<Patch>_<动词大写>` 形如 `V0_2_0_AddPendingIdentificationRetention`
- `Migrations/` 必须 commit（`.gitignore` 已放开）

### 迁移的本地验证

保留已发布迁移及其 ID，通过追加迁移演进模型。提交前核对新增 SQL、模型快照、历史表和升级前后的业务数据。新迁移如改变了业务结构，应补充相应版本的测试和回滚说明。

```bash
dotnet test NineKgTools.Tests -c Release --filter 'FullyQualifiedName~DatabaseMigrationTests|FullyQualifiedName~DatabaseCompatibilityTests|FullyQualifiedName~LibraryBaselineTests'
dotnet ef migrations has-pending-model-changes --project NineKgTools.Core --configuration Release --no-build

# Bash 下新建临时库验证完整迁移链。仅导出上次发布之后的增量 SQL 供审查。
workdir=$(mktemp -d)
dotnet ef database update --project NineKgTools.Core --configuration Release --no-build --connection "Data Source=$workdir/check.db"
dotnet ef migrations script 20260703150808_V0_2_2_AddMediaFavoriteCreatedTime --project NineKgTools.Core --configuration Release --no-build --output "$workdir/changes.sql"
```

目前上次发版之后有五个迁移，`changes.sql` 里是它们的语句和历史登记。`V0_3_0_ListColumnsAsJson` 转换数据，其余只增加可空的列：来源的文件身份（`SourceFileIdentity`）和站点失败原因（`SiteFailures`）、待入库结果的匹配依据（`MatchDetails`）、作品入库时的站点原值摘要（`SiteValues`）。下一次发版后将起点换成最近已发布的迁移 ID。**不要直接执行从零导出的整份 SQL。** 第二条已发布迁移中的收藏时间回填语句末尾缺少分号，导出时与下一条历史记录插入语句相连。EF 逐条执行迁移时不受影响。旧媒体库应由应用启动流程检查并升级，`database update` 只在临时开发库验证。

[迁移测试](../../NineKgTools.Tests/IntegrationTests/Library/DatabaseMigrationTests.cs) 在临时目录内创建新库、旧库和异常结构。仓库的 `docs/assets/seed/demo.db` 是无历史、无收藏时间列的旧版样本。使用新版脚本更新截图数据后，测试会将临时副本还原为首版结构。不要在日常使用的库里删除历史表来模拟旧版本。

## Hangfire Dashboard

启动后访问 `http://localhost:23333/hangfire`（需登录），可以看到：

- **Recurring Jobs**：5 个内置定时任务（CacheCleanup / MediaCleanup / TagVectorSync / MediaVectorSync / PendingIdentificationCleanup）
- **Servers**：主服务器 + identification 专用服务器（一共两个 BackgroundJobServer）
- **Jobs**：实时跑的识别 / 监视任务

## 调试技巧

### 热重载

```bash
dotnet watch --project NineKgTools.Web
```

改 `.razor` / `.css` 立即生效；改 `.cs` 会重新编译重启 SignalR circuit。

### 详细日志

`Config/config.yaml`：

```yaml
log:
  log_level: Verbose          # 默认 Information；Verbose 会刷屏但看得到所有 [DBUG]
  log_types: [Console, File]
```

日志写到 `Logs/log-YYYY-MM-DD.log`。

### 识别诊断

任意识别任务跑完后，进 **Tasks → 历史 → 详情对话框**，看"识别诊断"Tab。每次识别的关键词、尝试的网站、Top 5 候选、命中分数都在里面。

如果想看运行中的任务：**Tasks 页 → 运行中 → 详情**，识别诊断信息实时刷新。

### 数据库作用域与编辑草稿

两端都开启 `ValidateScopes` 和 `ValidateOnBuild`。数据库上下文由每次操作的作用域持有。Web 组件、桌面页面、单例和对话框可注入 `ScopedOperation<TService>`。在回调内完成查询和流读取，返回已加载的数据。并行分支分别调用 `RunAsync`。多步写入由一个服务方法管理事务。通过 `IDbContextFactory<MediaDbContext>` 直接创建的上下文由调用者用 `await using` 释放。

例如，`media` 是注入的 `ScopedOperation<MediaService>`。以下代码使用 `NineKgTools.Core.Services.Media` 中的扩展方法。

```csharp
var edit = await media.LoadEditAsync(id);
if (edit == null) return;
edit.Draft.Title = newTitle;
edit = await media.SaveEditAsync(edit);
```

两个操作之间可等待用户输入。保存成功后使用返回的新草稿继续编辑，发生 `MediaConflictException` 时保留原草稿并提示用户。放弃本地编辑后再读取当前版本。`SaveEditAsync` 和 `ConfirmConversionAsync` 写好之后还要更新搜索索引，可能要等网络。界面用 [UntilWritten](../../NineKgTools.Core/Core/Services/UntilWritten.cs) 包住它们，写好就拿到新草稿，不必等到最后。相关媒体在 `UpdateRelatedMediasAsync` 中双向保存，传入新增及移除的 ID。

移除作品先调用 `BeginRemovalAsync(edit)`，确认框显示返回的 `Title`，用户确认后再调用 `ConfirmRemovalAsync(removal)`。`edit.Draft.Title` 可能还没保存，不要拿它请用户确认。确认期间，标题、收藏、关联作品、创作者或来源有变化，都会抛出 `MediaConflictException`，不移除。这些关系在普通保存时会保留，移除时却会一起删掉，所以要单独核对。

保存、翻译、读取磁盘和对话框都要等待。等待期间用户可能已经打开另一部作品，或者去了别的目录，回来后先核对还是不是原来那次操作，再写入界面或返回结果。

跨类型转换使用 `BeginConversionAsync(edit)` 加载选项，调用 `Preview(categoryId, authorId)` 展示将移除的资料。需要选择作者时等待用户选择。有损失时由界面单独确认，再将同一份预览传给 `ConfirmConversionAsync(preview)`，后续编辑使用返回的新草稿。具体规则见[转换流程](../architecture/media-identification-flow.md#已入库媒体的类型转换)。

`CreatorSyncInterceptor` 只对新建媒体汇总职责。修改已有媒体的创作者职责时使用 `SaveEditAsync` 或类型转换服务，以便区分原有职责与从创作者页单独关联的作品。直接修改 EF 导航后调用 `SaveChangesAsync` 不会自动更新已有媒体的汇总。

仅在本地排查数据库问题时同时设置 `DOTNET_ENVIRONMENT=Development` 和 `NINEKG_EF_SENSITIVE_LOGGING=true` 才会记录 EF 参数值。参数可能包含路径和媒体信息，排查后请关闭选项并注意日志的保存和分享范围。

### 接入识别站点

1. 参考测试用的 [ExampleWebsite](../../NineKgTools.Desktop.Tests/ExampleWebsite.cs)，直接实现 [IWebsite](../../NineKgTools.Core/Core/Services/Websites/IWebsite.cs)。`Definition` 返回 [WebsiteDefinition](../../NineKgTools.Core/Core/Services/Websites/WebsiteDefinition.cs)，包含唯一名称、分类、开关和可选的 `WebsiteIdRule`。规范化函数对非法 ID 返回 `null`。如需区分语言地区，提供 `Locale` 选择器，回传实际请求时使用的 `WorkMetadata.Locale`。声明中不要保存凭证或作用域服务。
2. 实现 `GetWorkAsync(WebsiteQuery, …)`。有 `ExternalId` 时直接查作品，否则使用 `Name` 和 `Category` 搜索。返回 `WebsiteResult`，包含 [WorkMetadata](../../NineKgTools.Core/Core/Models/Identification/WorkMetadata.cs)（经核对的作品编号和资料）和 [WorkMatch](../../NineKgTools.Core/Core/Models/Identification/WorkMatch.cs)（凭什么认定是这部作品、其他候选）。按名称搜索时用 `RelevanceScorer.RankById` 排序，它会区分名称一致和只是相近，只有前者可以自动入库。上层还会用资料里的标题和别名再核对一遍，所以另一种语言的名字也要写进 `AliasTitles`。由上层处理用户标题、来源、收藏和入库时间。未匹配时返回 `null`，将取消令牌传给网络和解析操作，让错误和取消传给上层：上层据此区分“没有匹配结果”和“站点连不上”。能按名称列出候选的站点再实现 `SearchAsync`，用户自己查找作品时使用。声明里的 `ReadLink` 从作品页地址取出编号。
3. 在[共享注册入口](../../NineKgTools.Core/Core/Services/ServiceCollectionExtensions.cs)增加 `services.AddScoped<IWebsite, MyWebsite>();`。启用站点，将其加入所需分类的优先级。设置卡片、ID 提示和识别选项会使用同一份声明。需要凭证或专属选项的站点再提供类型化配置和两端对应的编辑控件。
4. 用[路由测试](../../NineKgTools.Tests/IntegrationTests/Library/WebsiteRoutingTests.cs)核对禁用、ID 格式、回退和取消。参考 [Steam 测试](../../NineKgTools.Tests/IntegrationTests/Library/SteamWebsiteTests.cs)在测试容器内替换 HTTP 响应，验证直查、搜索与缓存。参考 [Bangumi 测试](../../NineKgTools.Tests/IntegrationTests/Library/BangumiWebsiteTests.cs)核对多种条目分类、人物职责和确认入库后的字段。参考 [DLsite 测试](../../NineKgTools.Tests/IntegrationTests/Library/DLsiteWebsiteTests.cs)复用归档 HTML，验证页面身份、字段变体与按来源估算数量。参考[桌面测试](../../NineKgTools.Desktop.Tests/DesktopLifetimeTests.Websites.cs)在隔离宿主内验证识别、预览、确认与重新读取。切勿将测试站点注册进正式宿主。

升级扩展时请直接替换站点基类和旧重载。配置页通过 `WebsiteService.Catalog` 读取全部定义，识别选项通过 `EnabledCatalog` 读取可选站点。调用方使用 `FilesService.IdentifyForPreviewAsync` 取得预览和草稿，确认时提交原草稿。详见[网站层与策略](../architecture/media-identification-flow.md#网站层)。

### 测试

从仓库根目录运行。桌面端命令以 Linux x64 为例。

```bash
dotnet test NineKgTools.Tests -c Release
dotnet test NineKgTools.Tests -c Release --filter 'FullyQualifiedName~BatchSchedulingTests|FullyQualifiedName~OperationScopeTests|FullyQualifiedName~MediaWriteTests|FullyQualifiedName~IdentificationWorkflowTests|FullyQualifiedName~PendingInboxTests|FullyQualifiedName~ManualAddTests|FullyQualifiedName~MediaConversionTests|FullyQualifiedName~ImageOwnershipTests|FullyQualifiedName~ImageRecoveryTests|FullyQualifiedName~MediaVectorRecoveryTests|FullyQualifiedName~MediaSearchCacheTests|FullyQualifiedName~WebsiteRoutingTests|FullyQualifiedName~SteamWebsiteTests|FullyQualifiedName~BangumiWebsiteTests|FullyQualifiedName~DLsiteWebsiteTests'
dotnet test NineKgTools.Desktop.Tests -c Release -p:RuntimeIdentifiers=linux-x64
dotnet test NineKgTools.Web.Tests -c Release
```

`BatchSchedulingTests` 使用临时目录、真实文件系统事件、内存队列和模拟站点。`WatcherAndFolderScan` 等待文件稳定后才释放站点响应。单独跑这个测试也会经历正常的稳定性轮询。

桌面端用 Avalonia Headless 创建窗口，在演示库副本中验证五类媒体的缓存识别、待确认入库、收藏、手动创建和详情编辑。关闭窗口的用例在事务提交前暂停写入，通过独立连接核对可见数据。桌面测试直接执行单项任务，不启动识别工作线程。

Web 端用 bUnit 在内存里渲染页面和对话框，不需要浏览器。新测试继承 [WebTest](../../NineKgTools.Web.Tests/WebTest.cs)，每个测试独占演示库副本、配置、文件夹、浏览器存储和任务队列。`Browser.Answer` 可以让浏览器迟迟不答复，`Jobs.Submitted` 只记录提交的后台任务，不执行。样式、布局和浏览器自身的行为仍要在真实页面上看。

[全局搜索](search-system.md)、媒体和标签向量恢复测试使用临时 SQLite 库、sqlite-vec 和本机模拟嵌入端点，无需外部 API 密钥。标签近邻测试使用已知夹角的向量验证排序。[图片归属与回收测试](refactoring-verification.md#阶段-e2-图片归属与回收)使用临时文件和独立数据库，覆盖同名替换、共享图片、删除回滚、缓存过期和恢复。

## 常见坑

### 坑 1：`watch_folders` 路径不存在 → 启动失败

```yaml
source:
  watch_folders:
    - F:\test                  # 这个路径必须存在，否则启动报错
```

如果想取消监视，直接把数组留空：

```yaml
source:
  watch_folders: []
```

### 坑 2：OpenAI 域名连不通 → 卡在向量初始化

如果在内网或被墙的环境，需要配置代理：

```yaml
ai:
  open_ai:
    base_domain: https://your-proxy.com/    # 兼容 OpenAI 协议的任何代理
```

若启动阶段反复提示标签向量同步失败，先检查嵌入端点及密钥。向量库本身打不开时，启动和同步任务会在读取记录之前停下，不会逐条提示，原因见日志。可以暂时关闭 `ai.vector.tag.enable`，恢复服务后再打开并运行 `TagVectorSync`。

### 坑 3：识别并发数改了不生效

`config.yaml` → `tasks.max_concurrent_identification_tasks`：**只在启动时读一次**，运行中改了 yaml 不会生效。改完必须重启 dotnet。

### 坑 4：Selenium ChromeDriver 版本错位

`Selenium.WebDriver.ChromeDriver` 锁定了某个 Chrome 版本（看 `.csproj`）。本机 Chrome 升级到新大版本后可能 driver 不兼容。

修复：

```bash
dotnet add NineKgTools.Core package Selenium.WebDriver.ChromeDriver --version 最新版本
```

或者直接关掉 Selenium 走纯 HTML 抓：

```yaml
website:
  dlsite:
    use_selenium_for_rating: false
```

### 坑 5：清库重建无效

检查数据目录、程序版本和启动日志。开发重置会拒绝未知结构。先正常退出访问同一数据库的实例，排查升级问题时请保留原始文件和备份。

## 截图自动化

为 README 刷新截图：

```bash
cd scripts/screenshots
npm install
npx playwright install chromium
npm run capture
```

详见 [`scripts/screenshots/README.md`](../../scripts/screenshots/README.md)。

## 提交贡献

参见 [`CONTRIBUTING.md`](../../CONTRIBUTING.md)：分支命名、commit 规范、PR 模板都在那里。

代码格式见 [.editorconfig](../../.editorconfig)。提交前可对照[回归清单](refactoring-verification.md)选择测试。
