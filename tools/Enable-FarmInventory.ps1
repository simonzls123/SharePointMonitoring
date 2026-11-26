<#
.SYNOPSIS
打开/驱动"农场盘点"源（容量风险数据生产者）：改配置 + 立即跑一轮 --inventory + 回读结果。

.DESCRIPTION
背景（2026-09-22）：中心库 `web_application` / `content_database` / `site_collection` /
`site_daily_snapshot` **只有 DbSeeder 种子**（sp.contoso.local + 5-31 假用量），
容量风险页/容量预警(rule 51/52)/站点风险评分的容量维度全是假数据。
Access.Collector 增加 SOM 盘点源（Web 应用 / 内容库 / 网站集用量），推中心 `/api/agents/inventory`。

本脚本把 `EnableInventorySource` 写进配置并立刻跑一轮，便于现场验证与排障。
注意：参数里不能有空格（计划任务包装脚本按空格拆参数），路径空格用 ~~ 代替。

.EXAMPLE
.\Enable-FarmInventory.ps1
.\Enable-FarmInventory.ps1 -WebApplicationUrls http://192.0.2.4
#>
[CmdletBinding()]
param(
    [string]$InstallDir = 'C:\SharePointMonitoring\AccessCollector',
    [int]$IntervalSeconds = 21600,
    [string]$WebApplicationUrls = '',
    [string]$SiteUrls = '',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\enable-farm-inventory.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value ("[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $m) -Encoding UTF8 } catch { }
}
try { Set-Content -LiteralPath $LogPath -Value ("# enable farm inventory " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8 } catch { }

$exe = Join-Path $InstallDir 'Access.Collector.exe'
$cfg = Join-Path $InstallDir 'accesscollector.config.json'
if (-not (Test-Path -LiteralPath $exe)) { W ('!!! 缺少 ' + $exe); W 'enable-farm-inventory-done'; return }
if (-not (Test-Path -LiteralPath $cfg)) { W ('!!! 缺少配置 ' + $cfg); W 'enable-farm-inventory-done'; return }

W '== 1) 改配置 =='
$json = Get-Content -LiteralPath $cfg -Raw -Encoding UTF8 | ConvertFrom-Json
Copy-Item -LiteralPath $cfg -Destination ($cfg + '.bak-inventory-' + (Get-Date -Format 'yyyyMMddHHmmss')) -Force
$json | Add-Member -NotePropertyName EnableInventorySource -NotePropertyValue $true -Force
$json | Add-Member -NotePropertyName InventoryIntervalSeconds -NotePropertyValue $IntervalSeconds -Force
if ($WebApplicationUrls) {
    $waList = @(); foreach ($p in ([string]$WebApplicationUrls -split '[,;|]')) { $v = $p.Trim().Replace('~~',' '); if ($v) { $waList += $v } }
    $json | Add-Member -NotePropertyName InventoryWebApplicationUrls -NotePropertyValue $waList -Force
}
if ($SiteUrls) {
    $sList = @(); foreach ($p in ([string]$SiteUrls -split '[,;|]')) { $v = $p.Trim().Replace('~~',' '); if ($v) { $sList += $v } }
    $json | Add-Member -NotePropertyName InventorySiteUrls -NotePropertyValue $sList -Force
}
$json | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $cfg -Encoding UTF8
$back = Get-Content -LiteralPath $cfg -Raw -Encoding UTF8 | ConvertFrom-Json
W ('  EnableInventorySource=' + $back.EnableInventorySource + ' 间隔=' + $back.InventoryIntervalSeconds + 's WebApp过滤=' + (@($back.InventoryWebApplicationUrls) -join ',') + ' 站点过滤=' + (@($back.InventorySiteUrls) -join ','))

W ''
W '== 2) 立即跑一轮盘点（--console --inventory） =='
$out = & $exe --console --inventory 2>&1
$out | ForEach-Object { W ('  ' + $_) }
W ('  退出码 ' + $LASTEXITCODE)

W ''
W '== 3) 采集器日志尾巴 =='
try {
    $logFile = 'C:\ProgramData\AccessCollector\access-collector.log'
    if (Test-Path -LiteralPath $logFile) { Get-Content -LiteralPath $logFile -Tail 12 | ForEach-Object { W ('  ' + $_) } }
} catch { W ('  读日志失败：' + $_.Exception.Message) }

W 'enable-farm-inventory-done'
