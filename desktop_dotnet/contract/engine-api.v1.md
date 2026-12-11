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
| 信封 `v` | `1` | 协议信封版本。缺失或 `v != 1` ⇒ `BAD_REQUEST`（不崩、不退出）。 |
| `ping.result.apiVersion` | `1` | 引擎能力表版本。op 集合变化必须同时升 `v` 或 `apiVersion`，不做隐式降级。 |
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

**没有任何打印、渲染、驱动、GUI、写配置的 op。** 引擎不 import 打印驱动/GUI 库（验收脚本 AST 扫描强制）。

### 4.1 `ping`

`args` 忽略（保留字段）。`result`：

| 字段 | 类型 | 说明 |
|------|------|------|
| `engine` | string，恒 `"python"` | 引擎实现语言/身份 |
| `version` | string，恒 `"1"` | 引擎实现版本 |
| `apiVersion` | int，恒 `1` | 能力表版本 |
| `ops` | string[] | 固定 `["ping","plan.duplex","sheets.count","price.calc"]`，顺序稳定 |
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

## 5. 错误码

引擎侧只会产生 `BAD_REQUEST`；其余三个由**调用方（C# 客户端）**按故障位置判定并上报。

| code | 谁产生 | 场景 | 客户端行为 |
|------|--------|------|------------|
| `BAD_REQUEST` | 引擎 | 非法 JSON / 缺 `v` 或 `op` / `v != 1` / 未知 op / 参数类型或取值不合法 | 原样透出引擎的 `message`（含字段路径），进程继续可用 |
| `ENGINE_NOT_FOUND` | 客户端 | 可执行文件不存在 / 进程无法启动（含 cwd 不存在） | 不重试；报错并提示检查解释器与 cwd |
| `ENGINE_DIED` | 客户端 | 应答前进程退出，或 stdout 关闭 | 附带 stderr 尾部与退出码；下一次请求允许重新拉起 |
| `TIMEOUT` | 客户端 | 超过 `RequestTimeout` 仍未收到一帧 | **`Kill(entireProcessTree: true)`** 后报错，绝不让调用方挂死 |

`BAD_REQUEST` 的 `message` 必须指名道姓（如 `args.files[0].pages: expected an integer page number`），不接受只说 "invalid request"。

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
- 不支持批量请求（一行多请求）与通知/推送。
- 不支持引擎主动发起消息（stdout 只放响应帧）。
