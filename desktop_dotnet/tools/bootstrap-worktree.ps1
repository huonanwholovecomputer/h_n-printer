# desktop_dotnet/tools/bootstrap-worktree.ps1 — 新 worktree / 新机器的补件（幂等）
#
# 为什么需要它：worktree 只检出**已跟踪**文件，而本仓库有几样东西被 .gitignore 排除、
# 缺了就会让验收必红（例如缺 mobile_apps/printer-backend/config.py 时
# `run_all --only duplex` 里的 verify_duplex_capability.py 报「SECRET_KEY 未配置」）。
# 2026-12-12 第一夜就是手工补的，这份脚本把那几条命令固化下来。
#
# 用法（在当前 worktree 根，或任意目录用 -Worktree）：
#   powershell -ExecutionPolicy Bypass -File desktop_dotnet\tools\bootstrap-worktree.ps1
#   powershell -ExecutionPolicy Bypass -File desktop_dotnet\tools\bootstrap-worktree.ps1 -MainRepo 'D:\打印机项目'
#
# 行为：
#   · 缺 CLAUDE.md / AGENTS.md ⇒ 从 -MainRepo 复制（字节一致；两者只作 agent 上下文，不入库）；
#   · 缺 mobile_apps/printer-backend/config.py ⇒ 从 config.py.example 复制（**绝不**拷主仓库的真实配置）；
#   · 缺 .agents ⇒ 建 junction 指到主仓库的 .agents（repo-review 技能用；失败只警告）；
#   · **故意不复制 .mnemon**（主工作区正在用，复制会变成两套记忆）；
#   · 只读检查引擎脚本 / SDK / python，不生成 bin/obj、不改任何配置文件。
#
# 版本：2026-12-12（D2 起始）

[CmdletBinding()]
param(
    [string]$Worktree = '',
    [string]$MainRepo = 'D:\打印机项目'
)

$ErrorActionPreference = 'Stop'
$OutputEncoding = [System.Text.Encoding]::UTF8
try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch { }

function Write-Say([string]$Message, [string]$Color = 'Gray') {
    Write-Host "[bootstrap] $Message" -ForegroundColor $Color
}

if ([string]::IsNullOrWhiteSpace($Worktree)) {
    # 脚本在 <worktree>\desktop_dotnet\tools\ 下
    $Worktree = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
}
$Worktree = (Resolve-Path $Worktree).Path
if (-not (Test-Path (Join-Path $Worktree 'desktop_dotnet'))) {
    throw "'$Worktree' 看起来不是本仓库的 worktree（缺 desktop_dotnet/）"
}

$changed = 0
$warnings = 0

# ---- 1) agent 上下文文件（被 ignore，worktree 不检出） ----
foreach ($name in @('CLAUDE.md', 'AGENTS.md')) {
    $target = Join-Path $Worktree $name
    if (Test-Path $target) {
        Write-Say "$name 已存在，跳过"
        continue
    }
    $source = Join-Path $MainRepo $name
    if (-not (Test-Path $source)) {
        Write-Say "$name 缺失，且主仓库 $source 也不存在 —— 需要手工补" 'Yellow'
        $warnings++
        continue
    }
    Copy-Item $source $target
    Write-Say "$name ⇐ $source"
    $changed++
}

# ---- 2) 后端运行时配置（只从 example 复制，绝不拷真实密钥） ----
$backend = Join-Path $Worktree 'mobile_apps\printer-backend'
$config = Join-Path $backend 'config.py'
$example = Join-Path $backend 'config.py.example'
if (-not (Test-Path $backend)) {
    Write-Say "没有 mobile_apps/printer-backend，跳过 config.py" 'DarkGray'
} elseif (Test-Path $config) {
    Write-Say 'printer-backend/config.py 已存在，跳过（不会覆盖）'
} elseif (-not (Test-Path $example)) {
    Write-Say 'config.py.example 不存在，无法补 config.py' 'Yellow'
    $warnings++
} else {
    Copy-Item $example $config
    Write-Say 'printer-backend/config.py ⇐ config.py.example（无真实密钥）'
    $changed++
}

# ---- 3) .agents junction（技能发现路径；不复制内容，保持单一真相） ----
$agents = Join-Path $Worktree '.agents'
$agentsSource = Join-Path $MainRepo '.agents'
if (Test-Path $agents) {
    Write-Say '.agents 已存在，跳过'
} elseif (-not (Test-Path $agentsSource)) {
    Write-Say ".agents 缺失，且 $agentsSource 也不存在 —— 只警告" 'Yellow'
    $warnings++
} else {
    $output = cmd /c mklink /J "$agents" "$agentsSource" 2>&1
    if ($LASTEXITCODE -eq 0) {
        Write-Say ".agents => $agentsSource（junction）"
        $changed++
    } else {
        Write-Say "建 .agents junction 失败：$output" 'Yellow'
        $warnings++
    }
}

# ---- 4) 只读检查：引擎 / SDK / python ----
$engine = Join-Path $Worktree 'local_print_tool\engine_cli.py'
if (Test-Path $engine) {
    Write-Say '引擎 local_print_tool/engine_cli.py 存在'
} else {
    Write-Say '缺 local_print_tool/engine_cli.py —— 引擎 op 全部不可用' 'Red'
    $warnings++
}

if (Test-Path 'D:\dotnet-sdk\dotnet.exe') {
    Write-Say 'SDK D:\dotnet-sdk\dotnet.exe 存在（或用 . desktop_dotnet\tools\env.ps1 点源）'
} else {
    Write-Say 'D:\dotnet-sdk\dotnet.exe 不存在 —— 先按 docs/开发计划_C#重构_第1夜_2026-12-11.md §3 装 SDK' 'Yellow'
    $warnings++
}

$python = (Get-Command python -ErrorAction SilentlyContinue).Source
if ($python) {
    Write-Say "python = $python"
} else {
    Write-Say 'PATH 上没有 python —— 引擎起不来' 'Yellow'
    $warnings++
}

Write-Say "完成：补了 $changed 项，警告 $warnings 项。"
Write-Say '注意：.mnemon 故意不复制（会变成两套项目记忆）；.NET 构建产物由 .gitignore 覆盖。' 'DarkGray'
exit 0
