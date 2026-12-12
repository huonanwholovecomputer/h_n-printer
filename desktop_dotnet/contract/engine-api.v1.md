# 引擎 API v1（stdio 行式 JSON-RPC）

> 本文件与 `engine-api.v1.json` 内容一致；`engine-api.v1.json` 是机器可读版本（op 清单 + 请求/响应 schema 摘要）。
> 实现：Python 侧 `local_print_tool/engine_cli.py`；C# 侧 `src/Hn.Engine.Client/`。
> 验收：`python other/tests/verify_engine_cli.py`、`dotnet test --filter "FullyQualifiedName~Engine"`。

## 1. 传输与编码

- 引擎是**子进程**：调用方向它的 stdin 写一行，从它的 stdout 读一行。UTF-8，一行一个 JSON 对象，`\n` 结尾。
- **stdout 只许出协议帧**。任何日志、警告、Python 堆栈一律走 stderr —— 混进来的非协议行会让调用方把它们当成响应。
- stderr 是自由文本，调用方只在错误信息里附带它的**尾部**（便于排查），不参与协议解析。
- 空行（仅空白字符）不产生响应帧，调用方不必也不该为它计数。
- 两种启动方式都受支持（仓库根为 cwd）：
  - `python -m local_print_tool.engine_cli`
  - `python local_print_tool/engine_cli.py`

## 2. 版本

| 字段 | 值 | 说明 |
|------|----|------|
| 信封 `v` | `1` | 协议信封版本，**恒为 1**。缺失或 `v != 1` ⇒ `BAD_REQUEST`（不崩、不退出）。v1 内追加 op 不改信封。 |
| `ping.result.apiVersion` | `4` | 引擎能力表版本。2026-12-12 依次在 v1 内**追加** `pdf.inspect`（→2）、`stack.inspect`（→3）、`queue.inspect`（→4），既有 op 字段一个未改。 |
| `ping.result.version` | `"1"` | 引擎实现版本（字符串）。 |

## 3. 信封

请求（一行）：

```json
{"v":1,"id":"<uuid>","op":"plan.duplex","args":{...}}
```

成功响应（一行）：

```json
{"v":1,"id":"<uuid>","ok":true,"result":{...}}
```

失败响应（一行）：

```json
{"v":1,"id":"<uuid>","ok":false,"error":{"code":"BAD_REQUEST","message":"args.files[0].pages: expected an integer page number"}}
```

规则：

- `id` 原样回显。坏行（非法 JSON / 取不到 `id`）时 `id` 为 `null`。
- 一条坏请求**不会**终止引擎：同一进程可继续处理后续请求。
- `args` 缺省等价于 `{}`；`args` 不是对象 ⇒ `BAD_REQUEST`。
- **v1 不开放任何打印 op**：op 白名单是封闭的，见 §4。新增 op 必须升版本，`printOps` 恒为 `[]`。

## 4. op 表（全部只读）

| op | 用途 | 副作用 |
|----|------|--------|
| `ping` | 握手：引擎身份、能力、pid | 无 |
| `plan.duplex` | 手动双面两趟页序规划（`manual_duplex.plan_passes`） | 无 |
| `sheets.count` | 张数/计费单元（`count_sheets` + `charge_units`） | 无 |
| `price.calc` | 金额与计算式（`printer_config.calc_cost`） | 无 |
| `pdf.inspect` | 只读检视 PDF：页数 + 横向页号（PyMuPDF 惰性导入） | 无（只读打开，不写/不改名/不移动） |
| `stack.inspect` | 只读查看攒批纸叠账本：还欠第 2 趟的那一叠（`duplex_stack` 清单） | 无（只读清单；默认路径**不建目录**） |
| `queue.inspect` | 只读本机打印队列（`print_config.json` 的 `print_queue` 快照） | 无（只读配置；不构造 PrinterConfig） |

**没有任何打印、渲染、驱动、GUI、写配置的 op。** 引擎不 import 打印驱动/GUI 库（验收脚本 AST 扫描强制）。

### 4.1 `ping`

`args` 忽略（保留字段）。`result`：

