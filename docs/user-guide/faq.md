# FAQ — 常见问题

> 这是按用户高频问题归集的快查表。详细内容在各页面文档里。

## 安装与启动

### Q：不知道初始密码 / 登录失败

新版没有 `admin/admin` 这个默认密码。可能性：
1. **首次启动时设置了 `NT_PASSWORD`**：用户名是 `NT_USER`（留空为 `admin`），密码就是它
2. **首次启动时没设置密码**：程序生成了随机密码，写在配置目录的 `initial-admin-password.txt`（Docker 即 `./config/initial-admin-password.txt`），启动日志里有提示。修改密码后这个文件会被删除
3. **改过密码**：以新密码为准；环境变量只在数据库里还没有用户时生效
4. **提示“尝试次数过多，请稍后再试”**：同一地址每分钟最多尝试 10 次，等一分钟
5. **真的忘了**：清库重建（`NINEKG_RESET_DB=true` 一次启动）。**这会删除整个媒体库**，重建后按上面第 1、2 条得到新的初始密码

### Q：浏览器打开 23333 端口白屏

排查顺序：

1. **后端没起来**：看 `dotnet run` / `docker logs ninekg-web` 输出有没有报错
2. **MudBlazor.min.css 404**：Production 模式 + StaticWebAssets 关了。改 `ASPNETCORE_ENVIRONMENT=Development`，详见 [DEPLOYMENT.md](../operations/deployment.md)
3. **SignalR 连不通**：反代没正确转 WebSocket，详见 [DEPLOYMENT.md - 反向代理](../operations/deployment.md#反向代理--https)

### Q：每次启动数据库就清了

`NINEKG_RESET_DB=true` 没改回 false。设为 `false`（或干脆删除该环境变量）。

---

## 配置

### Q：OpenAI 在国内连不通怎么办

`/settings → AI 配置 → base_domain` 改为兼容 OpenAI 协议的代理：

```
https://your-proxy.com/
```

详见 [12 设置](12-settings.md#我想配代理openai-在国内连不通)。

### Q：Bangumi key 在哪申请

[https://next.bgm.tv/demo/access-token](https://next.bgm.tv/demo/access-token)（免费，要 bgm.tv 账号）。

填到 `/website → Bangumi 卡 → 设置齿轮 → api_key`。

### Q：watch_folders 路径要写主机路径还是容器路径

**Docker 部署**：写**容器内的路径**（默认 `/app/media`），主机目录靠 `docker-compose.yml` 的 volume 挂载。

**dotnet run / Windows 便携版**：写本地绝对路径（如 `D:\Media`）。

详见 [DEPLOYMENT.md - 持久化目录](../operations/deployment.md#持久化目录)。

---

## 识别

### Q：DLsite 识别一直失败

1. 看 `/source/pending` 待识别 Tab → 识别诊断 Tab → 看具体哪一站、什么错误
2. 常见 NoMatch：文件名跟 DLsite 标题差太多 → 改文件名加 RJ 号
3. 常见 Exception：DLsite 改版导致 HTML 解析挂 → 等项目更新或开 issue

### Q：识别没结果但相似度还挺高

`config.yaml` → `identification.min_similarity`（默认 0.8）太严。改到 0.6 看看。

### Q：批量识别 100 条，一次只跑 5 条慢

设计上限制（`max_concurrent_identification_tasks` 默认 5）——避免触发识别源限流。

调大：`/settings → 任务 → max_concurrent_identification_tasks` → 10-15 → 重启 dotnet。

详见 [02 第一次导入媒体](02-first-import.md) 与 [08 任务系统](08-tasks.md)。

### Q：识别结果错了想重跑

还没入库的，在待处理里点**核对并入库**或**重新匹配**，换一个候选。

已经入库的，打开媒体详情，在 ⋮ 菜单里点**换成另一部作品**，按名称、编号或作品页地址找到对的那一部。来源、收藏和相关作品会保留，手工改过的内容会先列出来让你核对，见[认错了作品怎么换](03-media-library.md#认错了作品怎么换)。

作品没认错、只是想补上缺少的资料时，进 `/source/{id}` 点**重新识别**，选**更新资料**。详见 [13 流程三](13-workflows.md#流程三重新识别--替换)。

### Q：扫描完了，有的作品既不在媒体库，也没有提示

到待处理里看。站点连不上的作品会留在**待识别**，写明是哪个站点、什么问题，解决后点**全部重试**。名称不完全一致的结果在**待入库**等你确认，见[为什么开了自动入库，还有作品停在待入库](04-pending.md#为什么开了自动入库还有作品停在待入库)。

---

## 标签

### Q：识别后多了好多看不懂的标签

DLsite/Bangumi 返回的原标签**没匹配到现有标签也没映射**时会**直接创建独立标签**。

清理方式见 [13 流程四 标签清理](13-workflows.md#流程四标签清理--映射)：

1. `/tags/mappings` 加映射规则
2. 手动合并历史媒体的旧标签到目标标签
3. 删孤儿标签

### Q：tags.yaml 是怎么来的能改吗

来源：从老版本 DLsite 网站爬取整理，含 R18 标签。**完全可以删改替换**——见 [`docs/tags-yaml-reference.md`](../reference/tags-yaml.md)。

⚠️ 改 yaml **只在数据库为空时生效**——已经启动过就要 `NINEKG_RESET_DB=true` 重灌（会丢所有数据）或走 UI 一个个改。

---

## 媒体管理

### Q：媒体库分类卡片显示数字 0 但我有数据

可能你的媒体被识别但 `Category` 是 `Unknown`。进 `/media/overview/全部` 看；筛选 `Category = Unknown` 找到这些媒体；进每个详情页改 `Category`。

### Q：能批量改媒体的标签 / 评分吗

v1.0 多选支持有限：批量删除 ✅、批量加收藏 ✅、批量改标签/评分 ❌（v1.1）。

### Q：删了媒体硬盘文件也删吗

**不会**。所有"删除"只删数据库记录。硬盘文件原封不动。

### Q：媒体图片不显示

可能：

1. `Database/.cache/` 启动时被清了（设计行为）
2. 图片下载失败 → `/media/{id}` 看图片字段是否为空 → `/source/{id}` 重新识别

---

## 搜索

### Q：语义搜索无结果

可能：

1. `ai.vector.media.enable = false` → 媒体向量库为空
2. 媒体刚加新条目，向量同步任务还没跑 → `/tasks/scheduled → MediaVectorSync → 立即触发`
3. `default_min_relevance_score` 太高 → 调到 0.15 试

详见 [07 搜索](07-search.md)。

### Q：搜不到刚加的媒体

`enable_search_cache = true` 时缓存 5 分钟。等 5 分钟或重启 dotnet。

---

## 任务

### Q：任务取消了还在跑

排队和等待重试的任务会被撤回。运行中的任务收到取消信号后，需要等网络请求或文件操作响应。已经提交的结果会保留，请以批次结束时的统计为准。

### Q：定时任务一直没跑

`/tasks/scheduled` 看：状态是不是禁用 / 下次触发时间是不是合理。

最常见：dotnet 启动后从未跑到 cron 触发时间。点"立即触发"测试。

### Q：执行历史只有 1000 条

执行历史只展示最近完成的 1,000 条记录，重启应用后清空。超过 1,000 个文件的批次仍会统计所有文件。需要查更早的记录时，请在 `Logs/` 中按任务 ID 搜索。

---

## 部署

### Q：Docker 容器健康检查一直 unhealthy

`/healthz` 端点应该返回 `Healthy`。如果不是：

1. 看 `docker logs ninekg-web` 是否有启动错误
2. 容器内 `curl http://localhost:23333/healthz` 测
3. 镜像版本太旧没有 `/healthz` → `docker compose pull` 拉最新

详见 [DEPLOYMENT.md - 故障排查](../operations/deployment.md#故障排查)。

### Q：HTTPS 怎么配

Docker 内是 HTTP。HTTPS 由前置反代终止（Nginx / Caddy）。详见 [DEPLOYMENT.md - 反向代理](../operations/deployment.md#反向代理--https)。

### Q：升级到新版本 / 数据丢失风险

停服后先备份数据和配置。从 0.2.2 升级到 0.3 时，请在启动新版前删除 `config.yaml` 中 `database` 下的 `hangfire_path` 行。配置校验通过后，首次启动会自动检查并迁移数据库。Docker、Windows 便携版和桌面端的操作与回退步骤见 [升级与数据迁移](15-upgrade.md)。

主版本升级（v1 → v2）额外看 [CHANGELOG.md](../../CHANGELOG.md) 的 Breaking Changes 小节，可能要改 `config.yaml` 适配新配置项。**不要**用 `NINEKG_RESET_DB=true` 来"修升级问题"——它会清空整个数据库。

---

## 性能

### Q：批量识别百条以上慢

调大并发：`/settings → tasks.max_concurrent_identification_tasks → 10-15` → 重启。

### Q：内存占用 1GB+

先检查活动任务数、批次大小和浏览器连接数。队列及运行中的任务都占用进程内存。如果需要重启，请先等待写入完成，记录还需重新提交的手动任务。

### Q：搜索语义模式慢

向量库太大。关 `ai.vector.media.enable` 走纯关键词搜索。

---

## 杂项

### Q：能不能把 NineKgTools 用于普通家庭照片管理

**完全可以**。但建议：

1. 启动前替换 `Config/tags.yaml` 为自己的字典（默认是 R18 偏向）
2. 或启动后到 `/tags` 删掉不需要的分类

详见 [`tags-yaml-reference.md` - 关于默认标签](../reference/tags-yaml.md#关于默认标签的说明)。

### Q：项目支持中文 OCR / 自动字幕识别吗

不支持。NineKgTools 只管"知道你拥有什么"——不做内容分析、转码、播放。

### Q：能上传媒体到云盘吗

不支持。这是离线工具，不会上传任何媒体内容到第三方（除了 OpenAI Embedding 用到的标题/描述/标签**文本**）。

### Q：OpenAI key 用量监控

OpenAI 控制台看。NineKgTools 会用到的：

- 标签向量化（每个标签 1 次 embedding，上限 ~400 次/初次启动）
- 媒体向量化（每条媒体 1 次 embedding）
- 识别中的 AI fallback（`ai.use_ai_for_keyword_splitting = true` 时）

`MediaVectorSync` 默认跳过与媒体资料一致的有效向量。标题、简介、分类或标签变化后可能需要重新生成嵌入，产生新的调用费用。缺失或无效的向量也会在同步时重建。仅缓存识别和确认不会调用嵌入接口，后续单独运行的向量同步仍遵循 AI 配置。

---

## 还没找到答案？

- 看[使用指南目录](README.md)对应章节
- 翻 [GitHub Issues](https://github.com/hphphp123321/NineKgTools/issues)
- 开新 Issue（带 `Logs/` 节选 + 截图诊断 Tab）

> 反复出现的问题会被整理到这份 FAQ。社区贡献的高级 tips / troubleshooting 会迁到 GitHub Wiki（v1.1 启用）。
