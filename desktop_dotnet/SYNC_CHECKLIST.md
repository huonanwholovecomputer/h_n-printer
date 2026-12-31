# C# 5.0 同步销项表（Python master → C# 分支）

- **基线**：`b402ba6`（4.9.0，C# 分支 `refactor/csharp-desktop` 的分叉点）
- **本轮核对范围**：`b402ba6..master`，共 **39 个提交**，截止 `c33dfdc`（4.9.3 之后拆单常驻窗/30 张阈值，2026-12-31）
- **最近一次更新**：2026-12-31
- **状态口径**（三选一）：
  - **已移植**：C# 已有对应实现/资产，或有明确等价实现与 C# 测试；
  - **纯 Python 不需要**：只服务 Python 实现/结构/发布元数据，C# 有自有结构，不搬；
  - **待移植**：C# 尚缺的行为，需要另开任务补。
- **维护规则**：Python 每发一版，执行 `git log --oneline <上次核对点>..master` 更新本表；「待移植」清空且 Python 停维护后，再统一收口只读对照基线。

## 汇总

| 状态 | 数量 |
|------|------|
| 已移植 | 15 |
| 纯 Python 不需要 | 24 |
| 待移植 | 0 |
| **合计** | **39** |

**本轮已完成的同步/核对**（2026-12-31）：

- `mobile_apps/h_n_print/`、`mobile_apps/android_app/` 已从 `master`（`f6de7a4`）单向同步到 C# worktree：34 个文件、+6581/−1336，同步后两目录与 master 完全一致（含 4.9.2 视觉统一、4.9.3 小型打印主机控制台页面、`station-console.*` 新增页面、APK 更新清单）。
- 结算页：`desktop_dotnet/src/Hn.Desktop/Static/finance/settlement.html` 与 `master:local_print_tool/finance/settlement.html` 哈希一致（`400a44d254fecbee1a8b5a2d7e60a094ce14d570`），即 4.9.3 最终版（含 v7.43/v7.44、多纸库、评分、转账链、结算页升级）。
- 后端路由：C# `M4RouteSnapshotTests` 逐条对照 Python 4.9.3 的 `backend_route_snapshot.json`（135 条登记项 / 130 个唯一路径），全绿。
- C# 门禁：`desktop_dotnet/tools/parity.ps1` 8 步全绿（桌面/后端构建 0 警告 + 全量 xUnit + 架构守卫 + 自检宿主 + Python parity 夹具 + engine CLI 契约）。
- 2026-12-31 追加核对：master `c33dfdc`（空白拆单 ≥30 张阈值、拆单常驻窗、大作业逐块确认）的业务语义已由 C# `72a660d` 覆盖（`ThresholdBlanks = 30`、`SplitPrintDialog`、逐块确认与对应测试），**无需再移植**；该提交无移动端源码变化，移动端两目录不需要再次单向同步。同批把 C# `env.ps1`/`parity.ps1` 显式固定到 Python 3.12，消除门禁解释器随 PATH 漂移的问题。

## 逐条销项

