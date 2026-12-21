#requires -Version 7.0
<#
.SYNOPSIS
    Hn.Backend SQLite 在线备份（WAL 安全 sqlite3_backup API）+ 完整性校验 + 本地恢复演练检查。
    不连接生产；默认操作本机文件。恢复替换步骤见文件末尾注释与 Runbook。

.PARAMETER Source
    源数据库路径（服务运行时可在线读；建议业务低峰）。
.PARAMETER Destination
    备份文件路径（会被覆盖；不要指向源库本身）。
.PARAMETER Dll
    Hn.Backend.dll 路径；默认环境变量 HN_BACKEND_DLL，其次仓库 Release/Debug 产物。
.PARAMETER Dotnet
    dotnet 可执行文件；默认 D:\dotnet-sdk\dotnet.exe（存在时），否则 PATH 中 dotnet。
.EXAMPLE
    pwsh -NoProfile -File desktop_dotnet/deploy/backup-sqlite.ps1 -Source D:\data\hn-backend.db -Destination D:\backup\hn-backend-20261222.db -Drill
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Source,
    [Parameter(Mandatory = $true)][string]$Destination,
    [string]$Dll = '',
    [string]$Dotnet = '',
    [switch]$Drill
)
$ErrorActionPreference = 'Stop'
$src = [IO.Path]::GetFullPath($Source)
$dst = [IO.Path]::GetFullPath($Destination)
if (-not (Test-Path -LiteralPath $src -PathType Leaf)) { Write-Error "源数据库不存在：$src"; exit 2 }
if ([string]::Equals($src, $dst, [StringComparison]::OrdinalIgnoreCase)) { Write-Error '源与目标不能是同一文件'; exit 2 }
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
if ([string]::IsNullOrWhiteSpace($Dll)) {
    if (-not [string]::IsNullOrWhiteSpace($env:HN_BACKEND_DLL)) { $Dll = $env:HN_BACKEND_DLL }
    else {
        $candidates = @(
            (Join-Path $repo 'desktop_dotnet\src\Hn.Backend\bin\Release\net10.0\Hn.Backend.dll'),
            (Join-Path $repo 'desktop_dotnet\src\Hn.Backend\bin\Debug\net10.0\Hn.Backend.dll'),
            '/opt/hn-backend/Hn.Backend.dll'
        )
        $Dll = $candidates | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
    }
}
if ([string]::IsNullOrWhiteSpace($Dll) -or -not (Test-Path -LiteralPath $Dll -PathType Leaf)) { Write-Error '找不到 Hn.Backend.dll；请用 -Dll 或 HN_BACKEND_DLL 指定'; exit 2 }
if ([string]::IsNullOrWhiteSpace($Dotnet)) {
    if (Test-Path 'D:\dotnet-sdk\dotnet.exe') { $Dotnet = 'D:\dotnet-sdk\dotnet.exe' } else { $Dotnet = 'dotnet' }
}
New-Item -ItemType Directory -Path (Split-Path -Parent $dst) -Force | Out-Null
# 备份工具不启动 Kestrel/调度；sqlite3_backup 在线一致性快照对 WAL 安全。
& $Dotnet $Dll --sqlite-backup $src $dst
if ($LASTEXITCODE -ne 0) { Write-Error "sqlite 在线备份失败（exit $LASTEXITCODE）"; exit $LASTEXITCODE }
& $Dotnet $Dll --sqlite-integrity $dst
if ($LASTEXITCODE -ne 0) { Write-Error "备份完整性校验失败（exit $LASTEXITCODE）"; exit $LASTEXITCODE }
$len = (Get-Item -LiteralPath $dst).Length
Write-Host ("[backup] OK {0} ({1:N0} bytes) → {2}" -f (Split-Path -Leaf $src), $len, $dst) -ForegroundColor Green
if ($Drill) {
    # 恢复演练（不触碰线上路径）：复制备份到临时目录 → 对副本做完整性检查 → 删除临时副本。
    $tmp = Join-Path ([IO.Path]::GetTempPath()) ("hn-restore-drill-" + [Guid]::NewGuid().ToString('N') + '.db')
    try {
        Copy-Item -LiteralPath $dst -Destination $tmp -Force
        & $Dotnet $Dll --sqlite-integrity $tmp
        if ($LASTEXITCODE -ne 0) { Write-Error '恢复演练：备份副本完整性校验失败'; exit $LASTEXITCODE }
        Write-Host "[drill] 恢复演练通过（副本可打开且 integrity_check=ok）：$tmp" -ForegroundColor Green
    } finally { Remove-Item -LiteralPath $tmp -Force -ErrorAction SilentlyContinue }
}
Write-Host @'
恢复步骤（人工、停服务窗口执行，仅模板）：
  1) systemctl stop hn-backend；确认无 hn-backend/Hn.Backend 进程。
  2) 把当前库连同 -wal/-shm 移到回滚目录（不要删）。
  3) 将已验证的备份复制为 DB 路径（同文件系统 mv 原子替换）；确认属主 hn-backend:hn-backend、0640。
  4) 不要复制旧库的 -wal/-shm 到新库旁边（会重放旧帧）；启动 systemctl start hn-backend。
  5) curl -fsS http://127.0.0.1:19388/healthz 与 /api/health；核对 /api/health 的 db.journal_mode=wal、schema_version。
'@
exit 0
