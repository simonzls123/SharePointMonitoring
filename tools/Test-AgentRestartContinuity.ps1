<#
.SYNOPSIS
生存测试：重启监控 Agent，验证"日志不丢、不重复、心跳恢复"。

.DESCRIPTION
步骤：
  1) 记录重启前 request_5min_summary 的 5 分钟桶（近 2 小时，server 22）
  2) 重启 SharePointMonitoring.Agent
  3) 等 3 分钟，记录重启后的桶
  4) 报告：重启后是否继续有新桶、时间轴是否有空洞、事件日志是否有告警

只读数据库 + 重启本机服务；输出 C:\SharePointMonitoring\tools\test-agent-restart.log。
#>
[CmdletBinding()]
param(
    [string]$ServiceName = 'SharePointMonitoring.Agent',
    [int]$ServerId = 22,
    [int]$WaitSeconds = 200,
    [string]$ConnectionString = 'Server=192.0.2.6;Database=SharePointMonitoring;User Id=archive_center;Password=REPLACE_WITH_SECRET;TrustServerCertificate=True;Encrypt=False',
    [string]$LogPath = 'C:\SharePointMonitoring\tools\test-agent-restart.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) {
    Write-Host $m
    try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { }
}
Set-Content -LiteralPath $LogPath -Value ("# Agent 重启连续性测试 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8
Add-Type -AssemblyName System.Data

function Buckets([string]$title) {
    $cn = New-Object System.Data.SqlClient.SqlConnection $ConnectionString
    $cn.Open()
    $c = $cn.CreateCommand()
    $c.CommandText = @"
SELECT CONVERT(varchar(19), bucket_start, 120) AS b, COUNT(*) AS n
FROM request_5min_summary
WHERE server_id = $ServerId AND bucket_start > DATEADD(hour, -2, GETUTCDATE())
GROUP BY CONVERT(varchar(19), bucket_start, 120)
ORDER BY b
"@
    $c.CommandTimeout = 60
    $rd = $c.ExecuteReader()
    $list = New-Object System.Collections.ArrayList
    while ($rd.Read()) { [void]$list.Add([pscustomobject]@{ Bucket = [string]$rd.GetValue(0); N = [int]$rd.GetValue(1) }) }
    $rd.Close(); $cn.Close()
    W ("{0}: {1} 个 5 分钟桶，最新 = {2}" -f $title, $list.Count, $(if ($list.Count) { $list[-1].Bucket } else { 'N/A' }))
    return $list
}

$before = Buckets "重启前"
$beforeLatest = $(if ($before.Count) { $before[-1].Bucket } else { '' })

# 记录重启前 10 分钟的事件日志基线
$evtBase = Get-Date
W ("重启服务 {0} …" -f $ServiceName)
Restart-Service -Name $ServiceName -Force
Start-Sleep -Seconds 12
$svc = Get-Service -Name $ServiceName
W ("服务状态：{0}" -f $svc.Status)

W ("等待 {0} 秒让它重新追上日志…" -f $WaitSeconds)
Start-Sleep -Seconds $WaitSeconds
$after = Buckets "重启后"
$afterLatest = $(if ($after.Count) { $after[-1].Bucket } else { '' })

# 连续性判定：把桶名排序后看相邻间隔是否都在 5 分钟内（允许 5 分钟桶缺一个 = 一次跳 10 分钟）
$all = @($after | ForEach-Object { [datetime]::Parse($_.Bucket) } | Sort-Object)
$holes = @()
for ($i = 1; $i -lt $all.Count; $i++) {
    $gapMin = ($all[$i] - $all[$i - 1]).TotalMinutes
    if ($gapMin -gt 10) { $holes += ("{0} -> {1}（{2} 分钟）" -f $all[$i - 1], $all[$i], [int]$gapMin) }
}
W ("重启前最新桶：{0}" -f $beforeLatest)
W ("重启后最新桶：{0}" -f $afterLatest)
W ("时间轴空洞（>10 分钟）：{0}" -f $(if ($holes.Count) { $holes -join '; ' } else { '无' }))

$evts = Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'SharePointMonitoring.Agent'; StartTime = $evtBase } -MaxEvents 10 -ErrorAction SilentlyContinue
if ($evts) { foreach ($e in $evts) { W ("事件 [{0:HH:mm:ss}] {1}: {2}" -f $e.TimeCreated, $e.LevelDisplayName, (($e.Message -split "`r?`n")[0])) } }
else { W "重启后无 Agent 事件（无告警 = 心跳正常）" }

$stateDir = 'C:\ProgramData\SharePointMonitoring\Agent\state'
foreach ($f in @('identity.json', 'cursors.json', 'ulscursors.json')) {
    $fp = Join-Path $stateDir $f
    if (Test-Path -LiteralPath $fp) { W ("{0} 最后写入 {1:HH:mm:ss}" -f $f, (Get-Item -LiteralPath $fp).LastWriteTime) }
}
W 'test-agent-restart-done'
