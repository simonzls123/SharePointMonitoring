<#
.SYNOPSIS
验证 Windows 事件日志 XPath 里 TimeCreated 的格式是否导致"永远读不到事件"。

.DESCRIPTION
Agent 的 EventLogCollector 在**首次读取**时用：
    *[System[(Level=1 or Level=2 or Level=3) and (EventRecordID > 0) and (TimeCreated >= '< since:O >')]]
其中 since.ToString("O") 会带 **7 位小数** + Z（如 2026-09-19T04:34:21.9849098Z）。
MSDN 示例用的是 3 位毫秒（…T00:00:00.000Z）。若 7 位不被接受，查询会静默返回 0 条 →
游标 LastEventRecordId 永远是 0 → 每次都走"首次读取"分支 → 该模块**永久采不到任何事件**。

本脚本对同一台机器跑两种格式的查询并对比条数（只读）。
#>
[CmdletBinding()]
param(
    [string[]]$Logs = @('Application', 'System'),
    [int]$LookbackDays = 3,
    [int]$MaxEvents = 500,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-eventlog-query-format.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 事件日志 XPath 时间格式对照 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8

function Count-With([string]$log, [string]$ts) {
    $q = "*[System[(Level=1 or Level=2 or Level=3) and (EventRecordID > 0) and (TimeCreated >= '$ts')]]"
    try {
        $elq = New-Object System.Diagnostics.Eventing.Reader.EventLogQuery($log, [System.Diagnostics.Eventing.Reader.PathType]::LogName, $q)
        $elq.ReverseDirection = $false
        $reader = New-Object System.Diagnostics.Eventing.Reader.EventLogReader($elq)
        $n = 0; $first = $null; $last = $null
        while ($n -lt $MaxEvents) {
            $rec = $reader.ReadEvent()
            if ($null -eq $rec) { break }
            if ($n -eq 0) { $first = $rec.TimeCreated }
            $last = $rec.TimeCreated
            $n++
            $rec.Dispose()
        }
        $reader.Dispose()
        return [pscustomobject]@{ Count = $n; First = $first; Last = $last; Query = $q }
    } catch {
        return [pscustomobject]@{ Count = -1; Error = $_.Exception.Message; Query = $q }
    }
}

$since = (Get-Date).ToUniversalTime().AddDays(-$LookbackDays)
$ts7 = $since.ToString('O')                     # 7 位小数 + Z（Agent 现在用的写法）
$ts3 = $since.ToString('yyyy-MM-ddTHH:mm:ss.fffZ')  # 3 位毫秒（MSDN 写法）

W ("参照时间: 7 位 = [{0}] / 3 位 = [{1}]" -f $ts7, $ts3)
foreach ($log in $Logs) {
    W ""
    W ("== {0} ==" -f $log)
    $a = Count-With $log $ts7
    W ("  7 位小数: 条数={0}  第一条={1}  最后一条={2}" -f $a.Count, $a.First, $a.Last)
    if ($a.Error) { W ("    异常: " + $a.Error) }
    $b = Count-With $log $ts3
    W ("  3 位毫秒: 条数={0}  第一条={1}  最后一条={2}" -f $b.Count, $b.First, $b.Last)
    if ($b.Error) { W ("    异常: " + $b.Error) }
    if ($a.Count -eq 0 -and $b.Count -gt 0) { W "  >>> 结论：7 位小数格式读不到、3 位毫秒能读到 —— 这就是模块永久采集不到的原因" }
    elseif ($a.Count -eq $b.Count) { W "  >>> 两种格式结果一致（此机不受影响）" }
}
W "diag-eventlog-query-format-done"
