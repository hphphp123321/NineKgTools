# 部署指南

本文档面向**长期自托管、想稳定跑这套系统**的运维。如果你只想 5 分钟跑起来玩玩，看 [README 快速开始](../../README.md#-快速开始)。

> **本文只讲 Web / Docker 服务端。** 如果你要的是本机原生的**桌面端**（Avalonia，Win/Mac/Linux，带托盘 / 右键识别 / 自动更新），那是另一套东西、数据独立、不走 Docker——安装见 [用户指南 → 14 桌面端安装](../user-guide/14-desktop-install.md)。下表的「Windows 便携版」指的是 **Web 应用**的便携 zip（浏览器访问），不是桌面端。

## 部署方式对比

| 方式 | 适合谁 | 优点 | 缺点 |
|---|---|---|---|
| **Docker Compose** | 自托管 / NAS / 服务器 | 一行命令、自动重启、隔离干净 | 镜像不带 Chromium，`use_selenium_for_rating` 不可用 |
| **Windows 便携版** | Windows 单机用户 | 解压双击即用、不依赖 .NET、可用 Chromium | 仅 Windows，未签名 SmartScreen 弹窗一次 |
| **dotnet run** | 开发者 / 调优 | 热重载、易调试 | 需要装 .NET 10 SDK |

---

## 方式 A：Docker Compose（生产推荐）

### 标准部署

以下示例适用于 Linux 普通用户和系统 Docker。请在独立目录部署，避免将源码中的 `Config` 与宿主机的 `config` 混用。使用与镜像版本一致的 Compose 文件。

```bash
mkdir -p ninekg && cd ninekg
mkdir -p data logs config cache media
curl -fLO https://raw.githubusercontent.com/hphphp123321/NineKgTools/main/docker-compose.yml
curl -fLO https://raw.githubusercontent.com/hphphp123321/NineKgTools/main/.env.example
cp .env.example .env
chmod 600 .env
printf 'NINEKG_UID=%s\nNINEKG_GID=%s\n' "$(id -u)" "$(id -g)" >> .env
# 编辑 .env，首次启动前设置 NT_USER 和 NT_PASSWORD
# （NT_PASSWORD 留空时会生成随机密码，写入 ./config/initial-admin-password.txt）
docker compose config --quiet
docker compose up -d
docker compose logs --tail 100 web
curl -fsS http://127.0.0.1:23333/healthz
```

Docker Desktop 可先用默认 UID/GID。使用 rootless Docker 或用户命名空间时，容器与主机的数字身份映射可能不同，请确认容器运行用户能读写挂载目录。旧部署沿用原目录所有者，避免对已有媒体递归改权限。

Compose 默认仅绑定主机回环地址，适合同机浏览器或反向代理。远程访问可用 HTTPS 反代。要在可信局域网直接访问，可在 `.env` 设置 `NINEKG_BIND` 为主机的局域网地址，修改后重新创建容器。内部 `app.web_host` 和 `app.web_port` 保持 `0.0.0.0`、`23333`，外部端口用 `NINEKG_PORT` 设置。

图片的上传和读取接口都需要登录 Cookie。Web 对本机文件操作另有限制。没有请求上下文、无法确定来源或存在 `Forwarded`、`X-Forwarded-For`、`X-Real-IP` 时，Web 禁用本机打开文件和启动程序的操作。使用同机反向代理时务必设置转发头，避免代理的回环地址被误判为本机直连。

### 持久化目录

| 主机 | 容器 | 内容 | 备份建议 |
|---|---|---|---|
| `./data` | `/app/Database` | SQLite 主库、向量数据，以及登录 Cookie 的签名密钥（`keys/`） | 停服备份整个目录 |
| `./logs` | `/app/Logs` | 文件日志 | 按需保留 |
| `./config` | `/app/Config` | `config.yaml` 和 `tags.yaml`；未设置 `NT_PASSWORD` 时还有 `initial-admin-password.txt` | 含密钥，限制访问 |
| `./cache` | `/app/.cache` | 图片、识别结果等 | 保存无法重新下载的图片 |
| `./media` | `/app/media` | 监控目录 | 原始媒体另行备份 |

首次启动会从 Core 内置的模板分别补齐缺失的配置和标签文件。已有文件按原样保留。请勿把空文件当成默认配置，出现 YAML 错误时根据日志给出的行列检查。标签仅在库中没有标签时导入。Hangfire 使用内存队列，重启前请等待运行中的任务结束。

### 反向代理 + HTTPS

容器内是 HTTP，HTTPS 由前置反代终止。**Nginx** 示例：

```nginx
server {
    listen 443 ssl http2;
    server_name media.example.com;

    ssl_certificate     /etc/letsencrypt/live/media.example.com/fullchain.pem;
    ssl_certificate_key /etc/letsencrypt/live/media.example.com/privkey.pem;

    # SignalR (Blazor Server) 长连接
    location / {
        proxy_pass         http://127.0.0.1:23333;
        proxy_http_version 1.1;
        proxy_set_header   Host              $host;
        proxy_set_header   X-Real-IP         $remote_addr;
        proxy_set_header   X-Forwarded-For   $proxy_add_x_forwarded_for;
        proxy_set_header   X-Forwarded-Proto $scheme;

        # WebSocket（Blazor Server SignalR 必需）
        proxy_set_header   Upgrade           $http_upgrade;
        proxy_set_header   Connection        "upgrade";

        # SignalR 默认空闲断连较短，提到 6h 避免误断
        proxy_read_timeout 6h;
        proxy_send_timeout 6h;
    }

    # /healthz 不缓存
    location = /healthz {
        proxy_pass         http://127.0.0.1:23333/healthz;
        proxy_cache_bypass 1;
    }
}
```

**Caddy** 等价（更简单）：

```Caddyfile
media.example.com {
    reverse_proxy 127.0.0.1:23333 {
        flush_interval -1   # 禁缓冲，让 SignalR 实时推送
    }
}
```

### 环境变量参考

| 变量 | 默认 | 说明 |
|---|---|---|
| `NT_USER`、`NT_PASSWORD` | `admin` / 随机生成 | 仅在数据库没有用户时生效。`NT_USER` 留空时用户名为 `admin`。`NT_PASSWORD` 留空时生成随机密码，写入 `Config/initial-admin-password.txt`（仅所有者可读），日志只提示文件位置，修改密码后该文件自动删除。建议在首次建库前自行设置密码 |
| `OPENAI_API_KEY` | 空 | 仅在使用 AI 且配置中没有填写密钥时读取 |
| `NINEKG_UID`、`NINEKG_GID` | `1001 / 1001` | Compose 运行用户和组 |
| `NINEKG_BIND`、`NINEKG_PORT` | `127.0.0.1 / 23333` | Compose 在主机上监听的地址和端口 |
| `NINEKG_DB_AUTO_MIGRATE` | `true` | 关闭后遇到待迁移的已有库时停止启动 |
| `NINEKG_RESET_DB` | `false` | Compose 固定关闭，重置数据库会导致数据丢失 |
| `TZ` | `Asia/Shanghai` | 日志时间戳及定时任务所在时区 |

### 数据库迁移

Web 和桌面端共用迁移入口。升级前先关闭其他会写入该文件的程序，确认挂载目录正确、可写，并备份整个数据库目录和配置。全新路径和确认过的空库会按迁移顺序建表。路径指向错误的空目录也可能创建新库，请先核对数据卷。

- 已有库必须与程序支持的版本匹配。无迁移历史的旧库只有在结构符合已知版本时才会补登历史。已有收藏时间会保留，缺少此列时，旧收藏使用升级时的本地时间。
- `NINEKG_DB_AUTO_MIGRATE=false` 会阻止已有库执行待处理的迁移。此时进程退出，日志给出当前版本和缺少的迁移，Web 不会监听端口，后台服务也不会启动。使用自动重启策略时请停止反复重启的容器。该开关仍允许首次建库和补齐已符合当前版本的旧库历史。
- 启动日志出现“媒体库迁移检查完成”后，`DatabaseCreated` 表示建库，`Migrated` 表示变更已提交，`Baselined` 表示仅补登历史，`AlreadyUpToDate` 表示结构和版本已匹配。
- 遇到未知结构、超前版本、未释放的迁移锁或外键错误时，先核对路径、程序版本、备份及其他写入者。保留现场，不要手工清除历史、迁移锁或 SQLite 日志文件。`NINEKG_RESET_DB=true` 会删除已识别的数据库，不能用于故障恢复。

### 升级到新版本

先记录旧镜像版本或摘要。保留旧 Compose 文件，在原项目目录停止服务。旧部署如果没有挂载 `/app/.cache`，**必须在删除旧容器前**取出需要保留的图片。

```bash
docker compose stop web
mkdir -p cache
# 仅旧容器未挂载缓存时执行，目标使用空目录
docker compose cp web:/app/.cache/. ./cache/
umask 077
ts=$(date +%Y%m%d-%H%M%S)
tar -czf "preupgrade-$ts.tgz" data config cache .env docker-compose.yml
tar -tzf "preupgrade-$ts.tgz"
```

备份后再更新 Compose 文件，保留自己的挂载路径、端口和用户设置。Compose 现在按项目命名容器和网络。若代理或监控依赖旧容器名 `ninekg-web` 或旧网络名 `ninekg`，请在自己的部署文件中明确配置网络和服务地址。检查 `config/config.yaml` 的 `database` 分节，**删除 `hangfire_path` 一行，保留 `path`**。配置加载器会拒绝已移除的字段。确认缓存和配置可由运行用户读写。

```bash
docker compose config --quiet
docker compose pull
docker compose up -d
docker compose logs --since=2m web | grep -E "媒体库|迁移"
docker compose exec web curl -fsS http://127.0.0.1:23333/healthz
```

需要自行选择迁移时机时，可先在 `.env` 设置 `NINEKG_DB_AUTO_MIGRATE=false`。若日志提示缺少迁移，请在维护窗口停服，核对升级前的备份，改为 `true` 并重新创建容器。确认“媒体库迁移检查完成”和“应用已启动”后再恢复访问。此开关不能用作只读检查模式。

**回滚时**停止容器并保留失败现场，在另一目录解开备份，核对 `data` 和 `config` 后使用升级前匹配的镜像和文件一起恢复。主版本升级前另查 [CHANGELOG.md](../../CHANGELOG.md) 中的兼容性说明。

## 方式 B：Windows 便携版

### 部署

1. 下载 [Releases 最新版](https://github.com/hphphp123321/NineKgTools/releases/latest) 的 `NineKgTools-win-x64.zip`
2. 解压到任意目录（如 `D:\NineKgTools\`）
3. 设置 `NT_USER` 和 `NT_PASSWORD`，再双击 `NineKgTools.Web.exe`。首次启动在工作目录创建 `Config`、`Database`、`Logs` 和 `.cache`。没有设置密码时，随机生成的初始密码写在 `Config\initial-admin-password.txt`。
4. 浏览器打开 `http://localhost:23333`。需要 AI 时再配置密钥，详见[配置参考](../reference/config.md)。

### 开机自启动（任务计划程序）

```powershell
$action = New-ScheduledTaskAction -Execute 'D:\NineKgTools\NineKgTools.Web.exe' -WorkingDirectory 'D:\NineKgTools'
$trigger = New-ScheduledTaskTrigger -AtLogon
$principal = New-ScheduledTaskPrincipal -UserId "$env:USERNAME" -RunLevel Limited
Register-ScheduledTask -TaskName "NineKgTools" -Action $action -Trigger $trigger -Principal $principal
```

### Windows Defender 误报

未签名 self-extract exe 偶尔触发误报。如果遇到：

1. 设置 → Windows 安全中心 → 病毒和威胁防护 → "排除项" → 加上 `D:\NineKgTools\`
2. 或提交 Microsoft 误报反馈：[microsoft.com/wdsi/filesubmission](https://www.microsoft.com/wdsi/filesubmission)

### SmartScreen 警告

第一次双击时会弹"已防止启动"。点 "更多信息" → "仍要运行" 即可（Windows 会记住选择）。

### 备份与升级

1. 关闭程序，确认没有其他写入者，完整备份 `Database`、`Config`、`.cache` 和媒体。
2. 将新版解压到新目录，复制旧数据和配置。在新目录的 `Config\config.yaml` 中删除 `database` 下的 `hangfire_path`，保留 `path`。
3. 从新目录运行程序，检查迁移日志、媒体、收藏和图片。需要回滚时先退出程序，恢复原版本与对应备份。

---

## 方式 C：dotnet run（开发者）

Linux 主机需提供 `libfontconfig.so.1`，供 SkiaSharp 在上传、识别和恢复图片时读取尺寸。Debian 和 Ubuntu 可运行 `sudo apt install libfontconfig1`。项目的 [Dockerfile](../../Dockerfile) 已安装该包。其他环境要求见[开发者指南](../development/README.md#环境要求)。

---

## 备份与恢复

备份时停止所有写入者，按上文[升级步骤](#升级到新版本)保存 `data`、`config`、`cache`、`.env` 和 Compose 文件。自定义数据库路径和媒体文件要单独备份。备份文件含凭据，应限制权限并保存在另一块磁盘。

恢复时停止当前实例，在新目录解包并核对版本与校验值。先用匹配的旧镜像启动，确认数据库、收藏、标签、图片与监控路径。保留失败现场，避免把旧文件混入新实例。恢复演练应使用隔离的媒体副本。

---

## 故障排查

### 启动失败

| 症状 | 原因 | 解决 |
|---|---|---|
| 日志提示配置目录读写权限 | 缺少文件且目录不可写，或挂载路径有误 | 核对 `./config` 为目录、容器 UID/GID 与权限。更改后重新创建容器 |
| 日志提示“配置文件 … 第 N 行 …” | 旧字段、写错的字段名或 YAML 语法错误 | 备份后按提示修改那一行。旧版的 `database.hangfire_path` 直接删除，保留 `path` |
| 端口 23333 占用 | 主机其他服务正在监听 | 在 `.env` 设置 `NINEKG_PORT` 并重新创建容器 |
| 健康检查失败 | 启动未完成或改动了容器内监听地址 | 查看 `docker compose logs web`，核对迁移结果、内部地址和端口 |

### 识别异常

| 症状 | 原因 | 解决 |
|---|---|---|
| 所有识别任务都失败 | `OPENAI_API_KEY` 没生效 / quota 用完 | Web UI Settings → AI 配置 → 测试连接；或控制台看 quota |
| Bangumi 识别 401 | `website.bangumi.api_key` 没填 / 过期 | 重新去 next.bgm.tv/demo/access-token 申请 |
| DLsite 识别拿不到评分 | Selenium 在容器内不可用 | 接受这个降级（`use_selenium_for_rating: false`），不影响其他字段 |
| 识别诊断显示"低于 min_similarity 全跳过" | 阈值过严 | `config.yaml` → `identification.min_similarity` 调到 0.6 或更低 |

### 性能

| 症状 | 原因 | 解决 |
|---|---|---|
| 批量识别百条以上很慢 | 默认并发 5 / 每条限速 | 提 `tasks.max_concurrent_identification_tasks` 到 10-15 |
| 首页打开慢 | PhotoWall 图片懒加载未命中 / `.cache` 太大 | 等 `CacheCleanup` 定时任务跑（每天 0 点）或手动触发 |
| 搜索语义匹配慢 | 向量库太大 | 关 `ai.vector.media.enable` 走纯关键词搜索 |
| 内存持续增长 | 并发扫描或后台队列积压 | 观察任务量和进程内存，调整识别并发 |

### 日志

```bash
docker compose logs --tail 200 -f web
```

## 监控集成（可选）

`/healthz` 端点是单纯存活探针。如果想接 Prometheus / Grafana / Uptime Kuma：

- **Uptime Kuma**：HTTP keyword 监控，URL 设 `https://media.example.com/healthz`，关键字 `Healthy`
- **Prometheus blackbox**：`probe_http_status_code` 直接监控 `/healthz`
- **Grafana**：v1.0 没暴露 metrics 端点，手动用 docker stats / Loki + JSON 日志做仪表盘

更深度的可观测性（OpenTelemetry / 分布式追踪）属于 v1.1+ 工作。

---

## 安全建议

- **不要让 23333 直接暴露公网**——前置反代 + HTTPS + 限流是底线
- 首次建库前设置管理员凭据。已有账户请通过应用内修改密码，环境变量不会重设密码。没有设置 `NT_PASSWORD` 时程序会生成随机初始密码（见[环境变量参考](#环境变量参考)），不存在通用的默认密码。新密码至少 8 位。
- **登录有次数限制**：同一来源地址每分钟最多 10 次登录尝试，超过返回 429。计数按直接连接的地址进行，经反向代理访问时所有人共用代理的地址，相当于全站共用这个额度；需要更细的限流请在反代上配置。
- **Hangfire 面板（`/hangfire`）需要登录**，未登录的访问会被重定向到登录页。
- **登录状态在重启和重建容器后保持**：Cookie 的签名密钥保存在数据库目录下的 `keys/`。该目录和数据库一样需要保密和备份；删除它只会让所有人重新登录。
- **改密码或用户名会让所有浏览器重新登录**：每个请求都会核对 Cookie 里的会话标记，修改凭据或重建账号后，此前在其他设备上登录的会话随即失效。已经打开着的页面要到下一次刷新或重连时才会被要求登录。从旧版本升级后需要重新登录一次。
- **界面本身不再加载外部资源**：字体、图标和站点徽标随应用分发，内网或离线环境可以直接使用。作品简介里来自识别站点的 HTML 会先按白名单清理再显示；简介中引用的远程图片仍由浏览器直接向原站请求。
- **定期备份 `data/`**：参考上面"备份与恢复"
- **监控 `OPENAI_API_KEY` 用量**：账户级限额，被滥用会很贵
- **不要把 `.env` / `config.yaml` 入 git**：含密钥；`.gitignore` 已配置
- **更新镜像**：定期 `docker compose pull` 拿安全补丁

---

## 参考

- [配置字段全表](../reference/config.md)
- [Dockerfile + docker-compose.yml](../../Dockerfile)（仓库根）
- [Health endpoint 实现](../../NineKgTools.Web/Program.cs)（搜 `MapHealthChecks`）
