# 08. 任务系统（`/tasks` 系列）

## 这个页面是干啥的？

任务系统是 NineKgTools 的"后台引擎"——所有耗时操作（识别、向量同步、缓存清理、监视文件夹）都是 Hangfire **任务**，能看进度、能取消、能查历史。

![任务](../assets/screenshots/tasks.png)

任务相关有 4 个页面：

| 路由 | 用途 |
|---|---|
| `/tasks` | 总览仪表盘（统计 + 运行中 + 父子任务树） |
| `/tasks/background` | 后台任务（FolderMonitor 等长期跑的） |
| `/tasks/scheduled` | 定时任务（CacheCleanup 等 cron 触发的） |
| `/tasks/history` | 执行历史（已完成 / 失败的任务） |

## 主要操作

### 我想看现在后台在忙啥

进 `/tasks`：

页面顶部 4 个统计卡片：
- **总执行数**
- **成功率**
- **后台任务数**（运行中的长期任务）
- **定时任务数**（已配置的 cron 任务）

下方 **"运行中的任务"** 区域——所有正在跑的任务**实时刷新**（每 2 秒一次）：

- 任务名（如"批量识别: D:\Inbox"、"识别: RJ01081508"）
- 进度条
- 状态 chip（进行中 / 成功 / 失败 / 取消中）
- 已运行时长
- 进度文本（如 "12 / 30 已完成"）

支持**父子任务展开**：批量识别是父任务，30 条子任务以树形展开/折叠。

### 我想取消一个跑了很久的任务

任务行右侧有 ⋮ 菜单 → "取消"。

弹 `NineKgConfirmDialog Info` 确认。

**取消整个批次**会停止继续派发和重试，撤回排队的任务，并通知运行中的任务停止。已提交的媒体会保留。批次最终分别统计成功、失败和取消数量。存在失败项时整批显示“失败”，只有取消和成功项时显示“已取消”。

### 我想看某条任务的详细情况（识别诊断）

点任务行 → 跳转或弹出 `TaskDetailsDialog`：

**Tab 1: 进度**（只有运行中任务有）
- 实时进度条
- 子任务列表
- 取消按钮

**Tab 2: 执行日志**
- 详细的任务执行步骤日志（来自 `progressReporter.DebugAsync` 等调用）

**Tab 3: 识别诊断** ⭐（仅识别类任务）
- **关键词解析**：ProductCode / CircleName / PrimaryKeyword / SecondaryKeywords / CleanedTitle / DetectedLanguage
- **每次网站尝试**：
  - 网站名 + 状态（Success / NoMatch / Skipped / Exception / CacheHit）
  - 来源（搜索 / ID 直查 / 缓存）
  - 用时
  - 跳过/异常原因
- **Top 5 候选**：
  - 网站特定 ID
  - 标题
  - 相关性得分
  - 命中的查询关键词
  - 最终被采用那条 ✓ 高亮

**这是最有用的调试工具**——识别失败先看这里。

### 我想看后台任务（监视文件夹）

进 `/tasks/background`：

每个 `FolderMonitorTask` 一张卡片：

- 任务名（带路径，如"监视: F:\test"）
- 监控路径
- 运行时长
- 处理统计（监视到几个新增 / 已识别几个）
- 状态指示器（绿色脉冲 = 运行中）
- "查看详情" / "停止任务"按钮

