<#
.SYNOPSIS
只替换归档中心的 Monitoring.Api.dll（1MB 级增量），停站点 → 覆盖 → 起站点 → 自检。

.NOTES
  为什么要这么细：本机→目标机上行只有 ~0.2–0.7MB/s，整目录 47MB 要 3~4 分钟；
  改一行代码时只传 DLL 更快。in-process 托管下必须**先停站点**才能覆盖 DLL。
#>
[CmdletBinding()]
param(
    [string]$DropDir = 'C:\SharePointMonitoring\_drop\center-one',
    [string]$AppDir = 'C:\SharePointMonitoring\Api',
    [string]$AppPool = 'MonitoringCenterPool',
    [string]$SiteName = 'SharePointMonitoring',
    [int]$Port = 5000,
    [string]$LogFile = 'C:\SharePointMonitoring\tools\center-one.log'
)
$lines = New-Object System.Collections.Generic.List[string]
function Say([string]$t) { $lines.Add($t) | Out-Null; Write-Host $t }
function Probe([string]$u) {
    try { $r = Invoke-WebRequest $u -UseBasicParsing -TimeoutSec 30 -Headers @{ 'X-User' = 'CONTOSO\svc-monitoring' }; return 'HTTP ' + $r.StatusCode }
    catch { $resp = $_.Exception.Response; if ($resp) { return 'HTTP ' + [int]$resp.StatusCode }; return 'ERR ' + $_.Exception.Message }
}
try {
    Say "== 增量替换 DLL $(Get-Date -Format 'HH:mm:ss') =="
    Import-Module WebAdministration -ErrorAction Stop
    Stop-Website -Name $SiteName -ErrorAction SilentlyContinue
    Stop-WebAppPool -Name $AppPool -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 5
    foreach ($f in Get-ChildItem $DropDir -File) {
        Copy-Item $f.FullName (Join-Path $AppDir $f.Name) -Force
        Say ('  覆盖 ' + $f.Name + ' (' + [math]::Round($f.Length / 1KB) + ' KB)')
    }
    Start-WebAppPool -Name $AppPool -ErrorAction SilentlyContinue
    Start-Website -Name $SiteName
    Start-Sleep -Seconds 12
    Say ('  /health → ' + (Probe "http://localhost:$Port/health"))
} catch { Say ('!! ' + $_.Exception.Message) } finally { Say 'done'; $lines | Set-Content -LiteralPath $LogFile -Encoding UTF8 }