| 字段 | 类型 | 说明 |
|------|------|------|
| `engine` | string，恒 `"python"` | 引擎实现语言/身份 |
| `version` | string，恒 `"1"` | 引擎实现版本 |
| `apiVersion` | int，恒 `4` | 能力表版本 |
| `ops` | string[] | 固定 `["ping","plan.duplex","sheets.count","price.calc","pdf.inspect","stack.inspect","queue.inspect"]`，顺序稳定 |
| `pid` | int | 引擎自身进程号（> 0） |

### 4.2 `plan.duplex`

`args` 字段：

| 字段 | 类型 | 默认 | 说明 |
|------|------|------|------|
| `files` | FileSpec[] | `[]` | 批内文件；与 `fromPages` 二选一 |
| `fromPages` | FromPagesSpec | — | 封面拆单入口：一份文件先按「部分页单面」切成 FilePlan[] |
| `copies` | int（1..1000） | `1` | 整批重复份数 |
| `first` | `"odd"` \| `"even"` | `"odd"` | 第 1 趟打哪一面 |
| `reverseSecond` | bool | `true` | 第 2 趟是否逆序（整叠原样放回 = 逆序） |
| `secondRotate180` | bool | `true` | 纸路径是否把第 2 趟内容整体转 180°（文件没自带 `secondRotate` 时用它当默认） |

`FileSpec`：

| 字段 | 类型 | 默认 | 说明 |
|------|------|------|------|
| `label` | string | `""` | 文件标签（日志/翻纸窗显示） |
| `pages` | int[] | 必填 | **已应用页码范围**后的 1-based 页码（可空数组，引擎会回一条 `notes` 警告） |
| `duplex` | bool | `true` | 这份文件是否双面（单面文件每页独占一张纸） |
| `secondRotate` | bool \| null | `null` | 这份文件第 2 面是否转 180°；`null` = 跟 `secondRotate180` 走（同批可混排长/短边） |

`FromPagesSpec`（封面拆单）：

| 字段 | 类型 | 默认 | 说明 |
|------|------|------|------|
| `label` | string | `""` | 文件标签 |
| `pages` | int[] | 必填 | 已应用页码范围后的 1-based 页码 |
| `duplex` | bool | `true` | 整份文件是否双面 |
| `simplexPages` | int[] | `[]` | 其中要单面打印的页（范围外自然忽略） |
| `secondRotate` | bool \| null | `null` | 同上 |

约束：非空 `files` 与 `fromPages` **不得同时出现**（有歧义）⇒ `BAD_REQUEST`，message 指到 `args.files`。

`result`（camelCase，与 parity 夹具逐字段一致；空白面一律 `null`）：

| 字段 | 类型 | 说明 |
|------|------|------|
| `sheets` | Sheet[] | 每张纸 `{label,a,b,rot}`；`a`/`b` 为 1-based 页码或 `null`（空白面） |
| `firstPass` | PassSlot[] | 第 1 趟槽位 `{label,page,sheet,rot}`，`sheet` 为 0-based 纸索引 |
| `secondPass` | PassSlot[] | 第 2 趟槽位（已按 `reverseSecond` 排好序） |
| `sheetCount` | int | 纸张数 |
| `blankSlotsFirst` | int | 第 1 趟空白占位槽数 |
| `blankSlotsSecond` | int | 第 2 趟空白占位槽数 |
| `copies` | int | 实际生效份数 |
| `first` | `"odd"` \| `"even"` | 实际生效约定 |
| `reverseSecond` | bool | 实际生效值 |
| `notes` | string[] | 人类可读警告（无页面可打 / 整批单面等） |
| `filePlans` | FilePlanJson[] | **仅 `fromPages` 调用返回**：`{label,pages,duplex,secondRotate}`，即拆单后的计划 |

### 4.3 `sheets.count`

`args`：

| 字段 | 类型 | 默认 | 说明 |
|------|------|------|------|
| `pages` | int[] | 必填 | 本次要打的页（1-based，文档顺序） |
| `simplexPages` | int[] | `[]` | 其中单面打印的页 |

`result`：`{sheetCount, duplexSheets, singleSheets}`（三者皆 int；`sheetCount == duplexSheets + singleSheets`）。

