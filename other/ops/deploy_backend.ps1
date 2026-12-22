#requires -Version 5.1
<#
.SYNOPSIS
  后端目录白名单部署（单文件巨石拆分 B1，2026-12-22）。

.DESCRIPTION
  把 mobile_apps/printer-backend 的白名单源码打包上传到生产机，先备份远端现有代码，
  再解压覆盖、chown、重启 printer-backend，并用 http://127.0.0.1:5000/api/ping 探活；
  失败时打印回滚命令。远端 git 仓库是脏的，本脚本**不做 git pull**。

  白名单：app.py、core/、services/、blueprints/、realtime.py、scheduler_jobs.py、
          station_api.py、station_protocol.py、file_audit.py、update_cos.py、gunicorn_config.py。
  明确排除：config.py、*.db*、uploads/、backups/、venv/、__pycache__/（永远不会上传）。

  生产脱敏回填：公开仓库的 core/db.py 有带运行时语义的占位符（历史管理员 / 历史打印机名称，
  见 docs/部署与发版.md）。用 -OverlayDir 指向本地私有目录（与 printer-backend 同相对结构，
  通常是回填后的 core/db.py）；脚本会把 overlay 覆盖到 staging 上再打包。若 staging 的
  可执行代码里仍含占位符，非 DryRun 默认拒绝上传（fail-closed），除非显式 -AllowRedacted。

  本脚本不含任何服务器地址/密钥/姓名；连接参数全部由调用方传入。

.EXAMPLE
  pwsh -File other/ops/deploy_backend.ps1 -Server <SERVER> -KeyPath <KEY> -DryRun

.EXAMPLE
  pwsh -File other/ops/deploy_backend.ps1 -Server <SERVER> -KeyPath <KEY> -OverlayDir .dsh-tmp/deploy

.NOTES
  远端产物：/tmp/printer-backend-bak-<ts>.tar.gz（回滚用备份）。
