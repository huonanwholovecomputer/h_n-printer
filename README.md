# HN 打印系统（C# / .NET 10 重构版 · v5.0）

一套面向「云端提交、本地批量打印与无人值守主机出纸」场景的全栈打印管理解决方案，采用 **.NET 10 / C#** 全面重构桌面端、常驻打印主机与云端后端（运行时零 Python 依赖），并与移动端（微信小程序 / Android App）共享定价模型与打印契约。

| 子系统 | 位置 | 技术栈 / 入口 | 用途 |
|--------|------|---------------|------|
| **桌面打印工具** | `desktop_dotnet/src/Hn.Desktop/` | .NET 10 + WPF（`Hn.Desktop.exe`） | Windows 桌面主程序：拖放/粘贴一键批量打印、手动双面与攒批、收支清算本地服务、云端接单与下单工作台 |
| **常驻打印主机** | `desktop_dotnet/src/Hn.Station*` | .NET 10 CLI + WPF 状态屏 | 无人值守/小型 Windows 打印主机（`Hn.Station.Cli` 守护进程 + `Hn.Station.Console` 大屏状态与控制） |
| **云打印后端** | `desktop_dotnet/src/Hn.Backend/` | ASP.NET Core 10 + SQLite WAL | 订单/文件/定价/权限/字体库/站控/清算统计与实时推送服务（完全兼容旧版 HTTP 与实时协议） |
| **移动端** | `mobile_apps/h_n_print/`、`mobile_apps/android_app/` | 微信小程序 / Capacitor WebView | 顾客与管理员提交云端任务、管理接单设备/打印主机、兑换许可密钥、查看订单与缩略图 |

> **版本与分支说明**：当前分支为 C# 5.0（`desktop_dotnet/version.txt` = `5.0.0`）。桌面端安装包与后端部署产物**不包含任何 Python 运行时或 `.py` 脚本**；仓库中暂留的 `local_print_tool/`、`mobile_apps/printer-backend/` 与 `other/tests/` 仅作为重构期只读对照基线（Parity / 差分测试）与公开仓库脱敏门禁使用。

---

## 目录结构

```text
.
├── desktop_dotnet/                    # C# / .NET 10 核心工程（v5.0.0）
│   ├── Hn.Desktop.sln                 # 桌面端 + 常驻主机 + 全套类库与测试解决方案
│   ├── Hn.Backend.sln                 # 云端后端与后端测试解决方案
│   ├── version.txt                    # 产品唯一版本源（5.0.0）
│   ├── src/
│   │   ├── Hn.Core/                   # 纯领域核心（计费、页码解析、手动双面页序、N-up、拆单、PPT/表格选项，零 IO/UI）
│   │   ├── Hn.Contracts/              # 跨模块契约 DTO 与错误码
│   │   ├── Hn.Raster/                 # PDF 页面光栅化（直接 P/Invoke 原生 pdfium.dll）
│   │   ├── Hn.Printing/               # Windows GDI 静默打印、DEVMODE、分块排空、打印机健康探针与校准
│   │   ├── Hn.Documents/              # 全格式转换引擎（Word/Excel/PPT COM、LibreOffice、Markdown 多引擎、纯 C# 图片/文本）
│   │   ├── Hn.Persistence/            # 配置/主题/工作区/打印机档案/补救台账/离线队列持久化与旧版迁移
│   │   ├── Hn.Cloud/                  # 云端实时通道、HTTP 客户端、定价缓存、字体库与下单工作台客户端
│   │   ├── Hn.LocalServer/            # 内置回环 HTTP 服务（收支清算页 + 云端代理 + 本地缩略图回源）
│   │   ├── Hn.PrintWatch/             # 外部打印监视与账本（捕获绕过本工具的直接打印）
│   │   ├── Hn.Agent/                  # 智能助手（DSH）本机回环控制服务（127.0.0.1 + 令牌鉴权）
│   │   ├── Hn.Agent.Client/           # 智能助手控制口客户端 SDK
│   │   ├── Hn.Update/                 # Ed25519 + SHA-256 自更新校验、暂存、回滚与安装引导
│   │   ├── Hn.Desktop.ViewModels/     # 桌面端打印编排、攒批、空白页拆单与更新 ViewModel
│   │   ├── Hn.Desktop/                # WPF 主窗口、设置/校准/补救/拆单/下单工作台与内嵌结算页（v7.54）
│   │   ├── Hn.Station/                # 常驻打印主机核心（任务执行、三模式控制面、账本、状态快照）
│   │   ├── Hn.Station.Cli/            # 常驻打印主机无头守护进程
│   │   ├── Hn.Station.Console/        # 常驻打印主机大屏状态与控制界面（WPF）
│   │   ├── Hn.Backend/                # ASP.NET Core 10 云端后端（含 --migrate-python-db 数据迁移工具）
│   │   └── Hn.Engine.Client/          # 仅测试引用的 Python 差分对照客户端（不进入发布产物）
│   ├── tests/                         # 15 个 xUnit 测试与独立自检宿主（含 Hn.Architecture.Tests 架构守卫）
│   ├── installer/HN打印工具.iss       # Inno Setup 安装脚本（覆盖升级兼容旧版 %APPDATA% 用户数据）
│   ├── deploy/                        # Linux 后端发布、systemd（2 GB 内存预算）、Nginx 灰度与 SQLite 备份脚本
│   └── tools/                         # 统一门禁 parity.ps1、安装包构建 build-installer.ps1、环境引导等
├── mobile_apps/                       # 移动端与旧版后端基线
│   ├── h_n_print/                     # 微信小程序（原生框架，Component 模式 + 自定义 tabBar）
│   ├── android_app/                   # Android App（Capacitor WebView，纯 HTML/CSS/JS）
│   └── printer-backend/               # 旧版 Flask 后端（对照参考）
├── local_print_tool/                  # 旧版 Python 桌面端（对照参考）
├── docs/screenshots/                  # README 对外演示截图（模拟数据生成）
└── other/                             # 仓库脱敏检查（verify_repo_redaction.py）、截图工具与对照验收脚本
```

