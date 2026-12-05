# 安装仓库级 Git 钩子（pre-commit / commit-msg）
# 用法：powershell -ExecutionPolicy Bypass -File other/tools/install_git_hooks.ps1
$ErrorActionPreference = "Stop"

$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
git -C $root config core.hooksPath .githooks
if ($LASTEXITCODE -ne 0) { throw "git config core.hooksPath 失败" }

Write-Host "已设置 core.hooksPath=.githooks（仓库：$root）"
Write-Host "自检：python other/tests/verify_repo_redaction.py --self-test"
Write-Host "负向自检：暂存一个含假 IP 的临时文件，git commit 应被拒绝"
Write-Host "注意：钩子只防本机误提交；CI/服务器端仍应跑同一脚本。"
