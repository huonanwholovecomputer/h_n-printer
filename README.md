# HN 打印系统

> **维护公告（自 v4.9.2 起，当前 Python 桌面端 v4.9.3 / Android App 1.1.84）**：Python 版本（`master` 分支）将于 2027-01-29 终止维护。此后桌面端发布版本将切换为 C# 版本，C# 分支（`refactor/csharp-desktop`）将设为默认分支。

一套面向「本地批量打印 + 云端提交自动出纸 + 经营对账」场景的打印管理解决方案，由本地打印工具与云打印系统两部分组成，共享同一套定价模型、文档转换与打印管线：

| 子系统 | 目录 | 入口 | 用途 |
|--------|------|------|------|
| **本地打印工具** | `local_print_tool/` | `python main.py` | Windows 桌面应用（PySide6），拖放文件一键批量打印、手动双面/攒批、下单工作台、内置收支清算，同时接收云端任务 |
| **常驻打印主机** | `local_print_tool/station/` | `python -m station` | 面向无头/小型打印主机的常驻打印终端，支持双端同级控制台与全站台账 |
| **云打印系统** | `mobile_apps/` | 见下文 | 三组件：微信小程序 + Android App（Capacitor）+ Flask/SocketIO 后端 |

**桥接点**：`local_print_tool/cloud_client.py` 让本地打印工具通过 SocketIO 长连接 + HTTP 拉取双通道接收云端任务；同时桌面端也内置「发到云端/主机」下单工作台，可将任务直接派发给其他在线打印设备或常驻主机。

---

## 目录结构

```
.
├── local_print_tool/              # 本地打印工具（Windows 桌面应用，PySide6）
│   ├── main.py                    # 程序入口（单实例检查、崩溃取证、主题初始化）
│   ├── gui.py                     # MainWindow 主窗口装配
│   ├── ui/                        # 拆分后的 UI 包
│   │   ├── mixins/                # 标签页、表格、转换、打印队列、手动双面、攒批、云同步、字体等 Mixin
│   │   ├── dialogs/               # 手动双面翻纸窗、攒批队列、半成品补救、云端与外部监视弹窗
│   │   ├── settings/              # 独立设置窗口与分页设置页
│   │   ├── widgets/               # 拖放表格、主题化复选框/单选按钮等控件
│   │   ├── workers/               # 转换、打印、双面、字体后台 Worker
│   │   └── icons.py               # 单色矢量图标集
│   ├── station/                   # 小型打印主机 / 常驻打印终端（协议、云链路、实机执行、本地账本）
│   ├── converter.py               # 通用文档转 PDF（多引擎降级、Markdown 四引擎、可选沙箱）
│   ├── pdf_printer.py             # 原生设备像素 1:1 渲染 + Windows GDI 静默打印（三级降级）+ 大作业分块
│   ├── manual_duplex.py           # 手动双面两趟页序引擎
│   ├── duplex_stack.py            # 攒批模式纸叠账本（多任务合并翻纸）
│   ├── duplex_remedy.py           # 手动双面半成品补救台账
│   ├── blank_split.py             # 空白页率计算与单双面拆单
│   ├── xlsx_printer.py / ppt_printer.py / nup_layout.py  # 表格版式、演示文稿讲义、多合一拼版
│   ├── font_check.py / font_cloud.py / font_install.py   # 缺字检测、云端字体库同步与一键安装
│   ├── cloud_client.py            # 云端任务接收（SocketIO + HTTP 兜底 + 403 Token 自愈）
│   ├── publisher_*.py             # 桌面端下单工作台（向云端/主机提交普通单与分钟级预约单）
│   ├── staging.py / offline_sync.py / net_direct.py      # 工作副本暂存、离线同步、云端直连绕过代理
│   ├── print_watch.py             # 外部打印监视与自动记账
│   ├── agent_api.py / agent_ops.py  # 智能助手（DSH）本地回环 HTTP 控制接口
│   ├── stats_server.py            # 内置 HTTP 服务（收支清算页面 + 云端 API 代理）
│   ├── finance/settlement.html    # 收支清算与经营分析面板（v7.54）
│   └── paths.py / updater.py / single_instance.py / tray_icon.py  # 数据目录、自更新、单实例、系统托盘
├── mobile_apps/                   # 云打印系统
│   ├── h_n_print/                 # 微信小程序（原生框架，Component 模式 + 玻璃滑块自定义 tabBar）
│   ├── android_app/               # Android App（Capacitor WebView，与小程序页面逻辑同源）
│   └── printer-backend/           # Flask + Flask-SocketIO + SQLite + APScheduler 后端
│       ├── app.py                 # 应用入口与蓝图装配
│       ├── blueprints/            # auth / orders / printer / files / finance / admin / fonts / logs
│       ├── core/                  # 配置、安全鉴权、SQLite 封装、运行时状态
│       ├── services/              # 订单调度、设备管理、文件去重、页数分析、统一定价
│       ├── realtime.py / scheduler_jobs.py / station_api.py  # 实时通道、定时任务、站点接口
│       └── deploy_backend.sh      # 生产目录部署唯一入口（含排除列表与占位符守卫）
└── other/                         # 验收测试与工具收纳
    ├── tests/                     # 自动化回归验收套件（run_all.py）
    └── tools/                     # 运维辅助工具与 README 界面截图生成器
```

