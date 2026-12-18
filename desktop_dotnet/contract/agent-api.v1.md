# 本机 agent API v1（C# 操作端消费侧契约）

> Python 侧实现：`local_print_tool/agent_api.py` + `agent_ops.py`；C# 侧：`src/Hn.Agent.Client/`。
> 本文件只描述**C# 操作端实际消费的那部分**，不是 Python 侧完整 op 表（完整表见
> `docs/智能助手控制接口.md` 与 `agent_ops._OPS`）。
> 验收：`dotnet test --filter "FullyQualifiedName~Agent"`、
> `python other/tests/verify_agent_ops_fixture.py`、独立自检宿主 `Hn.SelfTestHost`、`--agent-probe`。

## 1. 定位（先说红线）

C# 操作端是**客户端**：界面与交互在 C#，出纸/页序/双面/台账/云端全部仍由 Python 主程序完成。
因此本契约的硬规矩是：

1. **不新增、不修改 Python 的任何 op**，只消费现有 op 与现有参数名。
2. **不重试**。这里每一次写调用都可能真的改顾客的订单/出纸，自动重试 = 重复打印。
3. **不做后台自动操作**：写动作只能由操作员点击触发（单写者；Python 主界面与自己同时改同一
   标签页会互相覆盖，这一期不解决，只避免自动操作放大冲突）。
4. **打印默认关闭**：`tabs.print` 只有显式打开安全闸门（进程环境变量
   `HN_AGENT_ALLOW_PRINT=1`）才会发出；否则客户端本地抛 `print_disabled`，**请求都不发**。

## 2. 传输

- `POST http://127.0.0.1:<port>/api`，`Content-Type: application/json`，头 `X-Agent-Token: <token>`。
- 请求体：`{"op":"tabs.list","params":{...}}`；成功：`{"ok":true,"result":{...}}`；
  失败：`{"ok":false,"error":{"code":"...","message":"..."}}`（HTTP 状态按 §6）。
- 请求体上限 1 MiB；服务端单次调用预算 60s（主程序被模态框挡住时可能真的等满）。
- 客户端对回环地址**显式禁用系统代理**：`HTTP(S)_PROXY` 存在时默认代理会把 127.0.0.1
  也绕进代理，表现为连不上。
- 服务端只认回环对端 + Host 头（防 DNS rebinding），浏览器跨站请求打不进来。

## 3. 状态文件

路径：`%APPDATA%\HN打印工具\agent_api.json`（主程序每次启动重写）。

| 字段 | 用途 |
|------|------|
| `enabled` | 控制接口开关；`false` ⇒ 视为未运行 |
| `host` / `port` | 实际监听地址（端口优先固定，占用则退到系统分配口） |
| `token` | 64 位 hex；每次调用带上 |
| `pid` / `app_version` / `started_at` / `updated_at` | 显示与排障用 |

客户端规则：

- **每次调用都重读**该文件（主程序重启后端口/令牌会变）。
- 缺文件 / 目录不存在 / 读失败 ⇒ `not_running`（人话：主程序未运行或控制接口未启用）。
- JSON 坏了 / 内容为空 ⇒ `bad_state`。
- `enabled=false` 或 `port<=0` 或令牌短于 32 字符 ⇒ `not_running`（**不回退到默认端口**：
  那会把「别的进程占着默认口」误判成主程序在跑）。

## 4. C# 消费的 op

op 名**带点**，与 `agent_ops._OPS` 逐字一致；名字漂移由
`other/tests/fixtures/agent/agent_ops.json`（从 Python 源码生成）在 xUnit 里卡死。

| op | params | result（C# 用到字段） | 备注 |
|----|--------|----------------------|------|
| `status` | — | `version,pid,tab_count,current_tab,printing_tab,busy,stack_mode,printer_name,members,cloud_enabled,cloud_connected,pending_calls,notes` | 只读 |
| `tabs.list` | — | `current_tab, tabs[]`（每项同 §5 摘要） | 只读 |
| `tabs.get` | `tab` | 摘要 + `jobs[]`（见 §5） | 只读 |
| `tabs.create` | `switch?` | `tab, current_tab` | 写 |
| `tabs.update` | `tab` + 可选字段（`delivery_*`、`urgency`、`owner_name`、`remark`…） | 更新后的摘要 | 写；云端单只许改 `remark` |
| `tabs.print` | `tab`, **`confirm:true`** | `started, tab, files` | 写且**出纸**；见 §1.4 |
| `files.add` | `paths[]`, `tab?`, `new_tab?`, `options?`, `switch?` | `tab, requested, added, jobs[]` | 写；一次 ≤50 个 |
| `files.update` | `tab`, `index` + 可选字段（`copies`、`page_range`、`duplex`、`remark`…） | 改后的单个文件摘要 | 写 |
| `files.remove` | `tab`, `index` | `tab, removed, files` | 写 |
| `files.reorder` | `tab?`, `index`, 且 `target`/`delta`(-1,1)/`position`(top,bottom) 三选一 | `tab, changed, moved, start, files[]` | 写；云端单拒绝 |