---

## 桌面打印工具（`desktop_dotnet/src/Hn.Desktop`）

Windows 原生 WPF 桌面应用（.NET 10）：拖放文件 / `Ctrl+V` 粘贴，自动转换格式后直接经原生 `pdfium.dll` + Windows GDI 静默出纸。

> 下方界面图均由**模拟数据**离屏渲染生成（不连云端、不触碰真实配置，见 `other/tools/readme_screenshots/README.md`），不是真实订单。

![本地打印工具主界面](docs/screenshots/local-print-tool.png)

拆单打印与大作业分块常驻窗（深色主题，模拟数据离屏渲染；浅色主题同名 6 张见 `docs/screenshots/split_print_window/light/`）：

| 空白页拆单 · 询问 | 空白页拆单 · 打印单面组 | 空白页拆单 · 取走确认 |
|---|---|---|
| ![空白页拆单询问](docs/screenshots/split_print_window/01_空白页拆单_询问.png) | ![空白页拆单打印单面组](docs/screenshots/split_print_window/02_空白页拆单_打印单面组.png) | ![空白页拆单取走确认](docs/screenshots/split_print_window/03_空白页拆单_取走确认.png) |
| **空白页拆单 · 打印双面组** | **大作业分块 · 第 1 块打印中** | **大作业分块 · 第 1 块出完待确认第 2 块** |
| ![空白页拆单打印双面组](docs/screenshots/split_print_window/04_空白页拆单_打印双面组.png) | ![大作业分块第1块打印中](docs/screenshots/split_print_window/05_大作业分块_第1块打印中.png) | ![大作业分块第1块出完待确认第2块](docs/screenshots/split_print_window/06_大作业分块_第1块出完_待确认第2块.png) |

### 打印与格式转换管线

```text
源文件 → 类型检测 → 格式转换引擎（Hn.Documents） → PDF → 原生 pdfium.dll 1:1 渲染（Hn.Raster） → Windows GDI 打印（Hn.Printing）
```

