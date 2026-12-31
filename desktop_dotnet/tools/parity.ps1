<#
.SYNOPSIS
    一键门禁：C# 桌面 + 后端构建/测试 + 架构守卫 + 依赖锁 + 独立自检宿主 + Python parity 夹具 + 引擎 CLI 契约。

.DESCRIPTION
    P0-06 扩展版。所有步骤 exit 0 才算绿，任一步红即整体 exit 1。
    只读源码、只跑命令、不写仓库文件（仅 bin/obj）。

        1)  dotnet build desktop_dotnet\Hn.Desktop.sln -t:Rebuild -warnaserror   （0 warning / 0 error）
        2)  dotnet build desktop_dotnet\Hn.Backend.sln -t:Rebuild -warnaserror
        3)  dotnet test  Hn.Desktop.sln --no-build（全量 xUnit）
        4)  dotnet test  Hn.Backend.sln --no-build
        5)  dotnet test  tests\Hn.Architecture.Tests（架构守卫 + 依赖锁/许可证）
        6)  tests\Hn.SelfTestHost 无头自检（exit 0、SELFTEST PASS >= 30、无 FAIL）
        7)  python other\tests\verify_parity_fixtures.py（夹具重新生成 + 逐字节比对）
        8)  python other\tests\verify_engine_cli.py（引擎 IPC 契约 23 条）

    触发方式：
        - 手动：pwsh -NoProfile -File desktop_dotnet\tools\parity.ps1
        - 本地 pre-push：.githooks\pre-push 只在 refactor/csharp-desktop 分支自动跑本脚本
          （其它分支直接放行，不干扰 Python master；属可选门禁）
        - 提交前：.githooks\pre-commit 自动跑 verify_repo_redaction.py --staged（脱敏闸门，未改）

.PARAMETER SkipBuild
    跳过步骤 1/2（已构建过时省时间；测试用 --no-build 读现有产物）。

.PARAMETER SkipBackend
    跳过 backend 的 build/test（默认不跳）。

.PARAMETER SkipSelfTest
    跳过独立自检宿主（默认不跳）。

.PARAMETER Filter
    只对桌面全量测试（步骤 3）应用 --filter，例如 "FullyQualifiedName~Duplex"。

.EXAMPLE
    pwsh -NoLogo -NoProfile -File desktop_dotnet\tools\parity.ps1
    powershell -ExecutionPolicy Bypass -File desktop_dotnet\tools\parity.ps1 -SkipBuild
