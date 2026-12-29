# HN 打印系统

> **维护公告（自 v4.9.2 起）**：Python 版本（`master` 分支）将于 2027-01-29 终止维护。此后桌面端发布版本将切换为 C# 版本，C# 分支（`refactor/csharp-desktop`）将设为默认分支。

一套面向"云端提交、本地自动打印"场景的打印管理解决方案，包含两个共享定价模型与打印管线的子系统：

| 子系统 | 目录 | 入口 | 用途 |
|--------|------|------|------|
| **本地打印工具** | `local_print_tool/` | `python main.py` | Windows 桌面应用（PySide6），拖放文件一键批量打印，同时接收云端打印任务 |
| **云打印系统** | `mobile_apps/` | 见下文 | 三组件：微信小程序 + Android App + Flask 后端 |

**桥接点**：`local_print_tool/cloud_client.py` 让本地打印工具也能接收云端任务（SocketIO 长连接 + HTTP 拉取双通道），但本地工具的主职仍是手动批量打印。

---

## 目录结构

```
.
├── local_print_tool/            # 本地打印工具（Windows 桌面应用）
│   ├── main.py                  # 程序入口
│   ├── gui.py                   # PySide6 主窗口
│   ├── converter.py             # 通用文件转 PDF（多引擎降级）
│   ├── pdf_printer.py           # PDF 静默打印（三级降级）
│   ├── printer_config.py        # PrintJob 数据类 / 配置读写 / 计费
│   ├── order_tabs.py            # Tab 标签栏 + 文件卡片组件
│   ├── cloud_client.py          # 云端任务接收（SocketIO + HTTP 双通道）
│   ├── offline_sync.py          # 离线订单暂存与自动上传
│   ├── single_instance.py       # 单实例锁（重复启动时置前既有窗口）
│   ├── paths.py                 # 用户数据目录管理（%APPDATA%）+ 旧版数据迁移
│   ├── updater.py               # 自更新（检查 / 下载 / sha256+ed25519 校验 / 静默安装）
│   ├── stats_server.py          # 内置 HTTP 服务器（收支清算页 + API 代理）
│   ├── finance/settlement.html  # 收支清算页面
│   └── theme_manager.py         # 浅色/深色/跟随系统主题
├── mobile_apps/                 # 云打印系统
│   ├── h_n_print/               # 微信小程序（原生框架）
│   ├── android_app/             # Android App（Capacitor WebView，无需微信）
│   └── printer-backend/         # Flask + Flask-SocketIO + SQLite 后端
```

---

## 本地打印工具（`local_print_tool/`）

Windows 桌面应用：拖放文件 / Ctrl+V 粘贴，自动转换格式后静默打印。

> 下面几张界面图都用**模拟数据**渲染生成（脚本在 `other/tools/readme_screenshots/`，可重放），不是真实订单。

![本地打印工具主界面](docs/screenshots/local-print-tool.png)

### 打印管线

```
文件 → 类型检测 → 转换引擎 → PDF → Windows GDI 打印（三级降级）
```

| 输入类型 | 转换方式 |
|----------|----------|
| PDF | PyMuPDF 渲染 300 DPI 位图 → GDI 打印（DEVMODE 配置） |
| Word | COM 自动化（Word → WPS → LibreOffice 兜底） |
| 图片 | reportlab 排入单页 PDF |
| Markdown / HTML | markdown 库 → wkhtmltopdf |
| TXT / CSV | reportlab 简单排版 |

### 核心特性

