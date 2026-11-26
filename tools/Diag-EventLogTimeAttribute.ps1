<#
.SYNOPSIS
验证"正确的时间过滤写法"：TimeCreated[@SystemTime >= '…']（对比元素本身恒为假）。
#>
[CmdletBinding()]
param(
    [string[]]$Logs = @('Application', 'System'),
    [int]$LookbackDays = 3,
    [int]$MaxEvents = 200,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-eventlog-time-attr.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# 时间过滤写法对照 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss')) -Encoding UTF8

function Count([string]$log, [string]$xpath) {
    $n = 0; $err = $null
    try {
        $elq = New-Object System.Diagnostics.Eventing.Reader.EventLogQuery($log, [System.Diagnostics.Eventing.Reader.PathType]::LogName, $xpath)
        $reader = New-Object System.Diagnostics.Eventing.Reader.EventLogReader($elq)
        while ($n -lt $MaxEvents) { $r = $reader.ReadEvent(); if ($null -eq $r) { break }; $n++; $r.Dispose() }
        $reader.Dispose()
    } catch { $err = $_.Exception.Message }
    return @{ n = $n; err = $err }
}

$since3 = (Get-Date).ToUniversalTime().AddDays(-$LookbackDays).ToString('yyyy-MM-ddTHH:mm:ss.fffZ')
$since7 = (Get-Date).ToUniversalTime().AddDays(-$LookbackDays).ToString('O')
foreach ($log in $Logs) {
    W ""
    W ("== {0}（参照 {1}）==" -f $log, $since3)
    $a = Count $log "*[System[(Level=1 or Level=2 or Level=3) and TimeCreated[@SystemTime >= '$since3']]]"
    W ("  属性写法 3 位 : 条数={0} {1}" -f $a.n, $a.err)
    $b = Count $log "*[System[(Level=1 or Level=2 or Level=3) and TimeCreated[@SystemTime >= '$since7']]]"
    W ("  属性写法 7 位 : 条数={0} {1}" -f $b.n, $b.err)
    $c = Count $log "*[System[(Level=1 or Level=2 or Level=3) and (TimeCreated >= '$since3')]]"
    W ("  元素写法(旧)   : 条数={0} {1}   ← Agent 现在用的是这个" -f $c.n, $c.err)
}
W ""
W "diag-eventlog-time-attr-done"
