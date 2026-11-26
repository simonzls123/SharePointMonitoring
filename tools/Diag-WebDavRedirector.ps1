<#
.SYNOPSIS
检查/启用 Windows WebDAV 重定向器（WebClient 服务），用于 A14"图形化 WebDAV 打开"现场验证。

.DESCRIPTION
默认只诊断（不改动）：打印功能安装状态、WebClient 服务状态、以及启用命令。
加 -Enable 才执行安装并启动服务（需要管理员权限；WebDAV 重定向器通常不需要重启）。
#>
[CmdletBinding()]
param(
    [switch]$Enable,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-webdav.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m
    Write-Host $line
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}

W "=== WebDAV 重定向器 / WebClient ==="
$feat = Get-WindowsFeature -Name WebDAV-Redirector -ErrorAction SilentlyContinue
if ($feat) {
    W ("功能 WebDAV-Redirector：Installed={0} InstallState={1}" -f $feat.Installed, $feat.InstallState)
} else {
    W "Get-WindowsFeature 无 WebDAV-Redirector（可能是客户端 SKU 或功能名不同）"
}
$svc = Get-Service -Name WebClient -ErrorAction SilentlyContinue
if ($svc) {
    W ("服务 WebClient：Status={0} StartType={1}" -f $svc.Status, $svc.StartType)
} else {
    W "服务 WebClient 不存在"
}
W ("WebClient 驱动文件存在：{0}" -f (Test-Path "$env:SystemRoot\System32\drivers\mrxdav.sys"))
W ("davclnt.dll 存在：{0}" -f (Test-Path "$env:SystemRoot\System32\davclnt.dll"))

if ($Enable) {
    W "=== 启用（-Enable）==="
    if ($feat -and -not $feat.Installed) {
        $r = Install-WindowsFeature -Name WebDAV-Redirector -ErrorAction Continue
        W ("Install-WindowsFeature Success={0} RestartNeeded={1}" -f $r.Success, $r.RestartNeeded)
    }
    Set-Service -Name WebClient -StartupType Automatic -ErrorAction Continue
    Start-Service -Name WebClient -ErrorAction Continue
    $svc2 = Get-Service -Name WebClient -ErrorAction SilentlyContinue
    W ("服务 WebClient 现在：Status={0} StartType={1}" -f $svc2.Status, $svc2.StartType)
}
W "diag-webdav-done"