### 4.4 `price.calc`

`args`：

| 字段 | 类型 | 默认 | 说明 |
|------|------|------|------|
| `pageCount` | int（≥ 0） | 必填 | 文件总页数 |
| `copies` | int（1..1000） | `1` | 份数 |
| `duplex` | `"on"` \| `"off"` | `"on"` | 双面计价开关 |
| `simplexPrice` | number | `0.2` | 单面每张纸单价 |
| `duplexPrice` | number | `0.3` | 双面每张纸单价 |
| `pageRange` | string | `""` | 页码范围（`"1-5,8"`；空 = 全部） |
| `simplexPages` | int[] \| string | `[]` | 封面单面页；数组或范围串都收，数组会归一成 `"1,3-5"` 形式的串 |

`result`：`{cost, formula}`；`cost` 为 number，**round 到 6 位小数**；`formula` 为引擎给出的人类可读计算式（如 `"6张×0.30"`）。

### 4.5 `pdf.inspect`

只读检视一批 PDF：页数 + 横向页（`page.rect.width > page.rect.height`，1-based）。**每条 path 独立成败**：某个文件出错只写进该 item 的 `error`，整条请求仍 `ok:true`、其余文件照常返回。

`args`：

| 字段 | 类型 | 默认 | 说明 |
|------|------|------|------|
| `paths` | string[] | 必填 | 绝对路径，≤ 200 条；相对路径逐条回 `BAD_PATH`（不是整条 BAD_REQUEST） |
| `maxBytes` | int ≥ 1 | 209715200（200 MB） | 超过 ⇒ 该条 `TOO_LARGE` |
| `maxPages` | int ≥ 1 | 2000 | 超过 ⇒ 该条 `TOO_MANY_PAGES`；横向页最多也只扫到这么多页 |
| `timeoutSeconds` | number | 2 | 单份墙钟预算，上限 60；**存在性/大小 stat 与页循环都在同一预算内**（坏 UNC 的 `os.path.exists()` 实测可阻塞 4~25s，已在可放弃线程里跑；超预算 ⇒ 该条 `TIMEOUT`，不再把整条请求拖成客户端 TIMEOUT）。页循环超时 ⇒ 该条 `TIMEOUT`（已拿到的 `pages`/`landscapePages` 照填）。生产口径下限 0.2s；引擎为可测性接受更小的显式值（验收脚本用 0.001 触发超时） |

`args.paths` 不是数组、超过 200 条、或元素不是 string ⇒ **整条请求** `BAD_REQUEST`（与其它 op 一致）。

`result`：`{"items": [PdfInspectItem, ...]}`，顺序与 `paths` 一致：

| 字段 | 类型 | 说明 |
|------|------|------|
| `path` | string | 原样回显入参 |
| `pages` | int \| null | 页数；打不开 / 没读到 / 超时早于 open 时为 `null` |
| `landscapePages` | int[] | 横向页的 1-based 页号，升序；出错时给已扫到的前缀（通常 `[]`） |
| `encrypted` | bool | 检测到加密 / 需要口令时为 `true` |
| `elapsedMs` | int | 该条墙钟耗时（毫秒，非负） |
| `error` | object \| null | `null` 表示成功；否则 `{code, message}`，code 见下表 |

item 级错误码（**不占用** §5 的信封错误码）：

| code | 场景 |
|------|------|
| `NOT_PDF` | 扩展名不是 `.pdf`（大小写不敏感）；不跟随 `.lnk` |
| `DIRECTORY` | 路径是目录 |
| `NOT_FOUND` | 文件不存在 |
| `BAD_PATH` | 非绝对路径 / 空路径 / 无法 stat |
| `TOO_LARGE` | 超过 `maxBytes`（默认 200 MB） |
| `TOO_MANY_PAGES` | 页数超过 `maxPages`（默认 2000） |
| `ENCRYPTED` | PDF 加密 / 需要口令 |
| `TIMEOUT` | 单份超过 `timeoutSeconds` 预算 |
| `CORRUPT` | 不是合法 PDF / 打不开 |
| `ERROR` | 其它扫描期异常（含 PyMuPDF 不可用） |