---

## 本地打印工具（`local_print_tool/`）

Windows 桌面应用：拖放文件 / `Ctrl+V` 粘贴，自动转换格式后静默打印，也可接收云端任务或作为下单工作台向云端/打印主机派单。

> 下面几张界面图均使用**模拟数据**离屏渲染生成（脚本在 `other/tools/readme_screenshots/`，随时可重放），不包含真实订单或个人信息。

![本地打印工具主界面](docs/screenshots/local-print-tool.png)

### 打印管线与格式支持

```
文件 → 工作副本暂存 → 类型检测与字体检查 → 转换引擎 → PDF → 原生像素 1:1 渲染 → Windows GDI 打印（三级降级）
```

| 输入类型 | 转换与渲染方式 |
|----------|----------------|
| **PDF** | PyMuPDF 按打印机**原生设备像素 1:1 渲染**（无二次缩放；单色队列自动 1bit 阈值 / Floyd–Steinberg 抖动自适应，默认「自动(设备原生)」）→ Windows GDI 打印 |
| **Word / WPS / RTF** | COM 自动化（Word → WPS → LibreOffice 兜底），COM 后台预热与并发闸门，支持按来源隔离 |
| **Excel / ET** | 支持工作表选择（活动工作表/全部）与缩放版式设置，经 Office/WPS COM 转 PDF |
| **PPT / PPTX** | PowerPoint / WPS 原生导出，支持单页与讲义版式 |
| **图片** | reportlab 排入单页 PDF，支持自动 / 横向 / 竖向方向 |
| **Markdown / HTML** | 四引擎可选（`auto` / `wkhtmltopdf` / Edge 无头浏览器 + 本地 KaTeX 渲染 LaTeX / `pandoc`） |
| **TXT / CSV** | reportlab 排版输出 PDF |

### 核心特性

#### 打印管线与防呆保护
- **多引擎转换与三级打印降级**：Office 文档支持 Word COM → WPS COM → LibreOffice 降级；PDF 打印支持 Windows GDI 原生 → SumatraPDF → 应用层逐页循环降级
- **原生 1:1 渲染与单页硬闸门**：按目标设备原生 DPI 逐页渲染并即时释放位图，小字锐利且低内存占用；1 页文件请求双面时自动降为单面
- **大作业分块与健康闸门**：超长作业自动分块提交并在块间等待出纸槽排空；检测到卡纸/缺纸/盖未关/端口离线时立即停发并阻止错误降级
- **逐文件精细参数**：份数、逐份对照（1,2,3 / 1,1,1）、单双面与长短边翻转、颜色模式（灰度/纯黑白/彩色）、多合一拼版（1–16 合 1）、封面单独打印、页码范围、DPI 上限、打印缩放、图片方向
- **排版与空白页防护**：自动检测 PDF `/Rotate` 真实方向；检测文档末尾连续空白页并支持一键排除（排除页不计费）；空白页率统计与「单面文件优先打印」拆单
- **字体缺失检测与云端字体库**：打印前检查 Word/PDF 缺失字体（含未嵌入字体），支持对接云端字体库自动匹配下载、缺字上报与一键安装
- **文件安全暂存与排队**：入列文件自动复制到 `%APPDATA%` 工作副本（从压缩包拖拽或原件删除仍可打印）；支持文件拖放/快捷键排序、`Ctrl+Z` 撤销、捆绑集合；打印进行中新增任务自动进入可调序、可落盘续打的打印队列