| 输入格式 | 转换 / 渲染方式 |
|----------|----------------|
| **PDF** | `Hn.Raster` 直接 P/Invoke 原生 `pdfium.dll`，按**打印机原生设备像素 1:1 渲染**（灰度抖动 / 纯黑白硬阈值 / 彩色 RGB + `DMCOLOR_COLOR`），逐页流式释放内存，不再依赖 SumatraPDF |
| **Word / WPS / RTF**（`.doc` / `.docx` / `.wps` / `.rtf`） | Microsoft Word COM → WPS 文字 COM → LibreOffice（独立临时 profile）降级；`.docx` 预处理剥离外部引用；云端文档 COM 宏安全 `AutomationSecurity=3` 强制 fail-closed |
| **Excel / ET**（`.xls` / `.xlsx` / `.et`） | Excel / WPS 表格 COM（支持工作表选择、纸张/方向/缩放/页眉页脚等 `XlsxLayoutOptions`）→ LibreOffice 兜底 |
| **演示文稿**（`.ppt` / `.pptx` / `.dps` / `.odp`） | PowerPoint COM → WPS 演示 COM → LibreOffice 兜底；支持幻灯片 / 讲义（2/3/4/6/9 张每页、排列方向、加框、隐藏页）/ 备注页 / 大纲，并按引擎与版式签名隔离缓存 |
| **图片**（`.png` / `.jpg` / `.jpeg` / `.bmp`；`.gif` / `.webp` / `.tif`） | 常用位图走纯 C# `ImagePdfConverter`（EXIF 摆正 + 自动/横/竖向排入单页 PDF）；动图/多帧图走 LibreOffice 兜底 |
| **Markdown**（`.md`） | 多引擎自动路由与切换：`auto` / `wkhtmltopdf` / 无头浏览器（Edge/Chrome + 本地 KaTeX 渲染公式与 CSP 隔离）/ `pandoc`（禁用危险的资源内联参数）；`.html/.htm` 按安全策略拒绝直接转换 |
| **纯文本 / 表格文本**（`.txt` / `.csv`） | 纯 C# `PdfGenerator` 自动识别编码（UTF-8 / UTF-16 / GBK / Latin-1）排版生成 PDF |

### 核心特性

#### 1. 排版、色彩与计费
- **三种颜色模式与彩打计价**：支持 `灰度`（默认）、`纯黑白`、`彩色`；按打印队列探测彩色能力并支持按队列覆盖默认颜色；黑白与彩打独立单双面定价，自动汇总费用、耗纸张数与预估耗时
- **每版多页拼版（N-up）**：支持文档类 `1 / 2 / 4 / 6 / 8 / 16` 页合一，自动按拼版后物理页数折算费用、单页硬闸门、双面页序与出纸槽台账，且 `N > 1` 时自动停用封面单独打印
- **多份对照 / 非对照（`collate`）**：多份且多版时可切换逐份成套（`1,2,3 1,2,3`）或逐页连续（`1,1,1 2,2,2`），跨单面/双面统一展开页序
- **逐文件精细参数**：份数、单/双面、长/短边翻页、封面单独打印（多段单面页）、移动端风格页码点选器、全局缩放（适合可打印区 / 实际大小 / 自定义百分比）、逐文件 DPI、图片方向、表格/PPT 专属版式面板
- **多标签页与云端定价同步**：每标签页独立订单/文件/派送/加急/首页/归属与备注；打印完成后自动冻结为只读；单价以云端 `pricing.json` 为权威自动同步，页数未确认前禁止复制价格与计费明细

#### 2. 手动双面、攒批与统一拆单防护
- **手动双面页序单一真相（`ManualDuplexPlanner`）**：1 页文件请求双面强制降单面；无自动双面器机型自动分两趟打印，翻纸窗按出纸进度解锁按钮且**仅认操作员点击放行第 2 趟**；内置「实机双面校准向导」，按打印队列名持久化能力并跨端同步人工确认结论
- **攒批模式（`DuplexStackCoordinator`）**：手动双面机型可将多单并入同一纸叠统一打第 1 趟、人到机前统一翻纸打第 2 趟，严格保证出纸槽独占与落盘续打
- **半成品补救台账（`DuplexRemedyLedger`）**：翻纸跳过、取消或第 2 趟异常不直接误判整单失败，而是记入补救台账支持后续补打或显式作废
- **统一拆单与大作业分块弹窗（`SplitPrintDialog`）**：
  - **空白页率拆单**：支持「空白页占比 + 空白页张数」双阈值提示拆单，先打单面组 → 提示取走并扣减出纸槽台账 → 再打双面组
  - **大作业分块与健康闸门**：超阈值大作业自动按块提交（双面按偶数面切分），块间只读轮询 spooler 等上一块出纸排空再继续；检测到卡纸/缺纸/盖未关/脱机等硬错误立即拦截不降级
