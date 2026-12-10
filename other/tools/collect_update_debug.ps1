# HN 打印工具 · 更新失败排查包（在出问题的那台 Windows 上运行，普通用户即可）
# 产物：桌面\HN更新排查_<主机名>_<时间>.zip（不含任何 token / 密码）
param([string]$OutDir = "")

$ErrorActionPreference = "Continue"
$stamp = Get-Date -Format "yyyyMMdd_HHmmss"
$hostName = $env:COMPUTERNAME
$work = Join-Path $env:TEMP ("hn_update_debug_" + $stamp)
New-Item -ItemType Directory -Force -Path $work | Out-Null

$appDataDir = Join-Path $env:APPDATA "HN打印工具"
$localAppDataDir = Join-Path $env:LOCALAPPDATA "HN打印工具"

function Add-Text([string]$name, [string]$text) {
    try { Set-Content -Path (Join-Path $work $name) -Value $text -Encoding UTF8 } catch {}
}

# ── 1. 系统与时间 ─────────────────────────────────────────────
$info = @()
$info += "采集时间      : $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss zzz')"
$info += "主机名        : $hostName"
$info += "当前用户      : $env:USERNAME"
$info += "Windows       : $((Get-CimInstance Win32_OperatingSystem).Caption) $((Get-CimInstance Win32_OperatingSystem).Version)"
$info += "PowerShell    : $($PSVersionTable.PSVersion)"
$info += "时区          : $((Get-TimeZone).Id) / UTC$(if ((Get-TimeZone).BaseUtcOffset.TotalHours -ge 0) {'+'} else {''})$((Get-TimeZone).BaseUtcOffset.TotalHours)"
try {
    $w32 = w32tm /query /status 2>&1 | Out-String
    $info += "--- w32tm /query /status ---"
    $info += $w32.Trim()
} catch {}
try {
    $ipinfo = Get-NetIPConfiguration | Where-Object { $_.IPv4DefaultGateway } | ForEach-Object {
        "网卡 $($_.InterfaceAlias)  IP $($_.IPv4Address.IPAddress)  网关 $($_.IPv4DefaultGateway.NextHop)"
    }
    $info += "--- 网络 ---"
    $info += $ipinfo
} catch {}
Add-Text "01_system.txt" ($info -join "`r`n")

# ── 2. 客户端版本与安装位置 ───────────────────────────────────
$ver = @()
foreach ($dir in @("$env:ProgramFiles\h_n printer", "${env:ProgramFiles(x86)}\h_n printer")) {
    if (Test-Path $dir) {
        $ver += "目录: $dir"
        Get-ChildItem $dir -Filter *.exe -ErrorAction SilentlyContinue | ForEach-Object {
            $ver += ("  {0}  v{1}  修改 {2}" -f $_.Name, $_.VersionInfo.FileVersion, $_.LastWriteTime)
        }
    } else { $ver += "不存在: $dir" }
}
$ver += ""
$ver += "--- 最近日志里出现的版本号 ---"
$logDir = Join-Path $appDataDir "logs"
if (Test-Path $logDir) {
    Get-ChildItem $logDir -Filter *.log | Sort-Object LastWriteTime -Descending | Select-Object -First 1 |
        ForEach-Object {
            Select-String -Path $_.FullName -Pattern 'agent-api\] 已启动|APP_VERSION' -Encoding UTF8 |
                Select-Object -Last 3 | ForEach-Object { $ver += ("  " + $_.Line) }
        }
}
Add-Text "02_version.txt" ($ver -join "`r`n")

# ── 3. 日志（只带最近 3 天，原样复制）────────────────────────
if (Test-Path $logDir) {
    $logsOut = Join-Path $work "logs"
    New-Item -ItemType Directory -Force -Path $logsOut | Out-Null
    # 只带按天日志（YYYY-MM-DD.log）与旧版 local_tool.log；crash_faulthandler.log 等
    # 可能是几百 MB，且与更新问题无关，不采集。
    Get-ChildItem $logDir -Filter *.log |
        Where-Object { $_.Name -match '^\d{4}-\d{2}-\d{2}\.log$' -or $_.Name -eq 'local_tool.log' } |
        Sort-Object LastWriteTime -Descending | Select-Object -First 3 |
        ForEach-Object {
            if ($_.Length -le 20MB) { Copy-Item $_.FullName $logsOut -Force }
            else {
                $tail = Get-Content $_.FullName -Tail 20000 -Encoding UTF8
                Set-Content -Path (Join-Path $logsOut $_.Name) -Value $tail -Encoding UTF8
            }
        }
}

