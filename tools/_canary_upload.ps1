# PRD V1.1 M5 远程金丝雀：上传 3 个 Archive.Agent 目录到测试服务器（UNC + 凭据）。
# 用法: powershell -NoProfile -ExecutionPolicy Bypass -File _canary_upload.ps1 -LocalWork <dir> -Server <ip>
param(
    [Parameter(Mandatory = $true)][string]$LocalWork,
    [string]$Server = "192.0.2.28"
)
$ErrorActionPreference = "Stop"
if (-not $env:SPM_CANARY_USERNAME -or -not $env:SPM_CANARY_PASSWORD) {
    throw 'Set SPM_CANARY_USERNAME and SPM_CANARY_PASSWORD before uploading.'
}
$cred = New-Object PSCredential($env:SPM_CANARY_USERNAME, (ConvertTo-SecureString $env:SPM_CANARY_PASSWORD -AsPlainText -Force))
$root = "\\$Server\deployee\archive-canary"
New-PSDrive -Name Canary -PSProvider FileSystem -Root $root -Credential $cred | Out-Null
try {
    foreach ($n in @("agent-a", "agent-b", "agent-c")) {
        New-Item -ItemType Directory -Force -Path "Canary:\$n" | Out-Null
        Copy-Item -Path (Join-Path $LocalWork "agent-$n\*") -Destination "Canary:\$n\" -Recurse -Force
        Write-Host "uploaded agent-$n"
    }
} finally {
    Remove-PSDrive Canary
}
