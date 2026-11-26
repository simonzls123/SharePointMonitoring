<#
.SYNOPSIS
看 Worker 的扫描/日任务信息级日志（确认"没报错"之外，任务确实跑完了）。
#>
[CmdletBinding()]
param(
    [int]$Minutes = 20,
    [string]$LogPath = 'C:\SharePointMonitoring\tools\diag-worker-scan-info.log'
)
$ErrorActionPreference = 'Continue'
function W([string]$m) { Write-Host $m; try { Add-Content -LiteralPath $LogPath -Value $m -Encoding UTF8 } catch { } }
Set-Content -LiteralPath $LogPath -Value ("# Worker 信息级日志 " + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + " host=" + $env:COMPUTERNAME) -Encoding UTF8
try {
    $ev = Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = 'Monitoring.Worker'; StartTime = (Get-Date).AddMinutes(-$Minutes) } -MaxEvents 200 -ErrorAction SilentlyContinue
    W ("共 {0} 条（含信息级）" -f @($ev).Count)
    $ev | Sort-Object TimeCreated -Descending | Select-Object -First 12 |
        ForEach-Object { W ("[{0:HH:mm:ss}] {1} {2}" -f $_.TimeCreated, $_.LevelDisplayName, (($_.Message -split "`r?`n") | Where-Object { $_.Trim() } | Where-Object { $_ -notmatch '^Category:|^EventId:' } | Select-Object -First 1)) }
} catch { W ("读取失败: " + $_.Exception.Message) }
W "diag-worker-scan-info-done"