| # | 提交 | 日期 | 内容 | 状态 | 证据 / 说明 |
|---|------|------|------|------|-------------|
| 1 | `85aeb6f` | 12-16 | 归档 WPS/RTF/ET、暂停接单计划、结算统计、托盘等改动 | 已移植 | C# 4fe7c9c（WPS/RTF/ET 转换、暂停接单 `OrderSchedule`/`CloudOrderScheduleStore`、托盘）+ 72a660d（桌面交互）；结算页哈希一致；移动端已同步 |
| 2 | `8a1e951` | 12-16 | Markdown 引擎、真页数与按引擎隔离预览（P1/P2） | 已移植 | C# `Hn.Documents`：`MarkdownEngineCatalog`、`MarkdownToPdfConverter`、`PandocMarkdownConverter`、`HeadlessBrowserConverter`、`KaTeXAssets`；后端 ce20ba5 对齐 4.9.3 |
| 3 | `7035d72` | 12-16 | 小程序/Android Markdown 引擎选择与预览（P3/P4） | 已移植 | 移动端两目录已同步（与 master 一致）；C# 后端已对齐 |
| 4 | `86f498b` | 12-18 | 云端任务自动打印的 COM 来源判定 | 已移植 | C# `Hn.Cloud/CloudTaskSourcePolicy.cs` 注释明确「对齐 86f498b」：仅管理员上传任务允许 Word/WPS COM |
| 5 | `f81e6f9` | 12-18 | 结算页 v7.43 删除本月、v7.44 覆盖率筛选 | 已移植 | 结算页静态文件与 master 4.9.3 哈希一致 |
| 6 | `4432ddc` | 12-18 | 4.9.1 版本号、安装包哈希、Android 1.1.79 清单 | 纯 Python 不需要 | Python 发布元数据不搬（C# 版本独立为 5.0.0）；Android 更新清单已随移动端目录同步 |
| 7 | `fb8775e` | 12-21 | 页数未确认时禁止复制价格与计费明细 | 已移植 | C# `Hn.Core/Pricing/PriceCopyGuard.cs` + 桌面 UI 测试 |
| 8 | `3c0aafe` | 12-22 | PPT 演示文稿支持（PowerPoint/WPS 原生导出 + 讲义版式） | 已移植 | C# `Hn.Documents/Presentation/PptPrinter`、`PptExportPipeline`、`PptPrinterBackend`；72a660d 桌面 PPT 讲义面板；移动端已同步；后端 ce20ba5 |
| 9 | `201f5f1` | 12-22 | 源码加载器与拆分前路由/导出快照基线（测试） | 纯 Python 不需要 | Python 测试基础设施；C# 使用自己的路由快照与 xUnit |
| 10 | `796396b` | 12-22 | B1 拆 fonts/logs blueprints | 纯 Python 不需要 | Python 后端结构重构；C# `Hn.Backend` 自有分层，路由快照 135 条已对齐 |
| 11 | `ef1a835` | 12-22 | B2 抽 core security/auth/db | 纯 Python 不需要 | 同上（纯结构重构） |
| 12 | `8f22855` | 12-22 | B3 抽 pricing/page analysis/files services | 纯 Python 不需要 | 同上 |
| 13 | `de1dd3d` | 12-22 | B4 抽 auth/admin/finance blueprints | 纯 Python 不需要 | 同上 |
| 14 | `c61c9a0` | 12-22 | B5 抽 devices service、printer/files blueprints | 纯 Python 不需要 | 同上 |
| 15 | `2d0e26f` | 12-22 | B6 抽 orders/dispatch services、orders blueprint | 纯 Python 不需要 | 同上 |
| 16 | `52a38b3` | 12-22 | B7 抽 realtime/scheduler_jobs、清理 | 纯 Python 不需要 | 同上 |
| 17 | `d8623f9` | 12-22 | B7 收尾：抽 core/state.py、helper 归位 | 纯 Python 不需要 | 同上 |
| 18 | `63e1a07` | 12-22 | G1 抽 UI helpers/widgets | 纯 Python 不需要 | Python GUI 拆包；C# WPF/ViewModel 自有结构 |
| 19 | `d326a29` | 12-22 | G2 抽 settings dialogs/pages/window | 纯 Python 不需要 | 同上 |
| 20 | `259c332` | 12-22 | G3 抽 cloud/external print/misc dialogs | 纯 Python 不需要 | 同上 |
| 21 | `45df0d5` | 12-22 | G4 抽 manual duplex/stack queue/remedy dialogs/workers | 纯 Python 不需要 | 同上；对应语义 C# 已在 `Hn.Core`/`Hn.Printing`/`Hn.Desktop.ViewModels` 实现 |
| 22 | `d7d7915` | 12-22 | `_GUI` 代理收敛、清理死代码 | 纯 Python 不需要 | 同上 |
| 23 | `40e2455` | 12-22 | G5 抽 PrintWorker、mixin MRO 守卫 | 纯 Python 不需要 | 同上；C# `Hn.Desktop.ViewModels/PrintWorker.cs` 为独立实现 |
| 24 | `f4c0b63` | 12-23 | G6 抽 OpsMixin（托盘/更新/外部打印/agent/owner） | 纯 Python 不需要 | 同上 |
| 25 | `dee825b` | 12-23 | G7 抽 FontMixin | 纯 Python 不需要 | 同上 |
| 26 | `a62dfee` | 12-23 | G8 抽 Tabs/TableView/TableOrder mixins | 纯 Python 不需要 | 同上 |
| 27 | `e29d6a3` | 12-23 | G9 抽 CloudSync/AutoPrint mixins | 纯 Python 不需要 | 同上 |
| 28 | `b9d0703` | 12-23 | G10 抽 ManualDuplex/DuplexStack/StackFlush mixins | 纯 Python 不需要 | 同上 |
| 29 | `1f285b3` | 12-23 | G11 完成 MainWindow 拆分 | 纯 Python 不需要 | 同上 |
| 30 | `3709647` | 12-23 | G11 后续：engine-reconvert helper 迁移 | 纯 Python 不需要 | 同上 |
| 31 | `7cc0290` | 12-23 | 补齐 verify_guard_quality 对拆包后源码树的扫描 | 纯 Python 不需要 | Python 测试守卫适配，不搬 |
| 32 | `0bd7d51` | 12-27 | 站点真机打印、下单工作台、全站订单台账、结算页升级 | 已移植 | C# 595cf31（Hn.Station/CLI/Console 真机打印与账本）+ 72a660d（下单工作台、拆单弹窗）+ ce20ba5（站控 5 接口、全站订单检索）；结算页哈希一致；移动端已同步 |
| 33 | `5b24a18` | 12-28 | 结算页多纸库与评分升级、下单工作台计费复制与单选圆点 | 已移植 | 结算页静态文件哈希一致；72a660d 桌面下单工作台交互对齐 |
| 34 | `a4622a0` | 12-28 | 4.9.1 审查阻断项修复、恢复发布门 | 已移植 | C# 4fe7c9c（安全加固/依赖锁）、72a660d（跨旧版 Python 单实例 `LegacyPythonSingleInstance`、更新回滚 `UpdateStager`/`UpdateService`）、ce20ba5（后端 pricing/files 修复） |
| 35 | `1402b7d` | 12-28 | 处理 Python 版剩余审查项（Y5-Y16、G1-G6） | 已移植 | 语义层已由 C# 自有实现覆盖：`ComOfficeEngine`（COM 安全/超时/进程隔离）、`LibreOfficeConverter`、`PandocMarkdownConverter`、`ExternalPrintStore`（按路径共享 Mutex）、`PdfConversionCacheIndex`、`DuplexRemedyLedger`、`ManualDuplexPlanner.SecondRotate`；Python 专属实现（QThread 字体窗、Excel 属性恢复等）不适用。**若后续发现具体语义差异，另开「待移植」条目** |
| 36 | `a95c35e` | 12-29 | 4.9.2 完整转账链、全端视觉统一、发布准备 | 已移植 | 结算页静态文件哈希一致（转账链在结算页内）；移动端已同步；72a660d 桌面中性哑光色板/图标；ce20ba5 后端 admin/files 变更 |
| 37 | `36662af` | 12-30 | 小型打印主机双端同级控制台、浅深主题统一、移动端体验优化 | 已移植 | C# 595cf31（Hn.Station.Console 控制台、状态/补救/起打列）+ 72a660d（主题）+ ce20ba5（站控接口）；结算页哈希一致；移动端已同步 |
| 38 | `f6de7a4` | 12-30 | 4.9.3 版本号、最终安装包、打印链路修复（N-up/颜色/非对照透传） | 已移植 | C# 4fe7c9c + 72a660d：N-up（`NupLayout`、`NupColorCollateCoordinatorTests`）、彩打/逐面颜色（`ColorModeRenderingTests`、`M2DuplexColorPropagationTests`）、非对照（`CollateTests`、`PrintSequencePlanner`）；Python 旧接口调用 bug 不适用于 C# 自有管线；后端路由快照已对齐 |
| 39 | `c33dfdc` | 12-31 | 空白拆单 ≥30 张绝对阈值、拆单/进度/取纸常驻窗、大作业逐块确认；验收 runner 固定子进程解释器 | 已移植 | C# `72a660d` 已于 12-31 桌面大改包含等价实现与测试：`ThresholdBlanks = 30`、`SplitPrintDialog`（常驻拆单窗）、大作业「下一块」确认；三项 Python 专项验收（空白拆单/拆单常驻窗/大作业分块）全绿。runner 解释器固定属 Python 测试基础设施，C# 侧对应为 `env.ps1`/`parity.ps1` 固定 3.12；本提交无移动端源码变化，不需要再次同步 |

## 备注

1. 第 10–17 条（B1–B7）与第 18–30 条（G1–G11）是 Python 侧结构重构，**没有需要搬到 C# 的行为**；C# 的行为对齐以 C# 自己的 xUnit 与 Python parity 夹具为准。
2. 第 34、35、38 条中列出的 C# 覆盖项，依据是 C# 侧提交说明、源码注释与测试名；若后续 Python 再修这些路径的具体 bug，仍需按「已移植/待移植」逐条更新本表，不能因为本表标了「已移植」就跳过。
3. 过渡期红线：`local_print_tool/`、`mobile_apps/printer-backend/` 在 C# 分支只读；移动端 `h_n_print`/`android_app` 以 Python master 为准单向同步；C# 产品运行时不依赖 Python。