#### 手动双面与攒批模式
- **无自动双面器完整支持**：内置两趟页序引擎（配对/逆序/空白占位），实机校准档案与打印速度预估；翻纸窗按比例解锁「继续打第 2 趟」按钮防止误触
- **攒批合并翻纸**：多任务合并整叠打第 1 趟、统一翻纸打第 2 趟，支持出纸槽容量账本、远程开关与崩溃续打
- **半成品补救台账**：翻纸跳过、中途取消或第 2 趟失败的任务记入补救台账，支持定位缺页补打或显式作废，不误判完成/失败
- **按打印队列同步双面能力**：同一主机挂多台打印机时按打印队列独立记录双面能力，人工确认结果跨端同步

#### 云端协同、下单与常驻体验
- **双通道云任务接收与多设备唯一接管**：SocketIO 实时推送 + HTTP 轮询兜底，支持云端直连绕过系统代理与 401/403 设备 Token 自愈；多机共连时仅「启用接单」的唯一设备接单，支持暂停接单计划
- **桌面下单工作台（发到云端/主机）**：可在本地工具中直接拖放文件、设置参数并向云端其他设备或小型打印主机提交即时单 / 分钟级预约单
- **托盘常驻与多端配套**：支持后台系统托盘常驻、开机自启、静默启动、单实例置前唤醒、浅色/深色/跟随系统主题（全端单色矢量图标与哑光视觉统一）
- **在线设备日志收集与智能助手接口**：日志管理支持按文件分片拉取后端与全网在线设备日志；提供回环 HTTP 控制口（`agent_api.py`）供外部助手安全查询与操作

#### 收支清算与经营台账（`finance/settlement.html`）
- **云端数据与多维对账**：按月/自定义区间/成员/来源筛选，支持趋势柱状图下钻到单日逐时视图、订单状态/来源/免费占比环形图与成员自动对账
- **完整账务与资产管理**：涵盖收支清算、手动记账、完整转账链与月结冻结、打印时段统计、墨粉覆盖率与耗材摊销、打印机折旧台账、多纸库管理与 A4 纸采购双向预测
- **外部打印监视与终态订正**：自动监视本机外部打印并记账；订单明细支持带密码锁定的终态人工订正（仅允许终态，设备回报为最终裁决）与文件缩略图预览
- **权限与离线支持**：分模块独立密码保护、设备授权绑定与历史设备清理、离线缓存模式

![收支清算 · 云端数据展示](docs/screenshots/cloud-settlement.jpg)

### 外部依赖（Windows，按需安装到系统）

- **Microsoft Word / WPS** — Word / Excel / PPT 转 PDF 首选 COM 引擎
- **LibreOffice** — Office 转 PDF 兜底引擎（`soffice --headless`）
- **wkhtmltopdf / Microsoft Edge / Pandoc** — Markdown / HTML 转 PDF 引擎（含本地 KaTeX 公式渲染）
- **SumatraPDF** — Windows 静默打印二级兜底

### 快速开始

```bash
cd local_print_tool
pip install -r requirements.txt
python main.py
```

### 打包发布

正式发布走一体化构建脚本（PyInstaller API 调用 + Inno Setup 7 一步完成，规避中文 argv 传参问题）：

```bash
cd local_print_tool
python build_installer.py                       # 产出 dist/h_n-printer_setup_v{版本}.exe
python build_installer.py --skip-pyinstaller    # dist 已是最新时跳过重打包
```

