# NineKgTools 配置参考文档

本文档详细介绍 NineKgTools 项目中所有配置项的作用、类型和默认值。

## 目录

- [概述](#概述)
- [配置组总览](#配置组总览)
- [app - 应用配置](#app---应用配置)
- [database - 数据库配置](#database---数据库配置)
- [log - 日志配置](#log---日志配置)
- [cache - 缓存配置](#cache---缓存配置)
- [ai - AI配置](#ai---ai配置)
- [source - 媒体源配置](#source---媒体源配置)
- [website - 网站配置](#website---网站配置)
- [files - 文件过滤配置](#files---文件过滤配置)
- [tasks - 任务配置](#tasks---任务配置)
- [tag_matching - 标签匹配配置](#tag_matching---标签匹配配置)
- [search - 搜索配置](#search---搜索配置)
- [identification - 识别配置](#identification---识别配置)
- [完整配置示例](#完整配置示例)

---

## 概述

### 配置目录与首次启动

| 启动方式 | 配置目录 |
|---|---|
| 仓库根执行 `dotnet run --project NineKgTools.Web` | 仓库根的 `Config` |
| 发布后的 Web 程序 | 进程工作目录下的 `Config` |
| Docker Compose | 宿主机 `./config` 挂载到 `/app/Config` |
| Avalonia 桌面端 | 平台应用数据目录 `NineKgTools.Desktop/Config`，启用 `.portable` 时为程序旁的 `data/Config` |

[ConfigStore](../../NineKgTools.Core/Core/Services/Configs/ConfigStore.cs) 从 Core 程序集内置的[配置模板](../../Config/config.example.yaml)和[标签表](../../Config/tags.yaml)分别补齐 `config.yaml` 和 `tags.yaml`。启动时不会覆盖已有文件，也不会向上搜索父目录。标签表只在标签库为空时导入。修改已有标签请使用应用内管理功能。

### 保存、重置与升级

- 主配置采用 YAML，字段名严格匹配。旧版 `database.hangfire_path` 已移除。请停服备份后删除这一行，保留 `database.path`。未知字段、空配置或缺少必需分节会阻止启动。
- 直接编辑时先停服，重新启动后生效。Web 设置页和桌面端保存时会重新序列化整个文件，原注释及排版可能改变。保存需要配置目录可写，并通过同目录临时文件替换原文件。符号链接和只读文件不能由设置页替换。
- 桌面端重置会将旧主配置备份为 `config.backup.*.yaml`，然后恢复当前版本的内置模板。标签表和数据库保持原样。备份也可能包含凭据，请限制访问。监听端口和后台并发等启动选项需要重启生效。

---

## 配置组总览

| 配置组 | 配置类 | 说明 |
|--------|--------|------|
| `app` | `AppConfig` | 应用基础配置（主机、端口、代理、UA）|
| `database` | `DatabaseConfig` | 数据库路径配置 |
| `log` | `LogConfig` | 日志输出配置 |
| `cache` | `CacheConfig` | 缓存根目录与识别缓存过期时间（启动前通过 yaml 固定，不在前端 Settings 页暴露） |
| `ai` | `AIConfig` | AI 和向量功能配置 |
| `source` | `SourceConfig` | 媒体源文件夹配置 |
| `website` | `WebsiteConfig` | 网站识别优先级配置 |
| `files` | `FilesConfig` | 文件过滤规则配置 |
| `tasks` | `TaskConfig` | 后台任务配置 |
| `tag_matching` | `TagMatchingConfig` | 标签匹配配置 |
| `search` | `SearchConfig` | 搜索功能配置 |
| `identification` | `IdentificationConfig` | 媒体识别配置 |

---

## app - 应用配置

应用程序的基础配置，包括 Web 服务器设置、代理配置等。

### web_host

- **类型**: `string`
- **默认值**: 无（必须配置）
- **说明**: Web 服务器监听的主机地址
- **使用位置**: `Program.cs` 配置 Kestrel 服务器
- **示例**:
  ```yaml
  web_host: 0.0.0.0  # 监听所有网络接口
  # 或
  web_host: "::"     # IPv6 监听所有接口
  # 或
  web_host: 127.0.0.1  # 仅本地访问
  ```

### web_port

- **类型**: `int`
- **默认值**: `23333`
- **说明**: Web 服务器监听的端口号
- **使用位置**: `Program.cs` 配置 Kestrel 服务器
- **示例**:
  ```yaml
  web_port: 23333
  ```

### proxy

代理服务器配置，用于网络请求（如访问 DLsite、Bangumi 等网站）。

#### proxy.proxy_addr

- **类型**: `string?` (可选)
- **默认值**: 空
- **说明**: 代理服务器地址，以 `http://` 或 `https://` 开头
- **使用位置**: `HttpClient` 配置
- **示例**:
  ```yaml
  proxy:
    proxy_addr: http://127.0.0.1:7890
  ```

#### proxy.proxy_user

- **类型**: `string?` (可选)
- **默认值**: 空
- **说明**: 代理服务器认证用户名
- **示例**:
  ```yaml
  proxy:
    proxy_user: username
  ```

#### proxy.proxy_password

- **类型**: `string?` (可选)
- **默认值**: 空
- **说明**: 代理服务器认证密码
- **示例**:
  ```yaml
  proxy:
    proxy_password: password123
  ```

### user_agent

- **类型**: `string?` (可选)
- **默认值**: 无
- **说明**: HTTP 请求使用的浏览器 User-Agent 标识
- **使用位置**: `HttpClient` 请求头配置，网站爬取服务
- **示例**:
  ```yaml
  user_agent: Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36
  ```

---

## database - 数据库配置

SQLite 数据库文件路径配置。

### path

- **类型**: `string`
- **默认值**: `Database/database.db`
- **说明**: 主数据库文件保存路径（存储媒体、标签等数据）
- **使用位置**: `MediaDbContext` Entity Framework Core 数据库上下文
- **示例**:
  ```yaml
  path: Database/database.db
  ```

Web 和桌面端的 Hangfire 队列都存储在进程内存中。重启后按配置扫描监控目录，需要再次执行的手动任务请重新提交。

---

## log - 日志配置

Serilog 日志框架配置。

### log_types

- **类型**: `IEnumerable<LogType>`
- **可选值**: `Console`, `File`, `Server`
- **默认值**: 无（必须配置）
- **说明**: 日志输出类型，可同时配置多个
- **使用位置**: `Program.cs` Serilog 配置
- **示例**:
  ```yaml
  log_types:
    - Console  # 输出到控制台
    - File     # 输出到文件
  ```

### log_path

- **类型**: `string`
- **默认值**: 无
- **说明**: 日志文件保存目录路径（当 log_types 包含 File 时使用）
- **使用位置**: Serilog 文件 Sink 配置
- **示例**:
  ```yaml
  log_path: Logs/
  ```

### log_server

- **类型**: `string`
- **默认值**: 无
- **说明**: 日志服务器地址（当 log_types 包含 Server 时使用），如群晖 Syslog 服务器
- **使用位置**: Serilog 远程日志 Sink
- **示例**:
  ```yaml
  log_server: 192.168.1.100:514
  ```

### log_level

- **类型**: `LogEventLevel` (Serilog 枚举)
- **可选值**: `Verbose`, `Debug`, `Information`, `Warning`, `Error`, `Fatal`
- **默认值**: 无
- **说明**: 日志记录的最低级别
- **使用位置**: Serilog 最小级别配置
- **示例**:
  ```yaml
  log_level: Debug
  ```

### log_template

- **类型**: `string`
- **默认值**: 无
- **说明**: 日志输出格式模板
- **使用位置**: Serilog 输出模板配置
- **示例**:
  ```yaml
  log_template: '{Timestamp:yyyy-MM-dd HH:mm:ss} [{Level:u4}] {Method}: {Message:lj} - {SourceFile}:{LineNumber}{NewLine}{Exception}'
  ```

---

## cache - 缓存配置

[缓存配置](../../NineKgTools.Core/Core/Services/Configs/CacheConfig.cs) 在启动时从 YAML 读取。

| 配置键 | 默认值 | 用途 |
|---|---|---|
| `cache.path` | `.cache/` | 缓存根目录。图片副本使用其中的 `Images/sha256` 子目录 |
| `cache.expiration_minutes` | `30` | 识别结果的有效分钟数。图片文件的保留天数另见 [cache_cleanup](#cache_cleanup) |

```yaml
cache:
  path: .cache/
  expiration_minutes: 30
```

---

## ai - AI配置

AI 功能和向量数据库配置。

### use_ai

- **类型**: `bool`
- **默认值**: 无
- **说明**: 是否启用 AI 功能
- **使用位置**: AI 相关服务的总开关
- **示例**:
  ```yaml
  use_ai: true
  ```

### use_ai_for_keyword_splitting

- **类型**: `bool`
- **默认值**: 无
- **说明**: 是否使用 AI 进行关键词切分
- **使用位置**: 搜索服务、关键词提取
- **示例**:
  ```yaml
  use_ai_for_keyword_splitting: true
  ```

### open_ai

OpenAI API 配置。

#### open_ai.api_key

- **类型**: `string?` (可选)
- **默认值**: 无
- **说明**: OpenAI API Key，如果为空会从环境变量 `OPENAI_API_KEY` 获取
- **使用位置**: OpenAI 服务配置
- **示例**:
  ```yaml
  open_ai:
    api_key: sk-xxxxxxxxxxxxxxxxxxxxxxxx
  ```

#### open_ai.api_version

- **类型**: `string`
- **默认值**: `v1`
- **说明**: OpenAI API 版本，即 base domain 后面的路径后缀
- **使用位置**: OpenAI API 请求 URL 构建
- **示例**:
  ```yaml
  open_ai:
    api_version: v1
  ```

#### open_ai.default_model

- **类型**: `string`
- **默认值**: `gpt-4o-mini`
- **说明**: 默认使用的 AI 模型
- **使用位置**: OpenAI API 请求
- **示例**:
  ```yaml
  open_ai:
    default_model: gpt-4o-mini
  ```

#### open_ai.base_domain

- **类型**: `string`
- **默认值**: `https://api.openai.com`
- **说明**: OpenAI API 基础域名，注意不能有域名后面的路径后缀
- **使用位置**: OpenAI API 请求 URL 构建
- **示例**:
  ```yaml
  open_ai:
    base_domain: https://api.openai.com
    # 或使用第三方代理
    base_domain: https://api.example.com/
  ```

### vector

向量功能配置（统一管理所有向量相关设置）。

#### vector.enable

- **类型**: `bool`
- **默认值**: `true`
- **说明**: 向量功能总开关
- **使用位置**: 向量服务初始化
- **示例**:
  ```yaml
  vector:
    enable: true
  ```

#### vector.media

媒体向量配置。

##### vector.media.enable

- **类型**: `bool`
- **默认值**: `true`
- **说明**: 是否启用媒体向量（包括索引和搜索）
- **使用位置**: 媒体向量服务
- **示例**:
  ```yaml
  vector:
    media:
      enable: true
  ```

##### vector.media.min_similarity

- **类型**: `double`
- **默认值**: `0.7`
- **说明**: 媒体向量搜索最小相似度阈值
- **取值范围**: 0-1
- **使用位置**: 媒体向量搜索服务
- **示例**:
  ```yaml
  vector:
    media:
      min_similarity: 0.7
  ```

#### vector.tag

标签向量配置。

##### vector.tag.enable

- **类型**: `bool`
- **默认值**: `true`
- **说明**: 是否启用标签向量（包括匹配和搜索）
- **使用位置**: 标签向量服务
- **示例**:
  ```yaml
  vector:
    tag:
      enable: true
  ```

##### vector.tag.similarity_threshold

- **类型**: `double`
- **默认值**: `0.05`
- **说明**: 标签匹配相似度阈值
- **取值范围**: 0-1
- **使用位置**: 标签匹配服务
- **示例**:
  ```yaml
  vector:
    tag:
      similarity_threshold: 0.05
  ```

##### vector.tag.search_top_k

- **类型**: `int`
- **默认值**: `3`
- **说明**: 向量搜索返回的最大结果数
- **使用位置**: 标签向量搜索服务
- **示例**:
  ```yaml
  vector:
    tag:
      search_top_k: 3
  ```

#### vector.search

向量搜索配置。

##### vector.search.weight

- **类型**: `double`
- **默认值**: `0.6`
- **说明**: 向量搜索在综合搜索结果中的权重
- **取值范围**: 0-1
- **使用位置**: 混合搜索服务
- **示例**:
  ```yaml
  vector:
    search:
      weight: 0.6
  ```

#### vector.db

向量数据库配置。

##### vector.db.provider

- **类型**: `string`
- **默认值**: `sqlite`
- **说明**: 向量数据库提供者
- **使用位置**: 向量数据库服务初始化
- **示例**:
  ```yaml
  vector:
    db:
      provider: sqlite
  ```

##### vector.db.connection_string

- **类型**: `string`
- **默认值**: `Data Source=Database/vectors.db`
- **说明**: 向量数据库连接字符串
- **使用位置**: 向量数据库连接
- **示例**:
  ```yaml
  vector:
    db:
      connection_string: Data Source=Database/vectors.db
  ```

##### vector.db.dimension

- **类型**: `int`
- **默认值**: `1536`
- **说明**: 向量维度（需与嵌入模型输出维度匹配）
- **使用位置**: 向量数据库表创建
- **示例**:
  ```yaml
  vector:
    db:
      dimension: 1536
  ```

##### vector.db.batch_size

- **类型**: `int`
- **默认值**: `100`
- **说明**: 批量处理大小
- **使用位置**: 向量同步任务
- **示例**:
  ```yaml
  vector:
    db:
      batch_size: 100
  ```

---

## source - 媒体源配置

媒体源文件夹监控配置。

### watch_folders

- **类型**: `List<string>`
- **默认值**: 空列表
- **说明**: 监控的文件夹路径列表，系统会自动扫描这些文件夹中的媒体文件
- **使用位置**: 文件夹监控服务、媒体源扫描服务
- **示例**:
  ```yaml
  watch_folders:
    - F:\Videos
    - E:\Games
    - D:\Music
  ```

---

## website - 网站配置

网站识别优先级和各网站的具体配置。内置站点继续使用 `dlsite.enable`、`bangumi.enable` 和 `steam.enable`。站点名忽略大小写，查询顺序取决于优先级列表。

### extensions

可选的扩展站点开关，键为代码中已注册的站点名，值为布尔值。只使用内置站点时无需此项。仅在 YAML 里写入名称无法安装新站点。以下示例只用于[模拟站点](../../NineKgTools.Desktop.Tests/ExampleWebsite.cs)测试。

```yaml
website:
  extensions:
    ExampleAudio: true
  priority:
    audio: [ExampleAudio, DLsite]
```

回退到不支持扩展的旧版本时，恢复先前的配置备份，或移除 `website.extensions` 和优先级中的扩展站点名。

### priority

不同媒体类型的网站识别优先级配置。

#### priority.audio

- **类型**: `List<string>`
- **默认值**: 空列表
- **说明**: 音频类型媒体的网站识别顺序
- **示例**:
  ```yaml
  priority:
    audio:
      - DLsite
  ```

#### priority.video

- **类型**: `List<string>`
- **默认值**: 空列表
- **说明**: 视频类型媒体的网站识别顺序
- **示例**:
  ```yaml
  priority:
    video:
      - DLsite
      - Bangumi
  ```

#### priority.game

- **类型**: `List<string>`
- **默认值**: 空列表
- **说明**: 游戏类型媒体的网站识别顺序
- **示例**:
  ```yaml
  priority:
    game:
      - DLsite
      - Bangumi
  ```

#### priority.text

- **类型**: `List<string>`
- **默认值**: 空列表
- **说明**: 文本类型媒体的网站识别顺序
- **示例**:
  ```yaml
  priority:
    text:
      - Bangumi
  ```

#### priority.picture

- **类型**: `List<string>`
- **默认值**: 空列表
- **说明**: 图片类型媒体的网站识别顺序
- **示例**:
  ```yaml
  priority:
    picture:
      - DLsite
      - Bangumi
  ```

#### priority.unknown

- **类型**: `List<string>`
- **默认值**: 空列表
- **说明**: 未知类型媒体的默认识别顺序
- **示例**:
  ```yaml
  priority:
    unknown:
      - DLsite
      - Bangumi
  ```

### dlsite

DLsite 网站配置。

#### dlsite.enable

- **类型**: `bool`
- **默认值**: 无
- **说明**: 是否启用 DLsite 网站识别
- **使用位置**: DLsite 服务
- **示例**:
  ```yaml
  dlsite:
    enable: true
  ```

#### dlsite.use_selenium_for_rating

- **类型**: `bool`
- **默认值**: 无
- **说明**: 是否使用 Selenium 获取评分（用于获取需要 JavaScript 渲染的评分数据）
- **使用位置**: DLsite 服务
- **示例**:
  ```yaml
  dlsite:
    use_selenium_for_rating: false
  ```

### bangumi

Bangumi 网站配置。

#### bangumi.enable

- **类型**: `bool`
- **默认值**: 无
- **说明**: 是否启用 Bangumi 网站识别
- **使用位置**: Bangumi 服务
- **示例**:
  ```yaml
  bangumi:
    enable: true
  ```

#### bangumi.api_key

- **类型**: `string`
- **默认值**: 空字符串
- **说明**: Bangumi API Key，从 https://next.bgm.tv/demo/access-token 申请。启用站点但留空时，请求不携带令牌。访问受限条目可能需要令牌。
- **使用位置**: Bangumi API 请求
- **示例**:
  ```yaml
  bangumi:
    api_key: your_api_key_here
  ```

#### bangumi.prefer_chinese_title

- **类型**: `bool`
- **默认值**: `false`
- **说明**: 入库标题优先用 Bangumi 条目的中文名。条目没有中文名时仍用原名。没用上的那个名字保留在别名里，两个都能搜到。查找时原名和中文名都会参与比较，与这个设置无关。修改后只影响之后识别的作品
- **使用位置**: Bangumi 服务
- **示例**:
  ```yaml
  bangumi:
    prefer_chinese_title: true
  ```

### steam

Steam 网站配置。只用于游戏。

#### steam.enable

- **类型**: `bool`
- **默认值**: 示例配置为 `true`
- **说明**: 是否启用 Steam 网站识别
- **使用位置**: Steam 服务
- **示例**:
  ```yaml
  steam:
    enable: true
  ```

#### steam.language

- **类型**: `string`
- **默认值**: `schinese`
- **说明**: 请求语言，影响名称和描述的本地化。常见值：`schinese`、`english`、`japanese`
- **示例**:
  ```yaml
  steam:
    language: schinese
  ```

#### steam.country_code

- **类型**: `string`
- **默认值**: `us`
- **说明**: 国家代码，影响价格和发行区域。部分游戏在 `cn` 区未开放，推荐使用 `us`
- **示例**:
  ```yaml
  steam:
    country_code: us
  ```

---

## files - 文件过滤配置

文件过滤规则配置，用于扫描媒体源时过滤不需要的文件。

### minimum_file_size

- **类型**: `long`
- **默认值**: `1024` (1KB)
- **说明**: 最小文件大小（字节），小于此大小的文件将被忽略
- **使用位置**: 文件扫描服务
- **示例**:
  ```yaml
  minimum_file_size: 0  # 不限制最小大小
  ```

### ignored_files

- **类型**: `List<string>`
- **默认值**: `["Thumbs.db", ".DS_Store", "desktop.ini", ".gitkeep", ".gitignore"]`
- **说明**: 忽略的文件名列表（精确匹配，不区分大小写）。NAS 和系统自己用的文件夹总是忽略，不用写在这里：`@eaDir`、`@Recycle`、`@Recently-Snapshot`、`#recycle`、`#snapshot`、`$RECYCLE.BIN`、`.Trash`、`.Trashes`、`.Trash-<用户编号>`、`System Volume Information`、`lost+found`
- **使用位置**: 文件扫描服务
- **示例**:
  ```yaml
  ignored_files:
    - Thumbs.db
    - .DS_Store
    - desktop.ini
    - .gitkeep
    - .gitignore
  ```

### ignored_patterns

- **类型**: `List<string>`
- **默认值**: `[".*", "~*", "*.tmp", "*.temp", "*.cache", "*.log", "*.bak", "*.swp"]`
- **说明**: 忽略的文件名模式，支持简单通配符（`*` 匹配任意字符）
- **使用位置**: 文件扫描服务
- **示例**:
  ```yaml
  ignored_patterns:
    - .*        # 所有以点开头的文件
    - '*.tmp'   # 所有.tmp扩展名的文件
    - '*.temp'  # 所有.temp扩展名的文件
    - '*.cache' # 所有.cache扩展名的文件
    - '*.log'   # 所有.log扩展名的文件
    - '*.bak'   # 所有.bak扩展名的文件
    - '*.swp'   # vim临时文件
    - '*.swo'   # vim临时文件
  ```

### skip_hidden_files

- **类型**: `bool`
- **默认值**: `true`
- **说明**: 是否跳过隐藏文件
- **使用位置**: 文件扫描服务
- **示例**:
  ```yaml
  skip_hidden_files: true
  ```

### skip_system_files

- **类型**: `bool`
- **默认值**: `true`
- **说明**: 是否跳过系统文件
- **使用位置**: 文件扫描服务
- **示例**:
  ```yaml
  skip_system_files: true
  ```

### allowed_extensions

- **类型**: `List<string>`
- **默认值**: 空列表
- **说明**: 允许的文件扩展名列表，为空表示允许所有扩展名
- **使用位置**: 文件扫描服务
- **示例**:
  ```yaml
  allowed_extensions: []  # 允许所有扩展名
  # 或限制特定扩展名
  allowed_extensions:
    - .mp4
    - .mkv
    - .avi
  ```

---

## tasks - 任务配置

后台任务和定时任务配置。

### scheduled_tasks

- **类型**: `List<ScheduledTaskConfig>`
- **默认值**: 空列表
- **说明**: 定时任务配置列表
- **使用位置**: 定时任务调度服务

每个定时任务包含以下字段：

| 字段 | 类型 | 说明 |
|------|------|------|
| `name` | `string` | 任务名称 |
| `type` | `string` | 任务类型（对应 `[ScheduledTask]` 特性的 Key）|
| `cron` | `string` | Cron 表达式 |
| `enabled` | `bool` | 是否启用 |
| `description` | `string?` | 任务描述 |
| `parameters` | `Dictionary<string, object>?` | 任务参数 |
| `timeout_override` | `int?` | 覆盖默认超时时间（分钟）|
| `priority` | `string?` | 任务优先级 |

**示例**:
```yaml
scheduled_tasks:
  - name: CacheCleanup
    type: CacheCleanup
    cron: 0 0 * * *  # 每天午夜执行
    enabled: true
    description: 清理未使用的图片缓存、更新图片哈希值并清理过期文件
  - name: TagVectorSync
    type: TagVectorSync
    cron: 0 */6 * * *  # 每6小时执行
    enabled: true
    description: 同步标签数据到向量数据库
    parameters:
      batch_size: 100
      force_update: false
      cleanup_orphans: false
```

**可用的任务类型**:

| type | 说明 |
|------|------|
| `CacheCleanup` | 缓存清理任务 |
| `MediaCleanup` | 检查疑似缺失的媒体，仅报告并保留记录 |
| `TagVectorSync` | 标签向量同步任务 |
| `MediaVectorSync` | 媒体向量同步任务 |

#### 向量同步参数

[媒体和标签向量同步](../architecture/ai-system.md#53-孤立向量清理)分别读取自己任务下的 `parameters`。

| 参数 | 默认行为 | 取值与限制 |
|---|---|---|
| `batch_size` | 采用向量库配置 | 1 到 1000 的整数 |
| `force_update` | `false` | 开启后强制走生成流程，可复用嵌入缓存 |
| `cleanup_orphans` | `false` | 开启后，仅在全量同步成功且没有检测到中途变更时回收失去归属的向量 |
| `media_type` | `All` | 仅媒体任务可用。选用 `Audio`、`Video`、`Game`、`Picture`、`Text` 时须关闭清理 |

**升级提示**　此前被忽略的 `cleanup_orphans: true` 现在会生效。开启前请核对媒体主库和向量库的配对关系。若主库来自较早的备份，请先关闭清理并确认恢复结果。

### retry_count

- **类型**: `int`
- **默认值**: `3`
- 排队任务可重试的次数，首次执行不占次数。配置示例使用 `0`，缺省值为 `3`。后续重试依次延迟 5、10、20 秒，实际启动时间受队列轮询及负载影响。明确无匹配、仅缓存未命中、入库冲突和取消不会自动重试。
- **示例**:
  ```yaml
  retry_count: 3
  ```

### max_concurrent_identification_tasks

- **类型**: `int`
- **默认值**: `5`
- 每个宿主内单项识别任务的并发上限。包括延迟重试和任务服务的立即执行入口。两端均在启动时读取，最小值为 1。示例配置填写 `8`，省略字段时使用 `5`。批次派发和目录监控使用普通队列。
- **示例**:
  ```yaml
  max_concurrent_identification_tasks: 5
  ```

### cache_cleanup

运行 `CacheCleanup` 时，先回收没有任何作品或头像引用的图片记录，再尝试从本地补齐在用图片的摘要和尺寸。数据库清理失败时保留文件。以下两个开关控制按天数清理，关闭后仍会回收孤立记录和可核实的孤立缓存。

新图片缓存位于 `cache.path` 下的 `Images/sha256` 目录。清理只处理命名和内容摘要都符合规则的缓存副本，以及程序写入时遗留的临时文件。不会按后缀递归清理整个缓存根目录。用户原图、旧版目录、链接及无法确认归属的文件留在原处，升级后这部分磁盘占用可能持续存在。

#### cache_cleanup.max_age_days

保留天数只在 `tasks.cache_cleanup.max_age_days` 设置。升级时请把 `CacheCleanup` 任务内的 `parameters.max_age_days` 移到这里。值为 `0` 时关闭按天数清理。

- **类型**: `int`
- **默认值**: `0`
- **说明**: 缓存文件最大保留天数，0 表示不按时间清理
- **示例**:
  ```yaml
  cache_cleanup:
    max_age_days: 0
  ```

#### cache_cleanup.cleanup_image_cache

- **类型**: `bool`
- **默认值**: `true`
- 仅当缓存超过保留天数，且每条引用对应的库内原始字节都能通过 SHA-256 校验时，才删除仍在使用的副本。下次读取时可离线重建。只有远端地址或本地唯一副本时保留。
- **示例**:
  ```yaml
  cache_cleanup:
    cleanup_image_cache: true
  ```

#### cache_cleanup.cleanup_temp_files

- **类型**: `bool`
- **默认值**: `true`
- 只回收图片缓存目录内存在超过 1 天的 `ninekg-<GUID>.tmp` 文件。这类文件是写入中断留下的残片，回收时间固定为 1 天，不受 `max_age_days` 影响（`max_age_days: 0` 时同样会回收）。其他目录中的同名文件及通用的 `*.tmp`、`*.cache` 文件保持原样。
- **示例**:
  ```yaml
  cache_cleanup:
    cleanup_temp_files: true
  ```

---

## tag_matching - 标签匹配配置

标签匹配算法配置。

### enable_fuzzy_matching

- **类型**: `bool`
- **默认值**: `true`
- **说明**: 是否启用模糊匹配
- **使用位置**: 标签匹配服务
- **示例**:
  ```yaml
  enable_fuzzy_matching: true
  ```

### similarity_threshold

- **类型**: `double`
- **默认值**: `0.7`
- **说明**: 相似度匹配阈值
- **取值范围**: 0-1
- **使用位置**: 标签匹配服务
- **示例**:
  ```yaml
  similarity_threshold: 0.7
  ```

### enable_contains_matching

- **类型**: `bool`
- **默认值**: `true`
- **说明**: 是否启用包含匹配
- **使用位置**: 标签匹配服务
- **示例**:
  ```yaml
  enable_contains_matching: true
  ```

### enable_normalized_matching

- **类型**: `bool`
- **默认值**: `true`
- **说明**: 是否启用规范化匹配
- **使用位置**: 标签匹配服务
- **示例**:
  ```yaml
  enable_normalized_matching: true
  ```

### max_match_results

- **类型**: `int`
- **默认值**: `5`
- **说明**: 返回的最大匹配结果数
- **使用位置**: 标签匹配服务
- **示例**:
  ```yaml
  max_match_results: 5
  ```

### log_match_details

- **类型**: `bool`
- **默认值**: `false`
- **说明**: 是否记录匹配详情（用于调试）
- **使用位置**: 标签匹配服务
- **示例**:
  ```yaml
  log_match_details: false
  ```

---

## search - 搜索配置

全局搜索功能配置。

### enable_global_search

- **类型**: `bool`
- **默认值**: `true`
- **说明**: 是否启用全局搜索功能
- **使用位置**: 搜索服务
- **示例**:
  ```yaml
  enable_global_search: true
  ```

### enable_search_cache

- **类型**: `bool`
- **默认值**: `true`
- 开启后，在[复用缓存](../development/search-system.md#缓存与恢复)前核对主库提交版本。语义搜索还会核对向量库。无法读取版本时跳过缓存。
- **使用位置**: 搜索服务
- **示例**:
  ```yaml
  enable_search_cache: true
  ```

### cache_expiration_minutes

- **类型**: `int`
- **默认值**: `5`
- **说明**: 搜索缓存过期时间（分钟）
- **使用位置**: 搜索缓存服务
- **示例**:
  ```yaml
  cache_expiration_minutes: 5
  ```

### max_concurrent_searches

- **类型**: `int`
- **默认值**: `10`
- **说明**: 最大并发搜索数量限制
- **使用位置**: 搜索服务
- **示例**:
  ```yaml
  max_concurrent_searches: 10
  ```

### default_max_results_per_type

- **类型**: `int`
- **默认值**: `20`
- **说明**: 每种类型默认最大结果数
- **使用位置**: 搜索服务
- **示例**:
  ```yaml
  default_max_results_per_type: 20
  ```

### default_min_relevance_score

- **类型**: `double`
- **默认值**: `0.3`
- **说明**: 默认最小相关性分数阈值，低于此分数的搜索结果将被过滤掉
- **取值范围**: 0-1
- **使用位置**: 全局搜索服务
- **示例**:
  ```yaml
  default_min_relevance_score: 0.3
  ```

#### 相关度与数量

请求省略最低分和每类最大结果数时才使用配置。Web 搜索结果页默认请求每类 50 项。`score` 与 `limit` 可分别指定本次的最低分和数量。

名称和标题精确匹配得满分。别名、简介和描述的权重分别为 0.9、0.7、0.6。向量先通过各自的相似度阈值。文本和向量都达到最低分时，使用 `ai.vector.search.weight` 加权，精确名称和标题保留满分。单项达标时保留较高分。每类按排序结果截取。详见[全局搜索](../development/search-system.md)。

### search_timeout_seconds

- **类型**: `int`
- **默认值**: `30`
- **说明**　整次搜索的超时时间，单位为秒，包含排队时间。向量阶段最多使用剩余时间的一半，且最多 5 秒。向量阶段超时后继续查关键词。整次超时会显示错误。
- **使用位置**: 搜索服务
- **示例**:
  ```yaml
  search_timeout_seconds: 30
  ```

### text_search

文本搜索相关配置。

#### text_search.enable_highlighting

- **类型**: `bool`
- **默认值**: `true`
- **说明**: 是否启用搜索结果高亮显示
- **使用位置**: 搜索结果渲染
- **示例**:
  ```yaml
  text_search:
    enable_highlighting: true
  ```

#### text_search.highlight_tag

- **类型**: `string`
- **默认值**: `<mark>`
- **说明**　Web 搜索预览支持 `<mark>`、`<strong>`、`<em>`、`<b>`、`<i>`。其他值使用 `<mark>`。
- **使用位置**: 搜索结果渲染
- **示例**:
  ```yaml
  text_search:
    highlight_tag: <mark>
  ```

---

## identification - 识别配置

媒体识别默认配置。

### skip_cache

- **类型**: `bool`
- **默认值**: `false`
- **说明**: 是否跳过缓存，强制重新识别
- **使用位置**: 媒体识别服务
- **示例**:
  ```yaml
  skip_cache: false
  ```

### timeout_seconds

- **类型**: `int`
- **默认值**: `30`
- **说明**: 单个网站的识别超时时间（秒）
- **使用位置**: 媒体识别服务
- **示例**:
  ```yaml
  timeout_seconds: 30
  ```

### min_similarity

- **类型**: `double`
- **默认值**: 无
- **说明**: 最小相似度阈值，低于此值的搜索结果将被忽略
- **取值范围**: 0-1
- **使用位置**: 网站识别搜索服务（DLsite、Bangumi）
- **示例**:
  ```yaml
  min_similarity: 0.6
  ```

### strategy

- **类型**: `IdentificationStrategy` (枚举)
- **可选值**: `Auto`, `Manual`, `Hybrid`, `ForceRefresh`, `CacheOnly`, `Quick`
- **默认值**: `Auto`
- **说明**: 识别策略
- **使用位置**: 媒体识别服务
- **策略说明**:
  - `Auto` 按配置顺序尝试。显式指定站点时仅查该站。
  - `Manual` 要求站点和对应的 ID，适用于单项识别。
  - `Hybrid` 优先尝试指定站点，失败时按覆盖列表或分类优先级继续。
  - `ForceRefresh` 绕过已有记录和缓存读取。
  - `CacheOnly` 仅查本地，未命中也不联网。
  - `Quick` 依次查询各站点，使用配置的 `timeout_seconds`。
- **示例**:
  ```yaml
  strategy: Auto
  ```

### website_priority_override

- **类型**: `List<string>?` (可选)
- **默认值**: 空
- **说明**: 覆盖默认的网站优先级列表
- **使用位置**: 媒体识别服务
- **示例**:
  ```yaml
  website_priority_override:
    - Bangumi
    - DLsite
  ```

### auto_add_to_database

- **类型**: `bool`
- **默认值**: `true`
- **说明**: 识别完成后是否自动添加到数据库
- **使用位置**: 媒体识别服务
- **示例**:
  ```yaml
  auto_add_to_database: true
  ```

### pending_retention_days

- **类型**: `int`
- **默认值**: `30`
- **说明**: 待入库识别结果的保留天数，`0` 表示永不清理。由定时任务 `PendingIdentificationCleanup` 执行，超期的结果被删除，对应来源回到“待识别”
- **使用位置**: 待入库清理任务
- **示例**:
  ```yaml
  pending_retention_days: 30
  ```

---

## 完整配置示例

以下是一个完整的 `config.yaml` 配置文件示例：

```yaml
# Web应用设置
app:
  # 主机地址, 例如: ::
  web_host: 0.0.0.0
  # 端口
  web_port: 23333
  # 代理设置
  proxy:
    # 代理地址，以http://或https://开头
    proxy_addr:
    # 代理用户名
    proxy_user:
    # 代理密码
    proxy_password:
  # 浏览器User-Agent
  user_agent: Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36 Edg/126.0.0.0

# 数据库配置
database:
  # 数据库文件保存路径
  path: Database/database.db

# 日志配置
log:
  # 日志输出类型, 可选值: Console, File, Server
  log_types:
    - Console
    - File
  # 日志文件路径
  log_path: Logs/
  # 日志服务器地址, 例如群晖默认为'群晖ip:514'
  log_server: 192.168.1.100:514
  # 日志级别, 可选值: Verbose, Debug, Information, Warning, Error, Fatal
  log_level: Debug
  # 日志模板
  log_template: '{Timestamp:yyyy-MM-dd HH:mm:ss} [{Level:u4}] {Method}: {Message:lj} - {SourceFile}:{LineNumber}{NewLine}{Exception}'

# 缓存相关配置
cache:
  path: .cache/
  expiration_minutes: 30

# AI相关配置
ai:
  # 是否使用AI
  use_ai: true
  # 是否使用AI进行关键词切分
  use_ai_for_keyword_splitting: true
  # OpenAI配置
  open_ai:
    # OpenAI API Key
    api_key: sk-your-api-key-here
    # OpenAI API版本
    api_version: v1
    # 默认模型
    default_model: gpt-4o-mini
    # OpenAI API基础域名
    base_domain: https://api.openai.com/
  # 向量配置
  vector:
    # 是否启用向量功能
    enable: true
    # 媒体向量配置
    media:
      enable: true
      min_similarity: 0.7
    # 标签向量配置
    tag:
      enable: true
      similarity_threshold: 0.05
      search_top_k: 3
    # 向量搜索配置
    search:
      weight: 0.6
    # 向量数据库配置
    db:
      provider: sqlite
      connection_string: Data Source=Database/vectors.db
      dimension: 1536
      batch_size: 100

# 媒体源相关配置
source:
  # 监控文件夹
  watch_folders:
    - F:\Videos
    - E:\Games

# 网站相关配置
website:
  # 网站识别的优先级
  priority:
    audio:
      - DLsite
    video:
      - DLsite
      - Bangumi
    game:
      - DLsite
      - Steam
      - Bangumi
    text:
      - Bangumi
    picture:
      - DLsite
      - Bangumi
    unknown:
      - DLsite
      - Bangumi
      - Steam
  # Dlsite配置
  dlsite:
    enable: true
    use_selenium_for_rating: false
  # Bangumi配置
  bangumi:
    enable: true
    api_key: your_bangumi_api_key
    prefer_chinese_title: false
  # Steam配置
  steam:
    enable: true
    language: schinese
    country_code: us

# 文件相关配置
files:
  minimum_file_size: 0
  ignored_files:
    - Thumbs.db
    - .DS_Store
    - desktop.ini
    - .gitkeep
    - .gitignore
  ignored_patterns:
    - .*
    - '*.tmp'
    - '*.temp'
    - '*.cache'
    - '*.log'
    - '*.bak'
    - '*.swp'
    - '*.swo'
  skip_hidden_files: true
  skip_system_files: true
  allowed_extensions: []

# 任务相关配置
tasks:
  scheduled_tasks:
    - name: CacheCleanup
      type: CacheCleanup
      cron: 0 0 * * *
      enabled: true
      description: 清理未使用的图片缓存
    - name: MediaCleanup
      type: MediaCleanup
      cron: 0 0 4 * *
      enabled: true
      description: 检查疑似缺失的媒体，仅报告并保留记录
      parameters:
        clean_duplicates: false
    - name: TagVectorSync
      type: TagVectorSync
      cron: 0 */6 * * *
      enabled: true
      description: 同步标签数据到向量数据库
      parameters:
        batch_size: 100
        force_update: false
        cleanup_orphans: false
    - name: MediaVectorSync
      type: MediaVectorSync
      cron: 6 */6 * * *
      enabled: true
      description: 同步媒体数据到向量数据库
      parameters:
        batch_size: 100
        force_update: false
        cleanup_orphans: false
    - name: PendingIdentificationCleanup
      type: PendingIdentificationCleanup
      cron: 0 3 * * *
      enabled: true
      description: 清理超过保留期限的待入库识别结果
  retry_count: 3
  max_concurrent_identification_tasks: 5
  cache_cleanup:
    max_age_days: 0
    cleanup_image_cache: true
    cleanup_temp_files: true

# 标签匹配配置
tag_matching:
  enable_fuzzy_matching: true
  similarity_threshold: 0.7
  enable_contains_matching: true
  enable_normalized_matching: true
  max_match_results: 5
  log_match_details: false

# 搜索配置
search:
  enable_global_search: true
  enable_search_cache: true
  cache_expiration_minutes: 5
  max_concurrent_searches: 10
  default_max_results_per_type: 20
  default_min_relevance_score: 0.3
  search_timeout_seconds: 30
  text_search:
    enable_highlighting: true
    highlight_tag: <mark>

# 识别默认配置
identification:
  skip_cache: false
  timeout_seconds: 30
  min_similarity: 0.6
  strategy: Auto
  website_priority_override:
  auto_add_to_database: true
  pending_retention_days: 30
```

---

## 相关链接

- [`tags.yaml` 标签字典参考](tags-yaml.md) — 内置标签字典的格式、加载时机与自定义指南
- [AI系统架构](../architecture/ai-system.md)
- [媒体识别流程](../architecture/media-identification-flow.md)
- [任务管理系统架构](../architecture/task-management-system.md)
- [前端设计指南](../development/frontend-design.md)
- [搜索系统指南](../development/search-system.md)