如果你**临时不想监视某个目录**：点"停止任务"。但这只是当前会话，重启 dotnet 后会从 `config.yaml` 的 watch_folders 重建。永久禁用要在 `/sources` 页的[监控文件夹列表](05-sources.md#我想加--移除监控文件夹)里移除它。

### 我想看定时任务在何时触发

进 `/tasks/scheduled`：

5 个内置定时任务：

| 名称 | 默认 Cron | 干啥 |
|---|---|---|
| CacheCleanup | `0 0 * * *`（每日 0 点） | 清未使用的图片缓存 |
| MediaCleanup | `0 0 4 * *`（每月 4 号 0 点） | 检查疑似缺失的媒体，仅报告并保留记录 |
| TagVectorSync | `0 */6 * * *`（每 6 小时） | 标签向量同步 |
| MediaVectorSync | `6 */6 * * *`（每 6 小时偏 6 分钟） | 媒体向量同步 |
| PendingIdentificationCleanup | `0 3 * * *`（每日 3 点） | 清过期 Pending 识别结果（30 天） |

媒体向量同步默认每批检查 100 条，按媒体编号补齐缺失记录，修复全零或过期向量。只修改评分等非文本字段时可沿用原来的嵌入。某条失败不会打断其他条目，任务结果会显示失败数量。修复服务配置后可再次触发，已成功的媒体无需重新入库。

每个任务卡有：
- 状态（启用/禁用）
- 下次触发时间
- 上次执行时间
- "立即触发"按钮（不等 cron）
- "禁用"开关

> 在这个页面改开关或 Cron 表达式后点"保存配置"，**立即生效，不需要重启**：被停用或表达式无效的任务会取消调度，改过的任务按新时间调度。任务参数（如 `batch_size`）没有界面，需要改 `config.yaml` → `tasks.scheduled_tasks` 后重启。页面上的输入框只接受五段数字写法；直接写在 `config.yaml` 里的表达式由调度器解析，`0 3 * * MON` 这类带星期、月份名称的写法也可以用，调度器不接受的表达式会在日志里报错并且不调度。

### 我想看历史失败的任务

进 `/tasks/history`：

完整执行历史列表，支持筛选：
- 状态（成功 / 失败 / 取消）
- 类型（识别 / 批量识别 / 监控 / 缓存清理 / ...）
- 时间范围

每行点详情按钮 → 弹 `TaskHistoryDetailsDialog`，结构跟运行中任务的 details 类似但**有完整的识别诊断快照**（运行结束后冻结）。

> 执行历史及其诊断保留最近完成的 1,000 条。退出进程会清空队列和历史。重启时会重扫已配置的监控目录，临时手工任务需要重新提交。

## 进阶用法

<details>
<summary>识别诊断快照</summary>

每条识别类任务（`SingleSourceIdentificationTask` / `BatchSourceIdentificationTask` 子任务）执行期间，框架自动收集诊断信息。

收集机制：`IdentificationDiagnosticsContext`（`AsyncLocal<IdentificationDiagnostics?>`），各识别源在关键节点调 `RecordKeywords` / `BeginAttempt` / `RecordCandidates` / `MarkChosen` / `EndAttempt`。

详见 [开发者指南 - 识别诊断](../development/README.md#识别诊断)。

</details>

<details>
<summary>Hangfire Dashboard（开发用）</summary>

`/hangfire` 是 Hangfire 自带的 Dashboard（内置）：

- Recurring Jobs：所有定时任务
- Servers：两个 BackgroundJobServer（主 + identification 专用）
- Jobs：底层 job 视图（Enqueued / Processing / Succeeded / Failed）

跟 `/tasks` 的区别：
- `/tasks` 是**面向用户**的视图（业务术语 + 中文）
- `/hangfire` 是**面向开发者**的（Hangfire 原生 + 英文 + 详细技术信息）

排查深层任务问题时去 `/hangfire`。

</details>

<details>
<summary>识别队列的并发控制</summary>

Web 和桌面端各自使用一个专用队列执行单项识别。应用启动时读取 `tasks.max_concurrent_identification_tasks`，最小值为 1。批量任务把文件分发出去后就释放普通工作线程，文件夹监控可以继续运行。

单项识别重试时仍受同一并发上限约束。重试期间，任务页会显示“重试中”，等待最后一次结果才结算整个批次。Hangfire 面板里某个作业显示完成，只说明本次派发或尝试已经结束。请以任务页的批次汇总为准。

</details>

<details>
<summary>导航栏的活动任务 Badge</summary>

每个页面顶部 AppBar 有个 **🔢 任务 Badge**——显示当前活动任务数。

点 Badge 弹"快速查看"对话框，列出运行中任务概览（不跳页）。再点"查看详情"才跳 `/tasks`。

Badge 数字每 3 秒刷新一次。

</details>

## 跟其他页面的关系

```
/tasks                            ← 总入口
   ├─ 卡片"后台任务" → /tasks/background
   ├─ 卡片"定时任务" → /tasks/scheduled
   ├─ 底部"执行历史" → /tasks/history
   ├─ 父任务展开 → 子任务树
   └─ 行点击 → TaskDetailsDialog（含识别诊断 Tab）

任何页面 AppBar 任务 Badge → 快速查看对话框 → 查看详情 → /tasks
```

## 常见问题

### Q：批量识别提交了 100 条，一次只跑 5 条，慢死

设计上限制——见上面"识别队列的并发控制"折叠。

如果你的识别源能扛更高并发，改 `config.yaml` → `tasks.max_concurrent_identification_tasks` 到 10-20，重启 dotnet。

### Q：取消任务后还在跑

运行中的任务会收到取消信号，网络请求和文件操作可能需要一段时间才会停止。批次会等待运行中的任务返回结果。已经提交的媒体仍计入成功数。

### Q：识别诊断 Tab 没出现

诊断仅在**识别类任务**上：`SingleSourceIdentificationTask` / `BatchSourceIdentificationTask` 子任务。

其他类型（CacheCleanup、FolderMonitorTask、TagVectorSync 等）没有识别动作，所以没诊断。

### Q：定时任务一直没跑

`/tasks/scheduled` 看：
- 状态是不是"已禁用"
- 下次触发时间是不是合理
- Hangfire Dashboard `/hangfire` 看 Recurring Jobs 真实状态

最常见原因：**dotnet 启动后从未跑到 cron 触发时间**——比如 CacheCleanup 是 0 点 0 分，你下午启动看当然还没跑过。点"立即触发"测试。

### Q：执行历史只看到 1000 条

每个宿主的执行历史按完成时间保留最近 1,000 条。批次统计会包含全部子任务。需要排查更早的问题时，可以在 `Logs/` 查找文件日志。