发布流程：

1. **版本号同步递增**：`local_print_tool/gui.py` 的 `APP_VERSION`、`local_print_tool/version_info.txt`、`local_print_tool/installer/HN打印工具.iss` 的 `MyAppVersion`、`local_print_tool/installer/update.json` 的 `version`；打 APK 时同步更新 `mobile_apps/android_app/android/app/build.gradle` 的 `versionName` / `versionCode`（更新清单由打包脚本回写）。
2. **构建**：`python local_print_tool/build_installer.py`（自动探测 Inno Setup 7 的 `ISCC.exe`，`PYTHONPATH` 需清空）。
3. **更新清单与签名**：填写 `local_print_tool/installer/update.json` 的 `version` / `md5` / `sha256` / `notes`，用 `local_print_tool/tools/sign_update_manifest.py` 写入 `ed25519` 签名。**v4.9.0 起清单不含 `url`**（加速通道由下载码换短时令牌，公开用户走 GitHub Release）。
4. **分发与自更新**：每版发布 GitHub Release（附安装包 exe 与 APK），`update.json` 上传至服务器更新目录；客户端 `updater.py` 每 2 小时静默复检，下载后执行 **sha256 复核 + ed25519 验签**，确认后通过 `update.cmd` 静默安装并启动新版本。

PyInstaller 仍保留两份 `.spec`（由 `build_installer.py` 内部调用）：`HN打印工具.spec`（Release 无控制台）与 `HN打印工具_debug.spec`（Debug 带控制台，用于现场排查崩溃）。