> 客户端还**没有**封装 `tabs.delete` / `tabs.clear` / `tabs.price_detail` /
> `files.bundle` / `files.unbundle` / `bundles.list` / `cloud.*`：这一期用不到，
> 需要时先加 `AgentOpNames` 常量，再补夹具测试（夹具已包含全部真实 op，不会因为少封装而红）。

## 5. 数据形状（C# 模型对应 `AgentModels.cs`）

标签页摘要（`tabs.list` / `tabs.get` 顶层）：

```
tab, files, pages, cost, pages_unknown, frozen, printing,
owner_name, is_admin_print, delivery_enabled, delivery_location,
urgency, cover_page, remark
```

文件（`tabs.get.result.jobs[]` / `files.update.result`）：

```
index, name, path, copies, duplex, duplex_mode, page_range, page_count,
pages_selected, simplex_enabled, simplex_pages, remark, engine, dpi,
image_orientation, cost, order_id, xlsx_options, xlsx_print_options
```

- `pages_unknown=true` 表示有文件页数还没统计出来，界面显示 `N+`，此时打印会被
  `pages_pending` 拒掉。
- `name` 是显示名（`display_name` 优先，否则文件名）；`path` 是源文件路径。
- `order_id` / `task_id > 0` ⇒ 云端单：本地不能改顺序（`cloud_order`），附加服务也锁定
  （`cloud_locked`），只能改备注。

## 6. 错误码 → HTTP → 界面人话

| code | HTTP | 界面口径 |
|------|------|----------|
| `unauthorized` | 401 | 令牌不一致（重开主程序会刷新 `agent_api.json`） |
| `frozen` | 409 | 标签页已冻结（打印过的订单快照），不能再改/再打 |
| `busy` | 409 | 主程序忙（正在打印/取号），稍后再试 |
| `cloud_locked` | 409 | 云端订单的附加服务/归属由下单方决定，本地只能改备注 |
| `cloud_order` | 409 | 云端单的顺序在手机端定稿，本地不能改 |
| `confirm_required` | 409 | 打印没有带 `confirm:true`（客户端 bug，正常路径不会出现） |
| `no_member` | 409 | 本机没有成员，订单无法归属（先去「收支统计 → 设置」添加） |
| `pages_pending` | 409 | 还有文件正在统计页数，等一下再打 |
| `print_blocked` | 409 | 打印没启动（忙/被闸门拦住），看程序日志 |
| `not_found` | 404 | 标签页/文件不存在（列表过期，刷新一次） |
| `unknown_op` | 404 | op 名写错（客户端 bug，夹具会先红） |
| `invalid` / `rejected` | 400 | 参数/文件不合法，按 message 改 |
| `timeout` | 504 | 主程序 60s 没响应（模态框/打印中） |
| `shutdown` | 503 | 主程序正在退出，等它起来 |
| `internal` | 500 | 未预期异常，看主程序日志（客户端 bug 或主程序 bug） |
| `not_running` | — | 本地客户端码：主程序没开/控制接口关了/端口连不上 |
| `bad_state` | — | 本地客户端码：状态文件不是合法 JSON |
| `print_disabled` | — | 本地客户端码：安全闸门没打开（`HN_AGENT_ALLOW_PRINT`） |
| `http_error` | — | 本地客户端码：HTTP 非 2xx 且响应体不是本接口 JSON |

## 7. 验收清单

```powershell
cd D:\hn-desktop-cs
. desktop_dotnet\tools\env.ps1
python other\tools\gen_agent_ops_fixture.py --check
python other\tests\verify_agent_ops_fixture.py
dotnet test desktop_dotnet\Hn.Desktop.sln --filter "FullyQualifiedName~Agent"
dotnet run --project desktop_dotnet\tests\Hn.SelfTestHost   # 无头自检 30/30（P0-03 起独立宿主）
dotnet run --project desktop_dotnet\src\Hn.Desktop -- --agent-probe   # 需要主程序在跑
```

- `Hn.SelfTestHost` 用假 HTTP：断言 op/params、错误码人话、busy 禁用、写前确认、失败回滚显示；
  **不连真程序、不出纸**。
- `--agent-probe` 是唯一会连真程序的命令（只读 `status` + `tabs.list`，失败也 exit 0）。
- 变异自证：改坏 `agent_ops.py` 的 `_OPS` 一个键 → `verify_agent_ops_fixture.py` 必红；
  改坏 `AgentOpNames` 一个常量 → xUnit 契约夹具测试必红。
