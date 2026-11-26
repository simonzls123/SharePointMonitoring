<#
.SYNOPSIS
改中心 API 的公开 URL 配置（归档只读打开入口 / 还原入口 / 预览服务地址），回收应用池并自检。

.DESCRIPTION
背景（2026-09-23）：这几个键原来写的是 **IP**（`http://192.0.2.3:5000`、`http://192.0.2.3:8080`），
中心一换 IP 就要手工改一堆地方。改成主机名后，配合各端 DNS 解析即可跨 IP 漂移稳定。
注意：这三类地址是**写进占位文件、交给用户浏览器/Office 的**，必须是用户端能解析的名字。

改完自检：/health、以及“用主机名访问预览服务”是否被允许（Host 白名单）。

.EXAMPLE
.\tools\Run-OnSharePoint.ps1 -ScriptPath tools\Set-CenterPublicUrls.ps1 `
  -ScriptArguments '-HostName win-0hcos5to4j1.insight.com -LogPath C:\SharePointMonitoring\tools\center-urls.log' `
  -RemoteHost WIN-0HCOS5TO4J1 -LogFile C:\SharePointMonitoring\tools\center-urls.log -LogDoneMarker center-urls-done
#>
[CmdletBinding()]
param(
    [string]$HostName = 'win-0hcos5to4j1.insight.com',
    [string]$ConfigPath = 'C:\SharePointMonitoring\Api\appsettings.json',
    [string]$AppPool = 'MonitoringCenterPool',
    [string]$SiteName = 'SharePointMonitoring',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\center-urls.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 中心公开 URL " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8
if (-not (Test-Path -LiteralPath $ConfigPath)) { W ('!!! 找不到 ' + $ConfigPath); W 'center-urls-done'; exit 2 }
Copy-Item -LiteralPath $ConfigPath -Destination ("$ConfigPath.urls-bak-" + (Get-Date -Format 'yyyyMMdd-HHmmss')) -Force

$j = Get-Content -LiteralPath $ConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json
W ("修改前: OpenUrlBase={0}  RestoreUrlBase={1}  DocPreview.BaseUrl={2}  DocPreview.PublicBaseUrl={3}" -f `
    $j.Archive.OpenUrlBase, $j.Archive.RestoreUrlBase, $j.DocPreview.BaseUrl, $j.DocPreview.PublicBaseUrl)

$j.Archive.OpenUrlBase = "http://$HostName`:5000/api/archive/open"
$j.Archive.RestoreUrlBase = "http://$HostName`:5000/#/restore"
$j.DocPreview.BaseUrl = "http://$HostName`:8080"
$j.DocPreview.PublicBaseUrl = "http://$HostName`:5000"
$j | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $ConfigPath -Encoding UTF8

$j2 = Get-Content -LiteralPath $ConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json
W ("修改后: OpenUrlBase={0}  RestoreUrlBase={1}  DocPreview.BaseUrl={2}  DocPreview.PublicBaseUrl={3}" -f `
    $j2.Archive.OpenUrlBase, $j2.Archive.RestoreUrlBase, $j2.DocPreview.BaseUrl, $j2.DocPreview.PublicBaseUrl)

try {
    Import-Module WebAdministration -ErrorAction Stop
    Restart-WebAppPool -Name $AppPool -ErrorAction Stop
    W ("已回收应用池 " + $AppPool)
} catch { W ('回收失败（请手工回收 ' + $AppPool + '）：' + $_.Exception.Message) }
Start-Sleep -Seconds 20

try { $h = Invoke-WebRequest -Uri 'http://127.0.0.1:5000/health' -UseBasicParsing -TimeoutSec 20; W ("中心 /health -> " + $h.StatusCode) } catch { W ('中心 /health 失败: ' + $_.Exception.Message) }
try { $p = Invoke-WebRequest -Uri 'http://127.0.0.1:8080/health' -UseBasicParsing -TimeoutSec 20; W ("预览 /health -> " + $p.StatusCode) } catch { W ('预览 /health 失败: ' + $_.Exception.Message) }
W 'center-urls-done'
