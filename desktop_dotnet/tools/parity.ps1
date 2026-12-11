<#
.SYNOPSIS
    一键对账：C# 构建 + 全量测试 + Python parity 夹具 + 引擎 CLI 契约。

.DESCRIPTION
    明早验收的第 3 项。四步全部 exit 0 才算绿，任一步红即整体 exit 1。
    步骤刻意与「写域」无关：本脚本只读源码、只跑命令，不改任何文件。

        1) dotnet build  desktop_dotnet\Hn.Desktop.sln     （0 warning 0 error 为佳）
        2) dotnet test   同一 solution（含 Duplex / Pricing / Pages / Engine）
        3) python other\tests\verify_parity_fixtures.py   （夹具重新生成 + 逐字节比对）
        4) python other\tests\verify_engine_cli.py        （引擎 IPC 契约 + 三条失败路径）

.PARAMETER SkipBuild
    跳过第 1 步（已构建过时省时间；不影响判据，测试仍会自己构建缺失产物）。

.PARAMETER Filter
    只跑指定测试过滤器（默认空 = 全量）。例：-Filter "FullyQualifiedName~Duplex"

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File desktop_dotnet\tools\parity.ps1

.NOTES
    红线：本脚本不调用打印机、不碰网络、不写仓库内文件（只写 bin/obj）。
#>
[CmdletBinding()]
param(
    [switch]$SkipBuild,
    [string]$Filter = ""
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$RepoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$EnvScript = Join-Path $RepoRoot 'desktop_dotnet\tools\env.ps1'
$Sln = Join-Path $RepoRoot 'desktop_dotnet\Hn.Desktop.sln'
$Py = 'python'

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
$Dotnet = if ($env:DSH_DOTNET) { $env:DSH_DOTNET } else { 'dotnet' }
if (-not (Get-Command $Dotnet -ErrorAction SilentlyContinue) -and (Test-Path 'D:\dotnet-sdk\dotnet.exe')) {
    $Dotnet = 'D:\dotnet-sdk\dotnet.exe'
}

Write-Host "HN 打印系统 · C# 重对账（parity）" -ForegroundColor White
Write-Host "  repo   : $RepoRoot"
Write-Host "  dotnet : $Dotnet"
Write-Host "  python : $Py"
try { $dv = & $Dotnet --version 2>&1 | Select-Object -First 1 } catch { $dv = '?' }
try { $pv = & $Py --version 2>&1 | Select-Object -First 1 } catch { $pv = '?' }
Write-Host "  version: dotnet $dv / $pv"

if (-not (Test-Path $Sln)) { throw "找不到解决方案：$Sln" }

# ── 1) build ────────────────────────────────────────────────────────────
if ($SkipBuild) {
    Write-Host "[1] build 已按 -SkipBuild 跳过（不计入判据）" -ForegroundColor Yellow
} else {
    Write-Step 1 'dotnet build（0 warning 0 error 为佳）'
    & $Dotnet build $Sln --nologo -v minimal
    Record 'dotnet build' $LASTEXITCODE
}

# ── 2) test ─────────────────────────────────────────────────────────────
Write-Step 2 ('dotnet test' + $(if ($Filter) { " --filter `"$Filter`"" } else { '（全量）' }))
$testArgs = @('test', $Sln, '--nologo', '-v', 'quiet')
if ($SkipBuild) { $testArgs += '--no-build' }
if ($Filter) { $testArgs += @('--filter', $Filter) }
& $Dotnet @testArgs
Record 'dotnet test' $LASTEXITCODE

# ── 3) Python parity 夹具 ────────────────────────────────────────────────
Write-Step 3 'python other\tests\verify_parity_fixtures.py'
Push-Location $RepoRoot
try {
    $env:PYTHONUTF8 = '1'
    & $Py 'other\tests\verify_parity_fixtures.py'
    Record 'verify_parity_fixtures' $LASTEXITCODE

    # ── 4) 引擎 CLI 契约 ────────────────────────────────────────────────
    Write-Step 4 'python other\tests\verify_engine_cli.py'
    & $Py 'other\tests\verify_engine_cli.py'
    Record 'verify_engine_cli' $LASTEXITCODE
} finally {
    Pop-Location
}

# ── 汇总 ────────────────────────────────────────────────────────────────
Write-Host ""
Write-Host ("=" * 78) -ForegroundColor DarkGray
Write-Host "对账汇总" -ForegroundColor Cyan
$results | Format-Table -AutoSize | Out-String | Write-Host
if ($failedSteps -eq 0) {
    Write-Host "结果：PASS —— 全部 $($results.Count) 步通过 ✅" -ForegroundColor Green
    exit 0
} else {
    Write-Host "结果：FAIL —— $failedSteps 步失败 ❌" -ForegroundColor Red
    exit 1
}
