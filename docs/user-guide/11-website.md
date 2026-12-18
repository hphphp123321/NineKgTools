# 11. 识别源配置（`/website`）

在 `/website` 启用识别源、配置每个站点的专属选项，并决定每种媒体先查哪个站点。当前版本内置 DLsite、Bangumi 和 Steam。

![识别源](../assets/screenshots/website.png)

## 主要操作

### 我想看每个站启用 / 禁用状态

网站列表为每个已注册站点显示一张卡片。卡片列出启用状态、支持的媒体类型和 ID 格式。用卡片上的开关启用或停用站点。带齿轮的卡片可以编辑专属设置。更改后点击**保存配置**。

### 只想查询一个站点

在识别对话框中选择已启用的站点。**自动模式**只查选中的站点。想在未命中时按优先级换站，请选**混合模式**。只按指定 ID 查询时，选**手动模式**，输入该站点的 ID，也可以在多网站映射中填写对应 ID。确认预览后才会入库。

| 站点 | ID 示例 | 填写方式 |
|---|---|---|
| DLsite | `RJ01081508` | RJ、VJ 或 BJ 加 6 到 8 位数字 |
| Bangumi | `22905` | 条目的正整数编号 |
| Steam | `730` | 游戏的正整数 AppID |

格式有误时，对话框保留输入并显示该站点的示例。此时不会向站点发出识别请求。

### DLsite 怎样识别文件和目录

文件名或目录名包含 `[rj01081508]` 这样的编号时，应用会直接查询对应作品。也可以在手动模式中输入 `RJ01081508`，保留开头的零。未提供编号时，应用会按标题搜索多个分区。若详情链接的编号和请求不符，应用会报告识别异常并放弃该结果。

视频集数和漫画页数优先使用页面提供的数字。页面没有注明时，应用会统计当前目录中的视频或图片文件。仅缓存模式也会按当前来源估算，封面、预告片等额外文件可能影响结果，请在入库前核对。

### Bangumi 怎样区分漫画和小说

Bangumi 搜索会把两者都列为书籍。按文件名识别时，应用会查看条目的标签、元标签和平台。有“漫画”标记的书籍归为漫画，其余归为小说。如果来源是图片，遇到小说会继续查下一项。直接填写条目编号时，应用按该条目的详情分类。缺少“漫画”标记的书籍可能归入小说，请在确认前核对预览。

Bangumi 还支持动画和游戏。音乐和三次元条目暂不支持。识别成功后，缓存有效期内可以用同一个条目编号选择仅缓存模式。编号开头的零不影响匹配。

### 我想配 Bangumi 的 API Key

DLsite 和 Steam 无需填写密钥。要为 Bangumi 请求附上访问令牌，请按以下步骤操作。

