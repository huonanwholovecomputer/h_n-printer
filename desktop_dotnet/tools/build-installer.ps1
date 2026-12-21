#requires -Version 7.0
<#
.SYNOPSIS
  W5 方案 A：发布 C# 桌面版并（在有 ISCC.exe 时）编译 Inno Setup 安装包；未安装 ISCC 时仅完成独立发布+产物自检并明确报告待编译。
.DESCRIPTION
  只读对齐 local_print_tool/build_installer.py 与 installer/HN打印工具.iss 的发布/排除语义，不修改 Python 文件、不触碰真实 %APPDATA%，
  不下载/替换 update.json、不发布到服务器。
#>
[CmdletBinding()]
param(
    [string]$Version = '',
    [string]$Configuration = 'Release',
    [string]$Runtime = 'win-x64',
    [string]$PublishDir = '',
    [string]$OutputDir = '',
    [string]$IsccPath = '',
    [switch]$SkipPublish,
    [switch]$FrameworkDependent,
    [switch]$RequireIscc,
    [string]$SignTool = '',
    [string]$SignCertificate = '',
    [string]$TimestampUrl = 'http://timestamp.digicert.com',
    [string]$SignPasswordEnv = 'HN_SIGN_CERT_PASSWORD'
)
$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$desktopRoot = Join-Path $repoRoot 'desktop_dotnet'
$project = Join-Path $desktopRoot 'src\Hn.Desktop\Hn.Desktop.csproj'
$iss = Join-Path $desktopRoot 'installer\HN打印工具.iss'
if (-not $PublishDir) { $PublishDir = Join-Path $desktopRoot 'artifacts\installer\publish' }
if (-not $OutputDir) { $OutputDir = Join-Path $desktopRoot 'artifacts\installer\dist' }
$PublishDir = [IO.Path]::GetFullPath($PublishDir)
$OutputDir = [IO.Path]::GetFullPath($OutputDir)
if (-not $Version) {
    $versionFile = Join-Path $desktopRoot 'version.txt'
    if (-not (Test-Path -LiteralPath $versionFile -PathType Leaf)) { throw "缺少版本源：$versionFile" }
    $Version = (Get-Content -Raw -Encoding UTF8 $versionFile).Trim()
    if (-not $Version) { throw "版本源为空：$versionFile" }
}
if ($Version -notmatch '^\d+\.\d+\.\d+([._-][0-9A-Za-z.-]+)?$') { throw "Version 格式非法：$Version" }

function Write-Step([string]$text) { Write-Host "[build-installer] $text" }

