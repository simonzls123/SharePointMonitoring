<#
.SYNOPSIS
给独立预览服务（DocPreview）的 Host 白名单加/减主机名，并回收站点（防 DNS rebinding 白名单维护）。

.DESCRIPTION
背景（2026-09-23）：预览服务用 `Preview.AllowedHosts` 校验 HTTP Host（防 DNS rebinding）。
要让中心/农场改用**主机名**访问预览服务（而不是写死 IP），必须先把主机名加进白名单，
否则形如 `Host: win-0hcos5to4j1.insight.com` 的调用会被拒。

.EXAMPLE
.\tools\Run-OnSharePoint.ps1 -ScriptPath tools\Set-DocPreviewAllowedHosts.ps1 `
  -ScriptArguments '-AddHosts win-0hcos5to4j1.insight.com,win-0hcos5to4j1 -LogPath C:\SharePointMonitoring\tools\dp-hosts.log' `
  -RemoteHost WIN-0HCOS5TO4J1 -LogFile C:\SharePointMonitoring\tools\dp-hosts.log -LogDoneMarker dp-hosts-done
#>
[CmdletBinding()]
param(
    [string]$ConfigPath = 'C:\WebApps\DocPreview\appsettings.json',
    [string]$AddHosts = '',
    [string]$RemoveHosts = '',
    [string]$SiteName = 'DocPreview',
    [string]$AppPool = 'DocPreviewPool',
    [switch]$NoRecycle,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\dp-hosts.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# DocPreview 白名单 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8
if (-not (Test-Path -LiteralPath $ConfigPath)) { W ('!!! 找不到 ' + $ConfigPath); W 'dp-hosts-done'; exit 2 }

Copy-Item -LiteralPath $ConfigPath -Destination ("$ConfigPath.hosts-bak-" + (Get-Date -Format 'yyyyMMdd-HHmmss')) -Force
$j = Get-Content -LiteralPath $ConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json
$cur = @()
if ($j.Preview.AllowedHosts) { $cur = @($j.Preview.AllowedHosts) }
W ("现有白名单: " + ($cur -join ', '))

$add = @(foreach ($p in ([string]$AddHosts -split '[,;]')) { $v = $p.Trim().Trim('"'); if ($v) { $v } })
$rem = @(foreach ($p in ([string]$RemoveHosts -split '[,;]')) { $v = $p.Trim().Trim('"'); if ($v) { $v } })
$new = @($cur | Where-Object { $rem -notcontains $_ })
foreach ($h in $add) { if ($new -notcontains $h) { $new += $h; W ("  + " + $h) } }
foreach ($h in $rem) { if ($cur -contains $h) { W ("  - " + $h) } }

$j.Preview.AllowedHosts = $new
$j | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $ConfigPath -Encoding UTF8
W ("新白名单: " + ($new -join ', '))

if (-not $NoRecycle) {
    try {
        Import-Module WebAdministration -ErrorAction Stop
        Restart-WebAppPool -Name $AppPool -ErrorAction Stop
        W ("已回收应用池 " + $AppPool)
    } catch {
        W ("回收应用池失败，尝试重启站点：" + $_.Exception.Message)
        try { Stop-Website -Name $SiteName -ErrorAction SilentlyContinue; Start-Sleep -Seconds 2; Start-Website -Name $SiteName } catch { W ('站点重启也失败：' + $_.Exception.Message) }
    }
    Start-Sleep -Seconds 8
}
try {
    $h = Invoke-WebRequest -Uri 'http://127.0.0.1:8080/health' -UseBasicParsing -TimeoutSec 15
    W ("健康检查: " + $h.StatusCode + " " + ($h.Content -replace '\s+', ' ').Substring(0, [Math]::Min(120, ($h.Content -replace '\s+', ' ').Length)))
} catch { W ('健康检查失败: ' + $_.Exception.Message) }
W 'dp-hosts-done'
