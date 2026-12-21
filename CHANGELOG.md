# Changelog

本文档记录 NineKgTools 的所有重要变更。

格式遵循 [Keep a Changelog 1.1.0](https://keepachangelog.com/zh-CN/1.1.0/)，
版本号遵循 [Semantic Versioning 2.0](https://semver.org/lang/zh-CN/)。

每个条目按以下分类组织（顺序固定，缺省可省略）：

- **Added** 新功能
- **Changed** 现有功能的变更
- **Deprecated** 即将移除的功能
- **Removed** 本版本移除的功能
- **Fixed** bug 修复
- **Security** 安全相关变更
- **Notes** 补充说明（不影响功能）

---

## [Unreleased]

> 合并 PR 时把变更追加到这里；下次发版时把内容移到对应版本节，并标记发版日期。

### Added

- 来源改名后保留原记录。程序未运行时发生的移动，重新识别时须核对作品页、路径状态和文件身份。支持核实入口文件后在文件与文件夹之间转换。详见[来源改名与移动](docs/architecture/media-identification-flow.md#来源改名与移动)。
- Web 和桌面端可在媒体详情页转换音频、视频、游戏、图片和文本。确认前列出将移除的资料和职责。多作者作品转为文本时可选择保留的作者。
- Web 和桌面端新增只读的待核对清单，可按来源、媒体和待入库编号排查异常记录。首页也会显示数量。
- 桌面端待处理页支持多选和批量操作。两端均可展开查看每项成功或失败的原因。

### Changed

- 新增可空的来源与入口文件身份列。升级前请备份数据库与配置。旧记录不回填猜测值，缺少可靠文件身份时保留原绑定。详见[移动与冲突处理](docs/user-guide/05-sources.md)。
- 程序集和文件版本由项目版本统一派生。桌面便携版显示预发布后缀。

- **破坏性变更**　媒体的别名、链接、附加信息以及创作者和社团的别名改为 JSON 文本保存，内容里的分号和等号不再被拆散。升级时由迁移 `V0_3_0_ListColumnsAsJson` 自动转换已有数据，转换后的库不能再被旧版本正确读取，升级前请备份数据库。
- **破坏性变更**　首次启动不再创建 `admin / admin`。未设置 `NT_PASSWORD` 时为初始用户生成随机密码，写入配置目录的 `initial-admin-password.txt`，修改密码后自动删除。新密码至少 8 位。见[环境变量参考](docs/operations/deployment.md#环境变量参考)。
- 后台识别不再为已入库的来源查询站点。忽略缓存的重新扫描对已入库作品只按图片原地址补回缺失的缓存文件，未入库的来源照常重新查询。
- 启动时的例行扫描不再为此前没有匹配结果的来源重新联网。需要重试时在待识别列表里手动识别、批量加入队列，或对文件夹重新扫描。
- 入库时创作者和社团按名称与别名匹配已有记录，只补充类型、别名和空缺的头像、简介，不再覆盖手工维护的资料。
- 定时任务的启用、停用和 Cron 修改在保存后立即生效，日志级别同样如此，都不需要重启。写在 `config.yaml` 里的 Cron 仍由调度器解析，带星期、月份名称的写法照常可用。
- 示例配置里 `TagVectorSync` 和 `MediaVectorSync` 的 Cron 改为 `0 */6 * * *` 和 `6 */6 * * *`。原来的写法实际是每 6 天执行一次。已有的 `config.yaml` 不会被修改，请按需自行调整。
- 图片缓存写入中断留下的临时文件在 1 天后回收，不再受 `max_age_days: 0` 影响。
- Web 界面使用的 Roboto 字体、平台图标和 Steam 徽标随应用分发，不再从 Google Fonts、cdnjs 和 Steam 的 CDN 加载。
- 桌面端通过命令行或右键菜单转发命令时最多等待现有进程 30 秒，失败时返回非零退出码。简介里的外链图片单张上限 8 MB，按显示尺寸解码并缓存最近 32 张。
- 已结束的任务进度最多保留 200 组，较早的自动淘汰。执行历史仍保留最近 1,000 条。
- 文件监控中断后自动重连并补扫。Web 与桌面端显示恢复状态，保留原任务编号和计数。
- 桌面端直接从海报生成玻璃背景，省去中间 JPEG 编码。原图和背景共享最多 200 张、约 128 MiB 的位图缓存。Linux 直接运行需安装 Fontconfig，Dockerfile 已包含该依赖。
- 登录、图片接口和本机文件操作移入 Web。Core 与桌面端移除 ASP.NET Core 运行时依赖。登录时使用 Identity 的单次验证结果决定是否更新密码哈希。

- Web 与桌面端统一从 Core 内置模板补齐缺失的 `config.yaml`、`tags.yaml`。配置目录由宿主确定。保存采用同目录替换，桌面端重置先备份原配置。
- Compose 默认绑定 `127.0.0.1:23333`，支持设置宿主机绑定地址、端口和运行用户。新增 `./cache` 挂载，旧容器重建前请先导出需要保留的图片。见[升级步骤](docs/operations/deployment.md#升级到新版本)。

- `MediaVectorSync` 和 `TagVectorSync` 现在会执行 `cleanup_orphans: true`。默认关闭。曾开启此参数的用户请在升级前核对主库和向量库是否配对。详见[清理范围](docs/architecture/ai-system.md#53-孤立向量清理)。

- Web 选择海报、附图和头像后先显示缩略图，保存编辑时才入库。相同内容的海报与头像可以共享记录，附图按作品独立保存。
- 新图片缓存按内容摘要存放。[缓存清理](docs/reference/config.md#cache_cleanup)只回收可确认归属的文件，旧目录和用户原图保留。仍在引用的过期副本需要能从库内原始字节恢复才会删除。

- [全局搜索](docs/user-guide/07-search.md) 为媒体和标签共用一个查询嵌入。语义查询最多使用剩余搜索时间的一半，上限 5 秒。失败时两端提示已按关键词搜索，恢复后可以直接重试。
- Web 搜索结果中的媒体每页 24 项。筛选条件随搜索地址传递，标签语义搜索只读现有映射。标签向量同步会修复无效和过期的记录，并反馈实际失败数。
- DLsite 支持从文件名提取小写编号。查询成功后可按编号复用作品资料。视频集数和图片页数优先采用作品页数据，缺失时按当前来源估算。
- Bangumi 按文件名识别成功后，可用条目编号从缓存读取同一作品。同一位参与者兼任多个职责时，只请求一次人物详情。
- Steam 按文件名识别成功后，可用 AppID 从缓存读取同一款游戏。搜索和评分共用一次关键词提取。

- 识别时指定站点后，自动模式只查询该站。需要失败后按优先级继续换站时，请选择混合模式。
- Web 和桌面端从同一份站点声明生成设置卡片、分类选项和 ID 提示。现有三个站点的配置键保持不变。

- 媒体向量同步按编号分批检查，默认重建缺失、无效和过期的向量。只改评分等资料时复用原嵌入。部分条目失败时任务会报告失败数量。
- 重新识别默认保留已有标题。Web 和桌面端均可选择识别标题，也可自行改名。预览列出可补齐的字段，保存时保留其他窗口刚填入或清空的资料。
- 桌面端丢弃待入库结果时和 Web 一样保留来源，退回待识别。需要移除来源时可在待识别列表单独操作。
- Web 和桌面端按操作创建和释放数据库上下文。详情编辑期间可以继续搜索、读取封面或在其他窗口浏览媒体。
- Web 和桌面端的 EF Core 与 SQLite 驱动升级至 10.0.16，沿用已有迁移。带明确时区偏移的时间按 UTC 读取，无偏移的本地收藏时间保持原值。
- Web、桌面端和演示库生成脚本统一按 EF 迁移链建库。已有库需要迁移时，`NINEKG_DB_AUTO_MIGRATE=false` 会阻止启动。Compose 已支持从 `.env` 读取该开关。首次建库和仅补齐当前版本历史仍可进行。
- Web 和桌面端分别限制单项识别并发。任务服务的立即执行和排队重试共用同一上限。任务界面分开显示失败与取消。
- 两端继续使用内存队列，移除未启用的 Hangfire.SQLite 依赖。重启后重扫配置中的监控目录，未完成的手动任务需重新提交。
- 媒体清理任务和文件监控发现路径缺失时只报告，保留库记录。确认不再需要的媒体仍可手动移除。来源所在的子目录没有权限、读取出错，或那一级目录不存在或已空（监视文件夹里单独挂载的存储离线）时计入“跳过”，不算疑似缺失。
- Web 和桌面端支持在识别预览里修改入库标题。普通编辑和重新识别不会改变已入库媒体的类型。

### Removed

- 移除桌面端未使用且版本不匹配的 Avalonia.Diagnostics 引用。更新源开关 `NINEKG_UPDATE_FEED` 只在 Debug 构建中生效。
- 移除旧的多目录 `FolderMonitor` 和多套监控统计模型。扩展通过 `MonitorService.TryStart`、`StopAsync`、`GetStatus` 和 `GetStatuses` 管理监控，查询统一返回 `FolderMonitorStatus`。
- 移除 Core 的 `ImageService.GetBlurredImageBytesAsync` 和 `ImageBlurHelper`。桌面端通过 `ImageCacheService.GetBackdropAsync` 获取可显示的位图。
- **破坏性变更** 两端统一注册内存队列，删除 `database.hangfire_path` 和旧的配置读写、查找接口。升级前请停服备份，在旧 `config.yaml` 中删除 `hangfire_path` 这一行，保留数据库路径。旧字段会导致校验失败。
- Windows Web 便携包移除预置用户配置。打包脚本删除 `--clean` 和 `-Clean`，已有输出目录会阻止打包，防止运行数据混入发布包。

- 移除 `SearchCacheManager.ClearAll` 与按字符串键直接删除媒体、标签向量的接口。搜索缓存自动核对 SQLite 提交版本，向量删除统一复核主库归属。

- 移除按标题和文件名查找、写入或直接删除图片的服务接口，以及按来源对象删除媒体的重载。扩展请通过媒体或人物、社团的保存流程提交图片，删除媒体传入媒体 ID。

- **破坏性变更**　[搜索 API](docs/development/search-system.md) 统一为 `GlobalSearchService.SearchAsync(options, cancellationToken)`。移除旧策略接口、取消管理器、结果布尔标志和 HTML 高亮片段。调用方读取 `Mode` 和 `Highlight`，捕获取消异常。旧搜索书签的 `filters` 参数改为独立的分类、标签和评分参数。
- 删除批量嵌入、向量计数占位方法和重复的向量写入口。媒体与标签索引分别由 `MediaVectorIndex` 和 `TagVectorIndex` 更新，空库标签初始化改用 `TagCatalog.SeedAsync`。
- **破坏性变更**　站点仅实现 [`IWebsite.Definition` 和 `GetWorkAsync`](docs/development/README.md#接入识别站点)。删除站点基类、同步与实体查询、公开候选队列、全局 ID 校验器注册表、DLsite 的 `ScraperInterfaces` 和逐字段 HTML 解析接口。
- 删除 `GetMediaByPath`、`AddMediaToDatabase`、`SaveIdentifiedButPendingAsync` 和返回可编辑媒体实体的缓存与待入库入口。交互流程使用 [`IdentifyForPreviewAsync` 和原始草稿](docs/architecture/media-identification-flow.md#交互确认与字段合并)，由 `CommitAsync` 或 `SavePendingAsync` 处理。
- 删除 `IIdentificationTask`、`IScheduledTask`、`ScheduledTaskFactory` 和重复的批次结果。单项与批次分别实现 [`IExecutableTask` 和 `IParentTask`](docs/architecture/task-management-system.md#接口体系)。自定义定时任务改用 `AddScheduledTask<T>` 注册。缓存保留天数统一由 `tasks.cache_cleanup.max_age_days` 设置，请将旧任务参数中的值迁到这里。
- 删除 `MediaQueryParameters.Category`，单选也使用 `Categories`。媒体向量文本和类型名称由 `MediaVectorIndex` 生成，删除 `MediaService` 上的转发方法。

### Fixed

- Web 和桌面发布流程识别 `preview.1` 等预发布后缀。Docker 预发布镜像只使用完整预发布版本和提交标识，保留现有稳定版的 `latest`、主版本和次版本标签。
- Windows 从 0.2.2 通过 MSI 覆盖升级后，桌面程序可能因缺少 `Microsoft.Extensions.Hosting.Abstractions` 等依赖而无法启动。已对齐独立发布的依赖版本，安装测试逐一核对 DLL。
- 监控根目录被快速替换后，macOS 先核对原订阅对应的目录身份，再决定处理通知还是重连补扫。
- 桌面端在主窗和 UI 调度器就绪后才接收转发命令，避免冷启动时崩溃。Unix 通道改用固定长度的名称。退出时取消并等待未完成的图片读取。
- SQLite 迁移遇到其他写入者时释放本次启动打开的连接，避免在 Windows 上继续占用数据库文件。

- 修复 NAS 离线且挂载点仍有残留文件时，自动入库或批准待处理可能把旧记录错绑到同作品另一份拷贝的问题。
- 桌面端弹窗和浮层使用内置 Inter 默认字体，修复 Linux 系统默认字体无法创建半粗体时的启动崩溃。

- 修复标题别名、链接或附加信息里含有分号、等号时，保存后被拆成多项或丢失的问题。
- 修复桌面端合并创作者后，被合并一方的作品职责、直接关联和文本作者丢失的问题。详情页现在可以去掉创作者的某个类型。
- 修复 Web 登出后登录 Cookie 仍然有效的问题，以及重启或重建容器后所有人被迫重新登录的问题。
- 修复在定时任务页面修改开关或 Cron 后要重启才生效、设置页保存“任务配置”时用旧副本覆盖定时任务的问题。
- 修复代理输入框里尚未保存的内容立即影响所有请求，以及清空代理地址后所有请求失败的问题。
- 修复设置页在上一次保存未完成时静默丢弃后续保存、启用向量功能后的同步占住保存流程的问题。
- 修复搜索预览里点击社团、创作者跳到不存在的地址、点击结果卡片本身没有反应（只有右侧的小按钮可用）的问题，以及文件浏览器地址栏为空或无法解析时整个页面需要刷新的问题。单个页面出错时内容区显示错误提示，导航仍可使用。
- 修复空的 `tags.yaml` 导致首次启动失败的问题。
- 修复标题、别名或标签名里没有可比较的字符（只有符号，或韩文、西里尔字母等文字）时，模糊搜索整体失败、标签匹配报错的问题。这类文字仍可按原样搜到，只是不参与模糊匹配。
- 修复桌面端在前一条识别命令的对话框未关闭时，后续通过命令行或右键菜单发来的命令被丢弃的问题。
- 修复文档中的完整配置示例包含不存在的 `max_retries` 而无法启动的问题，并补全 Steam、待入库清理等缺失的设置说明。
- 修复目录快速替换、文件事件队列溢出后可能漏识别的问题。桌面端正常退出和应用更新会等待已提交的媒体保存完成，保存失败时取消退出。
- 本地海报已有可读文件、或上传命中已有图片时，保存会从原始内容补齐缺失的宽高。切换海报或关闭玻璃背景后，迟到的渲染结果不会覆盖新状态。
- Docker 挂载空目录后可直接初始化配置与标签。重建容器时保留自定义内容。缺少文件且目录不可写时会输出路径和权限提示。

- 修复 Web 和桌面端共用数据库时，另一端修改或删除作品、修复向量后仍返回旧搜索结果的问题。

- 修复替换同名图片时误用旧内容、删除作品时误删仍在使用的附图，以及缓存清理失败时原文件已被删除的问题。

- 修复 sqlite-vec 余弦距离被当作相似度、筛选时漏掉语义命中和失败查询污染缓存的问题。搜索取消后旧请求不再覆盖新结果。
- 修复 Web 多选分类后筛选计数和重置按钮缺失、父页面重新渲染时覆盖筛选的问题。
- 修复 DLsite 作品类型、发售日期和漫画作者漏读、首个分区无结果时漏查其他分区的问题。详情页编号不符时不再生成预览或写入缓存。
- 修复 Bangumi 搜索漏掉漫画、人物职责误记为作者，以及平台、页数、册数等字段丢失的问题。返回的条目或人物编号与请求不符时，不再生成预览或写入缓存。
- Steam 校验返回的 AppID，区分损坏响应和未匹配。请求中途切换语言或地区不会串用缓存，清空缓存后旧请求也不会重新填入结果。

- 手动识别会检查所选站点与 ID 是否对应。无效 ID 在发请求前被拦截，单站超时后返回的结果不再写入缓存。

- 修复目录扫描和文件监控同时发现同一路径时重复查询站点的问题。重扫会保留已有的待确认结果，开启自动入库也不会跳过确认。
- 停止监控时等待当前文件事件处理结束，避免重启监控后旧回调继续提交任务。目录持续读取失败时不会被当作已写完。
- 图片缓存中断或损坏后，读取时会用库中保存的原始内容恢复。后台重扫会补齐可在本地恢复的缺失和空文件，不重复入库。
- 修复生成失败时用全零向量覆盖已有记录，以及迟到结果覆盖新标题或重新创建已删除媒体向量的问题。
- 媒体、标签、创作者和社团更新后，当前进程中的搜索结果及时失效。不同查询不再共用可修改的结果、图片或高亮。
- 修复保存详情或刷新标题时，创作者页单独关联的作品可能从该创作者名下消失的问题。
- 手动添加和交互识别会核对来源及待入库版本，防止旧窗口修改刚入库的媒体或消耗新候选。打开表单前已有候选时会显示提示。
- 导入或刷新媒体遇到其他作品已使用的附图时，保留原作品的图片关联。
- 待识别列表提交的任务会遵循自动入库设置。开始处理时再次核对来源，避免在排队期间移除的来源被重新创建，或新候选被旧任务覆盖。
- 旧窗口无法再批准或丢弃后来替换的识别结果。旧版待入库资料缺少分类时会按媒体类型补齐，无法读取的记录会保留原文。
- 后台识别区分未匹配、缓存未命中和站点上报的故障。缓存未命中和站点异常不会新增待识别来源。后台强制刷新会保留已入库作品的人工标题和收藏。
- 同一媒体在多个窗口编辑时，保存旧版本会提示冲突并保留输入。修改关联媒体或单独调整收藏时，尚未保存的详情编辑得以保留。
- 修复桌面端保存时将窗口标题前缀写入媒体名称、返回页面后不再刷新和部分 Linux 环境下详情窗口缺少等宽字体的问题。
- 修复已处理的来源仍可从旧列表删除，以及 Web 端搜索脚本和组件样式表地址错误的问题。
- 修复按收藏时间、评分等字段分页时，同值媒体可能漏掉收藏夹或标签的问题。相同排序值按媒体 ID 升序排列。
- 启动前核对媒体库结构与迁移记录，拒绝未知结构、超前版本或不连续的历史。已有收藏时间的旧库不会重复加列或覆盖原时间。版本登记、升级和完整性检查放在同一事务中，失败时回滚。
- 修复识别并发设为 1 时批量任务可能一直等待的问题。批次完成派发后释放工作线程，统计全部子任务的最终结果，超过 1,000 条历史记录也能准确汇总。
- 修复重试或保存期间提前显示成功、取消后继续重试、取消项进入失败列表等问题。批次取消时保留已提交的结果。
- 不同来源标题相同时阻止覆盖，后台自动入库遇到重名会保留待处理候选。同一来源重新识别保留原媒体 ID、收藏时间和入口文件。
- 正式入库与清除待入库结果共用一个事务。保存失败可以重试，过时的确认不会覆盖已批准的标题或重建已移除的来源。
- 不同文件复用相同站点资料时各自保留路径、大小和编辑内容。仅缓存识别及其确认流程不再回源下载图片或请求向量。
- 普通重扫和迟到的暂存请求不再把已入库媒体退回待处理。

### Security

- 简介和译文里来自识别站点或手工编辑的 HTML 先按白名单清理再显示，脚本、事件属性和 `javascript:` 链接不会被执行，`class` 也不保留，避免套用界面自身的样式。
- Hangfire 面板要求登录。此前经反向代理访问时，所有请求都会被当作本机请求放行。
- 登录接口按来源地址限制为每分钟 10 次。登录后的跳转地址只接受站内路径，`/\evil.example` 一类写法不再跳到外部站点。
- 修改密码或用户名后，此前在其他浏览器登录的会话一并失效，不再只登出当前这个浏览器。升级后需要重新登录一次。
- Web 任务页的“打开文件夹”只在本机访问时可用，不再由任何登录用户在服务器上启动进程。
- 桌面端的进程间命令通道只允许当前用户连接。
- 从源码目录运行时生成的初始密码文件和登录 Cookie 密钥目录（`Config/initial-admin-password.txt`、各宿主项目下的 `Database/keys/`）加入 `.gitignore`，不会被 `git add -A` 带进版本库。
- 移除受六条安全公告影响的 SixLabors.ImageSharp 3.1.11，统一使用 SkiaSharp 3.119.4。CI 还原时对直接与传递依赖的中危及以上公告报错。
- `/api/image` 上传和图片读取要求登录，匿名请求返回 401。缺少连接信息或带有代理来源头时，Web 禁用本机文件操作。

- 默认关闭 EF Core 敏感数据日志，仅在开发环境显式启用时记录数据库参数。
- 移除未使用的 Semantic Kernel 主包及 OpenAI 连接器，保留本地 SqliteVec 检索。Web 和桌面端的 Newtonsoft.Json 从 11.0.1 升至 13.0.4。

---

## [0.2.2] - 2026/7/3

> 本版本主线：**收藏时间**（记录媒体加入收藏夹的时刻并支持按其排序）+ **EF Migrations 体系落地**（数据库结构变更从此自动迁移）。Web 与桌面端同步发布（`web-v0.2.2` / `desktop-v0.2.2`）。

### Added

- **收藏时间**：媒体加入收藏夹时记录收藏时间（`MediaFavorite.CreatedTime`）；Web 端收藏夹页排序下拉新增"收藏时间↓/↑"并默认按收藏时间倒序展示
- **桌面端收藏夹页排序 / 筛选 / 分页**：新增排序下拉（默认"最近收藏"）、多维筛选（复用媒体库筛选对话框，分类 / 标签 / 评分 / 日期）与分页栏，媒体加载改走与 Web 端相同的分页查询路径
- **EF Migrations 落地**：首个迁移 `V0_2_2_InitialCreate`（等价既有 schema）+ `V0_2_2_AddMediaFavoriteCreatedTime`（收藏时间列，存量收藏回填为升级时刻）；升级后首次启动自动完成迁移，无需手动操作
- **使用文档新增《15 升级与数据迁移》**：三种形态（Docker / Windows 便携版 / 桌面端）的升级步骤、自动迁移说明与回退指引

### Changed

- 启动迁移器 baseline 行为修正：旧库（EnsureCreated、无迁移历史）只 baseline 首个 InitialCreate 迁移，后续迁移照常执行——旧库升级后能正常获得新 schema（原全量 stamp 会导致旧库永远拿不到后续变更）

---

## [0.2.1] - 2026/6/20

> 桌面端专项发布（`desktop-v0.2.1`）；Web/Docker 维持 0.2.0。

### Changed

- **桌面端 Windows 改用 MSI 向导安装**（`vpk pack --msi`）：双击 `.msi` 走标准向导——欢迎页（应用介绍）+ **安装位置选择**（仅为我 / 为所有用户）+ 完成页，带品牌横幅/徽标。`Setup.exe` 一键极速版同时保留；自动更新不受影响（走 Update.exe，与安装器无关）。

---

## [0.2.0] - 2026/6/19

> 本版本的主线是**桌面端从 MAUI Blazor Hybrid 重写为 Avalonia 原生应用**并完成打包分发；Web 端为增量改进与修复。两端共享 ~95% Core 代码。

### Added

#### 桌面端（NineKgTools.Desktop · Avalonia 12 + FluentAvalonia 3）

- 桌面端**重写为 Avalonia 11/12 + FluentAvalonia + CommunityToolkit.Mvvm**，三平台原生（Win/Mac/Linux），目标视觉 Win11 Mica / Fluent
- 与 Web 功能对齐：媒体库 / 待处理 / 媒体源 / 任务 / 标签 / 创作者 / 社团 / 收藏夹 / 网站 / 设置 + 媒体详情（内嵌页 + 独立窗双模式）
- **系统集成**：系统托盘（状态色轮询）、文件拖拽识别、单实例 + NamedPipe IPC、资源管理器右键 verb、开机自启（静默到托盘）、窗口位置记忆、主窗 `Ctrl+1..9` 快捷键
- **交互式识别流程**：选项 → 进度+诊断 → 预览/入库 三步链（与 Web 对齐，AsyncLocal 诊断作用域）
- **数据目录与 Web/Docker 完全隔离**（各平台标准 LocalAppData / Application Support / XDG）
- **打包与分发（Velopack 统一方案）**：
  - Windows `Setup.exe`（安装版）+ 便携 zip；macOS / Linux best-effort 产物
  - **跨平台自动更新**：启动静默检查 + 主窗 InfoBar 提示 + 设置「应用」分组手动检查；增量更新
  - **Portable 模式**：exe 同目录放 `.portable` 标记 → 数据落同目录，整目录可拷走
  - **首次启动引导**：3 步向导（数据目录 / 监视文件夹 / 识别源 Bangumi ApiKey），可跳过 / 重新运行
  - CI `desktop-release.yml`：`desktop-v*` tag 触发，OS 矩阵 `vpk pack` + 上传同一 Release

### Changed

- **升级 .NET 9 → .NET 10 LTS**；FluentAvaloniaUI 2.2 → 3.0.0-preview2（匹配 Avalonia 12）
- **全局搜索改造**：实时预览 Flyout + 搜索结果详情页重做（Web + 桌面端）
- **发版 tag 改为对称双前缀**：Web/Docker 走 `web-v*`（原 `v*`），桌面端走 `desktop-v*`；改 Core 时两端同升、号对齐
- 桌面端标签选择器改为**两级浏览**（顶层分组 → 组内标签），避免全量铺墙卡顿；关联媒体搜索改为大小写不敏感；文件过滤高级规则改为客户端可编辑

### Fixed

- **任务树构建 O(N²) → O(N)**，修复任务页大批量卡顿
- 封面图片不显示 / 二次丢失修复（`.cache` 启动清空 + image cache 漂移链 + `InDatabase` 短路与入库路径冲突）
- `config.yaml` bootstrap 并发安全
- `ImageService` 直出内嵌 `Image.Content` BLOB
- 桌面端：选择器对话框宽度裁切、安装后启动弹控制台窗口（`OutputType` Exe → WinExe）

### Removed

- 移除旧的 MAUI Blazor Hybrid 桌面端实现（由 Avalonia 重写取代）

### Notes

- 桌面端 **Windows 优先**完整可用（含自动更新）；macOS / Linux 为 best-effort（产物可下载，mac arm64 自动更新本期未接通）
- 桌面端**不签名**：Windows 首次启动 SmartScreen、macOS Gatekeeper 需用户手动放行（见 [桌面端安装](docs/user-guide/14-desktop-install.md)）
- Velopack 安装包 packId 为 `NineKgToolsDesktop`，与数据目录 `NineKgTools.Desktop` 隔离，**卸载不删用户数据**

---

## [0.1.0] - 2026/4/30

> 按 SemVer 0.x 表示 API 仍在迭代，破坏性变更在 0.2 / 0.3 等小版本里允许。

### Added

#### 核心系统

- 基于 .NET 9 + Blazor Server + MudBlazor 8 的智能媒体管理 Web 端，端口默认 23333
- 五大媒体类型统一管理：音频 / 视频 / 游戏 / 图片 / 文本
- 完整实体模型：媒体 / 标签 / 创作者 / 社团 / 收藏夹 / 评分 / 封面

#### 识别与搜索

- 三大识别源接入：DLsite（HTML 爬取）、Bangumi（REST API）、Steam（公开 Storefront API）
- 按媒体类型独立配置识别源优先级，可在 `/website` 页面拖拽调整
- AI 驱动识别 + 向量语义搜索（Microsoft Semantic Kernel + OpenAI Embedding + SqliteVec）
- 标签向量化 + 多级匹配（精确 / 包含 / 规范化 / 模糊 / 向量）
- jieba.NET 中文分词支持
- **识别诊断快照**：每次识别自动记录关键词切分、尝试的网站、Top 5 候选、命中分数、跳过原因；任务详情 Tab 可视化呈现
- 全局搜索（媒体 / 标签 / 创作者 / 社团 多类型聚合）

#### 工作流

- **待识别 / 待入库** 双 Tab 工作流，PendingIdentification 表持久化序列化的 MediaBase
- **手动添加媒体**（识别源搜不到的冷门资源）支持多入口共享 Helper
- **监视文件夹**自动入库（FileSystemWatcher 与批量识别解耦，部分失败不阻断监控）
- 批量操作（识别 / 入库 / 删除 / 丢弃）+ 全页锁定防止并发污染
- 标签映射管理（识别源原始 tag → 自定义标签）
- 收藏夹 / 创作者 / 社团 三套实体管理

#### 任务系统

- Hangfire 双 BackgroundJobServer 架构（主队列 + identification 队列专用）
- 父子任务递归展示 + 5 档优先级（critical → background）
- 实时进度报告 + 运行中任务面板
- 5 个内置定时任务（CacheCleanup / MediaCleanup / TagVectorSync / MediaVectorSync / PendingIdentificationCleanup）

#### UI / UX

- 自研统一弹窗体系 `NineKgConfirmDialog`，替代项目里全部 19 处默认 `ShowMessageBox` 调用
- 4 种确认 intent（Info / Affirmative / Destructive / DestructiveBatch）
- 模块化 CSS（variables / utilities / components / pages 四层）
- 深色主题为默认，响应式适配桌面与移动

#### 部署

- Docker 容器化部署：多阶段 Dockerfile + docker-compose.yml + .env.example
- **Windows 便携版**（self-contained multi-file + ReadyToRun，~120 MB zip）：解压双击即用，不依赖系统 .NET 安装；启动无解压等待
- 启动账号默认 `admin / admin`，可通过 `NT_USER` / `NT_PASSWORD` 环境变量覆盖
- GHCR 镜像自动发布（tag 触发）

#### 项目治理

- MIT License + Contributor Covenant 2.1
- GitHub Actions 三件套：CI（PR build + test）、Docker（tag 触发推 GHCR）、Release（tag 触发产 GitHub Release + Windows zip）
- Issue / PR 模板（YAML 表单式）
- Playwright 自动化截图（4K UHD）
- 完整中文文档：配置参考、tags.yaml 字典、AI 系统、媒体识别流程、任务管理架构、前端设计指南

### Security

- `Config/config.yaml` 不再追踪进 git；敏感字段通过 `OPENAI_API_KEY` 环境变量覆盖
- 默认数据库行为改为**保留**：原 `EnsureDeletedAsync` 改为仅在 `NINEKG_RESET_DB=true` 时执行，避免容器重启丢数据

### Notes

- **桌面端（NineKgTools.Desktop, MAUI Blazor Hybrid）本版本编译通过但未发布二进制**，计划在后续小版本里以 Windows MSIX + portable zip 形式发布
- Docker 镜像不内置 Chromium（体积考量）；`config.yaml` 的 `dlsite.use_selenium_for_rating` 在容器内不可用，主流程用 HTML / REST API 直抓不受影响
- 内置 `tags.yaml` 标签字典源自老版本 DLsite 网站爬取整理（含 R18 标签），用作一般媒体管理建议替换；详见 [`docs/reference/tags-yaml.md`](docs/reference/tags-yaml.md)

---

[Unreleased]: https://github.com/hphphp123321/NineKgTools/compare/web-v0.2.2...HEAD
[0.2.2]: https://github.com/hphphp123321/NineKgTools/compare/desktop-v0.2.1...web-v0.2.2
[0.2.1]: https://github.com/hphphp123321/NineKgTools/compare/web-v0.2.0...desktop-v0.2.1
[0.2.0]: https://github.com/hphphp123321/NineKgTools/compare/v0.1.0...web-v0.2.0
[0.1.0]: https://github.com/hphphp123321/NineKgTools/releases/tag/v0.1.0
