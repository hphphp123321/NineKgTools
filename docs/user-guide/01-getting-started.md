# 01. 入门：登录后做什么

## 这个页面是干啥的？

`http://localhost:23333/` 是 NineKgTools 的**首页 / 仪表盘**——汇总媒体库统计、最近添加、随机发现的封面墙。第一次启动看到的就是这里（默认 logged-in 跳转）。

![首页](../assets/screenshots/home.png)

## 第一次进来的 5 件事

### 1. 登录

```
URL:      http://localhost:23333
账号:     admin（或你设置的 NT_USER）
密码:     首次启动前通过 NT_PASSWORD 设置的密码
```

没有设置 `NT_PASSWORD`？新版不再有固定的默认密码。首次启动会生成一个随机密码，写在配置目录的 `initial-admin-password.txt` 里（Docker 部署即 `./config/initial-admin-password.txt`），启动日志里有一行提示它的位置。登录后到「设置 → 应用设置 → 账号管理」改成自己的密码（至少 8 位），改完这个文件会自动删除。登录页的“第一次登录？”里也有这段说明。

> `NT_USER` / `NT_PASSWORD` 只在数据库里还没有用户时生效，已有账号请在设置页修改。详见 [DEPLOYMENT.md](../operations/deployment.md#环境变量参考)。
>
> 连续输错会被限制：同一地址每分钟最多尝试 10 次，超过后页面提示“尝试次数过多，请稍后再试”，等一分钟即可。

### 2. 检查 OpenAI Key 是否就位

进 **Settings 页 → AI 配置 Tab**，看 `api_key`：
- 已填 → 测试连接按钮点一下，绿色 OK 就行
- 留空 → 后台会从 `OPENAI_API_KEY` 环境变量读；同样测试一下

如果测试报错最常见两种：
- **401** → key 错了或被吊销
- **timeout** → `base_domain` 连不通，换代理或确认网络

> AI 不是必须的——禁掉 `ai.use_ai` 也能用 DLsite/Bangumi/Steam 三大识别源。但**向量语义搜索**会失效。

### 3. 看一眼主菜单

左侧导航栏，从上到下如下表。窗口窄于 960 像素时（手机、平板竖屏、分屏）导航栏会收起来，点左上角的 ☰ 打开。

| 入口 | 路由 | 这是什么 | 详细文档 |
|---|---|---|---|
| 总览 | `/` | 现在这里 | 本文 |
| 本地搜索 | `/search` | 全局搜索（关键词 + 语义） | [07 搜索](07-search.md) |
| 媒体库 | `/media/overview` | 已入库媒体的浏览 | [03 媒体库](03-media-library.md) |
| 收藏夹 | `/favorites` | 把媒体丢到不同的收藏夹分组 | [10 收藏夹](10-favorites.md) |
| 媒体源管理 | `/sources` | 你硬盘上的文件夹与文件清单 | [05 媒体源](05-sources.md) |
| └ 待处理 | `/source/pending` | 待识别 + 待入库双 Tab | [04 待处理](04-pending.md) |
| 任务 | `/tasks` | 后台 / 定时 / 历史 | [08 任务](08-tasks.md) |
| └ 后台/定时/历史 | `/tasks/...` | 三个子页面 | 同上 |
| 站点管理 | `/website` | DLsite/Bangumi/Steam 配置 | [11 识别源](11-website.md) |
| 标签管理 | `/tags` | 标签列表与映射 | [06 标签](06-tags.md) |
| 创作者 | `/creators` | 创作者实体 | [09 创作者 & 社团](09-creators-circles.md) |
| 社团 | `/circles` | 社团实体 | 同上 |
| 设置 | `/settings` | 7 个 tab 系统配置 | [12 设置](12-settings.md) |

### 4. 导入第一个文件夹

库里还没有作品时，首页和媒体库页会显示导入入口：

1. 点**导入文件夹**，打开选择文件夹的窗口。
2. 进到存放作品的文件夹里。知道路径的话，可以粘贴到**当前路径**里按回车。
3. 点**选择此文件夹**。程序马上开始识别里面的内容，点提示里的**查看进度**可以打开任务页。

这个文件夹会一直被监控，之后放进去的文件夹会被自动扫描 → 识别 → 入库。原文件不会被移动或修改。以后要再加或移除，见[监控文件夹列表](05-sources.md#我想加--移除监控文件夹)。

> Docker 部署：这里看到的是**容器内的路径**（默认 `/app/media`），主机上的目录靠 `docker-compose.yml` 的 volume 挂载。

完整流程见 [13 工作流 - 流程一](13-workflows.md#流程一监视文件夹全自动)。

### 5. 跑通"第一次识别"

最简单的验证：随便找一个 DLsite RJ 号文件夹（如 `D:\test\RJ01081508`）：

1. 进 `/sources` 找到它，点这一行的"加入识别队列"，或者把它放进正在监控的文件夹
2. 等几秒，自动识别完成（看 `/tasks` 实时进度）
3. 进 `/media/overview` 看到这条媒体出现在媒体库

完整流程见 [02 第一次导入媒体](02-first-import.md)。

## 进阶用法

<details>
<summary>键盘快捷键 / 深链 / URL hack</summary>

- 顶部搜索栏可点击或按 `/` 聚焦（v1.1 计划）
- `/source/pending?tab=unidentified` / `?tab=pending` 直达对应 Tab
- `/media/overview/{category}` 直达分类（`game` / `audio` / `video` / `picture` / `text`）
- `/media/{id}?edit=true` 直接打开媒体详情的编辑模式

</details>

<details>
<summary>页面右上角的几个图标都是干啥的</summary>

- 🔢 **任务 Badge**：当前活动任务数；点击弹出"快速预览"对话框（不跳页）
- ⋮ **外观和登出**：选深色、紫色或浅色，这个浏览器会记住你的选择。退出登录也在这里

</details>

## 跟其他页面的关系

- 这是**所有用户的入口**——99% 的会话从这里开始
- 首页的"待处理"卡片直达 `/source/pending`
- 首页的"最近添加"封面点击进 `/media/{id}`

## 常见问题

### Q：登录后白屏 / 卡 loading

最常见原因是 **MudBlazor 的 SignalR circuit 没建立**。看浏览器 Console，如果有 `Failed to load resource: _framework/blazor.server.js`：
- Docker 部署：确认 ASPNETCORE_ENVIRONMENT 没设成 Production（影响 StaticWebAssets，但 v1.0 镜像已修）
- 本地：清浏览器缓存重试

### Q：不知道初始密码 / 登录失败

新版没有 `admin/admin` 这个默认密码。首次启动时设置了 `NT_PASSWORD` 就用它；没设置就看配置目录里的 `initial-admin-password.txt`。改过密码后以新密码为准。提示“尝试次数过多”时等一分钟再试。实在找不回，只能清库重建（`NINEKG_RESET_DB=true`，**会删除整个媒体库**）。

### Q：左侧菜单"媒体源管理"和"待处理"看着像两个东西

**确实是两个东西**：
- **媒体源管理 `/sources`**：所有你扫过的源（不管是否识别），看文件清单
- **待处理 `/source/pending`**：仅"还没识别完"或"已识别但没入库"的子集

详见 [05 媒体源](05-sources.md) vs [04 待处理](04-pending.md) 的对比。
