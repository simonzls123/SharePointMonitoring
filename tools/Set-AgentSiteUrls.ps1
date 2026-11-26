<#
.SYNOPSIS
把归档 Agent / 访问采集器的站点 URL 改成新地址并重启服务（VM 改 IP 后必做）。

.DESCRIPTION
现场事故（2026-09-22）：第二台农场 IP 从 192.0.2.1 → 192.0.2.4，
SP 自己把 Web 应用地址改成了新 IP，但 Agent 配置里还是老 URL →
  · 心跳上报的 archive_agent_site 仍是老地址（中心按老地址存台账）；
  · SOM 复核/归档/还原按老地址打开网站集 → "找不到 … 的 SPSite 对象"，任务全废。

本脚本：改配置 JSON（ArchiveAgent\*.config.json 的 SiteUrls/SiteUrl + AccessCollector 配置）
→ 重启相关服务 → 回读配置确认。

.EXAMPLE
.\Set-AgentSiteUrls.ps1 -OldUrl http://192.0.2.1 -NewUrl http://192.0.2.4
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$OldUrl,
    [Parameter(Mandatory = $true)][string]$NewUrl,
    [string]$AgentDir = 'C:\SharePointMonitoring\ArchiveAgent',
    [string]$AccessCollectorDir = 'C:\SharePointMonitoring\AccessCollector',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\set-agent-site-urls.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value ("[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m) -Encoding UTF8 } catch { }
}
try { Set-Content -LiteralPath $LogPath -Value ("# set agent site urls " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8 } catch { }

$old = $OldUrl.TrimEnd('/'); $new = $NewUrl.TrimEnd('/')

function Fix-Config([string]$path) {
    if (-not (Test-Path -LiteralPath $path)) { W ('  跳过（不存在）：' + $path); return }
    $before = Get-Content -LiteralPath $path -Raw -Encoding UTF8
    if ($before -notmatch [regex]::Escape($old)) { W ('  无需修改：' + $path); return }
    $after = $before -replace [regex]::Escape($old), $new
    Copy-Item -LiteralPath $path -Destination ($path + '.bak-url-' + (Get-Date -Format 'yyyyMMddHHmmss')) -Force
    [System.IO.File]::WriteAllText($path, $after, (New-Object System.Text.UTF8Encoding($false)))
    W ('  已更新：' + $path)
}

W '== 1) 修改配置 =='
foreach ($f in (Get-ChildItem -LiteralPath $AgentDir -Filter '*.config.json' -File -ErrorAction SilentlyContinue)) { Fix-Config $f.FullName }
Fix-Config (Join-Path $AccessCollectorDir 'accesscollector.config.json')

W ''
W '== 2) 重启相关服务 =='
$svcNames = @('MonitoringAgent', 'ArchiveAgent', 'SharePointMonitoringArchiveAgent', 'SqlCollector', 'MonitoringWorker', 'AccessCollector')
$found = @()
foreach ($s in (Get-Service -ErrorAction SilentlyContinue)) {
    if ($s.Name -match 'Archive|Monitoring|Collector|Agent' -and $s.DisplayName -match 'Archive|Monitoring|Collector|Agent') { $found += $s }
}
foreach ($s in $found) {
    try {
        if ($s.Status -eq 'Running') { Restart-Service -Name $s.Name -Force -ErrorAction Stop; W ('  已重启 ' + $s.Name); Start-Sleep -Seconds 3 }
        else { W ('  跳过（未运行）' + $s.Name) }
    } catch { W ('  重启失败 ' + $s.Name + '：' + $_.Exception.Message) }
}

W ''
W '== 3) 回读配置 =='
foreach ($f in (Get-ChildItem -LiteralPath $AgentDir -Filter '*.config.json' -File -ErrorAction SilentlyContinue)) {
    $c = Get-Content -LiteralPath $f.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
    W ('  ' + $f.Name + ' AgentId=' + $c.AgentId + ' SiteUrls=' + (@($c.SiteUrls) -join ', '))
}
$accCfg = Join-Path $AccessCollectorDir 'accesscollector.config.json'
if (Test-Path -LiteralPath $accCfg) {
    $c = Get-Content -LiteralPath $accCfg -Raw -Encoding UTF8 | ConvertFrom-Json
    W ('  accesscollector.config.json CollectorId=' + $c.CollectorId + ' SiteUrls=' + (@($c.SiteUrls) -join ', '))
}
W ''
W '== 4) 服务状态 =='
foreach ($s in $found) { W ('  {0,-38} {1,-9} {2}' -f $s.Name, (Get-Service -Name $s.Name).Status, (Get-Service -Name $s.Name).StartType) }

W 'set-agent-site-urls-done'