只读保证：`pymupdf.open(path)` 只读打开，**绝不写、不重命名、不移动、不跟随 `.lnk`**；PyMuPDF **仅在本 op 内惰性导入**（`ping` / `plan.duplex` / `sheets.count` / `price.calc` 都不加载 fitz）。

### 4.6 `stack.inspect`

只读查看「攒批模式」当前还欠第 2 趟的那一叠纸（`duplex_stack` 的批次清单）。**不打印、不落盘、不改任何状态**；只读清单文件，不创建目录。数据口径全部来自 `duplex_stack.StackEntry / DuplexStack` 的只读属性，引擎不另算一套。

`args`：

| 字段 | 类型 | 默认 | 说明 |
|------|------|------|------|
| `storeRoot` | string \| 省略 | `%APPDATA%/HN打印工具/duplex_stack` | 批次根目录；给了必须是**绝对路径**，否则 `BAD_REQUEST`。默认路径刻意不用 `paths.duplex_stack_dir()`（那个函数会 `makedirs`），保证本 op 零副作用 |

`result`：

| 字段 | 类型 | 说明 |
|------|------|------|
| `storeRoot` | string | 实际读取的绝对根目录（原样回显） |
| `hasBatch` | bool | 是否找到「有清单 + 有单」的批次；`false` 时其余计数字段为 0、`entries` 为 `[]` |
| `batchId` | string | 批次号（清单里的 `batch_id`，缺省回落目录名） |
| `capacity` / `warnAfterSec` | int | 出纸槽容量阈值 / 变红预警秒数（只预警，不自动跳过） |
| `first` | `"odd"` \| `"even"` | 整叠第 1 趟约定 |
| `rotate` | bool \| null | 整叠第 2 趟 180° 补偿；`null` = 旧清单没记 |
| `tainted` / `taintReason` | bool / string | 清单自洽校验失败（页序存疑，必须人工核对） |
| `pass2Inflight` | bool | 清单里留着「第 2 趟开打过、没走到结束」的崩溃痕迹（重启续打必须提示，绝不能整叠重打） |
| `entryCount` | int | 单数 |
| `totalSheets` | int | 当前在叠张数（容量判断用它） |
| `presentSheetCount` | int | 第 2 趟**要送**的纸数（进纸盒里应该有的张数，落机对账基准） |
| `originalSheetCount` / `takenSheetCount` | int | 第 1 趟原始张数 / 已被取走的张数 |
| `remaining` | int | 容量剩余 |
| `entries` | StackEntry[] | 每单：`seq/title/orderNumber/state/pageCount/sheetCount/presentSheets/originalSheets/takenPlans/rotate/createdAt/filePlans` |

`filePlans[]`：`label/pages/duplex/secondRotate/taken/secondBlank/secondPages`。`taken` = 该份纸已被操作员取走（第 2 趟不再送）；`secondBlank` = 该份第 2 趟全为空白占位（可整份取走）；`secondPages` 是第 2 趟槽位序列，`null` = 空白占位。

只读保证：只调 `duplex_stack.find_pending_batch` / `load_manifest`；`duplex_stack` 仅在本 op 内惰性导入（`ping` / `plan.duplex` / `sheets.count` / `price.calc` 都不加载它）。清单损坏 / 缺目录 ⇒ `hasBatch:false`，不抛错、不清理。

### 4.7 `queue.inspect`

只读查看「本机打印队列」——`print_config.json` 里 `print_queue` 的**落盘快照**（GUI「🖨 打印列表」同源）：打印机忙时排进去的批次；`resume=true` 表示重启后从磁盘捡回、必须等操作员点「▶ 继续队列」才开打。**不构造 PrinterConfig、不落盘、不改任何状态**。

`args`：

| 字段 | 类型 | 默认 | 说明 |
|------|------|------|------|
| `configPath` | string \| 省略 | `%APPDATA%/HN打印工具/print_config.json` | 给了必须是绝对路径，否则 `BAD_REQUEST` |

`result`：

