<#
.SYNOPSIS
逐条拆解 Windows 事件日志 XPath 过滤条件，找出"哪一条把事件全挡掉"。

.DESCRIPTION
上一轮证明 7 位/3 位时间格式都能读到 0 条，所以问题不在格式。本脚本把条件逐个拆开对比条数：
  1) 无任何过滤（Level 1-3 只作基线：*[System[(Level<=3)]]）
  2) 只按 Level 1-3
  3) 只按 EventRecordID > 0
  4) 只按 TimeCreated >=（3 位毫秒，UTC）
  5) 组合（Agent 现在的写法）
  6) Agent 的"非首次"分支：*[System[(Level=1 or Level=2 or Level=3) and (EventRecordID > N)]]
全部只读，maxEvents 限制在 200。
#>
[CmdletBinding()]
param(
    [string]$Log = 'Application',
    [int]$MaxEvents = 200,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-eventlog-clauses.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 事件日志过滤条件拆解 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME + " log=" + $Log) -Encoding UTF8

function Try-Query([string]$label, [string]$xpath) {
    $n = 0; $err = $null
    try {
        $elq = New-Object System.Diagnostics.Eventing.Reader.EventLogQuery($Log, [System.Diagnostics.Eventing.Reader.PathType]::LogName, $xpath)
        $reader = New-Object System.Diagnostics.Eventing.Reader.EventLogReader($elq)
        while ($n -lt $MaxEvents) { $rec = $reader.ReadEvent(); if ($null -eq $rec) { break }; $n++; $rec.Dispose() }
        $reader.Dispose()
    } catch { $err = $_.Exception.Message }
    W ("  {0,-14} 条数={1,-5} {2}" -f $label, $n, $(if ($err) { "异常: $err" } else { '' }))
    W ("      xpath = {0}" -f $xpath)
}

$since = (Get-Date).ToUniversalTime().AddDays(-3).ToString('yyyy-MM-ddTHH:mm:ss.fffZ')
Try-Query 'no-filter'  '*'
Try-Query 'level<=3'   '*[System[(Level<=3)]]'
Try-Query 'level 1-3'  '*[System[(Level=1 or Level=2 or Level=3)]]'
Try-Query 'record>0'   '*[System[(EventRecordID > 0)]]'
Try-Query 'time-only'  "*[System[(TimeCreated >= '$since')]]"
Try-Query 'combined'   "*[System[(Level=1 or Level=2 or Level=3) and (EventRecordID > 0) and (TimeCreated >= '$since')]]"
Try-Query 'agent-next' '*[System[(Level=1 or Level=2 or Level=3) and (EventRecordID > 1)]]'
Try-Query 'level-no-op' '*[System[(Level>=1 and Level<=3)]]'

W ""
W "== Get-WinEvent 对照（同一台机、同一时间窗）=="
try {
    $ev = Get-WinEvent -FilterHashtable @{ LogName = $Log; Level = 1, 2, 3; StartTime = (Get-Date).ToUniversalTime().AddDays(-3) } -MaxEvents $MaxEvents -ErrorAction SilentlyContinue
    W ("  Get-WinEvent 条数 = {0}" -f @($ev).Count)
    $ev | Select-Object -First 3 | ForEach-Object { W ("    {0} L{1} id={2} rec={3}" -f $_.TimeCreated, $_.Level, $_.Id, $_.RecordId) }
} catch { W ("  Get-WinEvent 失败: " + $_.Exception.Message) }
W "diag-eventlog-clauses-done"