- **打印队列不丢活**：打印机忙时新发起的批次自动进入可排序、可落盘重启续打的打印列表；支持文件排序、单面优先与捆绑集合、末尾空白页检测与排除

#### 3. 印前检查、协同工作台与周边能力
- **字体缺失检测与云端字体库**：检测文档缺字并在文件名旁徽标提示，支持从云端字体库检索、一键安装到当前用户字体目录或上报自装字体
- **云端下单工作台（`PublisherSubmitWindow`）**：直接从桌面端将选中文件提交为标准云端订单（支持立即/定时/倒计时预约），或直发到指定常驻打印主机
- **云端接单与暂停计划**：支持多设备唯一接管（仅启用接单的设备收单）、按时段自动暂停接单（暂停期切「仅转换」）、离线订单与状态本地持久化补报、在线设备日志一键聚合收集
- **智能助手（DSH）本机控制接口（`Hn.Agent`）**：仅监听 `127.0.0.1` 随机端口 + 令牌校验（`agent_api.json`），支持受控建单、调参、查询与统计，开关即时生效
- **系统集成与主题**：中性冷灰哑光深/浅/跟随系统主题 + 原生标题栏联动 + 单色矢量图标、托盘常驻、开机自启、跨新旧版本的单实例防双开锁（兼容检测旧 Python 版互斥体）

#### 4. 收支清算与外部打印监视
- 内置 `Hn.LocalServer` 托管 `Static/finance/settlement.html`（**v7.54**）：支持多纸库管理与 A4 纸采购双向预测、完整转账链、服务评分准则（两位小数 + 一键自动算分）、月结冻结、打印机折旧与耗材摊销、按成员/来源统计、设备授权与设备列表
- **外部打印监视（`Hn.PrintWatch`）**：监控绕过本工具直接发往打印机的作业并记入外部打印账本，支持人工确认入账与终态订正
- **本地单缩略图闭环**：本地打印订单自动生成预览缩略图并支持上传云端、跨机管理端代理回源与按保留期自动清理

![收支清算 · 云端数据展示](docs/screenshots/cloud-settlement.jpg)

---

## 常驻打印主机（`desktop_dotnet/src/Hn.Station*`）

面向无人值守 / 小型 Windows 主机（如 N100 迷你主机）的独立常驻打印终端，完全复用 `Hn.Core`、`Hn.Documents`、`Hn.Raster`、`Hn.Printing` 引擎：

- **`Hn.Station.Cli`**：无头常驻守护进程，负责心跳保活、拉取并执行云端任务与远程控制指令（`station_commands` / `command_ack`）、本地账本持久化与硬件故障 `FAULT` 自动停机
- **`Hn.Station.Console`**：配套 WPF 大屏状态与操作界面，实时展示主机状态、排队任务、故障提示，支持**自动出纸 / 人工确认起打 / 手动双面**三种模式及深浅主题切换

---

## 云打印系统（`Hn.Backend` + `mobile_apps/`）

微信小程序 / Android App / 桌面下单工作台提交任务 → `Hn.Backend`（ASP.NET Core 10）存储、鉴权与调度 → 桌面工具或常驻打印主机自动出纸。

| 小程序 / APP · 打印界面 | 小程序 / APP · 我的 |
|---|---|
| ![小程序/APP 打印界面](docs/screenshots/mini-program-print.jpg) | ![小程序/APP 我的](docs/screenshots/mini-program-me.jpg) |

### C# 云端后端（`desktop_dotnet/src/Hn.Backend/`）

- **协议 100% 兼容**：完整承接父子订单模型（`orders` / `order_files`）、MD5 文件去重、双通道分发（实时推送 + HTTP 锁单拉取）、多设备唯一接管、页数分析与待定状态回填、断线恢复与超时兜底、角色与不可删除的许可密钥历史（`super_admin` / `admin` / `user` / `guest`）、无障碍与预约打印、全站订单台账检索与终态人工订正、云端字体库、本地单缩略图治理、打印主机控制面
- **轻量与可观测**：面向 2 GB 内存 Linux 主机优化（`DOTNET_GCHeapHardLimit` 硬上限、SQLite WAL 模式、1 MiB 请求体闸门与转换并发锁、`/healthz` 与 `/api/health` 探针）
- **平滑数据迁移**：内置 `Hn.Backend --migrate-python-db <旧后端数据目录> <新数据库.db>`，无损迁移旧 Flask 版多库/JSON 状态并做完整性与账单对账校验