- **多引擎转换降级**：Microsoft Word COM → WPS COM → LibreOffice 三级智能降级，COM 后台预热
- **三级打印降级**：Windows GDI 原生 → SumatraPDF → 应用层循环
- **标签页系统**：每标签页独立文件列表与计费设置，`PrintJob.sent=True` 后锁定不可编辑
- **逐文件参数**：份数 / 双面 / 页码范围 / 渲染 DPI / 图片方向（自动/横向/竖向）
- **自动计费**：单面 0.3 元/页，双面 0.4 元/张（与后端 `calculate_price` 核心逻辑一致）
- **价格云端同步**：单双面/首页/派送/加急以云端 `pricing.json` 为权威（首页费默认 0.10），本地工具启动/连线/每 5 分钟自动校验同步，小程序 / APP 单价经 `/api/pricing` 同步（不再硬编码）
- **云任务接收**：SocketIO 长连接实时推送 + HTTP 拉取补充，断线自动重连
- **多设备接单唯一接管**：多台设备共连服务器时，仅「启用接单」的设备接收订单（同一时间唯一接管者，被占用时提示接管者名称与所有者）
- **云端订单归属**：绑定用户按绑定成员显示归属，未绑定普通用户显示「普通用户」；云端订单标签页的归属/自打/附加服务来自下单方，本地不可调整
- **设备授权**：收支清算「授权」页绑定本设备所有者（新建标签页默认归属该所有者、默认关闭「管理员自行打印」）并查看所有云端设备在线状态；设备列表可删除历史遗留设备（升级/重装产生的重复 client_id，删除接单设备时自动清空接管）
- **无障碍后台打印**：无障碍订单自动创建的标签页在后台进行，不打断当前操作
- **离线同步**：离线订单暂存本地 SQLite，联网后自动上传，最多重试 5 次
- **主题**：浅色 / 深色 / 跟随系统，写 `theme_settings.json`
- **单实例锁**：同一时间仅允许一个实例运行；重复启动时自动把既有实例的窗口置于前台（Windows 命名互斥体 + 命名事件通知，`single_instance.py`）
- **收支清算**：内置 `finance/settlement.html`，日期流水自动归月、分模块密码（含「授权」独立密码）、多人均摊、云端成员维度统计、设备授权与设备列表
- **在线设备日志收集**：本地工具「日志管理」可一键收集所有在线打印设备的本机日志（后端 `/api/log/collect_all` 中转，SocketIO `request_log`/`logs` 事件聚合回报）
- **本地订单归属**：用户任务列表（历史授权用户 / 管理管理员 / 我的订单）与密钥记录「关联订单」计数并入归属成员的本地打印订单，与收支清算成员口径一致

![收支清算 · 云端数据展示](docs/screenshots/cloud-settlement.jpg)

### 外部依赖（Windows，需安装到系统）

