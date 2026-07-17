# README 截图目录

本目录存放根 `README.md` 引用的项目截图，分两组：

- **Web 端（无前缀）**：由 [`scripts/screenshots/`](../../../scripts/screenshots/) 下的 **Playwright 脚本自动生成**，请不要手工编辑或替换
- **桌面端（`desktop-` 前缀）**：Avalonia 原生窗口无法走 Playwright，需**本地手动抓取**（流程见下）

## 文件约定（Web 端）

| 文件 | 路由 | 用途 |
|---|---|---|
| `home.png` | `/` | 首页 — 媒体库概览 |
| `overview.png` | `/media/overview` | 媒体库 — 多分类切换 |
| `search.png` | `/search` | 全局搜索 |
| `pending.png` | `/source/pending` | 待识别 / 待入库双 Tab |
| `tasks.png` | `/tasks` | 任务系统 — 父子任务树 |
| `settings.png` | `/settings` | 设置页 — 可视化配置 |

## 文件约定（桌面端）

| 文件 | 页面 | 用途 |
|---|---|---|
| `desktop-home.png` | 首页 | 收藏总览 + 类型分布 + 热门标签 |
| `desktop-overview.png` | 媒体库 | 分类切换 + 封面卡片网格 |
| `desktop-pending.png` | 待处理 | 待识别 / 待入库双 Tab |
| `desktop-websites.png` | 网站 | 三大识别源配置 + 优先级 |

### 桌面端截图刷新流程

1. `dotnet build NineKgTools.Desktop -o <临时目录>`，在输出目录放 `.portable` 标记（数据落 `<exeDir>/data`，**不污染本机真实数据**）
2. `data/Database/database.db` 用本目录旁的脱敏演示库 [`../seed/demo.db`](../seed/demo.db) 替换；`data/Config/config.yaml` 从 `config.example.yaml` 复制并把 `watch_folders` 置空
3. `data/desktop-preferences.json` 预置 `FirstRunCompleted: true`（跳过引导）、`UseGlassBackground: false`（**必须**——玻璃背景半透明会把窗口后面的画面合成进截图）、`Theme: "Dark"`、主窗 1600×1000
4. 启动 exe，逐页切换后截取窗口（勿含系统阴影；DWM `EXTENDED_FRAME_BOUNDS` 区域即可），输出 PNG 到本目录 `desktop-*.png`

> 截图内容必须全部来自 demo.db 的演示数据，**禁止**出现真实媒体标题 / 本机路径。

## 刷新截图

**推荐（CI 自动跑 + push 回 main）**：去 [Actions → Screenshots](https://github.com/hphphp123321/NineKgTools/actions/workflows/screenshots.yml) 点 "Run workflow"，或：

```bash
gh workflow run screenshots.yml
```

跑完 CI 自动 commit 刷新的 PNG 回 main（commit message 带 `[skip ci]` 防递归）。

**本地手动**：

```bash
cd scripts/screenshots
npm install
npx playwright install chromium
npm run capture
```

详细脚本说明见 [`scripts/screenshots/README.md`](../../../scripts/screenshots/README.md)。CI workflow 配置见 [`.github/workflows/screenshots.yml`](../../../.github/workflows/screenshots.yml)。

## 规格

- 视口：1440×900，`deviceScaleFactor: 2`（Retina 清晰）
- 输出：PNG，`fullPage: false`（仅截视口，避免长页面体积爆炸）
- 主题：跟随系统（CI 上是 Linux Chromium 默认 light）
- 字体：本地用 Windows 微软雅黑；CI 上用 `fonts-noto-cjk`，CJK 字形会跟本地不同（可接受）