function Get-NormalizedRelative([string]$root, [string]$path) {
    return [IO.Path]::GetRelativePath($root, $path).Replace('\', '/')
}

# 与 other/tests/verify_installer_excludes.py 对齐的用户数据全集（%APPDATA%\HN打印工具 下条目 + 旧版遗留）。
$forbiddenUserFiles = @(
    'print_config.json', 'print_config.json.bak', 'theme_settings.json', 'theme_settings.json.bak',
    'user_bindings.json', 'printer-local.db', '.processed_tasks.json', 'print_data.json',
    'printer_profiles.json', '.client_id', 'agent_api.json',
    'finance/print_data.json', 'finance/finance_hmac.key', 'finance/print_data.json.hmac', 'finance/print_data.json.sealed'
)
$forbiddenUserDirs = @('logs', 'pdf_cache', 'file_cache', 'duplex_stack', 'updates', '.git', '.agents', 'tests', 'other', 'local_print_tool', 'docs', '__pycache__')
$forbiddenPatterns = @('*.py', '*.pyc', '*.pyd', '*.cs', '*.csproj', '*.sln', '*.hmac', '*.sealed', '*.pdf', '*.pfx', '*.pvk', '*.key', '*.snk', '*.pem', '*.log', '*.tmp', '*.bak', '*.pdb')
$forbiddenNames = @('python.exe', 'pythonw.exe', 'python3.dll', 'python310.dll', 'python311.dll', 'python312.dll', 'python313.dll', 'engine_cli.py', 'sumatrapdf.exe', 'sumatrapdfprefs.dat', 'testhost.exe', 'xunit.console.exe')
$localToolArtifacts = @('print_data.example.json') # 明确允许的模板（不是用户数据）

function Test-PublishTree([string]$Root) {
    $issues = New-Object System.Collections.Generic.List[string]
    $files = @(Get-ChildItem -LiteralPath $Root -Recurse -Force -File)
    $dirs = @(Get-ChildItem -LiteralPath $Root -Recurse -Force -Directory)
    foreach ($f in $files) {
        $rel = Get-NormalizedRelative $Root $f.FullName
        $leaf = $f.Name
        $segs = $rel.Split('/')
        if ($forbiddenUserFiles -contains $rel -or ($segs.Count -eq 1 -and ($forbiddenUserFiles -contains $leaf))) { $issues.Add("user-data:$rel") }
        if ($forbiddenNames -contains $leaf.ToLowerInvariant()) { $issues.Add("forbidden-runtime:$rel") }
        if ($leaf -match '^python\d+(\.\d+)?\.dll$' -or $leaf -match '^TestRun|^testhost|\.Tests\.dll$') { $issues.Add("forbidden-runtime-or-test:$rel") }
        foreach ($pat in $forbiddenPatterns) { if ($f.Name -like $pat) { $issues.Add("forbidden-pattern($pat):$rel") } }
        # DPAPI/finance 运行时密钥与数据只应位于用户数据目录，不随安装包分发
        if ($rel -match '^finance/(print_data\.json|finance_hmac\.key|.*\.(hmac|sealed))$') { $issues.Add("finance-user-data:$rel") }
    }
    foreach ($d in $dirs) {
        $rel = Get-NormalizedRelative $Root $d.FullName
        $segs = $rel.Split('/')
        if ($segs[0] -in $forbiddenUserDirs -or $d.Name -in @('__pycache__', '.git')) { $issues.Add("forbidden-dir:$rel") }
    }
    $required = @('Hn.Desktop.exe', 'Hn.Desktop.dll', 'Hn.Desktop.runtimeconfig.json', 'pdfium.dll', 'finance/settlement.html', 'finance/chart.umd.min.js')
    foreach ($r in $required) { if (-not (Test-Path -LiteralPath (Join-Path $Root ($r.Replace('/', '\'))) -PathType Leaf)) { $issues.Add("missing-required:$r") } }
    foreach ($asset in @('settlement.html', 'chart.umd.min.js')) {
        $built = Join-Path $Root "finance\$asset"
        $source = if ($asset -eq 'settlement.html') { Join-Path $repoRoot 'desktop_dotnet\src\Hn.Desktop\Static\finance\settlement.html' } else { Join-Path $repoRoot "local_print_tool\finance\$asset" }
        if ((Test-Path $built) -and (Test-Path $source)) {
            $hb = (Get-FileHash -Algorithm SHA256 -LiteralPath $built).Hash
            $hs = (Get-FileHash -Algorithm SHA256 -LiteralPath $source).Hash
            if ($hb -ne $hs) { $issues.Add("static-asset-hash-mismatch:$asset") }
        }
    }
    # 不携带 .dotnet 运行时以外的 Python 标志文件；自包含发布应包含核心运行时或明确 framework-dependent（由脚本自身决定）
    return $issues.ToArray()
}

Write-Step "repo=$repoRoot version=$Version runtime=$Runtime configuration=$Configuration"
if (-not $SkipPublish) {
    if (Test-Path $PublishDir) { Remove-Item -LiteralPath $PublishDir -Recurse -Force }
    New-Item -ItemType Directory -Force -Path (Split-Path $PublishDir) | Out-Null
    $selfContained = if ($FrameworkDependent) { 'false' } else { 'true' }
    Write-Step "dotnet publish (self-contained=$selfContained) → $PublishDir"
    & dotnet publish $project -c $Configuration -r $Runtime "--self-contained=$selfContained" -p:PublishSingleFile=false -p:DebugType=None -p:DebugSymbols=false -p:Version=$Version -o $PublishDir
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败（exit $LASTEXITCODE）" }
} else {
    Write-Step "SkipPublish：复用现有发布目录 $PublishDir"
}
if (-not (Test-Path -LiteralPath $PublishDir -PathType Container)) { throw "发布目录不存在：$PublishDir" }
# 发布目录内符号文件不进入安装包（也清理以防泄漏本机源码路径）
Get-ChildItem -LiteralPath $PublishDir -Filter '*.pdb' -Recurse -File -ErrorAction SilentlyContinue | Remove-Item -Force
$issues = @(Test-PublishTree $PublishDir)
if ($issues.Count -gt 0) {
    $issues | ForEach-Object { Write-Host "SELF-CHECK FAIL $_" }
    throw "发布产物排除自检失败：$($issues.Count) 项"
}
$fileCount = @(Get-ChildItem -LiteralPath $PublishDir -Recurse -File).Count
$totalBytes = (@(Get-ChildItem -LiteralPath $PublishDir -Recurse -File) | Measure-Object Length -Sum).Sum
Write-Step "发布产物排除自检 PASS（$fileCount 文件 / $totalBytes 字节；无 Python 运行时、无用户数据、无源码/测试/私钥；pdfium.dll 与 finance 静态资产齐备）"

# 可选 signtool：默认不签名；显式提供时严格校验路径，失败即报错（绝不伪造签名/通过）
$signed = $false
if ($SignTool -or $SignCertificate) {
    if (-not $SignTool -or -not $SignCertificate) { throw "代码签名需要同时提供 -SignTool 与 -SignCertificate（或都不提供）" }
    if (-not (Test-Path -LiteralPath $SignTool -PathType Leaf)) { throw "SignTool 不存在：$SignTool" }
    if (-not (Test-Path -LiteralPath $SignCertificate -PathType Leaf)) { throw "签名证书不存在：$SignCertificate" }
    Write-Step "已提供代码签名参数（在 ISCC 产物生成后执行；证书密码从环境变量 $SignPasswordEnv 读取，不打印）"
}

$isccCandidates = @()
if ($IsccPath) { $isccCandidates += $IsccPath }
$cmd = Get-Command ISCC.exe -ErrorAction SilentlyContinue
if ($cmd) { $isccCandidates += $cmd.Source }
foreach ($root in @($env:ProgramFiles, ${env:ProgramFiles(x86)}, (Join-Path $env:LOCALAPPDATA 'Programs'))) {
    if ($root) { foreach ($v in @('Inno Setup 7','Inno Setup 6','Inno Setup 5')) { $isccCandidates += (Join-Path $root "$v\ISCC.exe") } }
}
$resolvedIscc = $isccCandidates | Where-Object { $_ -and (Test-Path -LiteralPath $_ -PathType Leaf) } | Select-Object -First 1
$status = if ($resolvedIscc) { 'READY_TO_COMPILE' } else { 'PENDING_ISCC' }
$installerPath = ''
$signStatus = 'UNSIGNED_MANUAL_ACTION_REQUIRED'
if ($resolvedIscc) {
    New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
    $expected = Join-Path $OutputDir "h_n-printer_setup_v$Version.exe"
    if (Test-Path -LiteralPath $expected) { Remove-Item -LiteralPath $expected -Force }
    Write-Step "ISCC=$resolvedIscc → $expected"
    & $resolvedIscc "/DMyAppVersion=$Version" "/DMyPublishDir=$PublishDir" "/DMyOutputDir=$OutputDir" $iss
    if ($LASTEXITCODE -ne 0) { throw "ISCC 编译失败（exit $LASTEXITCODE）" }
    if (-not (Test-Path -LiteralPath $expected -PathType Leaf)) { throw "ISCC 返回成功但未生成预期产物：$expected" }
    $installerPath = $expected
    $status = 'COMPILED'
    if ($SignTool -and $SignCertificate) {
        $signArgs = @('sign', '/fd', 'SHA256', '/tr', $TimestampUrl, '/td', 'SHA256', '/f', $SignCertificate)
        if (Test-Path Env:$SignPasswordEnv) { $signArgs += @('/p', [Environment]::GetEnvironmentVariable($SignPasswordEnv)) }
        $signArgs += $expected
        & $SignTool @signArgs
        if ($LASTEXITCODE -ne 0) { throw "signtool 签名失败（exit $LASTEXITCODE）" }
        $signed = $true
        $signStatus = 'SIGNED_BY_PROVIDED_TOOL'
        Write-Step "已调用 signtool 签名（仍需用 signtool verify /pa 与杀软人工实测确认）"
    }
} else {
    Write-Step "未找到 ISCC.exe（已探测 PATH 与 Program Files / LocalAppData 常见 Inno Setup 6/7 目录）→ 已完成发布目录构建与排除自检，安装包 .exe 待人工安装 Inno Setup 后编译（-IsccPath 可指定）"
    if ($RequireIscc) { throw "RequireIscc 已指定但未找到 ISCC.exe" }
}

$auditPath = Join-Path $desktopRoot 'artifacts\installer\installer-audit.json'
$manualPending = New-Object System.Collections.Generic.List[string]
if ($status -ne 'COMPILED') { $manualPending.Add('安装包 .exe 编译：需安装 Inno Setup（6 或 7）或提供 -IsccPath') }
if (-not ($SignTool -and $SignCertificate)) { $manualPending.Add('正式代码签名：需可信代码签名证书与 signtool 盖章/时间戳') }
$manualPending.Add('SmartScreen / 360 / 火绒杀软实测记录：需在目标机人工安装运行留痕，不得伪造')
$audit = [ordered]@{
    schema = 'hn.installer.audit.v1'
    version = $Version
    configuration = $Configuration
    runtime = $Runtime
    published_at = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss')
    publish_dir = $PublishDir
    file_count = $fileCount
    total_bytes = [int64]$totalBytes
    self_check = 'PASS'
    iscc = $resolvedIscc
    installer_status = $status
    installer_path = $installerPath
    installer_sha256 = if ($installerPath) { (Get-FileHash -Algorithm SHA256 -LiteralPath $installerPath).Hash.ToLowerInvariant() } else { '' }
    signing_status = $signStatus
    manual_pending = $manualPending.ToArray()
}
New-Item -ItemType Directory -Force -Path (Split-Path $auditPath) | Out-Null
$audit | ConvertTo-Json -Depth 5 | Set-Content -Encoding utf8 $auditPath
Write-Host "INSTALLER_STATUS=$status"
Write-Host "INSTALLER_PATH=$installerPath"
Write-Host "INSTALLER_AUDIT=$auditPath"
Write-Host "INSTALLER_SIGNING=$signStatus"