1. 去 [https://next.bgm.tv/demo/access-token](https://next.bgm.tv/demo/access-token) 申请（免费，要 bgm.tv 账号）
2. 复制 access token
3. 进 `/website` → Bangumi 卡的设置齿轮 → 粘贴到 `api_key` 字段
4. 保存

> 留空时应用仍会发出请求，但不携带访问令牌。如果在 `/source/pending` 的识别诊断中看到 401，请检查令牌是否有效并重新保存。

### 我想调整某种媒体类型的识别源优先级

页面下半部分 **"网站优先级设置"**：

每种媒体类型一行：

```
🎬 视频:    [DLsite] [Bangumi]
🎵 音频:    [DLsite]
🎮 游戏:    [DLsite] [Steam] [Bangumi]
🖼️ 图片:    [DLsite] [Bangumi]
📝 文本:    [Bangumi]
❓ 未知:    [DLsite] [Bangumi] [Steam]
```

在同一行拖动站点可调整顺序，最左侧的站点优先。要增加站点，从右侧的**可拖动的网站**拖入支持的分类，未知分类接受所有站点。点击标签上的关闭按钮可从该行移除站点。完成后点击**保存配置**。

### 我想新增一个识别源

新增站点需要在代码中实现并注册，详见[接入识别站点](../development/README.md#接入识别站点)。注册后，Web 和桌面端会自动显示通用卡片。启用后可将它加入对应分类的优先级。仅修改配置文件无法添加新站点。

### 我想看某个站的配置细节

点站点卡的设置齿轮 → 弹该站专属对话框：

| 站点 | 主要字段 |
|---|---|
| DLsite | `enable`、`use_selenium_for_rating`（是否用 Selenium 抓评分） |
| Bangumi | `enable`、`api_key` |
| Steam | `enable`、`language`（schinese/english/japanese）、`country_code`（**禁用 cn**，部分游戏对 CN 区屏蔽，推荐 us） |

## 进阶用法

<details>
<summary>DLsite 的 use_selenium_for_rating</summary>

DLsite 的评分**不在初始 HTML 里**——是 Vue 异步加载的。如果你需要带评分的识别结果，必须开 Selenium：

```yaml
website:
  dlsite:
    use_selenium_for_rating: true
```

但开了之后 Selenium 会在每次识别时启动 Chrome → 慢 + 有时报错。

**Docker 部署默认不带 Chromium**（镜像考量）→ Selenium 在容器里启不起来。所以容器部署**不要开**这个开关。详见 [README - 关于 Selenium](../../README.md)。

</details>

<details>
<summary>Steam country_code 的坑</summary>

部分日厂游戏 Steam 页对**CN 区屏蔽**——`country_code: cn` 会让 Steam Storefront 接口返回 `success: false`。

**推荐 `country_code: us`**——日厂游戏对美区基本都开放。

副作用：价格/区域信息会显示美元——但识别只关心标题/简介/标签，不关心价格，所以无所谓。

</details>

<details>
<summary>Bangumi API 限流</summary>

Bangumi 公开 API 没有官方限流文档，但密集请求容易被临时封 IP。批量识别 100+ 条媒体时建议：

1. `tasks.max_concurrent_identification_tasks` 调小到 3-5（默认 5-8）
2. 中间穿插非 Bangumi 优先的媒体类型分散负载

</details>

<details>
<summary>识别源在哪起作用</summary>

没有指定站点或覆盖列表时，程序先尝试本分类的优先级，再从其他分类补充支持当前类型的站点。每个站点最多按 ID 直查一次、按来源查询一次。停用的站点会被跳过，匹配成功后停止。若想完全停用一个站点，请关闭卡片开关。仅从某行移除仍可能在其他分类的回退顺序中遇到该站点。

详细诊断快照在每条识别任务的"识别诊断"Tab（[08 任务](08-tasks.md)）。

</details>

## 跟其他页面的关系

```
/website                       ← 你在这
   ├─ 站点卡设置齿轮 → 改 api_key / 启用开关 → 保存
   ├─ 优先级 chip 拖拽 → 保存（影响全局识别行为）
   └─ /sources / /source/pending 的所有识别走这里的配置

/settings → 识别 Tab     ← 跟 /website 不重叠：那里是 min_similarity / strategy / auto_add 等"识别策略"配置
```

## 常见问题

### Q：刚改了优先级，识别还是按旧顺序

确认已点击**保存配置**，并检查本次识别是否指定了网站或覆盖了优先级。

### Q：DLsite 一直识别失败

看 `/source/pending` 待识别 Tab → 识别诊断 → 看具体哪一站、什么错误：

- **NoMatch**：搜不到。可能是文件名跟 DLsite 上的标题差太多。试改文件名加 RJ 号 → 重新识别
- **Skipped**：被规则跳过（比如分类不支持）
- **Exception**：网络 / DLsite 改版导致解析挂。看 `Logs/`

### Q：禁用 DLsite 后识别全失败

先检查来源的分类和已启用站点的优先级。Steam 仅支持游戏，Bangumi 支持动画、游戏、漫画和小说。音频来源仍需启用 DLsite 或其他支持音频的扩展站点。

### Q：能用国内站点（百度网盘 / 哔哩哔哩漫画 / etc）作为识别源吗

当前版本没有内置这些站点。接入方法见[开发指南](../development/README.md#接入识别站点)。

> ⚠️ 接入识别源前请确保**遵守目标站点的 robots.txt 和服务条款**——不要写出 DDoS 级别的爬取，不要绕过登录墙抓付费内容。