**用户数据与程序目录解耦**：运行时配置与数据（`print_config.json` / `theme_settings.json` / 暂存副本 `file_cache/` / 收支数据 / 日志 / PDF 缓存等）统一保存在 `%APPDATA%\HN打印工具\`（`paths.py` 自动迁移旧版绿色目录数据），覆盖安装与卸载重装不丢配置。

### 已完成订单自动清理

`PrintJob.sent=True`（打印成功回报后置位并持久化）标记「已完成」，是清理与云端放弃的唯一判据：

- **退出时**：全部任务已 `sent` 则自动清空已完成订单（不弹窗、不放弃已完成云端任务，仅回收缓存）；存在未完成任务则弹窗确认后再清理并放弃未打印的云端任务。
- **启动时**：兜底清除上次强杀/崩溃遗留的「全部已 `sent`」标签页；半成品补救待处理任务与部分完成标签页受保护不被误清。

---

## 云打印系统（`mobile_apps/`）

微信小程序 / Android App 提交打印任务 → Flask 后端存储分发 → Windows 本地工具或常驻打印主机自动打印。

| 小程序 / APP · 打印界面 | 小程序 / APP · 我的 |
|---|---|
| ![小程序/APP 打印界面](docs/screenshots/mini-program-print.jpg) | ![小程序/APP 我的](docs/screenshots/mini-program-me.jpg) |

```
mobile_apps/
├── h_n_print/              # 微信小程序（原生框架，Component 模式 + 玻璃滑块自定义 tabBar）
├── android_app/            # Android App（Capacitor WebView，与小程序逻辑同源，无需微信）
└── printer-backend/        # Flask + Flask-SocketIO + SQLite + APScheduler 模块化后端
```

### 移动端亮点

- **全格式提交与精细参数**：支持 PDF、Word/WPS/RTF、Excel/ET、PPT/PPTX、Markdown（可选渲染引擎）、图片与文本；支持逐文件份数、逐份对照、颜色模式、多合一版面（1–16 合 1）、末尾空白页自动排除、封面单独打印、文件排序与捆绑集合
- **多页缩略图与全屏预览**：支持云端文件与**本地单缩略图云端回传**的多页翻页预览及全屏缩放，支持 WebP/JPEG 分层尺寸协商
- **统一视觉与顺滑交互**：全端中性哑光浅/深色主题统一、SVG 图标、底部玻璃滑块 Tab 栏（支持跟手拖动与可打断转场）、Android 物理返回键接管、文件保留期与隐私告知
- **管理与主机控制**：内建「我的文件」「云端字体库」「全站订单」「小型打印主机控制台」「许可密钥」「管理员与历史授权」「服务器存储与防滥用设置」

### 后端核心机制

- **父子订单模型**：`orders` 存父订单聚合状态与附加服务（派送/加急/首页/备注），`order_files` 存逐文件参数、排序/集合信息与子状态；聚合优先级 `failed > printing > queued > sent > canceled`
- **双通道分发与唯一接管**：SocketIO 实时推送 + HTTP `GET /api/pull_queued_orders` 拉取（`db_lock` + `BEGIN IMMEDIATE` 先锁后推）；多设备在线时仅分发给「启用接单」的唯一接管设备（`printer_claim.json`）
- **MD5 去重与页数分析**：后端 `uploads/md5_index.json` 对同 MD5 文件去重并缓存已验证页数；PDF/图片服务端即时确定页数，Office 文档通过在线客户端 COM 转换回报页数；本地工具另维护 `pdf_cache/` 避免重复转换
- **多层断线恢复**：断线即时回滚 `printing → queued`，配合 60s 超时检测、2min 孤儿任务回收与启动时残留重置
- **无障碍与预约打印**：跨端三阶段（提交 → 后台提前下发文件 → 到点按服务端时间自触发打印），支持即时、指定时刻与分钟级倒计时预约，忙碌时自动入队补打
- **角色与永久授权留痕**：`super_admin` / `admin` / `user` / `guest` 四级权限；临时许可密钥兑换后在下单时消费，**已使用密钥永不硬删**，统一归入「历史授权用户」留痕
- **统一定价模型**：单面 0.3 元/页，双面 0.4 元/张（奇数页末页按单面计费）；价格与附加服务费以云端 `pricing.json` 为权威，各端定期同步；管理员自行打印标记 `is_free=1` 不计入营收
- **运维与安全保障**：文件访问 JSONL 审计（fail-open）、SQLite 5 分钟滚动快照与备机演练工具、凭据轮换检查与依赖 CVE 扫描脚本（`printer-backend/ops/`）

---

## 语音助手「小印」（附属项目）

本地打印工具配了一个语音入口：说一句「小印」或按热键（默认 `Ctrl+Alt+J`），屏幕底部弹出浮窗开始听，本机识别成文字后送进 DSH 的一个固定会话，回答贴回同一个窗里。它只读本系统的台账 `ledger.db` 与打印机日志（**只读不写**），用来回答「这份文件是谁发的」「这个群该不该查」这类问题；脱离台账数据时也可作为通用语音开麦入口。

- 仓库：[huonanwholovecomputer/dsh-voice-copilot](https://github.com/huonanwholovecomputer/dsh-voice-copilot)
- 安装：复制 `cordis.patch.example.yml` 为 `cordis.patch.yml`（改 `dataDir` / `agentPreset` / `cwd` 三个值），用 `dsh plugin --profile <profile> add <本目录>` 安装为 bundle，重启桌面端浮窗即自动启动
- 仓库不含唤醒词/识别模型（`models/`，约 2 GB）与本机路径配置，换机需自行拷贝

---

## 开发与验收

### 本地打印工具

```bash
cd local_print_tool
pip install -r requirements.txt
python main.py
```

### 云打印后端（开发模式）

```bash
cd mobile_apps/printer-backend
pip install -r requirements.txt
cp config.py.example config.py   # 填写微信/服务器配置
python app.py                    # Flask 开发服务器，127.0.0.1:5000
```

### 微信小程序

用微信开发者工具打开 `mobile_apps/h_n_print/`。API 地址在 `utils/config.js` 的 `BASE_URL`，本地开发可在同目录创建 `config.local.js`（已加入 `.gitignore`）覆盖默认值：

```js
const LOCAL_CONFIG = { BASE_URL: 'https://你的地址' }
module.exports = { LOCAL_CONFIG }
```

### Android App（Capacitor WebView）

```bash
cd mobile_apps/android_app
npx cap sync android && npx cap open android
# 浏览器预览：直接打开 www/index.html
```

本地调试可使用测试钩子 `window.__HN_TEST_BASE_URL__ = 'http://127.0.0.1:端口'`。构建 APK 必须走打包脚本（内含 `cap sync`）：`.\build-apk.ps1`（Debug）或 `.\build-release-apk.ps1`（正式签名 + 混淆，详见 `mobile_apps/android_app/README.md`）。

### 自动化验收测试

```bash
python other/tests/run_all.py                  # 全量回归验收（退出码 0 通过）
python other/tests/run_all.py --only duplex    # 按关键字运行子集
python other/tests/verify_repo_redaction.py --staged  # 提交前公开仓库脱敏检查
```

---

## 部署（生产环境）

需自行准备 Linux 服务器（Ubuntu 22.04+），配置域名、SSL 证书、Nginx 反向代理与 systemd 服务。

后端已拆分为多目录包结构，**统一使用部署脚本发布**（内置运行时文件排除表，防止覆盖生产 `config.py` / 数据库 / 上传文件）：

```bash
cd mobile_apps/printer-backend
bash deploy_backend.sh --dry-run                    # 预览上传清单（不连服务器）
SSH_TARGET=root@YOUR_SERVER bash deploy_backend.sh  # 目录打包 + 上传 + 重启服务
```

生产环境建议：
- systemd 托管 `gunicorn + eventlet`（独立 venv）
- Nginx 反向代理 HTTPS 与接口 IP 限速（参考 `mobile_apps/printer-backend/nginx-*.conf`）
- 定时备份数据库与 5 分钟滚动快照（`backup.sh`、`ops/ha_snapshot.sh`）
- 生产配置 `config.py`、SQLite 数据库（`orders.db` / `users.db`）、`uploads/`、`logs/`、`devices.json` 等运行时状态仅在服务端维护

---

## 关键配置文件

| 文件 | 说明 |
|------|------|
| `%APPDATA%\HN打印工具\print_config.json` | 本地工具配置（打印机、价格、任务列表与排队），运行时自动生成 |
| `%APPDATA%\HN打印工具\theme_settings.json` | 主题设置，运行时自动生成 |
| `%APPDATA%\HN打印工具\printer_profiles.json` | 按打印队列记录的手动双面校准与能力档案 |
| `mobile_apps/printer-backend/config.py` | 后端配置（需手动创建，含微信密钥/管理员 openid 等），不提交 git |
| `mobile_apps/printer-backend/pricing.json` | 云端权威定价配置，供 `/api/pricing` 读取 |
| `mobile_apps/h_n_print/utils/config.js` | 小程序默认 API 地址 `BASE_URL` |
| `mobile_apps/h_n_print/utils/config.local.js` | 小程序本地调试地址覆盖，不提交 git |
| `mobile_apps/android_app/android/app/release.keystore` | Android 发布签名 keystore，不提交 git（务必单独备份） |
| `mobile_apps/android_app/android/app/keystore.properties` | Android 发布签名密码与别名配置，不提交 git |

---

## 调试辅助

- `%APPDATA%\HN打印工具\logs\crash_traceback.txt` — 未捕获异常的完整 traceback 与崩溃取证
- `%APPDATA%\HN打印工具\logs\local_tool.log` — 本地运行日志；界面「日志管理」支持分片拉取后端日志并聚合收集所有在线设备日志
- `HN打印工具_debug.spec` — Debug 打包配置（带控制台，便于现场排查问题）

---

## 更多细节

- 安全与脱敏规范见 [SECURITY.md](SECURITY.md)
- 后端部署与配置指南见 [mobile_apps/printer-backend/DEPLOY.md](mobile_apps/printer-backend/DEPLOY.md)
- 验收与工具目录说明见 [other/README.md](other/README.md)
- README 中的四张界面图可用模拟数据重放（不连云端、不碰真实配置）：
  - `python other/tools/readme_screenshots/gen_gui_shot.py`（本地打印工具）
  - `node other/tools/readme_screenshots/gen_web_shots.mjs`（收支清算 + 小程序/APP）

## License

MIT