| 字段 | 类型 | 说明 |
|------|------|------|
| `configPath` | string | 实际读取的绝对路径 |
| `exists` | bool | 文件是否存在；`false` ⇒ 其余为空/0 |
| `readable` | bool | 是否成功解析成 JSON 对象 |
| `error` | string \| null | 读/解析失败的人话（不抛错） |
| `stackMode` | bool | 配置里的 `duplex_stack_mode`（只读） |
| `hasQueue` / `count` | bool / int | 队列是否非空 / 批次数 |
| `truncated` | bool | 超过 200 批时截断（防御上限，只读不改文件） |
| `items` | QueueItem[] | 按 `id`、`created` 升序 |

`QueueItem`：`id / tab / created / resume / jobCount / pageCount / jobs[]`；`jobs[]` 只留显示字段：`label（display_name 或文件名）/ pageCount / pageRange / copies / duplex(on|off)`。

只读保证：`json.load` 打开配置，**绝不写回**；不 import `printer_config`（避免构造配置对象带来的迁移/落盘副作用）。

## 5. 错误码

引擎侧只会产生 `BAD_REQUEST`；其余三个由**调用方（C# 客户端）**按故障位置判定并上报。

| code | 谁产生 | 场景 | 客户端行为 |
|------|--------|------|------------|
| `BAD_REQUEST` | 引擎 | 非法 JSON / 缺 `v` 或 `op` / `v != 1` / 未知 op / 参数类型或取值不合法 | 原样透出引擎的 `message`（含字段路径），进程继续可用 |
| `ENGINE_NOT_FOUND` | 客户端 | 可执行文件不存在 / 进程无法启动（含 cwd 不存在）/ **仓库根探测失败**（cwd 里没有 `local_print_tool/engine_cli.py`，Python 报 `ModuleNotFoundError`；调用方也可先用 `EngineClientOptions.UnavailableReason` 直接短路，不 spawn） | 不重试；报错并提示检查解释器、cwd 与 `HN_REPO_ROOT` |
| `ENGINE_DIED` | 客户端 | 应答前进程退出，或 stdout 关闭 | 附带 stderr 尾部与退出码；下一次请求允许重新拉起 |
| `TIMEOUT` | 客户端 | 超过 `RequestTimeout` 仍未收到一帧 | **`Kill(entireProcessTree: true)`** 后报错，绝不让调用方挂死 |

`BAD_REQUEST` 的 `message` 必须指名道姓（如 `args.files[0].pages: expected an integer page number`），不接受只说 "invalid request"。

> 上表是**信封级**错误码；`pdf.inspect` 的逐文件 `code`（NOT_PDF / DIRECTORY / ... / CORRUPT）是 **item 级**，见 §4.5，不会让整条请求变成 `ok:false`。

## 6. 超时与退出语义

- **一次一个请求**：客户端用锁串行化（一条 stdin 行 → 一帧 stdout 行），v1 不支持多路复用。
- `RequestTimeout` 默认 10s（客户端可配）。超时 ⇒ 杀整棵进程树 ⇒ `TIMEOUT`。被杀掉的引擎不能继续用，后续请求会重新拉起。
- 调用方关 stdin（EOF）⇒ 引擎处理完已读到的完整行后**干净退出 0**。
- 客户端 `Dispose` **必须**杀整棵进程树 —— 不留孤儿 python。
- 引擎自身不设内部超时；所有 op 都是纯内存计算（毫秒级）。
- 进程崩溃后不自动重放请求（v1 无幂等键），由调用方决定是否重试。

## 7. 安全与边界

- 全部 op 只读：不碰打印机/驱动/GUI，不写配置文件，不联网。
- 校验上限：单次 `pages` 数组 ≤ 20000；页码 ∈ [1, 1_000_000]；`copies` ∈ [1, 1000]。
- 引擎**不做**文件 I/O：`pages` 是页码，不是路径。

## 8. v1 明确不做的事

- **不开放任何打印 op**（打印、预览、枚举打印机、查询队列、发 spooler 一律没有）。
- 除只读 `pdf.inspect` 外，v1 内不追加任何 op；它不打印、不写文件、不改配置。
- 不支持批量请求（一行多请求）与通知/推送。
- 不支持引擎主动发起消息（stdout 只放响应帧）。