- **Microsoft Word / WPS** — Office 文档转 PDF 首选引擎（比 LibreOffice 更可靠）
- **LibreOffice** — Office 转 PDF 兜底引擎（`soffice --headless`）
- **wkhtmltopdf** — HTML/Markdown 转 PDF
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
python build_installer.py            # 产出 dist/h_n-printer_setup_v{版本}.exe
python build_installer.py --skip-pyinstaller   # dist 已是最新时跳过重打包
```

发布流程：

1. **版本号同步递增**：`local_print_tool/gui.py` 的 `APP_VERSION`、`local_print_tool/version_info.txt`（4 处）、`local_print_tool/installer/HN打印工具.iss` 的 `MyAppVersion` 默认值、`local_print_tool/installer/update.json` 的 `version`；打 APK 时还要改 `mobile_apps/android_app/android/app/build.gradle` 的 `versionName/versionCode`（三份 `app_update.json` 由打包脚本回写）。
2. **构建**：`python local_print_tool/build_installer.py`（依赖 Inno Setup 7 的 ISCC.exe，脚本自动探测安装路径；`PYTHONPATH` 需清空）。
3. **准备更新清单** `local_print_tool/installer/update.json`：填 `version` / `md5` / `sha256` / `notes`，并用 `local_print_tool/tools/sign_update_manifest.py` 写入 `sig_algo`/`sig`（ed25519）。**4.9.0 起清单不含 `url`**（由下载码换短时令牌），不要再加回。
4. **分发**：安装包 exe 上传私有 COS 桶（凭下载码换短链），并**每版必发 GitHub Release**（带 exe 与约定命名的 APK，Release 说明必须写清用户可见变化）；`update.json` 只上传服务器 `/home/printer-backend/updates/`。
5. 自更新链路由 `updater.py` 完成：检查版本 → 下载到 `%LOCALAPPDATA%\HN打印工具\updates` → **sha256 复核 + ed25519 验签** → 用户确认后 `update.cmd` 静默安装 → 启动新版本。

详细发布步骤见 `docs/部署与发版.md`（本地文档，不入公开仓库）；`local_print_tool/发布流程.md` 为历史版本，仅作参考。

两个 PyInstaller `.spec` 文件仍在（`build_installer.py` 内部以 API 方式调用）：

- `HN打印工具.spec` — Release 打包（无控制台）
- `HN打印工具_debug.spec` — Debug 打包（带控制台，用于现场排查崩溃）

构建输出在 `local_print_tool/dist/` 与 `local_print_tool/build/`。

**用户数据与程序目录解耦**：所有运行时数据（`print_config.json` / `theme_settings.json` / 收支数据 / 日志 / PDF 缓存等）统一存 `%APPDATA%\HN打印工具\`（`paths.py`，旧版绿色版数据启动时自动迁移），覆盖安装 / 卸载重装不丢配置。注意 `installer/HN打印工具.iss` 的 `Excludes` 必须排除全部用户数据文件，否则会把开发机的服务器地址与打印机 token 打进安装包。

### 已完成订单自动清理

`PrintJob.sent=True`（打印成功回报后置位并持久化）标记"已完成"，是清理与云端放弃的唯一判据：

- **退出时**（`closeEvent`）：若所有标签页的 job 全部 `sent` → 自动清空已完成订单（不弹窗；已完成云端任务不 `abandon`，仅清理 PDF 缓存）；存在未完成 job → 弹窗确认后清空并放弃未打印的云端任务/预留订单。
- **启动时**（`__init__`）：兜底清除上次崩溃/强杀遗留的"全部 job 已 `sent`"标签页。
- 部分完成（有 `sent` 有未 `sent`）的标签页一律保留，仍走退出确认弹窗。

---

## 云打印系统（`mobile_apps/`）

微信小程序 / Android App 提交打印任务 → Flask 后端存储分发 → Windows 本地工具自动打印。

| 小程序 / APP · 打印界面 | 小程序 / APP · 我的 |
|---|---|
| ![小程序/APP 打印界面](docs/screenshots/mini-program-print.jpg) | ![小程序/APP 我的](docs/screenshots/mini-program-me.jpg) |

```
mobile_apps/
├── h_n_print/              # 微信小程序（原生框架，Component 模式 + 自定义 tabBar）
├── android_app/            # Android App（Capacitor WebView，纯 HTML/CSS/JS，无需微信）
└── printer-backend/        # Flask + Flask-SocketIO + SQLite + APScheduler 后端
```

### 父子订单模型

后端用两张表建模一次提交包含多个文件的场景：

- `orders` — 父订单容器，存聚合状态和附加服务参数（派送/加急/首页/地址）
- `order_files` — 子任务，每个文件一行，有独立的 `copies`、`page_range`、`duplex`、`status`

父订单状态通过 `aggregate_order_status()` 从子任务聚合：优先级 `failed > printing > queued > sent > canceled`，全部 `sent` 才算完成。本地工具的 `PrintJob` 数据类也对应子任务概念，`task_id` 字段存 `order_files.id`（0 = 本地任务）。

### 双通道任务分发

云端任务通过两条路径到达打印机：

1. **SocketIO 实时推送** — `push_print_task_to_client()` 原子标记子任务为 `printing` 后 `emit("print_task", ...)`
2. **HTTP 拉取** — `GET /api/pull_queued_orders`，`fetch_and_lock_task()` 用 `db_lock` + `BEGIN IMMEDIATE` 保证多打印机并发拉取不重复分配

两种路径都遵循"先锁后推"原则。

**接单唯一接管（v4.3/v5.22）**：多台设备同时连接服务器时，两条分发路径都只发给「启用接单」的设备（`printer_claim.json` 持久化唯一接管者，`get_active_printer_client()` 判定）。未启用接单的设备不接收订单；页数分析、预约单文件下发同样只走接单设备。后端 `devices.json` 记录每台设备的计算机名 / 所有者绑定 / 在线时间，供收支清算「授权」页展示。

### MD5 文件去重

后端 `uploads/md5_index.json` 索引所有上传文件。同 MD5 文件复用磁盘存储，不同用户/订单共享同一物理文件，索引兼容新旧两种格式。本地工具 `cloud_client.py` 也有独立的 PDF 缓存（`pdf_cache/`），按源文件 MD5 索引，避免重复转换 Office 文档。

### 页数分析流程

Word 文档上传后页数未知（后端返回 0）：

1. 后端通过 SocketIO 推 `analyze_page_count` → 本地工具下载 → COM 转 PDF 统计页数 → 回报后端
2. 后端更新 `files.page_count` + `files.page_count_verified`，写入 MD5 索引
3. 下次同 MD5 文件上传直接复用已验证页数

PDF 等后端可直接数页的类型：上传时即用 pypdf 数页返回；`/api/file_page` 轮询时若页数缺失会服务端补数，不依赖本地工具（本地工具离线也不显示「无法返回页数」警告，保持等待中）。

### 断线恢复（多层防护）

- 客户端 `disconnect` → 回滚该客户端名下所有 `printing` 子任务 → `queued`
- `check_printing_timeout`（60s 定时）：超过 3 分钟未反馈的推送任务标记 `failed`
- `recover_orphaned_printing_tasks`（2min 定时）：超过 5 分钟的孤儿 `printing` 任务回退 `queued`
- 启动时 `recover_stale_printing_tasks()`：进程崩溃后残留的 `printing` 全部重置

### 角色与许可系统

`compute_role(openid)` → `super_admin` / `admin` / `user` / `guest`：

- `admin` 创建限时许可密钥（8 位字母数字，1-10 分钟有效），`guest` 兑换后获得临时 `temp_until`
- 提交订单时消费临时授权（`temp_until` 清空，关联 `license_keys.order_id`）
- `admin` 类型的永久密钥仅超级管理员可创建

**密钥即授权记录，已使用后永不删除**：`license_keys` 增加 `status` 列（unused/used/revoked/finished/archived）；作废、结束只改状态，不再硬删；`users` 增加 `removed_at`/`removed_by` 记录移除。已使用密钥（哪怕已过期）是授权历史，展示在"历史授权用户"（`/api/authorized_users`）。订单接口附带 `license_info`（订单消费的临时密钥）。

### 无障碍打印与预约打印（自动打印 + 指定时间/倒计时）

跨端三阶段：小程序提交 → 后端调度 → 本地到点自触发。涉及 `auto_print`、`schedule_mode`、`scheduled_at`、`schedule_frozen` 四个跨端字段。

- **小程序**：`auto_print` 开关（仅管理员可见）+ 开始方式 `schedule_mode = now | at | countdown`。倒计时秒数由前端换算随提交携带。
- **后端**（`process_scheduled_orders()`，30s 定时）：
  1. **阶段①文件下发**：提交时无在线打印机 → 子任务 `scheduled`；出现在线客户端时推送文件（`scheduled_download=True`）→ `downloading` → 下载完成 `waiting`。
  2. **到点兜底**：`waiting` 且 `scheduled_ts` 已到、未冻结 → 发 `start_print`（幂等冗余）。客户端超时未就绪 → 置 `schedule_frozen`，恢复在线后 `schedule_freeze_resume` 续排。
- **本地工具**（`gui.py`）：`_scheduled_orders` 状态机（每个 `order_id` 一个 dict），由 1s 定时器 `_check_scheduled_timeouts` 驱动，按 `scheduled_ts` 自触发打印、到点文件未就绪则冻结等待。`_auto_print_retry` 队列：打印机忙时暂存订单，当前批次完成后自动补打（只打未完成项）。

### 定价模型（两端共享）

单面 0.3 元/页，双面 0.4 元/张（每张印两页，奇数页最后一张按单面 0.3 元计费）。附加服务（派送百分比、加急费、首页费）在两端的 config 中都有对应字段，价格以云端 `pricing.json` 为权威（首页费默认 0.10），本地工具定期校验同步。管理员提交的订单 `is_free=1`，不计费。

---

## 语音助手「小印」（附属项目）

本地打印工具配了一个语音入口：说一句「小印」或按热键（默认 `Ctrl+Alt+J`），屏幕底部弹出浮窗开始听，本机识别成文字后送进 DSH 的一个固定会话，回答贴回同一个窗里。它围着这套系统的产物转：只读台账 `ledger.db` 与打印机日志（**只读不写**），用来回答「这份文件是谁发的」「这个群该不该查」这类问题；没有那套数据，它就退化成外接 DSH 会话的语音开麦工具。

- 仓库：[huonanwholovecomputer/dsh-voice-copilot](https://github.com/huonanwholovecomputer/dsh-voice-copilot)
- 安装：复制 `cordis.patch.example.yml` 为 `cordis.patch.yml`（改 `dataDir` / `agentPreset` / `cwd` 三个值），再用 `dsh plugin --profile <profile> add <本目录>` 装成 bundle，重启桌面端浮窗自动起来
- 仓库不含唤醒词/识别模型（`models/`，约 2 GB）与本机路径配置（`.gitignore` 挡在外面），换机器要自己拷

---

## 开发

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

用微信开发者工具打开 `mobile_apps/h_n_print/`。API 地址在 `utils/config.js` 的 `BASE_URL`，本地开发时在同目录创建 `config.local.js`（已排除 git）覆盖默认值：

```js
const LOCAL_CONFIG = { BASE_URL: 'https://你的地址' }
module.exports = { LOCAL_CONFIG }
```

### Android App（Capacitor WebView，无需微信）

```bash
cd mobile_apps/android_app
npx cap sync android && npx cap open android
# 开发预览：直接用浏览器打开 index.html
```

后端地址默认见 `www/app.js` 的 `DEFAULT_BASE_URL`；本地调试用测试钩子 `window.__HN_TEST_BASE_URL__ = 'http://127.0.0.1:端口'`（S2-09 起不再支持 localStorage 覆盖）。一键构建：`.\build-apk.ps1`（debug 包）；`.\build-release-apk.ps1`（发布包，正式签名 + 混淆，见 `android_app/README.md` 的「发布」章节）。

---

## 部署（生产环境）

需自行准备 Linux 服务器（Ubuntu 22.04+），配置域名指向、SSL 证书和反向代理。

```bash
# 后端打包 + 上传 + 重启（替换 YOUR_SERVER 为你的服务器地址）
cd mobile_apps/printer-backend
tar czf - --exclude='orders.db' --exclude='users.db' \
    --exclude='uploads' --exclude='__pycache__' \
    --exclude='venv' --exclude='*.pyc' . \
  | ssh root@YOUR_SERVER \
    "cd /home/printer-backend && tar xzf - && systemctl restart printer-backend"

