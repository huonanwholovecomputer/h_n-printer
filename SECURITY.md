# 安全与脱敏规范

本仓库是**公开仓库**。任何一次提交都可能被永久索引、克隆、缓存；删除一次提交不等于删除历史。
因此把"生产信息"留在仓库里，等同于公开。

## 1. 绝不提交

- 真实公网 IP、生产服务器地址、SSH 登录串（`ssh user@host`、`ssh ...`）。
- 私钥块、私钥文件路径（`id_*`、`*.pem`、`deploy_key_*`、`*.p12`、`*.pfx`）。
- 真实 token / AppSecret / API key / 密码 / Cookie / JWT / 数据库连接串。
- 真实姓名、手机号、微信号/QQ、openid、身份证号、顾客文件名、订单原文。
- 内部过程文档、审查报告、日志导出、账本数据库、客户截图（`docs/screenshots/` 之外）。
- 生产主机路径 / 备份路径 / 证书目录 / 内网拓扑（`/home/<service>`、
  `D:\<个人目录>\.tools` 等）；公开部署文档如确实需要，只能写占位符。

## 2. 只允许占位符

| 类别 | 写法 |
|---|---|
| 主机 / IP | `REDACTED-IP`、`<primary-host>`、`example.com`、`1.2.3.4`（文档示例） |
| 私钥路径 | `REDACTED-DEPLOY-KEY-PATH`、`C:\Users\<USER>\...`、`C:\Users\你\...` |
| token | `CHANGE-ME-LOCAL-TOKEN`、`TEST-TOKEN`、`mock-token`、`probe-tok` |
| 姓名 | `成员A`…`成员G`、`<USER>`、`张三`（仅自检夹具） |
| 设备 ID | `DESKTOP-REDACTED`、`dev-client-E` |
| 邮箱 | `example.com` / `example.invalid` / GitHub noreply |

测试夹具里的假凭据必须一眼看出是假的（含 `TEST` / `mock` / `probe` / `CHANGE-ME`），
不能复制真实值再改两个字符。

## 3. 每次提交前（硬性）

```powershell
# 1) 只看自己要提交的路径，禁止 git add -A / git add .
git add <明确路径>

# 2) 逐项过 status，问一句「这份东西能公开吗」
git status --short

# 3) 脱敏闸门（pre-commit 钩子会自动再跑一次）
python other/tests/verify_repo_redaction.py --staged

# 4) 首次克隆/新机器先装钩子（只需一次）
powershell -ExecutionPolicy Bypass -File other/tools/install_git_hooks.ps1
```

`git commit --no-verify` 不是"赶时间"的选项；绕过一次就可能要再重写一次历史。
CI（`.github/workflows/redaction.yml`）在每次 push/PR 上跑同一脚本，作为钩子被绕过的兜底。

## 4. 新增目录 / 文档

- `docs/` 与 `mobile_apps/docs/` 默认只留本地；唯一入库例外是 `docs/screenshots/`
  的对外截图（截图本身也不得含真实姓名、订单号、手机号）。
- 新目录先写 `.gitignore`，再放文件；`.gitignore` 的 glob 不跨 `/`，
  `docs/*.md` **盖不住** `docs/overnight/STATE.md` —— 三次历史事故都出在子目录。
- `.gitignore` 只是减少误触，不是安全边界；真正的边界是 `verify_repo_redaction.py`。

## 5. 历史重写检查表

一次重写只修一个类别，必然还要再重写。重写时必须同时扫：

1. 所有 blob（不只是当前树）：`git grep` / `git rev-list --all --objects`。
2. 完整提交消息（`git log --format=%B`），不只是标题。
3. 作者 / 提交者 / tagger 身份（`git log --format='%an <%ae>'`、`git for-each-ref`）。
4. 标签注解（annotated tag message）。
5. 未跟踪 / 被忽略但存在于工作区的文件（它们下一次 `git add -A` 就会进来）。
6. 重写后远端校验：`git ls-remote`、tag 哈希全量比对、旧克隆与 GitHub 缓存仍需通知/清理。

## 6. 发现泄漏之后

1. 先判断是不是**真凭据**：是则立即轮换/吊销，再谈历史。
2. 用 `git filter-repo --replace-text` 洗 **全部 refs**（blobs + messages），不要只改 HEAD。
3. `git push --force` 所有分支与标签，并核对 `git ls-remote`。
4. 通知协作者重新克隆；GitHub 可能仍按旧 SHA 缓存旧对象，彻底清除需联系 Support 或重建仓库。

## 7. 报告

发现本仓库仍含真实凭据或个人信息，请不要在公开 issue 里贴原文；
先私下联系维护者，附路径 + 提交号 + 命中类型即可。