# ── 4. 更新目录（ready / previous / .part / update.cmd）───────
$updOut = Join-Path $work "updates_dir.txt"
$updRoot = Join-Path $localAppDataDir "updates"
$lines = @("更新目录: $updRoot", "")
if (Test-Path $updRoot) {
    Get-ChildItem $updRoot -Recurse -Force -ErrorAction SilentlyContinue | ForEach-Object {
        $size = if ($_.PSIsContainer) { "<DIR>" } else { $_.Length }
        $lines += ("{0}`t{1}`t{2}" -f $_.FullName.Substring($updRoot.Length).TrimStart('\'), $size, $_.LastWriteTime)
    }
    $note = Join-Path $updRoot "ROLLBACK_README.txt"
    if (Test-Path $note) {
        $lines += ""
        $lines += "--- ROLLBACK_README.txt ---"
        $lines += (Get-Content $note -Encoding UTF8 -Raw)
    }
} else { $lines += "（更新目录不存在：从未下载过安装包）" }
Add-Text "03_updates_dir.txt" ($lines -join "`r`n")

# ── 5. 配置（只取非敏感字段，绝不带 token）───────────────────
$cfgPath = Join-Path $appDataDir "print_config.json"
$cfgLines = @("配置文件: $cfgPath", "")
if (Test-Path $cfgPath) {
    try {
        $cfg = Get-Content $cfgPath -Raw -Encoding UTF8 | ConvertFrom-Json
        foreach ($k in @("printer_name", "duplex_mode", "render_dpi", "cloud_enabled", "cloud_api_url",
                         "cloud_ws_url", "cloud_take_orders", "cloud_owner_name", "paper_size")) {
            if ($null -ne $cfg.$k) { $cfgLines += ("{0} = {1}" -f $k, $cfg.$k) }
        }
        $cfgLines += "cloud_device_token 是否存在 = $([bool]$cfg.cloud_device_token)（内容不采集）"
        $cfgLines += "cloud_token 是否存在 = $([bool]$cfg.cloud_token)（内容不采集）"
    } catch { $cfgLines += "解析失败: $($_.Exception.Message)" }
} else { $cfgLines += "（没有 print_config.json）" }
$hwid = Join-Path $appDataDir ".hwid"
if (Test-Path $hwid) {
    $cfgLines += ""
    $cfgLines += "设备标识 .hwid（匿名，仅主机名+随机串）: $((Get-Content $hwid -Raw).Trim())"
}
Add-Text "04_config_safe.txt" ($cfgLines -join "`r`n")

# ── 6. 网络探测（只读 HEAD / 清单 GET，不下载安装包）─────────
$net = @()
try {
    $dns = Resolve-DnsName hn-space.cn -ErrorAction Stop | Where-Object { $_.IPAddress } |
        Select-Object -First 3 | ForEach-Object { $_.IPAddress }
    $net += "DNS hn-space.cn -> $($dns -join ', ')"
} catch { $net += "DNS 解析失败: $($_.Exception.Message)" }
try {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $r = Invoke-WebRequest -Uri "https://hn-space.cn/updates/update.json" -UseBasicParsing -TimeoutSec 20
    $sw.Stop()
    $net += "清单 GET: HTTP $($r.StatusCode), $($r.RawContentLength) 字节, $([math]::Round($sw.Elapsed.TotalMilliseconds)) ms"
    $net += "服务器 Date 头: $($r.Headers['Date'])"
    $net += "本机时间     : $((Get-Date).ToUniversalTime().ToString('r'))"
    $net += "--- 清单内容 ---"
    $text = $r.Content
    try {
        if ($r.RawContentStream) {
            $r.RawContentStream.Position = 0
            $bytes = New-Object byte[] $r.RawContentStream.Length
            $null = $r.RawContentStream.Read($bytes, 0, $bytes.Length)
            $text = [Text.Encoding]::UTF8.GetString($bytes)
        }
    } catch {}
    $net += $text
} catch { $net += "清单 GET 失败: $($_.Exception.Message)" }
try {
    $u = "https://hn-printer-updates-1324480550.cos.ap-guangzhou.myqcloud.com/h_n-printer_setup_4.9.0.exe"
    $r2 = Invoke-WebRequest -Uri $u -Method Head -UseBasicParsing -TimeoutSec 20
    $net += "COS 安装包 HEAD: HTTP $($r2.StatusCode)（200/206 才正常；403 说明桶已私有，不是本机网络问题）"
} catch {
    $code = ""
    if ($_.Exception.Response) { $code = [int]$_.Exception.Response.StatusCode }
    $net += "COS 安装包 HEAD: 失败 HTTP $code（403 属预期：桶是私有的）"
}
Add-Text "05_network.txt" ($net -join "`r`n")

# ── 打包 ──────────────────────────────────────────────────────
if (-not $OutDir) {
    $desktop = [Environment]::GetFolderPath("Desktop")
    if (-not $desktop) { $desktop = $env:TEMP }
    $OutDir = $desktop
}
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$zip = Join-Path $OutDir ("HN更新排查_{0}_{1}.zip" -f $hostName, $stamp)
try {
    Compress-Archive -Path (Join-Path $work "*") -DestinationPath $zip -Force
    $hash = (Get-FileHash $zip -Algorithm SHA256).Hash
    Write-Host ""
    Write-Host "✓ 已打包: $zip" -ForegroundColor Green
    Write-Host "  SHA256: $hash"
    Write-Host "  大小  : $([math]::Round((Get-Item $zip).Length / 1KB, 1)) KB"
} catch {
    Write-Host "打包失败: $($_.Exception.Message)" -ForegroundColor Red
    Write-Host "原始文件保留在: $work"
}