---

## 语音助手「小印」（附属项目）

桌面打印工具配套语音入口：说出唤醒词「小印」或按热键（默认 `Ctrl+Alt+J`），屏幕底部弹出浮窗进行本地语音识别，并将指令送入 DSH 固定会话；通过只读访问台账与日志（**只读不写**）辅助查询订单与排查问题。

- 仓库：[huonanwholovecomputer/dsh-voice-copilot](https://github.com/huonanwholovecomputer/dsh-voice-copilot)
- 仓库不含唤醒词/识别模型与本机路径配置，换机部署按该仓库 README 配置即可

---

## 外部依赖（Windows 桌面端与主机）

C# 5.0 **无需安装 Python、无需安装 SumatraPDF**。仅在需要转换特定格式时按需调用以下系统软件：

- **Microsoft Office（Word / Excel / PowerPoint）或 WPS Office** — Office / 表格 / 演示文稿转 PDF 首选 COM 引擎（支持表格与 PPT 版式）
- **LibreOffice** — Office / 演示文稿 / 扩展图片转 PDF 兜底引擎（`soffice --headless`，每次转换使用独立临时 profile）
- **Microsoft Edge / Chrome**（系统自带）或 **wkhtmltopdf** / **Pandoc** — Markdown 转 PDF 引擎（含公式自动走无头浏览器 + 本地 KaTeX）

---

## 开发与验证

### 环境要求
- **.NET 10 SDK**（见 `desktop_dotnet/global.json`，当前锁定 `10.0.405`）
- **PowerShell 7+**（推荐，用于运行构建与门禁脚本）
- 可选：**Inno Setup 6 / 7**（编译 Windows 安装包）、**Node.js**（移动端 Capacitor 构建与截图生成）

### 常用开发命令

```powershell
# 1. 构建并运行桌面端
dotnet build desktop_dotnet/Hn.Desktop.sln -c Debug
dotnet run --project desktop_dotnet/src/Hn.Desktop/Hn.Desktop.csproj

# 2. 构建并运行云端后端（开发模式）
dotnet build desktop_dotnet/Hn.Backend.sln -c Debug
dotnet run --project desktop_dotnet/src/Hn.Backend/Hn.Backend.csproj

# 3. 运行常驻打印主机（CLI / 控制台界面）
dotnet run --project desktop_dotnet/src/Hn.Station.Cli/Hn.Station.Cli.csproj -- --help
dotnet run --project desktop_dotnet/src/Hn.Station.Console/Hn.Station.Console.csproj

# 4. 一键统一门禁（构建 0 警告 + 全量桌面/后端测试 + 架构守卫 + 独立自检宿主 + Parity 对账）
pwsh -NoLogo -NoProfile -File desktop_dotnet/tools/parity.ps1
```

Windows 上也可直接双击仓库根目录的 `启动 C# 源码版.cmd`，它会加载 `desktop_dotnet/tools/env.ps1` 后以源码运行桌面端。

### 移动端开发

- **微信小程序**：用微信开发者工具打开 `mobile_apps/h_n_print/`；本地覆盖后端地址可在同目录创建 `utils/config.local.js`（已排除 git）
- **Android App（Capacitor WebView）**：
  ```powershell
  cd mobile_apps/android_app
  npx cap sync android && npx cap open android
  # 打包：.\build-apk.ps1（Debug）或 .\build-release-apk.ps1（Release，内含 cap sync）
  ```

---

## 打包与部署

### Windows 桌面端打包与自更新

使用一体化发布脚本（`dotnet publish` 自包含 `win-x64` + 产物排除自检 + Inno Setup 编译，自动拦截任何用户数据、测试产物与 `.py` 文件进入安装包）：

```powershell
# 版本号统一维护在 desktop_dotnet/version.txt
pwsh -NoProfile -File desktop_dotnet/tools/build-installer.ps1
# 仅复用现有发布目录重新编译安装包：
pwsh -NoProfile -File desktop_dotnet/tools/build-installer.ps1 -SkipPublish
```

- **用户数据与程序目录解耦**：运行时数据统一存 `%APPDATA%\HN打印工具\`（覆盖安装/卸载重装不丢配置；首次运行自动兼容/迁移旧版数据）
- **安全自更新（`Hn.Update`）**：支持检查清单、**Ed25519 签名 + SHA-256 哈希校验**、保留上一版本回滚包、静默安装并自动拉起新版本

### Linux 云端后端发布与部署

所有生产部署模板位于 `desktop_dotnet/deploy/`（不含真实凭据与域名，部署时替换 `REDACTED-*` 占位符）：

```powershell
# 本地构建 linux-x64 发布目录（默认框架依赖，加 -SelfContained 打自包含包）
pwsh -NoProfile -File desktop_dotnet/deploy/publish-backend-linux.ps1
```

目标 Linux 服务器部署要点：
1. 参考 `desktop_dotnet/deploy/hn-backend.env.example` 创建 `/etc/hn-backend/hn-backend.env`（权限 `0640`）
2. 若从旧版 Python Flask 后端迁移，先执行演练与数据迁移：
   `dotnet /opt/hn-backend/Hn.Backend.dll --migrate-python-db <旧数据目录> /var/lib/hn-backend/hn-backend.db`
3. 安装 `desktop_dotnet/deploy/hn-backend.service`（仅监听 `127.0.0.1:19388`，配合 `nginx-hn-backend-canary.conf` 做 HTTPS 反向代理与灰度切流）
4. 配置定时备份：`desktop_dotnet/deploy/backup-sqlite.sh`（在线热备 + `PRAGMA integrity_check`）

---

## 关键配置文件

| 文件 | 说明 |
|------|------|
| `desktop_dotnet/version.txt` | C# 桌面端、安装包与程序集唯一版本号来源 |
| `%APPDATA%\HN打印工具\print_config.json` | 桌面端配置（打印机、单价、默认参数、云端连接与工作区状态），运行时自动生成 |
| `%APPDATA%\HN打印工具\printer_profiles.json` | 按打印队列名记录的双面能力（人工确认/探测）、彩色能力与速度校准档案 |
| `%APPDATA%\HN打印工具\theme_settings.json` | 主题设置（浅色 / 深色 / 跟随系统） |
| `/etc/hn-backend/hn-backend.env` | Linux 后端环境变量配置（微信 AppId/Secret、令牌与路径，不入 git） |
| `mobile_apps/h_n_print/utils/config.local.js` | 小程序本地调试地址覆盖（不入 git） |
| `mobile_apps/android_app/android/app/keystore.properties` | Android 发布签名配置（不入 git，请单独备份 keystore） |

---

## 调试、诊断与截图重放

- **运行日志与崩溃日志**：`%APPDATA%\HN打印工具\logs\`（桌面端「帮助 → 日志」支持查看本机日志与一键聚合在线设备日志）
- **独立无头自检宿主**：`dotnet run --project desktop_dotnet/tests/Hn.SelfTestHost/Hn.SelfTestHost.csproj`
- **内置离线渲染命令**（不连云端、不打印、不改真实配置）：
  - 桌面主界面 README 演示图：`Hn.Desktop.exe --render-readme docs/screenshots/local-print-tool.png --dark`
  - 拆单/大作业分块 6 阶段常驻窗：`Hn.Desktop.exe --render-split-dialogs <输出目录>`
  - 结算页与移动端 3 张演示图：`node other/tools/readme_screenshots/gen_web_shots.mjs`

---

## 公开仓库安全与脱敏

本仓库为公开仓库，严禁提交真实 IP、域名、私钥、token、姓名、手机号、openid 或顾客文件。首次克隆请安装仓库钩子：

```powershell
powershell -ExecutionPolicy Bypass -File other/tools/install_git_hooks.ps1
```

提交前按明确路径 `git add`（禁止 `git add -A`），并运行脱敏检查：

```powershell
python other/tests/verify_repo_redaction.py --staged
```

细则见 [SECURITY.md](SECURITY.md)。

## License

MIT
