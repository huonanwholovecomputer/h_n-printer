# desktop_dotnet/tools/env.ps1 — C# 桌面重构的统一环境（点源使用）
#
# 用法（每个新 shell / 每个 agent 第一步）：
#   . D:\hn-desktop-cs\desktop_dotnet\tools\env.ps1
#
# 为什么要有这个文件：
#   1) .NET SDK 是用户级安装（D:\dotnet-sdk），不在系统 PATH 上 —— 不用管理员、不动全局 PATH。
#      目标 SDK = .NET 10 LTS（global.json 固定 10.0.405，2026-12-18 升级；8.0.428 仅作基线回退保留）。
#   2) 本机 HTTP_PROXY/HTTPS_PROXY/ALL_PROXY 指向 127.0.0.1:7890；代理没跑时 dotnet restore
#      会「Failed to connect ... over proxy」。直连 nuget.org 实测 200，所以这里一律清代理。
#   3) Python 统一走 3.12（WindowsApps 别名与 311 桩混用会静默 exit 127），并强制 UTF-8。

$HNRepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$env:HN_REPO_ROOT = $HNRepoRoot

# ---- .NET ----
$sdkRoot = 'D:\dotnet-sdk'
if (Test-Path (Join-Path $sdkRoot 'dotnet.exe')) {
    $env:DOTNET_ROOT = $sdkRoot
    if (-not ($env:PATH -split ';' | Where-Object { $_ -eq $sdkRoot })) {
        $env:PATH = "$sdkRoot;$env:PATH"
    }
} else {
    Write-Warning "未找到 $sdkRoot\dotnet.exe —— T1 还没装 SDK，先跑安装步骤（见计划 §3）。"
}
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:DOTNET_CLI_UI_LANGUAGE = 'en'   # 报错信息用英文，便于 grep 与贴给 agent

# ---- 清代理（直连可用；夜间 VPN/代理被关时不能把构建一起带走）----
foreach ($v in 'HTTP_PROXY','HTTPS_PROXY','ALL_PROXY','http_proxy','https_proxy','all_proxy') {
    Remove-Item "Env:$v" -ErrorAction SilentlyContinue
}
$env:NO_PROXY = 'localhost,127.0.0.1,::1'

# ---- Python（唯一可用解释器是 3.12）----
$env:PYTHONUTF8 = '1'
$env:PYTHONIOENCODING = 'utf-8'
$env:PYTHONPATH = ''
$py = (Get-Command python -ErrorAction SilentlyContinue).Source
if (-not $py -and $env:LOCALAPPDATA) {
    $candidate = Join-Path $env:LOCALAPPDATA 'Programs\Python\Python312\python.exe'
    if (Test-Path $candidate) { $py = $candidate }
}
if ($py) {
    $env:HN_PYTHON = $py
    $env:PATH = (Split-Path $py) + ';' + $env:PATH
}

# ---- 控制台编码（中文输出不乱码，日志可直接搜）----
try {
    [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
    $OutputEncoding = [System.Text.Encoding]::UTF8
} catch { }

Write-Host "[env] repo=$env:HN_REPO_ROOT" -ForegroundColor DarkGray
Write-Host "[env] dotnet=$((Get-Command dotnet -ErrorAction SilentlyContinue).Source)" -ForegroundColor DarkGray
Write-Host "[env] python=$env:HN_PYTHON" -ForegroundColor DarkGray
