#requires -Version 7.0
<#
.SYNOPSIS
    发布 Hn.Backend 到 linux-x64（仅本地构建产物；不连接任何服务器）。

.DESCRIPTION
    - 默认框架依赖（目标机需 .NET 10 ASP.NET Core Runtime）；-SelfContained 打自包含（体积约 +80MB）。
    - 固定 --self-contained 显式值（避免隐式随 RID 变化）；不启用单文件（便于 systemd 直接 dotnet Hn.Backend.dll）。
    - 构建 no-reuse，不驻留 MSBuild 节点；清除可能失效的本机 HTTP(S)_PROXY。
    - 输出：desktop_dotnet/artifacts/phase4/publish-linux-x64-{fx,sc}/ + publish-size.txt。

.EXAMPLE
    pwsh -NoProfile -File desktop_dotnet/deploy/publish-backend-linux.ps1
    pwsh -NoProfile -File desktop_dotnet/deploy/publish-backend-linux.ps1 -SelfContained
#>
[CmdletBinding()]
param(
    [switch]$SelfContained,
    [string]$Runtime = 'linux-x64',
    [string]$Configuration = 'Release',
    [string]$Output = ''
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$project = Join-Path $repo 'desktop_dotnet\src\Hn.Backend\Hn.Backend.csproj'
$sdkDotnet = 'D:\dotnet-sdk\dotnet.exe'
$dotnet = if (Test-Path $sdkDotnet) { $sdkDotnet } else { (Get-Command dotnet -ErrorAction Stop).Source }
if ([string]::IsNullOrWhiteSpace($Output)) {
    $mode = if ($SelfContained) { 'sc' } else { 'fx' }
    $Output = Join-Path $repo "desktop_dotnet\artifacts\phase4\publish-linux-x64-$mode"
} else {
    $Output = [IO.Path]::GetFullPath($Output)
}
if (Test-Path $Output) { Remove-Item -LiteralPath $Output -Recurse -Force }
New-Item -ItemType Directory -Path $Output -Force | Out-Null

$env:MSBUILDDISABLENODEREUSE = '1'
$env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
foreach ($name in 'HTTP_PROXY', 'HTTPS_PROXY', 'ALL_PROXY', 'http_proxy', 'https_proxy', 'all_proxy') { Remove-Item "Env:$name" -ErrorAction SilentlyContinue }

$selfValue = if ($SelfContained) { 'true' } else { 'false' }
Write-Host "[publish] $dotnet publish $project -c $Configuration -r $Runtime --self-contained $selfValue -> $Output" -ForegroundColor Cyan
& $dotnet publish $project -c $Configuration -r $Runtime --self-contained $selfValue -o $Output --nologo -nodeReuse:false `
    -p:PublishSingleFile=false -p:DebugType=None -p:DebugSymbols=false -p:GenerateDocumentationFile=false 2>&1 | ForEach-Object { $_ }
if ($LASTEXITCODE -ne 0) {
    Write-Error "publish 失败（exit $LASTEXITCODE）。若为离线环境缺少 linux runtime pack，请在有 NuGet 缓存的构建机重试或改用 -SelfContained。"
    exit $LASTEXITCODE
}
$files = Get-ChildItem -LiteralPath $Output -Recurse -File
$total = ($files | Measure-Object -Property Length -Sum).Sum
$lines = [System.Collections.Generic.List[string]]::new()
$lines.Add("mode=$($(if ($SelfContained) {'self-contained'} else {'framework-dependent'})) runtime=$Runtime config=$Configuration")
$lines.Add(("files={0} total_bytes={1} total_mb={2:N2}" -f $files.Count, $total, ($total / 1MB)))
$lines.Add("top_files:")
foreach ($f in ($files | Sort-Object Length -Descending | Select-Object -First 12)) {
    $lines.Add(("  {0,10:N0}  {1}" -f $f.Length, $f.FullName.Substring($Output.Length + 1)))
}
$lines | Set-Content -LiteralPath (Join-Path $Output 'publish-size.txt') -Encoding utf8
$lines | ForEach-Object { Write-Host $_ }
Write-Host '[publish] 完成。仅本地产物；部署/切流见 docs/C#重构_Phase4_生产切流与回滚Runbook_2026-12-22.md。' -ForegroundColor Green
exit 0