#>
[CmdletBinding()]
param(
    [switch]$SkipBuild,
    [switch]$SkipBackend,
    [switch]$SkipSelfTest,
    [string]$Filter = ""
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$RepoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$EnvScript = Join-Path $RepoRoot 'desktop_dotnet\tools\env.ps1'
$Sln = Join-Path $RepoRoot 'desktop_dotnet\Hn.Desktop.sln'
$BackendSln = Join-Path $RepoRoot 'desktop_dotnet\Hn.Backend.sln'
$ArchProj = Join-Path $RepoRoot 'desktop_dotnet\tests\Hn.Architecture.Tests\Hn.Architecture.Tests.csproj'
$SelfTestProj = Join-Path $RepoRoot 'desktop_dotnet\tests\Hn.SelfTestHost\Hn.SelfTestHost.csproj'

$results = [System.Collections.Generic.List[object]]::new()
$failedSteps = 0

function Write-Step([string]$n, [string]$title) {
    Write-Host ""
    Write-Host ("=" * 78) -ForegroundColor DarkGray
    Write-Host "[$n] $title" -ForegroundColor Cyan
    Write-Host ("=" * 78) -ForegroundColor DarkGray
}

function Record([string]$name, [int]$code) {
    $ok = ($code -eq 0)
    if (-not $ok) { $script:failedSteps++ }
    $script:results.Add([pscustomobject]@{ Step = $name; Exit = $code; Ok = $ok })
    $color = if ($ok) { 'Green' } else { 'Red' }
    $tag = if ($ok) { 'PASS' } else { 'FAIL' }
    Write-Host ("  -> {0}  {1}  (exit {2})" -f $tag, $name, $code) -ForegroundColor $color
}

# ── 环境 ────────────────────────────────────────────────────────────────
if (-not (Test-Path $EnvScript)) { throw "找不到 env.ps1：$EnvScript" }
. $EnvScript | Out-Null
# 用 env.ps1 固定下来的 HN_PYTHON（3.12），而不是裸 'python'：否则步骤 7/8 会
# 随调用者 PATH 漂移，整套门禁与单独复跑的解释器不一致（2026-12-31 偶发红的根因之一）。
$Py = if ($env:HN_PYTHON) { $env:HN_PYTHON } else { 'python' }
$Dotnet = if ($env:DSH_DOTNET) { $env:DSH_DOTNET } else { 'dotnet' }
if (-not (Get-Command $Dotnet -ErrorAction SilentlyContinue) -and (Test-Path 'D:\dotnet-sdk\dotnet.exe')) {
    $Dotnet = 'D:\dotnet-sdk\dotnet.exe'
}

Write-Host "HN 打印系统 · C# 统一门禁（parity）" -ForegroundColor White
Write-Host "  repo   : $RepoRoot"
Write-Host "  dotnet : $Dotnet"
Write-Host "  python : $Py"
try { $dv = & $Dotnet --version 2>&1 | Select-Object -First 1 } catch { $dv = '?' }
try { $pv = & $Py --version 2>&1 | Select-Object -First 1 } catch { $pv = '?' }
Write-Host "  version: dotnet $dv / $pv"

if (-not (Test-Path $Sln)) { throw "找不到解决方案：$Sln" }
if (-not (Test-Path $BackendSln)) { throw "找不到后端解决方案：$BackendSln" }

# ── 1/2) build（warnaserror：任何警告都算失败）──────────────────────────
if ($SkipBuild) {
    Write-Host "[1/2] build 已按 -SkipBuild 跳过（不计入判据）" -ForegroundColor Yellow
} else {
    Write-Step 1 'dotnet build Hn.Desktop.sln -t:Rebuild -warnaserror（桌面 + 全部测试/骨架）'
    & $Dotnet build $Sln --nologo -v minimal -t:Rebuild -warnaserror
    Record 'build desktop' $LASTEXITCODE

    if (-not $SkipBackend) {
        Write-Step 2 'dotnet build Hn.Backend.sln -t:Rebuild -warnaserror'
        & $Dotnet build $BackendSln --nologo -v minimal -t:Rebuild -warnaserror
        Record 'build backend' $LASTEXITCODE
    }
}

# ── 3) desktop 全量测试 ──────────────────────────────────────────────────
Write-Step 3 ('dotnet test Hn.Desktop.sln --no-build' + $(if ($Filter) { " --filter `"$Filter`"" } else { '（全量）' }))
$testArgs = @('test', $Sln, '--nologo', '-v', 'quiet', '--no-build')
if ($Filter) { $testArgs += @('--filter', $Filter) }
& $Dotnet @testArgs
Record 'test desktop' $LASTEXITCODE

# ── 4) backend 测试 ──────────────────────────────────────────────────────
if (-not $SkipBackend) {
    Write-Step 4 'dotnet test Hn.Backend.sln --no-build'
    & $Dotnet test $BackendSln --nologo -v quiet --no-build
    Record 'test backend' $LASTEXITCODE
}

# ── 5) 架构守卫 + 依赖锁（显式再跑一遍，不依赖全量过滤）─────────────────
Write-Step 5 '架构守卫 + 依赖锁（tests\Hn.Architecture.Tests）'
& $Dotnet test $ArchProj --nologo -v quiet --no-build
Record 'architecture + dependency-lock' $LASTEXITCODE

# ── 6) 独立自检宿主（原 --selftest，P0-03 拆离出正式程序集）──────────────
if ($SkipSelfTest) {
    Write-Host '[6] SelfTestHost 已按 -SkipSelfTest 跳过（不计入判据）' -ForegroundColor Yellow
} else {
    Write-Step 6 'Hn.SelfTestHost 无头自检（独立宿主；要求 >=30 PASS 且 0 FAIL）'
    $selftestLines = @(& $Dotnet run --no-build --project $SelfTestProj 2>&1)
    $selftestExit = $LASTEXITCODE
    $passCount = @($selftestLines | Where-Object { "$_" -match '^SELFTEST PASS \d+/\d+' }).Count
    $failCount = @($selftestLines | Where-Object { "$_" -match 'SELFTEST FAIL' }).Count
    if ($selftestExit -eq 0 -and $failCount -eq 0 -and $passCount -ge 30) {
        Record ("selftest host ({0} PASS)" -f $passCount) 0
    } else {
        $selftestLines | Select-Object -Last 15 | ForEach-Object { Write-Host "    $_" -ForegroundColor DarkYellow }
        Record ("selftest host (pass={0} fail={1})" -f $passCount, $failCount) 1
    }
}

# ── 7/8) Python parity 夹具 + 引擎 CLI 契约 ──────────────────────────────
Push-Location $RepoRoot
try {
    $env:PYTHONUTF8 = '1'
    Write-Step 7 'python other\tests\verify_parity_fixtures.py'
    & $Py 'other\tests\verify_parity_fixtures.py'
    Record 'verify_parity_fixtures' $LASTEXITCODE

    Write-Step 8 'python other\tests\verify_engine_cli.py'
    & $Py 'other\tests\verify_engine_cli.py'
    Record 'verify_engine_cli' $LASTEXITCODE
} finally {
    Pop-Location
}

# ── 汇总 ────────────────────────────────────────────────────────────────
Write-Host ""
Write-Host ("=" * 78) -ForegroundColor DarkGray
Write-Host "门禁汇总" -ForegroundColor Cyan
$results | Format-Table -AutoSize | Out-String | Write-Host
if ($failedSteps -eq 0) {
    Write-Host "结果：PASS —— 全部 $($results.Count) 步通过 ✅" -ForegroundColor Green
    exit 0
} else {
    Write-Host "结果：FAIL —— $failedSteps 步失败 ❌" -ForegroundColor Red
    exit 1
}