#>
param(
    [Parameter(Mandatory = $true)][string]$Server,
    [string]$User = "root",
    [string]$KeyPath = "",
    [int]$Port = 22,
    [string]$RemoteDir = "/home/printer-backend",
    [string]$OverlayDir = "",
    [string]$LocalRoot = "",
    [switch]$DryRun,
    [switch]$SkipRestart,
    [switch]$AllowRedacted
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$src = if ($LocalRoot) { $LocalRoot } else { Join-Path $repoRoot "mobile_apps/printer-backend" }
if (-not (Test-Path (Join-Path $src "app.py"))) {
    throw "找不到后端源码目录：$src（缺 app.py）"
}

$topFiles = @(
    "app.py", "gunicorn_config.py", "station_api.py", "station_protocol.py",
    "file_audit.py", "update_cos.py", "realtime.py", "scheduler_jobs.py"
)
$dirs = @("core", "services", "blueprints")

# ---- 1. 收集白名单源码（仅 *.py，排除 __pycache__） ----
$relFiles = New-Object System.Collections.Generic.List[string]
foreach ($f in $topFiles) {
    if (Test-Path (Join-Path $src $f)) { $relFiles.Add($f) }
}
foreach ($d in $dirs) {
    $dirPath = Join-Path $src $d
    if (Test-Path $dirPath) {
        Get-ChildItem -LiteralPath $dirPath -Recurse -File -Filter "*.py" |
            Where-Object { $_.FullName -notmatch "[\\/]__pycache__[\\/]" } |
            ForEach-Object { $relFiles.Add($_.FullName.Substring($src.Length + 1).Replace("\", "/")) }
    }
}
$relFiles = @($relFiles | Sort-Object -Unique)
if ($relFiles.Count -eq 0) { throw "白名单没有收集到任何源码文件" }

# ---- 2. 组装 staging ----
$ts = Get-Date -Format "yyyyMMdd-HHmmss"
$work = Join-Path ([System.IO.Path]::GetTempPath()) "hn-backend-deploy-$ts"
$stage = Join-Path $work "stage"
New-Item -ItemType Directory -Force -Path $stage | Out-Null

foreach ($rel in $relFiles) {
    $from = Join-Path $src $rel
    $to = Join-Path $stage $rel
    $parent = Split-Path -Parent $to
    if (-not (Test-Path $parent)) { New-Item -ItemType Directory -Force -Path $parent | Out-Null }
    Copy-Item -LiteralPath $from -Destination $to -Force
}

if ($OverlayDir) {
    $ov = (Resolve-Path -LiteralPath $OverlayDir).Path
    $ovFiles = Get-ChildItem -LiteralPath $ov -Recurse -File |
        Where-Object { $_.FullName -notmatch "[\\/]__pycache__[\\/]" }
    foreach ($of in $ovFiles) {
        $rel = $of.FullName.Substring($ov.Length + 1).Replace("\", "/")
        if ($relFiles -notcontains $rel) {
            throw "Overlay 文件不在白名单内，拒绝打包：$rel"
        }
        $to = Join-Path $stage $rel
        Copy-Item -LiteralPath $of.FullName -Destination $to -Force
    }
    Write-Host "[deploy] overlay applied: $ov ($($ovFiles.Count) file(s))"
}

# ---- 3. 脱敏占位符闸门（只扫可执行代码行；注释 / docstring 里的说明不算）----
# 运行期带语义的占位符都在 core/db.py（历史管理员 / 历史打印机名称，见 docs/部署与发版.md）。
# app.py / services/devices.py / core/db.py 的注释与 docstring 里也会提到这些词（解释口径），
# 那些不是待回填的代码；这里跳过注释行与三引号块后再匹配，避免正式部署被误拦。
$placeholderHits = @()
foreach ($rel in $relFiles) {
    $path = Join-Path $stage $rel
    $lines = Get-Content -LiteralPath $path -Encoding UTF8
    $inDoc = $false
    $docDelim = ""
    $ln = 0
    foreach ($line in $lines) {
        $ln++
        if ($inDoc) {
            if ($line.Contains($docDelim)) { $inDoc = $false }
            continue
        }
        $t = $line.Trim()
        if ($t.StartsWith("#")) { continue }
        $hasDoc = $false
        foreach ($d in @('"""', "'''")) {
            $count = ([regex]::Matches($line, [regex]::Escape($d))).Count
            if ($count -gt 0) {
                $hasDoc = $true
                if ($count % 2 -eq 1) { $inDoc = $true; $docDelim = $d }
            }
        }
        if ($hasDoc) { continue }
        if ($line -match "DESKTOP-REDACTED|成员B|成员A") { $placeholderHits += ("{0}:{1}" -f $rel, $ln) }
    }
}
if ($placeholderHits.Count -gt 0) {
    $msg = "staging 含公开仓库脱敏占位符（" + ($placeholderHits -join ", ") +
           "）。请用 -OverlayDir 传入生产值回填后的副本（见 docs/部署与发版.md）。"
    if ($DryRun) {
        Write-Warning $msg
    } elseif (-not $AllowRedacted) {
        throw $msg
    } else {
        Write-Warning "$msg 已显式 -AllowRedacted，继续。"
    }
}

# ---- 4. 本地打 tar.gz ----
$tarLocal = Join-Path $work "backend-$ts.tar.gz"
Push-Location $stage
try {
    & tar -czf $tarLocal .
    if ($LASTEXITCODE -ne 0) { throw "tar 打包失败（exit $LASTEXITCODE）" }
} finally {
    Pop-Location
}
$tarHash = (Get-FileHash -LiteralPath $tarLocal -Algorithm SHA256).Hash.ToLower()
$totalBytes = ($relFiles | ForEach-Object { (Get-Item -LiteralPath (Join-Path $stage $_)).Length } | Measure-Object -Sum).Sum

Write-Host "[deploy] staging: $stage"
Write-Host "[deploy] package: $tarLocal ($totalBytes bytes source, sha256=$tarHash)"
Write-Host "[deploy] files ($($relFiles.Count)):"
$relFiles | ForEach-Object { Write-Host "    $_" }
Write-Host "[deploy] excluded by design: config.py, *.db*, uploads/, backups/, venv/, __pycache__/"

if ($DryRun) {
    Write-Host "[deploy] DryRun: 未连接服务器，未上传、未重启。"
    exit 0
}

# ---- 5. 远端脚本（只传源码，不动数据/配置） ----
$whitelistBash = (@($topFiles) + $dirs | ForEach-Object { "`"$_`"" }) -join " "
$remoteScript = @'
#!/usr/bin/env bash
set -euo pipefail
TS="__TS__"
REMOTE_DIR="__REMOTE_DIR__"
TAR="/tmp/hn-backend-${TS}.tar.gz"
BAK="/tmp/printer-backend-bak-${TS}.tar.gz"
cd "$REMOTE_DIR"

EXISTING=()
for f in __WHITELIST__; do
  if [ -e "$f" ]; then EXISTING+=("$f"); fi
done
if [ "${#EXISTING[@]}" -gt 0 ]; then
  tar --exclude='__pycache__' --exclude='*.pyc' -czf "$BAK" "${EXISTING[@]}"
  tar -tzf "$BAK" >/dev/null
  echo "[deploy] backup: $BAK ($(du -h "$BAK" | cut -f1))"
else
  echo "[deploy] no existing whitelisted files to back up"
fi

tar -xzf "$TAR" -C "$REMOTE_DIR"
echo "[deploy] extracted $TAR -> $REMOTE_DIR"

for f in __WHITELIST__; do
  if [ -e "$f" ]; then chown --reference="$REMOTE_DIR/gunicorn_config.py" -R "$f"; fi
done
echo "[deploy] chown done (reference: gunicorn_config.py)"

if [ "__SKIP_RESTART__" = "1" ]; then
  echo "[deploy] skip restart requested; cleanup $TAR"
  rm -f "$TAR"
  exit 0
fi

systemctl restart printer-backend
ok=0
for i in $(seq 1 20); do
  if curl -fsS --max-time 3 http://127.0.0.1:5000/api/ping >/dev/null 2>&1; then
    ok=1
    break
  fi
  sleep 1
done
if [ "$ok" != "1" ]; then
  echo "[deploy] ERROR: /api/ping failed after restart" >&2
  echo "[deploy] rollback: cd $REMOTE_DIR && tar -xzf $BAK && systemctl restart printer-backend" >&2
  journalctl -u printer-backend -n 30 --no-pager >&2 || true
  exit 1
fi
echo "[deploy] OK: printer-backend restarted and /api/ping answered"
rm -f "$TAR"
'@
$remoteScript = $remoteScript.Replace("__TS__", $ts).Replace("__REMOTE_DIR__", $RemoteDir).
    Replace("__WHITELIST__", $whitelistBash).Replace("__SKIP_RESTART__", $(if ($SkipRestart) { "1" } else { "0" }))
$remoteScriptPath = Join-Path $work "remote_deploy_$ts.sh"
[System.IO.File]::WriteAllText($remoteScriptPath, ($remoteScript -replace "`r`n", "`n"), (New-Object System.Text.UTF8Encoding($false)))

$sshOpts = @("-o", "StrictHostKeyChecking=accept-new", "-p", "$Port")
$scpOpts = @("-o", "StrictHostKeyChecking=accept-new", "-P", "$Port")
if ($KeyPath) {
    $sshOpts += @("-i", $KeyPath)
    $scpOpts += @("-i", $KeyPath)
}
$target = "$User@$Server"
$remoteTar = "/tmp/hn-backend-$ts.tar.gz"
$remoteScriptRemote = "/tmp/hn-deploy-$ts.sh"

Write-Host "[deploy] uploading to ${target}:$RemoteDir ..."
& scp @scpOpts $tarLocal "${target}:$remoteTar"
if ($LASTEXITCODE -ne 0) { throw "scp 上传 tar 包失败（exit $LASTEXITCODE）" }
& scp @scpOpts $remoteScriptPath "${target}:$remoteScriptRemote"
if ($LASTEXITCODE -ne 0) { throw "scp 上传远端脚本失败（exit $LASTEXITCODE）" }

& ssh @sshOpts $target "bash $remoteScriptRemote; rc=`$?; rm -f $remoteScriptRemote; exit `$rc"
$remoteExit = $LASTEXITCODE
if ($remoteExit -ne 0) {
    throw "远端部署失败（exit $remoteExit）。备份在远端 /tmp/printer-backend-bak-$ts.tar.gz；" +
          "回滚：ssh ${target} `"cd $RemoteDir && tar -xzf /tmp/printer-backend-bak-$ts.tar.gz && systemctl restart printer-backend`""
}
Write-Host "[deploy] done. backup on server: /tmp/printer-backend-bak-$ts.tar.gz"