# 验证
ssh root@YOUR_SERVER "systemctl status printer-backend --no-pager"
ssh root@YOUR_SERVER "curl -s http://127.0.0.1:5000/api/ping"
ssh root@YOUR_SERVER "journalctl -u printer-backend --since '5 minutes ago' --no-pager | tail -50"
```

生产环境建议（参照实际运行配置）：

- 服务以 systemd 托管，gunicorn + eventlet 运行（venv 与仓库分离）
- Nginx 反向代理（HTTPS），`/api/upload` 30r/m、其余 `/api/` 60r/m 的 IP 限速
- 每天凌晨备份数据库（`backup.sh` + crontab）
- 服务器上必须保留、不能被覆盖的运行时文件：`config.py`（含微信密钥/管理员 openid）、`uploads/`、`orders.db`、`users.db`、`venv/`、`logs/` 等（tar 打包时排除或只单独上传变更文件）

---

## 关键配置文件

| 文件 | 说明 |
|------|------|
| `%APPDATA%\HN打印工具\print_config.json` | 本地工具配置（打印机、价格、任务列表），运行时自动生成（v4.5 起存用户数据目录，不随程序目录） |
| `%APPDATA%\HN打印工具\theme_settings.json` | 主题设置，运行时自动生成 |
| `mobile_apps/printer-backend/config.py` | 后端配置（需手动创建），含 `WECHAT_APPID`/`SECRET_KEY`/`ADMIN_OPENIDS` 等，不提交 git |
| `mobile_apps/printer-backend/pricing.json` | 定价配置，供小程序 `/api/pricing` 接口读取 |
| `mobile_apps/h_n_print/utils/config.js` | 小程序 API 地址 `BASE_URL` |
| `mobile_apps/h_n_print/utils/config.local.js` | 本地地址覆盖，不提交 git |
| `mobile_apps/android_app/android/app/release.keystore` | APP 发布签名 keystore，不提交 git（务必单独备份） |
| `mobile_apps/android_app/android/app/keystore.properties` | 发布签名密码/别名配置，不提交 git |

---

## 调试辅助

- `%APPDATA%\HN打印工具\logs\crash_traceback.txt` — 记录未捕获异常的完整 traceback，打包后崩溃时优先查看
- 日志输出到 `%APPDATA%\HN打印工具\logs\local_tool.log`；「日志管理」可拉取后端日志、收集所有在线设备日志
- `HN打印工具_debug.spec` — Debug 打包（带控制台，用于现场排查崩溃）

---

## 更多细节

- 云打印系统子系统架构详见 `mobile_apps/CLAUDE.md`
- 后端部署与配置指南详见 `mobile_apps/printer-backend/DEPLOY.md`
- README 里的界面图可用模拟数据重放（不连云端、不碰真实配置）：
  `python other/tools/readme_screenshots/gen_gui_shot.py`（本地工具）与
  `node other/tools/readme_screenshots/gen_web_shots.mjs`（收支清算 + 小程序/APP）
- 仓库内 `AGENTS.md` / `CLAUDE.md` 为 AI 助手（Codex / Claude Code）指导文档，包含真实服务器 IP 与 SSH 密钥路径等运维信息，**仅本地参考，不进入 git**（已加入 `.gitignore`）

## License

MIT
